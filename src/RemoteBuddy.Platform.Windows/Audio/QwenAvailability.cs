using System.Runtime.InteropServices;

namespace RemoteBuddy.Platform.Windows.Audio;

internal readonly record struct SpeechMemory(long RamMiB, long CommitMiB)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        internal uint Length, Load;
        internal ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, ExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref Status status);

    public static SpeechMemory Read()
    {
        var status = new Status { Length = (uint)Marshal.SizeOf<Status>() };
        // AvailablePageFile is the remaining commit allowance, not free disk space.
        return GlobalMemoryStatusEx(ref status)
            ? new((long)(status.AvailablePhysical >> 20), (long)(status.AvailablePageFile >> 20))
            : default;
    }
}

// Called under the client's lock. Use monotonic milliseconds throughout.
internal sealed class QwenAvailability
{
    private bool _recovering;
    private long? _healthySince;
    private bool _previousTimeout;
    private long _retryAfter;

    public bool Allow(SpeechMemory free, bool residentOrStarting, long now)
    {
        // A cold load needs space for the worker itself (~4 GiB commit on the reference PC).
        bool enough = residentOrStarting
            ? free.RamMiB >= 1536 && free.CommitMiB >= 2048
            : free.RamMiB >= 4096 && free.CommitMiB >= 6144;
        if (!enough)
        {
            _recovering = true;
            _healthySince = null;
            return false;
        }
        if (_recovering)
        {
            _healthySince ??= now;
            if (now - _healthySince.Value < 30000) return false;
            _recovering = false;
        }
        return now >= _retryAfter;
    }

    public int Failed(long now, bool timeout)
    {
        int seconds = _previousTimeout ? 300 : 60;
        _previousTimeout |= timeout;
        _retryAfter = now + seconds * 1000L;
        return seconds;
    }

    public void Succeeded() => _previousTimeout = false;
}

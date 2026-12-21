using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.Platform.Windows.Audio;

/// <summary>One local inference process per app. A cold or broken worker never blocks Zipformer startup.</summary>
internal sealed class QwenSpeechClient : IDisposable
{
    private readonly object _gate = new();
    private readonly string[] _hotwords;
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _starting;
    private bool _disposed;
    private readonly QwenAvailability _availability = new();
    private readonly Timer _monitor;
    private readonly Func<SpeechMemory> _readMemory;
    private readonly Action<string> _launch;
    private bool _paused;

    public QwenSpeechClient(IEnumerable<string> hotwords)
        : this(hotwords, SpeechMemory.Read, LaunchWorker) { }

    internal QwenSpeechClient(IEnumerable<string> hotwords, Func<SpeechMemory> readMemory, Action<string> launch)
    {
        _readMemory = readMemory;
        _launch = launch;
        string path = Path.Combine(AppContext.BaseDirectory, "qwen-terms.txt");
        string[] extra = [];
        try { if (File.Exists(path)) extra = File.ReadAllLines(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.Warn("Qwen 附加词表不可用，继续使用原热词", "SpeechRecognizer");
        }
        _hotwords = [..extra, ..hotwords];
        _monitor = new Timer(_ => CheckResources(), null, 5000, 5000);
        CheckResources();
    }

    internal static string BuildContext(IEnumerable<string> words)
    {
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (string word in words)
        {
            string term = word.Trim();
            if (term.Length is 0 or > 48 || term.Any(char.IsControl) || term.Contains("<|") || !unique.Add(term)) continue;
            if (sb.Length + term.Length > 800) break;
            sb.Append(sb.Length == 0 ? "常用词：" : "、").Append(term);
        }
        return sb.ToString();
    }

    internal void CheckResources()
    {
        if (!Monitor.TryEnter(_gate)) return;
        try { UpdateLocked(); }
        finally { Monitor.Exit(_gate); }
    }

    private void UpdateLocked()
    {
        if (_disposed || _starting?.IsCancellationRequested == true) return;
        var free = _readMemory();
        if (!_availability.Allow(free, _pipe != null || _starting != null, Environment.TickCount64))
        {
            _starting?.Cancel();
            _pipe?.Dispose(); // EOF lets the private worker exit, including while idle.
            _pipe = null;
            if (!_paused)
                AppLogger.Info($"Qwen3-ASR 暂停，使用 Zipformer，可用内存 {free.RamMiB} MiB，提交余量 {free.CommitMiB} MiB", "SpeechRecognizer");
            _paused = true;
            return;
        }
        if (_pipe != null || _starting != null) return;
        _paused = false;
        var start = _starting = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _ = Task.Run(() => ConnectAsync(start));
    }

    private static void LaunchWorker(string token)
    {
        // The scheduled task has no trigger and runs as the interactive user, not as administrator.
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        scheduler.GetFolder(@"\").GetTask("RemoteBuddy-QwenASR").Run(token);
    }

    private async Task ConnectAsync(CancellationTokenSource timeout)
    {
        string token = Guid.NewGuid().ToString("N");
        NamedPipeClientStream? pipe = null;
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            _launch(token);
            pipe = new NamedPipeClientStream(".", "RemoteBuddyQwen_" + token, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            pipe.ReadMode = PipeTransmissionMode.Message;
            if (await ReadAsync(pipe, timeout.Token).ConfigureAwait(false) != "ready") throw new IOException();
            lock (_gate)
            {
                if (_disposed || _paused) return;
                timeout.Token.ThrowIfCancellationRequested();
                _pipe = pipe;
                pipe = null;
                _starting = null;
                AppLogger.Info("Qwen3-ASR 已就绪，按实际时长编码", "SpeechRecognizer");
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_disposed || _paused) return;
                PauseLocked(ex);
            }
        }
        finally
        {
            pipe?.Dispose();
            lock (_gate)
            {
                if (_starting == timeout) _starting = null;
                timeout.Dispose();
            }
        }
    }

    private void PauseLocked(Exception ex)
    {
        int seconds = _availability.Failed(Environment.TickCount64, ex is OperationCanceledException);
        _paused = true;
        AppLogger.Warn($"Qwen3-ASR 失败，使用 Zipformer，{seconds} 秒后可重试 ({ex.GetType().Name})", "SpeechRecognizer");
    }

    private static async Task<string> ReadAsync(NamedPipeClientStream pipe, CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        int n = await pipe.ReadAsync(buffer, token).ConfigureAwait(false);
        if (n == 0 || !pipe.IsMessageComplete) throw new IOException();
        return Encoding.UTF8.GetString(buffer, 0, n);
    }

    internal static byte[] Frame(byte[] context, float[] samples)
    {
        if (samples.Length is < 1 or > 320000 || context.Length > 3072) throw new ArgumentOutOfRangeException();
        byte[] packet = new byte[4 + context.Length + samples.Length * sizeof(float)];
        BinaryPrimitives.WriteInt32LittleEndian(packet, context.Length);
        context.CopyTo(packet, 4);
        MemoryMarshal.AsBytes(samples.AsSpan()).CopyTo(packet.AsSpan(4 + context.Length));
        return packet;
    }

    public string? TryDecode(float[] samples, IReadOnlyList<string> preferredTerms)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            UpdateLocked();
            if (_pipe == null) return null;
            try
            {
                var watch = Stopwatch.StartNew();
                using var timeout = new CancellationTokenSource(2000 + samples.Length / 80);
                byte[] context = Encoding.UTF8.GetBytes(BuildContext(preferredTerms.Concat(_hotwords)));
                _pipe.WriteAsync(Frame(context, samples), timeout.Token).AsTask().GetAwaiter().GetResult();
                string text = ReadAsync(_pipe, timeout.Token).GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))
                {
                    AppLogger.Warn("Qwen3-ASR 无有效转写，改用 Zipformer", "SpeechRecognizer");
                    return null;
                }
                _availability.Succeeded();
                AppLogger.Info($"Qwen3-ASR 解码完成，音频 {samples.Length / 16}ms，耗时 {watch.ElapsedMilliseconds}ms", "SpeechRecognizer");
                return text;
            }
            catch (Exception ex)
            {
                PauseLocked(ex);
                _pipe.Dispose();
                _pipe = null;
                return null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _monitor.Dispose();
            _starting?.Cancel();
            _pipe?.Dispose();
            _pipe = null;
        }
    }
}

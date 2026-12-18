// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.Platform.Windows.Input;

/// <summary>
/// Stops real-time ETW sessions left behind by earlier Remote Buddy processes.
///
/// Real-time ETW sessions are not tied to the lifetime of the process that started them:
/// when the app is force-killed (Task Manager, Stop-Process, crash) while a capture
/// session is active, the session keeps running with the BthPort provider still enabled.
/// Every session name includes the PID, so a restarted app creates a new session and
/// leaves the old one behind. After enough of them accumulate, the system runs out of
/// provider enable / ETW resources and EnableTraceEx2 fails with
/// ERROR_NO_SYSTEM_RESOURCES (1450) or the new session receives no packets, which
/// silently breaks ordinary-button capture on every restart until reboot.
///
/// Every capture receiver therefore stops sessions bearing its own name prefix before
/// starting a new one. Sessions currently used by this process are already stopped when
/// a receiver restarts, and the app is single-instance, so stopping matches is safe.
/// </summary>
internal static class EtwStaleSessionCleaner
{
    private const int MaxSessions = 512;
    private const int PerSessionExtraBytes = 1024;
    private const uint EventTraceControlStop = 1;
    private const uint ErrorInsufficientBuffer = 122;

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryAllTracesW(IntPtr[] propertyArray, uint propertyArrayCount, out uint loggerCount);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ControlTraceW(ulong sessionHandle, string? sessionName, IntPtr properties, uint controlCode);

    internal static bool MatchesPrefix(string? sessionName, params string[] prefixes)
    {
        if (string.IsNullOrWhiteSpace(sessionName)) return false;
        foreach (string prefix in prefixes)
        {
            if (string.IsNullOrEmpty(prefix)) continue;
            if (sessionName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// Enumerates active ETW sessions and stops every session whose name starts with one of
    /// <paramref name="prefixes"/>. Returns the number of sessions stopped. Never throws.
    /// </summary>
    internal static int StopSessionsWithPrefixes(params string[] prefixes)
    {
        if (prefixes.Length == 0) return 0;

        IntPtr[] buffers = new IntPtr[MaxSessions];
        int propertySize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufferSize = propertySize + PerSessionExtraBytes;
        int stopped = 0;
        try
        {
            for (int i = 0; i < MaxSessions; i++)
            {
                IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                buffers[i] = buffer;
                for (int j = 0; j < bufferSize; j++) Marshal.WriteByte(buffer, j, 0);
                var prop = new EVENT_TRACE_PROPERTIES
                {
                    Wnode = new WNODE_HEADER { BufferSize = (uint)bufferSize }
                };
                Marshal.StructureToPtr(prop, buffer, false);
            }

            uint result = QueryAllTracesW(buffers, MaxSessions, out uint sessionCount);
            if (result != 0 && result != ErrorInsufficientBuffer)
            {
                AppLogger.Debug($"QueryAllTracesW returned {result} during stale ETW session cleanup", "ChromecastEtwReceiver");
                return 0;
            }

            int limit = (int)Math.Min(sessionCount, (uint)MaxSessions);
            for (int i = 0; i < limit; i++)
            {
                var props = Marshal.PtrToStructure<EVENT_TRACE_PROPERTIES>(buffers[i]);
                int nameOffset = (int)props.LoggerNameOffset;
                if (nameOffset <= 0 || nameOffset >= bufferSize) continue;
                string? name = Marshal.PtrToStringUni(IntPtr.Add(buffers[i], nameOffset));
                if (!MatchesPrefix(name, prefixes)) continue;
                if (StopSessionByName(name!)) stopped++;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"Stale ETW session cleanup failed: {ex.Message}", "ChromecastEtwReceiver");
        }
        finally
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                if (buffers[i] != IntPtr.Zero) Marshal.FreeHGlobal(buffers[i]);
            }
        }
        return stopped;
    }

    private static bool StopSessionByName(string sessionName)
    {
        int propertySize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufferSize = propertySize + (sessionName.Length + 4) * sizeof(char);
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            for (int i = 0; i < bufferSize; i++) Marshal.WriteByte(buffer, i, 0);
            var prop = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)bufferSize },
                LoggerNameOffset = (uint)propertySize
            };
            Marshal.StructureToPtr(prop, buffer, false);
            char[] chars = (sessionName + "\0").ToCharArray();
            Marshal.Copy(chars, 0, IntPtr.Add(buffer, propertySize), chars.Length);
            uint result = ControlTraceW(0, sessionName, buffer, EventTraceControlStop);
            return result == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}

// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.Platform.Windows.Input;

/// <summary>
/// Lightweight, opt-in BthPort ETW Event 402 capture for the Detect New Remote wizard.
/// Captures raw ATT notifications/indications (or detects Windows payload redaction) on the
/// probed device's ACL connection handle while excluding ATVV audio attribute handles.
/// </summary>
public sealed class NewRemoteProbeEtwCapture : IDisposable
{
    private static readonly Guid BthPortProviderGuid = new("8a1f9517-3a8c-4a9e-a018-4f17a200f277");
    private const string SessionNamePrefix = "RemoteBuddy_ProbeEtw_";
    private const byte HciEvent = 2;
    private const byte AclReceived = 3;
    private const byte AclSent = 4;
    internal const int MaxButtonPayloadHexBytes = 16;

    public readonly record struct ProbeRawEtwPacket(
        ushort ConnectionHandle,
        ushort AttributeHandle,
        byte Opcode,
        int? ByteCount,
        int? ExpectedByteCount,
        string? RawHex,
        bool IsRedacted);

    public event Action<ProbeRawEtwPacket>? EventObserved;
    public event Action<ushort>? HandleBound;
    public event Action<string>? UnexpectedStop;

    private readonly object _lock = new();
    private readonly object _stateLock = new();

    private byte[] _markerRequest = [];
    private HashSet<ushort> _excludedAttributes = [];
    private bool _probeActive;
    private bool _probeEnded;
    private long _probeEndedTickMs;
    private bool _sawOutgoingMarker;
    private ushort? _pendingHandle;
    private ushort? _candidateFallbackHandle;
    private bool _candidateFallbackConflict;
    private ushort? _boundHandle;

    private string? _sessionName;
    private Guid _sessionGuid;
    private ulong _sessionHandle;
    private ulong _traceHandle = 0xFFFFFFFFFFFFFFFF;
    private Thread? _processThread;
    private CancellationTokenSource? _flushCancellation;
    private EventRecordCallback? _callbackHolder;
    private IntPtr _logfileBuffer = IntPtr.Zero;
    private IntPtr _propertiesBuffer = IntPtr.Zero;
    private volatile bool _isRunning;

    public bool IsRunning
    {
        get
        {
            lock (_lock) return _isRunning;
        }
    }

    public uint? LastStartError { get; private set; }

    public ushort? BoundHandle
    {
        get
        {
            lock (_stateLock) return _boundHandle;
        }
    }

    internal void Configure(Guid probeMarker, IEnumerable<ushort>? excludedAttributes = null)
    {
        byte[] request =
        [
            0x06, 0x01, 0x00, 0xFF, 0xFF, 0x00, 0x28,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        ];
        var uuidSpan = request.AsSpan(7);
        probeMarker.TryWriteBytes(uuidSpan, bigEndian: true, out _);
        uuidSpan.Reverse();

        lock (_stateLock)
        {
            _markerRequest = request;
            _excludedAttributes = excludedAttributes != null ? [.. excludedAttributes] : [];
            _probeActive = false;
            _probeEnded = false;
            _probeEndedTickMs = 0;
            _sawOutgoingMarker = false;
            _pendingHandle = null;
            _candidateFallbackHandle = null;
            _candidateFallbackConflict = false;
            _boundHandle = null;
        }
    }

    internal void BeginProbe()
    {
        lock (_stateLock)
        {
            _probeActive = true;
            _probeEnded = false;
            _probeEndedTickMs = 0;
            _sawOutgoingMarker = false;
            _pendingHandle = null;
            _candidateFallbackHandle = null;
            _candidateFallbackConflict = false;
        }
    }

    internal void EndProbe()
    {
        FlushSessionNow();

        ushort? bound = null;
        lock (_stateLock)
        {
            _probeEnded = true;
            _probeEndedTickMs = Environment.TickCount64;
            if (!_boundHandle.HasValue && !_sawOutgoingMarker &&
                _candidateFallbackHandle is { } fallback && !_candidateFallbackConflict)
            {
                _boundHandle = fallback;
                bound = fallback;
            }
        }
        if (bound.HasValue)
        {
            HandleBound?.Invoke(bound.Value);
        }
    }

    public bool Start(Guid probeMarker, IEnumerable<ushort>? excludedAttributes = null)
    {
        lock (_lock)
        {
            if (_isRunning) return true;
            LastStartError = null;
            Configure(probeMarker, excludedAttributes);

            // 与主按键抓包相同：清掉之前异常退出遗留的同前缀 ETW 会话，
            // 避免它们占用 BthPort 提供者的启用资源。
            int staleSessions = EtwStaleSessionCleaner.StopSessionsWithPrefixes(SessionNamePrefix);
            if (staleSessions > 0)
            {
                AppLogger.Info(
                    $"Stopped {staleSessions} stale probe ETW session(s) with prefix {SessionNamePrefix}",
                    "NewRemoteProbeEtwCapture");
            }

            using var process = Process.GetCurrentProcess();
            _sessionName = $"{SessionNamePrefix}S{process.SessionId}_P{process.Id}";
            int propSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 1024;
            _propertiesBuffer = Marshal.AllocHGlobal(propSize);

            byte[] zero = new byte[propSize];
            Marshal.Copy(zero, 0, _propertiesBuffer, propSize);

            var prop = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)propSize,
                    Flags = 0x00020000,
                    Guid = Guid.NewGuid(),
                    ClientContext = 2
                },
                BufferSize = 64,
                MinimumBuffers = 4,
                MaximumBuffers = 16,
                LogFileMode = 0x00000100,
                FlushTimer = 1,
                LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
            };

            Marshal.StructureToPtr(prop, _propertiesBuffer, false);
            IntPtr nameDest = IntPtr.Add(_propertiesBuffer, (int)prop.LoggerNameOffset);
            char[] nameChars = (_sessionName + "\0").ToCharArray();
            Marshal.Copy(nameChars, 0, nameDest, nameChars.Length);

            uint startResult = StartTraceW(out _sessionHandle, _sessionName, _propertiesBuffer);
            if (startResult == 183)
            {
                ControlTraceW(0, _sessionName, _propertiesBuffer, 1);
                Marshal.StructureToPtr(prop, _propertiesBuffer, false);
                Marshal.Copy(nameChars, 0, nameDest, nameChars.Length);
                startResult = StartTraceW(out _sessionHandle, _sessionName, _propertiesBuffer);
            }

            if (startResult != 0)
            {
                LastStartError = startResult;
                _sessionHandle = 0;
                CleanupUnmanaged();
                return false;
            }

            Guid providerGuid = BthPortProviderGuid;
            uint enableResult = EnableTraceEx2(
                _sessionHandle,
                ref providerGuid,
                1,
                4,
                0x8000000000000000UL,
                0, 0, IntPtr.Zero);

            if (enableResult != 0)
            {
                LastStartError = enableResult;
                Stop();
                return false;
            }

            _callbackHolder = ProcessEventRecord;
            IntPtr pCallback = Marshal.GetFunctionPointerForDelegate(_callbackHolder);

            var logfile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = Marshal.StringToHGlobalUni(_sessionName),
                LogFileMode = 0x10000000 | 0x00000100,
                CurrentEvent = new byte[368],
                EventRecordCallback = pCallback
            };

            _logfileBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<EVENT_TRACE_LOGFILEW>());
            Marshal.StructureToPtr(logfile, _logfileBuffer, false);

            _traceHandle = OpenTraceW(_logfileBuffer);
            if (_traceHandle == 0xFFFFFFFFFFFFFFFF)
            {
                LastStartError = (uint)Marshal.GetLastWin32Error();
                Stop();
                return false;
            }

            _sessionGuid = prop.Wnode.Guid;
            _isRunning = true;
            _processThread = new Thread(ProcessTraceThread)
            {
                Name = "NewRemoteProbe-ETW",
                IsBackground = true
            };
            _processThread.Start();
            _flushCancellation = new CancellationTokenSource();
            _ = FlushBuffersAsync(_sessionHandle, _sessionName, _sessionGuid, _flushCancellation.Token);
            return true;
        }
    }

    internal void ProcessPacket(byte kind, ReadOnlySpan<byte> packet)
    {
        if (kind == HciEvent)
        {
            if (packet is [0x05, 0x04, 0x00, _, _, _, ..])
            {
                ushort handle = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(packet[3..]) & 0x0FFF);
                lock (_stateLock)
                {
                    if (_pendingHandle == handle) _pendingHandle = null;
                    if (_candidateFallbackHandle == handle)
                    {
                        _candidateFallbackHandle = null;
                        _candidateFallbackConflict = false;
                    }
                    if (_boundHandle == handle) _boundHandle = null;
                }
            }
            return;
        }

        if (kind is not (AclSent or AclReceived)) return;
        if (!TryReadAttPacket(packet, out ushort connection, out var att, out bool incomplete, out int expectedPayloadLength))
            return;

        if (kind == AclSent)
        {
            if (incomplete) return;
            lock (_stateLock)
            {
                if (_markerRequest.Length > 0 && att.SequenceEqual(_markerRequest))
                {
                    _pendingHandle = connection;
                    _sawOutgoingMarker = true;
                    _candidateFallbackHandle = null;
                    _candidateFallbackConflict = false;
                }
            }
            return;
        }

        ushort? newlyBound = null;
        ProbeRawEtwPacket? observed = null;

        lock (_stateLock)
        {
            if (_pendingHandle == connection && !incomplete && (att is [0x01, 0x06, _, _, _] or [0x07, ..]))
            {
                _boundHandle = connection;
                _pendingHandle = null;
                newlyBound = connection;
            }
            else if (!_boundHandle.HasValue && !_sawOutgoingMarker && !incomplete && IsWithinProbeGraceWindow() &&
                     (att is [0x01, 0x06, _, _, _] or [0x07, ..]))
            {
                if (!_candidateFallbackHandle.HasValue)
                {
                    _candidateFallbackHandle = connection;
                }
                else if (_candidateFallbackHandle != connection)
                {
                    _candidateFallbackConflict = true;
                    _candidateFallbackHandle = null;
                }

                if (_probeEnded && !_candidateFallbackConflict && _candidateFallbackHandle == connection)
                {
                    _boundHandle = connection;
                    newlyBound = connection;
                }
            }

            if (_boundHandle == connection && att.Length >= 3 && att[0] is 0x1B or 0x1D)
            {
                byte opcode = att[0];
                ushort attribute = BinaryPrimitives.ReadUInt16LittleEndian(att[1..]);
                if (!_excludedAttributes.Contains(attribute))
                {
                    if (incomplete && att.Length == 3)
                    {
                        observed = new ProbeRawEtwPacket(
                            connection,
                            attribute,
                            opcode,
                            ByteCount: null,
                            ExpectedByteCount: expectedPayloadLength,
                            RawHex: null,
                            IsRedacted: true);
                    }
                    else if (!incomplete)
                    {
                        var report = att[3..];
                        string hex = report.Length > MaxButtonPayloadHexBytes
                            ? "<omitted>"
                            : NewRemoteProbeAudioStreamStats.FormatHexSpaced(report);
                        observed = new ProbeRawEtwPacket(
                            connection,
                            attribute,
                            opcode,
                            ByteCount: report.Length,
                            ExpectedByteCount: expectedPayloadLength,
                            RawHex: hex,
                            IsRedacted: false);
                    }
                }
            }
        }

        if (newlyBound.HasValue) HandleBound?.Invoke(newlyBound.Value);
        if (observed.HasValue) EventObserved?.Invoke(observed.Value);
    }

    private bool IsWithinProbeGraceWindow() =>
        _probeActive && (!_probeEnded || Environment.TickCount64 - _probeEndedTickMs <= 350);

    private static bool TryReadAttPacket(
        ReadOnlySpan<byte> packet,
        out ushort connection,
        out ReadOnlySpan<byte> att,
        out bool incomplete,
        out int expectedPayloadLength)
    {
        connection = 0;
        att = default;
        incomplete = false;
        expectedPayloadLength = 0;

        if (packet.Length < 8) return false;
        ushort header = BinaryPrimitives.ReadUInt16LittleEndian(packet);
        connection = (ushort)(header & 0x0FFF);
        if (connection > 0x0EFF || (header & 0xD000) != 0) return false;

        int aclLength = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
        int l2capLength = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        if (aclLength != l2capLength + 4) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]) != 4) return false;

        int availableAtt = packet.Length - 8;
        incomplete = availableAtt < l2capLength;
        att = incomplete ? packet[8..] : packet.Slice(8, l2capLength);
        expectedPayloadLength = l2capLength >= 3 ? l2capLength - 3 : 0;
        if (incomplete && !(l2capLength >= 4 && att.Length == 3))
            return false;
        return !att.IsEmpty;
    }

    private void ProcessTraceThread()
    {
        var callback = _callbackHolder;
        ulong traceHandle = _traceHandle;
        if (traceHandle == 0xFFFFFFFFFFFFFFFF) return;

        uint result = ProcessTrace([traceHandle], 1, IntPtr.Zero, IntPtr.Zero);
        GC.KeepAlive(callback);
        if (result != 0 && result != 1223 && _isRunning)
        {
            _isRunning = false;
            UnexpectedStop?.Invoke($"ProcessTrace exited with Win32Error={result}");
        }
    }

    private void ProcessEventRecord(IntPtr pEventRecord)
    {
        if (pEventRecord == IntPtr.Zero || !_isRunning) return;
        try
        {
            var header = Marshal.PtrToStructure<EVENT_HEADER>(pEventRecord);
            if (header.ProviderId != BthPortProviderGuid || header.EventDescriptor.Id != 402) return;

            var kind = GetEventProperty(pEventRecord, "BIP_Type");
            if (kind is { Length: 1 })
            {
                if (kind[0] is not (HciEvent or AclReceived or AclSent)) return;
                var packet = GetEventProperty(pEventRecord, "BIP_Data");
                var length = GetEventProperty(pEventRecord, "BIP_DataLen");
                if (packet != null && length is { Length: 4 } &&
                    BinaryPrimitives.ReadUInt32LittleEndian(length) == packet.Length)
                {
                    ProcessPacket(kind[0], packet);
                    return;
                }
            }

            var record = Marshal.PtrToStructure<EVENT_RECORD>(pEventRecord);
            if (header.EventDescriptor.Version != 0 || record.UserDataLength <= 8 || record.UserData == IntPtr.Zero) return;
            byte[] data = new byte[record.UserDataLength];
            Marshal.Copy(record.UserData, data, 0, data.Length);
            uint packetLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
            if (packetLength == data.Length - 8)
            {
                ProcessPacket(data[3], data.AsSpan(8));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"Probe ETW event decode warning: {ex.Message}", "NewRemoteProbeEtwCapture");
        }
    }

    private static async Task FlushBuffersAsync(ulong sessionHandle, string sessionName, Guid sessionGuid, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        int structureSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufferSize = structureSize + (sessionName.Length + 1) * sizeof(char);
        var properties = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER { BufferSize = (uint)bufferSize, Guid = sessionGuid },
            LoggerNameOffset = (uint)structureSize
        };
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Marshal.StructureToPtr(properties, buffer, false);
                if (ControlTraceW(sessionHandle, null, buffer, 3) != 0) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void FlushSessionNow()
    {
        ulong sessionHandle;
        string? sessionName;
        Guid sessionGuid;
        lock (_lock)
        {
            if (!_isRunning || _sessionHandle == 0 || string.IsNullOrEmpty(_sessionName)) return;
            sessionHandle = _sessionHandle;
            sessionName = _sessionName;
            sessionGuid = _sessionGuid;
        }
        int structureSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        int bufferSize = structureSize + (sessionName.Length + 1) * sizeof(char);
        var properties = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER { BufferSize = (uint)bufferSize, Guid = sessionGuid },
            LoggerNameOffset = (uint)structureSize
        };
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            Marshal.StructureToPtr(properties, buffer, false);
            ControlTraceW(sessionHandle, null, buffer, 3);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;
        IntPtr logfileToFree;
        IntPtr propertiesToFree;
        EventRecordCallback? callbackToKeepAlive;

        lock (_lock)
        {
            _isRunning = false;
            try { _flushCancellation?.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
            _flushCancellation = null;

            if (_traceHandle != 0 && _traceHandle != 0xFFFFFFFFFFFFFFFF)
            {
                CloseTrace(_traceHandle);
                _traceHandle = 0xFFFFFFFFFFFFFFFF;
            }

            if (_sessionHandle != 0)
            {
                if (_propertiesBuffer != IntPtr.Zero && !string.IsNullOrEmpty(_sessionName))
                {
                    ControlTraceW(_sessionHandle, _sessionName, _propertiesBuffer, 1);
                }
                _sessionHandle = 0;
            }

            threadToJoin = _processThread;
            _processThread = null;
            logfileToFree = _logfileBuffer;
            _logfileBuffer = IntPtr.Zero;
            propertiesToFree = _propertiesBuffer;
            _propertiesBuffer = IntPtr.Zero;
            callbackToKeepAlive = _callbackHolder;
            _callbackHolder = null;
        }

        if (threadToJoin == null || !threadToJoin.IsAlive || threadToJoin.Join(2000))
        {
            FreeUnmanagedBuffers(logfileToFree, propertiesToFree);
        }
        GC.KeepAlive(callbackToKeepAlive);
    }

    private void CleanupUnmanaged()
    {
        FreeUnmanagedBuffers(_logfileBuffer, _propertiesBuffer);
        _logfileBuffer = IntPtr.Zero;
        _propertiesBuffer = IntPtr.Zero;
        _callbackHolder = null;
    }

    private static void FreeUnmanagedBuffers(IntPtr logfileBuffer, IntPtr propertiesBuffer)
    {
        if (logfileBuffer != IntPtr.Zero)
        {
            var logfile = Marshal.PtrToStructure<EVENT_TRACE_LOGFILEW>(logfileBuffer);
            if (logfile.LoggerName != IntPtr.Zero) Marshal.FreeHGlobal(logfile.LoggerName);
            Marshal.FreeHGlobal(logfileBuffer);
        }
        if (propertiesBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(propertiesBuffer);
        }
    }

    public void Dispose() => Stop();

    private static byte[]? GetEventProperty(IntPtr pEventRecord, string propertyName)
    {
        IntPtr pName = Marshal.StringToHGlobalUni(propertyName);
        try
        {
            var desc = new PROPERTY_DATA_DESCRIPTOR
            {
                PropertyName = (ulong)pName.ToInt64(),
                ArrayIndex = 0xFFFFFFFF,
                Reserved = 0
            };

            if (TdhGetPropertySize(pEventRecord, 0, IntPtr.Zero, 1, ref desc, out uint size) == 0 && size > 0 && size <= 65536)
            {
                byte[] buffer = new byte[size];
                IntPtr pBuffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (TdhGetProperty(pEventRecord, 0, IntPtr.Zero, 1, ref desc, size, pBuffer) == 0)
                    {
                        Marshal.Copy(pBuffer, buffer, 0, (int)size);
                        return buffer;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pBuffer);
                }
            }
        }
        // 读不到属性就返回 null，调用方按「这个字段没有」处理，不影响事件其它字段。
        catch { }
        finally
        {
            Marshal.FreeHGlobal(pName);
        }
        return null;
    }

    #region Win32 ETW P/Invoke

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

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public uint KernelTime;
        public uint UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        public IntPtr LogFileName;
        public IntPtr LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint LogFileMode;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 368)]
        public byte[] CurrentEvent;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public uint BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTY_DATA_DESCRIPTOR
    {
        public ulong PropertyName;
        public uint ArrayIndex;
        public uint Reserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(IntPtr pEventRecord);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint StartTraceW(out ulong pSessionHandle, string sessionName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ControlTraceW(ulong sessionHandle, string? sessionName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(IntPtr pLogFile);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint ProcessTrace(ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("tdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint TdhGetPropertySize(
        IntPtr pEvent,
        uint TdhContextCount,
        IntPtr pTdhContext,
        uint PropertyDataCount,
        ref PROPERTY_DATA_DESCRIPTOR pPropertyDataDescriptor,
        out uint pPropertySize);

    [DllImport("tdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint TdhGetProperty(
        IntPtr pEvent,
        uint TdhContextCount,
        IntPtr pTdhContext,
        uint PropertyDataCount,
        ref PROPERTY_DATA_DESCRIPTOR pPropertyDataDescriptor,
        uint PropertySize,
        IntPtr pBuffer);

    #endregion
}

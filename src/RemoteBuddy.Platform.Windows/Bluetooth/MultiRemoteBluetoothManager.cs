// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Concurrent;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Models;

namespace RemoteBuddy.Platform.Windows.Bluetooth;

/// <summary>Owns one BLE transport per remote and shares a single voice lease.</summary>
public sealed class MultiRemoteBluetoothManager : IBluetoothManager
{
    private sealed record ManagedRemote(
        WinRtBluetoothManager Remote,
        Action<ulong, bool, string> ConnectionStatusHandler,
        Action<ulong> DeviceInfoHandler,
        Action<ulong> BatteryHandler,
        Action<ulong, float> AudioLevelHandler,
        Action<ulong> VoiceButtonHandler,
        Action<ulong> VoiceStartedHandler,
        Action<ulong> VoiceEndedHandler,
        Action<ulong, string> AudioOutputFailedHandler);

    private readonly WinRtBluetoothManager _scanner = new();
    private readonly ConcurrentDictionary<ulong, ManagedRemote> _remotes = new();
    private readonly ConcurrentDictionary<ulong, float> _gainSettings = new();
    private readonly object _remotesLock = new();
    private readonly VoiceSessionArbiter _voice = new();
    private readonly Action<RemoteDevice> _scannerDiscoveredHandler;
    private readonly WinRtBluetoothConnectionWatcher _connectionWatcher = new();
    private readonly BluetoothAutoReconnectCoordinator _autoReconnect;
    private readonly Func<int>? _getVoiceAutoStopMinutes;
    // 本地语音识别引擎。为空时行为与原版完全一致；注入后下传给每个遥控器实例。
    // 引擎启动后才异步挂上，所以这里不是只读的。
    private Audio.LocalSpeechRecognizer? _speechRecognizer;
    private WinRtBluetoothManager? _lastVoiceOwner;
    private ulong _lastAddress;
    private int _disposed;

    public MultiRemoteBluetoothManager(
        Func<int>? getVoiceAutoStopMinutes = null,
        Audio.LocalSpeechRecognizer? speechRecognizer = null)
    {
        _getVoiceAutoStopMinutes = getVoiceAutoStopMinutes;
        _speechRecognizer = speechRecognizer;
        _scannerDiscoveredHandler = device => DeviceDiscovered?.Invoke(device);
        _scanner.DeviceDiscovered += _scannerDiscoveredHandler;
        _autoReconnect = new BluetoothAutoReconnectCoordinator(
            isDeviceReady: IsDeviceReady,
            isDeviceOsConnectedAsync: WinRtBluetoothConnectionWatcher.IsDeviceOsConnectedAsync,
            connectImplAsync: ConnectDirectAsync);
        _connectionWatcher.DeviceOsConnected += OnWatcherDeviceOsConnected;
        _connectionWatcher.DeviceOsDisconnected += OnWatcherDeviceOsDisconnected;
        _connectionWatcher.BluetoothRadioRestored += OnBluetoothRadioRestored;
    }

    private void OnWatcherDeviceOsConnected(ulong address, string reason)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _autoReconnect.OnOsDeviceConnected(address, reason);
    }

    private void OnWatcherDeviceOsDisconnected(ulong address)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _autoReconnect.OnOsDeviceDisconnected(address);
    }

    private void OnBluetoothRadioRestored()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _autoReconnect.NotifySystemResume();
    }

    private WinRtBluetoothManager? Current
    {
        get
        {
            if (_voice.Owner is { IsReady: true, IsConnected: true } owner)
                return owner;
            ulong lastAddr = Interlocked.Read(ref _lastAddress);
            if (lastAddr != 0 && _remotes.GetValueOrDefault(lastAddr)?.Remote is { IsReady: true, IsConnected: true } last)
                return last;
            return _remotes.Values.Select(e => e.Remote).FirstOrDefault(remote => remote.IsReady && remote.IsConnected);
        }
    }

    public bool IsScanning => _scanner.IsScanning;
    public bool IsConnected => Current != null;
    public bool IsReady => IsConnected;
    public bool IsStreaming => _voice.Owner?.IsStreaming == true;
    public BluetoothSessionState SessionState => _voice.Owner?.SessionState ?? BluetoothSessionState.Idle;
    public ulong VoiceDeviceAddress => _voice.Owner is { } owner
        ? _remotes.FirstOrDefault(pair => pair.Value.Remote == owner).Key : 0;
    public Action? CaptureVoiceAudioRelease(ulong address) =>
        _voice.Owner?.CaptureVoiceAudioRelease(address);

    // 本地语音识别：转发给当前持有语音的遥控器实例。
    // 识别缓冲挂在具体遥控器上，因此必须走语音归属者，而不是任意一个已连接设备。
    //
    // ★ 会话结束时仲裁器「先释放归属者、再发结束事件」，所以松手后那一刻
    // 当前归属者已经为空。这里回退到「本次会话开始时记下的归属者」，
    // 否则 RecognizeSpeech 永远返回空字符串——音频明明进来了却一个字都识别不出。
    public bool HasSpeechRecognizer => _speechRecognizer is not null;

    /// <summary>
    /// 把加载好的识别引擎挂上来。引擎要三秒才能初始化，所以启动时这里是空的，
    /// 等后台加载完再调用；已经连上的遥控器也要一并补上，否则那段缓冲收不到引擎。
    ///
    /// 返回值是换下来的旧引擎（第一次挂时为 null）。改热词必须重建引擎，
    /// 旧引擎里挂着上百 MB 的模型，调用方拿到后要负责释放。
    /// </summary>
    public Audio.LocalSpeechRecognizer? AttachSpeechRecognizer(Audio.LocalSpeechRecognizer recognizer)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        var previous = Interlocked.Exchange(ref _speechRecognizer, recognizer);
        foreach (var managed in _remotes.Values)
        {
            managed.Remote.AttachSpeechRecognizer(recognizer);
        }
        return ReferenceEquals(previous, recognizer) ? null : previous;
    }

    private WinRtBluetoothManager? ActiveVoiceOwner =>
        _voice.Owner ?? Volatile.Read(ref _lastVoiceOwner);

    public void ResetSpeechBuffer() => ActiveVoiceOwner?.ResetSpeechBuffer();

    public string RecognizeSpeech() => ActiveVoiceOwner?.RecognizeSpeech() ?? string.Empty;

    /// <summary>
    /// 松手那一刻取走当前会话的音频快照。归属者优先走仲裁器，
    /// 仲裁器已释放时退回本次会话开始时记下的归属者（同 <see cref="RecognizeSpeech"/>）。
    /// </summary>
    public ISpeechRecognition? CaptureSpeechRecognition() =>
        ActiveVoiceOwner?.CaptureSpeechRecognition() ?? _speechRecognizer?.CaptureRecognition();

    /// <summary>上一次识别为什么没出字。没有活跃会话时按「引擎没挂上」算。</summary>
    public SpeechEmptyReason LastSpeechEmptyReason =>
        ActiveVoiceOwner?.LastSpeechEmptyReason ?? SpeechEmptyReason.NoEngine;

    /// <summary>
    /// 识别引擎是否已经崩过。引擎实例是所有遥控器共用的，问谁都是同一个答案，
    /// 这里直接看自己持有的那一份，不依赖当前有没有活跃会话。
    /// </summary>
    public bool HasSpeechRecognizerFaulted => _speechRecognizer?.IsFaulted == true;

    public void ExtendVoiceSession() => ActiveVoiceOwner?.ExtendVoiceSession();

    public IReadOnlyCollection<ulong> ConnectedDeviceAddresses => _remotes
        .Where(pair => pair.Value.Remote is { IsReady: true, IsConnected: true })
        .Select(pair => pair.Key)
        .ToArray();
    public string ConnectedDeviceName => Current?.ConnectedDeviceName ?? string.Empty;
    public ulong ConnectedDeviceAddress => Current?.ConnectedDeviceAddress ?? 0;
    public Guid? ConnectedDeviceContainerId => Current?.ConnectedDeviceContainerId;
    public RemoteDeviceInformation? ConnectedDeviceInformation => Current?.ConnectedDeviceInformation;
    public float CurrentGain { get => Current?.CurrentGain ?? RemoteDevice.DefaultMicrophoneGain; set { if (Current is { } remote) remote.CurrentGain = value; } }
    public bool IsDeviceReady(ulong address) => _remotes.GetValueOrDefault(address)?.Remote is { IsReady: true, IsConnected: true };
    public Guid? GetDeviceContainerId(ulong address) => _remotes.GetValueOrDefault(address)?.Remote.ConnectedDeviceContainerId;
    public RemoteDeviceInformation? GetDeviceInformation(ulong address) => _remotes.GetValueOrDefault(address)?.Remote.ConnectedDeviceInformation;
    public int GetBatteryLevel(ulong address) => _remotes.GetValueOrDefault(address)?.Remote.GetBatteryLevel(address) ?? -1;
    public void SetDeviceVoiceSettings(RemoteDevice device)
    {
        if (device.BluetoothAddress == 0 || Volatile.Read(ref _disposed) != 0) return;
        lock (_remotesLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _gainSettings[device.BluetoothAddress] = device.Gain;
            if (_remotes.TryGetValue(device.BluetoothAddress, out var existing))
            {
                existing.Remote.CurrentGain = device.Gain;
            }
        }
    }

    public event Action<RemoteDevice>? DeviceDiscovered;
    public event Action<ulong, bool, string>? ConnectionStatusChanged;
    public event Action<ulong>? ConnectedDeviceInformationChanged;
    public event Action<ulong>? BatteryLevelChanged;
    public event Action<ulong, float>? AudioLevelChanged;
    public event Action<ulong>? VoiceButtonPressed;
    public event Action<ulong>? VoiceSessionStarted;
    public event Action<ulong>? VoiceSessionEnded;
    public event Action<ulong, string>? AudioOutputFailed;

    public void StartScanning() => _scanner.StartScanning();
    public void StopScanning() => _scanner.StopScanning();
    public Task DiscoverPairedRemotesAsync() => _scanner.DiscoverPairedRemotesAsync();
    public void StartScan() => StartScanning();
    public void StopScan() => StopScanning();

    private WinRtBluetoothManager GetOrCreate(ulong address)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_remotes.TryGetValue(address, out var fastExisting)) return fastExisting.Remote;

        lock (_remotesLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_remotes.TryGetValue(address, out var existing)) return existing.Remote;

            var remote = new WinRtBluetoothManager(_voice, _getVoiceAutoStopMinutes, _speechRecognizer);
            if (_gainSettings.TryGetValue(address, out float savedGain))
            {
                remote.CurrentGain = savedGain;
            }
            Action<ulong, bool, string> connHandler = (addr, connected, message) =>
            {
                ulong effective = addr != 0 ? addr : address;
                if (connected)
                    Interlocked.Exchange(ref _lastAddress, effective);
                else
                    Interlocked.CompareExchange(ref _lastAddress, 0, effective);
                _autoReconnect.OnConnectionStatusChanged(effective, connected);
                ConnectionStatusChanged?.Invoke(effective, connected, message);
            };
            Action<ulong> infoHandler = addr => ConnectedDeviceInformationChanged?.Invoke(addr != 0 ? addr : address);
            Action<ulong> batteryHandler = addr => BatteryLevelChanged?.Invoke(addr != 0 ? addr : address);
            Action<ulong, float> levelHandler = (addr, level) =>
            {
                if (_voice.Owner == remote) AudioLevelChanged?.Invoke(addr != 0 ? addr : address, level);
            };
            Action<ulong> buttonHandler = addr => VoiceButtonPressed?.Invoke(addr != 0 ? addr : address);
            Action<ulong> startedHandler = addr =>
            {
                // 会话结束时仲裁器会先释放归属者、再发结束事件，
                // 那时「当前归属者」已经是空的。识别缓冲挂在具体遥控器上，
                // 所以必须在这里记住本次会话的归属者，否则松手后识别永远拿不到音频。
                Volatile.Write(ref _lastVoiceOwner, remote);
                VoiceSessionStarted?.Invoke(addr != 0 ? addr : address);
            };
            Action<ulong> endedHandler = addr => VoiceSessionEnded?.Invoke(addr != 0 ? addr : address);
            Action<ulong, string> audioFailedHandler = (addr, reason) => AudioOutputFailed?.Invoke(addr != 0 ? addr : address, reason);

            remote.ConnectionStatusChanged += connHandler;
            remote.ConnectedDeviceInformationChanged += infoHandler;
            remote.BatteryLevelChanged += batteryHandler;
            remote.AudioLevelChanged += levelHandler;
            remote.VoiceButtonPressed += buttonHandler;
            remote.VoiceSessionStarted += startedHandler;
            remote.VoiceSessionEnded += endedHandler;
            remote.AudioOutputFailed += audioFailedHandler;

            _remotes[address] = new ManagedRemote(
                remote, connHandler, infoHandler, batteryHandler, levelHandler,
                buttonHandler, startedHandler, endedHandler, audioFailedHandler);
            return remote;
        }
    }

    private static void DetachAndDispose(ManagedRemote entry)
    {
        try
        {
            entry.Remote.Dispose();
        }
        finally
        {
            entry.Remote.ConnectionStatusChanged -= entry.ConnectionStatusHandler;
            entry.Remote.ConnectedDeviceInformationChanged -= entry.DeviceInfoHandler;
            entry.Remote.BatteryLevelChanged -= entry.BatteryHandler;
            entry.Remote.AudioLevelChanged -= entry.AudioLevelHandler;
            entry.Remote.VoiceButtonPressed -= entry.VoiceButtonHandler;
            entry.Remote.VoiceSessionStarted -= entry.VoiceStartedHandler;
            entry.Remote.VoiceSessionEnded -= entry.VoiceEndedHandler;
            entry.Remote.AudioOutputFailed -= entry.AudioOutputFailedHandler;
        }
    }

    private Task<bool> ConnectDirectAsync(ulong address)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromResult(false);
        return GetOrCreate(address).ConnectAsync(address);
    }

    public Task<bool> ConnectAsync(ulong address)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromResult(false);
        return _autoReconnect.ConnectAsync(address);
    }

    public void DisconnectDevice(ulong address)
    {
        _autoReconnect.MarkUserDisconnected(address);
        _remotes.GetValueOrDefault(address)?.Remote.Disconnect();
    }

    public void SetAutoReconnectTargets(IEnumerable<ulong> addresses)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _autoReconnect.SetTargets(addresses);
        if (_autoReconnect.HasTargets)
        {
            _connectionWatcher.EnsureStarted();
        }
    }

    public void NotifySystemResume()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_autoReconnect.HasTargets)
        {
            _connectionWatcher.EnsureStarted();
        }
        _autoReconnect.NotifySystemResume();
    }

    /// <summary>
    /// 冷启动后补一轮有界重连。开机时蓝牙栈刚上电、遥控器还在休眠，
    /// 启动流程里那一次连接几乎必然失败，失败之后原来没有任何重试。
    /// </summary>
    public void NotifyStartupReconnect()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_autoReconnect.HasTargets)
        {
            _connectionWatcher.EnsureStarted();
        }
        _autoReconnect.StartStartupSweep();
    }

    public void NotifyHidDeviceArrival(ulong? address = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _autoReconnect.NotifyHidDeviceArrival(address);
    }

    public void RemoveDevice(ulong address)
    {
        _autoReconnect.RemoveTarget(address);
        _gainSettings.TryRemove(address, out _);
        ManagedRemote? removed;
        lock (_remotesLock)
        {
            _remotes.TryRemove(address, out removed);
            Interlocked.CompareExchange(ref _lastAddress, 0, address);
        }
        if (removed != null)
        {
            DetachAndDispose(removed);
        }
    }

    public void Disconnect()
    {
        foreach (var entry in _remotes.Values) entry.Remote.Disconnect();
        Interlocked.Exchange(ref _lastAddress, 0);
    }

    public Task<bool> StartVoiceSessionAsync() => Current?.StartVoiceSessionAsync() ?? Task.FromResult(false);
    public Task<bool> StopVoiceSessionAsync() => _voice.Owner?.StopVoiceSessionAsync() ?? Task.FromResult(false);
    public Task<bool> StartVoiceSessionAsync(ulong address) => _remotes.GetValueOrDefault(address)?.Remote.StartVoiceSessionAsync() ?? Task.FromResult(false);
    public Task<bool> StopVoiceSessionAsync(ulong address)
    {
        var owner = _voice.Owner;
        return owner != null && ReferenceEquals(owner, _remotes.GetValueOrDefault(address)?.Remote)
            ? owner.StopVoiceSessionAsync()
            : Task.FromResult(false);
    }
    public Task<bool> ProbeButtonSourceAsync(Guid marker, ulong address) => _remotes.GetValueOrDefault(address)?.Remote.ProbeButtonSourceAsync(marker) ?? Task.FromResult(false);
    public EtwAttributeFilter GetEtwAttributeFilter(ulong address) => _remotes.GetValueOrDefault(address)?.Remote.ConnectedEtwAttributeFilter ?? default;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _connectionWatcher.DeviceOsConnected -= OnWatcherDeviceOsConnected;
        _connectionWatcher.DeviceOsDisconnected -= OnWatcherDeviceOsDisconnected;
        _connectionWatcher.BluetoothRadioRestored -= OnBluetoothRadioRestored;
        _connectionWatcher.Dispose();
        _autoReconnect.Dispose();

        ManagedRemote[] snapshot;
        lock (_remotesLock)
        {
            snapshot = _remotes.Values.ToArray();
            _remotes.Clear();
            Interlocked.Exchange(ref _lastAddress, 0);
        }

        _scanner.DeviceDiscovered -= _scannerDiscoveredHandler;
        _scanner.Dispose();
        foreach (var entry in snapshot) DetachAndDispose(entry);
    }
}

internal sealed class VoiceSessionArbiter
{
    private WinRtBluetoothManager? _owner;

    public WinRtBluetoothManager? Owner => Volatile.Read(ref _owner);

    public bool TryAcquire(WinRtBluetoothManager remote)
    {
        var prior = Interlocked.CompareExchange(ref _owner, remote, null);
        return prior == null;
    }

    public void Release(WinRtBluetoothManager remote) => Interlocked.CompareExchange(ref _owner, null, remote);
}

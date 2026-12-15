// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation;
using Windows.Security.Cryptography;
using RemoteBuddy.Core.Audio;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Core.Protocols;
using RemoteBuddy.Platform.Windows.Audio;

namespace RemoteBuddy.Platform.Windows.Bluetooth;

public sealed class WinRtBluetoothManager : IBluetoothManager
{
    private enum AudioWorkKind { Audio, Sync, Flush }

    private readonly record struct CanceledVoiceOpen(int ConnectionGeneration, int SessionGeneration, byte? SessionId, long ExpiresAtMs);

    private readonly record struct AudioWorkItem(
        AudioWorkKind Kind,
        int AudioGeneration,
        long PlaybackGeneration,
        byte[]? PooledBuffer,
        int Length,
        int FrameSize,
        float Gain,
        short Predictor,
        byte StepIndex,
        ushort FrameNumber,
        bool PrecededByDrop,
        TaskCompletionSource<bool>? Completion);

    private static readonly TimeSpan VoiceHandshakeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DeviceLookupTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan EtwLayoutTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MicOpenWriteTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AudioStartWaitTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan MicCloseWriteTimeout = TimeSpan.FromMilliseconds(1500);
    private const long NoAudioPacketTimeoutMs = 4000;

    private static readonly Guid DeviceInformationServiceUuid = new("0000180A-0000-1000-8000-00805F9B34FB");
    private static readonly Guid ModelNumberUuid = new("00002A24-0000-1000-8000-00805F9B34FB");
    private static readonly Guid FirmwareRevisionUuid = new("00002A26-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HardwareRevisionUuid = new("00002A27-0000-1000-8000-00805F9B34FB");
    private static readonly Guid SoftwareRevisionUuid = new("00002A28-0000-1000-8000-00805F9B34FB");
    private static readonly Guid ManufacturerNameUuid = new("00002A29-0000-1000-8000-00805F9B34FB");
    private static readonly Guid PnpIdUuid = new("00002A50-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HidServiceUuid = new("00001812-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryServiceUuid = new("0000180F-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryLevelUuid = new("00002A19-0000-1000-8000-00805F9B34FB");

    private readonly BluetoothLEAdvertisementWatcher _watcher;
    private BluetoothLEDevice? _connectedDevice;
    private GattDeviceService? _gattService;
    private GattCharacteristic? _txCharacteristic;
    private GattCharacteristic? _audioCharacteristic;
    private GattCharacteristic? _controlCharacteristic;
    private GattDeviceService? _batteryService;
    private GattCharacteristic? _batteryCharacteristic;
    private TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>? _batteryLevelChangedHandler;
    private int _batteryLevel = -1;

    private readonly ImaAdpcmDecoder _decoder = new();
    // 音频代次闸门：只负责防止上一段语音的残留音频串进下一段，不涉及任何声卡设备。
    private readonly Audio.AudioDispatchGate _audioPlayer = new();
    private readonly object _audioPlayerGate = new();
    private long _audioPlayerEpoch;
    // 本地语音识别引擎。为空时行为与原版完全一致；注入后解码结果会额外喂给它一份。
    // 引擎要三秒才能加载完，启动时先留空，就绪后再挂上，所以不是只读的。
    private Audio.LocalSpeechRecognizer? _speechRecognizer;
    private readonly ATVVFrameAccumulator _frameAccumulator = new();
    private readonly object _audioLock = new();
    private readonly PcmPostprocessor _postprocessor = new();
    private short[] _decodedBuffer = new short[1024];

    // ── 增益标定采集（仅诊断用，默认整条关闭）──
    // 设置环境变量 REMOTEBUDDY_GAIN_CAPTURE=目录 后启用。
    // 关键：采集的是「施加增益之前」的解码样本 —— 只有这个才能反推任意增益下的
    // 削波比例与识别效果；加了增益再采就已经失真，无法还原。
    private readonly string? _gainCaptureDirectory;
    private readonly List<short> _gainCaptureBuffer = new();
    private int _gainCaptureSessionIndex;
    private bool _gainCaptureLimitLogged;
    // 单次会话最多留十分钟原始音频（16kHz 单声道约 19MB）。
    // 不设上限的话，单次语音开满「最长时长」后这段缓冲会一直涨，标定用不着那么多。
    private const int GainCaptureMaximumSamples = 16_000 * 60 * 10;
    private readonly Channel<AudioWorkItem> _audioChannel = Channel.CreateBounded<AudioWorkItem>(
        new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private int _droppedAudioFrames;
    private readonly object _audioQueueLock = new();
    private int _pendingAudioGapGen = -1;
    private readonly Task _audioWorkerTask;

    private byte? _currentSessionId;
    private byte? _lastEndedSessionId;
    private long _lastEndedSessionTimeMs;
    private int _frameSize = 120;
    private ATVVCapabilities? _capabilities;
    private volatile BluetoothSessionState _sessionState = BluetoothSessionState.Idle;
    private CanceledVoiceOpen? _canceledVoiceOpen;
    private bool _voiceSessionStartedEmitted = false;
    private bool _audioStopReceived = false;
    private int _connectionGeneration = 0;
    private int _sessionGeneration = 0;
    private int _audioGeneration = 0;
    private long _receivedAudioFrames;
    private int _decoderAudioGeneration = -1;
    private volatile bool _lowNibbleFirst;
    private int _activeOpeningOperationId = 0;
    private long _deviceAddress = 0;
    private long _lastAudioPacketTimeMs = 0;
    private long _sessionStartedTimeMs = 0;
    private int _disposed = 0;
    private CancellationTokenSource? _connectionCts;
    private TaskCompletionSource<ATVVCapabilities?>? _capabilitiesTcs;
    private TaskCompletionSource<bool>? _audioStartTcs;
    private TaskCompletionSource<bool>? _audioStopTcs;
    private System.Threading.Timer? _keepaliveTimer;
    private System.Threading.Timer? _sessionWatchdogTimer;
    private readonly G9N9NSmartToggleSession _smartToggle = new();
    private System.Threading.Timer? _smartToggleReopenTimer;
    private readonly object _stateLock = new();
    private readonly Queue<Action> _voiceNotifications = new();
    private bool _publishingVoiceNotifications;

    public event Action<RemoteDevice>? DeviceDiscovered;
    public event Action<ulong, bool, string>? ConnectionStatusChanged;
    public event Action<ulong>? ConnectedDeviceInformationChanged;
    public event Action<ulong, float>? AudioLevelChanged;
    public event Action<ulong>? VoiceSessionStarted;
    public event Action<ulong>? VoiceSessionEnded;
    public event Action<ulong>? VoiceButtonPressed;
    public event Action<ulong, string>? AudioOutputFailed;

    private ulong CurrentEventAddress => _connectedDevice?.BluetoothAddress ?? (ulong)Volatile.Read(ref _deviceAddress);

    public bool IsScanning => _watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started;
    public bool IsConnected => _connectedDevice != null && _connectedDevice.ConnectionStatus == BluetoothConnectionStatus.Connected;
    public bool IsReady { get; private set; }
    public bool IsStreaming => _sessionState == BluetoothSessionState.Streaming;

    public Action? CaptureVoiceAudioRelease(ulong address)
    {
        if (!IsStreaming || (address != 0 && address != CurrentEventAddress)) return null;
        long generation = _audioPlayer.Generation;
        return () => _audioPlayer.AllowDispatch(generation);
    }
    public float CurrentGain { get; set; } = RemoteDevice.DefaultMicrophoneGain;
    public BluetoothSessionState SessionState => _sessionState;
    internal string? ConnectedDeviceNameOverride { get; set; }
    public string ConnectedDeviceName => ConnectedDeviceNameOverride ?? _connectedDevice?.Name ?? string.Empty;
    public ulong ConnectedDeviceAddress => _connectedDevice?.BluetoothAddress ?? 0;
    public Guid? ConnectedDeviceContainerId { get; private set; }
    public RemoteDeviceInformation? ConnectedDeviceInformation { get; private set; }
    public EtwAttributeFilter ConnectedEtwAttributeFilter { get; private set; }

    public event Action<ulong>? BatteryLevelChanged;

    public int GetBatteryLevel(ulong address)
    {
        lock (_stateLock)
        {
            if (address == 0 || _connectedDevice == null || _connectedDevice.BluetoothAddress != address) return -1;
            return _batteryLevel;
        }
    }

    internal async Task<bool> ProbeButtonSourceAsync(Guid marker)
    {
        BluetoothLEDevice? device;
        int capturedConnGen;
        CancellationToken connToken;
        lock (_stateLock)
        {
            device = _connectedDevice;
            capturedConnGen = _connectionGeneration;
            connToken = _connectionCts?.Token ?? CancellationToken.None;
        }
        if (device == null) return false;

        bool IsStillCurrent()
        {
            lock (_stateLock)
            {
                return capturedConnGen == _connectionGeneration && ReferenceEquals(_connectedDevice, device);
            }
        }

        try
        {
            // Give ETW trace session 150ms to attach to driver buffers
            await Task.Delay(150, connToken).ConfigureAwait(false);
            if (!IsStillCurrent()) return false;

            AppLogger.Info($"ETW GATT probe submitted: addr=0x{device.BluetoothAddress:X12}, attempt=1, cache=Uncached", "BluetoothManager");
            var result = await device.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
            AppLogger.Info($"ETW GATT probe completed: addr=0x{device.BluetoothAddress:X12}, attempt=1, status={result.Status}, services={result.Services.Count}, protocolError={result.ProtocolError}", "BluetoothManager");
            foreach (var service in result.Services) service.Dispose();
            if (IsTrafficEvidence(result)) return true;

            await Task.Delay(250, connToken).ConfigureAwait(false);
            if (!IsStillCurrent()) return false;

            AppLogger.Info($"ETW GATT probe submitted: addr=0x{device.BluetoothAddress:X12}, attempt=2, cache=Uncached", "BluetoothManager");
            var retryResult = await device.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
            AppLogger.Info($"ETW GATT probe completed: addr=0x{device.BluetoothAddress:X12}, attempt=2, status={retryResult.Status}, services={retryResult.Services.Count}, protocolError={retryResult.ProtocolError}", "BluetoothManager");
            foreach (var service in retryResult.Services) service.Dispose();
            return IsTrafficEvidence(retryResult);
        }
        catch (OperationCanceledException)
        {
            AppLogger.Debug("Chromecast button source query cancelled on disconnect", "BluetoothManager");
        }
        catch (ObjectDisposedException)
        {
            AppLogger.Debug("Chromecast button source query skipped on disposed device", "BluetoothManager");
        }
        catch (Exception ex) when (!IsStillCurrent())
        {
            AppLogger.Debug($"Chromecast button source query stopped after disconnect: {ex.Message}", "BluetoothManager");
        }
        catch (Exception ex)
        {
            AppLogger.Info($"Chromecast button source query failed: {ex.Message}", "BluetoothManager");
        }

        return false;
    }

    /// <summary>
    /// 这次 GATT 查询能不能算「确实和遥控器通了一次话」的证据。
    ///
    /// ⚠️ 只看 Status == Success 是不够的，这是踩过的坑：
    /// 拿一个遥控器根本没有的 UUID 去查，Windows 会直接回 Success 且
    /// Services.Count == 0 —— 中间没有发出任何 ATT 请求，无线链路上
    /// 什么都没有发生。以前把这当成「确认有 BLE 流量」，于是下游的
    /// 「ETW 静默」判定被误触发，用户明明什么都没按就收到「没收到遥控器
    /// 按键信号，重启电脑」的横幅。
    ///
    /// 只有真的取回到服务（Count > 0）才说明确实发起了 ATT 交互，
    /// 驱动侧必然产生报文，这才配当「有流量」的证据。
    /// </summary>
    private static bool IsTrafficEvidence(GattDeviceServicesResult result) =>
        result.Status == GattCommunicationStatus.Success && result.Services.Count > 0;

    public void StartScan() => StartScanning();
    public void StopScan() => StopScanning();

    private readonly VoiceSessionArbiter? _voiceArbiter;
    private readonly Func<int>? _getVoiceAutoStopMinutes;

    public WinRtBluetoothManager() : this(null) { }

    internal WinRtBluetoothManager(
        VoiceSessionArbiter? voiceArbiter,
        Func<int>? getVoiceAutoStopMinutes = null,
        Audio.LocalSpeechRecognizer? speechRecognizer = null)
    {
        _voiceArbiter = voiceArbiter;
        _getVoiceAutoStopMinutes = getVoiceAutoStopMinutes;
        // 音频线程会读这个字段，跟 AttachSpeechRecognizer 用同一套可见性写法。
        Volatile.Write(ref _speechRecognizer, speechRecognizer);

        // 增益标定采集开关：仅在显式设置环境变量时启用，平时整条逻辑不执行。
        string? captureDirectory = Environment.GetEnvironmentVariable("REMOTEBUDDY_GAIN_CAPTURE");
        if (!string.IsNullOrWhiteSpace(captureDirectory))
        {
            try
            {
                Directory.CreateDirectory(captureDirectory);
                _gainCaptureDirectory = captureDirectory;
                AppLogger.Info($"增益标定采集已开启，输出目录：{captureDirectory}", "BluetoothManager");
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"增益标定采集目录创建失败，采集不启用：{ex.Message}", "BluetoothManager");
            }
        }

        _audioWorkerTask = Task.Run(ProcessAudioChannelAsync);
        _watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };
        _watcher.Received += OnAdvertisementReceived;
    }

    public void StartScanning()
    {
        try
        {
            AppLogger.Info("Starting Bluetooth LE advertisement scan...", "BluetoothManager");
            _watcher.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Failed to start Bluetooth LE scan", ex, "BluetoothManager");
        }
    }

    public async Task DiscoverPairedRemotesAsync()
    {
        try
        {
            var devices = await global::Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                BluetoothLEDevice.GetDeviceSelectorFromPairingState(true));
            foreach (var info in devices)
            {
                if (!G9N9NProtocol.IsCandidate(info.Name)) continue;
                using var device = await BluetoothLEDevice.FromIdAsync(info.Id);
                if (device == null) continue;
                AppLogger.Info($"Found paired remote: '{info.Name}' (0x{device.BluetoothAddress:X12}), OS status={device.ConnectionStatus}", "BluetoothManager");
                var modelType = G9N9NProtocol.DetectModelType(info.Name);
                DeviceDiscovered?.Invoke(new RemoteDevice
                {
                    Id = device.BluetoothAddress.ToString("X"),
                    BluetoothAddress = device.BluetoothAddress,
                    // 系统名（"Chromecast Remote"）不往界面带，统一叫谷歌遥控器。
                    Name = RemoteDevice.NormalizeDisplayName(info.Name, modelType),
                    ModelType = modelType,
                    Mappings = RemoteDevice.CreateDefaultMappings(modelType)
                });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Failed to enumerate paired remotes", ex, "BluetoothManager");
        }
    }

    public void StopScanning()
    {
        try
        {
            AppLogger.Info("Stopping Bluetooth LE advertisement scan...", "BluetoothManager");
            _watcher.Stop();
        }
        catch (Exception ex)
        {
            AppLogger.Error("Failed to stop Bluetooth LE scan", ex, "BluetoothManager");
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        string name = args.Advertisement.LocalName;
        if (string.IsNullOrWhiteSpace(name)) return;

        if (G9N9NProtocol.IsCandidate(name))
        {
            AppLogger.Info($"Discovered candidate remote: '{name}' (Address: 0x{args.BluetoothAddress:X12}, RSSI: {args.RawSignalStrengthInDBm} dBm)", "BluetoothManager");
            var modelType = G9N9NProtocol.DetectModelType(name);
            var device = new RemoteDevice
            {
                Id = args.BluetoothAddress.ToString("X"),
                BluetoothAddress = args.BluetoothAddress,
                Name = RemoteDevice.NormalizeDisplayName(name, modelType),
                ModelType = modelType,
                Mappings = RemoteDevice.CreateDefaultMappings(modelType),
                IsConnected = false
            };
            DeviceDiscovered?.Invoke(device);
        }
    }

    public Task<bool> ConnectAsync(ulong bluetoothAddress) => ConnectAsync(bluetoothAddress, VoiceHandshakeTimeout,
        token => AwaitWinRtOperationAsync(() => BluetoothLEDevice.FromBluetoothAddressAsync(bluetoothAddress),
            token, lateDevice => lateDevice?.Dispose()));

    internal async Task<bool> ConnectAsync(ulong bluetoothAddress, TimeSpan handshakeTimeout,
        Func<CancellationToken, Task<BluetoothLEDevice>> acquireDevice)
    {
        AppLogger.Info($"ConnectAsync initiated for BluetoothAddress: 0x{bluetoothAddress:X12}", "BluetoothManager");
        Disconnect();

        int targetConnGen;
        CancellationToken connToken;
        lock (_stateLock)
        {
            targetConnGen = ++_connectionGeneration;
            _activeOpeningOperationId++;
            _capabilities = null;
            _connectionCts?.Dispose();
            _connectionCts = new CancellationTokenSource();
            connToken = _connectionCts.Token;
            Volatile.Write(ref _deviceAddress, (long)bluetoothAddress);
        }

        void CleanupAttempt() => Disconnect(string.Empty, expectedConnectionGeneration: targetConnGen);

        using var handshakeDeadline = CancellationTokenSource.CreateLinkedTokenSource(connToken);
        handshakeDeadline.CancelAfter(handshakeTimeout);
        CancellationToken handshakeToken = handshakeDeadline.Token;
        GattDeviceService? unownedAtvvService = null;
        try
        {
            var device = await acquireDevice(handshakeToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    device?.Dispose();
                    return false;
                }

                if (device == null)
                {
                    AppLogger.Error($"BluetoothLEDevice.FromBluetoothAddressAsync returned null for 0x{bluetoothAddress:X12}", component: "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "无法获取蓝牙设备");
                    return false;
                }

                _connectedDevice = device;
                _connectedDevice.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            }

            AppLogger.Info($"Device object obtained: '{device.Name}' ({device.DeviceId}), status: {device.ConnectionStatus}", "BluetoothManager");

            // Discover Service
            var servicesResult = await AwaitWinRtOperationAsync(() => device.GetGattServicesForUuidAsync(ATVVProtocol.ServiceUuid),
                handshakeToken, DisposeServices).ConfigureAwait(false);
            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                bool stale;
                lock (_stateLock) stale = targetConnGen != _connectionGeneration;
                if (!stale)
                {
                    foreach (var s in servicesResult.Services)
                    {
                        try { s.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                    }
                    servicesResult = await AwaitWinRtOperationAsync(
                        () => device.GetGattServicesForUuidAsync(ATVVProtocol.ServiceUuid, BluetoothCacheMode.Uncached),
                        handshakeToken, DisposeServices).ConfigureAwait(false);
                }
            }

            GattDeviceService? service = null;
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    foreach (var s in servicesResult.Services)
                    {
                        try { s.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                    }
                    return false;
                }

                if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
                {
                    foreach (var s in servicesResult.Services)
                    {
                        try { s.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                    }
                    AppLogger.Error($"Failed to discover ATVV GATT service {ATVVProtocol.ServiceUuid}: Status={servicesResult.Status}, Count={servicesResult.Services.Count}", component: "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "未找到语音服务 (ATVV)");
                    return false;
                }

                service = unownedAtvvService = servicesResult.Services[0];
                for (int i = 1; i < servicesResult.Services.Count; i++)
                {
                    try { servicesResult.Services[i].Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                }
            }

            var charsResult = await AwaitWinRtOperationAsync(service.GetCharacteristicsAsync, handshakeToken).ConfigureAwait(false);
            if (charsResult.Status != GattCommunicationStatus.Success)
            {
                bool stale;
                lock (_stateLock) stale = targetConnGen != _connectionGeneration;
                if (!stale)
                {
                    charsResult = await AwaitWinRtOperationAsync(
                        () => service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached), handshakeToken).ConfigureAwait(false);
                }
            }
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    return false;
                }

                if (charsResult.Status != GattCommunicationStatus.Success)
                {
                    AppLogger.Error($"Failed to discover ATVV characteristics: Status={charsResult.Status}", component: "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "获取服务特征失败");
                    return false;
                }
            }

            GattCharacteristic? tx = null;
            GattCharacteristic? audio = null;
            GattCharacteristic? control = null;

            foreach (var ch in charsResult.Characteristics)
            {
                if (ch.Uuid == ATVVProtocol.TransmitUuid) tx = ch;
                else if (ch.Uuid == ATVVProtocol.AudioUuid) audio = ch;
                else if (ch.Uuid == ATVVProtocol.ControlUuid) control = ch;
            }

            if (tx == null || audio == null || control == null)
            {
                AppLogger.Error($"Missing required ATVV characteristics: TX={(tx != null)}, Audio={(audio != null)}, Control={(control != null)}", component: "BluetoothManager");
                lock (_stateLock)
                {
                    if (targetConnGen == _connectionGeneration)
                    {
                        CleanupAttempt();
                        ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "缺少必要的 ATVV 特征");
                    }
                }
                return false;
            }

            bool isChromecast = G9N9NProtocol.IsCandidate(device.Name);
            var capabilitiesTcs = new TaskCompletionSource<ATVVCapabilities?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    return false;
                }

                _gattService = service;
                unownedAtvvService = null;
                _txCharacteristic = tx;
                _audioCharacteristic = audio;
                _controlCharacteristic = control;
                _capabilitiesTcs = capabilitiesTcs;
                _lowNibbleFirst = device.Name.Contains("arn9", StringComparison.OrdinalIgnoreCase);

                // Listen before enabling notifications and publish the handlers
                // under the same lock used by disconnect to unregister them.
                audio.ValueChanged += OnAudioValueChanged;
                control.ValueChanged += OnControlValueChanged;
            }

            // Keep the DIS model check before audio setup for Xiaomi ARN9 decoding.
            var information = new RemoteDeviceInformation(bluetoothAddress);
            if (!isChromecast)
            {
                using var modelDeadline = CancellationTokenSource.CreateLinkedTokenSource(handshakeToken);
                modelDeadline.CancelAfter(TimeSpan.FromMilliseconds(750));
                information = await ReadDeviceInformationAsync(device, information, includeHardwareDetails: false,
                    cancellationToken: modelDeadline.Token).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (targetConnGen != _connectionGeneration) return false;
                    if (information.ModelNumber?.Contains("ARN9", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        _lowNibbleFirst = true;
                        AppLogger.Info("Detected ARN9 hardware model via DIS (LowNibbleFirst=true)", "BluetoothManager");
                    }
                }
            }

            if (isChromecast)
            {
                // Read the protocol-critical version before accepting voice events. Other
                // device details remain asynchronous so they don't delay connection readiness.
                using var versionDeadline = CancellationTokenSource.CreateLinkedTokenSource(handshakeToken);
                versionDeadline.CancelAfter(TimeSpan.FromMilliseconds(750));
                information = await ReadDeviceInformationAsync(device, information, includeHardwareDetails: false,
                    pnpOnly: true, cancellationToken: versionDeadline.Token).ConfigureAwait(false);
                if (information.ProductVersion == null &&
                    Input.HidDeviceReader.FindBestDevice(bluetoothAddress) is
                        { VendorId: G9N9NProtocol.VendorId, ProductId: G9N9NProtocol.ProductId, VersionNumber: > 0 } hid)
                {
                    information = information with { ProductVersion = hid.VersionNumber };
                }

                lock (_stateLock)
                {
                    if (targetConnGen != _connectionGeneration) return false;
                    ConnectedDeviceInformation = information;
                }
            }

            // Subscribe notifications
            var audioStatus = await AwaitWinRtOperationAsync(() => audio.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify), handshakeToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    return false;
                }

                if (audioStatus != GattCommunicationStatus.Success)
                {
                    AppLogger.Error($"Failed to subscribe to Audio notifications: Status={audioStatus}", component: "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "订阅音频通知失败");
                    return false;
                }
            }

            var controlStatus = await AwaitWinRtOperationAsync(() => control.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify), handshakeToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    return false;
                }

                if (controlStatus != GattCommunicationStatus.Success)
                {
                    AppLogger.Error($"Failed to subscribe to Control notifications: Status={controlStatus}", component: "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "订阅控制通知失败");
                    return false;
                }
            }

            // Negotiate capabilities before declaring ready
            byte[] getCaps = ATVVProtocol.BuildGetCapabilities();
            var writeStatus = await WriteCharacteristicWithTimeoutAsync(tx, getCaps, TimeSpan.FromSeconds(3), handshakeToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    return false;
                }

                if (writeStatus != GattCommunicationStatus.Success)
                {
                    AppLogger.Error($"Failed to write ATVV GetCapabilities command: Status={writeStatus}", component: "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "下发能力协商命令失败");
                    return false;
                }
            }

            AppLogger.Info(
                $"ATVV GetCapabilities sent, awaiting remote response... (txProps={tx.CharacteristicProperties}, writeOption={SelectWriteOption(tx.CharacteristicProperties)})",
                "BluetoothManager");
            var completedTask = await Task.WhenAny(capabilitiesTcs.Task, Task.Delay(5000, handshakeToken)).ConfigureAwait(false);
            handshakeToken.ThrowIfCancellationRequested();
            ATVVCapabilities? capabilities;
            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    return false;
                }

                capabilities = completedTask == capabilitiesTcs.Task ? capabilitiesTcs.Task.Result : null;
                if (capabilities == null)
                {
                    AppLogger.Warn("ATVV capabilities negotiation timed out or failed 16kHz validation", "BluetoothManager");
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "能力协商超时或不支持 16kHz 编码");
                    return false;
                }
            }

            // Retrieve ContainerId for device matching
            Guid? foundContainerId = null;
            try
            {
                using var lookupDeadline = CancellationTokenSource.CreateLinkedTokenSource(connToken);
                lookupDeadline.CancelAfter(DeviceLookupTimeout);
                var devInfo = await AwaitWinRtOperationAsync(
                    () => global::Windows.Devices.Enumeration.DeviceInformation.CreateFromIdAsync(
                        device.DeviceId,
                        new[] { "System.Devices.Aep.ContainerId" },
                        global::Windows.Devices.Enumeration.DeviceInformationKind.AssociationEndpoint),
                    lookupDeadline.Token).ConfigureAwait(false);
                if (devInfo != null && devInfo.Properties.TryGetValue("System.Devices.Aep.ContainerId", out object? cObj) && cObj is Guid guidVal && guidVal != Guid.Empty)
                {
                    foundContainerId = guidVal;
                }
            }
            // 容器 ID 查不到就留给下面用 Raw Input 的解析兜底；这一步只是尝试，失败不影响按地址匹配。
            catch { }

            connToken.ThrowIfCancellationRequested();
            if (!foundContainerId.HasValue)
            {
                foundContainerId = Input.RawInputReceiver.GetDeviceContainerId(device.DeviceId);
            }

            EtwAttributeFilter discoveredFilter = default;
            if (isChromecast)
            {
                using var layoutDeadline = CancellationTokenSource.CreateLinkedTokenSource(connToken);
                layoutDeadline.CancelAfter(EtwLayoutTimeout);
                discoveredFilter = await DiscoverChromecastAttributeFilterAsync(
                    device,
                    service,
                    tx.AttributeHandle,
                    audio.AttributeHandle,
                    control.AttributeHandle,
                    layoutDeadline.Token).ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (targetConnGen != _connectionGeneration)
                {
                    // Stale connection attempt superseded while querying ContainerId
                    return false;
                }

                ConnectedDeviceContainerId = foundContainerId;
                if (isChromecast)
                    ConnectedEtwAttributeFilter = discoveredFilter;
                information = information with { VoiceCapabilities = capabilities };
                ConnectedDeviceInformation = information;
                IsReady = true;
            }

            AppLogger.Info($"Bluetooth remote connected and ready: '{device.Name}', addr=0x{bluetoothAddress:X12}, FrameSize={_frameSize}, ContainerId={ConnectedDeviceContainerId}", "BluetoothManager");
            ConnectionStatusChanged?.Invoke(bluetoothAddress, true, device.Name);
            _ = LoadRemoteHardwareDetailsAsync(device, targetConnGen, information);
            _ = LoadBatteryLevelAsync(device, targetConnGen);
            return true;
        }
        catch (OperationCanceledException) when (connToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            AppLogger.Warn($"Timed out negotiating Bluetooth connection for 0x{bluetoothAddress:X12}", "BluetoothManager");
            Disconnect("蓝牙语音服务协商超时", expectedConnectionGeneration: targetConnGen, reportAttemptFailure: true);
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Exception during ConnectAsync for 0x{bluetoothAddress:X12}", ex, "BluetoothManager");
            lock (_stateLock)
            {
                if (targetConnGen == _connectionGeneration)
                {
                    CleanupAttempt();
                    ConnectionStatusChanged?.Invoke(bluetoothAddress, false, "连接异常: " + ex.Message);
                }
            }
            return false;
        }
        finally
        {
            try { unownedAtvvService?.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
        }
    }

    private static async Task<EtwAttributeFilter> DiscoverChromecastAttributeFilterAsync(
        BluetoothLEDevice device,
        GattDeviceService activeAtvvService,
        ushort txHandle,
        ushort audioHandle,
        ushort controlHandle,
        CancellationToken cancellationToken)
    {
        ushort[] rawPriority = new ushort[] { txHandle, audioHandle, controlHandle }
            .Where(h => h != 0)
            .Distinct()
            .OrderBy(h => h)
            .ToArray();
        ushort[] fallbackExcluded = ExpandHandlePairs(rawPriority);

        void ReleaseLayoutServices(GattDeviceServicesResult result)
        {
            foreach (var service in result.Services)
            {
                try
                {
                    // Cached WinRT instances can be shared with the active subscriptions.
                    if (!ReferenceEquals(service, activeAtvvService) && service.Uuid != ATVVProtocol.ServiceUuid)
                        service.Dispose();
                }
                catch { /* 清理路径：失败可忽略 */ }
            }
        }

        try
        {
            var servicesResult = await AwaitWinRtOperationAsync(() => device.GetGattServicesAsync(BluetoothCacheMode.Cached),
                cancellationToken, ReleaseLayoutServices).ConfigureAwait(false);
            try
            {
                if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
                {
                    AppLogger.Info(
                        $"G9N9N GATT layout discovery unavailable for 0x{device.BluetoothAddress:X12}: Status={servicesResult.Status}, Count={servicesResult.Services.Count}; falling back to priority exclusions [{string.Join(", ", fallbackExcluded.Select(h => $"0x{h:X4}"))}]",
                        "BluetoothManager");
                    return new EtwAttributeFilter(0, 0, fallbackExcluded);
                }

                bool hasHidService = servicesResult.Services.Any(svc => svc.Uuid == HidServiceUuid);
                var services = new List<(Guid ServiceUuid, ushort StartHandle)>(servicesResult.Services.Count);
                var nonHidHandles = new List<ushort>();
                foreach (var svc in servicesResult.Services)
                {
                    services.Add((svc.Uuid, svc.AttributeHandle));
                    // Only scan extra services when HID 0x1812 is absent; otherwise HID bounds + ATVV exclusions suffice.
                    if (hasHidService || ReferenceEquals(svc, activeAtvvService) || svc.Uuid == ATVVProtocol.ServiceUuid || svc.Uuid == HidServiceUuid)
                    {
                        continue;
                    }

                    try
                    {
                        var charsResult = await AwaitWinRtOperationAsync(
                            () => svc.GetCharacteristicsAsync(BluetoothCacheMode.Cached), cancellationToken).ConfigureAwait(false);
                        if (charsResult.Status == GattCommunicationStatus.Success)
                        {
                            foreach (var ch in charsResult.Characteristics)
                            {
                                if (ch.AttributeHandle != 0)
                                {
                                    nonHidHandles.Add(ch.AttributeHandle);
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        AppLogger.Debug($"Non-HID characteristic scan skipped for service {svc.Uuid}: {ex.Message}", "BluetoothManager");
                    }
                }

                var filter = BuildEtwAttributeFilter(services, rawPriority, nonHidHandles, out string summary);
                AppLogger.Info($"G9N9N GATT layout for 0x{device.BluetoothAddress:X12}: {summary}", "BluetoothManager");
                return filter;
            }
            finally
            {
                ReleaseLayoutServices(servicesResult);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Info(
                $"G9N9N GATT layout discovery did not complete: {ex.Message}; falling back to priority exclusions [{string.Join(", ", fallbackExcluded.Select(h => $"0x{h:X4}"))}]",
                "BluetoothManager");
            return new EtwAttributeFilter(0, 0, fallbackExcluded);
        }
    }

    private static ushort[] ExpandHandlePairs(IEnumerable<ushort> handles)
    {
        var expanded = new SortedSet<ushort>();
        foreach (ushort h in handles)
        {
            if (h == 0) continue;
            expanded.Add(h);
            if (h < ushort.MaxValue) expanded.Add((ushort)(h + 1));
        }
        return expanded.ToArray();
    }

    internal static EtwAttributeFilter BuildEtwAttributeFilter(
        IReadOnlyList<(Guid ServiceUuid, ushort StartHandle)> services,
        IReadOnlyCollection<ushort> priorityExcludedHandles,
        IReadOnlyCollection<ushort> nonHidCharacteristicHandles,
        out string summary)
    {
        var sorted = services
            .Where(s => s.StartHandle > 0)
            .Distinct()
            .OrderBy(s => s.StartHandle)
            .ToArray();

        ushort hidStart = 0;
        ushort hidEnd = 0;
        ushort atvvStart = 0;
        ushort atvvEnd = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            ushort end = (i + 1 < sorted.Length && sorted[i + 1].StartHandle > sorted[i].StartHandle)
                ? (ushort)(sorted[i + 1].StartHandle - 1)
                : ushort.MaxValue;
            if (sorted[i].ServiceUuid == HidServiceUuid && hidStart == 0)
            {
                hidStart = sorted[i].StartHandle;
                hidEnd = end;
            }
            else if (sorted[i].ServiceUuid == ATVVProtocol.ServiceUuid && atvvStart == 0)
            {
                atvvStart = sorted[i].StartHandle;
                atvvEnd = end;
            }
        }

        bool hasHidRange = hidStart > 0 && hidEnd >= hidStart;
        var excluded = new SortedSet<ushort>();
        foreach (ushort handle in priorityExcludedHandles)
        {
            if (handle == 0) continue;
            excluded.Add(handle);
            if (handle < ushort.MaxValue) excluded.Add((ushort)(handle + 1));
        }

        if (atvvStart > 0 && atvvEnd >= atvvStart && (atvvEnd - atvvStart) < 32)
        {
            for (uint h = atvvStart; h <= atvvEnd; h++)
            {
                excluded.Add((ushort)h);
            }
        }

        foreach (ushort handle in nonHidCharacteristicHandles.Where(h => h != 0).Distinct().OrderBy(h => h))
        {
            foreach (ushort candidate in handle < ushort.MaxValue
                ? new ushort[] { handle, (ushort)(handle + 1) }
                : new ushort[] { handle })
            {
                if (hasHidRange && (candidate < hidStart || candidate > hidEnd)) continue;
                if (excluded.Count >= 32) break;
                excluded.Add(candidate);
            }
            if (excluded.Count >= 32) break;
        }

        var serviceSummaries = new List<string>(sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            ushort end = (i + 1 < sorted.Length && sorted[i + 1].StartHandle > sorted[i].StartHandle)
                ? (ushort)(sorted[i + 1].StartHandle - 1)
                : ushort.MaxValue;
            serviceSummaries.Add($"{FormatServiceUuid(sorted[i].ServiceUuid)}@0x{sorted[i].StartHandle:X4}..0x{end:X4}");
        }

        ushort[] excludedArray = excluded.ToArray();
        summary =
            $"hidRange={(hasHidRange ? $"0x{hidStart:X4}..0x{hidEnd:X4}" : "none")}, " +
            $"excluded=[{string.Join(", ", excludedArray.Select(h => $"0x{h:X4}"))}], " +
            $"services=[{string.Join(", ", serviceSummaries)}]";

        return new EtwAttributeFilter(hidStart, hidEnd, excludedArray);
    }

    private static string FormatServiceUuid(Guid uuid)
    {
        string formatted = uuid.ToString("D");
        if (formatted.StartsWith("0000", StringComparison.OrdinalIgnoreCase) &&
            formatted.EndsWith("-0000-1000-8000-00805f9b34fb", StringComparison.OrdinalIgnoreCase))
        {
            return "0x" + formatted.Substring(4, 4).ToUpperInvariant();
        }
        return formatted;
    }

    private async Task LoadRemoteHardwareDetailsAsync(BluetoothLEDevice device, int generation, RemoteDeviceInformation information)
    {
        var updated = await ReadDeviceInformationAsync(device, information, includeHardwareDetails: true).ConfigureAwait(false);
        lock (_stateLock)
        {
            if (generation != _connectionGeneration) return;
            if (updated != information) ConnectedDeviceInformation = updated;
        }

        AppLogger.Info(
            $"Bluetooth remote hardware: addr=0x{updated.BluetoothAddress:X12}, model='{updated.ModelNumber ?? "unavailable"}', firmware='{updated.FirmwareRevision ?? "unavailable"}', softwareRev='{updated.SoftwareRevision ?? "unavailable"}', hardwareRev='{updated.HardwareRevision ?? "unavailable"}', manufacturer='{updated.ManufacturerName ?? "unavailable"}', pnp='{updated.VendorProductId ?? "unavailable"}', pnpVersion='{updated.HidVersionText ?? "unavailable"}', voiceProtocol='{updated.VoiceProtocol ?? "unavailable"}'",
            "BluetoothManager");
        if (updated == information) return;

        ConnectedDeviceInformationChanged?.Invoke(updated.BluetoothAddress);
    }

    /// <summary>
    /// Reads the standard GATT Battery Service (0x180F/0x2A19) once and keeps listening for
    /// notifications so the device page reflects the remote's own battery gauge.
    /// Failures are expected on remotes without the service and only logged at info level.
    /// </summary>
    private async Task LoadBatteryLevelAsync(BluetoothLEDevice device, int generation)
    {
        GattDeviceService? unownedService = null;
        try
        {
            var services = await device.GetGattServicesForUuidAsync(BatteryServiceUuid).AsTask().ConfigureAwait(false);
            if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
            {
                DisposeServices(services);
                if (!IsCurrentConnection(device, generation)) return;
                services = await device.GetGattServicesForUuidAsync(BatteryServiceUuid, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
            }

            if (services.Status != GattCommunicationStatus.Success || services.Services.Count == 0)
            {
                DisposeServices(services);
                AppLogger.Info($"Battery service unavailable on '{device.Name}': Status={services.Status}", "BluetoothManager");
                return;
            }

            var service = unownedService = services.Services[0];
            for (int i = 1; i < services.Services.Count; i++)
            {
                try { services.Services[i].Dispose(); } catch { /* 清理路径：失败可忽略 */ }
            }

            var chars = await service.GetCharacteristicsForUuidAsync(BatteryLevelUuid).AsTask().ConfigureAwait(false);
            if (chars.Status != GattCommunicationStatus.Success || chars.Characteristics.Count == 0)
            {
                chars = await service.GetCharacteristicsForUuidAsync(BatteryLevelUuid, BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
            }

            GattCharacteristic? characteristic = null;
            if (chars.Status == GattCommunicationStatus.Success && chars.Characteristics.Count > 0)
            {
                characteristic = chars.Characteristics[0];
            }

            if (characteristic == null)
            {
                AppLogger.Info($"Battery level characteristic unavailable on '{device.Name}': Status={chars.Status}", "BluetoothManager");
                return;
            }

            TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> receiveLevel =
                (sender, args) => OnBatteryLevelValueChanged(generation, sender, args);
            lock (_stateLock)
            {
                if (generation != _connectionGeneration || !ReferenceEquals(_connectedDevice, device)) return;

                // Publish ownership only as part of the same operation as registration.
                // Disconnect can then always unregister the handler before disposing its service.
                characteristic.ValueChanged += receiveLevel;
                _batteryService = service;
                _batteryCharacteristic = characteristic;
                _batteryLevelChangedHandler = receiveLevel;
                unownedService = null;
            }

            var notifyStatus = await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask().ConfigureAwait(false);
            if (notifyStatus != GattCommunicationStatus.Success)
            {
                AppLogger.Info($"Battery level notifications unavailable on '{device.Name}': Status={notifyStatus}", "BluetoothManager");
            }

            var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask().ConfigureAwait(false);
            if (read.Status == GattCommunicationStatus.Success && read.Value is { Length: > 0 } buffer)
            {
                CryptographicBuffer.CopyToByteArray(buffer, out var bytes);
                if (bytes is { Length: > 0 }) ApplyBatteryLevel(generation, characteristic, bytes[0], "read");
            }
            else
            {
                AppLogger.Info($"Battery level read failed on '{device.Name}': Status={read.Status}", "BluetoothManager");
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            AppLogger.Debug($"Battery level query stopped on disconnect: {ex.Message}", "BluetoothManager");
        }
        catch (Exception ex)
        {
            AppLogger.Info($"Battery level query failed: {ex.Message}", "BluetoothManager");
        }
        finally
        {
            try { unownedService?.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
        }
    }

    private bool IsCurrentConnection(BluetoothLEDevice device, int generation)
    {
        lock (_stateLock)
        {
            return generation == _connectionGeneration && ReferenceEquals(_connectedDevice, device);
        }
    }

    private static void DisposeServices(GattDeviceServicesResult result)
    {
        foreach (var service in result.Services)
        {
            try { service.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
        }
    }

    private void OnBatteryLevelValueChanged(int generation, GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        try
        {
            if (args.CharacteristicValue is not { Length: > 0 } buffer) return;
            CryptographicBuffer.CopyToByteArray(buffer, out var bytes);
            if (bytes is { Length: > 0 }) ApplyBatteryLevel(generation, sender, bytes[0], "notify");
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"Battery level notification failed: {ex.Message}", "BluetoothManager");
        }
    }

    internal static bool IsCurrentBatterySource(int activeGeneration, object? activeCharacteristic,
        int sourceGeneration, object sourceCharacteristic) =>
        activeGeneration == sourceGeneration && ReferenceEquals(activeCharacteristic, sourceCharacteristic);

    private void ApplyBatteryLevel(int generation, GattCharacteristic characteristic, int level, string source)
    {
        if (level is < 0 or > 100) return;

        bool changed;
        ulong address;
        lock (_stateLock)
        {
            if (!IsCurrentBatterySource(_connectionGeneration, _batteryCharacteristic, generation, characteristic)) return;
            address = _connectedDevice?.BluetoothAddress ?? 0;
            if (address == 0) return;
            changed = _batteryLevel != level;
            _batteryLevel = level;
        }

        if (!changed) return;
        AppLogger.Info($"Battery level updated ({source}): addr=0x{address:X12}, {level}%", "BluetoothManager");
        BatteryLevelChanged?.Invoke(address);
    }

    private static async Task<RemoteDeviceInformation> ReadDeviceInformationAsync(
        BluetoothLEDevice device, RemoteDeviceInformation information, bool includeHardwareDetails,
        bool pnpOnly = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await AwaitWinRtOperationAsync(() => device.GetGattServicesForUuidAsync(DeviceInformationServiceUuid),
                cancellationToken, DisposeServices).ConfigureAwait(false);
            if (result.Services.Count == 0) return information;

            try
            {
                if (result.Status != GattCommunicationStatus.Success) return information;
                var service = result.Services[0];
                if (pnpOnly)
                {
                    var pnp = await ReadDeviceInformationValueAsync(service, PnpIdUuid, cancellationToken).ConfigureAwait(false);
                    return information with
                    {
                        PnpId = RemoteDeviceInformation.DecodePnpId(pnp),
                        ProductVersion = RemoteDeviceInformation.DecodePnpProductVersion(pnp)
                    };
                }

                var model = await ReadDeviceInformationValueAsync(service, ModelNumberUuid, cancellationToken).ConfigureAwait(false);
                information = information with { ModelNumber = RemoteDeviceInformation.DecodeDeviceString(model) ?? information.ModelNumber };
                if (!includeHardwareDetails) return information;

                var firmware = await ReadDeviceInformationValueAsync(service, FirmwareRevisionUuid, cancellationToken).ConfigureAwait(false);
                var hardware = await ReadDeviceInformationValueAsync(service, HardwareRevisionUuid, cancellationToken).ConfigureAwait(false);
                var software = await ReadDeviceInformationValueAsync(service, SoftwareRevisionUuid, cancellationToken).ConfigureAwait(false);
                var manufacturer = await ReadDeviceInformationValueAsync(service, ManufacturerNameUuid, cancellationToken).ConfigureAwait(false);
                var pnpId = await ReadDeviceInformationValueAsync(service, PnpIdUuid, cancellationToken).ConfigureAwait(false);
                return information with
                {
                    FirmwareRevision = RemoteDeviceInformation.DecodeDeviceString(firmware),
                    HardwareRevision = RemoteDeviceInformation.DecodeDeviceString(hardware),
                    SoftwareRevision = RemoteDeviceInformation.DecodeDeviceString(software),
                    ManufacturerName = RemoteDeviceInformation.DecodeDeviceString(manufacturer),
                    PnpId = RemoteDeviceInformation.DecodePnpId(pnpId) ?? information.PnpId,
                    ProductVersion = RemoteDeviceInformation.DecodePnpProductVersion(pnpId) ?? information.ProductVersion,
                };
            }
            finally
            {
                foreach (var service in result.Services) service.Dispose();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"DIS query failed: {ex.Message}", "BluetoothManager");
            return information;
        }
    }

    private static async Task<byte[]?> ReadDeviceInformationValueAsync(
        GattDeviceService service, Guid uuid, CancellationToken cancellationToken = default)
    {
        try
        {
            var characteristics = await AwaitWinRtOperationAsync(
                () => service.GetCharacteristicsForUuidAsync(uuid), cancellationToken).ConfigureAwait(false);
            if (characteristics.Status != GattCommunicationStatus.Success || characteristics.Characteristics.Count == 0)
                return null;

            var value = await AwaitWinRtOperationAsync(
                characteristics.Characteristics[0].ReadValueAsync, cancellationToken).ConfigureAwait(false);
            if (value.Status != GattCommunicationStatus.Success || value.Value == null) return null;
            CryptographicBuffer.CopyToByteArray(value.Value, out var bytes);
            return bytes;
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"DIS characteristic {uuid} read failed: {ex.Message}", "BluetoothManager");
            return null;
        }
    }

    private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        bool connected = sender.ConnectionStatus == BluetoothConnectionStatus.Connected;
        AppLogger.Info($"Device connection status changed: {sender.Name}, connected={connected}", "BluetoothManager");
        if (!connected)
        {
            Disconnect(sender.Name, sender);
        }
    }

    internal static GattWriteOption SelectWriteOption(GattCharacteristicProperties properties)
    {
        if (properties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse))
        {
            return GattWriteOption.WriteWithoutResponse;
        }

        if (properties.HasFlag(GattCharacteristicProperties.Write))
        {
            return GattWriteOption.WriteWithResponse;
        }

        return GattWriteOption.WriteWithoutResponse;
    }

    private static async Task<T> AwaitWinRtOperationAsync<T>(
        Func<IAsyncOperation<T>> begin, CancellationToken cancellationToken, Action<T>? discardResult = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = begin();
        try
        {
            return await AwaitGattResultAsync(operation.AsTask(), cancellationToken, discardResult).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { operation.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
            throw;
        }
    }

    internal static async Task<T> AwaitGattResultAsync<T>(
        Task<T> pending, CancellationToken cancellationToken, Action<T>? discardResult = null)
    {
        try
        {
            return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Windows can finish discovery after the caller has moved to
            // another connection generation. Release any result it still returns.
            _ = pending.ContinueWith(completed =>
            {
                if (completed.IsCompletedSuccessfully)
                {
                    // 迟到的结果交给丢弃回调消化；回调失败不能反噬这里已取消的路径。
                    try { discardResult?.Invoke(completed.Result); } catch { }
                }
                else
                {
                    _ = completed.Exception;
                }
            }, TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<GattCommunicationStatus> WriteCharacteristicWithTimeoutAsync(
        GattCharacteristic tx,
        byte[] payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var buffer = CryptographicBuffer.CreateFromByteArray(payload);
        var writeOp = tx.WriteValueAsync(buffer, SelectWriteOption(tx.CharacteristicProperties));
        var writeTask = writeOp.AsTask();
        _ = writeTask.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await writeTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { writeOp.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
            string reason = cancellationToken.IsCancellationRequested ? "cancelled" : $"timed out after {timeout.TotalMilliseconds:0}ms";
            AppLogger.Warn($"GATT WriteValueAsync {reason} (Opcode=0x{(payload.Length > 0 ? payload[0] : 0):X2})", "BluetoothManager");
            return GattCommunicationStatus.Unreachable;
        }
    }

    private bool TryEnqueueAudioWorkItemLocked(AudioWorkItem item)
    {
        bool precededByDrop = _pendingAudioGapGen == item.AudioGeneration;
        var stamped = item with { PrecededByDrop = precededByDrop };
        if (!_audioChannel.Writer.TryWrite(stamped))
        {
            return false;
        }

        if (precededByDrop)
        {
            _pendingAudioGapGen = -1;
        }
        return true;
    }

    private async Task EnqueueWhenSpaceAvailableAsync(AudioWorkItem item, CancellationToken ct = default)
    {
        try
        {
            while (await _audioChannel.Writer.WaitToWriteAsync(ct).ConfigureAwait(false))
            {
                lock (_audioQueueLock)
                {
                    if (TryEnqueueAudioWorkItemLocked(item))
                    {
                        return;
                    }
                }
            }
        }
        // 等不到空位就被取消：这单音频本来就是为了清队列，没入队也是正常收尾。
        catch (OperationCanceledException) { }
    }

    private void EnqueueAudioSync(int audioGen, short predictor, byte stepIndex, ushort frameNumber)
    {
        var syncItem = new AudioWorkItem(
            AudioWorkKind.Sync, audioGen, 0, null, 0, 0, 0, predictor, stepIndex, frameNumber, false, null);
        lock (_audioQueueLock)
        {
            if (TryEnqueueAudioWorkItemLocked(syncItem)) return;
        }
        _ = EnqueueWhenSpaceAvailableAsync(syncItem);
    }

    private async Task FlushAudioPipelineAsync(int audioGen, long playbackGeneration, int frameSize, float gain, CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushItem = new AudioWorkItem(
            AudioWorkKind.Flush, audioGen, playbackGeneration, null, 0, frameSize, gain, 0, 0, 0, false, tcs);
        bool written;
        lock (_audioQueueLock)
        {
            written = TryEnqueueAudioWorkItemLocked(flushItem);
        }

        if (written)
        {
            await Task.WhenAny(tcs.Task, Task.Delay(150, cancellationToken)).ConfigureAwait(false);
            return;
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(150);
            await EnqueueWhenSpaceAvailableAsync(flushItem, cts.Token).ConfigureAwait(false);
            await Task.WhenAny(tcs.Task, Task.Delay(150, cts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 150ms 内没排上队，刷新单放弃；后续音频包会带着新状态继续处理。
            // 这里吞掉的是我们自己设的超时，不是外部错误。
        }
    }

    public Task<bool> StartVoiceSessionAsync()
    {
        var result = StartVoiceSessionCoreAsync();
        PublishVoiceNotifications();
        return result;
    }

    private async Task<bool> StartVoiceSessionCoreAsync()
    {
        int currentConnGen;
        int currentSessGen;
        int opId;
        GattCharacteristic tx;
        ATVVCapabilities? caps;
        CancellationToken connToken;
        TaskCompletionSource<bool> startTcs;

        lock (_stateLock)
        {
            if (_sessionState != BluetoothSessionState.Idle || _txCharacteristic == null)
            {
                AppLogger.Warn($"Cannot start voice session: State={_sessionState}, TxNull={(_txCharacteristic == null)}", "BluetoothManager");
                return false;
            }

            // Output must be ready before opening mic
            if (!TryStartAudio())
            {
                AppLogger.Error("Audio player failed to start output device before opening mic", component: "BluetoothManager");
                return false;
            }

            tx = _txCharacteristic;
            caps = _capabilities;
            connToken = _connectionCts?.Token ?? CancellationToken.None;
            _sessionState = BluetoothSessionState.Opening;
            _canceledVoiceOpen = null;
            _audioStopReceived = false;
            _lastEndedSessionId = null;
            _currentSessionId = null;
            currentConnGen = _connectionGeneration;
            currentSessGen = ++_sessionGeneration;
            Interlocked.Increment(ref _audioGeneration);
            opId = ++_activeOpeningOperationId;
            startTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _audioStartTcs = startTcs;

            long now = Environment.TickCount64;
            Volatile.Write(ref _lastAudioPacketTimeMs, now);
            Volatile.Write(ref _sessionStartedTimeMs, now);
        }

        AppLogger.Info($"Starting voice session: SessionGen={currentSessGen}, OpId={opId}. State -> Opening", "BluetoothManager");

        try
        {
            ushort version = caps?.Version ?? 0x0100;
            byte selectedCodec = caps?.SelectedCodec ?? 0x02;
            byte[] micOpen = ATVVProtocol.BuildMicrophoneOpen(version, selectedCodec);
            var writeStatus = await WriteCharacteristicWithTimeoutAsync(tx, micOpen, MicOpenWriteTimeout, connToken)
                .ConfigureAwait(false);

            if (writeStatus != GattCommunicationStatus.Success)
            {
                lock (_stateLock)
                {
                    if (!IsCurrentReopen(currentConnGen, currentSessGen, _smartToggle.Generation))
                    {
                        AppLogger.Error($"Failed to send ATVV MicrophoneOpen packet: Status={writeStatus}", component: "BluetoothManager");
                        return HandleMicrophoneOpenWriteFailure(currentConnGen, currentSessGen, startTcs);
                    }
                    // The hands-free reopen now owns the confirmation and timeout.
                }
            }

            // Hold Opening until remote confirms with AUDIO_START (0x04) carrying SessionID
            Task completed = await Task.WhenAny(startTcs.Task, Task.Delay(AudioStartWaitTimeout, connToken))
                .ConfigureAwait(false);

            if (completed != startTcs.Task && !connToken.IsCancellationRequested)
            {
                bool reopening;
                lock (_stateLock)
                    reopening = IsCurrentReopen(currentConnGen, currentSessGen, _smartToggle.Generation);
                if (reopening)
                {
                    completed = await Task.WhenAny(startTcs.Task,
                        Task.Delay(TimeSpan.FromMilliseconds(G9N9NSmartToggleSession.ReopenTimeoutMs), connToken)).ConfigureAwait(false);
                }
            }

            if (completed == startTcs.Task && await startTcs.Task.ConfigureAwait(false))
            {
                return true;
            }

            byte? sessionIdToClose = null;
            int closingSession = currentSessGen;
            bool timedOut = completed != startTcs.Task;
            lock (_stateLock)
            {
                if (ReferenceEquals(_audioStartTcs, startTcs)) _audioStartTcs = null;
                if (currentConnGen == _connectionGeneration && currentSessGen == _sessionGeneration &&
                    _sessionState == BluetoothSessionState.Opening)
                {
                    if (timedOut)
                    {
                        AppLogger.Warn($"Timed out waiting for AUDIO_START (0x04) after {AudioStartWaitTimeout.TotalMilliseconds:0}ms; aborting voice session", "BluetoothManager");
                    }
                    closingSession = ++_sessionGeneration;
                    _activeOpeningOperationId++;
                    sessionIdToClose = _currentSessionId;
                    RememberCanceledVoiceOpen(sessionIdToClose);
                    _smartToggle.Reset();
                    CancelSmartToggleReopenTimer();
                    _audioPlayer.Stop();
                    _sessionState = BluetoothSessionState.Idle;
                    if (!_voiceSessionStartedEmitted) _voiceArbiter?.Release(this);
                }
                else
                {
                    timedOut = false;
                }
            }
            if (timedOut && sessionIdToClose is { } knownSessionId)
            {
                _ = SendClosePacketAsync(knownSessionId, currentConnGen, closingSession);
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return HandleMicrophoneOpenWriteFailure(currentConnGen, currentSessGen, startTcs);
        }
        catch (Exception ex)
        {
            AppLogger.Error("Exception while opening microphone", ex, "BluetoothManager");
            return HandleMicrophoneOpenWriteFailure(currentConnGen, currentSessGen, startTcs);
        }
    }

    internal bool HandleMicrophoneOpenWriteFailure(int connectionGeneration, int sessionGeneration, TaskCompletionSource<bool> completion)
    {
        lock (_stateLock)
        {
            if (connectionGeneration == _connectionGeneration && sessionGeneration == _sessionGeneration)
            {
                // AUDIO_START is authoritative even when the GATT write result arrives late.
                if (_sessionState == BluetoothSessionState.Streaming) return true;

                if (_sessionState == BluetoothSessionState.Opening)
                {
                    _audioStartTcs = null;
                    _sessionGeneration++;
                    RememberCanceledVoiceOpen(_currentSessionId);
                    _smartToggle.Reset();
                    CancelSmartToggleReopenTimer();
                    _audioPlayer.Stop();
                    _sessionState = BluetoothSessionState.Idle;
                    _voiceArbiter?.Release(this);
                }
            }
        }
        completion.TrySetResult(false);
        return false;
    }

    private void RememberCanceledVoiceOpen(byte? sessionId) =>
        _canceledVoiceOpen = new(_connectionGeneration, _sessionGeneration, sessionId,
            Environment.TickCount64 + (long)AudioStartWaitTimeout.TotalMilliseconds);

    internal bool ShouldRejectCanceledOpen(byte sessionId, bool hasSessionId, long nowMs)
    {
        lock (_stateLock)
        {
            if (_canceledVoiceOpen is not { } canceled) return false;
            if (canceled.ConnectionGeneration != _connectionGeneration ||
                canceled.SessionGeneration != _sessionGeneration || nowMs >= canceled.ExpiresAtMs)
            {
                _canceledVoiceOpen = null;
                return false;
            }

            if (canceled.SessionId is { } knownId) return hasSessionId && knownId == sessionId;

            // With no ID from the original open, at most one response can be attributed to it.
            // A legacy one-byte response cannot identify a new press with the same default ID.
            _canceledVoiceOpen = hasSessionId ? canceled with { SessionId = sessionId } : null;
            return true;
        }
    }

    public Task<bool> StopVoiceSessionAsync() => StopVoiceSessionInternalAsync(null, null);

    internal Task<bool> StopVoiceSessionAsync(int expectedConnGen, int expectedSessGen) =>
        StopVoiceSessionInternalAsync(expectedConnGen, expectedSessGen);

    private async Task<bool> StopVoiceSessionInternalAsync(int? expectedConnGen, int? expectedSessGen)
    {
        byte sessionIdToClose;
        int currentConnGen;
        int currentSessGen;
        int currentAudioGen;
        long playbackGeneration;
        CancellationToken connectionToken;
        int frameSize;
        float gain;
        bool needsAwaitStop = false;
        TaskCompletionSource<bool>? stopTcs = null;
        TaskCompletionSource<bool>? openTcs = null;

        lock (_stateLock)
        {
            if (expectedConnGen.HasValue && expectedConnGen.Value != _connectionGeneration) return false;
            if (expectedSessGen.HasValue && expectedSessGen.Value != _sessionGeneration) return false;

            if (_sessionState == BluetoothSessionState.Opening)
            {
                AppLogger.Info("StopVoiceSession requested during Opening, cancelling opening session immediately", "BluetoothManager");
                _sessionGeneration++;
                RememberCanceledVoiceOpen(_currentSessionId);
                _activeOpeningOperationId++;
                openTcs = _audioStartTcs;
                _audioStartTcs = null;
                _smartToggle.Reset();
                CancelSmartToggleReopenTimer();
                StopSessionWatchdogTimer();
                _audioPlayer.Stop();
                _sessionState = BluetoothSessionState.Idle;
                if (!_voiceSessionStartedEmitted) _voiceArbiter?.Release(this);
                byte? openingSessionId = _currentSessionId;
                if (openingSessionId.HasValue)
                {
                    _ = SendClosePacketAsync(openingSessionId.Value, _connectionGeneration, _sessionGeneration);
                }
                openTcs?.TrySetResult(false);
                return true;
            }

            if (_sessionState != BluetoothSessionState.Streaming)
            {
                if (_sessionState == BluetoothSessionState.Idle && _smartToggle.IsActive)
                {
                    _smartToggle.Reset();
                    CancelSmartToggleReopenTimer();
                }
                AppLogger.Debug($"StopVoiceSession ignored, current state is {_sessionState}", "BluetoothManager");
                return false;
            }

            _sessionState = BluetoothSessionState.Draining;
            sessionIdToClose = _currentSessionId ?? 0;
            _lastEndedSessionId = sessionIdToClose;
            _lastEndedSessionTimeMs = Environment.TickCount64;
            currentConnGen = _connectionGeneration;
            currentSessGen = _sessionGeneration;
            currentAudioGen = Volatile.Read(ref _audioGeneration);
            playbackGeneration = _audioPlayer.Generation;
            connectionToken = _connectionCts?.Token ?? CancellationToken.None;
            frameSize = _frameSize;
            gain = CurrentGain;
            StopKeepaliveTimer();
            StopSessionWatchdogTimer();
            CancelSmartToggleReopenTimer();
            if (_smartToggle.IsActive)
            {
                _smartToggle.EnterClosing();
            }

            if (!_audioStopReceived)
            {
                _audioStopTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                stopTcs = _audioStopTcs;
                needsAwaitStop = true;
            }
        }

        AppLogger.Info($"StopVoiceSession initiated for SessionId={sessionIdToClose}. State -> Draining", "BluetoothManager");

        // Send 0x0D MicClose
        await SendClosePacketAsync(sessionIdToClose, currentConnGen, currentSessGen).ConfigureAwait(false);
        if (!IsCurrentVoiceSession(currentConnGen, currentSessGen)) return false;

        if (needsAwaitStop && stopTcs != null)
        {
            await Task.WhenAny(stopTcs.Task, Task.Delay(250, connectionToken)).ConfigureAwait(false);
            if (!IsCurrentVoiceSession(currentConnGen, currentSessGen)) return false;
        }

        await FlushAudioPipelineAsync(currentAudioGen, playbackGeneration, frameSize, gain, connectionToken).ConfigureAwait(false);
        if (!IsCurrentVoiceSession(currentConnGen, currentSessGen)) return false;

        await _audioPlayer.DrainAsync(playbackGeneration, 450, connectionToken).ConfigureAwait(false);

        lock (_stateLock)
        {
            if (currentConnGen != _connectionGeneration || currentSessGen != _sessionGeneration)
            {
                AppLogger.Debug("StopVoiceSession completed but session was superseded", "BluetoothManager");
                return false;
            }

            StopKeepaliveTimer();
            StopSessionWatchdogTimer();
            _smartToggle.Reset();
            CancelSmartToggleReopenTimer();
            _audioPlayer.Stop();
            _sessionState = BluetoothSessionState.Idle;
            if (!_voiceSessionStartedEmitted) _voiceArbiter?.Release(this);
            if (_voiceSessionStartedEmitted)
            {
                _voiceSessionStartedEmitted = false;
                EndVoiceSession(CurrentEventAddress);
            }
        }

        PublishVoiceNotifications();
        AppLogger.Info("Voice session closed and audio stopped. State -> Idle", "BluetoothManager");
        return true;
    }

    private bool IsCurrentVoiceSession(int connection, int session)
    {
        lock (_stateLock)
        {
            return connection == _connectionGeneration && session == _sessionGeneration;
        }
    }

    internal Func<byte, Task>? SendClosePacketHandlerForTest { get; set; }
    internal Func<byte[], GattCommunicationStatus>? SendMicOpenHandlerForTest { get; set; }

    /// <summary>
    /// 为遥控器主动发起的会话发送 MIC_OPEN。
    ///
    /// 遥控器发出 AudioStart 后必须收到 MIC_OPEN 才会开始传音频；等不到就会在
    /// 0.2 秒左右自己发 AudioStop 取消。这是遥控器主动发起路径与本机主动发起路径
    /// 的关键差异——后者在 StartVoiceSessionCoreAsync 里已发，前者原先漏了。
    /// </summary>
    private async Task SendMicrophoneOpenForRemoteSessionAsync(
        GattCharacteristic tx,
        byte[] micOpen,
        CancellationToken connToken,
        int sessionId,
        int connectionGeneration,
        int sessionGeneration)
    {
        try
        {
            var status = await WriteCharacteristicWithTimeoutAsync(tx, micOpen, MicOpenWriteTimeout, connToken)
                .ConfigureAwait(false);
            if (status != GattCommunicationStatus.Success)
            {
                AppLogger.Warn($"MIC_OPEN 写入失败：Status={status}，sessionId={sessionId}", "BluetoothManager");
                _ = SendClosePacketAsync((byte)sessionId, connectionGeneration, sessionGeneration);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"MIC_OPEN 发送异常：{ex.Message}，sessionId={sessionId}", "BluetoothManager");
            _ = SendClosePacketAsync((byte)sessionId, connectionGeneration, sessionGeneration);
        }
    }

    internal async Task SendClosePacketAsync(byte sessionId, int connection, int session)
    {
        var handler = SendClosePacketHandlerForTest;
        try
        {
            Task? write = null;
            lock (_stateLock)
            {
                if (connection != _connectionGeneration || session != _sessionGeneration) return;
                if (handler == null)
                {
                    if (_txCharacteristic is not { } tx) return;
                    ushort version = _capabilities?.Version ?? 0x0100;
                    var connToken = _connectionCts?.Token ?? CancellationToken.None;
                    byte[] micClose = ATVVProtocol.BuildMicrophoneClose(sessionId, version);
                    AppLogger.Info($"ATVV control out: MIC_CLOSE (0x{ATVVProtocol.OpcodeMicrophoneClose:X2}), bytes={Convert.ToHexString(micClose)}, sessionId={sessionId}", "BluetoothManager");
                    // Submit to the resolved GATT characteristic before a new generation can replace it.
                    write = WriteCharacteristicWithTimeoutAsync(tx, micClose, MicCloseWriteTimeout, connToken);
                }
            }

            if (handler != null) write = handler(sessionId);
            if (write != null) await write.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"MIC_CLOSE failed for session {sessionId}: {ex.Message}", "BluetoothManager");
        }
    }

    private void StartKeepaliveTimer()
    {
        StopKeepaliveTimer();
        // ATVV 0.4 之前不支持 0x0E MIC_EXTEND
        if ((_capabilities?.Version ?? 0x0100) < 0x0100) return;
        if (!G9N9NProtocol.IsCandidate(ConnectedDeviceName)) return;

        // Bind keepalive callbacks to this session and do not overlap slow GATT writes.
        int connectionGeneration = _connectionGeneration;
        int sessionGeneration = _sessionGeneration;
        int writePending = 0;
        int consecutiveFailures = 0;
        _keepaliveTimer = new System.Threading.Timer(async _ =>
        {
            if (Interlocked.Exchange(ref writePending, 1) != 0) return;
            try
            {
                GattCharacteristic tx;
                byte sessId;
                CancellationToken connToken;
                lock (_stateLock)
                {
                    if (connectionGeneration != _connectionGeneration || sessionGeneration != _sessionGeneration ||
                        _sessionState != BluetoothSessionState.Streaming || _txCharacteristic == null) return;
                    tx = _txCharacteristic;
                    sessId = _currentSessionId ?? 0;
                    connToken = _connectionCts?.Token ?? CancellationToken.None;
                }
                byte[] extend = ATVVProtocol.BuildMicrophoneExtend(sessId);
                var status = await WriteCharacteristicWithTimeoutAsync(tx, extend, MicCloseWriteTimeout, connToken)
                    .ConfigureAwait(false);
                AppLogger.Debug($"MIC_EXTEND: SessionId={sessId}, Status={status}", "BluetoothManager");
                if (status == GattCommunicationStatus.Success)
                {
                    consecutiveFailures = 0;
                }
                else if (++consecutiveFailures >= 2)
                {
                    AppLogger.Warn($"MIC_EXTEND failed {consecutiveFailures} consecutive times (Status={status}); stopping session", "BluetoothManager");
                    _ = StopVoiceSessionAsync(connectionGeneration, sessionGeneration);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Keepalive extend failed: {ex.Message}", "BluetoothManager");
                if (++consecutiveFailures >= 2)
                {
                    AppLogger.Warn("Keepalive write failed consecutively; stopping voice session", "BluetoothManager");
                    _ = StopVoiceSessionAsync(connectionGeneration, sessionGeneration);
                }
            }
            finally
            {
                Volatile.Write(ref writePending, 0);
            }
        }, null, 8000, 8000);
    }

    private void StopKeepaliveTimer()
    {
        _keepaliveTimer?.Dispose();
        _keepaliveTimer = null;
    }

    private void StartSessionWatchdogTimer()
    {
        StopSessionWatchdogTimer();
        int connGen = _connectionGeneration;
        int sessGen = _sessionGeneration;
        int timeoutMinutes = _getVoiceAutoStopMinutes?.Invoke() ?? AppConfig.DefaultVoiceAutoStopMinutes;
        long sessionLimitMs = timeoutMinutes * 60_000L;
        int triggering = 0;
        _sessionWatchdogTimer = new System.Threading.Timer(_ =>
        {
            if (Volatile.Read(ref triggering) != 0) return;
            try
            {
                bool isAwaitingReopen = _smartToggle.IsAwaitingReopen;
                lock (_stateLock)
                {
                    if (connGen != _connectionGeneration || sessGen != _sessionGeneration ||
                        _sessionState != BluetoothSessionState.Streaming)
                    {
                        return;
                    }
                }

                long now = Environment.TickCount64;
                long idleMs = now - Volatile.Read(ref _lastAudioPacketTimeMs);
                long elapsedMs = now - Volatile.Read(ref _sessionStartedTimeMs);
                if (elapsedMs >= sessionLimitMs)
                {
                    if (Interlocked.Exchange(ref triggering, 1) == 0)
                    {
                        AppLogger.Warn($"Global voice session limit ({sessionLimitMs}ms) reached; forcing session stop", "BluetoothManager");
                        _ = StopVoiceSessionAsync(connGen, sessGen);
                    }
                }
                else if (!isAwaitingReopen && idleMs >= NoAudioPacketTimeoutMs)
                {
                    if (Interlocked.Exchange(ref triggering, 1) == 0)
                    {
                        AppLogger.Warn($"Voice audio packet inactivity exceeded {idleMs}ms; forcing session stop", "BluetoothManager");
                        _ = StopVoiceSessionAsync(connGen, sessGen);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Error in session watchdog timer", ex, "BluetoothManager");
            }
        }, null, 1000, 1000);
    }

    private void StopSessionWatchdogTimer()
    {
        _sessionWatchdogTimer?.Dispose();
        _sessionWatchdogTimer = null;
    }

    internal bool IsSmartToggleEligible()
    {
        return G9N9NProtocol.IsCandidate(ConnectedDeviceName);
    }

    private void CancelSmartToggleReopenTimer()
    {
        _smartToggleReopenTimer?.Dispose();
        _smartToggleReopenTimer = null;
    }

    private void ScheduleSmartToggleReopenTimeout(ulong generation)
    {
        CancelSmartToggleReopenTimer();
        int connection = _connectionGeneration;
        int session = _sessionGeneration;
        _smartToggleReopenTimer = new System.Threading.Timer(_ =>
            AbortSmartToggleReopen(connection, session, generation, "G9N9N smart-toggle reopen timed out"),
            null, (int)G9N9NSmartToggleSession.ReopenTimeoutMs, Timeout.Infinite);
    }

    private bool IsCurrentReopen(int connection, int session, ulong generation) =>
        connection == _connectionGeneration && session == _sessionGeneration &&
        _sessionState is BluetoothSessionState.Opening or BluetoothSessionState.Streaming &&
        _smartToggle.IsAwaitingReopen && _smartToggle.Generation == generation;

    private void AbortSmartToggleReopen(int connection, int session, ulong generation, string reason)
    {
        lock (_stateLock)
        {
            if (!IsCurrentReopen(connection, session, generation)) return;
            AppLogger.Warn(reason, "BluetoothManager");
            _smartToggle.Reset();
            CancelSmartToggleReopenTimer();
        }
        _ = StopVoiceSessionAsync(connection, session);
    }

    private async Task ReopenMicrophoneAsync(int connection, int session, ulong generation)
    {
        GattCharacteristic? tx;
        int reopenSessionId;
        byte[] micOpen;
        CancellationToken connToken;
        lock (_stateLock)
        {
            if (!IsCurrentReopen(connection, session, generation)) return;
            tx = _txCharacteristic;
            ushort version = _capabilities?.Version ?? 0x0100;
            byte codec = _capabilities?.SelectedCodec ?? 0x02;
            reopenSessionId = _currentSessionId ?? 0;
            micOpen = ATVVProtocol.BuildMicrophoneOpen(version, codec);
            connToken = _connectionCts?.Token ?? CancellationToken.None;
        }
        var handler = SendMicOpenHandlerForTest;
        if (tx == null && handler == null) return;

        try
        {
            AppLogger.Info($"ATVV control out: MIC_OPEN (0x{ATVVProtocol.OpcodeMicrophoneOpen:X2}), bytes={Convert.ToHexString(micOpen)}, sessionId={reopenSessionId}, stage=mic-stop-reopen", "BluetoothManager");
            GattCommunicationStatus status = handler != null
                ? handler(micOpen)
                : await WriteCharacteristicWithTimeoutAsync(tx!, micOpen, MicOpenWriteTimeout, connToken)
                    .ConfigureAwait(false);
            if (status != GattCommunicationStatus.Success)
                AbortSmartToggleReopen(connection, session, generation, $"G9N9N reopen write failed: {status}");
        }
        catch (Exception ex)
        {
            AbortSmartToggleReopen(connection, session, generation, $"G9N9N reopen write failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 遥控器进入免提后主动发 AudioStart(Interaction=0x00) 时补发一次 MIC_OPEN。
    ///
    /// 只靠 AudioStop 时刻抢先发出的那一次 MIC_OPEN 属于逆序握手：遥控器正在收尾，
    /// 常常把提前到达的 MIC_OPEN 丢掉，随后发出的 AudioStart(0x00) 就等不到开麦确认，
    /// 整个免提会话一帧音频都传不过来。按正常握手顺序（先 AudioStart 再 MIC_OPEN）
    /// 在收到 AudioStart(0x00) 后再确认一次，即可稳定进入推流。
    /// </summary>
    private async Task SendHandsFreeReopenAckAsync(
        GattCharacteristic? tx,
        byte[] micOpen,
        CancellationToken connToken,
        int connection,
        int session,
        ulong toggleGeneration,
        int sessionId)
    {
        var handler = SendMicOpenHandlerForTest;
        if (tx == null && handler == null) return;

        try
        {
            AppLogger.Info($"ATVV control out: MIC_OPEN (0x{ATVVProtocol.OpcodeMicrophoneOpen:X2}), bytes={Convert.ToHexString(micOpen)}, sessionId={sessionId}, stage=hands-free-ack", "BluetoothManager");
            GattCommunicationStatus status = handler != null
                ? handler(micOpen)
                : await WriteCharacteristicWithTimeoutAsync(tx!, micOpen, MicOpenWriteTimeout, connToken)
                    .ConfigureAwait(false);
            if (status != GattCommunicationStatus.Success)
                FailHandsFreeReopen(connection, session, toggleGeneration, $"G9N9N hands-free MIC_OPEN write failed: {status}");
        }
        catch (Exception ex)
        {
            FailHandsFreeReopen(connection, session, toggleGeneration, $"G9N9N hands-free MIC_OPEN write failed: {ex.Message}");
        }
    }

    private void FailHandsFreeReopen(int connection, int session, ulong toggleGeneration, string reason)
    {
        lock (_stateLock)
        {
            if (connection != _connectionGeneration || session != _sessionGeneration) return;
            if (!_smartToggle.IsHandsFreeActive || _smartToggle.Generation != toggleGeneration) return;
            AppLogger.Warn(reason, "BluetoothManager");
            _smartToggle.Reset();
            CancelSmartToggleReopenTimer();
        }
        _ = StopVoiceSessionAsync(connection, session);
    }

    private void OnAudioValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        int currentAudioGen;
        long playbackGeneration;
        int frameSize;
        float gain;
        int len = (int)args.CharacteristicValue.Length;
        if (len == 0) return;

        lock (_stateLock)
        {
            if (sender != _audioCharacteristic) return;
            if (_sessionState is not (BluetoothSessionState.Opening or BluetoothSessionState.Streaming or BluetoothSessionState.Draining))
            {
                return;
            }
            currentAudioGen = Volatile.Read(ref _audioGeneration);
            playbackGeneration = _audioPlayer.Generation;
            frameSize = _frameSize;
            gain = CurrentGain;
            _smartToggle.RecordAudioPacket();
            Volatile.Write(ref _lastAudioPacketTimeMs, Environment.TickCount64);
        }

        // 音频帧是整条链路的第一环，必须留痕：没有这条日志就无法区分
        // 「遥控器没传音频」和「音频传了但后面断了」。
        long frameIndex = Interlocked.Increment(ref _receivedAudioFrames);
        if (frameIndex == 1 || frameIndex % 50 == 0)
        {
            AppLogger.Info($"音频帧到达：累计={frameIndex}，本帧字节={len}，帧长={frameSize}，代次={currentAudioGen}", "BluetoothManager");
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        bool enqueued = false;
        try
        {
            args.CharacteristicValue.CopyTo(0, rented, 0, len);
            lock (_audioQueueLock)
            {
                enqueued = TryEnqueueAudioWorkItemLocked(new AudioWorkItem(
                    AudioWorkKind.Audio, currentAudioGen, playbackGeneration, rented, len, frameSize, gain, 0, 0, 0, false, null));
                if (!enqueued)
                {
                    _pendingAudioGapGen = currentAudioGen;
                }
            }
            if (!enqueued)
            {
                ArrayPool<byte>.Shared.Return(rented);
                int dropped = Interlocked.Increment(ref _droppedAudioFrames);
                if (dropped == 1 || dropped % 50 == 0)
                {
                    AppLogger.Warn($"Audio pipeline queue full (256 items); dropped audio packet (totalDropped={dropped})", "BluetoothManager");
                }
            }
        }
        catch
        {
            if (!enqueued)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            throw;
        }
    }

    private void HandleAudioPacketLossLocked()
    {
        _frameAccumulator.NotifyPacketLoss();
        _decoder.Reset();
        _postprocessor.Reset();
        AppLogger.Warn("Audio packet loss detected in queue order; awaiting AudioSync before resuming playback", "BluetoothManager");
    }

    private async Task ProcessAudioChannelAsync()
    {
        try
        {
            await foreach (var item in _audioChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    switch (item.Kind)
                    {
                        case AudioWorkKind.Audio:
                            float? latestLevel = null;
                            lock (_audioLock)
                            {
                                if (item.PooledBuffer == null || !PrepareDecoderLocked(item.AudioGeneration))
                                    break;
                                if (item.PrecededByDrop)
                                {
                                    HandleAudioPacketLossLocked();
                                }
                                _frameAccumulator.Append(item.PooledBuffer.AsSpan(0, item.Length), item.FrameSize, frame =>
                                {
                                    latestLevel = DecodeAndPlayFrameLocked(frame, item.Gain, item.PlaybackGeneration);
                                });
                            }
                            if (latestLevel.HasValue)
                            {
                                AudioLevelChanged?.Invoke(CurrentEventAddress, latestLevel.Value);
                            }
                            break;

                        case AudioWorkKind.Sync:
                            lock (_audioLock)
                            {
                                if (!PrepareDecoderLocked(item.AudioGeneration)) break;
                                if (item.PrecededByDrop)
                                {
                                    HandleAudioPacketLossLocked();
                                }
                                _frameAccumulator.Synchronize(item.Predictor, item.StepIndex, item.FrameNumber);
                            }
                            break;

                        case AudioWorkKind.Flush:
                            float? flushLevel = null;
                            lock (_audioLock)
                            {
                                if (PrepareDecoderLocked(item.AudioGeneration))
                                {
                                    if (item.PrecededByDrop)
                                    {
                                        HandleAudioPacketLossLocked();
                                    }
                                    _frameAccumulator.Flush(item.FrameSize, partial =>
                                    {
                                        flushLevel = DecodeAndPlayFrameLocked(partial, item.Gain, item.PlaybackGeneration);
                                    });
                                }
                            }
                            if (flushLevel.HasValue)
                            {
                                AudioLevelChanged?.Invoke(CurrentEventAddress, flushLevel.Value);
                            }
                            item.Completion?.TrySetResult(true);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error($"Audio pipeline error processing {item.Kind}", ex, "BluetoothManager");
                    item.Completion?.TrySetResult(false);
                }
                finally
                {
                    if (item.PooledBuffer != null)
                    {
                        ArrayPool<byte>.Shared.Return(item.PooledBuffer);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("Audio channel consumer exited unexpectedly", ex, "BluetoothManager");
        }
    }

    private bool PrepareDecoderLocked(int generation)
    {
        if (generation != Volatile.Read(ref _audioGeneration)) return false;
        if (generation != _decoderAudioGeneration)
        {
            _frameAccumulator.Reset();
            _decoder.Reset();
            _decoder.LowNibbleFirst = _lowNibbleFirst;
            _postprocessor.Reset();
            _decoderAudioGeneration = generation;
        }
        return true;
    }

    private float? DecodeAndPlayFrameLocked(ReadOnlySpan<byte> frame, float gain, long playbackGeneration)
    {
        if (_frameAccumulator.TryConsumeSyncForNextFrame(out short predictor, out byte stepIndex))
        {
            _decoder.Synchronize(predictor, stepIndex);
        }

        int requiredSamples = frame.Length * 2;
        if (_decodedBuffer.Length < requiredSamples)
        {
            Array.Resize(ref _decodedBuffer, Math.Max(requiredSamples, _decodedBuffer.Length * 2));
        }

        int count = _decoder.Decode(frame, _decodedBuffer);
        var sampleSpan = _decodedBuffer.AsSpan(0, count);

        // 增益标定采集：必须在施加增益之前取样，否则无法还原真实原始电平。
        if (_gainCaptureDirectory is not null)
        {
            int room = GainCaptureMaximumSamples - _gainCaptureBuffer.Count;
            int take = Math.Min(sampleSpan.Length, room);
            for (int i = 0; i < take; i++)
            {
                _gainCaptureBuffer.Add(sampleSpan[i]);
            }
            if (take < sampleSpan.Length && !_gainCaptureLimitLogged)
            {
                _gainCaptureLimitLogged = true;
                AppLogger.Info("增益标定采集已达十分钟上限，本次会话后续音频不再入缓冲。", "BluetoothManager");
            }
        }

        _postprocessor.Process(sampleSpan, gain);

        // 解码结果直接喂给本地识别引擎。声卡播放路径已整体移除。
        // 热词重载会在别的线程上换掉并销毁旧引擎，可能正好撞上这里：
        // 这一帧本来就要丢，吞掉「已销毁」就行，不能让它掀翻音频线程。
        try
        {
            Volatile.Read(ref _speechRecognizer)?.Append(sampleSpan);
        }
        catch (ObjectDisposedException)
        {
        }

        // Decoding can overlap the next session creating its output buffer.
        return _audioPlayer.TryWriteSamples(playbackGeneration, sampleSpan)
            ? AudioLevelMeter.CalculateRms(sampleSpan)
            : null;
    }

    internal G9N9NSmartToggleSession.Phase SmartTogglePhaseForTest => _smartToggle.CurrentPhase;
    internal BluetoothSessionState SessionStateForTest => _sessionState;

    internal bool IsAudioAwaitingResyncForTest
    {
        get { lock (_audioLock) return _frameAccumulator.IsAwaitingResync; }
    }

    internal int PendingAccumulatorBytesForTest
    {
        get { lock (_audioLock) return _frameAccumulator.PendingCount; }
    }

    internal (int Predictor, int StepIndex) DecoderStateForTest
    {
        get { lock (_audioLock) return (_decoder.Predictor, _decoder.StepIndex); }
    }

    internal bool EnqueueAudioPacketForTest(ReadOnlySpan<byte> payload, int frameSize = 120, float gain = 1.0f)
    {
        int currentAudioGen = Volatile.Read(ref _audioGeneration);
        byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(rented);
        bool enqueued = false;
        lock (_audioQueueLock)
        {
            enqueued = TryEnqueueAudioWorkItemLocked(new AudioWorkItem(
                AudioWorkKind.Audio, currentAudioGen, _audioPlayer.Generation, rented, payload.Length, frameSize, gain, 0, 0, 0, false, null));
            if (!enqueued)
            {
                _pendingAudioGapGen = currentAudioGen;
            }
        }
        if (!enqueued)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
        return enqueued;
    }

    internal void SimulateAudioQueueDropForTest()
    {
        int currentAudioGen = Volatile.Read(ref _audioGeneration);
        lock (_audioQueueLock)
        {
            _pendingAudioGapGen = currentAudioGen;
        }
    }

    internal Task FlushAudioPipelineForTestAsync(int frameSize = 120, float gain = 1.0f) =>
        FlushAudioPipelineAsync(Volatile.Read(ref _audioGeneration), _audioPlayer.Generation, frameSize, gain);

    internal void SetSessionStateForTest(BluetoothSessionState state, byte? sessionId = null, G9N9NSmartToggleSession.Phase? smartTogglePhase = null)
    {
        lock (_stateLock)
        {
            _sessionState = state;
            _currentSessionId = sessionId;
        }
        if (smartTogglePhase.HasValue)
        {
            _smartToggle.Reset();
            switch (smartTogglePhase.Value)
            {
                case G9N9NSmartToggleSession.Phase.PhysicalPressed:
                    _smartToggle.BeginPhysicalPress(Environment.TickCount64);
                    break;
                case G9N9NSmartToggleSession.Phase.AwaitingReopen:
                    _smartToggle.BeginPhysicalPress(Environment.TickCount64);
                    _smartToggle.EnterAwaitingReopen();
                    break;
                case G9N9NSmartToggleSession.Phase.HandsFreeActive:
                    _smartToggle.BeginPhysicalPress(Environment.TickCount64);
                    _smartToggle.EnterAwaitingReopen();
                    _smartToggle.EnterHandsFreeActive();
                    break;
                case G9N9NSmartToggleSession.Phase.Closing:
                    _smartToggle.BeginPhysicalPress(Environment.TickCount64);
                    _smartToggle.EnterClosing();
                    break;
            }
        }
    }

    internal void HandleControlPacketForTest(byte[] data)
    {
        int capturedConnGen;
        int capturedAudioGen;
        byte defaultCodec;
        lock (_stateLock)
        {
            capturedConnGen = _connectionGeneration;
            capturedAudioGen = Volatile.Read(ref _audioGeneration);
            defaultCodec = _capabilities?.SelectedCodec ?? 0x02;
        }
        if (data.Length == 0) return;
        ProcessControlPacket(data, capturedConnGen, capturedAudioGen, defaultCodec);
    }

    private void OnControlValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        int capturedConnGen;
        int capturedAudioGen;
        byte defaultCodec;
        lock (_stateLock)
        {
            if (sender != _controlCharacteristic) return;
            capturedConnGen = _connectionGeneration;
            capturedAudioGen = Volatile.Read(ref _audioGeneration);
            defaultCodec = _capabilities?.SelectedCodec ?? 0x02;
        }

        CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out byte[] data);
        if (data.Length == 0) return;
        ProcessControlPacket(data, capturedConnGen, capturedAudioGen, defaultCodec);
    }

    internal static string FormatControlDiagnostic(ReadOnlySpan<byte> data)
    {
        byte opcode = data[0];
        string header = $"ATVV control in: opcode=0x{opcode:X2}, len={data.Length}";
        if (opcode != ATVVProtocol.OpcodeAudioSync)
            return $"{header}, bytes={Convert.ToHexString(data)}";

        // AudioSync embeds the current ADPCM predictor, which is an audio sample.
        return ATVVProtocol.ParseAudioSync(data, out _, out byte stepIndex, out ushort frame)
            ? $"{header}, frame={frame}, stepIndex={stepIndex}"
            : $"{header}, malformed=true";
    }

    private void ProcessControlPacket(byte[] data, int capturedConnGen, int capturedAudioGen, byte defaultCodec)
    {
        try
        {
            ProcessControlPacketCore(data, capturedConnGen, capturedAudioGen, defaultCodec);
        }
        finally
        {
            PublishVoiceNotifications();
        }
    }

    private void ProcessControlPacketCore(byte[] data, int capturedConnGen, int capturedAudioGen, byte defaultCodec)
    {
        byte opcode = data[0];
        string controlDiagnostic = $"{FormatControlDiagnostic(data)}, addr=0x{CurrentEventAddress:X12}, connection={capturedConnGen}";
        if (opcode == ATVVProtocol.OpcodeAudioSync)
            AppLogger.Debug(controlDiagnostic, "BluetoothManager");
        else
            AppLogger.Info(controlDiagnostic, "BluetoothManager");
        switch (opcode)
        {
            case ATVVProtocol.OpcodeCapabilitiesResp: // 0x0B
                var caps = ATVVProtocol.ParseCapabilities(data);
                AppLogger.Info($"ATVV response CapabilitiesResp (0x0B): Version=0x{caps?.Version:X4}, Codecs=0x{caps?.Codecs:X2}, FrameSize={caps?.FrameSize}", "BluetoothManager");
                lock (_stateLock)
                {
                    if (capturedConnGen != _connectionGeneration) return;
                    if (caps != null && caps.SampleRate == 16000 && (caps.Codecs & 0x02) != 0)
                    {
                        _capabilities = caps;
                        _frameSize = caps.FrameSize;
                        _capabilitiesTcs?.TrySetResult(caps);
                    }
                    else
                    {
                        _capabilitiesTcs?.TrySetResult(null);
                    }
                }
                break;

            case ATVVProtocol.OpcodeAudioStart: // 0x04
                if (ATVVProtocol.ParseAudioStart(data, out byte interaction, out byte codec, out byte sessionId, defaultCodec))
                {
                    AppLogger.Info($"ATVV packet AudioStart (0x04): Interaction=0x{interaction:X2}, Codec=0x{codec:X2}, SessionId={sessionId}", "BluetoothManager");
                    // Reject non-16kHz codec (e.g. 8kHz)
                    if (codec != 0x02)
                    {
                        AppLogger.Warn($"Rejecting non-16kHz codec (0x{codec:X2}), sending MicClose", "BluetoothManager");
                        TaskCompletionSource<bool>? openTcs = null;
                        int rejectedGeneration;
                        lock (_stateLock)
                        {
                            if (capturedConnGen != _connectionGeneration) return;
                            _smartToggle.Reset();
                            CancelSmartToggleReopenTimer();
                            rejectedGeneration = ++_sessionGeneration;
                            RememberCanceledVoiceOpen(sessionId);
                            openTcs = _audioStartTcs;
                            _audioStartTcs = null;
                            _audioPlayer.Stop();
                            _sessionState = BluetoothSessionState.Idle;
                            if (!_voiceSessionStartedEmitted) _voiceArbiter?.Release(this);
                            StopKeepaliveTimer();
                            StopSessionWatchdogTimer();
                            if (_voiceSessionStartedEmitted)
                            {
                                _voiceSessionStartedEmitted = false;
                                EndVoiceSession(CurrentEventAddress);
                            }
                        }
                        openTcs?.TrySetResult(false);
                        _ = SendClosePacketAsync(sessionId, capturedConnGen, rejectedGeneration);
                        return;
                    }

                    int observedSessionGeneration;
                    GattCharacteristic? handsFreeTx = null;
                    byte[]? handsFreeMicOpen = null;
                    CancellationToken handsFreeToken = CancellationToken.None;
                    ulong handsFreeToggleGeneration = 0;
                    bool handsFreeReturn = false;
                    lock (_stateLock)
                    {
                        if (capturedConnGen != _connectionGeneration) return;
                        observedSessionGeneration = _sessionGeneration;
                        if (_sessionState == BluetoothSessionState.Idle && _smartToggle.IsActive)
                        {
                            _smartToggle.Reset();
                            CancelSmartToggleReopenTimer();
                        }
                        if (_sessionState is BluetoothSessionState.Streaming or BluetoothSessionState.Opening && IsSmartToggleEligible())
                        {
                            if (_smartToggle.ShouldStopOnRemoteAudioStart(interaction, _currentSessionId, sessionId))
                            {
                                _smartToggle.EnterClosing();
                                CancelSmartToggleReopenTimer();
                                if (_currentSessionId != sessionId)
                                {
                                    _voiceNotifications.Enqueue(() => _ = SendClosePacketAsync(sessionId, capturedConnGen, observedSessionGeneration));
                                }
                                _voiceNotifications.Enqueue(() => _ = StopVoiceSessionAsync(capturedConnGen, observedSessionGeneration));
                                return;
                            }
                            if (_smartToggle.EnterHandsFreeActive() is { } handsFreeGeneration)
                            {
                                CancelSmartToggleReopenTimer();
                                Volatile.Write(ref _lastAudioPacketTimeMs, Environment.TickCount64);
                                _currentSessionId = sessionId;
                                _audioStopReceived = false;
                                Interlocked.Increment(ref _audioGeneration);
                                AppLogger.Info($"G9N9N smart-toggle reopened (SessionId={sessionId}); hands-free speech active", "BluetoothManager");
                                handsFreeToggleGeneration = handsFreeGeneration;
                                handsFreeTx = _txCharacteristic;
                                ushort handsFreeVersion = _capabilities?.Version ?? 0x0100;
                                byte handsFreeCodec = _capabilities?.SelectedCodec ?? 0x02;
                                handsFreeMicOpen = ATVVProtocol.BuildMicrophoneOpen(handsFreeVersion, handsFreeCodec);
                                handsFreeToken = _connectionCts?.Token ?? CancellationToken.None;
                                handsFreeReturn = _sessionState == BluetoothSessionState.Streaming;
                            }
                        }
                    }
                    if (handsFreeMicOpen is not null)
                    {
                        _ = SendHandsFreeReopenAckAsync(handsFreeTx, handsFreeMicOpen, handsFreeToken,
                            capturedConnGen, observedSessionGeneration, handsFreeToggleGeneration, sessionId);
                        if (handsFreeReturn) return;
                    }

                    // Xiaomi remotes can send AudioStart directly, without a HID
                    // voice key or StartSearch. Adopt that stream instead of closing it.
                    bool wasCancelledOrEnded = false;
                    bool canceledOpen = false;
                    bool remoteInitiated = false;
                    int remoteSessionGen = 0;

                    lock (_stateLock)
                    {
                        if (capturedConnGen != _connectionGeneration || observedSessionGeneration != _sessionGeneration) return;
                        long nowMs = Environment.TickCount64;
                        bool hasSessionId = data.Length >= 4;
                        bool isStaleDuplicateSession = hasSessionId && _lastEndedSessionId == sessionId &&
                            (nowMs - _lastEndedSessionTimeMs) < 500;
                        canceledOpen = _sessionState == BluetoothSessionState.Idle &&
                            ShouldRejectCanceledOpen(sessionId, hasSessionId, nowMs);

                        if (canceledOpen || _sessionState == BluetoothSessionState.Draining ||
                            (_sessionState == BluetoothSessionState.Idle && (!IsReady || isStaleDuplicateSession)))
                        {
                            wasCancelledOrEnded = true;
                            _lastEndedSessionId = sessionId;
                            _lastEndedSessionTimeMs = Environment.TickCount64;
                        }
                        else if (_sessionState == BluetoothSessionState.Idle)
                        {
                            if (!TryStartAudio())
                            {
                                wasCancelledOrEnded = true;
                                AppLogger.Error("Cannot accept remote AudioStart: audio output failed", component: "BluetoothManager");
                            }
                            else
                            {
                                _currentSessionId = sessionId;
                                _lastEndedSessionId = null;
                                _canceledVoiceOpen = null;
                                _audioStopReceived = false;
                                _sessionState = BluetoothSessionState.Opening;
                                remoteSessionGen = ++_sessionGeneration;
                                Interlocked.Increment(ref _audioGeneration);
                                _activeOpeningOperationId++;
                                remoteInitiated = true;
                                long now = Environment.TickCount64;
                                Volatile.Write(ref _lastAudioPacketTimeMs, now);
                                Volatile.Write(ref _sessionStartedTimeMs, now);
                            }
                        }
                        else if (_sessionState == BluetoothSessionState.Opening)
                        {
                            _currentSessionId = sessionId;
                            if (_audioStartTcs != null)
                            {
                                _sessionState = BluetoothSessionState.Streaming;
                                _voiceSessionStartedEmitted = true;
                                Volatile.Write(ref _lastAudioPacketTimeMs, Environment.TickCount64);
                                StartKeepaliveTimer();
                                StartSessionWatchdogTimer();
                                var confirmedOpenTcs = _audioStartTcs;
                                _audioStartTcs = null;
                                QueueVoiceStarted(CurrentEventAddress, confirmedOpenTcs);
                            }
                        }
                    }

                    if (wasCancelledOrEnded)
                    {
                        AppLogger.Info($"AudioStart received while state={_sessionState}/cancelPending={canceledOpen}, sending close", "BluetoothManager");
                        _ = SendClosePacketAsync(sessionId, capturedConnGen, observedSessionGeneration);
                    }
                    else if (remoteInitiated)
                    {
                        // 遥控器主动发起的会话必须由我们回 MIC_OPEN 确认开麦。
                        // 漏发这一步时遥控器等不到确认，0.2 秒左右就自己发 AudioStop 取消，
                        // 音频一帧都传不过来——实测日志里只有 MIC_CLOSE、从无 MIC_OPEN 就是这个症状。
                        GattCharacteristic? openTx = null;
                        ushort openVersion = 0x0100;
                        byte openCodec = 0x02;
                        CancellationToken openToken = CancellationToken.None;
                        lock (_stateLock)
                        {
                            openTx = _txCharacteristic;
                            openVersion = _capabilities?.Version ?? 0x0100;
                            openCodec = _capabilities?.SelectedCodec ?? 0x02;
                            openToken = _connectionCts?.Token ?? CancellationToken.None;
                        }
                        if (openTx is not null)
                        {
                            byte[] micOpen = ATVVProtocol.BuildMicrophoneOpen(openVersion, openCodec);
                            AppLogger.Info($"ATVV control out: MIC_OPEN (0x{ATVVProtocol.OpcodeMicrophoneOpen:X2}), bytes={Convert.ToHexString(micOpen)}, sessionId={sessionId}", "BluetoothManager");
                            _ = SendMicrophoneOpenForRemoteSessionAsync(openTx, micOpen, openToken, sessionId, capturedConnGen, remoteSessionGen);
                        }
                        else
                        {
                            AppLogger.Warn($"无法为遥控器发起的会话 {sessionId} 发送 MIC_OPEN：发送特征不可用", "BluetoothManager");
                        }

                        try
                        {
                            bool rollbackSendClose = false;
                            lock (_stateLock)
                            {
                                if (capturedConnGen != _connectionGeneration || remoteSessionGen != _sessionGeneration)
                                {
                                    return;
                                }
                                if (_sessionState != BluetoothSessionState.Opening)
                                {
                                    _audioPlayer.Stop();
                                    _sessionState = BluetoothSessionState.Idle;
                                    if (!_voiceSessionStartedEmitted) _voiceArbiter?.Release(this);
                                    rollbackSendClose = true;
                                }
                                else
                                {
                                    _sessionState = BluetoothSessionState.Streaming;
                                    _voiceSessionStartedEmitted = true;
                                    StartKeepaliveTimer();
                                    StartSessionWatchdogTimer();
                                    ulong eventAddress = CurrentEventAddress;
                                    _voiceNotifications.Enqueue(() => VoiceButtonPressed?.Invoke(eventAddress));
                                    QueueVoiceStarted(eventAddress);
                                }
                            }
                            if (rollbackSendClose)
                            {
                                _ = SendClosePacketAsync(sessionId, capturedConnGen, remoteSessionGen);
                                return;
                            }
                            AppLogger.Info($"Accepted remote-initiated voice session {sessionId}. State -> Streaming", "BluetoothManager");
                        }
                        catch (Exception ex)
                        {
                            AppLogger.Error("Exception while starting remote-initiated voice session", ex, "BluetoothManager");
                            bool shouldClose = false;
                            lock (_stateLock)
                            {
                                if (capturedConnGen == _connectionGeneration && remoteSessionGen == _sessionGeneration)
                                {
                                    StopKeepaliveTimer();
                                    StopSessionWatchdogTimer();
                                    _audioPlayer.Stop();
                                    _sessionState = BluetoothSessionState.Idle;
                                    if (_voiceSessionStartedEmitted)
                                    {
                                        _voiceSessionStartedEmitted = false;
                                        EndVoiceSession(CurrentEventAddress);
                                    }
                                    else
                                    {
                                        _voiceArbiter?.Release(this);
                                    }
                                    shouldClose = true;
                                }
                            }
                            if (shouldClose) _ = SendClosePacketAsync(sessionId, capturedConnGen, remoteSessionGen);
                        }
                    }
                }
                break;

            case ATVVProtocol.OpcodeMicrophoneRefused: // 0x0C
                AppLogger.Warn("ATVV packet MicrophoneRefused (0x0C) received from remote", "BluetoothManager");
                TaskCompletionSource<bool>? refusedOpenTcs = null;
                lock (_stateLock)
                {
                    if (capturedConnGen != _connectionGeneration) return;
                    _activeOpeningOperationId++;
                    _smartToggle.Reset();
                    CancelSmartToggleReopenTimer();
                    refusedOpenTcs = _audioStartTcs;
                    _audioStartTcs = null;
                    if (_sessionState == BluetoothSessionState.Opening || _sessionState == BluetoothSessionState.Streaming)
                    {
                        StopKeepaliveTimer();
                        StopSessionWatchdogTimer();
                        _audioPlayer.Stop();
                        _sessionState = BluetoothSessionState.Idle;
                        if (!_voiceSessionStartedEmitted) _voiceArbiter?.Release(this);
                        if (_voiceSessionStartedEmitted)
                        {
                            _voiceSessionStartedEmitted = false;
                            EndVoiceSession(CurrentEventAddress);
                        }
                    }
                }
                refusedOpenTcs?.TrySetResult(false);
                break;

            case ATVVProtocol.OpcodeAudioSync: // 0x0A
                if (ATVVProtocol.ParseAudioSync(data, out short predictor, out byte stepIndex, out ushort frameNumber))
                {
                    EnqueueAudioSync(capturedAudioGen, predictor, stepIndex, frameNumber);
                }
                break;

            case ATVVProtocol.OpcodeStartSearch: // 0x08
                AppLogger.Info("ATVV packet StartSearch (0x08) received from remote (voice key pressed)", "BluetoothManager");
                lock (_stateLock)
                {
                    if (capturedConnGen != _connectionGeneration) return;
                    ulong searchAddress = CurrentEventAddress;
                    _voiceNotifications.Enqueue(() => VoiceButtonPressed?.Invoke(searchAddress));
                    if (_voiceArbiter?.Owner is { } owner && owner != this ||
                        _sessionState == BluetoothSessionState.Draining) return;

                    if (_sessionState == BluetoothSessionState.Idle && _smartToggle.IsActive)
                    {
                        _smartToggle.Reset();
                        CancelSmartToggleReopenTimer();
                    }

                    if (IsSmartToggleEligible())
                    {
                        if (_smartToggle.ShouldStopOnRemoteOpenRequest())
                        {
                            AppLogger.Info("G9N9N smart-toggle voice key pressed again; stopping hands-free session", "BluetoothManager");
                            _smartToggle.EnterClosing();
                            CancelSmartToggleReopenTimer();
                            int closingSession = _sessionGeneration;
                            _voiceNotifications.Enqueue(() => _ = StopVoiceSessionAsync(capturedConnGen, closingSession));
                            return;
                        }
                        if (!_smartToggle.IsActive) _smartToggle.BeginPhysicalPress(Environment.TickCount64);
                    }

                    if (_sessionState == BluetoothSessionState.Idle) _ = StartVoiceSessionAsync();
                }
                break;

            case ATVVProtocol.OpcodeAudioStop: // 0x00
                byte stopReason = data.Length > 1 ? data[1] : (byte)0xFF;
                string stopReasonText = data.Length > 1 ? $"0x{data[1]:X2}" : "missing";
                bool isRemotePhysicalStop = stopReason != 0x00;
                BluetoothSessionState stopObservedState;
                byte? stopObservedSessionId;
                int stopObservedSessionGeneration;
                ulong? reopenGeneration = null;
                TaskCompletionSource<bool>? stopCompletion;
                lock (_stateLock)
                {
                    if (capturedConnGen != _connectionGeneration) return;
                    stopObservedState = _sessionState;
                    stopObservedSessionId = _currentSessionId;
                    stopObservedSessionGeneration = _sessionGeneration;
                    if (_sessionState == BluetoothSessionState.Idle)
                    {
                        _canceledVoiceOpen = null;
                        if (_smartToggle.IsActive)
                        {
                            _smartToggle.Reset();
                            CancelSmartToggleReopenTimer();
                        }
                        // The remote re-sends AudioStop for an already finished session and after
                        // ordinary button presses; nothing changes state here, so keep it at DEBUG.
                        AppLogger.Debug($"ATVV AudioStop received while idle: Reason={stopReasonText}, State={stopObservedState}, SessionId={(stopObservedSessionId.HasValue ? stopObservedSessionId.Value.ToString() : "none")}", "BluetoothManager");
                        return;
                    }
                    _audioStopReceived = true;
                    stopCompletion = _audioStopTcs;

                    if (stopObservedState is BluetoothSessionState.Streaming or BluetoothSessionState.Opening &&
                        IsSmartToggleEligible() && _smartToggle.IsActive)
                    {
                        if (_smartToggle.TryBeginReopenOnPhysicalStop(isRemotePhysicalStop, _canceledVoiceOpen.HasValue,
                            Environment.TickCount64, out ulong generation, out var phaseBeforeStop,
                            ConnectedDeviceInformation?.ProductVersion))
                        {
                            reopenGeneration = generation;
                            ScheduleSmartToggleReopenTimeout(generation);
                        }
                        else
                        {
                            if (phaseBeforeStop == G9N9NSmartToggleSession.Phase.PhysicalPressed && isRemotePhysicalStop)
                            {
                                AppLogger.Info($"G9N9N smart-toggle stop without reopen (Phase={phaseBeforeStop}, Reason={stopReasonText}, pressElapsedMs={_smartToggle.GetPhysicalPressElapsedMs(Environment.TickCount64)}); stopping hold-to-talk session", "BluetoothManager");
                            }
                            else
                            {
                                AppLogger.Info($"G9N9N smart-toggle session ended on AudioStop (Phase={phaseBeforeStop}, Reason={stopReasonText}); resetting smart-toggle state", "BluetoothManager");
                            }
                            _smartToggle.Reset();
                            CancelSmartToggleReopenTimer();
                        }
                    }
                }
                AppLogger.Info($"ATVV AudioStop received: Reason={stopReasonText}, State={stopObservedState}, SessionId={(stopObservedSessionId.HasValue ? stopObservedSessionId.Value.ToString() : "none")}", "BluetoothManager");
                stopCompletion?.TrySetResult(true);

                if (reopenGeneration is { } reopen)
                {
                    AppLogger.Info("G9N9N physical voice key short tap; reopening for hands-free smart-toggle", "BluetoothManager");
                    _ = ReopenMicrophoneAsync(capturedConnGen, stopObservedSessionGeneration, reopen);
                    return;
                }

                if (stopObservedState == BluetoothSessionState.Streaming || stopObservedState == BluetoothSessionState.Opening)
                {
                    _ = StopVoiceSessionAsync(capturedConnGen, stopObservedSessionGeneration);
                }
                break;
        }
    }

    public void Disconnect() => Disconnect(string.Empty);

    private void Disconnect(string? disconnectReason, BluetoothLEDevice? expectedDevice = null,
        int? expectedConnectionGeneration = null, bool reportAttemptFailure = false)
    {
        bool hadConnection = false;
        ulong disconnectedAddress = 0;

        BluetoothLEDevice? devToDispose = null;
        CancellationTokenSource? ctsToCancel = null;
        TaskCompletionSource<bool>? openTcsToCancel = null;
        long disconnectAudioEpoch;

        lock (_stateLock)
        {
            if (expectedDevice != null && _connectedDevice != expectedDevice ||
                expectedConnectionGeneration.HasValue && expectedConnectionGeneration != _connectionGeneration)
                return;
            disconnectedAddress = _connectedDevice?.BluetoothAddress ?? (ulong)Volatile.Read(ref _deviceAddress);
            _connectionGeneration++;
            _sessionGeneration++;
            _activeOpeningOperationId++;
            Interlocked.Increment(ref _audioGeneration);
            disconnectAudioEpoch = Interlocked.Increment(ref _audioPlayerEpoch);
            ctsToCancel = _connectionCts;
            _connectionCts = null;
            openTcsToCancel = _audioStartTcs;
            _audioStartTcs = null;

            _sessionState = BluetoothSessionState.Idle;
            _canceledVoiceOpen = null;
            StopKeepaliveTimer();
            StopSessionWatchdogTimer();
            _smartToggle.Reset();
            CancelSmartToggleReopenTimer();
            if (_voiceSessionStartedEmitted)
            {
                _voiceSessionStartedEmitted = false;
                EndVoiceSession(disconnectedAddress);
            }
            else
            {
                _voiceArbiter?.Release(this);
            }

            if (_connectedDevice != null)
            {
                hadConnection = true;
                devToDispose = _connectedDevice;
                _connectedDevice.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
                _connectedDevice = null;
            }

            if (_audioCharacteristic != null)
            {
                try { _audioCharacteristic.ValueChanged -= OnAudioValueChanged; } catch { /* 清理路径：失败可忽略 */ }
                _audioCharacteristic = null;
            }

            if (_controlCharacteristic != null)
            {
                try { _controlCharacteristic.ValueChanged -= OnControlValueChanged; } catch { /* 清理路径：失败可忽略 */ }
                _controlCharacteristic = null;
            }

            if (_batteryCharacteristic != null)
            {
                try { _batteryCharacteristic.ValueChanged -= _batteryLevelChangedHandler!; } catch { /* 清理路径：失败可忽略 */ }
                _batteryLevelChangedHandler = null;
                _batteryCharacteristic = null;
            }

            if (_batteryService != null)
            {
                try { _batteryService.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                _batteryService = null;
            }

            _batteryLevel = -1;

            if (_gattService != null)
            {
                try { _gattService.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                _gattService = null;
            }

            _txCharacteristic = null;
            _capabilities = null;
            _currentSessionId = null;
            IsReady = false;
            _lastEndedSessionId = null;
            _audioStopReceived = false;
            ConnectedDeviceContainerId = null;
            ConnectedDeviceInformation = null;
            ConnectedEtwAttributeFilter = default;
            _capabilitiesTcs?.TrySetCanceled();
            _audioStopTcs?.TrySetCanceled();
        }

        // ConnectAsync resets the manager through this method before every attempt, so an
        // unconditional "Disconnect initiated" line made a fresh connect look like a dropped
        // link. Only report a teardown when there was something to tear down.
        if (hadConnection)
        {
            AppLogger.Info($"Disconnect initiated: cleaning up Bluetooth connection and audio resources (addr=0x{disconnectedAddress:X12})", "BluetoothManager");
        }
        else
        {
            AppLogger.Debug("Disconnect called with no active connection; nothing to tear down", "BluetoothManager");
        }

        try { ctsToCancel?.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
        ctsToCancel?.Dispose();
        openTcsToCancel?.TrySetResult(false);

        lock (_audioPlayerGate)
        {
            if (Volatile.Read(ref _audioPlayerEpoch) == disconnectAudioEpoch)
            {
                _audioPlayer.Stop();
            }
        }

        PublishVoiceNotifications();

        if (hadConnection || reportAttemptFailure)
        {
            ConnectionStatusChanged?.Invoke(disconnectedAddress, false, disconnectReason ?? string.Empty);
        }

        devToDispose?.Dispose();
    }

    // Call with _stateLock held.
    private bool TryStartAudio()
    {
        if (_voiceArbiter?.TryAcquire(this) == false)
        {
            AppLogger.Info($"Ignoring voice from '{ConnectedDeviceName}': another session owns the microphone", "BluetoothManager");
            return false;
        }
        bool started = false;
        try
        {
            Interlocked.Increment(ref _audioPlayerEpoch);
            lock (_audioPlayerGate)
            {
                started = _audioPlayer.Start(waitForShortcut: true);
            }

            // 本地识别不依赖任何外部声卡设备，闸门就绪即可开麦。
            if (!started)
            {
                ulong address = CurrentEventAddress;
                _voiceNotifications.Enqueue(() => AudioOutputFailed?.Invoke(address, "音频通道未就绪"));
            }
            return started;
        }
        finally
        {
            if (!started) _voiceArbiter?.Release(this);
        }
    }

    private void EndVoiceSession(ulong bluetoothAddress)
    {
        // 增益标定：会话结束时把本段原始音频落盘（仅诊断开关打开时生效）。
        FlushGainCapture();

        int connection = _connectionGeneration;
        int session = _sessionGeneration;
        _voiceArbiter?.Release(this);
        _voiceNotifications.Enqueue(() =>
        {
            bool isCurrent;
            lock (_stateLock)
            {
                // 新的会话已经开始（代次前进）时，这条旧会话的结束通知已过期：
                // 再发出去会让上层把刚开的新会话误当成该结束的那一轮。
                isCurrent = connection == _connectionGeneration && session == _sessionGeneration;
            }

            if (isCurrent) VoiceSessionEnded?.Invoke(bluetoothAddress);
            else AppLogger.Debug("Skip stale VoiceSessionEnded notification", "BluetoothManager");
        });
    }

    /// <summary>
    /// 把本次会话采集到的「未加增益」原始音频写成 WAV，供增益标定分析。
    /// 仅在设置了 REMOTEBUDDY_GAIN_CAPTURE 环境变量时生效。
    /// </summary>
    private void FlushGainCapture()
    {
        if (_gainCaptureDirectory is null) return;

        short[] captured;
        lock (_audioLock)
        {
            if (_gainCaptureBuffer.Count == 0) return;
            captured = _gainCaptureBuffer.ToArray();
            _gainCaptureBuffer.Clear();
            _gainCaptureLimitLogged = false;
        }

        try
        {
            int index = Interlocked.Increment(ref _gainCaptureSessionIndex);
            string path = Path.Combine(_gainCaptureDirectory, $"raw-{index:D3}.wav");
            using var fs = File.Create(path);
            using var bw = new BinaryWriter(fs);

            int dataBytes = captured.Length * 2;
            bw.Write(new[] { 'R', 'I', 'F', 'F' });
            bw.Write(36 + dataBytes);
            bw.Write(new[] { 'W', 'A', 'V', 'E' });
            bw.Write(new[] { 'f', 'm', 't', ' ' });
            bw.Write(16);
            bw.Write((short)1);        // PCM 格式
            bw.Write((short)1);        // 单声道
            bw.Write(16000);           // 采样率
            bw.Write(16000 * 2);       // 字节率
            bw.Write((short)2);        // 块对齐
            bw.Write((short)16);       // 位深
            bw.Write(new[] { 'd', 'a', 't', 'a' });
            bw.Write(dataBytes);
            foreach (short sample in captured) bw.Write(sample);

            AppLogger.Info($"增益标定原始音频已保存：{path}（{captured.Length} 个样本）", "BluetoothManager");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"增益标定音频保存失败：{ex.Message}", "BluetoothManager");
        }
    }

    /// <summary>
    /// 是否已注入本地语音识别引擎。
    /// </summary>
    public bool HasSpeechRecognizer => Volatile.Read(ref _speechRecognizer) is not null;

    /// <summary>
    /// 挂上识别引擎。引擎初始化要三秒，启动时先留空，加载完再到这里补上。
    /// </summary>
    public void AttachSpeechRecognizer(Audio.LocalSpeechRecognizer recognizer)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        Volatile.Write(ref _speechRecognizer, recognizer);
    }

    /// <summary>
    /// 开始新一轮说话前清空识别缓冲。
    /// </summary>
    public void ResetSpeechBuffer()
    {
        // 读引用也要用 Volatile：热词重载会在别的线程上换引擎，普通读可能拿到旧引用。
        try
        {
            Volatile.Read(ref _speechRecognizer)?.Reset();
        }
        catch (ObjectDisposedException)
        {
            // 正好撞上换引擎、旧引擎被销毁，这一轮清空丢掉即可。
        }

        // 增益标定采集缓冲同步清空，防止上一段残留混进下一段。
        if (_gainCaptureDirectory is not null)
        {
            lock (_audioLock)
            {
                _gainCaptureBuffer.Clear();
                _gainCaptureLimitLogged = false;
            }
        }
    }

    /// <summary>
    /// 把「单次语音最长时长」的计时起点挪到此刻。
    /// 连续语音模式下每上屏一段就重来一次，长时间连着说也不会被总时长掐断。
    /// </summary>
    public void ExtendVoiceSession() => Volatile.Write(ref _sessionStartedTimeMs, Environment.TickCount64);

    /// <summary>
    /// 把当前已累积的音频原子地取成一份会话快照并清空实时缓冲。
    /// 松手时调用，保证下一轮会话的清空 / 追加不会串进这一轮。
    /// </summary>
    public ISpeechRecognition? CaptureSpeechRecognition() =>
        Volatile.Read(ref _speechRecognizer)?.CaptureRecognition();

    /// <summary>
    /// 对本次会话累积的音频做一次性识别，返回识别文字。
    /// 未注入识别引擎或音频过短时返回空字符串。
    /// </summary>
    public string RecognizeSpeech()
    {
        try
        {
            return Volatile.Read(ref _speechRecognizer)?.Recognize() ?? string.Empty;
        }
        catch (Exception ex)
        {
            AppLogger.Error("本地语音识别失败", ex, "BluetoothManager");
            return string.Empty;
        }
    }

    bool IBluetoothManager.HasSpeechRecognizer => HasSpeechRecognizer;
    void IBluetoothManager.ResetSpeechBuffer() => ResetSpeechBuffer();
    string IBluetoothManager.RecognizeSpeech() => RecognizeSpeech();

    /// <summary>上一次识别为什么没出字，直接取当前引擎的判定。</summary>
    public SpeechEmptyReason LastSpeechEmptyReason =>
        Volatile.Read(ref _speechRecognizer)?.LastEmptyReason ?? SpeechEmptyReason.NoEngine;

    /// <summary>当前引擎是否已经崩过（崩过之后每次都会返回空，直到被换掉）。</summary>
    public bool HasSpeechRecognizerFaulted => Volatile.Read(ref _speechRecognizer)?.IsFaulted == true;

    private void QueueVoiceStarted(ulong address, TaskCompletionSource<bool>? confirmation = null)
    {
        int connection = _connectionGeneration;
        int session = _sessionGeneration;
        _voiceNotifications.Enqueue(() =>
        {
            bool isCurrent;
            lock (_stateLock)
            {
                isCurrent = connection == _connectionGeneration && session == _sessionGeneration &&
                    _sessionState == BluetoothSessionState.Streaming;
            }

            try
            {
                if (isCurrent) VoiceSessionStarted?.Invoke(address);
            }
            finally
            {
                confirmation?.TrySetResult(isCurrent);
            }
        });
    }

    // State changes enqueue under _stateLock. A single caller publishes them in
    // FIFO order after leaving the lock, including events queued by subscribers.
    private void PublishVoiceNotifications()
    {
        if (Monitor.IsEntered(_stateLock)) return;
        lock (_stateLock)
        {
            if (_publishingVoiceNotifications || _voiceNotifications.Count == 0) return;
            _publishingVoiceNotifications = true;
        }

        while (true)
        {
            Action notify;
            lock (_stateLock)
            {
                if (!_voiceNotifications.TryDequeue(out notify!))
                {
                    _publishingVoiceNotifications = false;
                    return;
                }
            }

            try { notify(); }
            catch (Exception ex)
            {
                AppLogger.Error("Voice event subscriber failed", ex, "BluetoothManager");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopScanning();
        _watcher.Received -= OnAdvertisementReceived;
        Disconnect();
        _audioChannel.Writer.TryComplete();
        try { _audioWorkerTask.Wait(2000); } catch { /* 清理路径：失败可忽略 */ }
        lock (_audioLock)
        {
            lock (_audioPlayerGate)
            {
                _audioPlayer.Dispose();
            }
        }
    }
}

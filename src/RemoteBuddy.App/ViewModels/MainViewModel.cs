// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Config;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Core.Protocols;
using RemoteBuddy.Platform.Windows.Bluetooth;
using RemoteBuddy.Platform.Windows.Input;

namespace RemoteBuddy.App.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private record struct ActiveVoiceSession(
        ulong DeviceAddress,
        long Token,
        VoiceTriggerMode TriggerMode,
        Action? ReleaseAudio,
        VoiceInputSession? InputSession,
        int HudGeneration);

    private readonly ConfigService _configService;
    private readonly IBluetoothManager _bluetoothManager;
    private readonly RawInputReceiver _rawInputReceiver = new();
    private readonly Dictionary<ulong, HidDeviceReader> _hidReaders = new();
    private readonly ChromecastButtonReceiver _chromecastButtonReceiver = new();
    private readonly RemoteVoiceKeyGuard _voiceKeyGuard;
    internal IAppComposerFocus AppComposerFocusForTest { get; set; } = new AppComposerFocus();
    private readonly object _voiceLifecycleLock = new();
    private ActiveVoiceSession? _activeVoiceSession;
    private long _voiceEventSeq;
    private long _latestStartToken;
    private long _lastEndedToken;
    private ulong _liveVoiceAddress;
    private long _liveVoiceToken;
    private ulong _voiceKeyGuardOwnerAddress;
    // 本地语音输入服务。为空时走原有的快捷键注入路径；注入后识别结果直接上屏并回车。
    private LocalVoiceInputService? _localVoiceInput;

    // 限制试说原文只回到当前轮向导。浮层通过 Token 区分每轮的无文本通知。
    private int _voiceHudGeneration;

    // 排空期间又按了一次语音键：记下来，等上一句收尾回到空闲立刻开始，避免快速连说丢按。
    private ulong _pendingVoiceStartAddress;

    // 后台识别 / 注入串成先进先出队列：上一句的粘贴与回车没做完前，下一句不会插进去，
    // 快速连说两句也能按说话顺序上屏。
    private readonly object _voiceProcessingLock = new();
    private Task _voiceProcessingTail = Task.CompletedTask;

    // 「引擎还没加载完就按了语音键」每次进程只记一次：这是启动窗口的问题，
    // 记多了对诊断没有新信息，只会把日志刷满。
    private bool _voiceEngineMissingLogged;

    internal Func<bool> IsAdministratorForTest { get; set; } = BluetoothAdapterHelper.IsAdministrator;
    internal Func<string, bool> SendShortcutClickForTest { get; set; } = NativeInputSender.SendShortcutClick;
    internal Func<string, bool> SendVoiceShortcutDownForTest { get; set; } = NativeInputSender.SendShortcutDown;
    internal Func<string, bool> SendVoiceShortcutUpForTest { get; set; } = NativeInputSender.SendShortcutUp;
    internal Func<string, bool> SendVoiceShortcutClickForTest { get; set; } = NativeInputSender.SendShortcutClick;
    internal Func<MediaCommand, bool> SendMediaForTest { get; set; } = NativeInputSender.SendMedia;
    internal Func<bool> RestartAsAdministratorForTest { get; set; } = BluetoothAdapterHelper.RestartAppAsAdministrator;
    internal Func<Guid, bool> ResumeOnboardingAsAdministrator { get; set; } = id => BluetoothAdapterHelper.RestartAppAsAdministrator(id);
    internal Func<Task<(bool Success, string Message)>> RestartBluetoothAdapterForTest { get; set; } = BluetoothAdapterHelper.RestartBluetoothAdapterAsync;
    private Func<bool>? _isBthPortConfiguredForTest;
    internal Func<bool>? IsBthPortConfiguredForTest
    {
        get => _isBthPortConfiguredForTest;
        set
        {
            _isBthPortConfiguredForTest = value;
            EnvironmentVm?.ResetBthPortRegistryBaselineForTest();
        }
    }

    private Func<int>? _bthPortRevisionForTest;
    internal Func<int>? BthPortRevisionForTest
    {
        get => _bthPortRevisionForTest;
        set
        {
            _bthPortRevisionForTest = value;
            EnvironmentVm?.ResetBthPortRegistryBaselineForTest();
        }
    }

    internal Func<bool>? IsBthPortJustConfiguredForTest { get; set; }
    internal ActionFeedbackCenter ActionFeedbackCenter { get; }

    internal enum InputSource { Direct, RawInput, HidReader, Etw }

    private const int DirectPassthroughWatchdogMilliseconds = 60_000;

    private sealed class HeldDirectPassthrough(
        ulong address,
        RemoteButton button,
        ushort virtualKey,
        bool usesApplicationOverride,
        ForegroundApplication? capturedForeground)
    {
        public ulong Address { get; } = address;
        public RemoteButton Button { get; } = button;
        public ushort VirtualKey { get; } = virtualKey;
        public bool UsesApplicationOverride { get; } = usesApplicationOverride;
        public ForegroundApplication? CapturedForeground { get; } = capturedForeground;
        public Action? CancelRepeatTimer { get; set; }
        public Action? CancelWatchdogTimer { get; set; }
        public bool HasActiveRepeat => CancelRepeatTimer != null;

        public void CancelRepeat()
        {
            CancelRepeatTimer?.Invoke();
            CancelRepeatTimer = null;
        }

        public void CancelTimers()
        {
            CancelRepeat();
            CancelWatchdogTimer?.Invoke();
            CancelWatchdogTimer = null;
        }
    }

    private readonly Dictionary<ulong, RemoteButtonGestures> _gestures = new();
    private readonly Dictionary<ulong, Dictionary<(RemoteButton Button, bool Down), (long Time, InputSource Source)>> _dedup = new();
    private readonly Dictionary<(ulong Address, RemoteButton Button), bool> _buttonLogicalDown = new();
    private readonly Dictionary<(ulong Address, RemoteButton Button), HeldDirectPassthrough> _heldDirectPassthrough = new();
    private readonly CommonPhraseStore _commonPhraseStore;
    private readonly CommonPhraseRouting _commonPhraseRouting = new();
    private bool _isCommonPhraseOverlayOpen;
    private CommonPhraseTarget? _commonPhraseTarget;
    private readonly HashSet<ulong> _voiceOverlayDismissHeld = new();
    internal ICommonPhraseInserter CommonPhraseInserterForTest { get; set; } = new WindowsCommonPhraseInserter();
    internal nint CommonPhraseTargetWindowHandle => _commonPhraseTarget?.WindowHandle ?? 0;
    private readonly HashSet<ulong> _readyAddresses = new();
    private readonly Dictionary<IntPtr, ulong> _rawAddresses = new();
    private readonly HashSet<IntPtr> _nonTargetRawHandles = new();
    private readonly HashSet<(ulong Address, InputSource Source, string Outcome)> _loggedButtonRoutes = [];
    // Key-mapping diagnostics are deduplicated by the full resolution signature
    // so repeated presses of the same button in the same app do not flood the log.
    private readonly HashSet<(ulong Address, RemoteButton Button, string Signature)> _loggedMappingResolutions = [];
    private readonly Action<ConfiguredButtonAction>? _executeMappingOverride;
    private EtwButtonSource[] _etwSources = [];
    private Task<bool>? _etwStartTask;
    private Task? _etwConfigurationTask;
    private bool _etwSourceUpdateFailed;
    private volatile bool _etwPacketEventSeen;
    private bool _isEtwStreamSilent;
    // 一段静默里只就地重登记一次提供者；重建会话或驱动重载后才会重新给机会。
    private bool _etwSelfHealAttempted;
    // 本次运行里是否已经点过「重启蓝牙」—— 决定横幅能不能继续承诺这个动作。
    private bool _etwAdapterRestartAttempted;
    private int _probeRetryCompletedGeneration;
    internal Func<EtwButtonSource[], Task<bool>>? StartEtwCaptureForTest { get; set; }
    internal Func<EtwButtonSource[], Task<bool>>? UpdateEtwSourcesForTest { get; set; }
    internal int[] ProbeRetryDelaysMsForTest { get; set; } = [1500, 3000, 6000];
    internal bool IsEtwRunningForTest { get; set; }
    private bool IsEtwEffectivelyRunning => IsEtwRunningForTest || _chromecastButtonReceiver.IsRunning;
    private CancellationTokenSource? _etwStartCts;
    private CancellationTokenSource? _probeRetryCts;
    private readonly HashSet<ulong> _unboundEtwAddresses = [];
    private readonly HashSet<ulong> _boundEtwAddresses = [];
    private readonly HashSet<ulong> _confirmedBleTrafficAddresses = [];
    private readonly object _etwProbeLock = new();
    private readonly SemaphoreSlim _etwProbeSerializeLock = new(1, 1);
    private long _etwProbeRound;
    private bool _etwElevationDeclined;
    private bool _voiceKeyGuardInstalled;
    internal Func<ushort, bool, bool, bool> SendDirectPassthroughKeyForTest { get; set; } =
        (vk, isKeyUp, _) => NativeInputSender.SendKey(vk, isKeyUp);
    internal Func<int, Action, Action> ScheduleDirectPassthroughTimerForTest { get; set; } = ScheduleButtonGesture;
    internal Func<DirectPassthroughRepeatTiming?> DirectPassthroughRepeatTimingForTest { get; set; } =
        NativeInputSender.GetSystemDirectPassthroughRepeatTiming;
    internal Func<ForegroundApplication?> CaptureForegroundApplicationForTest { get; set; } = ForegroundApplication.Capture;

    private void ResetGestures()
    {
        foreach (var gestures in _gestures.Values) gestures.Reset();
        _gestures.Clear();
        _dedup.Clear();
        _buttonLogicalDown.Clear();
        ReleaseHeldDirectPassthrough(null);
    }

    private void ResetDeviceGestures(ulong address)
    {
        if (_gestures.Remove(address, out var gestures)) gestures.Reset();
        _dedup.Remove(address);
        foreach (var key in _buttonLogicalDown.Keys.Where(k => k.Address == address).ToArray())
            _buttonLogicalDown.Remove(key);
        ReleaseHeldDirectPassthrough(address);
        _voiceOverlayDismissHeld.Remove(address);
        string phraseSource = GetPhraseRoutingSource(address);
        if (string.Equals(_commonPhraseRouting.Owner, phraseSource, StringComparison.Ordinal))
        {
            CloseCommonPhraseOverlay();
        }
        _commonPhraseRouting.Reset(phraseSource);
    }

    private void ReleaseHeldDirectPassthrough(ulong? address)
    {
        foreach (var key in _heldDirectPassthrough.Keys.Where(e => address == null || e.Address == address.Value).ToArray())
        {
            ReleaseDirectPassthroughKey(key.Address, key.Button, clearLogicalDown: false, reason: "reset");
        }
    }

    private bool ReleaseDirectPassthroughKey(
        ulong address,
        RemoteButton button,
        bool clearLogicalDown = false,
        string reason = "release")
    {
        if (!_heldDirectPassthrough.Remove((address, button), out var entry)) return false;

        bool hadActiveRepeat = entry.HasActiveRepeat;
        entry.CancelTimers();
        if (clearLogicalDown)
        {
            _buttonLogicalDown[(address, button)] = false;
        }

        var remaining = _heldDirectPassthrough.Values.FirstOrDefault(e => e.VirtualKey == entry.VirtualKey);
        if (remaining == null)
        {
            SendDirectPassthroughKeyForTest(entry.VirtualKey, true, false);
            AppLogger.Info(
                $"Direct passthrough release: addr=0x{address:X12}, button={button}, vk=0x{entry.VirtualKey:X2}, reason={reason}",
                "MainViewModel");
        }
        else if (hadActiveRepeat && !_heldDirectPassthrough.Values.Any(e => e.VirtualKey == entry.VirtualKey && e.HasActiveRepeat))
        {
            var remainingDevice = KnownRemotes().FirstOrDefault(device => device.BluetoothAddress == remaining.Address);
            if (remainingDevice != null && _bluetoothManager.IsDeviceReady(remaining.Address))
            {
                var currentForeground = CaptureForegroundApplicationForTest();
                StartDirectPassthroughRepeatIfNeeded(remaining, remainingDevice, currentForeground, useRepeatIntervalImmediately: true);
            }
        }
        return true;
    }

    private void StartDirectPassthroughRepeatIfNeeded(
        HeldDirectPassthrough entry,
        RemoteDevice sourceDevice,
        ForegroundApplication? currentForeground,
        bool useRepeatIntervalImmediately)
    {
        entry.CancelRepeat();
        if (currentForeground is { IsRemoteBuddyProcess: true }) return;
        if (DirectPassthroughRepeatTimingForTest() is not { } timing) return;

        int nextDelay = useRepeatIntervalImmediately ? timing.RepeatIntervalMilliseconds : timing.InitialDelayMilliseconds;
        ScheduleNextTick(nextDelay);

        void ScheduleNextTick(int delayMilliseconds)
        {
            entry.CancelRepeatTimer = ScheduleDirectPassthroughTimerForTest(delayMilliseconds, OnRepeatTick);
        }

        void OnRepeatTick()
        {
            entry.CancelRepeatTimer = null;
            if (!_heldDirectPassthrough.TryGetValue((entry.Address, entry.Button), out var activeEntry) ||
                !ReferenceEquals(activeEntry, entry) ||
                !_buttonLogicalDown.GetValueOrDefault((entry.Address, entry.Button), false) ||
                !_bluetoothManager.IsDeviceReady(entry.Address))
            {
                return;
            }

            if (ActiveOnboardingVm != null || IsMappingPreviewSuppressed() || _isCommonPhraseOverlayOpen)
            {
                ReleaseDirectPassthroughKey(entry.Address, entry.Button, clearLogicalDown: false, reason: "ui_interrupted");
                return;
            }

            var nowForeground = CaptureForegroundApplicationForTest();
            if (nowForeground is { IsRemoteBuddyProcess: true })
            {
                ReleaseDirectPassthroughKey(entry.Address, entry.Button, clearLogicalDown: false, reason: "self_app_frontmost");
                return;
            }

            if (entry.UsesApplicationOverride &&
                entry.CapturedForeground is { } captured &&
                !IsSameForegroundApplication(captured, nowForeground))
            {
                ReleaseDirectPassthroughKey(entry.Address, entry.Button, clearLogicalDown: false, reason: "frontmost_application_changed");
                return;
            }

            var liveDevice = KnownRemotes().FirstOrDefault(device => device.BluetoothAddress == entry.Address) ?? sourceDevice;
            var liveMapping = liveDevice.ResolveButtonMapping(entry.Button, nowForeground?.ExecutablePath, nowForeground?.PackageFamilyName);
            if (liveMapping == null ||
                !ButtonActionCatalog.SupportsDirectPassthrough(entry.Button) ||
                liveMapping.GetEffectiveAction(ButtonTrigger.SingleClick).Action != ButtonAction.DirectPassthrough)
            {
                ReleaseDirectPassthroughKey(entry.Address, entry.Button, clearLogicalDown: false, reason: "mapping_changed");
                return;
            }

            if (!SendDirectPassthroughKeyForTest(entry.VirtualKey, false, true))
            {
                return;
            }

            ScheduleNextTick(timing.RepeatIntervalMilliseconds);
        }
    }

    private static bool IsSameForegroundApplication(ForegroundApplication captured, ForegroundApplication? current)
    {
        if (current is not { } now) return false;
        return now.ProcessId == captured.ProcessId ||
            (captured.PackageFamilyName is not null &&
             string.Equals(captured.PackageFamilyName, now.PackageFamilyName, StringComparison.OrdinalIgnoreCase)) ||
            (captured.ExecutablePath is not null &&
             string.Equals(captured.ExecutablePath, now.ExecutablePath, StringComparison.OrdinalIgnoreCase));
    }

    private static string GetPhraseRoutingSource(ulong address) => $"hid:{address:X12}";

    [ObservableProperty]
    private string _currentTitle = "遥控搭子";

    public bool UseDarkTheme
    {
        get => _configService.Current.UseDarkTheme;
        set
        {
            if (UseDarkTheme == value) return;
            _configService.Update(cfg => cfg.UseDarkTheme = value);
            if (System.Windows.Application.Current is { } app)
                Resources.UiTheme.Apply(app, value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(UseLightTheme));
        }
    }

    public bool UseLightTheme
    {
        get => !UseDarkTheme;
        set { if (value) UseDarkTheme = false; }
    }

    [ObservableProperty]
    private string _activePageName = "General";

    [ObservableProperty]
    private bool _isConnected = false;

    [ObservableProperty]
    private string _connectedDeviceName = "未连接设备";

    [ObservableProperty]
    private float _currentAudioLevel = 0f;

    [ObservableProperty]
    private bool _isVoiceActive = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarningBanner))]
    private string _warningBannerMessage = string.Empty;

    [ObservableProperty]
    private string _warningBannerActionText = string.Empty;

    public bool HasWarningBanner => !string.IsNullOrEmpty(WarningBannerMessage);
    public bool HasSettingsSaveFailure => _configService.HasSaveFailure;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EtwIndicatorText))]
    [NotifyPropertyChangedFor(nameof(EtwIndicatorColor))]
    private EtwCaptureStatus _etwCaptureStatus = EtwCaptureStatus.Idle;

    private enum WarningKind { None, Audio, Etw, TruncatedInput, EtwSilent }
    private WarningKind _activeWarningKind;
    private bool _isRestartingBluetoothAdapter;

    /// <summary>「参数刚写入就自动循环适配器」只做一次，进程内有效。</summary>
    private int _bthPortAutoCycleStarted;

    /// <summary>
    /// 自动循环适配器前的等待。启动阶段蓝牙连接和 ETW 会话都在建，
    /// 立刻循环会把它们全打断，用户看到的是「装完就掉线」。
    /// </summary>
    internal TimeSpan BthPortAutoCycleDelay { get; set; } = TimeSpan.FromSeconds(6);

    public string EtwIndicatorText => EtwCaptureStatus switch
    {
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker when _isEtwStreamSilent => "按键捕获：没收到按键",
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker => "按键捕获：正常",
        EtwCaptureStatus.Starting => "按键捕获：正在启动…",
        EtwCaptureStatus.ElevationDeclined => "按键捕获：没给管理员权限",
        EtwCaptureStatus.Disconnected => "按键捕获：断开了",
        EtwCaptureStatus.Failed => "按键捕获：启动失败",
        _ => "按键捕获：还没启动"
    };

    public string EtwIndicatorColor => EtwCaptureStatus switch
    {
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker when _isEtwStreamSilent => "#FFB347",
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker => "#44FF88",
        EtwCaptureStatus.Starting => "#88CCFF",
        EtwCaptureStatus.ElevationDeclined or EtwCaptureStatus.Disconnected => "#FFB347",
        EtwCaptureStatus.Failed => "#FF6666",
        _ => "#888888"
    };

    public GeneralViewModel GeneralVm { get; }
    public DevicesViewModel DevicesVm { get; }
    public MappingViewModel MappingVm { get; }
    public CommonPhrasesViewModel CommonPhrasesVm { get; }
    public EnvironmentViewModel EnvironmentVm { get; }
    public AboutViewModel AboutVm { get; }
    internal CommonPhraseStore CommonPhraseStore => _commonPhraseStore;

    private OnboardingViewModel? _activeOnboardingVm;
    public OnboardingViewModel? ActiveOnboardingVm
    {
        get => _activeOnboardingVm;
        set
        {
            if (ReferenceEquals(_activeOnboardingVm, value)) return;
            CancelPendingAppFocus();
            if (_activeOnboardingVm != null)
            {
                _activeOnboardingVm.PropertyChanged -= OnOnboardingPropertyChanged;
            }
            _activeOnboardingVm = value;
            if (_activeOnboardingVm != null)
            {
                _activeOnboardingVm.PropertyChanged += OnOnboardingPropertyChanged;
            }
            ResetGestures();
            RefreshInputSources();
            UpdateVoiceKeyGuard();
            if (value == null)
            {
                ReconnectDeferredProbeDevicesAfterOnboarding();
            }
        }
    }

    private VoiceInputConfig GetEffectiveVoiceInputConfig() =>
        ActiveOnboardingVm is { } onboarding
            ? new VoiceInputConfig
            {
                TriggerMode = onboarding.TriggerMode,
                SendEnterAfterInsert = onboarding.SendEnterAfterInsert,
                Hotwords = _configService.Current.VoiceInput.Hotwords
            }
            : _configService.Current.VoiceInput;

    private void OnOnboardingPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(OnboardingViewModel.CurrentStep)
            or nameof(OnboardingViewModel.TriggerMode))
        {
            UpdateVoiceKeyGuard();
        }

        if (args.PropertyName is nameof(OnboardingViewModel.CurrentStep) &&
            sender is OnboardingViewModel onboarding &&
            onboarding.CurrentWizardStep == WizardStep.ButtonTest)
        {
            RearmOnboardingButtonCapture(onboarding);
        }
    }

    /// <summary>
    /// 进入「试试按键」时重新挂一次 HID 采集。
    ///
    /// 向导里那台遥控器是刚连上的：采集通道常常开在蓝牙链路真正稳定之前，
    /// 之后既不会有人重挂、也不会再有按键事件（日志里就是「HID input collection
    /// selected」之后再无任何按键记录）。所以在用户真的要按键的这一刻强制重开一次，
    /// 只针对向导选中的那台设备，不影响其它遥控器。
    /// </summary>
    private void RearmOnboardingButtonCapture(OnboardingViewModel onboarding)
    {
        if (onboarding.SelectedDevice is not { BluetoothAddress: not 0 } device) return;

        ulong address = device.BluetoothAddress;
        if (_hidReaders.TryGetValue(address, out var existing)) RemoveHidReader(address, existing);
        EnsureHidReader(device);
        AppLogger.Info($"Onboarding button test: HID collection re-armed for addr=0x{address:X12}", "MainViewModel");
    }

    internal void ShowVoiceShortcutStartupNotice()
    {
        // 本地识别模式无需任何启动提示。保留方法以兼容启动序列调用。
    }

    public bool IsMainWindowActive { get; set; }

    public bool IsModalConfirmationOpen { get; set; }

    internal bool IsMappingPreviewSuppressed() =>
        ActiveOnboardingVm == null && (IsMainWindowActive || IsModalConfirmationOpen) && ActivePageName == "Mapping";

    private int _buttonSourceGeneration;

    public event Action<WizardMode>? RequestOpenWizard;
    public event Action<object?>? RequestOpenNewRemoteProbe;

    /// <summary>
    /// 语音会话生命周期通知，供屏幕提示浮层使用。
    /// 视图模型不直接依赖任何窗口，全部通过事件外抛。
    ///
    /// 三类通知共用同一个操作编号。快速松手允许只有结束通知，浮层不接收口述原文。
    /// </summary>
    public event Action<long>? VoiceHudSessionStarted;
    public event Action<long>? VoiceHudRecognizing;
    public event Action<VoiceHudResult>? VoiceHudSessionEnded;
    public event Action<float>? VoiceHudLevelChanged;
    public event Action<RemoteModelType?, CommonPhraseStore>? RequestToggleCommonPhraseOverlay;
    public event Action? RequestCloseCommonPhraseOverlay;
    public event Action? RequestActivateMainWindow;

    public MainViewModel(ConfigService configService, IBluetoothManager bluetoothManager)
        : this(configService, bluetoothManager, null) { }

    internal MainViewModel(ConfigService configService, IBluetoothManager bluetoothManager, Action<ConfiguredButtonAction>? executeMapping,
        Func<bool>? isAdministrator = null)
    {
        if (isAdministrator != null) IsAdministratorForTest = isAdministrator;
        _executeMappingOverride = executeMapping;
        _configService = configService;
        _bluetoothManager = bluetoothManager;
        ActionFeedbackCenter = new ActionFeedbackCenter(
            hideAllFeedback: () => _configService.Current.HideAllActionFeedback,
            hideSuccessFeedback: () => _configService.Current.HideSuccessActionFeedback);
        _commonPhraseStore = new CommonPhraseStore(
            CommonPhraseStore.ResolveDefaultPathForConfigDirectory(_configService.ConfigFilePath));
        _voiceKeyGuard = new RemoteVoiceKeyGuard(
            () => _voiceKeyGuardOwnerAddress != 0 &&
                _bluetoothManager.SessionState is BluetoothSessionState.Opening or BluetoothSessionState.Streaming or BluetoothSessionState.Draining);

        GeneralVm = new GeneralViewModel(_configService, _bluetoothManager, mode => RequestOpenWizard?.Invoke(mode), Navigate);
        DevicesVm = new DevicesViewModel(_configService, _bluetoothManager, mode => RequestOpenWizard?.Invoke(mode));
        MappingVm = new MappingViewModel(_configService, mode => RequestOpenWizard?.Invoke(mode), Navigate);
        CommonPhrasesVm = new CommonPhrasesViewModel(_commonPhraseStore, () => MappingVm.SelectedDevice?.ModelType, () => Navigate("Mapping"));
        DevicesVm.DevicesChanged += OnDevicesChanged;
        EnvironmentVm = new EnvironmentViewModel(
            () => IsAdministratorForTest(),
            () => IsBthPortConfiguredForTest?.Invoke() ?? BthPortRegistryHelper.IsConfigured(),
            () => BthPortRevisionForTest?.Invoke() ?? BthPortRegistryHelper.ConfigurationRevision)
        {
            RestartBluetoothAdapter = () => RestartBluetoothAdapterForTest(),
            RestartApplicationAsAdministrator = RestartAsAdministrator,
            RetryFailedButtonCapture = () =>
            {
                if (EtwCaptureStatus is EtwCaptureStatus.Failed or EtwCaptureStatus.Disconnected)
                    RetryEtwCapture();
            }
        };
        GeneralVm.ObservePermissionDetails(EnvironmentVm);
        AboutVm = new AboutViewModel(
            _configService,
            BuildDiagnosticSnapshot,
            openNewRemoteProbe: () => RequestOpenNewRemoteProbe?.Invoke(null));
        GeneralVm.PreferencesChanged += OnGeneralPreferencesChanged;
        AboutVm.PreferencesChanged += OnAboutPreferencesChanged;
        UpdateVoiceKeyGuard();

        _rawInputReceiver.DeviceFilter = IsTargetDevice;
        _rawInputReceiver.DeviceModelResolver = ResolveRawModelType;

        _bluetoothManager.ConnectionStatusChanged += OnConnectionStatusChanged;
        _bluetoothManager.AudioLevelChanged += OnAudioLevelChanged;
        _bluetoothManager.VoiceSessionStarted += OnVoiceSessionStarted;
        _bluetoothManager.VoiceSessionEnded += OnVoiceSessionEnded;
        _bluetoothManager.VoiceButtonPressed += OnVoiceButtonPressed;
        _bluetoothManager.AudioOutputFailed += OnAudioOutputFailed;
        _rawInputReceiver.ButtonEvent += OnRawButtonEvent;
        _chromecastButtonReceiver.ButtonEvent += OnChromecastButtonEvent;
        _chromecastButtonReceiver.TruncatedPacketDetected += OnChromecastTruncatedPacketDetected;
        _chromecastButtonReceiver.DeviceDisconnected += OnEtwDeviceDisconnected;
        _chromecastButtonReceiver.SourceBound += OnEtwSourceBound;
        _chromecastButtonReceiver.PacketEventSeen += OnEtwPacketEventSeen;
        _chromecastButtonReceiver.UnexpectedDisconnect += OnEtwUnexpectedDisconnect;
        _chromecastButtonReceiver.StatusChanged += OnEtwStatusChanged;
        _configService.SaveFailureChanged += OnSettingsSaveFailureChanged;
    }

    private void OnSettingsSaveFailureChanged() => RunOnUi(() => OnPropertyChanged(nameof(HasSettingsSaveFailure)));

    [RelayCommand]
    private void RetrySettingsSave() => _configService.Save();

    private void OnDevicesChanged()
    {
        _bluetoothManager.SetAutoReconnectTargets(_configService.Current.Devices.Select(d => d.BluetoothAddress));
        MappingVm.SyncWithDevices();
        RefreshInputSources();
    }

    private void OnAudioOutputFailed(ulong address, string reason) => RunOnUi(() =>
    {
        _activeWarningKind = WarningKind.Audio;
        WarningBannerMessage = string.IsNullOrWhiteSpace(reason)
            ? "没能收到遥控器的声音。看看遥控器是不是连上了、能不能正常说话。"
            : $"遥控器的声音通道出问题了：{reason}";
        WarningBannerActionText = string.Empty;
        EnvironmentVm.RefreshStatus();
    });

    private void OnEtwStatusChanged(EtwCaptureStatus status) => RunOnUi(() =>
    {
        EtwCaptureStatus = status;
        EnvironmentVm.UpdateEtwStatus(status);

        switch (status)
        {
            case EtwCaptureStatus.ElevationDeclined:
                ClearEtwStreamSilentState(dismissWarningBanner: false);
                _activeWarningKind = WarningKind.Etw;
                WarningBannerMessage = "没给管理员权限，按键捕获没启动。";
                WarningBannerActionText = "再给一次权限";
                break;
            case EtwCaptureStatus.Disconnected:
                ClearEtwStreamSilentState(dismissWarningBanner: false);
                _activeWarningKind = WarningKind.Etw;
                WarningBannerMessage = "按键捕获断开了，遥控器上有些按键可能暂时没反应。";
                WarningBannerActionText = "重新启动";
                break;
            case EtwCaptureStatus.Failed:
                ClearEtwStreamSilentState(dismissWarningBanner: false);
                _activeWarningKind = WarningKind.Etw;
                WarningBannerMessage = "按键捕获启动失败。再试一次，或者看看是不是被安全软件拦了。";
                WarningBannerActionText = "重试启动";
                break;
            case EtwCaptureStatus.RunningInProcess:
            case EtwCaptureStatus.RunningElevatedWorker:
            case EtwCaptureStatus.Idle:
                if (_activeWarningKind == WarningKind.Etw)
                {
                    _activeWarningKind = WarningKind.None;
                    WarningBannerMessage = string.Empty;
                    WarningBannerActionText = string.Empty;
                }
                break;
        }
    });

    internal void SimulateEtwStatusForTest(EtwCaptureStatus status) => OnEtwStatusChanged(status);
    internal void SimulateEtwPacketEventSeenForTest() => OnEtwPacketEventSeen();

    /// <summary>测试用：把某个地址判成「确认有 BLE 流量、但一条 402 都没来」。</summary>
    internal void SimulateEtwStreamSilenceForTest(ulong address) =>
        ReportEtwStreamSilence(Volatile.Read(ref _buttonSourceGeneration), [address]);

    [RelayCommand]
    public void DismissWarningBanner()
    {
        _activeWarningKind = WarningKind.None;
        WarningBannerMessage = string.Empty;
        WarningBannerActionText = string.Empty;
    }

    [RelayCommand]
    public void ExecuteWarningBannerAction()
    {
        switch (_activeWarningKind)
        {
            case WarningKind.Audio:
                Navigate("Permissions");
                break;
            case WarningKind.Etw:
                RetryEtwCapture();
                break;
            case WarningKind.TruncatedInput:
                if (WarningBannerActionText == "以管理员身份重启")
                    RestartAsAdministrator();
                else
                    _ = RestartBluetoothAdapterFromBannerAsync();
                break;
            case WarningKind.EtwSilent:
                // 「没收到按键信号」说到底是蓝牙适配器那边的接收链路停了，
                // 重启适配器是唯一能就地修好的动作 —— 让人去重启整台电脑太敷衍了。
                if (WarningBannerActionText == "以管理员身份重启")
                    RestartAsAdministrator();
                else
                    _ = RestartBluetoothAdapterFromBannerAsync();
                break;
        }
    }

    private async Task RestartBluetoothAdapterFromBannerAsync()
    {
        if (_isRestartingBluetoothAdapter) return;
        _isRestartingBluetoothAdapter = true;
        _etwAdapterRestartAttempted = true;
        _activeWarningKind = WarningKind.TruncatedInput;
        WarningBannerMessage = "正在重启电脑的蓝牙，让设置生效，稍等一下…";
        WarningBannerActionText = string.Empty;

        try
        {
            var (success, message) = await EnvironmentVm.RestartBthPortAsync();
            if (_activeWarningKind != WarningKind.TruncatedInput) return;
            WarningBannerMessage = message;
            bool configured = IsBthPortConfiguredForTest?.Invoke() ?? BthPortRegistryHelper.IsConfigured();
            WarningBannerActionText = !success && !IsAdministratorForTest() && !configured
                ? "以管理员身份重启"
                : string.Empty;

            // 蓝牙重启成功就把「没收到按键信号」的判定清掉并重新探测一次 ——
            // 那条横幅说的是「适配器状态坏了」，修完就该消失，不能留到下次启动。
            // 重探还会顺带重新挂上 BthPort 的 ETW 会话。
            if (success)
            {
                // 适配器刚被重启过，BthPort 驱动那边把提供者的启用状态丢了也不一定 ——
                // 就地补登记一次，比等用户发现按键又废了再回来点按钮要好。
                _etwSelfHealAttempted = true;
                _chromecastButtonReceiver.ReenableProvider();
                ClearEtwStreamSilentState(dismissWarningBanner: true);
                RefreshInputSources(forceRetry: true);
            }
        }
        catch (Exception ex)
        {
            if (_activeWarningKind != WarningKind.TruncatedInput) return;
            WarningBannerMessage = $"蓝牙没重启成功：{ex.Message}";
            WarningBannerActionText = "重启蓝牙";
        }
        finally
        {
            _isRestartingBluetoothAdapter = false;
        }
    }

    /// <summary>
    /// 本次进程刚把 BthPort 参数写进注册表时，自动循环一次蓝牙适配器。
    ///
    /// 这几个参数（是否记录敏感数据、ETW 单条上限等）只由 BthPort.sys 在适配器初始化时读取，
    /// 运行中写入不会生效。卸载收尾会把它们删掉（安全考虑），重装后程序补写，
    /// 但驱动已经在跑，于是本次开机普通按键全程收不到 —— 而语音键走 BLE GATT，
    /// 不经过这条链路，所以只有它正常。这就是「重装后其他按键失灵、必须重启电脑」的成因。
    ///
    /// 有了这一步，「装完必须重启」就降成「装完等几秒自己好」。
    /// 只在参数确实是本进程补写的时候做，正常启动不会触发。
    /// </summary>
    internal async Task AutoCycleAdapterForFreshBthPortParamsAsync()
    {
        if (Volatile.Read(ref _bthPortAutoCycleStarted) != 0) return;

        // 先等再判：这条调用在启动流程末尾发出，而参数是在「采集链路启动」时才补写的，
        // 那边还在后台线程上跑。立刻读会读到 false，一次机会就白费了。
        if (BthPortAutoCycleDelay > TimeSpan.Zero) await Task.Delay(BthPortAutoCycleDelay);

        // 占位放在判定之前：无论最后做不做，本次进程都不再重复走这条路。
        if (Interlocked.Exchange(ref _bthPortAutoCycleStarted, 1) == 1) return;

        bool justConfigured = IsBthPortJustConfiguredForTest?.Invoke() ?? BthPortRegistryHelper.JustConfigured;
        if (!justConfigured) return;

        // 设置向导开着就别动适配器：循环会断开遥控器，正好撞在它的「按键测试」那一步上。
        // 那一步自带「重启蓝牙」按钮，什么时候按由用户自己定。
        if (ActiveOnboardingVm is not null) return;

        // 用户正在说话就别抢适配器：循环会断开遥控器，这一句就废了。
        if (_activeVoiceSession is not null || _isRestartingBluetoothAdapter) return;

        _isRestartingBluetoothAdapter = true;
        _etwAdapterRestartAttempted = true;
        try
        {
            AppLogger.Info("BthPort 参数是本进程刚写入的，自动循环一次蓝牙适配器让驱动重新加载", "MainViewModel");

            var (success, message) = await EnvironmentVm.RestartBthPortAsync();
            AppLogger.Info($"自动循环蓝牙适配器：{(success ? "成功" : "失败")}，{message}", "MainViewModel");

            // 自动修复是加分项，做不成必须如实说：此刻普通按键还是收不到，
            // 用户唯一的出路就是再重启一次蓝牙（或重启电脑），不能让他以为已经好了。
            if (!success)
            {
                _activeWarningKind = WarningKind.TruncatedInput;
                WarningBannerActionText = IsAdministratorForTest() ? "重启蓝牙" : "以管理员身份重启";
                WarningBannerMessage = message;
                return;
            }

            _etwSelfHealAttempted = true;
            _chromecastButtonReceiver.ReenableProvider();
            ClearEtwStreamSilentState(dismissWarningBanner: true);
            RefreshInputSources(forceRetry: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"自动循环蓝牙适配器时出错：{ex.Message}", "MainViewModel");
        }
        finally
        {
            _isRestartingBluetoothAdapter = false;
        }
    }

    private void RestartAsAdministrator()
    {
        if (!RestartAsAdministratorForTest()) return;

        if (System.Windows.Application.Current?.MainWindow is Views.MainWindow mw)
        {
            mw.IsExplicitExit = true;
        }
        System.Windows.Application.Current?.Shutdown();
    }

    [RelayCommand]
    public void RetryEtwCapture()
    {
        RefreshInputSources(forceRetry: true);
    }

    private IEnumerable<RemoteDevice> KnownRemotes()
    {
        if (ActiveOnboardingVm?.SelectedDevice is { BluetoothAddress: not 0 } onboarding)
            yield return onboarding;
        foreach (var device in _configService.Current.Devices)
            if (device.BluetoothAddress != 0)
                yield return device;
    }

    internal void RefreshInputSources() => RefreshInputSources(forceRetry: false);

    internal void RefreshInputSources(bool forceRetry)
    {
        if (_isNewRemoteProbeActive) return;
        if (forceRetry)
        {
            _etwElevationDeclined = false;
            _etwSourceUpdateFailed = false;
            ClearEtwStreamSilentState(dismissWarningBanner: true);
        }
        _nonTargetRawHandles.Clear();

        var devices = KnownRemotes().DistinctBy(device => device.BluetoothAddress).ToArray();
        var ready = devices.Where(device => _bluetoothManager.IsDeviceReady(device.BluetoothAddress)).ToArray();
        var addresses = ready.Select(device => device.BluetoothAddress).ToHashSet();
        _chromecastButtonReceiver.SetReadyAddresses(addresses);
        foreach (ulong address in _readyAddresses.Except(addresses).ToArray())
        {
            _loggedButtonRoutes.RemoveWhere(entry => entry.Address == address);
            _loggedMappingResolutions.RemoveWhere(entry => entry.Address == address);
            ResetDeviceGestures(address);
            lock (_etwProbeLock)
            {
                _unboundEtwAddresses.Remove(address);
                _confirmedBleTrafficAddresses.Remove(address);
            }
            foreach (var handle in _rawAddresses.Where(pair => pair.Value == address).Select(pair => pair.Key).ToArray())
            {
                _rawAddresses.Remove(handle);
                _rawInputReceiver.ResetDeviceState(handle);
            }
            if (_hidReaders.Remove(address, out var reader)) reader.Dispose();
        }

        var currentEtwSources = Volatile.Read(ref _etwSources);
        var existingByAddress = currentEtwSources
            .GroupBy(source => source.Address)
            .ToDictionary(group => group.Key, group => group.First());
        var wanted = devices.Select(device =>
        {
            EtwAttributeFilter filter = default;
            if (_bluetoothManager.IsDeviceReady(device.BluetoothAddress))
            {
                filter = _bluetoothManager.GetEtwAttributeFilter(device.BluetoothAddress);
            }
            else if (existingByAddress.TryGetValue(device.BluetoothAddress, out var prior) &&
                     prior.Protocol == EtwProtocolKind.GoogleG9N9N)
            {
                // Preserve the cached G9N9N filter while asleep so sibling remotes do not restart ETW.
                filter = new EtwAttributeFilter(prior.HidHandleStart, prior.HidHandleEnd, prior.ExcludedAttributes);
            }
            return new EtwButtonSource(
                device.BluetoothAddress,
                Guid.NewGuid(),
                EtwProtocolKind.GoogleG9N9N,
                filter.HidHandleStart,
                filter.HidHandleEnd,
                filter.ExcludedAttributes);
        }).ToArray();
        bool shouldStartCapture = !_chromecastButtonReceiver.IsRunning && _etwStartTask is not { IsCompleted: false };
        bool rebuild = !EtwSourcesMatch(currentEtwSources, wanted) || shouldStartCapture;
        if (rebuild)
        {
            int generation = Interlocked.Increment(ref _buttonSourceGeneration);
            CancelEtwTasks();
            foreach (var oldSource in currentEtwSources)
            {
                if (!wanted.Any(source => EtwSourcesMatch([source], [oldSource])))
                    ResetDeviceGestures(oldSource.Address);
            }
            Volatile.Write(ref _etwSources, wanted);
            lock (_etwProbeLock)
            {
                _etwPacketEventSeen = false;
                _etwSelfHealAttempted = false;
                _probeRetryCompletedGeneration = 0;
                _confirmedBleTrafficAddresses.Clear();
                _boundEtwAddresses.Clear();
                _unboundEtwAddresses.Clear();
                foreach (ulong addr in addresses) _unboundEtwAddresses.Add(addr);
            }

            if (!_etwElevationDeclined && !_etwSourceUpdateFailed)
            {
                var startCts = new CancellationTokenSource();
                _etwStartCts = startCts;
                if (shouldStartCapture)
                    _etwStartTask = StartEtwCaptureAsync(wanted);

                _etwConfigurationTask = ConfigureAndProbeEtwAsync(_etwStartTask, wanted, generation, startCts.Token);
            }
        }

        foreach (var device in ready)
        {
            ulong address = device.BluetoothAddress;
            if (!rebuild && _etwConfigurationTask is not { IsCompleted: false } && !_readyAddresses.Contains(address))
            {
                var source = Volatile.Read(ref _etwSources).FirstOrDefault(entry => entry.Address == address);
                if (source.Address != 0 && IsEtwEffectivelyRunning)
                {
                    int currentGen = Volatile.Read(ref _buttonSourceGeneration);
                    lock (_etwProbeLock)
                    {
                        _unboundEtwAddresses.Add(address);
                        _confirmedBleTrafficAddresses.Remove(address);
                        _probeRetryCompletedGeneration = 0;
                    }
                    _ = ProbeAddressesSerializedAsync([address], currentGen, CancellationToken.None);
                    StartProbeRetryLoop(currentGen);
                }
            }

            if (!_readyAddresses.Contains(address)) LogRemoteShortcutConfiguration(device);
            EnsureHidReader(device);
        }
        _readyAddresses.Clear();
        _readyAddresses.UnionWith(addresses);
    }

    private void EnsureHidReader(RemoteDevice device, string? verifiedArrivalPath = null)
    {
        ulong address = device.BluetoothAddress;
        if (_hidReaders.TryGetValue(address, out var existing))
        {
            if (existing.IsRunning) return;
            RemoveHidReader(address, existing);
        }

        var info = HidDeviceReader.FindBestDevice(address);
        if (info == null && verifiedArrivalPath != null)
            info = HidDeviceReader.QueryDeviceInfo(verifiedArrivalPath);
        if (info == null)
        {
            AppLogger.Debug($"HID input collection unavailable: addr=0x{address:X12}, model={device.ModelType}", "MainViewModel");
            return;
        }
        AppLogger.Info($"HID input collection selected: addr=0x{address:X12}, model={device.ModelType}, vid={info.VendorId?.ToString("X4") ?? "unavailable"}, pid={info.ProductId?.ToString("X4") ?? "unavailable"}, hidVersion={info.VersionNumber?.ToString("X4") ?? "unavailable"}, usagePage=0x{info.UsagePage:X4}, usage=0x{info.Usage:X4}, reportLengths(input/output/feature)={info.InputReportByteLength}/{info.OutputReportByteLength}/{info.FeatureReportByteLength}", "MainViewModel");
        device.HidDevicePath = info.Path;
        device.HidUsagePage = info.UsagePage;
        device.HidUsage = info.Usage;
        device.HidReportLength = info.InputReportByteLength;
        var reader = new HidDeviceReader();
        _hidReaders[address] = reader;
        reader.ButtonEvent += (button, down) => RunOnUi(() =>
        {
            if (_hidReaders.GetValueOrDefault(address) == reader)
                HandleDeviceButton(address, button, down, InputSource.HidReader);
        });
        reader.ReadEnded += () => RunOnUi(() => RemoveHidReader(address, reader));
        if (!reader.Start(info.Path, info.InputReportByteLength, device.ModelType, info))
        {
            _hidReaders.Remove(address);
            reader.Dispose();
        }
    }

    private void RemoveHidReader(ulong address, HidDeviceReader reader)
    {
        if (_hidReaders.GetValueOrDefault(address) != reader) return;
        _hidReaders.Remove(address);
        reader.Dispose();
        ResetDeviceGestures(address);
    }

    private void LogRemoteShortcutConfiguration(RemoteDevice device)
    {
        var voice = GetEffectiveVoiceInputConfig();
        var shortcuts = new List<string>();
        foreach (var mapping in device.Mappings ?? [])
        {
            foreach (var trigger in Enum.GetValues<ButtonTrigger>())
            {
                var assignment = mapping.GetEffectiveAction(trigger);
                if (assignment.Action == ButtonAction.CustomShortcut && !string.IsNullOrWhiteSpace(assignment.Shortcut))
                {
                    shortcuts.Add($"{mapping.Button}/{trigger}={assignment.Shortcut}");
                }
                else if (ButtonActionCatalog.GetExecutionShortcut(assignment.Action) is { } presetShortcut)
                {
                    shortcuts.Add($"{mapping.Button}/{trigger}={presetShortcut}");
                }
            }
        }
        AppLogger.Info($"遥控器快捷键配置：地址=0x{device.BluetoothAddress:X12}，型号={device.ModelType}，语音触发方式={voice.TriggerMode}，识别后回车={voice.SendEnterAfterInsert}，已映射快捷键=[{string.Join(", ", shortcuts)}]", "MainViewModel");
    }

    private void CancelEtwTasks()
    {
        var startCts = _etwStartCts;
        _etwStartCts = null;
        try { startCts?.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }

        CancellationTokenSource? retryCts;
        lock (_etwProbeLock)
        {
            retryCts = _probeRetryCts;
            _probeRetryCts = null;
        }
        try { retryCts?.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
    }

    internal EtwButtonSource[] EtwSourcesForTest => Volatile.Read(ref _etwSources);

    internal static bool EtwSourcesMatch(EtwButtonSource[] existing, EtwButtonSource[] wanted)
    {
        if (existing.Length != wanted.Length) return false;
        for (int i = 0; i < existing.Length; i++)
        {
            ref readonly var a = ref existing[i];
            ref readonly var b = ref wanted[i];
            if (a.Address != b.Address ||
                a.Protocol != b.Protocol ||
                a.HidHandleStart != b.HidHandleStart ||
                a.HidHandleEnd != b.HidHandleEnd)
            {
                return false;
            }
            if (!(a.ExcludedAttributes ?? []).SequenceEqual(b.ExcludedAttributes ?? []))
            {
                return false;
            }
        }
        return true;
    }

    private async Task<bool> StartEtwCaptureAsync(EtwButtonSource[] sources)
    {
        bool started = await (StartEtwCaptureForTest?.Invoke(sources) ?? _chromecastButtonReceiver.StartAsync(sources));
        if (!started && _chromecastButtonReceiver.Status == EtwCaptureStatus.ElevationDeclined)
            _etwElevationDeclined = true;
        return started;
    }

    private async Task ConfigureAndProbeEtwAsync(Task<bool>? startup, EtwButtonSource[] sources, int generation, CancellationToken ct)
    {
        bool updated;
        try
        {
            if (startup != null && !await startup) return;
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _buttonSourceGeneration)) return;

            // Source changes can arrive while Windows is still waiting on the first UAC response.
            // Reconfigure the existing capture session instead of starting another worker.
            updated = await (UpdateEtwSourcesForTest?.Invoke(sources) ?? _chromecastButtonReceiver.UpdateSourcesAsync(sources));
        }
        catch (Exception error)
        {
            AppLogger.Error("Could not update ETW capture sources", error, "MainViewModel");
            updated = false;
        }

        if (ct.IsCancellationRequested || generation != Volatile.Read(ref _buttonSourceGeneration)) return;
        if (!updated)
        {
            AppLogger.Warn("ETW capture source update failed. Retry is available from Permissions and Drivers.", "MainViewModel");
            _etwSourceUpdateFailed = true;
            _chromecastButtonReceiver.ReportSourceUpdateFailure();
            return;
        }

        var targetAddresses = sources
            .Where(source => !ct.IsCancellationRequested && _bluetoothManager.IsDeviceReady(source.Address))
            .Select(source => source.Address)
            .ToArray();
        if (targetAddresses.Length > 0)
        {
            _ = ProbeAddressesSerializedAsync(targetAddresses, generation, ct);
        }

        StartProbeRetryLoop(generation);
    }

    private async Task ProbeAddressesSerializedAsync(ulong[] targetAddresses, int generation, CancellationToken ct)
    {
        if (targetAddresses.Length == 0) return;

        try
        {
            await _etwProbeSerializeLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            for (int i = 0; i < targetAddresses.Length; i++)
            {
                ulong address = targetAddresses[i];
                if (ct.IsCancellationRequested ||
                    generation != Volatile.Read(ref _buttonSourceGeneration) ||
                    !IsEtwEffectivelyRunning ||
                    !_bluetoothManager.IsDeviceReady(address))
                {
                    continue;
                }

                bool stillUnbound;
                lock (_etwProbeLock) stillUnbound = _unboundEtwAddresses.Contains(address);
                if (!stillUnbound) continue;

                var source = Volatile.Read(ref _etwSources).FirstOrDefault(s => s.Address == address);
                if (source.Address == 0) continue;

                ulong round = (ulong)Interlocked.Increment(ref _etwProbeRound);
                await _chromecastButtonReceiver.BeginProbeAsync(address, round, ct).ConfigureAwait(false);
                bool probeSucceeded = false;
                try
                {
                    probeSucceeded = await _bluetoothManager.ProbeButtonSourceAsync(source.Marker, address).ConfigureAwait(false);
                }
                finally
                {
                    await _chromecastButtonReceiver.EndProbeAsync(address, round, CancellationToken.None).ConfigureAwait(false);
                }

                if (probeSucceeded)
                {
                    lock (_etwProbeLock)
                    {
                        _confirmedBleTrafficAddresses.Add(address);
                    }
                }

                if (i + 1 < targetAddresses.Length && !ct.IsCancellationRequested)
                {
                    try { await Task.Delay(150, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        catch (OperationCanceledException) { /* 取消属正常结束，不需要处理 */ }
        finally
        {
            _etwProbeSerializeLock.Release();
        }
    }

    private void StartProbeRetryLoop(int generation)
    {
        CancellationToken token;
        CancellationTokenSource? oldCts;
        lock (_etwProbeLock)
        {
            oldCts = _probeRetryCts;
            _probeRetryCts = new CancellationTokenSource();
            token = _probeRetryCts.Token;
        }
        try { oldCts?.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }

        _ = Task.Run(async () =>
        {
            int[] delaysMs = ProbeRetryDelaysMsForTest;
            foreach (int delayMs in delaysMs)
            {
                try { await Task.Delay(delayMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }

                if (token.IsCancellationRequested ||
                    generation != Volatile.Read(ref _buttonSourceGeneration) ||
                    !IsEtwEffectivelyRunning)
                {
                    return;
                }

                EtwButtonSource[] remaining;
                var sourcesSnapshot = Volatile.Read(ref _etwSources);
                lock (_etwProbeLock)
                {
                    if (_unboundEtwAddresses.Count == 0)
                    {
                        Volatile.Write(ref _probeRetryCompletedGeneration, generation);
                        return;
                    }
                    remaining = sourcesSnapshot
                        .Where(s => _unboundEtwAddresses.Contains(s.Address) && _bluetoothManager.IsDeviceReady(s.Address))
                        .ToArray();
                }

                if (remaining.Length == 0)
                {
                    Volatile.Write(ref _probeRetryCompletedGeneration, generation);
                    return;
                }
                await ProbeAddressesSerializedAsync(
                    remaining.Select(s => s.Address).ToArray(),
                    generation,
                    token).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested ||
                generation != Volatile.Read(ref _buttonSourceGeneration) ||
                !IsEtwEffectivelyRunning)
            {
                return;
            }

            Volatile.Write(ref _probeRetryCompletedGeneration, generation);
            if (_etwPacketEventSeen) return;

            ulong[] affected;
            lock (_etwProbeLock)
            {
                affected = _unboundEtwAddresses
                    .Where(addr => _confirmedBleTrafficAddresses.Contains(addr) && _bluetoothManager.IsDeviceReady(addr))
                    .ToArray();
            }
            if (affected.Length > 0)
            {
                ReportEtwStreamSilence(generation, affected);
            }
        }, CancellationToken.None);
    }

    private void ReportEtwStreamSilence(int generation, ulong[] affectedAddresses)
    {
        if (generation != Volatile.Read(ref _buttonSourceGeneration) ||
            !IsEtwEffectivelyRunning ||
            _etwPacketEventSeen ||
            _isEtwStreamSilent)
        {
            return;
        }

        ulong[] liveAffected = affectedAddresses.Where(addr => _bluetoothManager.IsDeviceReady(addr)).ToArray();
        if (liveAffected.Length == 0) return;

        string addressList = string.Join(", ", liveAffected.Select(a => $"0x{a:X12}"));

        // 先就地自救一次：适配器重启会让驱动重载，提供者「已启用」的状态可能跟着丢掉，
        // 补登记这一步不用打扰用户，也不该在没试过之前就叫人家重启电脑。
        bool providerReenabled = false;
        if (!_etwSelfHealAttempted)
        {
            _etwSelfHealAttempted = true;
            providerReenabled = _chromecastButtonReceiver.ReenableProvider();
        }

        AppLogger.Warn(
            $"BthPort ETW stream silent after confirmed BLE traffic (event402Seen=False, addresses=[{addressList}], uptimeSeconds={Environment.TickCount64 / 1000}, providerReenabled={providerReenabled}, adapterRestartAttempted={_etwAdapterRestartAttempted})",
            "MainViewModel");

        RunOnUi(() =>
        {
            if (generation != Volatile.Read(ref _buttonSourceGeneration) ||
                _etwPacketEventSeen ||
                !IsEtwEffectivelyRunning ||
                _isEtwStreamSilent)
            {
                return;
            }

            _isEtwStreamSilent = true;
            OnPropertyChanged(nameof(EtwIndicatorText));
            OnPropertyChanged(nameof(EtwIndicatorColor));
            EnvironmentVm.ReportEtwStreamSilent();

            foreach (var device in KnownRemotes().Where(d => liveAffected.Contains(d.BluetoothAddress) && _bluetoothManager.IsDeviceReady(d.BluetoothAddress)))
            {
                if (device.OrdinaryButtonCapture == OrdinaryButtonCaptureStatus.Unverified)
                {
                    device.OrdinaryButtonCapture = OrdinaryButtonCaptureStatus.EtwStreamSilent;
                }
            }

            if (_isRestartingBluetoothAdapter ||
                _activeWarningKind is not (WarningKind.None or WarningKind.EtwSilent or WarningKind.TruncatedInput))
            {
                return;
            }

            bool affectsPrimaryButtons = KnownRemotes().Any(d => liveAffected.Contains(d.BluetoothAddress) && d.IsG9N9N);
            _activeWarningKind = WarningKind.EtwSilent;
            if (_etwAdapterRestartAttempted)
            {
                // 重启蓝牙已经试过还不回来：卡住的不是适配器，是 Windows 的蓝牙日志开关 ——
                // 那条要等下次开机才重新读。再摆一个点了没用的按钮，比不给按钮更糟。
                WarningBannerMessage = affectsPrimaryButtons
                    ? "还是没收到遥控器的按键信号。这个开关要重启电脑才重新生效，重启后普通按键就能用（说话一直不受影响）。"
                    : "还是没收到遥控器的部分按键信号。这个开关要重启电脑才重新生效，重启后普通按键就能用（说话一直不受影响）。";
                WarningBannerActionText = string.Empty;
            }
            else
            {
                WarningBannerMessage = affectsPrimaryButtons
                    ? "没收到遥控器的按键信号，方向键这类普通按键暂时用不了（说话不受影响）。点下面的「重启蓝牙」一般就能恢复。"
                    : "没收到遥控器的部分按键信号，返回键、音量键这类暂时用不了（说话不受影响）。点下面的「重启蓝牙」一般就能恢复。";
                WarningBannerActionText = "重启蓝牙";
            }
        });
    }

    private void OnEtwPacketEventSeen()
    {
        bool needsUiClear = _isEtwStreamSilent;
        _etwPacketEventSeen = true;
        if (needsUiClear)
        {
            RunOnUi(() => ClearEtwStreamSilentState(dismissWarningBanner: true));
        }
    }

    private void ClearEtwStreamSilentState(bool dismissWarningBanner)
    {
        if (_isEtwStreamSilent)
        {
            _isEtwStreamSilent = false;
            OnPropertyChanged(nameof(EtwIndicatorText));
            OnPropertyChanged(nameof(EtwIndicatorColor));
        }
        EnvironmentVm.ClearEtwStreamSilent();
        foreach (var device in KnownRemotes().Where(d => d.OrdinaryButtonCapture == OrdinaryButtonCaptureStatus.EtwStreamSilent))
        {
            device.OrdinaryButtonCapture = OrdinaryButtonCaptureStatus.Unverified;
        }
        if (dismissWarningBanner && _activeWarningKind == WarningKind.EtwSilent)
        {
            DismissWarningBanner();
        }
    }

    private void OnEtwSourceBound(ulong address)
    {
        OnEtwPacketEventSeen();
        lock (_etwProbeLock)
        {
            _unboundEtwAddresses.Remove(address);
            if (address != 0) _boundEtwAddresses.Add(address);
        }
    }

    private void OnEtwUnexpectedDisconnect() => RunOnUi(() =>
    {
        AppLogger.Warn("ETW button capture disconnected unexpectedly; clearing held button gestures", "MainViewModel");
        ResetGestures();
        lock (_etwProbeLock)
        {
            _unboundEtwAddresses.Clear();
            _boundEtwAddresses.Clear();
        }
    });

    internal void TriggerEtwUnexpectedDisconnectForTest() => OnEtwUnexpectedDisconnect();
    private static void RunOnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke(action);
        else action();
    }

    internal void OnChromecastTruncatedPacketDetected(ulong address)
    {
        OnEtwPacketEventSeen();
        int generation = Volatile.Read(ref _buttonSourceGeneration);
        RunOnUi(() =>
        {
            if (generation != Volatile.Read(ref _buttonSourceGeneration) || !_bluetoothManager.IsDeviceReady(address))
                return;

            EnvironmentVm.ReportTruncatedEtwButton(address);

            foreach (var device in KnownRemotes().Where(device => device.BluetoothAddress == address))
            {
                device.OrdinaryEtwReportTruncated = true;
                if (device.OrdinaryButtonCapture == OrdinaryButtonCaptureStatus.Unverified)
                    device.OrdinaryButtonCapture = OrdinaryButtonCaptureStatus.MissingKeyCode;
            }

            if (ActiveOnboardingVm?.SelectedDevice?.BluetoothAddress == address)
            {
                ActiveOnboardingVm.NotifyTruncatedPacketDetected();
                return;
            }

            if (EnvironmentVm.BthPortRestartPending &&
                (_activeWarningKind is WarningKind.None or WarningKind.TruncatedInput) && !_isRestartingBluetoothAdapter)
            {
                bool justConfigured = IsBthPortJustConfiguredForTest?.Invoke() ?? BthPortRegistryHelper.JustConfigured;
                bool configured = IsBthPortConfiguredForTest?.Invoke() ?? BthPortRegistryHelper.IsConfigured();
                bool isAdmin = IsAdministratorForTest();
                _activeWarningKind = WarningKind.TruncatedInput;
                if (justConfigured || configured)
                {
                    WarningBannerMessage = "遥控器按了键，但电脑没告诉软件是哪个键。重启一下蓝牙，或者重启电脑，设置才生效。";
                    WarningBannerActionText = "重启蓝牙";
                }
                else if (isAdmin)
                {
                    WarningBannerMessage = "遥控器按了键，但电脑没告诉软件是哪个键。重启一下蓝牙，系统开关才会写进去并生效。";
                    WarningBannerActionText = "重启蓝牙";
                }
                else
                {
                    WarningBannerMessage = "遥控器按了键，但电脑没告诉软件是哪个键。要先用管理员身份运行，把系统开关写进去，再重启蓝牙。";
                    WarningBannerActionText = "以管理员身份重启";
                }
            }
        });
    }

    private void OnEtwDeviceDisconnected(ulong address) => RunOnUi(() =>
    {
        ResetDeviceGestures(address);
        lock (_etwProbeLock)
        {
            _boundEtwAddresses.Remove(address);
            _confirmedBleTrafficAddresses.Remove(address);
        }
        if (_bluetoothManager.IsDeviceReady(address) && IsEtwEffectivelyRunning)
        {
            var source = _etwSources.FirstOrDefault(s => s.Address == address);
            if (source.Address != 0)
            {
                int currentGen = Volatile.Read(ref _buttonSourceGeneration);
                lock (_etwProbeLock)
                {
                    _unboundEtwAddresses.Add(address);
                    _probeRetryCompletedGeneration = 0;
                }
                _ = ProbeAddressesSerializedAsync([address], currentGen, CancellationToken.None);
                StartProbeRetryLoop(currentGen);
            }
        }
    });

    private void OnChromecastButtonEvent(ulong address, RemoteButton button, bool isDown)
    {
        OnEtwPacketEventSeen();
        int generation = Volatile.Read(ref _buttonSourceGeneration);
        RunOnUi(() =>
        {
            if (generation == Volatile.Read(ref _buttonSourceGeneration))
                HandleDeviceButton(address, button, isDown, InputSource.Etw);
        });
    }

    private void OnConnectionStatusChanged(ulong address, bool connected, string name) => RunOnUi(() =>
    {
        bool anyConnected = _bluetoothManager.IsConnected;
        IsConnected = anyConnected;
        var connectedAddresses = _bluetoothManager.ConnectedDeviceAddresses;
        if (!anyConnected)
        {
            ConnectedDeviceName = "未连接设备";
        }
        else if (connectedAddresses.Count > 1)
        {
            ConnectedDeviceName = $"已连上 {connectedAddresses.Count} 个遥控器";
        }
        else
        {
            ulong activeAddr = connectedAddresses.FirstOrDefault();
            var activeDev = activeAddr != 0 ? KnownRemotes().FirstOrDefault(d => d.BluetoothAddress == activeAddr) : null;
            ConnectedDeviceName = !string.IsNullOrEmpty(activeDev?.Name) ? activeDev.Name :
                (!string.IsNullOrEmpty(_bluetoothManager.ConnectedDeviceName) ? _bluetoothManager.ConnectedDeviceName :
                (connected && !string.IsNullOrEmpty(name) ? name : "已连上遥控器"));
        }

        if (!connected)
        {
            foreach (var device in KnownRemotes().Where(device =>
                address == 0 ? !_bluetoothManager.IsDeviceReady(device.BluetoothAddress) : device.BluetoothAddress == address))
            {
                device.OrdinaryButtonCapture = OrdinaryButtonCaptureStatus.Unverified;
                device.OrdinaryButtonCaptureSources = OrdinaryButtonCaptureSource.None;
                device.OrdinaryEtwReportTruncated = false;
                EnvironmentVm.ForgetButtonCapture(device.BluetoothAddress);
            }
            if (_activeWarningKind == WarningKind.TruncatedInput &&
                !_isRestartingBluetoothAdapter &&
                !EnvironmentVm.BthPortRestartPending)
            {
                DismissWarningBanner();
            }
            if ((!anyConnected || !connectedAddresses.Any(_bluetoothManager.IsDeviceReady)) && !_isRestartingBluetoothAdapter)
            {
                ClearEtwStreamSilentState(dismissWarningBanner: true);
            }

            bool matchesActiveVoice = address == 0 || !anyConnected || _activeVoiceSession?.DeviceAddress == address;
            if (matchesActiveVoice)
            {
                lock (_voiceLifecycleLock)
                {
                    if (address == 0 || !anyConnected || _liveVoiceAddress == address)
                    {
                        _liveVoiceAddress = 0;
                        _liveVoiceToken = 0;
                    }
                }
                IsVoiceActive = false;
                MappingVm.IsVoiceActive = false;
                CurrentAudioLevel = 0;
                ReleaseHeldVoiceShortcut();
                CloseCommonPhraseOverlay();
            }

            if (address == 0 || !anyConnected || _voiceKeyGuardOwnerAddress == address)
            {
                _voiceKeyGuard.Clear();
                _voiceKeyGuardOwnerAddress = 0;
            }

            if (!anyConnected || address == 0)
            {
                ResetGestures();
                _rawInputReceiver.ResetDeviceState();
                lock (_etwProbeLock)
                {
                    _boundEtwAddresses.Clear();
                    _confirmedBleTrafficAddresses.Clear();
                }
            }
            else
            {
                ResetDeviceGestures(address);
                lock (_etwProbeLock)
                {
                    _boundEtwAddresses.Remove(address);
                    _confirmedBleTrafficAddresses.Remove(address);
                }
                foreach (var handle in _rawAddresses.Where(pair => pair.Value == address).Select(pair => pair.Key).ToArray())
                {
                    _rawAddresses.Remove(handle);
                    _rawInputReceiver.ResetDeviceState(handle);
                }
            }
        }

        // The selection is the mapping editor's selection, independent of connection state.
        if (_bluetoothManager is not MultiRemoteBluetoothManager && connected)
        {
            ulong resolvedAddr = address != 0 ? address : _bluetoothManager.ConnectedDeviceAddress;
            var device = KnownRemotes().FirstOrDefault(d => d.BluetoothAddress == resolvedAddr)
                ?? _configService.Current.Devices.FirstOrDefault(d => d.Id == _configService.Current.SelectedDeviceId);
            if (device != null)
            {
                _configService.Update(cfg => cfg.SelectedDeviceId = device.Id, save: false);
                _bluetoothManager.CurrentGain = device.Gain;
                MappingVm.SyncSelectedDeviceWithConfig();
            }
        }
        DevicesVm.Reload();
        RefreshInputSources();
    });

    // 音频包来得比屏幕刷新还密（每秒上百个），每个都改一次界面进度条纯属白烧 CPU。
    // 这里按 30 帧/秒卡一道闸，肉眼完全看不出差别，界面线程的占用能降一大截。
    private const int AudioLevelMinIntervalMs = 33;
    private long _lastAudioLevelUiTicks;

    private void OnAudioLevelChanged(ulong address, float level)
    {
        if (address != 0 && _bluetoothManager.VoiceDeviceAddress is { } activeOwner && activeOwner != 0 && activeOwner != address)
            return;

        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastAudioLevelUiTicks);
        if (now - last < AudioLevelMinIntervalMs) return;
        Interlocked.Exchange(ref _lastAudioLevelUiTicks, now);

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                CurrentAudioLevel = level;
                VoiceHudLevelChanged?.Invoke(level);
            });
        }
        else
        {
            CurrentAudioLevel = level;
            VoiceHudLevelChanged?.Invoke(level);
        }
    }

    private void OnVoiceSessionStarted(ulong address)
    {
        ulong owner = address != 0 ? address : _bluetoothManager.VoiceDeviceAddress;
        Action? releaseAudio = _bluetoothManager.CaptureVoiceAudioRelease(owner);
        long token;
        lock (_voiceLifecycleLock)
        {
            token = ++_voiceEventSeq;
            _latestStartToken = token;
            _liveVoiceAddress = owner;
            _liveVoiceToken = token;
        }

        void Update()
        {
            bool alreadyEnded;
            lock (_voiceLifecycleLock)
            {
                // 极快一按一松时，结束通知可能先被界面线程处理掉。
                // 只要这确实是最新一次开始，就补建会话并立刻结算，别整段音频白白丢掉。
                alreadyEnded = _liveVoiceToken != token && _lastEndedToken == token && _latestStartToken == token;
                if (_liveVoiceToken != token && !alreadyEnded) return;
            }

            if (owner != 0)
            {
                bool triggerSilenceEvaluation;
                int currentGen = Volatile.Read(ref _buttonSourceGeneration);
                lock (_etwProbeLock)
                {
                    _confirmedBleTrafficAddresses.Add(owner);
                    triggerSilenceEvaluation = IsEtwEffectivelyRunning &&
                        !_etwPacketEventSeen &&
                        _bluetoothManager.IsDeviceReady(owner) &&
                        _unboundEtwAddresses.Contains(owner) &&
                        Volatile.Read(ref _probeRetryCompletedGeneration) == currentGen;
                }
                if (triggerSilenceEvaluation)
                {
                    ReportEtwStreamSilence(currentGen, [owner]);
                }
            }

            if (!alreadyEnded)
            {
                IsVoiceActive = true;
                MappingVm.IsVoiceActive = true;
                if (_activeWarningKind == WarningKind.Audio)
                {
                    _activeWarningKind = WarningKind.None;
                    WarningBannerMessage = string.Empty;
                    WarningBannerActionText = string.Empty;
                }
            }
            if (ActiveOnboardingVm is { } onboarding &&
                (owner != 0 && onboarding.SelectedDevice is { BluetoothAddress: not 0 } selected && selected.BluetoothAddress != owner))
            {
                return;
            }

            // Clean up any orphaned prior session that wasn't closed on the UI thread yet
            if (_activeVoiceSession != null)
            {
                ReleaseHeldVoiceShortcut();
                CloseCommonPhraseOverlay();
            }

            UpdateVoiceKeyGuard();

            var voiceConfig = GetEffectiveVoiceInputConfig();
            // 本地语音输入：在清空共享识别缓冲前锁定目标窗口并开一轮独立会话。
            // 句柄一路带到结束，上一句的后台识别不会碰下一句的音频与窗口。
            VoiceInputSession? inputSession = null;
            if (_localVoiceInput is not null)
            {
                // 极快一按一松时结束通知可能先被处理：这一小段音频还在共享识别缓冲里，
                // 必须先取快照再清空缓冲，否则先清再取只会拿到空音频。
                inputSession = alreadyEnded
                    ? _localVoiceInput.BeginSessionWithReleasedAudio(voiceConfig.TriggerMode)
                    : _localVoiceInput.BeginSession(voiceConfig.TriggerMode);
                if (!alreadyEnded) ActiveOnboardingVm?.BeginVoiceTrial();
            }
            int hudGeneration = Interlocked.Increment(ref _voiceHudGeneration);
            var session = new ActiveVoiceSession(owner, token, voiceConfig.TriggerMode, releaseAudio, inputSession, hudGeneration);
            AppLogger.Info($"语音会话开始：设备=0x{owner:X12}，触发方式={session.TriggerMode}", "MainViewModel");

            if (alreadyEnded)
            {
                // 不补发开始动画。保留结束通知，确保快速松手失败时也能如实反馈。
                _activeVoiceSession = null;
                ScheduleVoiceInputCompletion(session, quickRelease: true);
                return;
            }

            _activeVoiceSession = session;

            // 识别引擎未就绪时这里什么都不做，音频会被丢弃而不是误送进任何输入工具。
            if (_localVoiceInput is null && !_voiceEngineMissingLogged)
            {
                // 引擎还在加载（约 3 秒）时按下语音键，音频会被直接丢掉、界面毫无反应。
                // 以前这件事没有任何记录，事后根本查不出「按下没反应」发生在第几秒。
                _voiceEngineMissingLogged = true;
                AppLogger.Warn(
                    $"语音引擎尚未就绪，本次语音的音频将被丢弃（距进程启动 {App.ElapsedSinceStartupMs()}ms）",
                    "MainViewModel");
            }
            VoiceHudSessionStarted?.Invoke(token);
        }

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke(Update);
        }
        else
        {
            Update();
        }
    }

    private void OnVoiceSessionEnded(ulong address)
    {
        long endedToken = 0;
        lock (_voiceLifecycleLock)
        {
            if (address == 0 || _liveVoiceAddress == address || _liveVoiceAddress == 0)
            {
                endedToken = _liveVoiceToken;
                if (endedToken != 0) _lastEndedToken = endedToken;
                _liveVoiceAddress = 0;
                _liveVoiceToken = 0;
            }
        }

        void Update()
        {
            if (_activeVoiceSession is { } session)
            {
                bool matchesAddress = address == 0 || session.DeviceAddress == 0 || session.DeviceAddress == address;
                bool matchesToken = endedToken == 0 || session.Token == endedToken;
                if (!matchesAddress || !matchesToken)
                {
                    AppLogger.Debug($"Ignoring stale VoiceSessionEnded for 0x{address:X12} (active=0x{session.DeviceAddress:X12}, token={session.Token}, endedToken={endedToken})", "MainViewModel");
                    return;
                }

                CancelPendingAppFocus();
                _voiceKeyGuard.Clear();
                _voiceKeyGuardOwnerAddress = 0;
                IsVoiceActive = false;
                MappingVm.IsVoiceActive = false;
                CurrentAudioLevel = 0f;
                _activeVoiceSession = null;
                AppLogger.Info($"语音会话结束：设备=0x{session.DeviceAddress:X12}，触发方式={session.TriggerMode}", "MainViewModel");

                // 松手后一次性识别、上屏，并按配置发送回车。
                // 识别本身要几百毫秒（长句更久），所以串行排到后台线程：
                // 之前在界面线程上直接识别，松手那一刻整个窗口连同提示框都会僵住；
                // 而且上一句没上屏前不能让下一句插队，否则快速连说的文字顺序会乱。
                ScheduleVoiceInputCompletion(session, quickRelease: false);
                TryStartPendingVoiceSession();
            }
            else if (_liveVoiceToken == 0)
            {
                _voiceKeyGuard.Clear();
                _voiceKeyGuardOwnerAddress = 0;
                IsVoiceActive = false;
                MappingVm.IsVoiceActive = false;
                CurrentAudioLevel = 0f;
                TryStartPendingVoiceSession();
            }
        }

        if (System.Windows.Application.Current?.Dispatcher != null && !System.Windows.Application.Current.Dispatcher.CheckAccess())
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke(Update);
        }
        else
        {
            Update();
        }
    }

    /// <summary>
    /// 把一轮松手后的识别、上屏、回车排进串行队列。
    ///
    /// 上一句的识别与粘贴没做完之前，下一句不会插进去 —— 快速连说两句也能按说话顺序上屏。
    /// 识别本身要几百毫秒（长句更久），所以整个流程在后台线程排队执行。
    /// </summary>
    private void ScheduleVoiceInputCompletion(ActiveVoiceSession session, bool quickRelease)
    {
        if (session.InputSession is not { } input)
        {
            VoiceHudSessionEnded?.Invoke(new(session.Token, VoiceInputOutcome.NoSpeech,
                SpeechEmptyReason.NoEngine, QuickRelease: quickRelease, AbortReason: VoiceAbortReason.EngineNotReady));
            return;
        }

        // 先记下松手时刻（已有则沿用）并立刻取音频快照，
        // 必须在下一轮 BeginSession 清空共享识别缓冲之前取走。
        input.Owner.MarkKeyReleased(input);
        if (!quickRelease) VoiceHudRecognizing?.Invoke(session.Token);

        lock (_voiceProcessingLock)
        {
            _voiceProcessingTail = _voiceProcessingTail.ContinueWith(
                _ => RunVoiceInputCompletion(session, input, quickRelease),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    private void RunVoiceInputCompletion(
        ActiveVoiceSession session,
        VoiceInputSession input,
        bool quickRelease)
    {
        VoiceInputResult? completed = null;
        try
        {
            // 后台完成插入或兜底，之后才通知界面。新会话不影响这一步。
            completed = input.Owner.EndSession(input);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"语音会话结算失败：{ex.GetType().Name}", "MainViewModel");
        }

        if (System.Windows.Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher)
            return;

        dispatcher.BeginInvoke(() =>
        {
            var status = completed?.ForHud(session.Token, quickRelease, CommonPhraseInserterForTest.ClipboardSequence)
                ?? new VoiceHudResult(session.Token, VoiceInputOutcome.NoSpeech,
                    QuickRelease: quickRelease, AbortReason: VoiceAbortReason.ProcessingFailed);
            VoiceHudSessionEnded?.Invoke(status);
            if (!quickRelease && session.HudGeneration == Volatile.Read(ref _voiceHudGeneration))
            {
                if (completed is { } result) ActiveOnboardingVm?.CompleteVoiceTrial(result.Text);
                else ActiveOnboardingVm?.FailVoiceTrial("语音处理失败，请重试");
            }
        });
    }

    /// <summary>
    /// 排空期间又按了语音键：空闲后立刻补发一次开始，避免快速连按丢按。
    /// </summary>
    private void TryStartPendingVoiceSession()
    {
        ulong pending;
        lock (_voiceLifecycleLock)
        {
            pending = _pendingVoiceStartAddress;
            if (pending == 0) return;
        }

        if (_bluetoothManager.SessionState != BluetoothSessionState.Idle)
        {
            // 还没真正空闲：等这次收尾的结束通知到了再补发。
            return;
        }

        lock (_voiceLifecycleLock)
        {
            if (_pendingVoiceStartAddress != pending) return;
            _pendingVoiceStartAddress = 0;
        }
        AppLogger.Info($"排空期间按下的语音键补发开始：设备=0x{pending:X12}", "MainViewModel");
        _ = _bluetoothManager.StartVoiceSessionAsync(pending);
    }

    /// <summary>
    /// 启用本地语音输入。
    ///
    /// 调用后，语音会话改为「本地识别 → 文字上屏 → 回车发送」。
    ///
    /// 识别器本身由蓝牙管理器持有：解码后的音频在蓝牙侧直接旁路进识别缓冲，
    /// 这里只负责把「识别 → 上屏 → 回车」串成会话流程。
    /// </summary>
    /// <param name="sendEnterAfterInsert">识别后是否自动发送回车。</param>
    /// <returns>启用成功返回 true；识别引擎未就绪时返回 false。</returns>
    public bool EnableLocalVoiceInput(bool sendEnterAfterInsert = true)
    {
        if (!_bluetoothManager.HasSpeechRecognizer)
        {
            AppLogger.Warn("本地语音输入未启用：识别引擎尚未就绪", "MainViewModel");
            return false;
        }

        // 复用已有的文字注入器：它实现了剪贴板粘贴加租约还原，不会误伤用户剪贴板。
        // 已经在用时只换偏好：重建服务会丢掉本次会话已锁定的目标窗口。
        if (_localVoiceInput is { } voiceService)
        {
            voiceService.UpdatePreferences(sendEnterAfterInsert);
            GeneralVm.SpeechModelReady = true;
            AppLogger.Info($"语音输入偏好已更新，识别后{(sendEnterAfterInsert ? "自动发送回车" : "仅上屏")}", "MainViewModel");
            return true;
        }

        _localVoiceInput = new LocalVoiceInputService(
            CommonPhraseInserterForTest,
            () => _bluetoothManager.RecognizeSpeech(),
            () => _bluetoothManager.ResetSpeechBuffer(),
            () => SendShortcutClickForTest("Enter"),
            sendEnterAfterInsert,
            () => _bluetoothManager.LastSpeechEmptyReason,
            recognizerFaulted: () => _bluetoothManager.HasSpeechRecognizerFaulted,
            captureAudio: () => _bluetoothManager.CaptureSpeechRecognition());

        AppLogger.Info($"本地语音输入已启用，识别后{(sendEnterAfterInsert ? "自动发送回车" : "仅上屏")}", "MainViewModel");

        // 通知界面「本地语音输入已就绪」。
        // 这个标志原先从未被赋值，导致通用页一直显示「未加载」——
        // 而日志里引擎每次都成功就绪、语音功能完全正常，纯属显示缺陷。
        GeneralVm.SpeechModelReady = true;

        return true;
    }

    private void OnVoiceButtonPressed(ulong address)
    {
        ulong resolved = address != 0 ? address :
            (_bluetoothManager.VoiceDeviceAddress != 0 ? _bluetoothManager.VoiceDeviceAddress : _bluetoothManager.ConnectedDeviceAddress);
        RunOnUi(() =>
        {
            var device = KnownRemotes().FirstOrDefault(d => d.BluetoothAddress == resolved);
            if (ActiveOnboardingVm is { CurrentWizardStep: WizardStep.ButtonTest } onboarding)
                onboarding.NotifyButtonPressed(RemoteButton.Voice, resolved);
            else if (ActiveOnboardingVm == null && device != null)
                ShowMappingPress(RemoteButton.Voice, true, device);
        });
    }

    partial void OnActivePageNameChanged(string value)
    {
        ResetGestures();

        // 离开映射页时松开事件就没人接了，留下的高亮会一直亮着。
        if (value != "Mapping")
        {
            MappingVm.ClearPressedState();
        }
        if (value == "General")
        {
            GeneralVm.RefreshState();
        }
        else if (value is "Permissions" or "Environment")
        {
            EnvironmentVm.RefreshStatus();
        }
        else if (value is "Devices" or "Connection")
        {
            // Device view active
        }
        else if (value == "Mapping")
        {
            MappingVm.LoadMappings();
        }
        else if (value == "CommonPhrases")
        {
            CommonPhrasesVm.Refresh();
        }
    }

    public void UpdateVoiceKeyGuard()
    {
        // 本地识别模式不再向任何输入工具发送快捷键，按键守卫始终开启，
        // 避免遥控器语音键被系统当成普通功能键重复触发。
        _voiceKeyGuard.IsSuppressionEnabled = true;
        AppLogger.Debug("按键守卫已更新：抑制已开启（本地识别模式）", "MainViewModel");
    }

    private IntPtr _registeredHwnd = IntPtr.Zero;
    private bool _isNewRemoteProbeActive;
    private ulong[] _probeSuspendedConnectedAddresses = [];

    internal bool IsNewRemoteProbeActive => _isNewRemoteProbeActive;

    internal void SuspendForNewRemoteProbe()
    {
        if (_isNewRemoteProbeActive) return;
        _isNewRemoteProbeActive = true;
        CancelPendingAppFocus();
        _probeSuspendedConnectedAddresses = _probeSuspendedConnectedAddresses
            .Concat(_bluetoothManager.ConnectedDeviceAddresses)
            .Where(addr => addr != 0)
            .Distinct()
            .ToArray();
        _bluetoothManager.StopScanning();
        _bluetoothManager.SetAutoReconnectTargets([]);
        _bluetoothManager.Disconnect();

        foreach (var entry in _hidReaders.ToArray())
        {
            RemoveHidReader(entry.Key, entry.Value);
        }

        CancelEtwTasks();
        _chromecastButtonReceiver.Stop();
        _readyAddresses.Clear();
        ResetGestures();
        _voiceKeyGuard.Clear();
        _voiceKeyGuardOwnerAddress = 0;
        UpdateVoiceKeyGuard();
    }

    internal void ResumeAfterNewRemoteProbe(IntPtr rawInputHwnd)
    {
        if (!_isNewRemoteProbeActive) return;
        _isNewRemoteProbeActive = false;

        if (rawInputHwnd != IntPtr.Zero)
        {
            RegisterRawInput(rawInputHwnd);
        }

        var savedAddresses = _configService.Current.Devices
            .Where(d => d.BluetoothAddress != 0)
            .Select(d => d.BluetoothAddress)
            .Distinct()
            .ToArray();
        _bluetoothManager.SetAutoReconnectTargets(savedAddresses);

        if (ActiveOnboardingVm == null)
        {
            ReconnectProbeSuspendedDevices(savedAddresses);
        }
        else if (ActiveOnboardingVm.SelectedDevice is { BluetoothAddress: not 0 } selected &&
                 _probeSuspendedConnectedAddresses.Contains(selected.BluetoothAddress))
        {
            _probeSuspendedConnectedAddresses = _probeSuspendedConnectedAddresses
                .Where(addr => addr != selected.BluetoothAddress)
                .ToArray();
            if (!_bluetoothManager.IsDeviceReady(selected.BluetoothAddress))
            {
                _ = _bluetoothManager.ConnectAsync(selected.BluetoothAddress);
            }
        }

        RefreshInputSources();
        DevicesVm.Reload();
        UpdateVoiceKeyGuard();
    }

    private void ReconnectProbeSuspendedDevices(ulong[] savedAddresses)
    {
        var pending = _probeSuspendedConnectedAddresses;
        _probeSuspendedConnectedAddresses = [];
        foreach (ulong addr in pending)
        {
            if (addr != 0 && savedAddresses.Contains(addr) && !_bluetoothManager.IsDeviceReady(addr))
            {
                _ = _bluetoothManager.ConnectAsync(addr);
            }
        }
    }

    private void ReconnectDeferredProbeDevicesAfterOnboarding()
    {
        if (_isNewRemoteProbeActive || _probeSuspendedConnectedAddresses.Length == 0) return;

        var savedAddresses = _configService.Current.Devices
            .Where(d => d.BluetoothAddress != 0)
            .Select(d => d.BluetoothAddress)
            .Distinct()
            .ToArray();
        _bluetoothManager.SetAutoReconnectTargets(savedAddresses);
        ReconnectProbeSuspendedDevices(savedAddresses);
    }

    public void RegisterRawInput(IntPtr hwnd)
    {
        _registeredHwnd = hwnd;
        if (!_voiceKeyGuardInstalled)
        {
            bool installed = _voiceKeyGuard.Install();
            int win32Error = installed ? 0 : Marshal.GetLastPInvokeError();
            _voiceKeyGuardInstalled = installed;
            AppLogger.Info($"Remote voice keyboard hook installed={installed}, win32Error={win32Error}, " +
                $"tick={Environment.TickCount64}", "MainViewModel");
        }
        _rawInputReceiver.Register(hwnd);
    }
    public void ProcessRawInput(IntPtr lParam)
    {
        if (_isNewRemoteProbeActive) return;
        _rawInputReceiver.ProcessMessage(lParam);
    }

    internal void HandleRawButtonEvent(IntPtr hDevice, RemoteButton button, bool isDown) => OnRawButtonEvent(hDevice, button, isDown);

    private RemoteDevice? ResolveRawSource(IntPtr handle, string path) =>
        KnownRemotes().FirstOrDefault(device => _bluetoothManager.IsDeviceReady(device.BluetoothAddress) &&
            RawInputReceiver.EvaluateDeviceMatch(_bluetoothManager.GetDeviceContainerId(device.BluetoothAddress) ?? device.ContainerId,
                handle, path, device.BluetoothAddress, requireExactIdentity: true));

    private RemoteModelType ResolveRawModelType(IntPtr handle, string path)
    {
        if (_rawAddresses.TryGetValue(handle, out ulong address) &&
            KnownRemotes().FirstOrDefault(device => device.BluetoothAddress == address) is { } known)
            return known.ModelType;
        return ResolveRawSource(handle, path)?.ModelType ?? RemoteModelType.Unknown;
    }

    private bool IsTargetDevice(IntPtr handle, string path)
    {
        if (_rawAddresses.TryGetValue(handle, out ulong address) &&
            _bluetoothManager.IsDeviceReady(address)) return true;
        if (_nonTargetRawHandles.Contains(handle)) return false;
        var device = ResolveRawSource(handle, path);
        if (device == null)
        {
            _nonTargetRawHandles.Add(handle);
            if (RawInputReceiver.IsKnownRemoteDevice(handle, path))
                AppLogger.Info($"RawInput remote identity unmatched: hDevice=0x{handle:X}, model={RawInputReceiver.InferModelTypeFromDevice(handle, path)}", "MainViewModel");
            return false;
        }
        _rawAddresses[handle] = device.BluetoothAddress;
        AppLogger.Info($"RawInput remote identity matched: hDevice=0x{handle:X}, addr=0x{device.BluetoothAddress:X12}, model={device.ModelType}", "MainViewModel");
        return true;
    }

    private void OnRawButtonEvent(IntPtr handle, RemoteButton button, bool isDown)
    {
        if (_isNewRemoteProbeActive) return;
        if (handle != IntPtr.Zero && _rawAddresses.TryGetValue(handle, out ulong address))
            HandleDeviceButton(address, button, isDown, InputSource.RawInput);
    }

    internal void HandleDeviceButton(ulong address, RemoteButton button, bool isDown, InputSource source = InputSource.Direct)
    {
        if (_isNewRemoteProbeActive) return;

        // 向导的「试试按键」步骤要在这两道闸门之前处理。
        //
        // 原来这段逻辑排在「设备是否就绪」和「是否在已配对列表里」之后：向导刚连上
        // 的遥控器还在等链路稳定、也还没写进配置，这两个判断经常为假，按键就被
        // 静悄悄吞掉了 —— 用户看到的就是「按了没反应，得像底层模式那样才抓得到」。
        // 这里只认向导当前选中的那台，命中就直接反馈并 return，顺带保证测试期间
        // 按到的键不会真的去执行映射动作（按一颗返回键不会再把主界面关掉）。
        if (ActiveOnboardingVm is { CurrentWizardStep: WizardStep.ButtonTest } wizard)
        {
            if (wizard.SelectedDevice?.BluetoothAddress != address)
            {
                LogButtonRoute("different remote selected in wizard");
                return;
            }
            LogButtonRoute("routed to wizard (button test)");
            if (isDown) wizard.NotifyButtonPressed(button, address);
            return;
        }

        if (!_bluetoothManager.IsDeviceReady(address))
        {
            LogButtonRoute("device not ready");
            return;
        }
        var sourceDevice = KnownRemotes().FirstOrDefault(device => device.BluetoothAddress == address);
        if (sourceDevice == null)
        {
            LogButtonRoute("unknown device");
            return;
        }
        if (isDown && button is not (RemoteButton.Voice or RemoteButton.None))
            RecordOrdinaryButton(sourceDevice, button, source);

        if (ActiveOnboardingVm is { } onboarding)
        {
            if (onboarding.SelectedDevice?.BluetoothAddress != address)
            {
                LogButtonRoute("different remote selected in wizard");
                return;
            }
            LogButtonRoute("routed to wizard");
            if (isDown) onboarding.NotifyButtonPressed(button, address);
            if (button != RemoteButton.Voice || onboarding.CurrentWizardStep != WizardStep.VoiceTest) return;
        }

        long now = Environment.TickCount64;
        if (!_dedup.TryGetValue(address, out var deviceDedup))
        {
            deviceDedup = new Dictionary<(RemoteButton, bool), (long, InputSource)>();
            _dedup[address] = deviceDedup;
        }
        bool wasDown = _buttonLogicalDown.GetValueOrDefault((address, button), false);
        if (wasDown == isDown)
        {
            LogButtonRoute("duplicate edge");
            return;
        }
        // Duplicate reports can arrive as a complete second burst after the first
        // source has released. Filter that second press, but every accepted press
        // must be allowed to end even when only a different source sees its release.
        if (isDown && !ButtonActionCatalog.IsDirectional(button) &&
            deviceDedup.TryGetValue((button, true), out var last) &&
            last.Source != source && now - last.Time < 150)
        {
            LogButtonRoute("duplicate press from another input source");
            return;
        }
        deviceDedup[(button, isDown)] = (now, source);
        _buttonLogicalDown[(address, button)] = isDown;
        if (ActiveOnboardingVm == null) ShowMappingPress(button, isDown, sourceDevice);

        string phraseSource = GetPhraseRoutingSource(address);
        if (button == RemoteButton.Voice)
        {
            if (_isCommonPhraseOverlayOpen && isDown && string.Equals(_commonPhraseRouting.Owner, phraseSource, StringComparison.Ordinal))
            {
                _voiceOverlayDismissHeld.Add(address);
                CloseCommonPhraseOverlay();
                return;
            }
            if (!isDown && _voiceOverlayDismissHeld.Remove(address))
            {
                return;
            }
        }
        if (_commonPhraseRouting.Claims(button, phraseSource))
        {
            var decision = _commonPhraseRouting.Handle(button, isDown, phraseSource);
            switch (decision.Action)
            {
                case CommonPhraseRoutingAction.Insert:
                    InsertCommonPhrase(decision.Button);
                    return;
                case CommonPhraseRoutingAction.Close:
                    CloseCommonPhraseOverlay();
                    return;
                case CommonPhraseRoutingAction.Consumed:
                    return;
            }
        }

        if (button == RemoteButton.Voice)
        {
            HandleRemoteVoiceButton(sourceDevice, isDown);
            return;
        }

        if (IsMappingPreviewSuppressed())
        {
            LogButtonRoute("mapping preview active");
            if (!isDown)
            {
                ReleaseHeldDirectPassthrough(address);
                if (_gestures.TryGetValue(address, out var activeGestures))
                {
                    activeGestures.Reset();
                }
            }
            return;
        }

        if (!isDown)
        {
            if (!ReleaseDirectPassthroughKey(address, button) &&
                _gestures.TryGetValue(address, out var receivingGestures))
            {
                receivingGestures.HandleUp(button);
            }
            return;
        }

        if (wasDown) return;

        var foreground = sourceDevice.ApplicationButtonProfiles.Count == 0 ? null : CaptureForegroundApplicationForTest();
        var mapping = sourceDevice.ResolveButtonMapping(button, foreground?.ExecutablePath, foreground?.PackageFamilyName, out bool usesApplicationOverride);
        LogMappingResolution(sourceDevice, button, source, foreground, mapping, usesApplicationOverride);
        if (mapping != null &&
            ButtonActionCatalog.SupportsDirectPassthrough(button) &&
            mapping.GetEffectiveAction(ButtonTrigger.SingleClick).Action == ButtonAction.DirectPassthrough)
        {
            if (_gestures.TryGetValue(address, out var pendingGestures)) pendingGestures.CancelButton(button);
            if (NativeInputSender.TryGetDirectPassthroughVirtualKey(button, out ushort vk) &&
                !_heldDirectPassthrough.ContainsKey((address, button)))
            {
                bool alreadyHeld = _heldDirectPassthrough.Values.Any(entry => entry.VirtualKey == vk);
                var currentForeground = foreground ?? CaptureForegroundApplicationForTest();
                if (alreadyHeld || SendDirectPassthroughKeyForTest(vk, false, false))
                {
                    var heldEntry = new HeldDirectPassthrough(address, button, vk, usesApplicationOverride, currentForeground);
                    _heldDirectPassthrough[(address, button)] = heldEntry;
                    heldEntry.CancelWatchdogTimer = ScheduleDirectPassthroughTimerForTest(DirectPassthroughWatchdogMilliseconds, () =>
                    {
                        if (_heldDirectPassthrough.TryGetValue((address, button), out var current) && ReferenceEquals(current, heldEntry))
                        {
                            AppLogger.Warn($"Direct passthrough watchdog timeout after {DirectPassthroughWatchdogMilliseconds}ms: addr=0x{address:X12}, button={button}, vk=0x{vk:X2}", "MainViewModel");
                            ReleaseDirectPassthroughKey(address, button, clearLogicalDown: true, reason: "watchdog_timeout");
                        }
                    });
                    if (!alreadyHeld)
                    {
                        AppLogger.Info($"Direct passthrough press: addr=0x{address:X12}, button={button}, vk=0x{vk:X2}", "MainViewModel");
                        StartDirectPassthroughRepeatIfNeeded(heldEntry, sourceDevice, currentForeground, useRepeatIntervalImmediately: false);
                    }
                }
            }
            LogButtonRoute("direct passthrough");
            return;
        }

        if (!_gestures.TryGetValue(address, out var gestures))
        {
            gestures = new RemoteButtonGestures(ScheduleButtonGesture, (btn, assignment) =>
            {
                if (_bluetoothManager.IsDeviceReady(address))
                    ExecuteMappedButton(address, btn, assignment);
            });
            _gestures[address] = gestures;
        }
        if (mapping is not null)
        {
            LogButtonRoute("mapping gesture queued");
            if (usesApplicationOverride && foreground is { } target)
                gestures.HandleDown(mapping, target.IsCurrentApplication, target.ExecutablePath);
            else
                gestures.HandleDown(mapping);
        }
        else LogButtonRoute("no mapping assigned");

        void LogButtonRoute(string outcome)
        {
            if (isDown && button != RemoteButton.Voice && _loggedButtonRoutes.Add((address, source, outcome)))
                AppLogger.Info($"Remote button routing: addr=0x{address:X12}, source={source}, button={button}, outcome={outcome}", "MainViewModel");
        }
    }

    /// <summary>
    /// Emits one diagnostic line per distinct key-mapping resolution. PFN and
    /// foreground application are included so it is possible to tell from the
    /// log whether an app-specific mapping matched by stable package identity
    /// or by legacy path fallback. Signatures are deduplicated per device to
    /// avoid flooding the log on repeated presses in the same application.
    /// </summary>
    internal void LogMappingResolution(
        RemoteDevice device,
        RemoteButton button,
        InputSource source,
        ForegroundApplication? foreground,
        ButtonMapping? mapping,
        bool usesApplicationOverride)
    {
        ulong address = device.BluetoothAddress;
        string? foregroundPath = foreground?.ExecutablePath;
        string foregroundExe = string.IsNullOrEmpty(foregroundPath) ? "<none>" : Path.GetFileName(foregroundPath);
        string foregroundPfn = foreground?.PackageFamilyName ?? "<none>";

        var matchedProfile = device.ApplicationButtonProfiles.FirstOrDefault(profile =>
            profile.Matches(foreground?.ExecutablePath, foreground?.PackageFamilyName));
        string matchReason = matchedProfile?.GetMatchReason(foreground?.ExecutablePath, foreground?.PackageFamilyName)
            ?? "<none>";
        string profilePfn = matchedProfile?.PackageFamilyName ?? "<none>";
        string resolvedAction = mapping?.GetEffectiveAction(ButtonTrigger.SingleClick).Action.ToString() ?? "<none>";

        var resolution = $"kind={(usesApplicationOverride ? "app" : "generic")}, profilePfn={profilePfn}, " +
            $"matchBy={matchReason}, action={resolvedAction}";
        string signature = $"{foregroundPath}|{foregroundPfn}|{resolution}";
        if (!_loggedMappingResolutions.Add((address, button, signature))) return;

        AppLogger.Info(
            $"Key mapping resolved: addr=0x{address:X12}, source={source}, button={button}, " +
            $"foregroundExe={foregroundExe}, foregroundPfn={foregroundPfn}, " +
            $"profiles={device.ApplicationButtonProfiles.Count}, {resolution}",
            "KeyMapping");
    }

    private void RecordOrdinaryButton(RemoteDevice sourceDevice, RemoteButton button, InputSource source)
    {
        ulong address = sourceDevice.BluetoothAddress;
        var captureSource = source switch
        {
            InputSource.RawInput => OrdinaryButtonCaptureSource.RawInput,
            InputSource.HidReader => OrdinaryButtonCaptureSource.DirectHid,
            InputSource.Etw => OrdinaryButtonCaptureSource.Etw,
            _ => OrdinaryButtonCaptureSource.None
        };
        if (captureSource == OrdinaryButtonCaptureSource.Etw)
            EnvironmentVm.ReportDecodedEtwButton(address);
        else if (captureSource is OrdinaryButtonCaptureSource.RawInput or OrdinaryButtonCaptureSource.DirectHid)
            EnvironmentVm.ReportDecodedStandardButton(address);

        bool newlyObserved = sourceDevice.OrdinaryButtonCapture != OrdinaryButtonCaptureStatus.Decoded ||
            (sourceDevice.OrdinaryButtonCaptureSources & captureSource) != captureSource;
        bool clearedEtwTruncation = source == InputSource.Etw && sourceDevice.OrdinaryEtwReportTruncated;
        if (!newlyObserved && !clearedEtwTruncation) return;

        foreach (var device in KnownRemotes().Where(device => device.BluetoothAddress == address))
        {
            device.OrdinaryButtonCaptureSources |= captureSource;
            device.OrdinaryButtonCapture = OrdinaryButtonCaptureStatus.Decoded;
            if (source == InputSource.Etw) device.OrdinaryEtwReportTruncated = false;
        }

        if (_activeWarningKind == WarningKind.TruncatedInput &&
            !EnvironmentVm.BthPortRestartPending)
        {
            DismissWarningBanner();
        }

        if (newlyObserved)
            AppLogger.Info($"Ordinary button decoded: addr=0x{address:X12}, source={source}, button={button}", "MainViewModel");
    }

    private void HandleRemoteVoiceButton(RemoteDevice device, bool isDown)
    {
        ulong address = device.BluetoothAddress;
        ulong owner = _bluetoothManager.VoiceDeviceAddress;
        AppLogger.Info($"Remote voice key: addr=0x{address:X12}, isDown={isDown}, owner=0x{owner:X12}", "MainViewModel");
        if (owner != 0 && owner != address) return;
        // 固定一种用法：按一下开始说话，再按一下停。长按松开由蓝牙层的智能切换逻辑收尾。
        if (!isDown) return;
        if (_bluetoothManager.IsStreaming || _bluetoothManager.SessionState == BluetoothSessionState.Opening)
        {
            _ = _bluetoothManager.StopVoiceSessionAsync(address);
        }
        else if (_bluetoothManager.SessionState == BluetoothSessionState.Draining)
        {
            // 上一句正在排空，此刻开始会被蓝牙层拒绝：记下来，等收尾一结束立刻补发。
            lock (_voiceLifecycleLock) _pendingVoiceStartAddress = address;
            AppLogger.Info($"语音键在排空期间按下，空闲后补发开始：设备=0x{address:X12}", "MainViewModel");
        }
        else
        {
            _ = _bluetoothManager.StartVoiceSessionAsync(address);
        }
    }

    private void ExecuteMappedButton(ulong address, RemoteButton button, ConfiguredButtonAction assignment)
    {
        if (IsMappingPreviewSuppressed()) return;

        if (_executeMappingOverride != null)
            _executeMappingOverride(assignment);
        else
            ExecuteButtonAction(address, button, assignment);
    }

    private void ShowMappingPress(RemoteButton button, bool isDown, RemoteDevice? sourceDevice = null)
    {
        if (ActivePageName == "Mapping" && MappingVm.SelectedDevice != null)
        {
            if (sourceDevice != null &&
                sourceDevice.Id != MappingVm.SelectedDevice.Id &&
                sourceDevice.BluetoothAddress != MappingVm.SelectedDevice.BluetoothAddress)
            {
                return;
            }
            MappingVm.NotifyHardwareButtonState(button, isDown);
        }
    }

    /// <summary>
    /// 中止当前语音会话。
    ///
    /// 本地识别模式下没有「已按下的快捷键」需要释放，
    /// 只需作废会话与按键守卫，并确保合成按键不会卡住。
    /// </summary>
    private void ReleaseHeldVoiceShortcut()
    {
        CancelPendingAppFocus();
        var session = _activeVoiceSession;
        _activeVoiceSession = null;
        // 被顶掉/断开的那一句直接作废并释放已取走的音频快照：不识别、不上屏。
        if (session is { InputSession: { } input })
            input.Owner.CancelSession(input);
        lock (_voiceLifecycleLock) _pendingVoiceStartAddress = 0;
        // 禁止之前排队的结果写回试说预览。
        Interlocked.Increment(ref _voiceHudGeneration);
        _voiceKeyGuard.EndShortcutHold();
        _voiceKeyGuardOwnerAddress = 0;
        NativeInputSender.ReleaseAllHeldSyntheticKeys();
        if (session is { } interrupted && System.Windows.Application.Current?.Dispatcher is
            { HasShutdownStarted: false } dispatcher && dispatcher.CheckAccess())
        {
            VoiceHudSessionEnded?.Invoke(new(interrupted.Token, VoiceInputOutcome.NoSpeech,
                AbortReason: VoiceAbortReason.Interrupted));
        }
    }

    /// <summary>
    /// 取消待执行的窗口聚焦。
    ///
    /// 本地识别模式下文字直接注入会话开始时锁定的窗口，不再需要提前把焦点移到应用输入框，
    /// 因此没有待执行的聚焦任务。保留方法以兼容界面调用。
    /// </summary>
    internal void CancelPendingAppFocus() { }

    private bool StopUndispatchedVoiceSession(ActiveVoiceSession session)
    {
        lock (_voiceLifecycleLock)
        {
            if (_liveVoiceToken != session.Token || _activeVoiceSession?.Token != session.Token ||
                !_bluetoothManager.IsStreaming) return false;
            _ = session.DeviceAddress == 0
                ? _bluetoothManager.StopVoiceSessionAsync()
                : _bluetoothManager.StopVoiceSessionAsync(session.DeviceAddress);
            return true;
        }
    }

    internal Func<IntPtr, string?> RawDevicePathResolverForTest { get; set; } = RawInputReceiver.GetDevicePath;

    public void HandleDeviceArrival(IntPtr hDevice)
    {
        AppLogger.Info($"Device arrival notification received for hDevice=0x{hDevice:X}", "MainViewModel");
        _nonTargetRawHandles.Remove(hDevice);
        _rawAddresses.Remove(hDevice);
        _rawInputReceiver.InvalidateDeviceCache(hDevice);
        string? path = RawDevicePathResolverForTest(hDevice);
        var (shouldNotify, targetAddress) = ClassifyHidArrival(hDevice, path);
        if (shouldNotify)
        {
            _bluetoothManager.NotifyHidDeviceArrival(targetAddress);
            if (targetAddress is ulong address && path != null && _bluetoothManager.IsDeviceReady(address) &&
                KnownRemotes().FirstOrDefault(device => device.BluetoothAddress == address) is { } remote)
            {
                Guid? container = _bluetoothManager.GetDeviceContainerId(address) ?? remote.ContainerId;
                if (RawInputReceiver.EvaluateDeviceMatch(container, hDevice, path, address, requireExactIdentity: true))
                    EnsureHidReader(remote, path);
            }
        }
    }

    internal (bool ShouldNotify, ulong? TargetAddress) ClassifyHidArrival(IntPtr hDevice, string? devicePath)
    {
        if (hDevice == IntPtr.Zero || string.IsNullOrWhiteSpace(devicePath))
        {
            return (false, null);
        }

        var remotes = KnownRemotes().DistinctBy(d => d.BluetoothAddress).ToArray();
        if (remotes.Length == 0)
        {
            return (false, null);
        }

        foreach (var remote in remotes)
        {
            Guid? containerId = _bluetoothManager.GetDeviceContainerId(remote.BluetoothAddress) ?? remote.ContainerId;
            if (RawInputReceiver.EvaluateDeviceMatch(containerId, hDevice, devicePath, remote.BluetoothAddress, requireExactIdentity: true))
            {
                return (true, remote.BluetoothAddress);
            }
        }

        if (RawInputReceiver.IsKnownRemoteDevice(hDevice, devicePath))
        {
            var inferredModel = RawInputReceiver.InferModelTypeFromDevice(hDevice, devicePath);
            if (inferredModel != RemoteModelType.Unknown)
            {
                var modelMatches = remotes.Where(r => r.ModelType == inferredModel).ToArray();
                if (modelMatches.Length == 1)
                {
                    return (true, modelMatches[0].BluetoothAddress);
                }
            }
            return (true, null);
        }

        return (false, null);
    }

    public void HandleSystemResume()
    {
        AppLogger.Info("System resume notification received; refreshing Bluetooth remote connections", "MainViewModel");
        lock (_etwProbeLock)
        {
            _etwPacketEventSeen = false;
            _etwSelfHealAttempted = false;
            _confirmedBleTrafficAddresses.Clear();
        }
        _bluetoothManager.NotifySystemResume();
    }

    internal WindowsDiagnosticSnapshot BuildDiagnosticSnapshot()
    {
        var connectedAddresses = _bluetoothManager.ConnectedDeviceAddresses;
        var known = KnownRemotes().DistinctBy(d => d.BluetoothAddress).ToDictionary(d => d.BluetoothAddress);
        var modelDescriptions = new List<string>();

        foreach (ulong addr in connectedAddresses)
        {
            var modelType = known.TryGetValue(addr, out var dev) ? dev.ModelType.ToString() : "Unknown";
            var hwInfo = _bluetoothManager.GetDeviceInformation(addr);
            string hwDetail = !string.IsNullOrWhiteSpace(hwInfo?.ModelNumber)
                ? $"/{hwInfo.ModelNumber}"
                : string.Empty;
            string fwDetail = !string.IsNullOrWhiteSpace(hwInfo?.FirmwareRevision)
                ? $" fw={hwInfo.FirmwareRevision}"
                : string.Empty;
            string identity = $"addr=0x{addr:X12} name='{dev?.Name ?? "unknown"}'";
            string details = $"manufacturer='{hwInfo?.ManufacturerName ?? "unknown"}' " +
                $"vidPid={hwInfo?.VendorProductId ?? "unknown"} hid={hwInfo?.HidVersionText ?? "unknown"} " +
                $"hardware={hwInfo?.HardwareRevision ?? "unknown"} software={hwInfo?.SoftwareRevision ?? "unknown"} " +
                $"voice='{hwInfo?.VoiceProtocol ?? "unknown"}' audio='{hwInfo?.AudioFormat ?? "unknown"}' " +
                $"buttonCapture={dev?.OrdinaryButtonCapture.ToString() ?? "unknown"} " +
                $"captureSources={dev?.OrdinaryButtonCaptureSources.ToString() ?? "None"}";
            modelDescriptions.Add($"{modelType}{hwDetail}{fwDetail} {identity} {details}");
        }

        if (modelDescriptions.Count == 0 &&
            _configService.Current.Devices.FirstOrDefault(d => d.Id == _configService.Current.SelectedDeviceId) is { } selected)
        {
            modelDescriptions.Add($"{selected.ModelType} (selected) addr=0x{selected.BluetoothAddress:X12} name='{selected.Name}'");
        }

        string remoteModelSummary = modelDescriptions.Count > 0 ? string.Join(", ", modelDescriptions) : "none";
        string logPath = AppLogger.CurrentLogFilePath;
        bool logExists = System.IO.File.Exists(logPath);
        long? logSize = null;
        if (logExists)
        {
            // 读不到日志体积就留空：诊断摘要按「未知」展示，不因这一项影响其余字段。
            try { logSize = new System.IO.FileInfo(logPath).Length; } catch { }
        }

        string etwDiagnosticStatus = _isEtwStreamSilent
            ? $"{EtwCaptureStatus} (silent, event402Seen={_etwPacketEventSeen}, uptimeSec={Environment.TickCount64 / 1000})"
            : $"{EtwCaptureStatus} (event402Seen={_etwPacketEventSeen})";

        var cfg = _configService.Current;
        // 应用集成页已移除，诊断快照不再列出启用的应用。
        string[] enabledApps = [];
        int appProfileCount = known.Values.Sum(d => d.ApplicationButtonProfiles.Count);
        string selectedRemoteId = string.IsNullOrWhiteSpace(cfg.SelectedDeviceId) ? "none" : cfg.SelectedDeviceId;

        return new WindowsDiagnosticSnapshot(
            AppVersion: AboutVm.AppVersion,
            OsVersion: Environment.OSVersion.VersionString,
            Architecture: AboutVm.Architecture,
            IsAdministrator: BluetoothAdapterHelper.IsAdministrator(),
            RemoteConnected: _bluetoothManager.IsConnected,
            ConnectedRemoteCount: connectedAddresses.Count,
            RemoteModel: remoteModelSummary,
            SpeechModelStatus: _bluetoothManager.HasSpeechRecognizer ? "已就绪（X-ASR 中英双语离线模型）" : "未加载",
            EtwCaptureStatus: etwDiagnosticStatus,
            RuntimeLogEnabled: AboutVm.DiagnosticLoggingEnabled,
            RuntimeLogAvailable: logExists,
            RuntimeLogPath: logPath,
            RuntimeLogSizeBytes: logSize,
            SystemUptimeSeconds: Environment.TickCount64 / 1000,
            AppLanguage: string.IsNullOrWhiteSpace(cfg.Language) ? "system" : cfg.Language,
            OnboardingCompleted: cfg.HasCompletedOnboarding,
            OnboardingSkipped: cfg.HasSkippedOnboarding,
            SavedRemoteCount: cfg.Devices.Count,
            SelectedRemoteId: selectedRemoteId,
            BthPortRegistryStatus: EnvironmentVm.BthPortRegistryStatus,
            VoiceKeyHookInstalled: _voiceKeyGuardInstalled,
            VoiceAutoStopMinutes: cfg.VoiceAutoStopMinutes,
            EnabledAppIntegrations: enabledApps,
            ApplicationButtonProfileCount: appProfileCount,
            SettingsSaveFailed: _configService.HasSaveFailure);
    }

    public void HandleDeviceRemoval(IntPtr hDevice)
    {
        AppLogger.Info($"Device removal notification received for hDevice=0x{hDevice:X}", "MainViewModel");
        _nonTargetRawHandles.Remove(hDevice);
        _rawInputReceiver.ResetDeviceState(hDevice);
        if (_rawAddresses.Remove(hDevice, out ulong address)) ResetDeviceGestures(address);
    }

    private static Action ScheduleButtonGesture(int delayMilliseconds, Action callback)
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(delayMilliseconds)
        };
        timer.Tick += OnTick;
        timer.Start();
        return Cancel;

        void OnTick(object? sender, EventArgs args)
        {
            Cancel();
            callback();
        }

        void Cancel()
        {
            timer.Stop();
            timer.Tick -= OnTick;
        }
    }

    internal void ExecuteButtonAction(ulong address, RemoteButton button, ConfiguredButtonAction assignment)
    {
        if (!_bluetoothManager.IsConnected || ActiveOnboardingVm != null) return;

        string feedbackActionName = ButtonActionCatalog.FormatFeedbackActionName(
            assignment,
            id => _configService.Current.CustomApplications.FirstOrDefault(a =>
                string.Equals(a.Id, id, StringComparison.Ordinal))?.DisplayName);
        string feedbackActionId = assignment.Action.ToString();
        bool failureReported = false;

        switch (assignment.Action)
        {
            case ButtonAction.Disabled:
            case ButtonAction.DirectPassthrough:
            case ButtonAction.RepeatSingleClick:
                break;

            case ButtonAction.CustomShortcut:
                if (string.IsNullOrWhiteSpace(assignment.Shortcut))
                {
                    ActionFeedbackCenter.RecordFailure(feedbackActionId, feedbackActionName, "还没设置快捷键，去「按键映射」里重新设一个。");
                }
                else
                {
                    LogDispatch("custom shortcut", SendShortcutClickForTest(assignment.Shortcut), $", shortcut='{assignment.Shortcut}'");
                }
                break;

            case ButtonAction.TemporaryVoiceShortcut:
                // 本地识别模式没有「切换输入法快捷键」这回事，该动作保留在映射列表里但不再执行。
                ActionFeedbackCenter.RecordStatus(
                    nameof(ButtonAction.TemporaryVoiceShortcut),
                    ButtonActionCatalog.GetDisplayName(ButtonAction.TemporaryVoiceShortcut),
                    "这个动作是以前给输入法用的，现在用不上了，已经停掉。");
                break;

            case ButtonAction.DeleteLine:
                LogDispatch("delete line", NativeInputSender.SendDeleteLine());
                break;

            case ButtonAction.ScrollUp:
                LogDispatch("scroll up", NativeInputSender.SendMouseWheel(3));
                break;

            case ButtonAction.ScrollDown:
                LogDispatch("scroll down", NativeInputSender.SendMouseWheel(-3));
                break;

            case ButtonAction.LockScreen:
                LogDispatch("lock screen", NativeInputSender.TryLockWorkStation());
                break;

            case ButtonAction.MinimizeWindow:
                LogDispatch("minimize window", NativeInputSender.TryMinimizeForegroundWindow());
                break;

            case ButtonAction.FocusInput:
                _ = TriggerExplicitInputFocusAsync(feedbackActionName);
                LogDispatch("focus input", true, reportSuccess: false);
                break;

            case ButtonAction.ToggleVoice:
                if (_bluetoothManager.IsStreaming || _bluetoothManager.SessionState == BluetoothSessionState.Opening)
                    _ = _bluetoothManager.StopVoiceSessionAsync(address);
                else
                    _ = _bluetoothManager.StartVoiceSessionAsync(address);
                LogDispatch("toggle voice", true, reportSuccess: false);
                break;

            case ButtonAction.OpenCommonPhrases:
                ToggleCommonPhraseOverlay(address);
                LogDispatch("open common phrases", true, reportSuccess: false);
                break;

            case ButtonAction.TextSnippet:
                if (string.IsNullOrEmpty(assignment.Text))
                {
                    ActionFeedbackCenter.RecordFailure(feedbackActionId, feedbackActionName, "还没填要说的话，去「按键映射」里重新填一下。");
                }
                else
                {
                    LogDispatch("text snippet", CommonPhraseInserterForTest.InsertText(assignment.Text));
                }
                break;

            case ButtonAction.OpenUrl:
                LogDispatch("open url", WindowsApplicationLauncher.OpenUrl(assignment.Url, ReportLauncherFailure));
                break;

            case ButtonAction.OpenCustomApplication:
                var profile = _configService.Current.CustomApplications.FirstOrDefault(a =>
                    string.Equals(a.Id, assignment.ApplicationProfileId, StringComparison.Ordinal));
                LogDispatch("open custom application", WindowsApplicationLauncher.LaunchOrActivateCustom(profile, ReportLauncherFailure));
                break;

            default:
                if (ButtonActionCatalog.GetPresetApplication(assignment.Action) is { } presetApp)
                {
                    LogDispatch("open preset application",
                        WindowsApplicationLauncher.LaunchOrActivatePreset(
                            presetApp,
                            () => RequestActivateMainWindow?.Invoke(),
                            ReportLauncherFailure),
                        $", app={presetApp}");
                }
                else if (ButtonActionCatalog.GetMediaCommand(assignment.Action) is var mediaCmd && mediaCmd != MediaCommand.None)
                {
                    LogDispatch("media command", SendMediaForTest(mediaCmd), $", command={mediaCmd}");
                }
                else if (ButtonActionCatalog.GetExecutionShortcut(assignment.Action) is { } presetShortcut)
                {
                    LogDispatch("preset shortcut", SendShortcutClickForTest(presetShortcut), $", shortcut='{presetShortcut}'");
                }
                break;
        }

        void ReportLauncherFailure(string reason)
        {
            failureReported = true;
            ActionFeedbackCenter.RecordFailure(feedbackActionId, feedbackActionName, reason);
        }

        void LogDispatch(string action, bool sent, string details = "", bool reportSuccess = true)
        {
            string lastDownSource = _dedup.TryGetValue(address, out var deviceDedup) &&
                deviceDedup.TryGetValue((button, true), out var lastDown)
                ? lastDown.Source.ToString()
                : "unknown";
            AppLogger.Info($"Mapped {action}: addr=0x{address:X12}, button={button}, lastDownSource={lastDownSource}{details}, sent={sent}", "MainViewModel");
            if (sent)
            {
                if (reportSuccess && ButtonActionCatalog.ShowsSuccessFeedback(assignment.Action))
                {
                    ActionFeedbackCenter.RecordSuccess(feedbackActionId, feedbackActionName);
                }
                return;
            }

            if (failureReported) return;

            bool isAdmin = IsAdministratorForTest();
            string reason = isAdmin
                ? "电脑没接受这个操作。看看要操作的那个窗口是不是还在最前面，或者翻一下运行日志。"
                : "操作没成功，电脑没接受。要操作的那个窗口如果是管理员身份开的，软件也得用管理员身份运行再试。";
            ActionFeedbackCenter.RecordFailure(
                feedbackActionId,
                feedbackActionName,
                reason,
                isAdmin ? null : "以管理员身份重启",
                isAdmin ? null : RestartAsAdministrator);
        }
    }

    private async Task TriggerExplicitInputFocusAsync(string actionName)
    {
        var target = AppComposerFocusForTest.CaptureForegroundForExplicitFocus();
        if (target == null)
        {
            ActionFeedbackCenter.RecordFailure(nameof(ButtonAction.FocusInput), actionName, "现在最前面的这个窗口，没法自动把光标放进输入框。");
            return;
        }
        try
        {
            var result = await AppComposerFocusForTest.FocusAsync(target.Value, () => true, CancellationToken.None).ConfigureAwait(false);
            if (result is AppFocusResult.ExistingInput or AppFocusResult.ComposerFocused)
            {
                ActionFeedbackCenter.RecordSuccess(nameof(ButtonAction.FocusInput), actionName);
            }
            else if (result != AppFocusResult.ForegroundChanged)
            {
                ActionFeedbackCenter.RecordFailure(nameof(ButtonAction.FocusInput), actionName, "没找到能打字的地方。确认那个窗口在最前面，再试一次。");
            }
        }
        catch
        {
            ActionFeedbackCenter.RecordFailure(nameof(ButtonAction.FocusInput), actionName, "光标没放进输入框。确认那个窗口还在最前面，再试一次。");
        }
    }

    internal void ToggleCommonPhraseOverlay(ulong address)
    {
        string source = GetPhraseRoutingSource(address);
        if (_isCommonPhraseOverlayOpen && string.Equals(_commonPhraseRouting.Owner, source, StringComparison.Ordinal))
        {
            CloseCommonPhraseOverlay();
            return;
        }

        var target = CommonPhraseInserterForTest.CaptureTarget();
        if (target == null)
        {
            CloseCommonPhraseOverlay();
            AppLogger.Info($"Common phrase overlay skipped: no external foreground target (addr=0x{address:X12})", "MainViewModel");
            return;
        }

        var dev = KnownRemotes().FirstOrDefault(d => d.BluetoothAddress == address) ?? MappingVm.SelectedDevice;
        var model = dev?.ModelType;
        var buttons = CommonPhraseStore.GetButtons(model);
        if (buttons.Count == 0)
        {
            CloseCommonPhraseOverlay();
            return;
        }

        _commonPhraseTarget = target;
        _commonPhraseRouting.Open(source, buttons);
        _isCommonPhraseOverlayOpen = true;
        RequestToggleCommonPhraseOverlay?.Invoke(model, _commonPhraseStore);
    }

    public void CloseCommonPhraseOverlay()
    {
        _commonPhraseTarget = null;
        if (!_isCommonPhraseOverlayOpen) return;
        _isCommonPhraseOverlayOpen = false;
        _commonPhraseRouting.Close();
        RequestCloseCommonPhraseOverlay?.Invoke();
    }

    public void InsertCommonPhrase(RemoteButton button)
    {
        var target = _commonPhraseTarget;
        var phrase = _commonPhraseStore.GetPhrase(button);
        CloseCommonPhraseOverlay();
        if (target == null || !CommonPhraseInserterForTest.IsTargetActive(target))
        {
            AppLogger.Info($"Common phrase insertion cancelled: foreground target changed before inserting {button}", "MainViewModel");
            return;
        }

        if (phrase != null && !string.IsNullOrEmpty(phrase.InsertionText))
        {
            bool inserted = CommonPhraseInserterForTest.InsertText(phrase.InsertionText, target);
            if (inserted)
                ActionFeedbackCenter.RecordSuccess("common_phrase", "输入常用语");
            else
                ActionFeedbackCenter.RecordFailure("common_phrase", "输入常用语", "常用语没打进去。先把光标点进输入框再试。");
        }
    }

    [RelayCommand]
    public void Navigate(string pageName)
    {
        ActivePageName = pageName;
    }

    public void Dispose()
    {
        _configService.SaveFailureChanged -= OnSettingsSaveFailureChanged;
        _bluetoothManager.ConnectionStatusChanged -= OnConnectionStatusChanged;
        _bluetoothManager.AudioLevelChanged -= OnAudioLevelChanged;
        _bluetoothManager.VoiceSessionStarted -= OnVoiceSessionStarted;
        _bluetoothManager.VoiceSessionEnded -= OnVoiceSessionEnded;
        _bluetoothManager.VoiceButtonPressed -= OnVoiceButtonPressed;
        _bluetoothManager.AudioOutputFailed -= OnAudioOutputFailed;
        _rawInputReceiver.ButtonEvent -= OnRawButtonEvent;
        foreach (var reader in _hidReaders.Values) reader.Dispose();
        _hidReaders.Clear();
        _chromecastButtonReceiver.ButtonEvent -= OnChromecastButtonEvent;
        _chromecastButtonReceiver.TruncatedPacketDetected -= OnChromecastTruncatedPacketDetected;
        _chromecastButtonReceiver.DeviceDisconnected -= OnEtwDeviceDisconnected;
        _chromecastButtonReceiver.SourceBound -= OnEtwSourceBound;
        _chromecastButtonReceiver.UnexpectedDisconnect -= OnEtwUnexpectedDisconnect;
        _chromecastButtonReceiver.StatusChanged -= OnEtwStatusChanged;
        CancelEtwTasks();
        _chromecastButtonReceiver.Dispose();

        ReleaseHeldVoiceShortcut();
        CloseCommonPhraseOverlay();
        _voiceKeyGuard.Dispose();
        ResetGestures();
        GeneralVm.PreferencesChanged -= OnGeneralPreferencesChanged;
        AboutVm.PreferencesChanged -= OnAboutPreferencesChanged;
        if (_activeOnboardingVm != null)
        {
            _activeOnboardingVm.PropertyChanged -= OnOnboardingPropertyChanged;
            _activeOnboardingVm = null;
        }
        GeneralVm.Dispose();
        DevicesVm.DevicesChanged -= OnDevicesChanged;
        DevicesVm.Dispose();
        _rawInputReceiver.Dispose();
    }

    /// <summary>
    /// 「识别后自动回车」偏好发生变化。
    ///
    /// 供语音提示浮层同步第一条提示的文案（说「发送回车」还是「不按回车」）。
    /// 浮层在 App 里，跟识别流程无关，所以单独发一个事件，不塞进重建逻辑。
    /// </summary>
    public event Action? VoiceEnterPreferenceChanged;

    private void OnGeneralPreferencesChanged()
    {
        AboutVm.SyncFromConfig();
        SyncActionFeedbackVisibility();

        // 「识别后自动回车」在通用页可以随时改。已经启用本地语音时立刻重建会话流程，
        // 不重建的话要等下次启动才生效 —— 用户会以为开关没起作用。
        if (_localVoiceInput != null)
        {
            EnableLocalVoiceInput(_configService.Current.VoiceInput.SendEnterAfterInsert);
        }

        VoiceEnterPreferenceChanged?.Invoke();
    }

    private void SyncActionFeedbackVisibility()
    {
        if (_configService.Current.HideAllActionFeedback)
        {
            ActionFeedbackCenter.Dismiss();
        }
        else if (_configService.Current.HideSuccessActionFeedback)
        {
            ActionFeedbackCenter.DismissIfSuccess();
        }
    }

    private void OnAboutPreferencesChanged()
    {
        GeneralVm.SyncFromConfig();
        SyncActionFeedbackVisibility();
    }

    internal void ReleaseVoiceKeysOnCrash()
    {
        try { ReleaseHeldDirectPassthrough(null); } catch { /* 清理路径：失败可忽略 */ }
        try { ReleaseHeldVoiceShortcut(); } catch { }
        try { _voiceKeyGuard.Clear(); } catch { }
    }
}

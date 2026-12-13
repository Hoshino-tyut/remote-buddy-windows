// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Config;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Core.Protocols;
using RemoteBuddy.Platform.Windows.Audio;
using RemoteBuddy.Platform.Windows.Bluetooth;
using RemoteBuddy.Platform.Windows.Input;

namespace RemoteBuddy.App.ViewModels;

public enum WizardMode
{
    Full,
    DeviceOnly,
    Integration
}

public enum WizardStep
{
    Welcome,
    DeviceConnect,
    ButtonTest,
    VoiceTest,
    Complete
}

public sealed record VoiceShortcutOption(string Label, string Value, bool IsCustom = false);

public partial class OnboardingViewModel : ObservableObject, IDisposable
{
    public const string IntegrationSettingsTitle = "说话怎么用";
    public const string VoiceTriggerModeLabel = "语音键怎么用";
    public const string HoldShortcutLabel = "按住才说话，松开就停";
    public const string TapShortcutLabel = "按一下开始，再按一下停";

    private readonly ConfigService _config;
    private readonly IBluetoothManager _bt;

    private readonly WizardStep[] _activeSteps;

    private readonly Action<RemoteDevice> _onDeviceDiscovered;
    private readonly Action<ulong, bool, string> _onConnectionChanged;
    private readonly Action<ulong, float> _onAudioLevelChanged;
    private readonly Action<ulong> _onVoiceSessionEnded;
    private readonly Action<ulong> _onVoiceSessionStarted;

    public WizardMode Mode { get; }

    public WizardStep CurrentWizardStep => _activeSteps[Math.Clamp(CurrentStep - 1, 0, _activeSteps.Length - 1)];

    public string WindowTitle => Mode switch
    {
        WizardMode.DeviceOnly => "添加遥控器 - 遥控搭子",
        WizardMode.Integration => "说话设置 - 遥控搭子",
        _ => "设置向导 - 遥控搭子"
    };

    public string StepProgressText => $"第 {CurrentStep} / {TotalSteps} 步";

    public bool IsCompleted { get; private set; } = false;

    public string CompleteSummaryTitle => Mode switch
    {
        WizardMode.DeviceOnly => "遥控器加好了！",
        WizardMode.Integration => "说话设置好了！",
        _ => "全部设置好了！"
    };

    public string CompleteSummaryDescription => Mode switch
    {
        WizardMode.DeviceOnly => SelectedDevice != null
            ? $"遥控器「{SelectedDevice.Name}」已经连上并测过了。点「完成」就存进你的遥控器列表，可以开始用了。"
            : "遥控器已经连上并测过了。点「完成」就存进你的遥控器列表，可以开始用了。",
        WizardMode.Integration => $"语音键现在是「{(IsHoldToTalk ? HoldShortcutLabel : TapShortcutLabel)}」，说完{(SendEnterAfterInsert ? "会自动按回车" : "只把字打出来，不按回车")}。",
        _ => "遥控器和语音识别都准备好了。在任何程序或文档里，按住遥控器的语音键说话，松手后字就直接打出来。"
    };

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipOrdinaryButtonTestCommand))]
    [NotifyPropertyChangedFor(nameof(ShowButtonTestSkip))]
    private int _currentStep = 1;

    [ObservableProperty]
    private int _totalSteps = 5;

    [ObservableProperty]
    private string _stepTitle = "欢迎使用遥控搭子";

    [ObservableProperty]
    private bool _isScanning = false;

    [ObservableProperty]
    private ObservableCollection<RemoteDevice> _discoveredDevices = new();

    [ObservableProperty]
    private RemoteDevice? _selectedDevice;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipOrdinaryButtonTestCommand))]
    [NotifyPropertyChangedFor(nameof(ShowButtonTestSkip))]
    private bool _isDeviceConnected = false;

    [ObservableProperty]
    private string _deviceConnectionStatus = "还没连上。电脑里显示「已配对」或「已连接」不算数，还要点下面那个设备的「连接」。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonTestHeadline))]
    [NotifyPropertyChangedFor(nameof(ButtonTestHint))]
    private string _lastPressedButtonName = "还没按过键";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SkipOrdinaryButtonTestCommand))]
    [NotifyPropertyChangedFor(nameof(ShowButtonTestSkip))]
    [NotifyPropertyChangedFor(nameof(ButtonTestHeadline))]
    [NotifyPropertyChangedFor(nameof(ButtonTestHint))]
    [NotifyPropertyChangedFor(nameof(IsButtonTestIdle))]
    private bool _hasButtonTested = false;

    /// <summary>
    /// 按键测试步骤居中大卡的主文案：测到之后就是键名本身，没测到之前是占位提示。
    ///
    /// 原来界面上直接绑的是 <see cref="LastPressedButtonName"/>，它带着「已按下: 」
    /// 这样的前缀、还有「还没按过键」「有按键动静」这类句子，放进 24px 的居中大卡里
    /// 读起来很别扭，所以这里单独派生出适合大字显示的文案。
    /// </summary>
    public string ButtonTestHeadline => HasButtonTested
        ? StripPressedPrefix(LastPressedButtonName)
        : "等待按键…";

    /// <summary>大卡下面那行小字：没测到给操作指引，测到了给结论。</summary>
    public string ButtonTestHint => HasButtonTested
        ? "这个键收到了，遥控器是通的。"
        : LastPressedButtonName != "还没按过键"
            ? LastPressedButtonName
            : "按一下遥控器上的方向键或确认键";

    /// <summary>还没测到键时，大卡里显示一枚等待用的圆点而不是对勾。</summary>
    public bool IsButtonTestIdle => !HasButtonTested;

    private static string StripPressedPrefix(string text) =>
        text.StartsWith("已按下: ", StringComparison.Ordinal) ? text["已按下: ".Length..] : text;

    [ObservableProperty]
    private string _truncationWarningMessage = string.Empty;

    public Visibility TruncationWarningVisibility => string.IsNullOrEmpty(TruncationWarningMessage) ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestartBluetooth))]
    private bool _isRestartingBluetooth = false;

    public bool CanRestartBluetooth => !IsRestartingBluetooth;

    [ObservableProperty]
    private string _restartBluetoothStatusText = string.Empty;

    public Visibility RestartBluetoothStatusVisibility => string.IsNullOrEmpty(RestartBluetoothStatusText) ? Visibility.Collapsed : Visibility.Visible;

    public bool IsTestingChromecast => SelectedDevice is { } device &&
        (device.IsG9N9N || G9N9NProtocol.IsCandidate(device.Name));

    public void NotifyTruncatedPacketDetected()
    {
        if (CurrentWizardStep != WizardStep.ButtonTest || !IsDeviceConnected ||
            !IsTestingChromecast || HasButtonTested || TruncationWarningMessage.Length > 0) return;

        LastPressedButtonName = "有按键动静";
        TruncationWarningMessage = "遥控器确实按了键，但电脑没告诉软件是哪个键，所以现在显示不出名字，也没法给它安排动作。刚开过蓝牙的详细记录时，先点旁边的「重启蓝牙」让系统重读一遍设置；还不行就重启电脑，把遥控器重连一次再试。";
        OnPropertyChanged(nameof(TruncationWarningVisibility));
    }

    [RelayCommand]
    public async Task RestartBluetoothAdapterAsync()
    {
        if (IsRestartingBluetooth) return;

        IsRestartingBluetooth = true;
        RestartBluetoothStatusText = "正在重启电脑的蓝牙，稍等一下…";
        OnPropertyChanged(nameof(RestartBluetoothStatusVisibility));

        try
        {
            var (success, msg) = await BluetoothAdapterHelper.RestartBluetoothAdapterAsync();
            RestartBluetoothStatusText = msg;
            OnPropertyChanged(nameof(RestartBluetoothStatusVisibility));
        }
        catch (Exception ex)
        {
            RestartBluetoothStatusText = $"重启出错了：{ex.Message}";
            OnPropertyChanged(nameof(RestartBluetoothStatusVisibility));
        }
        finally
        {
            IsRestartingBluetooth = false;
        }
    }

    [RelayCommand]
    public void OpenDeviceManager() => BluetoothAdapterHelper.OpenDeviceManager();

    [ObservableProperty]
    private float _liveAudioLevel = 0f;

    [ObservableProperty]
    private bool _hasAudioTested = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHoldToTalk))]
    [NotifyPropertyChangedFor(nameof(IsClickToToggle))]
    [NotifyPropertyChangedFor(nameof(CompleteSummaryDescription))]
    private VoiceTriggerMode _triggerMode;

    public bool IsHoldToTalk
    {
        get => TriggerMode == VoiceTriggerMode.HoldToTalk;
        set { if (value) TriggerMode = VoiceTriggerMode.HoldToTalk; }
    }

    public bool IsClickToToggle
    {
        get => TriggerMode == VoiceTriggerMode.ClickToToggle;
        set { if (value) TriggerMode = VoiceTriggerMode.ClickToToggle; }
    }

    /// <summary>
    /// 说完是否自动按回车。第 4 步的勾选框和第 5 步的总结文案都依赖它，
    /// 勾了之后要当场改口，否则说明文字还按旧设置讲话。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceTestInstructions))]
    [NotifyPropertyChangedFor(nameof(CompleteSummaryDescription))]
    private bool _sendEnterAfterInsert = true;

    [ObservableProperty]
    private string _validationError = string.Empty;

    /// <summary>语音试说步骤中，最近一次识别出的文字。</summary>
    [ObservableProperty]
    private string _recognizedText = string.Empty;

    /// <summary>是否已经成功识别过一次。</summary>
    [ObservableProperty]
    private bool _hasVoiceTested = false;

    /// <summary>当前是否正在收音。</summary>
    [ObservableProperty]
    private bool _isVoiceCapturing = false;

    public bool CanSkipSetup => Mode == WizardMode.Full && !_config.Current.HasCompletedOnboarding;

    public string VoiceTestInstructions =>
        "按住遥控器的语音键说一句话，松开后字会自动打出来。" +
        (SendEnterAfterInsert ? "说完还会自动按回车。" : "说完只把字打出来，不按回车。");

    /// <summary>开始一次语音试说。由主视图模型在语音会话开始时调用。</summary>
    internal void BeginVoiceTrial()
    {
        if (CurrentWizardStep != WizardStep.VoiceTest) return;
        IsVoiceCapturing = true;
        RecognizedText = string.Empty;
        ValidationError = string.Empty;
    }

    /// <summary>语音会话结束，收到识别结果。</summary>
    internal void CompleteVoiceTrial(string text)
    {
        if (CurrentWizardStep != WizardStep.VoiceTest) return;
        IsVoiceCapturing = false;

        if (string.IsNullOrWhiteSpace(text))
        {
            ValidationError = "没听清，靠近遥控器再说一次。";
            return;
        }

        RecognizedText = text;
        HasVoiceTested = true;
        ValidationError = string.Empty;
        AppLogger.Info($"语音试说成功，识别长度={text.Length}", "OnboardingViewModel");
    }

    /// <summary>语音会话被打断或出错。</summary>
    internal void FailVoiceTrial(string reason)
    {
        if (CurrentWizardStep != WizardStep.VoiceTest) return;
        IsVoiceCapturing = false;
        ValidationError = reason;
    }

    public event Action? RequestClose;

    public OnboardingViewModel(ConfigService config, IBluetoothManager bt, WizardMode mode = WizardMode.Full)
    {
        _config = config;
        _bt = bt;
        Mode = mode;

        if (Mode == WizardMode.DeviceOnly)
        {
            _activeSteps =
            [
                WizardStep.DeviceConnect,
                WizardStep.ButtonTest,
                WizardStep.VoiceTest,
                WizardStep.Complete
            ];
            DeviceConnectionStatus = "先点「扫描设备」找到遥控器，再点「连接」。";
            TriggerMode = _config.Current.VoiceInput.TriggerMode;
            SendEnterAfterInsert = _config.Current.VoiceInput.SendEnterAfterInsert;
        }
        else if (Mode == WizardMode.Integration)
        {
            _activeSteps =
            [
                WizardStep.VoiceTest,
                WizardStep.Complete
            ];
            TriggerMode = _config.Current.VoiceInput.TriggerMode;
            SendEnterAfterInsert = _config.Current.VoiceInput.SendEnterAfterInsert;
        }
        else
        {
            _activeSteps =
            [
                WizardStep.Welcome,
                WizardStep.DeviceConnect,
                WizardStep.ButtonTest,
                WizardStep.VoiceTest,
                WizardStep.Complete
            ];
            TriggerMode = _config.Current.VoiceInput.TriggerMode;
            SendEnterAfterInsert = _config.Current.VoiceInput.SendEnterAfterInsert;
            IsDeviceConnected = _bt.IsReady;
            SelectedDevice = _config.Current.Devices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId);
            foreach (var device in _config.Current.Devices)
                DiscoveredDevices.Add(device);
            if (IsDeviceConnected) DeviceConnectionStatus = "已经连上了，可以继续。";
        }

        TotalSteps = _activeSteps.Length;

        _onDeviceDiscovered = (dev) => RunOnUiThread(() =>
        {
            if (!DiscoveredDevices.Any(d => d.BluetoothAddress == dev.BluetoothAddress))
            {
                DiscoveredDevices.Add(dev);
            }
        });

        _onConnectionChanged = (addr, connected, name) =>
        {
            if (SelectedDevice is { BluetoothAddress: not 0 } selected && addr != 0 && addr != selected.BluetoothAddress) return;
            void Update()
            {
                bool targetReady = SelectedDevice is { BluetoothAddress: not 0 } device
                    ? (_bt.IsDeviceReady(device.BluetoothAddress) || (connected && (addr == 0 || addr == device.BluetoothAddress)))
                    : connected;
                IsDeviceConnected = targetReady;
                DeviceConnectionStatus = targetReady ? $"已经连上：{name}" : $"还没连上：{name}";
                if (!targetReady)
                {
                    HasButtonTested = false;
                    HasVoiceTested = false;
                    LiveAudioLevel = 0f;
                }
            }

            RunOnUiThread(Update);
        };

        _onAudioLevelChanged = (addr, level) =>
        {
            if (SelectedDevice is { BluetoothAddress: not 0 } selected && addr != 0 && addr != selected.BluetoothAddress) return;
            RunOnUiThread(() => LiveAudioLevel = level);
        };

        _onVoiceSessionEnded = (addr) =>
        {
            if (SelectedDevice is { BluetoothAddress: not 0 } selected && addr != 0 && addr != selected.BluetoothAddress) return;
            RunOnUiThread(() =>
            {
                LiveAudioLevel = 0f;
                IsVoiceCapturing = false;
            });
        };

        _onVoiceSessionStarted = (addr) =>
        {
            if (SelectedDevice is { BluetoothAddress: not 0 } selected && addr != 0 && addr != selected.BluetoothAddress) return;
            RunOnUiThread(() =>
            {
                if (CurrentWizardStep == WizardStep.ButtonTest)
                {
                    NotifyButtonPressed(RemoteButton.Voice, addr);
                }
                else if (CurrentWizardStep == WizardStep.VoiceTest)
                {
                    BeginVoiceTrial();
                }
            });
        };

        _bt.DeviceDiscovered += _onDeviceDiscovered;
        _bt.ConnectionStatusChanged += _onConnectionChanged;
        _bt.AudioLevelChanged += _onAudioLevelChanged;
        _bt.VoiceSessionEnded += _onVoiceSessionEnded;
        _bt.VoiceSessionStarted += _onVoiceSessionStarted;

        UpdateStepMetadata();
    }

    internal void ResumeAfterElevation(RemoteDevice? device, WizardStep step)
    {
        if (device is { BluetoothAddress: not 0 })
        {
            var candidate = DiscoveredDevices.FirstOrDefault(item => item.BluetoothAddress == device.BluetoothAddress);
            if (candidate == null) DiscoveredDevices.Add(device);
            else DiscoveredDevices[DiscoveredDevices.IndexOf(candidate)] = device;
            _ = ConnectDeviceAsync(device);
        }
        int index = Array.IndexOf(_activeSteps, step);
        if (index >= 0) CurrentStep = index + 1;
    }

    private bool _isDisposed = false;
    private int _connectAttemptId;
    private readonly HashSet<ulong> _attemptedDeviceAddresses = [];

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        if (IsScanning)
        {
            _bt.StopScanning();
            IsScanning = false;
        }
        _bt.DeviceDiscovered -= _onDeviceDiscovered;
        _bt.ConnectionStatusChanged -= _onConnectionChanged;
        _bt.AudioLevelChanged -= _onAudioLevelChanged;
        _bt.VoiceSessionEnded -= _onVoiceSessionEnded;
        _bt.VoiceSessionStarted -= _onVoiceSessionStarted;

        if (!IsCompleted && Mode is WizardMode.Full or WizardMode.DeviceOnly)
        {
            foreach (ulong address in _attemptedDeviceAddresses)
            {
                if (_config.Current.Devices.All(d => d.BluetoothAddress != address))
                    _bt.RemoveDevice(address);
            }
            if (Mode == WizardMode.DeviceOnly && !string.IsNullOrEmpty(_config.Current.SelectedDeviceId))
            {
                var prevDev = _config.Current.Devices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId);
                if (prevDev != null && prevDev.BluetoothAddress != 0)
                {
                    _ = _bt.ConnectAsync(prevDev.BluetoothAddress);
                }
            }
        }
    }

    /// <summary>
    /// 蓝牙那边的事件都在后台线程上冒出来，改界面状态一律从这里进。
    /// </summary>
    private static void RunOnUiThread(Action action)
    {
        if (App.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(action);
            return;
        }
        action();
    }

    [RelayCommand]
    public void ToggleScan()
    {
        IsScanning = !IsScanning;
        if (IsScanning)
        {
            _bt.StartScanning();
            _ = _bt.DiscoverPairedRemotesAsync();
        }
        else
        {
            _bt.StopScanning();
        }
    }

    [RelayCommand]
    public async Task ConnectDeviceAsync(RemoteDevice? device)
    {
        if (device == null) return;
        int attemptId = Interlocked.Increment(ref _connectAttemptId);
        ValidationError = string.Empty;
        IsDeviceConnected = false;
        DeviceConnectionStatus = $"正在连接 {device.Name}，稍等一下…";
        AppLogger.Info($"Wizard connect requested: '{device.Name}' (0x{device.BluetoothAddress:X12})", "OnboardingViewModel");
        SelectedDevice = device;
        if (device.BluetoothAddress != 0) _attemptedDeviceAddresses.Add(device.BluetoothAddress);
        try
        {
            _bt.SetDeviceVoiceSettings(device);
            bool ok = await _bt.ConnectAsync(device.BluetoothAddress);
            if (attemptId != Volatile.Read(ref _connectAttemptId) || _isDisposed) return;

            if (ok)
            {
                device.IsConnected = true;
                IsDeviceConnected = true;
                device.ContainerId = _bt.GetDeviceContainerId(device.BluetoothAddress);
                if (device.Mappings == null || device.Mappings.Count == 0)
                {
                    device.Mappings = RemoteDevice.CreateDefaultMappings(device.ModelType);
                }
                DeviceConnectionStatus = $"已经连上：{device.Name}";
            }
            else
            {
                DeviceConnectionStatus = $"没连上 {device.Name}。";
                ValidationError = $"连不上 {device.Name}。看看遥控器是不是已经配对、电量够不够、有没有被别的设备占着。";
                AppLogger.Warn($"Wizard connection failed: {ValidationError}", "OnboardingViewModel");
            }
        }
        catch (Exception ex)
        {
            if (attemptId != Volatile.Read(ref _connectAttemptId) || _isDisposed) return;
            AppLogger.Error($"Wizard connection exception for '{device.Name}' (0x{device.BluetoothAddress:X12})", ex, "OnboardingViewModel");
            DeviceConnectionStatus = $"连 {device.Name} 时出错了。";
            ValidationError = $"连 {device.Name} 时出错了：{ex.Message}";
        }
    }

    internal void NotifyButtonPressed(RemoteButton button, ulong sourceAddress)
    {
        if (CurrentWizardStep != WizardStep.ButtonTest || button == RemoteButton.None ||
            sourceAddress == 0 || SelectedDevice?.BluetoothAddress != sourceAddress) return;

        if (button == RemoteButton.Voice)
        {
            if (!HasButtonTested) LastPressedButtonName = "语音键认出来了，再按个方向键试试";
            return;
        }

        if (!IsDeviceConnected) return;

        LastPressedButtonName = $"已按下: {GetButtonFriendlyName(button)}";
        HasButtonTested = true;
        ValidationError = string.Empty;

        TruncationWarningMessage = string.Empty;
        RestartBluetoothStatusText = string.Empty;
        OnPropertyChanged(nameof(TruncationWarningVisibility));
        OnPropertyChanged(nameof(RestartBluetoothStatusVisibility));
    }

    private static string GetButtonFriendlyName(RemoteButton button) => button switch
    {
        RemoteButton.Up => "方向上键",
        RemoteButton.Down => "方向下键",
        RemoteButton.Left => "方向左键",
        RemoteButton.Right => "方向右键",
        RemoteButton.Ok => "确认键 (OK)",
        RemoteButton.Back => "返回键",
        RemoteButton.Home => "主页键 (Home)",
        RemoteButton.Voice => "语音键",
        RemoteButton.VolumeUp => "音量加 (+)",
        RemoteButton.VolumeDown => "音量减 (-)",
        RemoteButton.Mute => "静音键",
        RemoteButton.Power => "电源键",
        RemoteButton.LiveTv => "电视直播键",
        RemoteButton.Menu => "菜单键",
        RemoteButton.YouTube => "YouTube 键",
        RemoteButton.Netflix => "Netflix 键",
        RemoteButton.Input => "输入源切换键 (Input)",
        _ => button.ToString()
    };

    partial void OnCurrentStepChanged(int value)
    {
        if (CurrentWizardStep == WizardStep.ButtonTest)
        {
            HasButtonTested = false;
            LastPressedButtonName = "还没按过键";
            TruncationWarningMessage = string.Empty;
            RestartBluetoothStatusText = string.Empty;
            OnPropertyChanged(nameof(TruncationWarningVisibility));
            OnPropertyChanged(nameof(RestartBluetoothStatusVisibility));
        }
        if (CurrentWizardStep == WizardStep.VoiceTest)
        {
            HasVoiceTested = false;
            RecognizedText = string.Empty;
            IsVoiceCapturing = false;
            ValidationError = string.Empty;
        }
        UpdateStepMetadata();
    }

    public string NextButtonText => CurrentStep == TotalSteps ? "完成" : "下一步";
    public bool CanGoPrevious => CurrentStep > 1;

    internal void StopScanIfNeeded()
    {
        if (!IsScanning) return;
        _bt.StopScanning();
        IsScanning = false;
    }

    [RelayCommand]
    public void NextStep()
    {
        ValidationError = string.Empty;
        if (CurrentWizardStep == WizardStep.DeviceConnect && IsScanning)
        {
            _bt.StopScanning();
            IsScanning = false;
        }

        // 每一步的放行条件
        switch (CurrentWizardStep)
        {
            case WizardStep.DeviceConnect:
                if (!IsDeviceConnected)
                {
                    ValidationError = "先点那个设备的「连接」，等它连上。电脑蓝牙里显示已连接不算数。";
                    AppLogger.Warn($"DeviceConnect blocked: IsDeviceConnected={IsDeviceConnected}, ManagerReady={_bt.IsReady}, Status={DeviceConnectionStatus}", "OnboardingViewModel");
                    return;
                }
                break;

            case WizardStep.ButtonTest:
                if (!HasButtonTested)
                {
                    ValidationError = "按一下方向键或确认键，或者点「跳过」。";
                    return;
                }
                break;

            case WizardStep.VoiceTest:
                if (!HasVoiceTested)
                {
                    ValidationError = "按住遥控器的语音键说一句话，松开后等字出来。";
                    return;
                }
                break;
        }

        AdvanceStep();
    }

    private bool CanSkipOrdinaryButtonTest() =>
        CurrentWizardStep == WizardStep.ButtonTest && IsDeviceConnected && !HasButtonTested;

    /// <summary>
    /// 「跳过这一步」按钮是否出现在底部按钮组里。命令本身不能直接绑可见性，
    /// 所以把它的可执行条件摊出来给界面用。测到键之后按钮隐去，避免出现
    /// 「已经通过了还留着跳过」这种自相矛盾的状态。
    /// </summary>
    public bool ShowButtonTestSkip => CanSkipOrdinaryButtonTest();

    [RelayCommand(CanExecute = nameof(CanSkipOrdinaryButtonTest))]
    private void SkipOrdinaryButtonTest()
    {
        if (!CanSkipOrdinaryButtonTest()) return;
        AppLogger.Info("Ordinary button verification skipped by user", "OnboardingViewModel");
        ValidationError = string.Empty;
        AdvanceStep();
    }

    private void AdvanceStep()
    {
        if (CurrentStep < TotalSteps)
        {
            AppLogger.Info($"Wizard progressing from Step {CurrentStep} to {CurrentStep + 1} ({CurrentWizardStep})", "OnboardingViewModel");
            CurrentStep++;
            UpdateStepMetadata();
        }
        else
        {
            Complete();
        }
    }

    [RelayCommand]
    public void SkipSetup()
    {
        if (!CanSkipSetup) return;
        if (CurrentWizardStep == WizardStep.VoiceTest)
            _ = _bt.StopVoiceSessionAsync();
        if (!_config.TrySaveOnboarding(null, null, completed: false, out _))
        {
            ValidationError = "设置存不下来，看看配置文件夹是不是没权限。";
            return;
        }
        AppLogger.Info($"First-time setup skipped at {CurrentWizardStep}", "OnboardingViewModel");
        RequestClose?.Invoke();
    }

    [RelayCommand]
    public void PreviousStep()
    {
        ValidationError = string.Empty;
        if (CurrentStep > 1)
        {
            CurrentStep--;
            UpdateStepMetadata();
        }
    }

    [RelayCommand]
    public void Complete()
    {
        if (Mode == WizardMode.Full)
        {
            if (!IsDeviceConnected)
            {
                ValidationError = "遥控器还没连上，存不了设置。";
                return;
            }
        }
        else if (Mode == WizardMode.DeviceOnly)
        {
            if (!IsDeviceConnected)
            {
                ValidationError = "遥控器还没连上，加不进来。";
                return;
            }
        }

        VoiceInputConfig? voice = null;
        if (Mode is WizardMode.Full or WizardMode.Integration)
        {
            voice = new VoiceInputConfig
            {
                TriggerMode = TriggerMode,
                SendEnterAfterInsert = SendEnterAfterInsert
            };
        }

        if (SelectedDevice != null)
        {
            if (string.IsNullOrEmpty(SelectedDevice.HidDevicePath) && SelectedDevice.BluetoothAddress != 0)
            {
                var info = HidDeviceReader.FindBestDevice(SelectedDevice.BluetoothAddress);
                if (info != null)
                {
                    SelectedDevice.HidDevicePath = info.Path;
                    SelectedDevice.HidUsagePage = info.UsagePage;
                    SelectedDevice.HidUsage = info.Usage;
                    SelectedDevice.HidReportLength = info.InputReportByteLength;
                    SelectedDevice.HidCaptureStatus = "已就绪 (RawInput & Direct Stream)";
                }
            }
        }

        if (!_config.TrySaveOnboarding(voice, SelectedDevice, Mode == WizardMode.Full ? true : null, out var savedDevice))
        {
            ValidationError = "设置存不下来，看看配置文件夹是不是没权限。";
            return;
        }
        SelectedDevice = savedDevice;
        IsCompleted = true;
        AppLogger.Info($"Wizard completed (Mode={Mode}) and configuration saved", "OnboardingViewModel");
        RequestClose?.Invoke();
    }

    private void UpdateStepMetadata()
    {
        StepTitle = Mode switch
        {
            WizardMode.Full => CurrentWizardStep switch
            {
                WizardStep.Welcome => "第 1 步：欢迎",
                WizardStep.DeviceConnect => "第 2 步：连上遥控器",
                WizardStep.ButtonTest => "第 3 步：试试按键",
                WizardStep.VoiceTest => "第 4 步：试试说话",
                WizardStep.Complete => "第 5 步：设置好了",
                _ => "第一次设置"
            },
            WizardMode.Integration => CurrentWizardStep switch
            {
                WizardStep.VoiceTest => "第 1 步：试试说话",
                WizardStep.Complete => "第 2 步：说话设置好了",
                _ => "说话设置"
            },
            _ => CurrentWizardStep switch
            {
                WizardStep.DeviceConnect => "第 1 步：连上遥控器",
                WizardStep.ButtonTest => "第 2 步：试试按键",
                WizardStep.VoiceTest => "第 3 步：试试说话",
                WizardStep.Complete => "第 4 步：遥控器加好了",
                _ => "添加遥控器"
            }
        };

        OnPropertyChanged(nameof(CurrentWizardStep));
        OnPropertyChanged(nameof(StepProgressText));
        OnPropertyChanged(nameof(CompleteSummaryTitle));
        OnPropertyChanged(nameof(CompleteSummaryDescription));
        OnPropertyChanged(nameof(NextButtonText));
        OnPropertyChanged(nameof(CanGoPrevious));
    }
}

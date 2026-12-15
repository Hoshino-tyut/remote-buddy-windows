// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RemoteBuddy.Core.Models;

/// <summary>
/// 遥控器型号。本版本只服务 Chromecast 语音遥控器（G9N9N）一种，
/// Unknown 只用于「还没认出来」的过渡状态，识别到之前也按 Chromecast 的布局工作。
/// </summary>
public enum RemoteModelType
{
    Unknown = 0,
    GoogleG9N9N
}

public enum G9N9NVoiceButtonMode
{
    HoldToTalk = 0,
    SmartToggle = 1
}

public enum OrdinaryButtonCaptureStatus
{
    Unverified,
    MissingKeyCode,
    Decoded,
    EtwStreamSilent
}

[Flags]
public enum OrdinaryButtonCaptureSource
{
    None = 0,
    RawInput = 1,
    DirectHid = 2,
    Etw = 4
}

public partial class RemoteDevice : ObservableObject
{
    [ObservableProperty]
    private string _id = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormattedAddress))]
    private ulong _bluetoothAddress;

    [ObservableProperty]
    private Guid? _containerId;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelDisplayName))]
    private RemoteModelType _modelType = RemoteModelType.Unknown;

    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isConnected;

    [ObservableProperty]
    [property: JsonIgnore]
    private int _batteryLevel = -1;

    [ObservableProperty]
    [property: JsonIgnore]
    private RemoteDeviceInformation? _hardwareInformation;

    public const float DefaultMicrophoneGain = 3.1622777f; // +10 dB (20 * log10(3.1622777) = 10.0 dB)

    [ObservableProperty]
    private float _gain = DefaultMicrophoneGain;

    [ObservableProperty]
    private G9N9NVoiceButtonMode _voiceButtonMode = G9N9NVoiceButtonMode.SmartToggle;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HasHidInfo))]
    [NotifyPropertyChangedFor(nameof(HidSpecSummary))]
    private string? _hidDevicePath;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HidSpecSummary))]
    private ushort _hidUsagePage;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HidSpecSummary))]
    private ushort _hidUsage;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(HidSpecSummary))]
    private int _hidReportLength;

    [ObservableProperty]
    [property: JsonIgnore]
    private string _hidCaptureStatus = "待匹配";

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(OrdinaryButtonCaptureSummary))]
    private OrdinaryButtonCaptureStatus _ordinaryButtonCapture;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(OrdinaryButtonCaptureSummary))]
    private OrdinaryButtonCaptureSource _ordinaryButtonCaptureSources;

    [ObservableProperty]
    [property: JsonIgnore]
    [NotifyPropertyChangedFor(nameof(OrdinaryButtonCaptureSummary))]
    private bool _ordinaryEtwReportTruncated;

    [JsonIgnore]
    public string OrdinaryButtonCaptureSummary
    {
        get
        {
            if (OrdinaryButtonCapture == OrdinaryButtonCaptureStatus.EtwStreamSilent)
                return IsG9N9N
                    ? "没收到遥控器的按键信号，方向键这类普通按键暂时用不了（说话不受影响）。重启蓝牙一般就能恢复。"
                    : "没收到遥控器的部分按键信号，有几个补充按键暂时用不了（说话不受影响）。重启蓝牙一般就能恢复。";
            if (OrdinaryButtonCapture == OrdinaryButtonCaptureStatus.MissingKeyCode)
                return "按到了键，但系统没告诉软件是哪个键。";
            if (OrdinaryButtonCapture != OrdinaryButtonCaptureStatus.Decoded)
                return "还没测过。按一下方向键或确认键就能测出来。";

            bool hid = (OrdinaryButtonCaptureSources &
                (OrdinaryButtonCaptureSource.RawInput | OrdinaryButtonCaptureSource.DirectHid)) != 0;
            bool etw = OrdinaryButtonCaptureSources.HasFlag(OrdinaryButtonCaptureSource.Etw);
            if (hid && etw) return "普通按键正常：系统直接给的，和底层记录里的，都收到了。";
            if (etw) return "普通按键正常：是从系统底层记录里收到的。";
            if (hid) return OrdinaryEtwReportTruncated
                ? "普通按键正常：系统直接给的。有个别按键的底层记录不完整，不影响用。"
                : "普通按键正常：系统直接给的。";
            return "普通按键正常。";
        }
    }

    [JsonIgnore]
    public bool HasHidInfo => !string.IsNullOrEmpty(HidDevicePath);

    [JsonIgnore]
    public string HidSpecSummary => HidUsagePage != 0
        ? $"Page 0x{HidUsagePage:X4} · Usage 0x{HidUsage:X4} · 报告 {HidReportLength} 字节"
        : "标准 Consumer Control (待检测)";

    [JsonIgnore]
    public bool IsG9N9N => ModelType == RemoteModelType.GoogleG9N9N;

    public bool MatchesPhysicalDevice(RemoteDevice? other)
    {
        if (other == null) return false;
        if (BluetoothAddress != 0 && other.BluetoothAddress != 0)
        {
            return BluetoothAddress == other.BluetoothAddress;
        }
        return !string.IsNullOrEmpty(Id) && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);
    }

    [JsonIgnore]
    public string FormattedAddress
    {
        get
        {
            if (BluetoothAddress == 0) return "未知地址";
            byte[] bytes = BitConverter.GetBytes(BluetoothAddress);
            return $"{bytes[5]:X2}:{bytes[4]:X2}:{bytes[3]:X2}:{bytes[2]:X2}:{bytes[1]:X2}:{bytes[0]:X2}";
        }
    }

    /// <summary>
    /// 本程序里对这台遥控器的统一叫法。
    ///
    /// 系统蓝牙里它叫 "Chromecast Remote"，硬件信息里还可能是 "A0" —— 这些名字
    /// 对用户没意义，两台遥控器时还容易被当成不同设备。界面上只认这一个名字。
    /// </summary>
    public const string GoogleRemoteDisplayName = "谷歌遥控器";

    /// <summary>
    /// 把系统给的名字收敛成界面上的叫法。遇到 Chromecast / Google 各种别名都算同一台。
    /// 不是这台遥控器就原样返回，不做任何猜测。
    /// </summary>
    public static string NormalizeDisplayName(string? rawName, RemoteModelType modelType)
    {
        if (modelType == RemoteModelType.GoogleG9N9N) return GoogleRemoteDisplayName;
        if (string.IsNullOrWhiteSpace(rawName)) return rawName ?? string.Empty;

        // 型号还没认出来时先按名字兜一下：系统英文名、厂商名都见过。
        string lowered = rawName.ToLowerInvariant();
        if (lowered.Contains("chromecast") || lowered.Contains("google")) return GoogleRemoteDisplayName;
        return rawName;
    }

    [JsonIgnore]
    public string DisplayName => NormalizeDisplayName(Name, ModelType);

    [JsonIgnore]
    public string ModelDisplayName => ModelType switch
    {
        RemoteModelType.GoogleG9N9N => GoogleRemoteDisplayName,
        _ => "还没认出来的遥控器"
    };

    [JsonIgnore]
    public string IllustrationSource => "/Resources/ChromecastG9N9NPhoto.png";

    /// <summary>一句话说明当前触发方式怎么用。</summary>
    [JsonIgnore]
    public string VoiceModeHelp => VoiceButtonMode == G9N9NVoiceButtonMode.SmartToggle
        ? "按一下开始说话，再按一下停。"
        : "按住说话，松手就停。";

    [JsonIgnore]
    public bool IsSmartToggleMode
    {
        get => VoiceButtonMode == G9N9NVoiceButtonMode.SmartToggle;
        set
        {
            if (value && VoiceButtonMode != G9N9NVoiceButtonMode.SmartToggle)
            {
                VoiceButtonMode = G9N9NVoiceButtonMode.SmartToggle;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsHoldToTalkMode));
            }
        }
    }

    [JsonIgnore]
    public bool IsHoldToTalkMode
    {
        get => VoiceButtonMode == G9N9NVoiceButtonMode.HoldToTalk;
        set
        {
            if (value && VoiceButtonMode != G9N9NVoiceButtonMode.HoldToTalk)
            {
                VoiceButtonMode = G9N9NVoiceButtonMode.HoldToTalk;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSmartToggleMode));
            }
        }
    }

    partial void OnVoiceButtonModeChanged(G9N9NVoiceButtonMode value)
    {
        OnPropertyChanged(nameof(VoiceModeHelp));
        OnPropertyChanged(nameof(IsSmartToggleMode));
        OnPropertyChanged(nameof(IsHoldToTalkMode));
    }

    partial void OnModelTypeChanged(RemoteModelType value)
    {
        OnPropertyChanged(nameof(IsG9N9N));
        OnPropertyChanged(nameof(IllustrationSource));
    }

    [ObservableProperty]
    private List<ButtonMapping> _mappings = CreateDefaultMappings(RemoteModelType.Unknown);

    public List<ApplicationButtonProfile> ApplicationButtonProfiles { get; set; } = [];

    public ButtonMapping? ResolveButtonMapping(RemoteButton button, string? applicationPath) =>
        ResolveButtonMapping(button, applicationPath, null, out _);

    public ButtonMapping? ResolveButtonMapping(RemoteButton button, string? applicationPath, out bool usesApplicationOverride) =>
        ResolveButtonMapping(button, applicationPath, null, out usesApplicationOverride);

    public ButtonMapping? ResolveButtonMapping(RemoteButton button, string? applicationPath, string? packageFamilyName) =>
        ResolveButtonMapping(button, applicationPath, packageFamilyName, out _);

    public ButtonMapping? ResolveButtonMapping(
        RemoteButton button,
        string? applicationPath,
        string? packageFamilyName,
        out bool usesApplicationOverride)
    {
        var inherited = Mappings?.FirstOrDefault(mapping => mapping.Button == button);
        var profile = ApplicationButtonProfiles.FirstOrDefault(profile =>
            profile.Matches(applicationPath, packageFamilyName));
        usesApplicationOverride = false;
        if (profile == null) return inherited;

        var resolved = profile.Resolve(inherited ?? new ButtonMapping { Button = button }, out usesApplicationOverride);
        return usesApplicationOverride ? resolved : inherited;
    }

    public static ConfiguredButtonAction GetDefaultAction(
        RemoteModelType type,
        RemoteButton button,
        ButtonTrigger trigger)
    {
        var defaults = CreateDefaultMappings(type);
        var match = defaults.FirstOrDefault(m => m.Button == button);
        return match?.GetConfiguredAction(trigger).Clone() ?? ConfiguredButtonAction.Disabled;
    }

    /// <summary>
    /// Chromecast 语音遥控器（G9N9N）的默认按键布局。
    /// 这一版只支持这一种遥控器，型号参数保留只为兼容既有调用，布局不再按型号分叉。
    /// </summary>
    public static List<ButtonMapping> CreateDefaultMappings(RemoteModelType type)
    {
        _ = type;
        var list = new List<ButtonMapping>();
        void Add(
            RemoteButton btn,
            ButtonAction singleAction,
            ButtonAction? longPressOverride = null)
        {
            bool repeats = singleAction != ButtonAction.Disabled &&
                btn is RemoteButton.Up or RemoteButton.Down or RemoteButton.Left or RemoteButton.Right or
                    RemoteButton.Power or RemoteButton.VolumeUp or RemoteButton.VolumeDown;
            var longPress = longPressOverride ?? (repeats ? ButtonAction.RepeatSingleClick : ButtonAction.Disabled);
            list.Add(new ButtonMapping
            {
                Button = btn,
                SingleClick = new ConfiguredButtonAction { Action = singleAction },
                DoubleClick = ConfiguredButtonAction.Disabled,
                LongPress = new ConfiguredButtonAction { Action = longPress }
            });
        }

        Add(RemoteButton.Power, ButtonAction.DeleteBackward);
        Add(RemoteButton.Up, ButtonAction.ArrowUp);
        Add(RemoteButton.Left, ButtonAction.ArrowLeft);
        Add(RemoteButton.Ok, ButtonAction.ReturnKey, ButtonAction.CommandReturn);
        Add(RemoteButton.Right, ButtonAction.ArrowRight);
        Add(RemoteButton.Down, ButtonAction.ArrowDown);
        Add(RemoteButton.Back, ButtonAction.Escape);
        Add(RemoteButton.Home, ButtonAction.TaskView);
        Add(RemoteButton.VolumeUp, ButtonAction.VolumeUp);
        Add(RemoteButton.VolumeDown, ButtonAction.VolumeDown);
        Add(RemoteButton.Mute, ButtonAction.VolumeMute);
        Add(RemoteButton.YouTube, ButtonAction.PreviousTrack);
        Add(RemoteButton.Netflix, ButtonAction.NextTrack);
        Add(RemoteButton.Input, ButtonAction.PlayPause);
        return list;
    }
}

public enum VoiceTriggerMode
{
    HoldToTalk,
    ClickToToggle
}

/// <summary>
/// 语音输入偏好。本地识别模式下不再需要选择第三方输入法，
/// 也不再需要配置唤醒快捷键与首选录音设备。
/// </summary>
public class VoiceInputConfig
{
    public VoiceTriggerMode TriggerMode { get; set; } = VoiceTriggerMode.HoldToTalk;

    /// <summary>识别完成后是否自动发送回车。</summary>
    public bool SendEnterAfterInsert { get; set; } = true;

    /// <summary>热词列表，用于提升专有名词识别准确率。</summary>
    public List<string> Hotwords { get; set; } = new();
}

public enum ColorMode
{
    System,
    Light,
    Dark
}

public class AppConfig
{
    public ColorMode ColorMode { get; set; } = ColorMode.System;
    public const int DefaultVoiceAutoStopMinutes = 5;
    public static IReadOnlyList<int> VoiceAutoStopOptions { get; } = Array.AsReadOnly(new[] { 3, 5, 10, 15, 30 });

    private int _voiceAutoStopMinutes = DefaultVoiceAutoStopMinutes;
    public int VoiceAutoStopMinutes
    {
        get => Volatile.Read(ref _voiceAutoStopMinutes);
        set => Volatile.Write(ref _voiceAutoStopMinutes,
            VoiceAutoStopOptions.Contains(value) ? value : DefaultVoiceAutoStopMinutes);
    }

    public int Version { get; set; } = 1;
    public string Language { get; set; } = "system"; // "system", "zh-CN", "en-US"
    public bool LaunchAtStartup { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;

    /// <summary>是否把蓝牙与 ETW 的协议级明细写进日志。默认关，排障时再开。</summary>
    public bool VerboseProtocolLogging { get; set; } = false;

    /// <summary>
    /// 旧版本遗留的开机自启项（计划任务 + 老 Run 键）是否已经清过一次。
    /// 程序恒为管理员，启动时顺手删掉，只做一次，不再反复调用 schtasks。
    /// </summary>
    public bool StartupEntryCleanupDone { get; set; }
    public bool DiagnosticLoggingEnabled { get; set; } = true;
    public bool HideAllActionFeedback { get; set; } = false;
    public bool HideSuccessActionFeedback { get; set; } = true;
    public bool HasCompletedOnboarding { get; set; } = false;
    public bool HasSkippedOnboarding { get; set; }
    [JsonIgnore]
    public bool NeedsInitialOnboarding => !HasCompletedOnboarding && !HasSkippedOnboarding;

    public VoiceInputConfig VoiceInput { get; set; } = new();
    public List<RemoteDevice> Devices { get; set; } = new();
    public string? SelectedDeviceId { get; set; }

    /// <summary>
    /// 当前绑定的那一台遥控器。程序只绑一台，所以「设备列表」里最多只有一个元素；
    /// 这个属性是唯一的读写入口，避免各处再各自处理多设备。
    /// </summary>
    [JsonIgnore]
    public RemoteDevice? Device
    {
        get => Devices.Count > 0 ? Devices[0] : null;
        set
        {
            Devices.Clear();
            if (value != null) Devices.Add(value);
        }
    }
    public Dictionary<string, bool> AppIntegrations { get; set; } = new();
    public List<CustomApplicationProfile> CustomApplications { get; set; } = new();
}

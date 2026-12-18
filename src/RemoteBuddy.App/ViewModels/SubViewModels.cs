// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Config;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Platform.Windows.Audio;
using RemoteBuddy.Platform.Windows.Bluetooth;
using RemoteBuddy.Platform.Windows.Input;
using RemoteBuddy.Platform.Windows.Services;

namespace RemoteBuddy.App.ViewModels;

public partial class DevicesViewModel : ObservableObject, IDisposable
{
    private readonly ConfigService _config;
    private readonly IBluetoothManager _bt;
    private readonly Action<WizardMode>? _openWizard;
    private readonly Action<RemoteDevice> _onDeviceDiscovered;
    private readonly Action<ulong, bool, string> _onConnectionChanged;
    private readonly object _gainSaveLock = new();
    private System.Threading.Timer? _gainSaveTimer;
    private bool _hasPendingGainSave;
    private bool _isReloading;
    private bool _disposed;
    private const int GainSaveDebounceMs = 300;

    [ObservableProperty]
    private ObservableCollection<RemoteDevice> _discoveredDevices = new();

    [ObservableProperty]
    private RemoteDevice? _selectedDevice;

    [ObservableProperty]
    private float _deviceGain = RemoteDevice.DefaultMicrophoneGain;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConnectionFeedback))]
    private string _connectionFeedbackMessage = string.Empty;

    public bool HasConnectionFeedback => !string.IsNullOrEmpty(ConnectionFeedbackMessage);

    public event Action? DevicesChanged;

    public bool HasDevices => DiscoveredDevices.Count > 0;

    public DevicesViewModel(ConfigService config, IBluetoothManager bt, Action<WizardMode>? openWizard = null)
    {
        _config = config;
        _bt = bt;
        _openWizard = openWizard;

        foreach (var dev in _config.Current.Devices)
        {
            dev.PropertyChanged += OnDevicePropertyChanged;
            dev.IsConnected = _bt.IsDeviceReady(dev.BluetoothAddress);

            if (string.IsNullOrEmpty(dev.HidDevicePath) && dev.BluetoothAddress != 0)
            {
                var info = HidDeviceReader.FindBestDevice(dev.BluetoothAddress);
                if (info != null)
                {
                    dev.HidDevicePath = info.Path;
                    dev.HidUsagePage = info.UsagePage;
                    dev.HidUsage = info.Usage;
                    dev.HidReportLength = info.InputReportByteLength;
                    dev.HidCaptureStatus = "已就绪 (RawInput & Direct Stream)";
                }
            }

            DiscoveredDevices.Add(dev);
        }

        _selectedDevice = DiscoveredDevices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId);
        if (_selectedDevice != null)
        {
            _bt.SetDeviceVoiceSettings(_selectedDevice);
        }

        _onDeviceDiscovered = (dev) =>
        {
            void Update()
            {
                var existing = DiscoveredDevices.FirstOrDefault(d =>
                    (dev.BluetoothAddress != 0 && d.BluetoothAddress == dev.BluetoothAddress) ||
                    (!string.IsNullOrEmpty(dev.Id) && d.Id == dev.Id));
                if (existing != null)
                {
                    existing.Name = dev.Name;
                    existing.ModelType = dev.ModelType;
                }
            }

            if (App.Current?.Dispatcher != null && !App.Current.Dispatcher.CheckAccess())
            {
                App.Current.Dispatcher.BeginInvoke(Update);
            }
            else
            {
                Update();
            }
        };
        _bt.DeviceDiscovered += _onDeviceDiscovered;

        _onConnectionChanged = (addr, connected, name) =>
        {
            void Update()
            {
                foreach (var dev in DiscoveredDevices)
                {
                    dev.IsConnected = _bt.IsDeviceReady(dev.BluetoothAddress);
                }
                var connectedDev = DiscoveredDevices.FirstOrDefault(d => d.IsConnected);
                if (connectedDev != null)
                {
                    ConnectionFeedbackMessage = string.Empty;
                }
                if (connectedDev != null && (SelectedDevice == null || !DiscoveredDevices.Contains(SelectedDevice)))
                {
                    SelectedDevice = connectedDev;
                }
                RefreshHardwareDetails();
            }

            if (App.Current?.Dispatcher != null && !App.Current.Dispatcher.CheckAccess())
            {
                App.Current.Dispatcher.BeginInvoke(Update);
            }
            else
            {
                Update();
            }
        };
        _bt.ConnectionStatusChanged += _onConnectionChanged;
        _bt.ConnectedDeviceInformationChanged += OnConnectedDeviceInformationChanged;
        _bt.BatteryLevelChanged += OnBatteryLevelChanged;
        RefreshHardwareDetails();
    }

    public DevicesViewModel(ConfigService config, IBluetoothManager bt, Action openOnboarding)
        : this(config, bt, mode => openOnboarding())
    {
    }

    public void Reload()
    {
        _isReloading = true;
        try
        {
            foreach (var dev in DiscoveredDevices)
            {
                dev.PropertyChanged -= OnDevicePropertyChanged;
            }
            DiscoveredDevices.Clear();
            foreach (var dev in _config.Current.Devices)
            {
                dev.PropertyChanged += OnDevicePropertyChanged;
                dev.IsConnected = _bt.IsDeviceReady(dev.BluetoothAddress);

                if (string.IsNullOrEmpty(dev.HidDevicePath) && dev.BluetoothAddress != 0)
                {
                    var info = HidDeviceReader.FindBestDevice(dev.BluetoothAddress);
                    if (info != null)
                    {
                        dev.HidDevicePath = info.Path;
                        dev.HidUsagePage = info.UsagePage;
                        dev.HidUsage = info.Usage;
                        dev.HidReportLength = info.InputReportByteLength;
                        dev.HidCaptureStatus = "已就绪 (RawInput & Direct Stream)";
                    }
                }

                DiscoveredDevices.Add(dev);
            }
            SelectedDevice = DiscoveredDevices.FirstOrDefault(d => d.Id == _config.Current.SelectedDeviceId);
            if (SelectedDevice != null)
            {
                _bt.SetDeviceVoiceSettings(SelectedDevice);
            }
            OnPropertyChanged(nameof(HasDevices));
            RefreshHardwareDetails();
        }
        finally
        {
            _isReloading = false;
        }
    }

    private void OnConnectedDeviceInformationChanged(ulong address)
    {
        if (App.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RefreshHardwareDetails);
        }
        else
        {
            RefreshHardwareDetails();
        }
    }

    private void OnBatteryLevelChanged(ulong address)
    {
        if (App.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(RefreshHardwareDetails);
        }
        else
        {
            RefreshHardwareDetails();
        }
    }

    private void RefreshHardwareDetails()
    {
        foreach (var device in DiscoveredDevices)
        {
            ulong address = device.BluetoothAddress;
            device.BatteryLevel = _bt.GetBatteryLevel(address);
            var bluetooth = _bt.GetDeviceInformation(address);
            if (address == 0 || bluetooth is { PnpId: not null, ProductVersion: not null })
            {
                device.HardwareInformation = bluetooth;
                continue;
            }

            string addressHex = address.ToString("X12");
            var hid = device.HidDevicePath is { } path && path.Contains(addressHex, StringComparison.OrdinalIgnoreCase)
                ? HidDeviceReader.QueryDeviceInfo(path)
                : null;
            hid ??= HidDeviceReader.FindBestDevice(address);
            device.HardwareInformation = AddHidIdentity(address, bluetooth, hid);
        }
    }

    internal static RemoteDeviceInformation? AddHidIdentity(
        ulong address, RemoteDeviceInformation? bluetooth, HidDeviceInfo? hid)
    {
        if (hid is not { VendorId: ushort vendor, ProductId: ushort product } || vendor == 0)
            return bluetooth;

        var information = bluetooth ?? new RemoteDeviceInformation(address);
        bool useHidVersion = information.PnpId is null || information.PnpId == (vendor, product);
        return information with
        {
            PnpId = information.PnpId ?? (vendor, product),
            ProductVersion = information.ProductVersion ?? (useHidVersion ? hid.VersionNumber : null)
        };
    }

    private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isReloading) return;
        if (sender is RemoteDevice dev)
        {
            if (e.PropertyName == nameof(RemoteDevice.Gain))
            {
                _bt.SetDeviceVoiceSettings(dev);
                ScheduleGainSave();
            }
        }
    }

    private void ScheduleGainSave()
    {
        lock (_gainSaveLock)
        {
            if (_disposed) return;
            _hasPendingGainSave = true;
            _gainSaveTimer ??= new System.Threading.Timer(_ => FlushPendingGainSave(), null, GainSaveDebounceMs, Timeout.Infinite);
            _gainSaveTimer.Change(GainSaveDebounceMs, Timeout.Infinite);
        }
    }

    public void FlushPendingGainSave()
    {
        bool shouldSave;
        lock (_gainSaveLock)
        {
            shouldSave = _hasPendingGainSave;
            _hasPendingGainSave = false;
            _gainSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        if (shouldSave)
        {
            _config.Save();
        }
    }

    public void Dispose()
    {
        FlushPendingGainSave();
        lock (_gainSaveLock)
        {
            _disposed = true;
            _gainSaveTimer?.Dispose();
            _gainSaveTimer = null;
        }
        _bt.DeviceDiscovered -= _onDeviceDiscovered;
        _bt.ConnectionStatusChanged -= _onConnectionChanged;
        _bt.ConnectedDeviceInformationChanged -= OnConnectedDeviceInformationChanged;
        _bt.BatteryLevelChanged -= OnBatteryLevelChanged;
        foreach (var dev in DiscoveredDevices)
        {
            dev.PropertyChanged -= OnDevicePropertyChanged;
        }
    }

    [RelayCommand]
    public void AddDevice()
    {
        _openWizard?.Invoke(WizardMode.DeviceOnly);
    }

    [RelayCommand]
    public void DismissConnectionFeedback() => ConnectionFeedbackMessage = string.Empty;

    [RelayCommand]
    public async Task ConnectDeviceAsync(RemoteDevice? device)
    {
        if (device == null) return;

        ConnectionFeedbackMessage = string.Empty;
        bool ok = false;
        string? errorMessage = null;
        try
        {
            _bt.SetDeviceVoiceSettings(device);
            ok = await _bt.ConnectAsync(device.BluetoothAddress);
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            AppLogger.Error($"ConnectDeviceAsync failed for '{device.Name}' (0x{device.BluetoothAddress:X12})", ex, "DevicesViewModel");
        }

        if (ok && _bt.IsDeviceReady(device.BluetoothAddress))
        {
            ConnectionFeedbackMessage = string.Empty;
            if (string.IsNullOrEmpty(device.Id))
            {
                device.Id = device.BluetoothAddress != 0 ? device.BluetoothAddress.ToString("X12") : Guid.NewGuid().ToString("N");
            }
            device.ContainerId = _bt.GetDeviceContainerId(device.BluetoothAddress);
            if (device.Mappings == null || device.Mappings.Count == 0)
            {
                device.Mappings = RemoteDevice.CreateDefaultMappings(device.ModelType);
            }
            bool hadPhysicalMatch = _config.Current.Devices.Any(d => d.MatchesPhysicalDevice(device));
            var canonical = _config.UpsertDevice(device, select: true, save: true);
            SelectedDevice = canonical;
            _bt.SetDeviceVoiceSettings(canonical);
            foreach (var connectedDevice in DiscoveredDevices)
                connectedDevice.IsConnected = _bt.IsDeviceReady(connectedDevice.BluetoothAddress);
            if (!hadPhysicalMatch || !DiscoveredDevices.Contains(canonical))
            {
                Reload();
                DevicesChanged?.Invoke();
            }
        }
        else
        {
            ConnectionFeedbackMessage = string.IsNullOrWhiteSpace(errorMessage)
                ? $"连不上「{device.Name}」。看看它是不是已经配对、电量够不够、有没有被别的程序占着。"
                : $"连「{device.Name}」没成功：{errorMessage}";
            AppLogger.Warn($"DevicesViewModel connect failed for '{device.Name}' (0x{device.BluetoothAddress:X12}): {ConnectionFeedbackMessage}", "DevicesViewModel");
        }
    }

    [RelayCommand]
    public void DisconnectDevice(RemoteDevice? device = null)
    {
        if (device == null) return;
        _bt.DisconnectDevice(device.BluetoothAddress);
        device.IsConnected = false;
    }

    [RelayCommand]
    public async Task ReconnectDeviceAsync(RemoteDevice? device)
    {
        if (device == null) return;
        _bt.DisconnectDevice(device.BluetoothAddress);
        await Task.Delay(250);
        await ConnectDeviceAsync(device);
    }

    public static Func<RemoteDevice, bool>? ConfirmDeviceRemovalHandler { get; set; }

    [RelayCommand]
    public void RemoveDevice(RemoteDevice? device)
    {
        if (device == null) return;

        bool confirmed;
        if (ConfirmDeviceRemovalHandler != null)
        {
            confirmed = ConfirmDeviceRemovalHandler(device);
        }
        else if (IsRunningInTestHost())
        {
            confirmed = true;
        }
        else
        {
            var result = System.Windows.MessageBox.Show(
                $"要解除和「{device.Name}」的绑定吗？\n\n它在遥控搭子里的按键设置和音量大小会一起清掉，以后也不会自动连它。\n电脑蓝牙里的配对不会被删；以后点「连接遥控器」还能重新配上。",
                "取消绑定？",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question);
            confirmed = result == System.Windows.MessageBoxResult.Yes;
        }

        if (!confirmed) return;

        device.PropertyChanged -= OnDevicePropertyChanged;
        if (device.BluetoothAddress != 0)
        {
            _bt.RemoveDevice(device.BluetoothAddress);
        }
        else if (device.BluetoothAddress == SelectedDevice?.BluetoothAddress || device.IsConnected)
        {
            _bt.DisconnectDevice(device.BluetoothAddress);
        }
        if (SelectedDevice?.MatchesPhysicalDevice(device) == true) SelectedDevice = null;
        for (int i = DiscoveredDevices.Count - 1; i >= 0; i--)
        {
            var entry = DiscoveredDevices[i];
            if (entry.MatchesPhysicalDevice(device) || entry.Id == device.Id)
            {
                entry.PropertyChanged -= OnDevicePropertyChanged;
                DiscoveredDevices.RemoveAt(i);
            }
        }
        _config.Update(cfg =>
        {
            cfg.Devices.RemoveAll(d => d.MatchesPhysicalDevice(device) || d.Id == device.Id);
            if (!string.IsNullOrEmpty(cfg.SelectedDeviceId) &&
                !cfg.Devices.Any(d => string.Equals(d.Id, cfg.SelectedDeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                cfg.SelectedDeviceId = null;
            }
        });
        DevicesChanged?.Invoke();
        OnPropertyChanged(nameof(HasDevices));
    }

    [RelayCommand]
    public void SaveGain(RemoteDevice? device)
    {
        if (device == null) return;
        _bt.SetDeviceVoiceSettings(device);
        lock (_gainSaveLock)
        {
            _hasPendingGainSave = false;
            _gainSaveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        _config.Save();
    }

    partial void OnSelectedDeviceChanged(RemoteDevice? value)
    {
        if (value != null)
        {
            _bt.SetDeviceVoiceSettings(value);
            if (_isReloading) return;
            _config.Update(cfg =>
            {
                cfg.SelectedDeviceId = value.Id;
                if (value.Mappings == null || value.Mappings.Count == 0)
                {
                    value.Mappings = RemoteDevice.CreateDefaultMappings(value.ModelType);
                }
            });
        }
    }

    internal static bool IsRunningInTestHost()
    {
        string processName = System.Diagnostics.Process.GetCurrentProcess().ProcessName.ToLowerInvariant();
        if (processName.Contains("testhost") || processName.Contains("vstest") || processName.Contains("xunit"))
        {
            return true;
        }

        return AppDomain.CurrentDomain.GetAssemblies()
            .Any(a => a.GetName().Name?.ToLowerInvariant().Contains("xunit") == true ||
                      a.GetName().Name?.ToLowerInvariant().Contains("test") == true);
    }
}

public partial class EnvironmentViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeColor))]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeBgColor))]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeBorderColor))]
    [NotifyPropertyChangedFor(nameof(EtwStatusDescription))]
    [NotifyPropertyChangedFor(nameof(IsEtwReady))]
    private EtwCaptureStatus _etwStatus = EtwCaptureStatus.Idle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeText))]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeColor))]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeBgColor))]
    [NotifyPropertyChangedFor(nameof(EtwStatusBadgeBorderColor))]
    [NotifyPropertyChangedFor(nameof(EtwStatusDescription))]
    [NotifyPropertyChangedFor(nameof(IsEtwReady))]
    [NotifyPropertyChangedFor(nameof(BthPortRegistryStatus))]
    private bool _isEtwStreamSilent;

    private bool IsEtwRunningSilent => IsEtwStreamSilent &&
        EtwStatus is EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker;

    public string EtwStatusBadgeText => IsEtwRunningSilent ? "已启动 · 没收到按键" : EtwStatus switch
    {
        EtwCaptureStatus.RunningInProcess => "正常",
        EtwCaptureStatus.RunningElevatedWorker => "正常",
        EtwCaptureStatus.Starting => "正在启动",
        EtwCaptureStatus.ElevationDeclined => "没给管理员权限",
        EtwCaptureStatus.Disconnected => "断开了",
        EtwCaptureStatus.Failed => "启动失败",
        _ => "还没启动"
    };

    public string EtwStatusBadgeColor => IsEtwRunningSilent ? "#FFB347" : EtwStatus switch
    {
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker => "#44FF88",
        EtwCaptureStatus.Starting => "#88CCFF",
        EtwCaptureStatus.ElevationDeclined or EtwCaptureStatus.Disconnected => "#FFB347",
        EtwCaptureStatus.Failed => "#FF6666",
        _ => "#AAB1BE"
    };

    public string EtwStatusBadgeBgColor => IsEtwRunningSilent ? "#3D2E18" : EtwStatus switch
    {
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker => "#1C3827",
        EtwCaptureStatus.Starting => "#1E2836",
        EtwCaptureStatus.ElevationDeclined or EtwCaptureStatus.Disconnected => "#3D2E18",
        EtwCaptureStatus.Failed => "#3D1818",
        _ => "#25272B"
    };

    public string EtwStatusBadgeBorderColor => IsEtwRunningSilent ? "#8A5A1A" : EtwStatus switch
    {
        EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker => "#2D6A42",
        EtwCaptureStatus.Starting => "#385373",
        EtwCaptureStatus.ElevationDeclined or EtwCaptureStatus.Disconnected => "#8A5A1A",
        EtwCaptureStatus.Failed => "#8A2D2D",
        _ => "#3E4249"
    };

    public string EtwStatusDescription => IsEtwRunningSilent
        ? "按键捕获已经启动，但遥控器连上、也通信了，却一个按键信号都没收到。电脑开机太久或者休眠唤醒之后容易这样，点「重启蓝牙」一般就好了。"
        : EtwStatus switch
        {
            EtwCaptureStatus.RunningInProcess => "按键捕获正常工作。",
            EtwCaptureStatus.RunningElevatedWorker => "按键捕获正常工作。",
            EtwCaptureStatus.Starting => "正在启动。弹出权限询问窗口的话，点「是」。",
            EtwCaptureStatus.ElevationDeclined => "权限没给。可以在上面点「以管理员身份重启」，不然有几个按键可能用不了。",
            EtwCaptureStatus.Disconnected => "按键捕获断开了。点右上角「刷新状态」再试一次。",
            EtwCaptureStatus.Failed => "按键捕获没起来。点右上角「刷新状态」再试一次。",
            _ => "按键捕获还没启动。"
        };

    public bool IsEtwReady =>
        (EtwStatus is EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker) && !IsEtwStreamSilent;
    public void UpdateEtwStatus(EtwCaptureStatus status)
    {
        EtwStatus = status;
    }

    public bool IsAdministrator => _isAdministrator();

    public string AdminStatusBadgeText => IsAdministrator ? "管理员" : "普通用户";

    public string AdminStatusBadgeColor => IsAdministrator ? "#44FF88" : "#FFB347";

    public string AdminStatusBadgeBgColor => IsAdministrator ? "#1C3827" : "#3D2E18";

    public string AdminStatusBadgeBorderColor => IsAdministrator ? "#2D6A42" : "#8A5A1A";

    public string AdminStatusDescription => IsAdministrator
        ? "软件现在是管理员身份在跑，功能都能用。下面是各项的状态。"
        : "软件现在是普通身份在跑。下面这些操作要用到管理员权限，需要时会提示你。";

    private readonly Func<bool> _isAdministrator;
    private readonly Func<bool> _readBthPortRegistry;
    private readonly Func<int> _readBthPortRevision;
    private readonly HashSet<ulong> _remotesWithTruncatedEtwReports = [];
    private readonly HashSet<ulong> _remotesWithStandardButtonCapture = [];
    private int _seenBthPortRevision;
    private bool _hasReadBthPortRegistry;
    private bool _pendingBthPortChanges;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BthPortRegistryStatus))]
    [NotifyPropertyChangedFor(nameof(BthPortRestartNeedsElevation))]
    [NotifyPropertyChangedFor(nameof(ShowRestartBluetooth))]
    [NotifyCanExecuteChangedFor(nameof(RestartBluetoothCommand))]
    private bool _isBthPortRegistryConfigured;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BthPortRegistryStatus))]
    [NotifyPropertyChangedFor(nameof(ShowRestartBluetooth))]
    [NotifyCanExecuteChangedFor(nameof(RestartBluetoothCommand))]
    private bool _bthPortRestartPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BthPortRegistryStatus))]
    [NotifyPropertyChangedFor(nameof(ShowRestartBluetooth))]
    [NotifyCanExecuteChangedFor(nameof(RestartBluetoothCommand))]
    private bool _hasIncompleteSupplementaryCapture;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BthPortRegistryStatus))]
    private bool _isBthPortCaptureVerified;

    [ObservableProperty]
    private string _bluetoothRestartStatus = string.Empty;

    public string BthPortRegistryStatus => !IsBthPortRegistryConfigured ? "没打开" :
        BthPortRestartPending ? "重启蓝牙后生效" :
        HasIncompleteSupplementaryCapture ? "已打开，个别按键收不全" :
        IsEtwStreamSilent ? "已打开，没收到按键" :
        IsBthPortCaptureVerified ? "已生效" : "已打开，还没测过";
    public bool BthPortRestartNeedsElevation => !IsBthPortRegistryConfigured && !IsAdministrator;
    public bool ShowRestartBluetooth => !IsBthPortRegistryConfigured
        ? IsAdministrator : BthPortRestartPending || HasIncompleteSupplementaryCapture;

    internal Func<Task<(bool Success, string Message)>> RestartBluetoothAdapter { get; init; } =
        BluetoothAdapterHelper.RestartBluetoothAdapterAsync;

    private void RefreshBthPortRegistryStatus()
    {
        bool configured = _readBthPortRegistry();
        int revision = _readBthPortRevision();

        // The elevated capture process can write the settings without changing this process's revision.
        if (configured && (revision != _seenBthPortRevision || (_hasReadBthPortRegistry && !IsBthPortRegistryConfigured)))
        {
            _pendingBthPortChanges = true;
            IsBthPortCaptureVerified = false;
        }
        else if (!configured)
        {
            _pendingBthPortChanges = false;
            IsBthPortCaptureVerified = false;
        }

        _seenBthPortRevision = revision;
        _hasReadBthPortRegistry = true;
        IsBthPortRegistryConfigured = configured;
        UpdateBthPortRestartPending();
    }

    internal void ResetBthPortRegistryBaselineForTest()
    {
        _hasReadBthPortRegistry = false;
        _pendingBthPortChanges = false;
        _seenBthPortRevision = _readBthPortRevision();
        RefreshBthPortRegistryStatus();
    }

    internal void ReportTruncatedEtwButton(ulong address)
    {
        if (_remotesWithTruncatedEtwReports.Add(address))
        {
            IsBthPortCaptureVerified = false;
            UpdateBthPortRestartPending();
        }
    }

    internal void ReportDecodedStandardButton(ulong address)
    {
        if (_remotesWithStandardButtonCapture.Add(address) && _remotesWithTruncatedEtwReports.Contains(address))
            UpdateBthPortRestartPending();
    }

    internal void ForgetButtonCapture(ulong address)
    {
        _remotesWithStandardButtonCapture.Remove(address);
        if (_remotesWithTruncatedEtwReports.Remove(address)) UpdateBthPortRestartPending();
    }

    internal void ReportDecodedEtwButton(ulong address)
    {
        _remotesWithTruncatedEtwReports.Remove(address);
        _pendingBthPortChanges = false;
        ClearEtwStreamSilent();
        IsBthPortCaptureVerified = IsBthPortRegistryConfigured && _remotesWithTruncatedEtwReports.Count == 0;
        UpdateBthPortRestartPending();
    }

    internal void ReportEtwStreamSilent()
    {
        IsEtwStreamSilent = true;
        IsBthPortCaptureVerified = false;
    }

    internal void ClearEtwStreamSilent()
    {
        IsEtwStreamSilent = false;
    }

    private void UpdateBthPortRestartPending()
    {
        HasIncompleteSupplementaryCapture = _remotesWithTruncatedEtwReports.Count > 0;
        BthPortRestartPending = _pendingBthPortChanges ||
            _remotesWithTruncatedEtwReports.Any(address => !_remotesWithStandardButtonCapture.Contains(address));
    }

    partial void OnEtwStatusChanged(EtwCaptureStatus value)
    {
        if (value is not (EtwCaptureStatus.RunningInProcess or EtwCaptureStatus.RunningElevatedWorker))
        {
            ClearEtwStreamSilent();
        }
        RefreshBthPortRegistryStatus();
    }

    internal async Task<(bool Success, string Message)> RestartBthPortAsync()
    {
        var result = await RestartBluetoothAdapter();
        RefreshBthPortRegistryStatus();
        if (result.Success)
        {
            _pendingBthPortChanges = false;
            _remotesWithTruncatedEtwReports.Clear();
            ClearEtwStreamSilent();
            IsBthPortCaptureVerified = false;
            UpdateBthPortRestartPending();
        }
        return result;
    }

    [RelayCommand(CanExecute = nameof(ShowRestartBluetooth))]
    private async Task RestartBluetoothAsync()
    {
        BluetoothRestartStatus = "正在重启电脑的蓝牙…";
        try
        {
            var result = await RestartBthPortAsync();
            BluetoothRestartStatus = result.Message;
        }
        catch (Exception ex)
        {
            AppLogger.Error("Bluetooth adapter restart failed", ex, nameof(EnvironmentViewModel));
            BluetoothRestartStatus = "蓝牙没重启成功。";
            RefreshBthPortRegistryStatus();
        }
    }

    public EnvironmentViewModel()
        : this(BluetoothAdapterHelper.IsAdministrator, BthPortRegistryHelper.IsConfigured, () => BthPortRegistryHelper.ConfigurationRevision)
    {
    }

    internal EnvironmentViewModel(Func<bool> isAdministrator, Func<bool> readBthPortRegistry, Func<int> readBthPortRevision)
    {
        _isAdministrator = isAdministrator;
        _readBthPortRegistry = readBthPortRegistry;
        _readBthPortRevision = readBthPortRevision;
        RefreshStatus();
    }

    internal Action? RestartApplicationAsAdministrator { get; init; }

    [RelayCommand]
    public void RestartAsAdministrator()
    {
        if (RestartApplicationAsAdministrator is { } restart)
        {
            restart();
            return;
        }

        if (BluetoothAdapterHelper.RestartAppAsAdministrator())
        {
            if (System.Windows.Application.Current?.MainWindow is Views.MainWindow mw)
            {
                mw.IsExplicitExit = true;
            }
            System.Windows.Application.Current?.Shutdown();
        }
    }

    internal Action? RetryFailedButtonCapture { get; init; }

    [RelayCommand]
    private void RefreshStatusFromPage()
    {
        RetryFailedButtonCapture?.Invoke();
        RefreshStatus();
    }

    public void RefreshStatus()
    {
        ApplyStatus();
        RefreshBthPortRegistryStatus();
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    private void ApplyStatus()
    {
        OnPropertyChanged(nameof(IsAdministrator));
        OnPropertyChanged(nameof(AdminStatusBadgeText));
        OnPropertyChanged(nameof(AdminStatusBadgeColor));
        OnPropertyChanged(nameof(AdminStatusBadgeBgColor));
        OnPropertyChanged(nameof(AdminStatusBadgeBorderColor));
        OnPropertyChanged(nameof(AdminStatusDescription));
        OnPropertyChanged(nameof(BthPortRestartNeedsElevation));
        OnPropertyChanged(nameof(ShowRestartBluetooth));
        RestartBluetoothCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>重建识别引擎的结果：换没换成，以及给用户看的那句话。</summary>
/// <param name="Ok">引擎真的换上了。换失败时清单里的新热词还没生效。</param>
/// <param name="Message">界面上直接显示的一句。</param>
internal readonly record struct HotwordReloadResult(bool Ok, string Message);

public partial class GeneralViewModel : ObservableObject, IDisposable
{
    private readonly ConfigService _config;
    private readonly IBluetoothManager _bt;
    private readonly Action<WizardMode> _openWizard;
    private readonly Action<string> _navigate;
    private readonly Action<ulong, bool, string> _connectionChangedHandler;

    // ------------------------------------------------------------ 开机自启
    //
    // 程序恒为管理员，用注册表 Run 项启动会在每次登录时弹 UAC，所以登记的是
    // 「计划任务 + 最高权限」，登录时由系统直接拉起，不弹框。
    //
    // 开关状态只读配置，不查计划任务：查一次要起 schtasks.exe（两三百毫秒），
    // 挂在这个页面的刷新路径上会点一下卡一下（这是上一版删掉开关的原因）。
    // 登记失败就立刻把开关拨回去，不留「界面开着、实际没登记」的假状态。
    //
    // 配置不等于事实：卸载程序会删掉计划任务，配置却留在用户目录。所以启动时
    // 由 App 在后台核对一次真实状态（见 EnsureLaunchAtStartup），对不上就补登；
    // 补不上时用 ReportStartupRegistrationUnavailable 把开关拨到真实的一面。

    /// <summary>登记/删除计划任务的钩子；测试里换成假实现，避免真去调 schtasks。</summary>
    internal Func<bool, bool, bool> StartupRegistrar { get; set; } = StartupService.SetLaunchAtStartup;

    private bool _launchAtStartup;

    public bool LaunchAtStartup
    {
        get => _launchAtStartup;
        set
        {
            if (!SetProperty(ref _launchAtStartup, value)) return;

            if (StartupRegistrar(value, _silentStartup))
            {
                _config.Update(cfg =>
                {
                    cfg.LaunchAtStartup = value;
                    // 用户已经明确表态，启动时那次「清理旧自启项」不必再做
                    cfg.StartupEntryCleanupDone = true;
                });
                StartupHint = value
                    ? (_silentStartup
                        ? "已登记：登录 Windows 后静默启动（仅托盘），全程管理员权限，不弹 UAC 确认。"
                        : "已登记：登录 Windows 后自动启动并显示主窗口，全程管理员权限，不弹 UAC 确认。")
                    : string.Empty;
                return;
            }

            _launchAtStartup = !value;
            OnPropertyChanged();
            StartupHint = value
                ? "登记计划任务失败。杀毒软件有时会拦计划任务，放行后重试；也可以双击安装包选「修复」，或在「任务计划程序」里手动添加。"
                : "没能删掉开机自启项。重启后再试一次；也可以打开「任务计划程序」，删掉里面的 RemoteBuddy。";
            AppLogger.Warn($"开机自启切换失败（enable={value}）", "General");
        }
    }

    // ------------------------------------------------------------ 静默启动

    private bool _silentStartup;

    /// <summary>
    /// 开机自动启动时是否只驻留托盘、不弹出主窗口。
    /// 修改时如果开机自启已经开着，会立刻重写计划任务参数，下次登录即按新方式启动。
    /// </summary>
    public bool SilentStartup
    {
        get => _silentStartup;
        set
        {
            if (!SetProperty(ref _silentStartup, value)) return;

            if (_launchAtStartup && !StartupRegistrar(true, value))
            {
                _silentStartup = !value;
                OnPropertyChanged();
                StartupHint = "没能更新开机自启方式。请检查「任务计划程序」里的 RemoteBuddy，或把「开机自动启动」关掉再打开一次。";
                AppLogger.Warn($"静默启动切换失败（enable={value}）", "General");
                return;
            }

            _config.Update(cfg => cfg.SilentStartup = value);
            if (_launchAtStartup)
            {
                StartupHint = value
                    ? "已登记：登录 Windows 后静默启动（仅托盘），全程管理员权限，不弹 UAC 确认。"
                    : "已登记：登录 Windows 后自动启动并显示主窗口，全程管理员权限，不弹 UAC 确认。";
            }
        }
    }

    /// <summary>
    /// 启动核对没能完成时，把开关拨到系统真实的那一面，并把原因说清楚。
    ///
    /// 两种情况：想开但没登记上（开关归「关」），想关但任务删不掉（开关归「开」）。
    /// 配置跟着写回真实状态，下次启动不会又按错的意图去折腾。
    /// </summary>
    internal void ReportStartupRegistrationUnavailable(bool desired)
    {
        bool actual = !desired;
        _launchAtStartup = actual;
        OnPropertyChanged(nameof(LaunchAtStartup));

        StartupHint = desired
            ? "开机自启没能登记上。杀毒软件有时会拦计划任务，放行后把开关关掉再打开一次；也可以双击安装包选「修复」。"
            : "系统里还留着开机自启项，这次没删掉。重启后再关一次；也可以打开「任务计划程序」，删掉里面的 RemoteBuddy。";

        _config.Update(cfg => cfg.LaunchAtStartup = actual);
        AppLogger.Warn($"开机自启核对未完成，开关按真实状态归位（实际={actual}）", "General");
    }

    private string _startupHint = string.Empty;

    /// <summary>
    /// 开机自启操作的结果提示；为空时那段空间什么都不显示。
    /// 界面把它放在标签与开关之间的剩余宽度里（单行省略），不会把卡片撑高。
    /// </summary>
    public string StartupHint
    {
        get => _startupHint;
        private set => SetProperty(ref _startupHint, value);
    }

    // ------------------------------------------------------------ 语音热词
    //
    // 清单是一份纯文本（%APPDATA%\RemoteBuddy\hotwords.txt），不是安装目录那份模板，
    // 所以升级程序不会把用户填的词冲掉。
    //
    // 引擎只在初始化时读一次热词，这是硬限制。所以「改完立刻生效」只能重建引擎：
    // 重建要读上百 MB 模型、大约三秒，放在后台跑，跑完再把新引擎换上去。
    // 界面这边只负责点按钮和把结果如实说出来。

    /// <summary>重建识别引擎并换上去，返回结果。由 App 接真实实现。</summary>
    internal Func<Task<HotwordReloadResult>> HotwordReloader { get; set; } =
        () => Task.FromResult(new HotwordReloadResult(false, "识别引擎还没就绪，等几秒再试。"));

    /// <summary>用系统默认程序打开清单，返回是否打开成功。</summary>
    internal Func<bool> HotwordEditor { get; set; } = HotwordService.OpenInEditor;

    /// <summary>当前清单里几个词。默认读真实文件，测试里换成固定值。</summary>
    internal Func<int> HotwordCounter { get; set; } = HotwordService.CountWords;

    /// <summary>清单状态那一行：几个词、有没有超上限。</summary>
    public string HotwordSummary => HotwordService.DescribeCount(HotwordCounter());

    /// <summary>清单文件的版本戳；测试里换成固定值，不碰真实文件。</summary>
    internal Func<long> HotwordStamper { get; set; } = HotwordService.FileStamp;

    /// <summary>
    /// 引擎装载时那份清单的版本戳。第一次比对时取基准 —— 构造这个界面对象的时刻
    /// 和引擎真正读清单的时刻不完全同步，早取没意义。
    /// </summary>
    private long? _hotwordStampAtLoad;

    private bool _hotwordsStale;

    /// <summary>文件改过了、但还没重建引擎 —— 这时说的「生效几个词」是旧清单。</summary>
    public bool HotwordsStale
    {
        get => _hotwordsStale;
        private set
        {
            if (SetProperty(ref _hotwordsStale, value)) OnPropertyChanged(nameof(HotwordHintLine));
        }
    }

    /// <summary>比对版本戳。进通用页和每次刷新状态时调一下，够及时也够便宜。</summary>
    private void RefreshHotwordStale()
    {
        try
        {
            long stamp = HotwordStamper();
            if (_hotwordStampAtLoad is not { } baseline)
            {
                _hotwordStampAtLoad = stamp;
                return;
            }
            if (stamp == baseline) return;
            // 上一次的操作结果已经过时，先让位给「清单改过了」这条提示。
            HotwordHint = string.Empty;
            HotwordsStale = true;
        }
        catch
        {
            // 读不到时间戳就当没变化，不要把界面搅出个假警报。
        }
    }

    /// <summary>重建成功之后把基准戳挪到当前版本，提示随之收起。</summary>
    private void AcceptHotwordStamp()
    {
        try
        {
            _hotwordStampAtLoad = HotwordStamper();
        }
        catch
        {
            return;
        }
        HotwordsStale = false;
    }

    /// <summary>清单文件的完整路径，显示在界面上，用户要知道该往哪个文件里写。</summary>
    public string HotwordFilePath => HotwordService.UserFilePath;

    private string _hotwordHint = string.Empty;

    /// <summary>点完按钮的结果；为空时界面不显示这一行。</summary>
    public string HotwordHint
    {
        get => _hotwordHint;
        private set
        {
            if (SetProperty(ref _hotwordHint, value)) OnPropertyChanged(nameof(HotwordHintLine));
        }
    }

    /// <summary>
    /// 热词卡按钮行左侧的提示（单行省略，不改变卡片高度）：
    /// 重建中优先，其次是本次操作结果，最后才是「清单改过了」。
    /// </summary>
    public string HotwordHintLine
    {
        get
        {
            if (IsReloadingHotwords) return "正在重建识别引擎，大约三秒…";
            if (!string.IsNullOrEmpty(HotwordHint)) return HotwordHint;
            return HotwordsStale ? "清单文件改过了，点「重新加载」才生效。" : string.Empty;
        }
    }

    private bool _isReloadingHotwords;

    public bool IsReloadingHotwords
    {
        get => _isReloadingHotwords;
        private set
        {
            if (SetProperty(ref _isReloadingHotwords, value)) OnPropertyChanged(nameof(HotwordHintLine));
        }
    }

    [RelayCommand]
    private void EditHotwords()
    {
        HotwordHint = HotwordEditor() ? string.Empty : "打不开清单文件，详情看日志。";
        OnPropertyChanged(nameof(HotwordSummary));
    }

    [RelayCommand]
    private async Task ReloadHotwords()
    {
        if (IsReloadingHotwords) return;
        IsReloadingHotwords = true;
        HotwordHint = "正在重建识别引擎，大约三秒…";
        try
        {
            var result = await HotwordReloader();
            HotwordHint = result.Message;
            // 只有真换成功了才把基准戳挪过来，否则那句「清单改过了」还该留着。
            if (result.Ok) AcceptHotwordStamp();
        }
        finally
        {
            IsReloadingHotwords = false;
            OnPropertyChanged(nameof(HotwordSummary));
        }
    }

    private bool _minimizeToTrayOnClose;

    public bool MinimizeToTrayOnClose
    {
        get => _minimizeToTrayOnClose;
        set
        {
            if (SetProperty(ref _minimizeToTrayOnClose, value))
            {
                _config.Update(cfg => cfg.MinimizeToTrayOnClose = value);
                PreferencesChanged?.Invoke();
            }
        }
    }

    private bool _verboseProtocolLogging;

    public bool VerboseProtocolLogging
    {
        get => _verboseProtocolLogging;
        set
        {
            if (SetProperty(ref _verboseProtocolLogging, value))
            {
                AppLogger.QuietProtocolLogs = !value;
                _config.Update(cfg => cfg.VerboseProtocolLogging = value);
                PreferencesChanged?.Invoke();
            }
        }
    }

    private bool _hideAllActionFeedback;
    public bool HideAllActionFeedback
    {
        get => _hideAllActionFeedback;
        set
        {
            if (SetProperty(ref _hideAllActionFeedback, value))
            {
                OnPropertyChanged(nameof(IsSuccessActionFeedbackToggleEnabled));
                OnPropertyChanged(nameof(ShowActionFeedback));
                OnPropertyChanged(nameof(ShowSuccessActionFeedback));
                _config.Update(cfg => cfg.HideAllActionFeedback = value);
                PreferencesChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// 识别出文字后要不要自动按回车。
    ///
    /// 这个开关原先只出现在设置向导里，通用页重构时丢了 —— 而启动流程里
    /// 又把它写死成「总是回车」，等于用户根本没有地方关掉。
    /// 现在它回到通用页，并且真正读写配置。
    /// </summary>
    private bool _sendEnterAfterInsert;
    public bool SendEnterAfterInsert
    {
        get => _sendEnterAfterInsert;
        set
        {
            if (SetProperty(ref _sendEnterAfterInsert, value))
            {
                _config.Update(cfg => cfg.VoiceInput.SendEnterAfterInsert = value);
                OnPropertyChanged(nameof(VoiceInputSummary));
                PreferencesChanged?.Invoke();
            }
        }
    }

    private bool _hideSuccessActionFeedback;
    public bool HideSuccessActionFeedback
    {
        get => _hideSuccessActionFeedback;
        set
        {
            if (SetProperty(ref _hideSuccessActionFeedback, value))
            {
                OnPropertyChanged(nameof(ShowSuccessActionFeedback));
                _config.Update(cfg => cfg.HideSuccessActionFeedback = value);
                PreferencesChanged?.Invoke();
            }
        }
    }

    public bool IsSuccessActionFeedbackToggleEnabled => ShowActionFeedback;

    /// <summary>
    /// 界面上的正面表述：「动作完成后弹出提示」。
    /// 底层配置存的是两个「隐藏」标志，直接绑上去会出现「勾上等于关掉」的反直觉，
    /// 所以对外只暴露这两条正向属性，反向映射收在这里。
    /// </summary>
    public bool ShowActionFeedback
    {
        get => !HideAllActionFeedback;
        set
        {
            if (!value) HideAllActionFeedback = true;
            else HideAllActionFeedback = false;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowSuccessActionFeedback));
            OnPropertyChanged(nameof(IsSuccessActionFeedbackToggleEnabled));
        }
    }

    /// <summary>「成功时也提示」——只在总开关打开时可改。</summary>
    public bool ShowSuccessActionFeedback
    {
        get => !HideSuccessActionFeedback;
        set
        {
            HideSuccessActionFeedback = !value;
            OnPropertyChanged();
        }
    }

    private EnvironmentViewModel? _permissionDetails;

    internal void ObservePermissionDetails(EnvironmentViewModel details)
    {
        _permissionDetails = details;
        details.PropertyChanged += OnPermissionDetailsChanged;
        NotifyPermissionsSummaryChanged();
    }

    private void OnPermissionDetailsChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(EnvironmentViewModel.IsEtwReady) or nameof(EnvironmentViewModel.IsEtwStreamSilent)
            or nameof(EnvironmentViewModel.IsBthPortRegistryConfigured)
            or nameof(EnvironmentViewModel.BthPortRestartPending))
            NotifyPermissionsSummaryChanged();
    }

    private void NotifyPermissionsSummaryChanged()
    {
        OnPropertyChanged(nameof(PermissionsReady));
        OnPropertyChanged(nameof(PermissionsStatusText));
        OnPropertyChanged(nameof(PermissionsStatusBrush));
        OnPropertyChanged(nameof(PermissionsBadgeBackground));
        OnPropertyChanged(nameof(PermissionsBorderBrush));
        OnPropertyChanged(nameof(PermissionsSummary));
    }

    private bool EtwNeedsAttention => _permissionDetails is { IsEtwReady: false };
    private bool RegistryNeedsAttention => _permissionDetails is { IsBthPortRegistryConfigured: false } or { BthPortRestartPending: true };

    public bool PermissionsReady => !EtwNeedsAttention && !RegistryNeedsAttention;
    public string PermissionsStatusText => PermissionsReady ? "已就绪" : "待处理";
    public string PermissionsStatusBrush => PermissionsReady ? "#44FF88" : "#FFAA33";
    public string PermissionsBadgeBackground => PermissionsReady ? "#1C3827" : "#332200";
    public string PermissionsBorderBrush => PermissionsReady ? "#2D6A42" : "#664400";
    public string PermissionsSummary
    {
        get
        {
            if (PermissionsReady) return "按键捕获与系统设置均正常";

            List<string> pending = [];
            if (EtwNeedsAttention) pending.Add(_permissionDetails?.IsEtwStreamSilent == true ? "未收到按键信号" : "按键捕获未就绪");
            if (RegistryNeedsAttention) pending.Add(_permissionDetails?.IsBthPortRegistryConfigured == true ? "需重启蓝牙生效" : "系统设置项未开启");
            return string.Join("；", pending);
        }
    }

    public bool RemoteReady => _bt.IsConnected;
    public string RemoteStatusText => RemoteReady ? "已连接" : "未连接";
    public string RemoteStatusBrush => RemoteReady ? "#44FF88" : "#FFAA33";
    public string RemoteBadgeBackground => RemoteReady ? "#1C3827" : "#332200";
    public string RemoteBorderBrush => RemoteReady ? "#2D6A42" : "#664400";
    public string RemoteSummary
    {
        get
        {
            if (!_bt.IsConnected) return "未连接遥控器";
            int count = _bt.ConnectedDeviceAddresses.Count;
            if (count > 1) return $"已连接 {count} 台遥控器";
            return string.IsNullOrEmpty(_bt.ConnectedDeviceName) ? "已连接" : $"已连接 {_bt.ConnectedDeviceName}";
        }
    }

    /// <summary>
    /// 本地识别引擎是否已注入。由主视图模型在启用语音输入时设置。
    ///
    /// 必须是通知属性：赋值后要主动通知界面刷新，
    /// 否则通用页会一直停在「未加载」，而引擎其实早已就绪。
    /// </summary>
    private bool _speechModelReady;

    public bool SpeechModelReady
    {
        get => _speechModelReady;
        set
        {
            if (_speechModelReady == value) return;
            _speechModelReady = value;
            NotifyVoiceInputChanged();
        }
    }

    /// <summary>
    /// 通知界面「本地语音输入」这一组状态已变化。
    /// </summary>
    public void NotifyVoiceInputChanged()
    {
        OnPropertyChanged(nameof(VoiceInputReady));
        OnPropertyChanged(nameof(VoiceInputStatusText));
        OnPropertyChanged(nameof(VoiceInputStatusBrush));
        OnPropertyChanged(nameof(VoiceInputBadgeBackground));
        OnPropertyChanged(nameof(VoiceInputBorderBrush));
        OnPropertyChanged(nameof(VoiceInputSummary));
    }

    // 这一组原本叫 Integration*（原「输入法集成」页的状态），
    // 页面删除后语义已变成「本地语音输入是否就绪」，改名避免再被误解。
    public bool VoiceInputReady => SpeechModelReady;
    public string VoiceInputStatusText => VoiceInputReady ? "已就绪" : "未加载";
    public string VoiceInputStatusBrush => VoiceInputReady ? "#44FF88" : "#FFAA33";
    public string VoiceInputBadgeBackground => VoiceInputReady ? "#1C3827" : "#332200";
    public string VoiceInputBorderBrush => VoiceInputReady ? "#2D6A42" : "#664400";
    public string VoiceInputSummary
    {
        get
        {
            if (!SpeechModelReady) return "识别模型未加载";
            var voice = _config.Current.VoiceInput;
            string mode = voice.TriggerMode == VoiceTriggerMode.HoldToTalk ? "按住说话" : "按一下开始";
            string send = voice.SendEnterAfterInsert ? "自动回车" : "仅上屏";
            return $"本机识别 · {mode} · {send}";
        }
    }

    public GeneralViewModel(ConfigService config, IBluetoothManager bt, Action<WizardMode> openWizard, Action<string> navigate)
    {
        _config = config;
        _bt = bt;
        _openWizard = openWizard;
        _navigate = navigate;

        _minimizeToTrayOnClose = _config.Current.MinimizeToTrayOnClose;
        _launchAtStartup = _config.Current.LaunchAtStartup;
        _silentStartup = _config.Current.SilentStartup;
        _hideAllActionFeedback = _config.Current.HideAllActionFeedback;
        _verboseProtocolLogging = _config.Current.VerboseProtocolLogging;
        _hideSuccessActionFeedback = _config.Current.HideSuccessActionFeedback;
        _sendEnterAfterInsert = _config.Current.VoiceInput.SendEnterAfterInsert;

        _connectionChangedHandler = (_, _, _) =>
        {
            if (System.Windows.Application.Current?.Dispatcher != null)
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(RefreshState));
            }
            else
            {
                RefreshState();
            }
        };
        _bt.ConnectionStatusChanged += _connectionChangedHandler;
    }

    public GeneralViewModel(ConfigService config, IBluetoothManager bt, Action openOnboarding, Action<string> navigate)
        : this(config, bt, mode => openOnboarding(), navigate)
    {
    }

    public event Action? PreferencesChanged;

    public IReadOnlyList<int> VoiceAutoStopOptions => AppConfig.VoiceAutoStopOptions;

    public int VoiceAutoStopMinutes
    {
        get => _config.Current.VoiceAutoStopMinutes;
        set
        {
            if (!AppConfig.VoiceAutoStopOptions.Contains(value) || value == VoiceAutoStopMinutes) return;
            _config.Update(cfg => cfg.VoiceAutoStopMinutes = value);
            OnPropertyChanged();
        }
    }

    public void RefreshState()
    {
        SyncFromConfig();
        // 热词文件可能刚被脚本改过：顺手比一下版本戳，界面上的提醒才跟得上。
        RefreshHotwordStale();
        OnPropertyChanged(nameof(VoiceAutoStopMinutes));

        if (_permissionDetails is { } details) details.RefreshStatus();
        else RefreshAudioStatus();

        NotifyPermissionsSummaryChanged();

        OnPropertyChanged(nameof(RemoteReady));
        OnPropertyChanged(nameof(RemoteStatusText));
        OnPropertyChanged(nameof(RemoteStatusBrush));
        OnPropertyChanged(nameof(RemoteBadgeBackground));
        OnPropertyChanged(nameof(RemoteBorderBrush));
        OnPropertyChanged(nameof(RemoteSummary));

        OnPropertyChanged(nameof(VoiceInputReady));
        OnPropertyChanged(nameof(VoiceInputStatusText));
        OnPropertyChanged(nameof(VoiceInputStatusBrush));
        OnPropertyChanged(nameof(VoiceInputBadgeBackground));
        OnPropertyChanged(nameof(VoiceInputBorderBrush));
        OnPropertyChanged(nameof(VoiceInputSummary));
        OnPropertyChanged(nameof(HotwordSummary));
    }

    private void RefreshAudioStatus()
    {
        // 本地识别不依赖任何外部音频驱动，无需刷新。
    }

    internal void SyncFromConfig()
    {
        _verboseProtocolLogging = _config.Current.VerboseProtocolLogging;
        OnPropertyChanged(nameof(VerboseProtocolLogging));
        SetProperty(ref _minimizeToTrayOnClose, _config.Current.MinimizeToTrayOnClose, nameof(MinimizeToTrayOnClose));
        SetProperty(ref _silentStartup, _config.Current.SilentStartup, nameof(SilentStartup));
        SetProperty(ref _sendEnterAfterInsert, _config.Current.VoiceInput.SendEnterAfterInsert, nameof(SendEnterAfterInsert));
        if (SetProperty(ref _hideAllActionFeedback, _config.Current.HideAllActionFeedback, nameof(HideAllActionFeedback)))
        {
            OnPropertyChanged(nameof(IsSuccessActionFeedbackToggleEnabled));
            OnPropertyChanged(nameof(ShowActionFeedback));
            OnPropertyChanged(nameof(ShowSuccessActionFeedback));
        }
        SetProperty(ref _hideSuccessActionFeedback, _config.Current.HideSuccessActionFeedback, nameof(HideSuccessActionFeedback));
        OnPropertyChanged(nameof(ShowSuccessActionFeedback));
    }

    public void Dispose()
    {
        if (_permissionDetails is { } details)
        {
            details.PropertyChanged -= OnPermissionDetailsChanged;
        }

        _bt.ConnectionStatusChanged -= _connectionChangedHandler;
    }

    [RelayCommand]
    public void RerunWizard() => _openWizard(WizardMode.Full);

    [RelayCommand]
    public void GoToPermissions() => _navigate("Permissions");

    [RelayCommand]
    public void GoToDevices() => _navigate("Devices");
}


/// <summary>对外公开的仓库入口。首页与问题反馈都先让用户在这三个里选。</summary>
internal sealed record RepositoryLink(string Id, string Label, string Hint, string HomeUrl)
{
    public string IssuesUrl => HomeUrl.TrimEnd('/') + "/issues";
}

public partial class AboutViewModel : ObservableObject
{
    // 对外发布的唯一入口。写死在这里，别处不要重复拼字符串。
    internal const string ProjectHomeUrl = "https://github.com/dimonwei/remote-buddy-windows";
    internal const string IssueTrackerUrl = ProjectHomeUrl + "/issues";

    /// <summary>三个平台的仓库地址，顺序按界面上展示的顺序固定。</summary>
    internal static readonly IReadOnlyList<RepositoryLink> Repositories =
    [
        new("gitee", "Gitee", "国内访问快，下载首选", "https://gitee.com/dimonwei/remote-buddy-windows"),
        new("github", "GitHub", "海外主仓库，功能与反馈最全", ProjectHomeUrl),
        new("gitcode", "GitCode", "国内代码镜像", "https://gitcode.com/DIMONVIC/remote-buddy-windows"),
    ];

    private readonly ConfigService? _config;
    private readonly Func<WindowsDiagnosticSnapshot>? _diagnosticSnapshotProvider;
    private readonly Action<string> _clipboardWriter;
    private readonly Action? _openNewRemoteProbe;
    private readonly Action<string> _openUrl;

    /// <summary>检测更新的动作。测试里换成假的，不真的连网。</summary>
    private readonly Func<string, CancellationToken, Task<UpdateCheckResult>> _updateChecker;

    /// <summary>下载安装包的动作。测试里换成假的，不真的写盘。</summary>
    private readonly Func<string, string, IProgress<int>?, CancellationToken, Task<long>> _downloadUpdateFile;

    /// <summary>下载完后拉起安装程序。默认会安排本程序退出，测试里换成只记录路径。</summary>
    private readonly Action<string> _launchInstaller;

    /// <summary>取发行版附带的校验清单文本（SHA256SUMS.txt）。测试里换成假的。</summary>
    private readonly Func<string, CancellationToken, Task<string>> _downloadChecksums;

    /// <summary>算下载好的安装包的实际 SHA-256。测试里换成假的。</summary>
    private readonly Func<string, CancellationToken, Task<string>> _hashUpdateFile;

    /// <summary>选仓库的弹窗。参数是标题与是不是提问题，返回选中的地址（取消为 null）。</summary>
    private readonly Func<string, bool, string?> _chooseRepository;

    /// <summary>地址去掉协议头再显示，界面上少几个字符。</summary>
    public string ProjectHomeDisplay => ProjectHomeUrl["https://".Length..];

    private bool _diagnosticLoggingEnabled;
    public bool DiagnosticLoggingEnabled
    {
        get => _diagnosticLoggingEnabled;
        set
        {
            if (SetProperty(ref _diagnosticLoggingEnabled, value))
            {
                AppLogger.SetEnabled(value);
                _config?.Update(cfg => cfg.DiagnosticLoggingEnabled = value);
                PreferencesChanged?.Invoke();
            }
        }
    }

    [ObservableProperty]
    private string _appVersion;

    [ObservableProperty]
    private string _architecture = Environment.Is64BitProcess ? "x64 (64位)" : "x86 (32位)";

    [ObservableProperty]
    private string _logDirectoryPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiagnosticCopyStatus))]
    private string _diagnosticCopyStatus = string.Empty;

    [ObservableProperty]
    private string _diagnosticCopyStatusColor = "#44FF88";

    public bool HasDiagnosticCopyStatus => !string.IsNullOrEmpty(DiagnosticCopyStatus);

    /// <summary>检测更新的结果一句话。点了才有内容，之前是这行的说明。</summary>
    [ObservableProperty]
    private string _updateStatus = "点一下检查有没有新版本";

    /// <summary>正在连仓库。按钮跟着变灰，免得连点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    private bool _isCheckingUpdate;

    public bool CanCheckUpdate => !IsCheckingUpdate && !IsDownloadingUpdate;

    /// <summary>有新版本才显示下载按钮。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownloadUpdate))]
    private bool _updateAvailable;

    /// <summary>正在下安装包。按钮跟着变灰，免得连点。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadUpdate))]
    [NotifyPropertyChangedFor(nameof(DownloadButtonText))]
    private bool _isDownloadingUpdate;

    /// <summary>安装包下载进度，0 到 100。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadButtonText))]
    private int _downloadProgress;

    public bool CanDownloadUpdate => UpdateAvailable && !IsDownloadingUpdate;

    public string DownloadButtonText => IsDownloadingUpdate ? $"正在下载 {DownloadProgress}%" : "下载新版本";

    private string? _updateDownloadUrl;
    private string? _updateDownloadName;
    private long? _updateDownloadBytes;
    private string? _updateChecksumsUrl;
    private string? _updateReleasePage;

    public AboutViewModel() : this(null)
    {
    }

    public AboutViewModel(ConfigService? config)
        : this(config, null, null)
    {
    }

    internal AboutViewModel(
        ConfigService? config,
        Func<WindowsDiagnosticSnapshot>? diagnosticSnapshotProvider = null,
        Action<string>? clipboardWriter = null,
        Action? openNewRemoteProbe = null,
        Action<string>? openUrl = null,
        Func<string, CancellationToken, Task<UpdateCheckResult>>? updateChecker = null,
        Func<string, string, IProgress<int>?, CancellationToken, Task<long>>? downloadUpdateFile = null,
        Action<string>? launchInstaller = null,
        Func<string, bool, string?>? chooseRepository = null,
        Func<string, CancellationToken, Task<string>>? downloadChecksums = null,
        Func<string, CancellationToken, Task<string>>? hashUpdateFile = null)
    {
        _config = config;
        _openUrl = openUrl ?? OpenUrlInShell;
        _updateChecker = updateChecker ?? UpdateChecker.CheckAsync;
        _downloadUpdateFile = downloadUpdateFile ?? UpdateInstaller.DownloadAsync;
        _launchInstaller = launchInstaller ?? UpdateInstaller.LaunchAndExit;
        _downloadChecksums = downloadChecksums ?? UpdateChecksum.DownloadManifestAsync;
        _hashUpdateFile = hashUpdateFile ?? ((path, ct) => UpdateChecksum.ComputeFileHashAsync(path, ct));
        _chooseRepository = chooseRepository ?? ChooseRepositoryInDialog;
        _diagnosticSnapshotProvider = diagnosticSnapshotProvider;
        _clipboardWriter = clipboardWriter ?? WriteTextToClipboard;
        _openNewRemoteProbe = openNewRemoteProbe;
        _diagnosticLoggingEnabled = _config?.Current.DiagnosticLoggingEnabled ?? AppLogger.IsEnabled;
        LogDirectoryPath = AppLogger.LogDirectory;
        AppVersion = ResolveAppVersion();
    }

    public event Action? PreferencesChanged;

    internal void SyncFromConfig()
    {
        if (_config != null)
        {
            SetProperty(ref _diagnosticLoggingEnabled, _config.Current.DiagnosticLoggingEnabled, nameof(DiagnosticLoggingEnabled));
        }
    }

    internal static string ResolveAppVersion()
    {
        var infoVer = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrEmpty(infoVer))
        {
            return "v" + infoVer.Split('+')[0];
        }

        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        return ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.0.0";
    }

    [RelayCommand]
    public void OpenLogFolder()
    {
        if (!AppLogger.OpenLogFolder() && System.Windows.Application.Current != null)
        {
            System.Windows.MessageBox.Show(
                "还没记录过日志，所以没有日志文件。\n想记录的话，先勾上「记录运行日志」。",
                "没有日志文件",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
    }

    [RelayCommand]
    public void OpenProjectHome() => OpenChosenRepository("打开仓库", issueTracker: false);

    [RelayCommand]
    public void OpenIssueTracker() => OpenChosenRepository("提个问题", issueTracker: true);

    /// <summary>先弹窗让用户挑一个仓库，再交给浏览器打开；取消就什么都不做。</summary>
    private void OpenChosenRepository(string title, bool issueTracker)
    {
        string? url = _chooseRepository(title, issueTracker);
        if (!string.IsNullOrEmpty(url))
        {
            _openUrl(url);
        }
    }

    /// <summary>
    /// 弹出仓库选择小窗。关掉或出错都不打开任何链接。
    /// </summary>
    private static string? ChooseRepositoryInDialog(string title, bool issueTracker)
    {
        try
        {
            var dialog = new Views.RepositoryChoiceWindow(title, issueTracker)
            {
                Owner = System.Windows.Application.Current?.MainWindow is System.Windows.Window owner ? owner : null,
            };
            return dialog.ShowDialog() == true ? dialog.SelectedUrl : null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"打开仓库选择窗口失败：{ex.Message}", "AboutViewModel");
            return null;
        }
    }

    /// <summary>
    /// 三家镜像并发问，最快的那个说话。慢的只记日志，不挡路。
    /// </summary>
    [RelayCommand]
    private Task CheckUpdateAsync() => CheckUpdateCoreAsync(silent: false);

    /// <summary>
    /// 启动后后台悄悄问一次：发现新版本就把「关于」上的提示点亮，
    /// 连不上或出错就当作没问过，不占用界面上的提示文字，也不弹窗。
    /// </summary>
    internal Task CheckUpdateSilentlyAsync() => CheckUpdateCoreAsync(silent: true);

    private async Task CheckUpdateCoreAsync(bool silent)
    {
        if (IsCheckingUpdate || IsDownloadingUpdate) return;

        IsCheckingUpdate = true;
        if (!silent) UpdateStatus = "正在连三家仓库…";
        try
        {
            UpdateCheckResult result = await _updateChecker(AppVersion, CancellationToken.None).ConfigureAwait(true);

            string probes = string.Join("；", result.Probes.Select(p => p.Ok
                ? $"{p.Source.Label}={p.ElapsedMs}ms tag={p.Tag}"
                : $"{p.Source.Label}=失败({p.Error})"));
            AppLogger.Info($"检查更新：{probes}｜取版本={result.VersionSourceLabel}｜" +
                           $"最新={result.LatestVersion ?? "未知"}｜当前={result.CurrentVersion}" +
                           (silent ? "｜来源=启动后台检查" : string.Empty), "AboutViewModel");

            if (result.FailureMessage != null)
            {
                if (silent) return;
                UpdateAvailable = false;
                UpdateStatus = result.FailureMessage;
                return;
            }

            _updateDownloadUrl = result.DownloadUrl;
            _updateDownloadName = result.DownloadName;
            _updateDownloadBytes = result.DownloadBytes;
            _updateChecksumsUrl = result.DownloadChecksumsUrl;
            _updateReleasePage = result.Probes
                .Where(p => p.Ok)
                .OrderBy(p => p.ElapsedMs)
                .Select(p => p.ReleasePage)
                .FirstOrDefault(page => !string.IsNullOrEmpty(page));
            UpdateAvailable = result.HasUpdate;

            // 下载也走最快的那个有安装包的镜像，和版本号一样是「谁快听谁的」。
            string fastestDownload = result.DownloadSourceLabel ?? result.VersionSourceLabel ?? "仓库";
            UpdateStatus = result.HasUpdate
                ? $"有新版本 {result.LatestVersion}，将从 {fastestDownload} 下载"
                : $"已是最新 · {result.VersionSourceLabel} {result.VersionLatencyMs} 毫秒";
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"检查更新出错：{ex.Message}", "AboutViewModel");
            if (silent) return;
            UpdateAvailable = false;
            UpdateStatus = $"检查更新失败：{ex.Message}";
        }
        finally
        {
            IsCheckingUpdate = false;
        }
    }

    /// <summary>
    /// 有安装包就在程序里直接下，下完拉起安装；没有安装包直链或只有绿色版时退回浏览器。
    /// </summary>
    [RelayCommand]
    private async Task DownloadUpdateAsync()
    {
        if (IsDownloadingUpdate || IsCheckingUpdate) return;

        string? url = _updateDownloadUrl;
        if (string.IsNullOrEmpty(url))
        {
            // 没有安装包直链时退到发行版页面，别的镜像只放源码。
            _openUrl(_updateReleasePage ?? ProjectHomeUrl);
            return;
        }

        if (!IsSetupInstaller(url, _updateDownloadName))
        {
            // 绿色压缩包没有安装器可唤起，交给浏览器下载。
            _openUrl(url);
            return;
        }

        string fileName = ResolveDownloadFileName(url, _updateDownloadName);
        string targetPath = Path.Combine(UpdateInstaller.DownloadDirectory, fileName);
        IsDownloadingUpdate = true;
        DownloadProgress = 0;
        UpdateStatus = "正在下载新版本…";
        try
        {
            var progress = new Progress<int>(percent => DownloadProgress = Math.Clamp(percent, 0, 100));
            long bytes = await _downloadUpdateFile(url, targetPath, progress, CancellationToken.None).ConfigureAwait(true);

            if (_updateDownloadBytes is > 0 && bytes != _updateDownloadBytes.Value)
            {
                throw new IOException($"安装包大小不对：应为 {_updateDownloadBytes.Value} 字节，实际 {bytes} 字节");
            }

            UpdateStatus = "正在核对安装包完整性…";
            string? integrityError = await VerifyInstallerAsync(fileName, targetPath).ConfigureAwait(true);
            if (integrityError is not null)
            {
                UpdateStatus = integrityError;
                AppLogger.Warn($"安装包完整性校验未通过：{integrityError}", "AboutViewModel");
                return;
            }

            AppLogger.Info($"新版本安装包已下载：{fileName}（{bytes} 字节），准备启动安装", "AboutViewModel");
            UpdateStatus = "下载完成，正在启动安装…";
            try
            {
                _launchInstaller(targetPath);
            }
            catch (Exception ex)
            {
                UpdateStatus = $"下载好了，但启动安装程序失败：{ex.Message}";
                AppLogger.Warn($"启动安装程序失败：{ex.Message}", "AboutViewModel");
            }
        }
        catch (Exception ex)
        {
            UpdateStatus = $"下载失败：{ex.Message}";
            AppLogger.Warn($"下载新版本失败：{ex.Message}", "AboutViewModel");
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    /// <summary>
    /// 启动安装程序前核对下载好的安装包：先取发行版附带的校验清单，
    /// 找到同名文件那一行的期望哈希，再算实际文件哈希比对。
    /// 返回 null 表示核对通过；否则返回给用户看的中文原因（不启动安装）。
    /// </summary>
    private async Task<string?> VerifyInstallerAsync(string fileName, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(_updateChecksumsUrl))
            return "发行版没有提供校验清单，已停止启动安装。请到发行页手动下载并核对哈希。";

        string manifest;
        try
        {
            manifest = await _downloadChecksums(_updateChecksumsUrl, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            return $"下载校验清单失败，已停止启动安装：{ex.Message}";
        }

        string? expected = UpdateChecksum.FindExpectedHash(manifest, fileName);
        if (expected is null)
            return "校验清单里没有这个安装包的哈希，已停止启动安装。";

        string actual;
        try
        {
            actual = await _hashUpdateFile(targetPath, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            return $"读取安装包核对哈希失败，已停止启动安装：{ex.Message}";
        }

        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) return null;

        try
        {
            if (File.Exists(targetPath)) File.Delete(targetPath);
        }
        catch
        {
            // 清理路径：删不掉也不再启动这个文件，下次下载同名会覆盖。
        }
        return "安装包校验不通过（SHA-256 与发行版清单不一致），已停止启动安装。请重新下载。";
    }

    /// <summary>是不是带安装器的安装包；只有它下载完能直接唤起安装。</summary>
    internal static bool IsSetupInstaller(string url, string? fileName) =>
        ResolveDownloadFileName(url, fileName).EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 从发行版附件名或下载地址里取文件名：去掉路径部分，并且只允许
    /// 字母、数字、点、下划线、连字符；出现其他字符（引号、&amp;、|、分号、空格等）
    /// 或取不到名字时退回固定默认名，防止文件名带出命令参数边界或写到别的目录。
    /// </summary>
    internal static string ResolveDownloadFileName(string url, string? fileName)
    {
        string? raw = fileName;
        if (string.IsNullOrWhiteSpace(raw) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            raw = Uri.UnescapeDataString(uri.AbsolutePath);
        }

        string name = string.IsNullOrWhiteSpace(raw) ? string.Empty : Path.GetFileName(raw.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || !IsAllowedDownloadFileName(name))
            return "RemoteBuddy-setup.exe";
        return name;
    }

    /// <summary>下载文件名只放行字母、数字、点、下划线、连字符（与现有发布命名兼容）。</summary>
    internal static bool IsAllowedDownloadFileName(string name)
    {
        foreach (char c in name)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '-'))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 交给桌面 Explorer 打开，浏览器就不会继承本程序的管理员令牌。
    /// 拿不到桌面 Shell 时退回直接启动。
    /// </summary>
    private static void OpenUrlInShell(string url)
    {
        try
        {
            ExplorerShellLauncher.Open(url);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"通过 Explorer 打开链接失败，改为直接启动：{ex.Message}", "AboutViewModel");
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
    }

    [RelayCommand]
    public void CopyDiagnosticSummary()
    {
        try
        {
            var snapshot = _diagnosticSnapshotProvider?.Invoke() ?? CreateFallbackDiagnosticSnapshot();
            string payload = snapshot.BuildClipboardText();
            _clipboardWriter(payload);
            AppLogger.Info(snapshot.BuildAuditLog(), "AboutViewModel");
            DiagnosticCopyStatusColor = "#44FF88";
            DiagnosticCopyStatus = "已复制，可以直接粘贴出来。";
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to copy diagnostic summary to clipboard: {ex.Message}", "AboutViewModel");
            DiagnosticCopyStatusColor = "#FF6666";
            DiagnosticCopyStatus = $"复制诊断信息失败：{ex.Message}";
        }
    }

    private WindowsDiagnosticSnapshot CreateFallbackDiagnosticSnapshot()
    {
        string logPath = AppLogger.CurrentLogFilePath;
        bool logExists = System.IO.File.Exists(logPath);
        long? logSize = logExists ? new System.IO.FileInfo(logPath).Length : null;
        return new WindowsDiagnosticSnapshot(
            AppVersion: AppVersion,
            OsVersion: Environment.OSVersion.VersionString,
            Architecture: Architecture,
            IsAdministrator: BluetoothAdapterHelper.IsAdministrator(),
            RemoteConnected: false,
            ConnectedRemoteCount: 0,
            RemoteModel: "none",
            SpeechModelStatus: "未加载",
            EtwCaptureStatus: "unknown",
            RuntimeLogEnabled: DiagnosticLoggingEnabled,
            RuntimeLogAvailable: logExists,
            RuntimeLogPath: logPath,
            RuntimeLogSizeBytes: logSize);
    }

    private static void WriteTextToClipboard(string text)
    {
        Exception? lastError = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                System.Windows.Clipboard.SetDataObject(text, true);
                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
                Thread.Sleep(20);
            }
        }
        throw lastError ?? new InvalidOperationException("无法访问系统剪贴板");
    }

    [RelayCommand]
    public void OpenNewRemoteProbe() => _openNewRemoteProbe?.Invoke();
}

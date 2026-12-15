// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;
using RemoteBuddy.App.ViewModels;
using RemoteBuddy.App.Views.Pages;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.App.Views;

public partial class MainWindow : Window
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint WM_NULL = 0x0000;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 101;
    private const int WM_INPUT = 0x00FF;
    private const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int PBT_APMSUSPEND = 0x0004;
    private const int PBT_APMRESUMESUSPEND = 0x0007;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int GIDC_ARRIVAL = 1;
    private const int GIDC_REMOVAL = 2;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private NOTIFYICONDATA _trayData;
    private System.Drawing.Icon? _trayIcon;
    private System.Drawing.Icon? _recordingTrayIcon;
    private bool _trayIconCreated = false;
    private uint _wmTaskbarCreated = 0;
    private HwndSource? _hwndSource;
    public bool IsExplicitExit { get; set; } = false;

    private GeneralPage? _generalPage;
    private EnvironmentPage? _environmentPage;
    private DevicesPage? _devicesPage;
    private MappingPage? _mappingPage;

    /// <summary>按实际滚动量微调窗口高度时还剩几次机会，防止来回补成死循环。</summary>
    private int _fitCorrectionsLeft;
    private (double Extent, double Viewport, bool Scrolls)? _lastFitVerdict;

    /// <summary>页面尺寸变化后延迟重算高度用的定时器，避免一次改动触发十几次布局。</summary>
    private DispatcherTimer? _sizingTimer;

    /// <summary>侧栏列宽，与 XAML 里的 ColumnDefinition 一致。</summary>
    private const double SidebarWidth = 240;

    /// <summary>内容区左右边距，与 ContentHost 的 Margin 一致。</summary>
    private const double ContentHorizontalMargin = 26;
    private CommonPhrasesPage? _commonPhrasesPage;
    private AboutPage? _aboutPage;
    private CommonPhraseOverlayWindow? _commonPhraseOverlayWindow;
    private ActionFeedbackWindow? _actionFeedbackWindow;

    private bool _isSystemShutdown = false;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Activated += OnWindowActivatedChanged;
        Deactivated += OnWindowActivatedChanged;
        IsVisibleChanged += OnWindowVisibilityChanged;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        if (Application.Current != null)
        {
            Application.Current.SessionEnding += OnSessionEnding;
        }
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        _isSystemShutdown = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (DataContext is MainViewModel vm)
        {
            vm.RequestToggleCommonPhraseOverlay += OnRequestToggleCommonPhraseOverlay;
            vm.RequestCloseCommonPhraseOverlay += OnRequestCloseCommonPhraseOverlay;
            vm.RequestActivateMainWindow += RestoreWindow;
            vm.RegisterRawInput(hwnd);
            vm.PropertyChanged += OnTrayStateChanged;
            vm.ActionFeedbackCenter.PresentationChanged += OnActionFeedbackPresentationChanged;
        }
        ActionFeedback.Reported += OnStaticActionFeedbackReported;
        _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        InitializeTrayIcon(hwnd);
    }

    private void InitializeTrayIcon(IntPtr hwnd)
    {
        if (_trayIconCreated) return;
        try
        {
            if (_trayIcon == null)
            {
                var resource = Application.GetResourceStream(new Uri("/Resources/app.ico", UriKind.Relative));
                if (resource == null) return;
                using (resource.Stream)
                {
                    _trayIcon = new System.Drawing.Icon(resource.Stream, 32, 32);
                }
            }
            _trayData = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = hwnd,
                uID = 1001,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = (uint)WM_TRAYICON
            };
            SetTrayVoiceState();
            _trayIconCreated = Shell_NotifyIcon(NIM_ADD, ref _trayData);
        }
        catch (Exception ex)
        {
            // 托盘图标没建起来：主窗口还能用，但最小化到托盘后用户会找不到入口。
            // 至少要留一行，别让「托盘没了」变成无从排查的静默失败。
            AppLogger.Warn($"托盘图标创建失败：{ex.Message}", nameof(MainWindow));
            _trayIconCreated = false;
        }
    }

    private void OnTrayStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.IsVoiceActive) || !_trayIconCreated) return;
        SetTrayVoiceState();
        Shell_NotifyIcon(NIM_MODIFY, ref _trayData);
    }

    private void SetTrayVoiceState()
    {
        if (_trayIcon == null) return;
        bool recording = DataContext is MainViewModel { IsVoiceActive: true };
        if (recording && _recordingTrayIcon == null)
        {
            try
            {
                using var bitmap = _trayIcon.ToBitmap();
                using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                {
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    graphics.FillEllipse(System.Drawing.Brushes.White, bitmap.Width - 13, bitmap.Height - 13, 13, 13);
                    graphics.FillEllipse(System.Drawing.Brushes.Crimson, bitmap.Width - 11, bitmap.Height - 11, 9, 9);
                }
                nint icon = bitmap.GetHicon();
                try
                {
                    using var wrapper = System.Drawing.Icon.FromHandle(icon);
                    _recordingTrayIcon = (System.Drawing.Icon)wrapper.Clone();
                }
                finally { DestroyIcon(icon); }
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not draw the tray recording indicator: {ex.Message}", nameof(MainWindow));
            }
        }
        var visibleIcon = recording ? _recordingTrayIcon ?? _trayIcon : _trayIcon;
        _trayData.hIcon = visibleIcon.Handle;
        _trayData.szTip = recording ? "遥控搭子 · 正在听遥控器说话" : "遥控搭子";
    }

    private void OnStaticActionFeedbackReported(ActionFeedbackEvent evt)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ActionFeedbackCenter.Record(evt);
        }
    }

    private void OnActionFeedbackPresentationChanged(ActionFeedbackPresentation? presentation)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnActionFeedbackPresentationChanged(presentation));
            return;
        }
        if (_hwndSource == null || Dispatcher.HasShutdownStarted) return;

        try
        {
            if (presentation == null)
            {
                _actionFeedbackWindow?.Close();
                _actionFeedbackWindow = null;
                return;
            }

            if (_actionFeedbackWindow == null)
            {
                var center = (DataContext as MainViewModel)?.ActionFeedbackCenter;
                var window = new ActionFeedbackWindow(
                    onDismiss: () => center?.Dismiss(),
                    onRecoveryAction: () => center?.TriggerRecoveryAction(),
                    onHoverChanged: hovering => center?.SetHovering(hovering));
                window.Closed += (_, _) => _actionFeedbackWindow = null;
                _actionFeedbackWindow = window;
            }
            _actionFeedbackWindow.ShowPresentation(presentation);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Could not update action feedback window: {ex.Message}", nameof(MainWindow));
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SETTINGCHANGE && Application.Current is App app)
            app.OnSystemColorModeChanged();

        if (msg == 0x0011 /* WM_QUERYENDSESSION */)
        {
            _isSystemShutdown = true;
            handled = true;
            return (IntPtr)1; // Allow OS shutdown
        }
        if (msg == 0x0016 /* WM_ENDSESSION */)
        {
            if (wParam != IntPtr.Zero)
            {
                _isSystemShutdown = true;
                IsExplicitExit = true;
                Close();
                Application.Current?.Shutdown();
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (_wmTaskbarCreated != 0 && (uint)msg == _wmTaskbarCreated)
        {
            _trayIconCreated = false;
            InitializeTrayIcon(hwnd);
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_INPUT && DataContext is MainViewModel vm)
        {
            vm.ProcessRawInput(lParam);
        }
        else if (msg == WM_INPUT_DEVICE_CHANGE && DataContext is MainViewModel vmDevice)
        {
            int change = wParam.ToInt32();
            if (change == GIDC_ARRIVAL)
            {
                vmDevice.HandleDeviceArrival(lParam);
            }
            else if (change == GIDC_REMOVAL)
            {
                vmDevice.HandleDeviceRemoval(lParam);
            }
            handled = true;
            return IntPtr.Zero;
        }
        else if (msg == WM_POWERBROADCAST && DataContext is MainViewModel vmPower)
        {
            int powerEvent = wParam.ToInt32();
            if (powerEvent == PBT_APMSUSPEND)
                vmPower.CancelPendingAppFocus();
            if (powerEvent == PBT_APMRESUMEAUTOMATIC || powerEvent == PBT_APMRESUMESUSPEND)
            {
                vmPower.HandleSystemResume();
            }
        }
        else if (msg == WM_TRAYICON)
        {
            int eventId = lParam.ToInt32();
            if (eventId == WM_LBUTTONUP || eventId == WM_LBUTTONDBLCLK)
            {
                RestoreWindow();
                handled = true;
            }
            else if (eventId == WM_RBUTTONUP)
            {
                ShowTrayContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void RestoreWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
    }

    private void ShowTrayContextMenu()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var pt)) return;

        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            const uint cmdShow = 1;
            const uint cmdExit = 2;
            AppendMenuW(menu, MF_STRING, (UIntPtr)cmdShow, "显示主界面");
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, (UIntPtr)cmdExit, "退出");

            SetForegroundWindow(hwnd);
            int cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, pt.X, pt.Y, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd == (int)cmdShow)
            {
                RestoreWindow();
            }
            else if (cmd == (int)cmdExit)
            {
                IsExplicitExit = true;
                Close();
                Application.Current?.Shutdown();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;

        if (!IsExplicitExit && !_isSystemShutdown && vm.GeneralVm.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        vm.CommonPhraseInserterForTest.RestorePendingClipboard();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Activated -= OnWindowActivatedChanged;
        Deactivated -= OnWindowActivatedChanged;
        IsVisibleChanged -= OnWindowVisibilityChanged;
        ActionFeedback.Reported -= OnStaticActionFeedbackReported;
        if (DataContext is MainViewModel feedbackVm)
        {
            feedbackVm.ActionFeedbackCenter.PresentationChanged -= OnActionFeedbackPresentationChanged;
        }
        _actionFeedbackWindow?.Close();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        if (Application.Current != null)
        {
            Application.Current.SessionEnding -= OnSessionEnding;
        }

        if (DataContext is MainViewModel vm)
        {
            vm.MappingVm.CurrentMappings.CollectionChanged -= OnMappingCollectionChanged;
            if (_generalPage != null) _generalPage.SizeChanged -= OnSizingPageSizeChanged;
            if (_mappingPage != null) _mappingPage.SizeChanged -= OnSizingPageSizeChanged;
            _sizingTimer?.Stop();
            _sizingTimer = null;
            vm.IsMainWindowActive = false;
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm.PropertyChanged -= OnTrayStateChanged;
            vm.RequestToggleCommonPhraseOverlay -= OnRequestToggleCommonPhraseOverlay;
            vm.RequestCloseCommonPhraseOverlay -= OnRequestCloseCommonPhraseOverlay;
            vm.RequestActivateMainWindow -= RestoreWindow;
        }
        OnRequestCloseCommonPhraseOverlay();

        if (_trayIconCreated)
        {
            Shell_NotifyIcon(NIM_DELETE, ref _trayData);
            _trayIconCreated = false;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
        _recordingTrayIcon?.Dispose();
        _recordingTrayIcon = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            _generalPage = new GeneralPage { DataContext = vm.GeneralVm };
            _environmentPage = new EnvironmentPage { DataContext = vm.EnvironmentVm };
            _devicesPage = new DevicesPage { DataContext = vm.DevicesVm };
            _mappingPage = new MappingPage { DataContext = vm.MappingVm };
            _commonPhrasesPage = new CommonPhrasesPage { DataContext = vm.CommonPhrasesVm };
            _aboutPage = new AboutPage { DataContext = vm.AboutVm };

            vm.PropertyChanged += OnViewModelPropertyChanged;
            SwitchPage(vm.ActivePageName);
            UpdateWindowActiveState();

            // 按键映射页的卡片数量会变：连上遥控器、换掉遥控器都会重排。
            // 窗口高度是照着它的内容定的，所以这里跟着重新量一次。
            vm.MappingVm.CurrentMappings.CollectionChanged += OnMappingCollectionChanged;

            // 页面里出现提示文字（热词重载结果、启动登记失败）会让页面变高，
            // 这类变化没有对应的属性可以监听，直接在尺寸变化上来一刀最省事。
            if (_generalPage != null) _generalPage.SizeChanged += OnSizingPageSizeChanged;
            if (_mappingPage != null) _mappingPage.SizeChanged += OnSizingPageSizeChanged;

            // 首帧前就把高度定下来。Loaded 时布局还没跑过、ActualWidth 是 0，
            // 所以先同步排一次版（UpdateLayout），再量——全程在首帧渲染之前，
            // 用户看不到 760 被拉高到 1006 那一下。
            FitWindowToMappingContent(recenter: true);
        }
    }

    private void OnMappingCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 集合变动时页面这一帧还没排完，等布局收尾再量才准。
        Dispatcher.BeginInvoke(new Action(() => FitWindowToMappingContent()), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 把窗口钉成「内容最长的那页全部展开」那么高。
    ///
    /// 用户要求宽度固定、不许鼠标拉伸，高度以按键映射页为准；通用页也是定长表单，
    /// 所以两页各量一次取高的那个，谁都不出滚动条。设备、常用语那种不定长的列表页
    /// 不参与 —— 它们本来就该滚。
    ///
    /// 收敛方式是「量 → 改 → 再排一次版 → 再量」，最多三轮。改完高度后顶部那些
    /// 提示条可能才出现（它们也要吃高度），所以必须重排后复量一次，不能只算一遍。
    /// 三轮都在首帧渲染前同步完成，用户看不到中间尺寸。
    ///
    /// 全程用的都是布局系统自己算出来的数字（内容区宽度、页面自然高度），
    /// 不拆常数 —— 差 28 像素就是靠这个发现的。
    /// </summary>
    private void FitWindowToMappingContent(bool recenter = false)
    {
        if (_mappingPage is null) return;

        string source = string.Empty;
        double applied = Height;
        bool changed = false;

        for (int pass = 0; pass < 3; pass++)
        {
            UpdateLayout();

            double width = ContentWidth;
            if (width <= 0) return;

            double mappingHeight = MeasurePageHeight(_mappingPage, width);
            double generalHeight = MeasurePageHeight(_generalPage, width);

            double pageHeight = Math.Max(mappingHeight, generalHeight);
            if (pageHeight <= 0) return;

            // 页面以外吃掉的高度（标题栏、边距、顶部提示条）问布局要，不自己拆常数。
            double overhead = ChromeOverhead;
            source = $"{pageHeight:0} + 其余占位 {overhead:0}";
            double target = WindowSizing.FitHeight(pageHeight + overhead, SystemParameters.WorkArea.Height);

            if (Math.Abs(target - Height) <= 0.5) break;

            MinHeight = target;
            MaxHeight = target;
            Height = target;
            applied = target;
            changed = true;
        }

        if (changed)
        {
            AppLogger.Info($"窗口高度定为 {applied:0}（{source}）", nameof(MainWindow));
        }

        if (recenter)
        {
            // 高度变了但左上角没动，窗口会往下长出屏幕一截，重新居中一次。
            var workArea = SystemParameters.WorkArea;
            Left = workArea.Left + (workArea.Width - Width) / 2;
            Top = workArea.Top + (workArea.Height - Height) / 2;
        }

        _fitCorrectionsLeft = 2;
        Dispatcher.BeginInvoke(new Action(VerifyMappingFit), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 内容区宽度。布局跑过就用实测值；还没跑过就按窗口宽度推算 ——
    /// 窗口宽度、侧栏列宽、内容区边距全是常量，推出来的和实测一样。
    /// </summary>
    private double ContentWidth => ContentHost.ActualWidth > 0
        ? ContentHost.ActualWidth
        : Width - SidebarWidth - ContentHorizontalMargin * 2;

    /// <summary>窗口高度里不属于页面的那一块：标题栏、上下边距、顶部提示条。</summary>
    private double ChromeOverhead => PageContentContainer.ActualHeight > 0
        ? Height - PageContentContainer.ActualHeight
        : ContentHost.Margin.Top + ContentHost.Margin.Bottom;

    private void OnSizingPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 只有高度变化才需要重算；宽度是固定的，横向变化只可能是滚动条引起的抖动。
        if (Math.Abs(e.NewSize.Height - e.PreviousSize.Height) < 0.5) return;
        ScheduleFit();
    }

    private void ScheduleFit()
    {
        if (_sizingTimer is null)
        {
            _sizingTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _sizingTimer.Tick += (_, _) =>
            {
                _sizingTimer?.Stop();
                FitWindowToMappingContent();
            };
        }
        _sizingTimer.Stop();
        _sizingTimer.Start();
    }

    /// <summary>量一页的自然高度；量不出来就当 0，让另一页说话。</summary>
    private double MeasurePageHeight(FrameworkElement? page, double width)
    {
        if (page is null) return 0;
        try
        {
            double height = PageSizing.MeasureNaturalHeight(page, width);
            return double.IsNaN(height) || height <= 0 ? 0 : height;
        }
        catch (Exception ex)
        {
            AppLogger.Error("量页面高度失败", ex, nameof(MainWindow));
            return 0;
        }
    }

    private void ApplyWindowHeight(double target, string source)
    {
        if (Math.Abs(target - Height) <= 0.5) return;

        MinHeight = target;
        MaxHeight = target;
        Height = target;
        AppLogger.Info($"窗口高度定为 {target:0}（{source}）", nameof(MainWindow));

        // 等这一帧排完再用滚动区的真实数字核对一次。
        Dispatcher.BeginInvoke(new Action(VerifyMappingFit), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 核对窗口够不够高：内容总高比可视高多出来的部分，就是还藏着的那些。
    /// 补两次还差就不管了 —— 那种情况多半是屏幕本身就放不下，再补只会顶出屏幕。
    /// 只核对参与定高的那两页；列表页本来就该滚，不归这里管。
    /// </summary>
    private void VerifyMappingFit()
    {
        FrameworkElement? page = SizingPage((DataContext as MainViewModel)?.ActivePageName);
        if (page is null) return;

        var (extent, viewport) = PageSizing.DescribeScroll(page);
        // 页面不在前台时滚动区还没排过，两个数都是 0，没什么可核对的。
        if (extent <= 0 || viewport <= 0) return;

        double shortfall = extent - viewport;
        if (shortfall > 1 && _fitCorrectionsLeft > 0)
        {
            _fitCorrectionsLeft--;
            AppLogger.Info($"映射页还差 {shortfall:0} 像素才全显示，按差值补高", nameof(MainWindow));
            double target = WindowSizing.FitHeight(Height + shortfall, SystemParameters.WorkArea.Height);
            ApplyWindowHeight(target, $"内容 {extent:0} - 可视 {viewport:0} 的差额");
            return;
        }

        string verdict = shortfall > 1 ? "仍要滚动（屏幕放不下这么高）" : "无需滚动";
        // 一次页面切换会排进来十几条核对请求，数字完全一样。
        // 结论没变化就不重复打，日志里只留真正变了的那一次。
        var signature = (Math.Round(extent), Math.Round(viewport), shortfall > 1);
        if (_lastFitVerdict != signature)
        {
            _lastFitVerdict = signature;
            AppLogger.Info($"窗口高度核对：内容 {extent:0}，可视 {viewport:0}，{verdict}", nameof(MainWindow));
        }
        UpdateScrollHint();
    }

    /// <summary>
    /// 页面真的滚起来时给一句提示。只对参与定高的两页生效 —— 列表页本来就该滚，
    /// 在那种页面上常驻一句提示属于噪音。
    /// </summary>
    private void UpdateScrollHint()
    {
        bool show = false;
        if (SizingPage((DataContext as MainViewModel)?.ActivePageName) is { } page)
        {
            var (extent, viewport) = PageSizing.DescribeScroll(page);
            show = extent > 0 && viewport > 0 && extent - viewport > 1;
        }
        ScrollHintChip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRequestToggleCommonPhraseOverlay(Core.Models.RemoteModelType? model, Core.Config.CommonPhraseStore store)
    {
        if (DataContext is not MainViewModel vm) return;
        long request = Interlocked.Increment(ref _commonPhraseOverlayRequest);
        void ShowOverlay()
        {
            if (request != Volatile.Read(ref _commonPhraseOverlayRequest) || DataContext != vm) return;
            nint targetHwnd = vm.CommonPhraseTargetWindowHandle;
            if (targetHwnd == 0) return;
            if (_commonPhraseOverlayWindow == null)
            {
                _commonPhraseOverlayWindow = new CommonPhraseOverlayWindow(
                    model,
                    store,
                    targetHwnd,
                    button => vm.InsertCommonPhrase(button),
                    () => vm.CloseCommonPhraseOverlay());
            }
            else
            {
                _commonPhraseOverlayWindow.BindContent(model, store, targetHwnd);
            }
            _commonPhraseOverlayWindow.Show();
        }

        if (Dispatcher.CheckAccess()) ShowOverlay();
        else Dispatcher.BeginInvoke(ShowOverlay);
    }

    private long _commonPhraseOverlayRequest;

    private void OnRequestCloseCommonPhraseOverlay()
    {
        long request = Interlocked.Increment(ref _commonPhraseOverlayRequest);
        void CloseOverlay()
        {
            if (request != Volatile.Read(ref _commonPhraseOverlayRequest)) return;
            var window = _commonPhraseOverlayWindow;
            _commonPhraseOverlayWindow = null;
            window?.Close();
        }

        if (Dispatcher.CheckAccess()) CloseOverlay();
        else Dispatcher.BeginInvoke(CloseOverlay);
    }

    private void OnWindowActivatedChanged(object? sender, EventArgs e)
    {
        UpdateWindowActiveState();
    }

    private void OnWindowVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateWindowActiveState();
    }

    private void UpdateWindowActiveState()
    {
        if (DataContext is MainViewModel vm)
        {
            vm.IsMainWindowActive = IsVisible && IsActive;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActivePageName) && sender is MainViewModel vm)
        {
            SwitchPage(vm.ActivePageName);

            // 切进参与定高的页面时再量一次：这时候页面才真正挂到可视树上，
            // 滚动区的「内容高 / 可视高」才有真值，也就才能核对出窗口够不够高。
            if (SizingPage(vm.ActivePageName) is not null)
            {
                Dispatcher.BeginInvoke(new Action(() => FitWindowToMappingContent()), DispatcherPriority.Loaded);
            }
        }
    }

    /// <summary>参与窗口定高的页面：只有这两页是定长表单，列表页本来就该滚。</summary>
    private FrameworkElement? SizingPage(string? pageName) => pageName switch
    {
        "General" => _generalPage,
        "Mapping" => _mappingPage,
        _ => null
    };

    private void SwitchPage(string pageName)
    {
        PageContentContainer.Content = pageName switch
        {
            "General" => _generalPage,
            "Permissions" or "Environment" => _environmentPage,
            "Devices" or "Connection" => _devicesPage,
            "Mapping" => _mappingPage,
            "CommonPhrases" => _commonPhrasesPage,
            "About" => _aboutPage,
            _ => _generalPage
        };

        // 新页面这一帧还没排完，等布局收尾再看它要不要滚。
        Dispatcher.BeginInvoke(new Action(UpdateScrollHint), DispatcherPriority.Loaded);
    }
}

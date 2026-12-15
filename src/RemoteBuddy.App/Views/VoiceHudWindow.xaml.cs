// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.App.Views;

/// <summary>
/// 语音输入提示浮层。
///
/// 按下语音键时在屏幕底部弹出，显示麦克风图标、实时音频波形与已说的秒数，
/// 让用户确认「程序确实在听」而不是面对一片沉默。
///
/// 三条硬性约束，违反任何一条都会让上屏功能失效：
/// 1. 绝不抢焦点（无激活 + 工具窗口 + 不参与命中测试）——
///    一旦抢走焦点，识别结果就会被打进这个浮层而不是用户正在打的字。
/// 2. 鼠标穿透，点击不会落到它身上。
/// 3. 所有更新走界面线程，且不阻塞。
///
/// 显示原则只有一条：能用画面表达的，就不写字。
/// 波形在动 = 正在听；波形压平 = 说完了；秒数收起换上一句话 = 出了问题。
/// 所以整个会话过程中只有「出问题」这一刻会出现文字，其余时间一个多余的字都没有。
/// </summary>
public partial class VoiceHudWindow : Window
{
    private const int BarCount = 12;

    // ── 波形几何 ──
    // 细线风格：2px 宽、零圆角、间距 8px。原来 4px 带 2px 圆角，看起来偏「柱子」，
    // 现在是一排干净的线段，像示波器上的采样。
    private const double BarWidth = 2;
    private const double BarPitch = 8;
    private const double WaveHeight = 26;
    private const double WaveMinHeight = 2;

    // ── 状态色：全部走主题资源键，明暗切换自动跟着变 ──
    // 波形恒定用电子绿（用户明确要求），状态变化只改图标与文字的颜色。
    private const string WaveBrushKey = "AudioWaveBrush";
    private const string WorkingBrushKey = "WarningTextBrush";
    private const string SuccessBrushKey = "SuccessTextBrush";
    private const string DangerBrushKey = "DangerTextBrush";

    private readonly Rectangle[] _bars = new Rectangle[BarCount];
    private readonly float[] _levels = new float[BarCount];
    private readonly DispatcherTimer _tick = new();
    private readonly Stopwatch _clock = new();

    private double _smoothedLevel;

    /// <summary>
    /// 会话代次。每开始一次新会话就加一。
    ///
    /// 存在的理由：收起浮层是「延迟执行」的。用户连着说两句时，
    /// 上一句的收起倒计时还没走完，下一句就开始了——若不校验代次，
    /// 上一句的收起任务会把正在显示的新浮层关掉，
    /// 表现就是「按住说话时浮层莫名消失」，而识别照常完成。
    /// </summary>
    private int _sessionGeneration;

    public VoiceHudWindow()
    {
        InitializeComponent();

        // 波形柱：预先建好，之后只改高度，避免每次重建对象。
        // 用 SetResourceReference 而不是直接赋刷子 —— 换主题时颜色会就地跟着变。
        for (int i = 0; i < BarCount; i++)
        {
            var bar = new Rectangle
            {
                Width = BarWidth,
                RadiusX = 0,
                RadiusY = 0
            };
            bar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, WaveBrushKey);
            _bars[i] = bar;
            WaveCanvas.Children.Add(bar);
        }

        FlattenBars();

        _tick.Interval = TimeSpan.FromMilliseconds(50);
        _tick.Tick += OnTick;

        // 浮层宽度随内容变 —— 问题提示一出来就会变宽。
        // 宽度一变，先前按旧宽度算的居中位置就偏了：左边缘不动、右边多出一截。
        // 尺寸变化后重新摆一次，视觉上才是始终居中。
        SizeChanged += OnHudSizeChanged;
    }

    private void OnHudSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!IsVisible) return;

        // 推迟到布局落定之后再摆位：此刻 SizeToContent 可能还没把新尺寸
        // 交给窗口句柄，现在读到的 GetWindowRect 还是旧的。
        Dispatcher.BeginInvoke(new Action(PositionBottomCenter), DispatcherPriority.Loaded);
    }

    /// <summary>开始一次语音会话：清空波形、复位计时并弹出浮层。</summary>
    public void BeginSession()
    {
        // 先推进代次：让上一轮遗留的延迟收起任务立刻失效。
        _sessionGeneration++;

        Array.Clear(_levels);
        _smoothedLevel = 0;
        _clock.Restart();

        SetGlyph(IconKind.Microphone, WaveBrushKey);

        // 问题说明一律清掉：新一轮开始，上一轮说过的话不该留着。
        NoteText.Text = string.Empty;
        NoteText.Visibility = Visibility.Collapsed;
        // 上一轮出问题时藏起来的波形，这一轮要重新露出来。
        WaveCanvas.Visibility = Visibility.Visible;
        DurationText.Visibility = Visibility.Visible;
        DurationText.Text = "0.0 秒";

        FlattenBars();

        if (!IsVisible)
        {
            Show();
            UpdateLayout();
            PositionBottomCenter();
        }

        _tick.Start();
    }

    /// <summary>喂入实时音量，驱动波形跳动。</summary>
    public void PushLevel(float level)
    {
        if (!IsVisible) return;

        // 音量范围很窄，做个放大并限幅，否则柱子几乎不动。
        double amplified = Math.Clamp(level * 6.0, 0, 1);
        _smoothedLevel = _smoothedLevel * 0.55 + amplified * 0.45;
    }

    /// <summary>
    /// 松手进入识别阶段。
    ///
    /// 这里刻意不写「正在识别」四个字：用户明确要求这一段保持安静。
    /// 波形压平 + 秒数停住，本身就是「说完了、正在处理」的视觉信号，
    /// 再补一句话只是把卡片撑大、让人多读一个字。
    /// </summary>
    public void BeginRecognizing()
    {
        if (!IsVisible) return;

        SetGlyph(IconKind.Clock, WorkingBrushKey);

        _tick.Stop();
        FlattenBars();
    }

    /// <summary>
    /// 识别结束。只有「出了问题」才说话，成功时一个字都不写。
    ///
    /// 已上屏 → 绿色对勾，秒数留着，随即收起；
    /// 识别出来但没打进去 → 文字自动留在剪贴板，一句话告诉用户去粘贴；
    /// 引擎崩了 → 说明是程序自己的毛病、已经在重启，别让用户以为是自己没说清；
    /// 误触（不到 0.1 秒）→ 什么都不说，安静收起；
    /// 其余才报「没听清」。
    /// 绝不在失败时报成功，也绝不把程序故障说成用户的口齿问题。
    /// </summary>
    public void EndSession(VoiceInputResult result)
    {
        // 计时器无论浮层是否可见都要停：否则「浮层已被收起」时会留下空转的定时器。
        _tick.Stop();
        if (!IsVisible) return;

        // 记住本轮代次，延迟收起时据此判断「还是不是这一轮」。
        int generation = _sessionGeneration;

        if (result.IsInserted)
        {
            SetGlyph(IconKind.Check, SuccessBrushKey);

            // 成功不写任何文字，秒数照常显示到收起为止 ——
            // 用户要的是「说完就没」，多一行「打出来了」只是噪音。
            _ = DismissAfterAsync(TimeSpan.FromMilliseconds(400), generation);
            return;
        }

        // 不到 0.1 秒的误触：多半是手滑蹭到语音键。既不是没听清，也没什么可重说的，
        // 弹一句「没听清」只会让人怀疑自己刚才是不是说话了。
        if (!result.HasText && result.EmptyReason == SpeechEmptyReason.TooShort)
        {
            _ = DismissAfterAsync(TimeSpan.FromMilliseconds(200), generation);
            return;
        }

        // 出问题：波形和秒数一起收起，整张卡只留一个图标 + 一句话。
        HideWaveAndDuration();
        NoteText.Visibility = Visibility.Visible;
        NoteText.SetResourceReference(TextBlock.ForegroundProperty, DangerBrushKey);

        if (result.HasText)
        {
            // 文字不能跟着浮层一起消失；图标用「复制」，指向下一步要做的事。
            CopyToClipboard(result.Text);
            SetGlyph(IconKind.Copy, DangerBrushKey);
            NoteText.Text = "没打进去，文字已复制到剪贴板";
            _ = DismissAfterAsync(TimeSpan.FromMilliseconds(3200), generation);
            return;
        }

        // 引擎自己崩了：这是程序的问题，不是耳朵或嘴的问题。说清「在重启」，
        // 用户才会等着下一次，而不是对着一句话反复重说。
        if (result.IsRecognizerFailure)
        {
            SetGlyph(IconKind.Refresh, WorkingBrushKey);
            NoteText.Text = "识别引擎出错，正在自动重启";
            _ = DismissAfterAsync(TimeSpan.FromMilliseconds(2400), generation);
            return;
        }

        // 没听清用「麦克风划掉」：这一句说的是「声音没进来」，图标比感叹号贴切得多。
        SetGlyph(IconKind.Mute, DangerBrushKey);
        NoteText.Text = "没听清，再说一次";
        _ = DismissAfterAsync(TimeSpan.FromMilliseconds(2400), generation);
    }

    /// <summary>收起波形与秒数。只在出问题时调用。</summary>
    private void HideWaveAndDuration()
    {
        WaveCanvas.Visibility = Visibility.Collapsed;
        DurationText.Visibility = Visibility.Collapsed;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNoActivateStyle();
    }

    protected override void OnClosed(EventArgs e)
    {
        _tick.Stop();
        _tick.Tick -= OnTick;
        base.OnClosed(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        // 波形左移一格，最右边塞入当前音量，形成滚动效果。
        Array.Copy(_levels, 1, _levels, 0, BarCount - 1);
        _levels[BarCount - 1] = (float)_smoothedLevel;

        const double maxHeight = WaveHeight;
        const double minHeight = WaveMinHeight;
        for (int i = 0; i < BarCount; i++)
        {
            double height = minHeight + _levels[i] * (maxHeight - minHeight);
            var bar = _bars[i];
            bar.Height = height;
            Canvas.SetTop(bar, (maxHeight - height) / 2);
            Canvas.SetLeft(bar, i * BarPitch);
        }

        _smoothedLevel *= 0.8;
        DurationText.Text = $"{_clock.Elapsed.TotalSeconds:F1} 秒";
    }

    /// <summary>把波形压成一条平线：代表「声音已经结束」，不再需要文字说明。</summary>
    private void FlattenBars()
    {
        Array.Clear(_levels);
        double top = (WaveHeight - WaveMinHeight) / 2;
        for (int i = 0; i < BarCount; i++)
        {
            _bars[i].Height = WaveMinHeight;
            Canvas.SetTop(_bars[i], top);
            Canvas.SetLeft(_bars[i], i * BarPitch);
        }
    }

    /// <summary>
    /// 换状态图标并把颜色指到主题资源键。
    ///
    /// 不直接赋 new SolidColorBrush：那样颜色就定死了，用户切到浅色主题时
    /// 浮层还是深色底上的那套亮色，压在浅银灰上根本看不清。
    /// SetResourceReference 让颜色跟着资源走，换主题就地变色。
    /// </summary>
    private void SetGlyph(IconKind kind, string resourceKey)
    {
        MicGlyph.Kind = kind;
        MicGlyph.SetResourceReference(
            RemoteBuddy.App.Resources.Icon.ForegroundProperty, resourceKey);
    }

    /// <summary>
    /// 把识别出来的文字放进剪贴板，让用户在浮层收起后还能粘贴出来。
    /// 任何异常都只记日志：剪贴板是别的进程共享的资源，被占用时打不开是常态。
    /// </summary>
    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        try
        {
            Clipboard.SetText(text);
            AppLogger.Info($"语音结果已复制到剪贴板，共 {text.Length} 字", "VoiceHud");
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"语音结果复制到剪贴板失败：{ex.Message}", "VoiceHud");
        }
    }

    private async Task DismissAfterAsync(TimeSpan delay, int generation)
    {
        try
        {
            await Task.Delay(delay).ConfigureAwait(true);

            // 等待期间若已开启新会话（代次变了），说明用户连着说下一句，
            // 这次收起属于上一轮，必须作废 —— 否则会把正在显示的新浮层关掉。
            if (generation != _sessionGeneration) return;

            if (IsVisible) Hide();
        }
        catch
        {
            // 浮层收起失败不影响主流程。
        }
    }

    private void ApplyNoActivateStyle()
    {
        nint window = new WindowInteropHelper(this).Handle;
        if (window == 0) return;

        const int extendedStyle = -20;
        const int noActivate = 0x08000000;
        const int toolWindow = 0x00000080;
        const int transparent = 0x00000020;

        int style = GetWindowLongW(window, extendedStyle) | noActivate | toolWindow | transparent;
        SetWindowLongW(window, extendedStyle, style);
    }

    /// <summary>
    /// 把浮层摆到工作区底部中央。
    ///
    /// 放底部是有意的：语音输入的上屏目标通常在画面中部或下部（聊天框、输入框），
    /// 浮层贴在下面就不会压住用户正在看的那个输入位置；顶部那条位置还容易和
    /// 各种应用的标题栏、标签页撞在一起。
    ///
    /// 用工作区（已扣掉任务栏）而不是整个屏幕来计算，任务栏在底部时也不会被盖住。
    /// </summary>
    private void PositionBottomCenter()
    {
        nint window = new WindowInteropHelper(this).Handle;
        if (window == 0) return;

        const uint nearestMonitor = 2;
        const uint keepSizeOrderAndFocus = 0x0001 | 0x0004 | 0x0010;
        const int bottomGap = 80;

        nint monitor = MonitorFromWindow(window, nearestMonitor);
        var info = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
        if (!GetMonitorInfoW(monitor, ref info) || !GetWindowRect(window, out var bounds)) return;

        var work = info.WorkArea;
        // 窗口比卡片多了 26 的外边距（留给投影），左右对称，所以按窗口宽居中，
        // 卡片本身也就居中了。
        int width = bounds.Right - bounds.Left;
        int height = bounds.Bottom - bounds.Top;
        int x = work.Left + Math.Max(0, (work.Right - work.Left - width) / 2);
        int y = Math.Max(work.Top, work.Bottom - height - bottomGap);
        SetWindowPos(window, 0, x, y, 0, 0, keepSizeOrderAndFocus);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInformation
    {
        public int Size;
        public NativeRect MonitorArea, WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint window, int index, int value);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInformation information);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rectangle);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}

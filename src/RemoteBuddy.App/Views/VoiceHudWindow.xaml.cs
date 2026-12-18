// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;

namespace RemoteBuddy.App.Views;

/// <summary>
/// 语音输入提示浮层。
///
/// 按下语音键时在屏幕底部弹出，显示麦克风图标、实时音频波形与已说的秒数，
/// 让用户确认「程序确实在听」而不是面对一片沉默。
///
/// 四条硬性约束，违反任何一条都会让上屏功能失效或误导用户：
/// 1. 绝不抢焦点（无激活 + 工具窗口 + 不参与命中测试）——
///    一旦抢走焦点，识别结果就会被打进这个浮层而不是用户正在打的字。
/// 2. 鼠标穿透，点击不会落到它身上。
/// 3. 所有更新走界面线程，且不阻塞。
/// 4. 只展示状态：不写剪贴板、不发按键、不显示也不记录口述原文。
///    文字去了哪里由后端结算后回报，浮层照实说。
///
/// 显示原则只有一条：能用画面表达的，就不写字。
/// 波形在动 = 正在听；波形压平 = 说完了；秒数收起换上一句话 = 出了问题。
/// 所以整个会话过程中只有「出问题」这一刻会出现文字，其余时间一个多余的字都没有。
/// </summary>
public partial class VoiceHudWindow : Window
{
    private const int BarCount = 15;

    // ── 波形几何 ──
    // 圆头细线：2.6px 宽、间距 6px。中间高两端低，说话时从中间荡开。
    private const double BarWidth = 2.6;
    private const double BarPitch = 6;
    private const double WaveHeight = 24;
    private const double WaveMinHeight = 2.6;

    // ── 胶囊几何 ──
    // 左右内边距与 XAML 里 ContentPanel 的 Margin 一致：
    // 左边 8 让玻璃珠与胶囊的圆头同心，右边 12 给秒数留一点呼吸。
    // 内容在胶囊里居中，所以宽度过渡的每一帧两边空白都是对称的。
    private const double ContentInsetLeft = 8;
    private const double ContentInsetRight = 12;
    private const double MaxCapsuleWidth = 560;

    // ── 状态色 ──
    // 浮层压在任意桌面内容之上，颜色不跟主题走：烟色玻璃上要的是亮色。
    private static readonly Color WaveColor = Color.FromRgb(0x5B, 0xE8, 0x96);
    private static readonly Color WorkingColor = Color.FromRgb(0xFF, 0xC2, 0x4D);
    private static readonly Color SuccessColor = Color.FromRgb(0x5B, 0xE8, 0x96);
    private static readonly Color DangerColor = Color.FromRgb(0xFF, 0x8A, 0x80);

    private static readonly Brush BarBrush = new LinearGradientBrush
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops =
        {
            new GradientStop(Color.FromRgb(0xA6, 0xFF, 0xCE), 0),
            new GradientStop(Color.FromRgb(0x3B, 0xE0, 0x8A), 1)
        }
    };

    private static readonly Brush BarGlowBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0xE0, 0x8A));

    // ── 动效时长 ──
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(33);
    private static readonly Duration WidthDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly Duration EnterDuration = new(TimeSpan.FromMilliseconds(260));
    private static readonly Duration FadeInDuration = new(TimeSpan.FromMilliseconds(140));
    private static readonly Duration ExitDuration = new(TimeSpan.FromMilliseconds(160));

    private readonly Rectangle[] _bars = new Rectangle[BarCount];
    private readonly Rectangle[] _glows = new Rectangle[BarCount];
    private readonly float[] _levels = new float[BarCount];
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Render);
    private readonly Stopwatch _clock = new();

    private double _smoothedLevel;
    private double _phase;

    /// <summary>是否还在聆听。松手之后波形只回落、不再跟着音量走。</summary>
    private bool _listening;

    /// <summary>
    /// 编号账本：哪一轮在展示、哪些回调已经过期。
    /// 规则都在 <see cref="VoiceHudOperationTracker"/> 里，这里只保存它的状态。
    /// </summary>
    private VoiceHudOperationTracker _tracker = VoiceHudOperationTracker.Empty;

    /// <summary>
    /// 收起凭据。浮层每换一轮展示就加一。
    ///
    /// 存在的理由：收起浮层是「延迟执行」的。用户连着说两句时，
    /// 上一句的收起倒计时还没走完，下一句就开始了——若不校验凭据，
    /// 上一句的收起任务会把正在显示的新浮层关掉，
    /// 表现就是「按住说话时浮层莫名消失」，而识别照常完成。
    /// </summary>
    private int _sessionGeneration;

    public VoiceHudWindow()
    {
        InitializeComponent();

        // 波形柱：预先建好，之后只改高度，避免每次重建对象。
        // 每根柱子背后垫一层更宽的淡色柱当柔光 —— 不开模糊效果，
        // 透明窗口是软件渲染的，带不动一排模糊。
        for (int i = 0; i < BarCount; i++)
        {
            var glow = new Rectangle
            {
                Width = BarWidth + 5,
                RadiusX = (BarWidth + 5) / 2,
                RadiusY = (BarWidth + 5) / 2,
                Fill = BarGlowBrush,
                Opacity = 0
            };
            var bar = new Rectangle
            {
                Width = BarWidth,
                RadiusX = BarWidth / 2,
                RadiusY = BarWidth / 2,
                Fill = BarBrush
            };
            _glows[i] = glow;
            _bars[i] = bar;
            WaveCanvas.Children.Add(glow);
            WaveCanvas.Children.Add(bar);
        }

        ApplyBars();
        ApplyTone(VoiceHudTone.Wave);

        _tick.Interval = TickInterval;
        _tick.Tick += OnTick;

        // 窗口尺寸是固定的，胶囊在窗口里自己伸缩；这里只是兜住切屏幕、改缩放之后的重新摆位。
        SizeChanged += OnHudSizeChanged;
    }

    private void OnHudSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!IsVisible) return;

        // 推迟到布局落定之后再摆位：此刻读到的 GetWindowRect 可能还是旧的。
        Dispatcher.BeginInvoke(new Action(PositionBottomCenter), DispatcherPriority.Loaded);
    }

    /// <summary>开始一次语音会话：清空波形、复位计时并弹出浮层。过期或迟到的开始不处理。</summary>
    public void BeginSession(long operationId)
    {
        if (_tracker.OnStarted(operationId, out var next) != VoiceHudEventVerdict.Begin) return;
        _tracker = next;

        // 先推进凭据：让上一轮遗留的延迟收起任务立刻失效。
        _sessionGeneration++;

        Array.Clear(_levels);
        _smoothedLevel = 0;
        _clock.Restart();
        _listening = true;

        ApplyTone(VoiceHudTone.Wave);
        MicGlyph.Kind = IconKind.Microphone;

        // 问题说明一律清掉：新一轮开始，上一轮说过的话不该留着。
        NoteText.Text = string.Empty;
        NoteText.Visibility = Visibility.Collapsed;
        // 上一轮出问题时藏起来的波形，这一轮要重新露出来。
        WaveCanvas.Visibility = Visibility.Visible;
        TimerPanel.Visibility = Visibility.Visible;
        DurationText.Text = "0.0";

        ApplyBars();

        ShowCapsule(animateWidth: true);

        _tick.Start();
    }

    /// <summary>喂入实时音量，驱动波形跳动。</summary>
    public void PushLevel(float level)
    {
        if (!IsVisible || !_listening) return;

        // 音量范围很窄，做个放大并限幅，否则柱子几乎不动。
        double amplified = VoiceHudWaveform.Amplify(level);
        _smoothedLevel = _smoothedLevel * 0.55 + amplified * 0.45;
    }

    /// <summary>
    /// 松手进入识别阶段。
    ///
    /// 这里刻意不写「正在识别」四个字：用户明确要求这一段保持安静。
    /// 波形压平 + 秒数停住，本身就是「说完了、正在处理」的视觉信号，
    /// 再补一句话只是把卡片撑大、让人多读一个字。
    /// </summary>
    public void BeginRecognizing(long operationId)
    {
        if (_tracker.OnRecognizing(operationId, out var next) != VoiceHudEventVerdict.Recognize) return;
        _tracker = next;
        if (!IsVisible) return;

        _listening = false;
        _smoothedLevel = 0;

        ApplyTone(VoiceHudTone.Working);
        MicGlyph.Kind = IconKind.Clock;
    }

    /// <summary>
    /// 一次语音操作的结算或中止。只有「出了问题」才说话，成功时一个字都不写。
    ///
    /// 不依赖浮层是否可见：没有开始事件的快速松手失败也要弹出来提示。
    /// 旧回调一律忽略，绝不改动当前浮层。
    /// </summary>
    public void EndSession(VoiceHudResult result)
    {
        var presentation = VoiceHudPresentation.Decide(result);
        var verdict = _tracker.OnEnded(result.OperationId, presentation.RequiresHud, out var next);

        // 先把新状态存回去再判断结论：静默结果也会推进「已见过的最大编号」并记下已结束，
        // 漏存的话，同编号的迟到失败会重新弹出来。
        _tracker = next;
        if (verdict == VoiceHudEventVerdict.Ignore) return;

        switch (verdict)
        {
            case VoiceHudEventVerdict.DismissStale:
                // 更新的操作已经结算，这一轮不可能还在进行：立刻收起，别让它挂着。
                _tick.Stop();
                _listening = false;
                _sessionGeneration++;
                if (IsVisible) Hide();
                return;

            case VoiceHudEventVerdict.SettleUnshown:
                // 浮层从没为这一轮弹出过：作废上一轮遗留的收起任务，再弹出提示。
                _sessionGeneration++;
                ShowNote(presentation);
                return;

            default:
                // 秒数从这一刻起停住；定时器只再跑几拍，把波形落成一条线就停。
                _listening = false;
                switch (presentation.Disposition)
                {
                    case VoiceHudDisposition.Success:
                        ApplyTone(presentation.Tone);
                        MicGlyph.Kind = presentation.Glyph;

                        // 成功不写任何文字，秒数照常显示到收起为止 ——
                        // 用户要的是「说完就没」，多一行「打出来了」只是噪音。
                        _ = DismissAfterAsync(presentation.DismissAfter, _sessionGeneration);
                        return;

                    case VoiceHudDisposition.Quiet:
                        _ = DismissAfterAsync(presentation.DismissAfter, _sessionGeneration);
                        return;

                    default:
                        ShowNote(presentation);
                        return;
                }
        }
    }

    /// <summary>出问题：波形和秒数一起收起，整张胶囊只留一颗玻璃珠 + 一句话。</summary>
    private void ShowNote(VoiceHudPresentation presentation)
    {
        _tick.Stop();
        _listening = false;
        HideWaveAndDuration();

        ApplyTone(presentation.Tone);
        MicGlyph.Kind = presentation.Glyph;
        NoteText.Text = presentation.Note;
        NoteText.Visibility = Visibility.Visible;

        ShowCapsule(animateWidth: true);

        _ = DismissAfterAsync(presentation.DismissAfter, _sessionGeneration);
    }

    /// <summary>收起波形与秒数。只在出问题时调用。</summary>
    private void HideWaveAndDuration()
    {
        WaveCanvas.Visibility = Visibility.Collapsed;
        TimerPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 让胶囊出现：窗口没显示就弹出并播放入场，已经显示就只把上一轮的退场动画撤掉。
    /// </summary>
    private void ShowCapsule(bool animateWidth)
    {
        if (IsVisible)
        {
            CancelExit();
            UpdateCapsuleWidth(animateWidth);
            return;
        }

        StopWidthAnimation();
        HudCard.Width = MeasureCapsuleWidth();
        HudRoot.BeginAnimation(UIElement.OpacityProperty, null);
        HudRoot.Opacity = 0;
        HudScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HudScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HudScale.ScaleX = 1;
        HudScale.ScaleY = 1;

        Show();
        UpdateLayout();
        PositionBottomCenter();
        PlayEnter();
    }

    private void PlayEnter()
    {
        HudRoot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, FadeInDuration));
        HudScale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.94, 1, EnterDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        HudScale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.94, 1, EnterDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>新一轮开始了：把上一轮还没播完的退场淡出撤掉，画面立刻回到满亮度。</summary>
    private void CancelExit()
    {
        HudRoot.BeginAnimation(UIElement.OpacityProperty, null);
        HudRoot.Opacity = 1;
        HudScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HudScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HudScale.ScaleX = 1;
        HudScale.ScaleY = 1;
    }

    /// <summary>胶囊该有多宽：内容想要多宽就多宽，封顶在窗口放得下的范围里。</summary>
    private double MeasureCapsuleWidth()
    {
        ContentPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = ContentPanel.DesiredSize.Width + ContentInsetLeft + ContentInsetRight;
        return Math.Clamp(Math.Ceiling(width), 0, MaxCapsuleWidth);
    }

    /// <summary>把胶囊宽度移到目标值；需要时用一小段缓动过渡，而不是瞬间跳变。</summary>
    private void UpdateCapsuleWidth(bool animate)
    {
        double target = MeasureCapsuleWidth();
        double from = HudCard.ActualWidth > 0 ? HudCard.ActualWidth : target;

        if (!animate || Math.Abs(from - target) < 0.5)
        {
            StopWidthAnimation();
            HudCard.Width = target;
            return;
        }

        HudCard.BeginAnimation(
            FrameworkElement.WidthProperty,
            new DoubleAnimation(from, target, WidthDuration) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void StopWidthAnimation() =>
        HudCard.BeginAnimation(FrameworkElement.WidthProperty, null);

    /// <summary>把状态色落到玻璃珠上：图标本身一颗色，珠子外一圈同色的光晕。</summary>
    private void ApplyTone(VoiceHudTone tone)
    {
        Color color = tone switch
        {
            VoiceHudTone.Working => WorkingColor,
            VoiceHudTone.Success => SuccessColor,
            VoiceHudTone.Danger => DangerColor,
            _ => WaveColor
        };

        MicGlyph.Foreground = new SolidColorBrush(color);
        ToneGlow.Fill = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x66, color.R, color.G, color.B), 0),
                new GradientStop(Color.FromArgb(0x00, color.R, color.G, color.B), 1)
            }
        };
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
        _phase += TickInterval.TotalSeconds;
        VoiceHudWaveform.Step(_levels, _smoothedLevel, _phase, _listening);
        _smoothedLevel *= 0.8;

        ApplyBars();

        // 说话时高光跟着音量微微提亮，胶囊像是被声音「点亮」了一点。
        GlassSheen.Opacity = 0.72 + 0.28 * Math.Clamp(_smoothedLevel, 0, 1);

        if (_listening)
        {
            string text = $"{_clock.Elapsed.TotalSeconds:F1}";
            bool digitsChanged = text.Length != DurationText.Text.Length;
            DurationText.Text = text;

            // 秒数多出一位（10 秒、100 秒）时胶囊跟着宽一点，免得数字顶到圆头上。
            if (digitsChanged) UpdateCapsuleWidth(animate: true);
        }
        else if (IsCalm())
        {
            // 波形已经落成一条线：没有东西要更新了，定时器停掉。
            _tick.Stop();
        }
    }

    /// <summary>把当前电平画到柱子上。柱高、位置、柔光都只在这里改。</summary>
    private void ApplyBars()
    {
        for (int i = 0; i < BarCount; i++)
        {
            double level = _levels[i];
            double height = VoiceHudWaveform.BarHeight(level, WaveHeight, WaveMinHeight);
            double top = (WaveHeight - height) / 2;
            double left = i * BarPitch;

            var bar = _bars[i];
            bar.Height = height;
            Canvas.SetTop(bar, top);
            Canvas.SetLeft(bar, left);

            var glow = _glows[i];
            glow.Height = height + 5;
            Canvas.SetTop(glow, top - 2.5);
            Canvas.SetLeft(glow, left - 2.5);
            glow.Opacity = Math.Clamp(level * 0.55, 0, 0.55);
        }
    }

    /// <summary>波形是否已经落回一条线。</summary>
    private bool IsCalm()
    {
        for (int i = 0; i < BarCount; i++)
        {
            if (_levels[i] > 0.01f) return false;
        }
        return true;
    }

    private async Task DismissAfterAsync(TimeSpan delay, int generation)
    {
        try
        {
            await Task.Delay(delay).ConfigureAwait(true);

            // 等待期间若已换了一轮展示（凭据变了），说明用户连着说下一句，
            // 这次收起属于上一轮，必须作废 —— 否则会把正在显示的新浮层关掉。
            if (generation != _sessionGeneration || !IsVisible) return;

            HudRoot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(HudRoot.Opacity, 0, ExitDuration));
            await Task.Delay(ExitDuration.TimeSpan).ConfigureAwait(true);

            // 淡出期间若又换了一轮，新一轮已经把画面拉回来了，这里就不能再关。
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
        const int bottomGap = 64;

        nint monitor = MonitorFromWindow(window, nearestMonitor);
        var info = new MonitorInformation { Size = Marshal.SizeOf<MonitorInformation>() };
        if (!GetMonitorInfoW(monitor, ref info) || !GetWindowRect(window, out var bounds)) return;

        var work = info.WorkArea;
        // 窗口比胶囊多了一圈留白（投影），胶囊在窗口里水平居中，所以按窗口宽居中，
        // 胶囊本身也就居中了。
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

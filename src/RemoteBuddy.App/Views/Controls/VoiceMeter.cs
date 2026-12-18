// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using RemoteBuddy.App.Views;

namespace RemoteBuddy.App.Views.Controls;

/// <summary>
/// 实时音量条：把一个 0..1 的电平画成一排圆头细柱。
///
/// 和听写浮层用同一套波形缓动（<see cref="VoiceHudWaveform"/>），
/// 所以主界面里看到的跳动和屏幕上浮层里的是同一种手感。
/// 定时器只在「正在听」或「柱子还没落回去」时跑，平时不占 CPU。
/// </summary>
public sealed class VoiceMeter : FrameworkElement
{
    private const double BarPitch = 6;
    private const double BarWidth = 2.6;
    private const double MinBarHeight = 2.6;
    private const int MinBarCount = 9;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(33);

    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(
        nameof(BarBrush), typeof(Brush), typeof(VoiceMeter),
        new FrameworkPropertyMetadata(Brushes.Teal, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush BarBrush
    {
        get => (Brush)GetValue(BarBrushProperty);
        set => SetValue(BarBrushProperty, value);
    }

    private readonly DispatcherTimer _tick = new(DispatcherPriority.Render);

    private float[] _levels = Array.Empty<float>();
    private double _phase;
    private double _level;

    public VoiceMeter()
    {
        // 纯展示：不吃鼠标、不抢焦点。
        IsHitTestVisible = false;
        Focusable = false;

        _tick.Interval = TickInterval;
        _tick.Tick += OnTick;

        Loaded += (_, _) => SyncTimer();
        Unloaded += (_, _) => _tick.Stop();
        IsVisibleChanged += (_, _) => SyncTimer();
    }

    public static readonly DependencyProperty LevelProperty =
        DependencyProperty.Register(
            nameof(Level),
            typeof(double),
            typeof(VoiceMeter),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender, OnInputChanged));

    public static readonly DependencyProperty ActiveProperty =
        DependencyProperty.Register(
            nameof(Active),
            typeof(bool),
            typeof(VoiceMeter),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnInputChanged));

    /// <summary>原始音量（0..1）。范围很窄，控件内部会放大。</summary>
    public double Level
    {
        get => (double)GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    /// <summary>是否正在聆听。为假时柱子落回一条线后定时器就停。</summary>
    public bool Active
    {
        get => (bool)GetValue(ActiveProperty);
        set => SetValue(ActiveProperty, value);
    }

    private static void OnInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((VoiceMeter)d).OnInputChanged();

    private void OnInputChanged()
    {
        _level = VoiceHudWaveform.Amplify(Level);
        SyncTimer();
    }

    private void SyncTimer()
    {
        bool shouldRun = IsLoaded && IsVisible && (Active || !IsCalm());
        if (shouldRun)
        {
            if (!_tick.IsEnabled) _tick.Start();
        }
        else
        {
            _tick.Stop();
        }
    }

    private bool IsCalm()
    {
        for (int i = 0; i < _levels.Length; i++)
        {
            if (_levels[i] > 0.01f) return false;
        }
        return true;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        _phase += TickInterval.TotalSeconds;
        VoiceHudWaveform.Step(_levels, _level, _phase, Active);
        InvalidateVisual();

        if (!Active && IsCalm()) _tick.Stop();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 180 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 28 : availableSize.Height;
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Math.Max(MinBarCount, (int)Math.Floor((finalSize.Width + (BarPitch - BarWidth)) / BarPitch));
        if (count != _levels.Length) _levels = new float[count];
        return base.ArrangeOverride(finalSize);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        int count = _levels.Length;
        if (count == 0) return;

        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        double total = count * BarPitch - (BarPitch - BarWidth);
        double start = Math.Max(0, (width - total) / 2);
        double maxHeight = Math.Max(MinBarHeight, height);

        for (int i = 0; i < count; i++)
        {
            double barHeight = VoiceHudWaveform.BarHeight(_levels[i], maxHeight, MinBarHeight);
            var rect = new Rect(start + i * BarPitch, (height - barHeight) / 2, BarWidth, barHeight);
            drawingContext.DrawRoundedRectangle(BarBrush, null, rect, BarWidth / 2, BarWidth / 2);
        }
    }
}

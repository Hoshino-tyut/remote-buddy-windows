// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System;

namespace RemoteBuddy.App.Views;

/// <summary>
/// 听写浮层与主界面音量条共用的波形缓动。
///
/// 只做数学：把一个电平带进一排柱子的高度里，不碰任何控件，
/// 所以「说话时中间先动、两端慢半拍」这类手感可以直接测。
/// </summary>
internal static class VoiceHudWaveform
{
    /// <summary>把原始音量放大到 0..1。音量范围很窄，不放大柱子几乎不动。</summary>
    public static double Amplify(double level)
    {
        if (double.IsNaN(level)) return 0;
        return Math.Clamp(level * 6.0, 0.0, 1.0);
    }

    /// <summary>
    /// 一次缓动步进，就地更新 <paramref name="levels"/>。
    /// </summary>
    /// <param name="levels">每根柱子当前的电平（0..1）。</param>
    /// <param name="level">这一拍的目标电平（0..1，已放大）。</param>
    /// <param name="phase">相位（秒）。驱动波纹，以及静默时的呼吸。</param>
    /// <param name="active">是否正在聆听。不再聆听时柱子只回落、不再呼吸。</param>
    public static void Step(float[] levels, double level, double phase, bool active)
    {
        int count = levels.Length;
        if (count == 0) return;

        double center = (count - 1) / 2.0;
        double reach = Math.Max(1.0, center);

        for (int i = 0; i < count; i++)
        {
            double distance = Math.Abs(i - center) / reach;
            double envelope = 1.0 - 0.5 * distance * distance;
            double ripple = 0.8 + 0.2 * Math.Sin(phase * 6.0 + i * 1.1);
            double breath = active ? 0.06 + 0.04 * Math.Sin(phase * 2.6 + i * 0.7) : 0.0;

            // 不再聆听时目标就是零：这一拍传进来的音量不该再把柱子顶起来，只让它们平滑落回一条线。
            double target = active ? Math.Clamp(level * envelope * ripple + breath, 0.0, 1.0) : 0.0;

            // 中心跟得紧、两端慢半拍：一句话听起来像从中间荡开，而不是整排一起跳。
            double rate = active ? 0.6 - 0.28 * distance : 0.42;
            levels[i] += (float)((target - levels[i]) * rate);
        }
    }

    /// <summary>柱子高度：电平 0 时是一条细线，电平 1 时到顶。</summary>
    public static double BarHeight(double level, double maxHeight, double minHeight)
    {
        double clamped = double.IsNaN(level) ? 0.0 : Math.Clamp(level, 0.0, 1.0);
        return minHeight + clamped * (maxHeight - minHeight);
    }
}

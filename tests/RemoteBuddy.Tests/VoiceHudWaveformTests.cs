// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System;
using RemoteBuddy.App.Views;
using Xunit;

namespace RemoteBuddy.Tests;

/// <summary>
/// 波形缓动的纯逻辑：说话时中间先动、两端慢半拍，松手后落回一条线。
/// 全程不创建窗口，只走 <see cref="VoiceHudWaveform"/>。
/// </summary>
public sealed class VoiceHudWaveformTests
{
    private const double Tick = 0.033;

    private static float[] Run(float[] levels, double level, bool active, int steps)
    {
        double phase = 0;
        for (int i = 0; i < steps; i++)
        {
            phase += Tick;
            VoiceHudWaveform.Step(levels, level, phase, active);
        }
        return levels;
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(-0.5, 0.0)]
    [InlineData(0.05, 0.3)]
    [InlineData(0.5, 1.0)]
    [InlineData(3.0, 1.0)]
    public void AmplifyClampsToUnitRange(double raw, double expected)
    {
        Assert.Equal(expected, VoiceHudWaveform.Amplify(raw), 6);
    }

    [Fact]
    public void AmplifyTreatsNaNAsSilence()
    {
        Assert.Equal(0.0, VoiceHudWaveform.Amplify(double.NaN));
    }

    [Fact]
    public void EmptyLevelsAreIgnored()
    {
        VoiceHudWaveform.Step(Array.Empty<float>(), 1.0, 0.1, active: true);
    }

    [Fact]
    public void ListeningSilenceOnlyBreathes()
    {
        var levels = Run(new float[15], 0.0, active: true, steps: 40);

        Assert.All(levels, level => Assert.InRange(level, 0.015f, 0.11f));
    }

    [Fact]
    public void CenterLeadsEdgesOnTheFirstBeat()
    {
        var levels = Run(new float[15], 1.0, active: true, steps: 1);

        Assert.True(levels[7] > levels[0]);
        Assert.True(levels[7] > levels[14]);
    }

    [Fact]
    public void SpeechIsTallestInTheMiddleAndStaysInRange()
    {
        var levels = Run(new float[15], 1.0, active: true, steps: 40);

        Assert.All(levels, level => Assert.InRange(level, 0.0f, 1.0f));
        Assert.True(levels[7] > 0.8f);
        Assert.True(levels[7] > levels[3]);
        Assert.True(levels[3] > levels[0]);
    }

    [Fact]
    public void BarsFallBackToALineAfterSpeechStops()
    {
        var levels = new float[15];
        Array.Fill(levels, 1f);

        Run(levels, 1.0, active: false, steps: 40);

        Assert.All(levels, level => Assert.True(level < 0.01f));
    }

    [Fact]
    public void StoppedListeningIgnoresIncomingLevel()
    {
        var levels = new float[15];
        Array.Fill(levels, 0.5f);

        Run(levels, 1.0, active: false, steps: 40);

        Assert.All(levels, level => Assert.True(level < 0.01f));
    }

    [Theory]
    [InlineData(0.0, 2.0)]
    [InlineData(0.5, 13.0)]
    [InlineData(1.0, 24.0)]
    [InlineData(7.0, 24.0)]
    [InlineData(-3.0, 2.0)]
    public void BarHeightMapsLevelToPixels(double level, double expected)
    {
        Assert.Equal(expected, VoiceHudWaveform.BarHeight(level, 24.0, 2.0), 6);
    }
}

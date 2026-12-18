// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;
using RemoteBuddy.App.Views;
using RemoteBuddy.Core.Bluetooth;
using Xunit;

namespace RemoteBuddy.Tests;

/// <summary>
/// 听写浮层的纯逻辑：一次结算显示什么，以及过期回调能不能动当前浮层。
/// 全程不创建窗口，只走 `VoiceHudPresentation` 与 `VoiceHudOperationTracker`。
/// </summary>
public sealed class VoiceHudPresentationTests
{
    private const long CurrentOperation = 7;

    private static VoiceHudResult Result(
        VoiceInputOutcome outcome,
        SpeechEmptyReason emptyReason = SpeechEmptyReason.None,
        VoiceFallbackStatus fallback = VoiceFallbackStatus.NotNeeded,
        bool quickRelease = false,
        bool enterExpected = false,
        bool enterSent = false,
        VoiceAbortReason abortReason = VoiceAbortReason.None,
        long operationId = CurrentOperation) =>
        new(operationId, outcome, emptyReason, fallback, quickRelease, enterExpected, enterSent, abortReason);

    private static VoiceHudPresentation Decide(VoiceHudResult result) => VoiceHudPresentation.Decide(result);

    /// <summary>和浮层窗口一样：先问账本，再把新状态存回去。</summary>
    private sealed class Hud
    {
        public VoiceHudOperationTracker Tracker = VoiceHudOperationTracker.Empty;

        public VoiceHudEventVerdict Start(long operationId) => Step(Tracker.OnStarted(operationId, out var next), next);

        public VoiceHudEventVerdict Recognize(long operationId) => Step(Tracker.OnRecognizing(operationId, out var next), next);

        public VoiceHudEventVerdict End(long operationId, bool requiresHud) =>
            Step(Tracker.OnEnded(operationId, requiresHud, out var next), next);

        private VoiceHudEventVerdict Step(VoiceHudEventVerdict verdict, VoiceHudOperationTracker next)
        {
            Tracker = next;
            return verdict;
        }
    }

    // ── 展示：成功与误触 ──

    [Fact]
    public void InsertedWithoutEnterShowsSuccessWithoutWords()
    {
        var presentation = Decide(Result(VoiceInputOutcome.Inserted));

        Assert.Equal(VoiceHudDisposition.Success, presentation.Disposition);
        Assert.Equal(IconKind.Check, presentation.Glyph);
        Assert.Equal(VoiceHudTone.Success, presentation.Tone);
        Assert.Equal(string.Empty, presentation.Note);
        Assert.True(presentation.RequiresHud);
    }

    [Fact]
    public void InsertedWithEnterSentShowsSuccess()
    {
        var presentation = Decide(Result(VoiceInputOutcome.Inserted, enterExpected: true, enterSent: true));

        Assert.Equal(VoiceHudDisposition.Success, presentation.Disposition);
        Assert.Equal(string.Empty, presentation.Note);
    }

    [Fact]
    public void EnterExpectedButNotSentIsNeverShownAsSuccess()
    {
        var presentation = Decide(Result(VoiceInputOutcome.Inserted, enterExpected: true, enterSent: false));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.NotEqual(IconKind.Check, presentation.Glyph);
        Assert.NotEqual(VoiceHudTone.Success, presentation.Tone);
        Assert.Contains("回车没发出去", presentation.Note);
    }

    [Fact]
    public void EnterNotExpectedStaysSuccess()
    {
        var presentation = Decide(Result(VoiceInputOutcome.Inserted, enterExpected: false, enterSent: false));

        Assert.Equal(VoiceHudDisposition.Success, presentation.Disposition);
    }

    [Fact]
    public void AccidentalTapIsQuiet()
    {
        var presentation = Decide(Result(VoiceInputOutcome.NoSpeech, SpeechEmptyReason.TooShort));

        Assert.Equal(VoiceHudDisposition.Quiet, presentation.Disposition);
        Assert.Equal(string.Empty, presentation.Note);
        Assert.False(presentation.RequiresHud);
    }

    // ── 展示：没听清与引擎 ──

    [Theory]
    [InlineData(SpeechEmptyReason.TooQuiet)]
    [InlineData(SpeechEmptyReason.NoTranscript)]
    [InlineData(SpeechEmptyReason.None)]
    public void SilenceAndNoTranscriptReportNotHeard(SpeechEmptyReason reason)
    {
        var presentation = Decide(Result(VoiceInputOutcome.NoSpeech, reason));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.Equal(IconKind.Mute, presentation.Glyph);
        Assert.Equal(VoiceHudTone.Danger, presentation.Tone);
        Assert.Equal("没听清，再说一次", presentation.Note);
        Assert.True(presentation.RequiresHud);
    }

    [Fact]
    public void MissingEngineIsNotReportedAsNotHeard()
    {
        var presentation = Decide(Result(VoiceInputOutcome.NoSpeech, SpeechEmptyReason.NoEngine));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.Equal("识别引擎还没准备好", presentation.Note);
        Assert.DoesNotContain("没听清", presentation.Note);
    }

    [Fact]
    public void RecognizerFailureDoesNotPromiseRestart()
    {
        var presentation = Decide(Result(VoiceInputOutcome.RecognizerFailed));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.Equal(VoiceHudTone.Working, presentation.Tone);
        Assert.DoesNotContain("重启", presentation.Note);
    }

    // ── 展示：没打进去时只按后端回报的兜底结果说话 ──

    [Fact]
    public void CopiedFallbackTellsUserToPaste()
    {
        var presentation = Decide(Result(VoiceInputOutcome.InsertFailed, fallback: VoiceFallbackStatus.Copied));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.Equal(IconKind.Copy, presentation.Glyph);
        Assert.Contains("已复制到剪贴板", presentation.Note);
        Assert.True(presentation.RequiresHud);
    }

    [Fact]
    public void FailedFallbackNeverClaimsCopied()
    {
        var presentation = Decide(Result(VoiceInputOutcome.InsertFailed, fallback: VoiceFallbackStatus.Failed));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.DoesNotContain("已复制", presentation.Note);
        Assert.Contains("没能复制", presentation.Note);
    }

    [Fact]
    public void SkippedChangedFallbackNeverClaimsPasteable()
    {
        var presentation = Decide(Result(VoiceInputOutcome.InsertFailed, fallback: VoiceFallbackStatus.SkippedChanged));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.DoesNotContain("已复制", presentation.Note);
        Assert.DoesNotContain("可粘贴", presentation.Note);
        Assert.Contains("别的内容", presentation.Note);
    }

    [Fact]
    public void InsertFailedWithoutFallbackSaysNothingAboutClipboard()
    {
        var presentation = Decide(Result(VoiceInputOutcome.InsertFailed, fallback: VoiceFallbackStatus.NotNeeded));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.DoesNotContain("剪贴板", presentation.Note);
    }

    // ── 展示：中止 ──

    [Theory]
    [InlineData(VoiceAbortReason.EngineNotReady, "引擎")]
    [InlineData(VoiceAbortReason.Interrupted, "打断")]
    [InlineData(VoiceAbortReason.ProcessingFailed, "出错")]
    public void AbortReasonsGetTheirOwnNote(VoiceAbortReason reason, string expectedWord)
    {
        var presentation = Decide(Result(VoiceInputOutcome.NoSpeech, abortReason: reason));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.Contains(expectedWord, presentation.Note);
        Assert.True(presentation.RequiresHud);
    }

    [Fact]
    public void AbortReasonWinsOverOutcome()
    {
        var presentation = Decide(Result(VoiceInputOutcome.Inserted, abortReason: VoiceAbortReason.Interrupted));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
    }

    // ── 展示：快速松手 ──

    [Fact]
    public void QuickReleaseSuccessStaysSilent()
    {
        var presentation = Decide(Result(VoiceInputOutcome.Inserted, quickRelease: true));

        Assert.Equal(VoiceHudDisposition.Success, presentation.Disposition);
        Assert.False(presentation.RequiresHud);
    }

    [Fact]
    public void QuickReleaseAccidentalTapStaysSilent()
    {
        var presentation = Decide(Result(VoiceInputOutcome.NoSpeech, SpeechEmptyReason.TooShort, quickRelease: true));

        Assert.Equal(VoiceHudDisposition.Quiet, presentation.Disposition);
        Assert.False(presentation.RequiresHud);
    }

    [Theory]
    [InlineData(VoiceInputOutcome.InsertFailed, VoiceFallbackStatus.Copied, SpeechEmptyReason.None, VoiceAbortReason.None)]
    [InlineData(VoiceInputOutcome.InsertFailed, VoiceFallbackStatus.Failed, SpeechEmptyReason.None, VoiceAbortReason.None)]
    [InlineData(VoiceInputOutcome.NoSpeech, VoiceFallbackStatus.NotNeeded, SpeechEmptyReason.TooQuiet, VoiceAbortReason.None)]
    [InlineData(VoiceInputOutcome.RecognizerFailed, VoiceFallbackStatus.NotNeeded, SpeechEmptyReason.None, VoiceAbortReason.None)]
    [InlineData(VoiceInputOutcome.NoSpeech, VoiceFallbackStatus.NotNeeded, SpeechEmptyReason.None, VoiceAbortReason.EngineNotReady)]
    public void QuickReleaseFailureStillAsksForHud(
        VoiceInputOutcome outcome,
        VoiceFallbackStatus fallback,
        SpeechEmptyReason emptyReason,
        VoiceAbortReason abortReason)
    {
        var presentation = Decide(Result(outcome, emptyReason, fallback, quickRelease: true, abortReason: abortReason));

        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
        Assert.True(presentation.RequiresHud);
    }

    // ── 编号账本：开始与识别 ──

    [Fact]
    public void StartedBeginsListening()
    {
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Begin, hud.Start(5));
        Assert.Equal(new VoiceHudOperationTracker(5, 5, VoiceHudPhase.Listening), hud.Tracker);
    }

    [Fact]
    public void OlderStartIsIgnored()
    {
        var hud = new Hud();
        hud.Start(5);
        var before = hud.Tracker;

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.Start(4));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void LateStartForSettledOperationDoesNotReopen()
    {
        var hud = new Hud();
        hud.End(3, requiresHud: false);
        var before = hud.Tracker;

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.Start(3));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void RecognizingMovesShownListeningOperation()
    {
        var hud = new Hud();
        hud.Start(5);

        Assert.Equal(VoiceHudEventVerdict.Recognize, hud.Recognize(5));
        Assert.Equal(new VoiceHudOperationTracker(5, 5, VoiceHudPhase.Recognizing), hud.Tracker);
    }

    [Fact]
    public void RecognizingWithoutStartShowsNothing()
    {
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.Recognize(5));
        Assert.Equal(VoiceHudOperationTracker.Empty, hud.Tracker);
    }

    [Fact]
    public void RecognizingForOlderOperationIsIgnored()
    {
        var hud = new Hud();
        hud.Start(6);
        var before = hud.Tracker;

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.Recognize(5));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void RecognizingAfterSettleIsIgnored()
    {
        var hud = new Hud();
        hud.Start(5);
        hud.End(5, requiresHud: true);
        var before = hud.Tracker;

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.Recognize(5));
        Assert.Equal(before, hud.Tracker);
    }

    // ── 编号账本：结算与过期回调 ──

    [Fact]
    public void EndForShownOperationSettles()
    {
        var hud = new Hud();
        hud.Start(5);

        Assert.Equal(VoiceHudEventVerdict.Settle, hud.End(5, requiresHud: true));
        Assert.Equal(new VoiceHudOperationTracker(5, 5, VoiceHudPhase.Settled, LatestEnded: true), hud.Tracker);
    }

    [Fact]
    public void OldCallbackCannotTouchNewSession()
    {
        var hud = new Hud();
        hud.Start(5);
        hud.Start(6);

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
        Assert.Equal(new VoiceHudOperationTracker(6, 6, VoiceHudPhase.Listening), hud.Tracker);
    }

    [Fact]
    public void DuplicateEndIsIgnored()
    {
        var hud = new Hud();
        hud.Start(5);
        hud.End(5, requiresHud: true);
        var before = hud.Tracker;

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void QuickReleaseFailureWithoutStartAsksForHud()
    {
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.SettleUnshown, hud.End(5, requiresHud: true));
        Assert.Equal(new VoiceHudOperationTracker(5, 5, VoiceHudPhase.Settled, LatestEnded: true), hud.Tracker);
    }

    [Fact]
    public void QuickReleaseSuccessWithoutStartIsSilent()
    {
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: false));
        Assert.Equal(new VoiceHudOperationTracker(5, null, VoiceHudPhase.Hidden, LatestEnded: true), hud.Tracker);
    }

    [Fact]
    public void NewerSilentResultDismissesStaleActiveSession()
    {
        var hud = new Hud();
        hud.Start(5);

        Assert.Equal(VoiceHudEventVerdict.DismissStale, hud.End(6, requiresHud: false));
        Assert.Equal(new VoiceHudOperationTracker(6, null, VoiceHudPhase.Hidden, LatestEnded: true), hud.Tracker);

        // 被顶掉的那一轮迟到结果：不能再弹出来。
        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
    }

    [Fact]
    public void NewerSilentResultLeavesSettledPromptAlone()
    {
        var hud = new Hud();
        hud.Start(5);
        hud.End(5, requiresHud: true);

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(6, requiresHud: false));
        Assert.Equal(new VoiceHudOperationTracker(6, 5, VoiceHudPhase.Settled, LatestEnded: true), hud.Tracker);
    }

    [Fact]
    public void NewerFailureReplacesOlderPrompt()
    {
        var hud = new Hud();
        hud.Start(5);
        hud.End(5, requiresHud: true);

        Assert.Equal(VoiceHudEventVerdict.SettleUnshown, hud.End(6, requiresHud: true));
        Assert.Equal(new VoiceHudOperationTracker(6, 6, VoiceHudPhase.Settled, LatestEnded: true), hud.Tracker);
    }

    [Fact]
    public void NewerFailureSupersedesActiveOlderSession()
    {
        var hud = new Hud();
        hud.Start(5);

        Assert.Equal(VoiceHudEventVerdict.SettleUnshown, hud.End(6, requiresHud: true));
        Assert.Equal(new VoiceHudOperationTracker(6, 6, VoiceHudPhase.Settled, LatestEnded: true), hud.Tracker);

        // 更旧的一轮迟到结果：不能盖掉新提示。
        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
    }

    [Fact]
    public void FailureAfterSilentEndOfSameOperationIsIgnored()
    {
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: false));
        var before = hud.Tracker;

        // 同编号的静默结果已经结算过：迟到的失败不能重新弹出来。
        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void FailureAfterSilentEndOfSameOperationLeavesOlderPromptAlone()
    {
        var hud = new Hud();
        hud.Start(4);
        hud.End(4, requiresHud: true);

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: false));
        var before = hud.Tracker;

        // 旧提示还在走自己的收起倒计时，同编号的迟到失败不能顶掉它。
        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void FailureAfterSilentEndThatDismissedStaleSessionIsIgnored()
    {
        var hud = new Hud();
        hud.Start(4);

        Assert.Equal(VoiceHudEventVerdict.DismissStale, hud.End(5, requiresHud: false));
        var before = hud.Tracker;

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: true));
        Assert.Equal(before, hud.Tracker);
    }

    [Fact]
    public void NewerOperationStillAsksForHudAfterOlderSilentEnd()
    {
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(5, requiresHud: false));

        // 只挡同编号：更新的操作照常弹。
        Assert.Equal(VoiceHudEventVerdict.SettleUnshown, hud.End(6, requiresHud: true));
        Assert.Equal(new VoiceHudOperationTracker(6, 6, VoiceHudPhase.Settled, LatestEnded: true), hud.Tracker);
    }

    // ── 两块拼在一起：浮层实际走的路径 ──

    [Fact]
    public void QuickReleaseFailureWithoutStartShowsNote()
    {
        var result = Result(VoiceInputOutcome.InsertFailed, fallback: VoiceFallbackStatus.Copied, quickRelease: true);
        var presentation = Decide(result);
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.SettleUnshown, hud.End(result.OperationId, presentation.RequiresHud));
        Assert.Equal(VoiceHudDisposition.Note, presentation.Disposition);
    }

    [Fact]
    public void QuickReleaseSuccessWithoutStartShowsNothing()
    {
        var result = Result(VoiceInputOutcome.Inserted, quickRelease: true);
        var presentation = Decide(result);
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(result.OperationId, presentation.RequiresHud));
    }

    [Fact]
    public void QuickReleaseSilentThenLateFailureShowsNothing()
    {
        var silent = Decide(Result(VoiceInputOutcome.NoSpeech, SpeechEmptyReason.TooShort, quickRelease: true, operationId: 9));
        var late = Decide(Result(VoiceInputOutcome.InsertFailed, fallback: VoiceFallbackStatus.Copied, quickRelease: true, operationId: 9));
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(9, silent.RequiresHud));
        Assert.Equal(VoiceHudEventVerdict.Ignore, hud.End(9, late.RequiresHud));
    }

    [Fact]
    public void NormalDictationSettlesShownOperation()
    {
        var result = Result(VoiceInputOutcome.Inserted);
        var presentation = Decide(result);
        var hud = new Hud();

        Assert.Equal(VoiceHudEventVerdict.Begin, hud.Start(result.OperationId));
        Assert.Equal(VoiceHudEventVerdict.Recognize, hud.Recognize(result.OperationId));
        Assert.Equal(VoiceHudEventVerdict.Settle, hud.End(result.OperationId, presentation.RequiresHud));
        Assert.Equal(VoiceHudDisposition.Success, presentation.Disposition);
    }
}

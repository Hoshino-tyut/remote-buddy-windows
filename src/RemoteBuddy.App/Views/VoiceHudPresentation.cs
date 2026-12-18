// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.App.Resources;
using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Bluetooth;

namespace RemoteBuddy.App.Views;

/// <summary>浮层在一次结算后要呈现什么。</summary>
internal enum VoiceHudDisposition
{
    /// <summary>不改画面，稍后安静收起（误触）。</summary>
    Quiet,

    /// <summary>成功：绿勾，波形和秒数留着，稍后收起。</summary>
    Success,

    /// <summary>出问题：收起波形和秒数，只留图标和一句话。</summary>
    Note
}

/// <summary>图标与文字用哪一档颜色。窗口负责把它换成主题资源键。</summary>
internal enum VoiceHudTone
{
    /// <summary>电子绿：聆听与静默。</summary>
    Wave,

    /// <summary>橙：程序自己的问题（引擎、回车没发出）。</summary>
    Working,

    /// <summary>绿：成功。</summary>
    Success,

    /// <summary>红：这一句没成。</summary>
    Danger
}

/// <summary>
/// 一次结算的展示决定。纯数据：只读结果、不碰窗口，
/// 所以每一种结局显示什么、停留多久都能直接测。
///
/// <para>
/// <see cref="RequiresHud"/> 为假时，浮层没显示就不要弹出来（快速松手的成功与误触）；
/// 为真时即使浮层从未显示也要弹出来（快速松手失败）。
/// </para>
/// </summary>
internal readonly record struct VoiceHudPresentation(
    VoiceHudDisposition Disposition,
    IconKind Glyph,
    VoiceHudTone Tone,
    string Note,
    TimeSpan DismissAfter,
    bool RequiresHud)
{
    private static readonly TimeSpan SuccessDismiss = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan QuietDismiss = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan NoteDismiss = TimeSpan.FromMilliseconds(2400);
    private static readonly TimeSpan CopyNoteDismiss = TimeSpan.FromMilliseconds(3200);

    /// <summary>
    /// 把一次结算映射成展示。底线只有一条：
    /// 没成功的复制和没发出的回车，一个字都不能说成成功了。
    /// </summary>
    public static VoiceHudPresentation Decide(VoiceHudResult result)
    {
        // 中止优先：这一轮没走到结算，中止原因比结局更准确。
        if (result.AbortReason != VoiceAbortReason.None)
        {
            return result.AbortReason switch
            {
                VoiceAbortReason.EngineNotReady => EngineNotReady(),
                VoiceAbortReason.Interrupted => ShowNote(IconKind.Warning, VoiceHudTone.Danger, "语音被打断，请再说一次"),
                VoiceAbortReason.ProcessingFailed => ShowNote(IconKind.Warning, VoiceHudTone.Working, "识别处理出错，请再说一次"),
                _ => ShowNote(IconKind.Warning, VoiceHudTone.Working, "语音输入没有完成")
            };
        }

        switch (result.Outcome)
        {
            case VoiceInputOutcome.Inserted:
                // 回车该发却没发出去：只画一个绿勾等于谎报。
                if (result.EnterExpected && !result.EnterSent)
                    return ShowNote(IconKind.Warning, VoiceHudTone.Working, "字已打出，回车没发出去");

                // 成功不写任何字。快速松手没有开始事件，浮层没显示就不要为它弹出来。
                return new VoiceHudPresentation(
                    VoiceHudDisposition.Success,
                    IconKind.Check,
                    VoiceHudTone.Success,
                    string.Empty,
                    SuccessDismiss,
                    RequiresHud: !result.QuickRelease);

            case VoiceInputOutcome.InsertFailed:
                // 文字去向只以后端回报的兜底结果为准：浮层自己不再碰剪贴板。
                return result.Fallback switch
                {
                    VoiceFallbackStatus.Copied => ShowNote(IconKind.Copy, VoiceHudTone.Danger, "没打进去，文字已复制到剪贴板", CopyNoteDismiss),
                    VoiceFallbackStatus.Failed => ShowNote(IconKind.Warning, VoiceHudTone.Danger, "没打进去，文字没能复制", CopyNoteDismiss),
                    VoiceFallbackStatus.SkippedChanged => ShowNote(IconKind.Warning, VoiceHudTone.Danger, "没打进去，剪贴板里已是别的内容", CopyNoteDismiss),
                    _ => ShowNote(IconKind.Warning, VoiceHudTone.Danger, "没打进去", CopyNoteDismiss)
                };

            case VoiceInputOutcome.NoSpeech:
                // 不到 0.1 秒的误触：既不是没听清，也没什么可重说的。
                if (result.EmptyReason == SpeechEmptyReason.TooShort)
                {
                    return new VoiceHudPresentation(
                        VoiceHudDisposition.Quiet,
                        IconKind.Microphone,
                        VoiceHudTone.Wave,
                        string.Empty,
                        QuietDismiss,
                        RequiresHud: false);
                }

                // 引擎没挂上不是用户没说清，不能报「没听清」。
                if (result.EmptyReason == SpeechEmptyReason.NoEngine) return EngineNotReady();

                return ShowNote(IconKind.Mute, VoiceHudTone.Danger, "没听清，再说一次");

            case VoiceInputOutcome.RecognizerFailed:
                // 初版没有引擎状态事件，只说「出错」，不承诺「正在重启」。
                return ShowNote(IconKind.Refresh, VoiceHudTone.Working, "识别引擎出错");

            default:
                return ShowNote(IconKind.Warning, VoiceHudTone.Danger, "语音输入没有完成");
        }
    }

    private static VoiceHudPresentation EngineNotReady() =>
        ShowNote(IconKind.Warning, VoiceHudTone.Working, "识别引擎还没准备好");

    private static VoiceHudPresentation ShowNote(IconKind glyph, VoiceHudTone tone, string note) =>
        ShowNote(glyph, tone, note, NoteDismiss);

    private static VoiceHudPresentation ShowNote(IconKind glyph, VoiceHudTone tone, string note, TimeSpan dismissAfter) =>
        new(VoiceHudDisposition.Note, glyph, tone, note, dismissAfter, RequiresHud: true);
}

/// <summary>浮层当前处在哪一步。</summary>
internal enum VoiceHudPhase
{
    Hidden = 0,
    Listening,
    Recognizing,

    /// <summary>这一轮已经结算：画面是结果，延迟收起在倒计时。</summary>
    Settled
}

/// <summary>一个事件该不该动浮层、怎么动。</summary>
internal enum VoiceHudEventVerdict
{
    /// <summary>过期、重复或无事可做：什么都不改。</summary>
    Ignore,

    /// <summary>新会话开始：复位并弹出。</summary>
    Begin,

    /// <summary>正在展示的这一轮进入识别。</summary>
    Recognize,

    /// <summary>正在展示的这一轮结算。</summary>
    Settle,

    /// <summary>没有开始事件的结算（快速松手）：需要提示时弹出。</summary>
    SettleUnshown,

    /// <summary>更新的操作已经结算，浮层还停在更旧的一轮上：收起。</summary>
    DismissStale
}

/// <summary>
/// 浮层的编号账本：哪一轮在展示、哪些回调已经过期。
/// 不可变，每次事件返回新状态和结论，不碰窗口，所以过期回调的规则可以直接测。
///
/// <para>
/// 前提：操作编号随时间递增（后端在每次语音操作开始时分配）。
/// 比已见过的最大编号更小的回调一律过期，绝不能动当前浮层；
/// 同一个编号的结束通知只认第一次，后端每次操作只发一次完成或中止。
/// </para>
/// </summary>
/// <param name="LatestEnded">最新那一轮是否已经收到过结束通知。</param>
internal readonly record struct VoiceHudOperationTracker(
    long? LatestOperationId,
    long? ShownOperationId,
    VoiceHudPhase Phase,
    bool LatestEnded = false)
{
    public static VoiceHudOperationTracker Empty => default;

    /// <summary>会话开始。编号不大于已见过的最大编号时，视为过期或迟到的开始。</summary>
    public VoiceHudEventVerdict OnStarted(long operationId, out VoiceHudOperationTracker next)
    {
        if (LatestOperationId is { } latest && operationId <= latest)
        {
            next = this;
            return VoiceHudEventVerdict.Ignore;
        }

        next = new VoiceHudOperationTracker(operationId, operationId, VoiceHudPhase.Listening);
        return VoiceHudEventVerdict.Begin;
    }

    /// <summary>
    /// 松手进入识别。只认浮层正在展示、且还在聆听的那一轮；
    /// 没有开始事件的快速松手保持安静，不为它弹浮层。
    /// </summary>
    public VoiceHudEventVerdict OnRecognizing(long operationId, out VoiceHudOperationTracker next)
    {
        next = this;
        if (IsOlderThanLatest(operationId)) return VoiceHudEventVerdict.Ignore;
        if (operationId != ShownOperationId || Phase != VoiceHudPhase.Listening) return VoiceHudEventVerdict.Ignore;

        next = this with { Phase = VoiceHudPhase.Recognizing };
        return VoiceHudEventVerdict.Recognize;
    }

    /// <summary>
    /// 结算或中止。<paramref name="requiresHud"/> 是这次结算是否必须让用户看见。
    ///
    /// <para>
    /// 结论为 <see cref="VoiceHudEventVerdict.Ignore"/> 时 <paramref name="next"/> 仍可能带着记账变化
    /// （静默结果推进最大编号并记下已结束），调用方必须先存回 <paramref name="next"/> 再决定画不画。
    /// </para>
    /// </summary>
    public VoiceHudEventVerdict OnEnded(long operationId, bool requiresHud, out VoiceHudOperationTracker next)
    {
        next = this;

        // 旧回调：当前浮层不是它的，任何改动都不允许。
        if (IsOlderThanLatest(operationId)) return VoiceHudEventVerdict.Ignore;

        // 最新一轮已经结束过：同编号再来一条是重复通知，只认第一次。
        // 没开始过的静默结果也记了账，否则它之后同编号的失败会重新弹出来。
        if (LatestEnded && operationId == LatestOperationId) return VoiceHudEventVerdict.Ignore;

        if (operationId == ShownOperationId)
        {
            next = this with { Phase = VoiceHudPhase.Settled, LatestEnded = true };
            return VoiceHudEventVerdict.Settle;
        }

        // 没有开始事件的结算（快速松手）。
        if (requiresHud)
        {
            next = new VoiceHudOperationTracker(operationId, operationId, VoiceHudPhase.Settled, LatestEnded: true);
            return VoiceHudEventVerdict.SettleUnshown;
        }

        // 静默结果不弹浮层。更新的操作已经结算，浮层若还停在更旧的一轮聆听或识别上，
        // 那一轮不可能还在进行 —— 收起来，别让它一直挂着。
        if (Phase is VoiceHudPhase.Listening or VoiceHudPhase.Recognizing)
        {
            next = new VoiceHudOperationTracker(operationId, null, VoiceHudPhase.Hidden, LatestEnded: true);
            return VoiceHudEventVerdict.DismissStale;
        }

        // 浮层没显示，或正在显示更旧一轮的结果：那个结果照常走完自己的收起倒计时。
        next = this with { LatestOperationId = operationId, LatestEnded = true };
        return VoiceHudEventVerdict.Ignore;
    }

    private bool IsOlderThanLatest(long operationId) =>
        LatestOperationId is { } latest && operationId < latest;
}

// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Models;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 一次语音会话的耗时分解（毫秒）。
/// </summary>
/// <param name="TotalMs">从松手（或会话结束）到文字上屏完成。</param>
/// <param name="WaitMs">松手到开始解码：排空残余音频 + 线程调度。</param>
/// <param name="DecodeMs">真正的模型前向计算。</param>
/// <param name="InjectMs">注入目标窗口（剪贴板粘贴 + 回车）。</param>
public readonly record struct VoiceSessionTiming(int TotalMs, int WaitMs, int DecodeMs, int InjectMs);

/// <summary>
/// 语音会话摘要。一次会话一行，贯穿整条链路。
///
/// 没有这行日志时，「松手到上屏慢」只能靠翻多条分散的记录拼时间戳，
/// 而且分不清是排空慢、解码慢，还是注入慢。有了它，问题一眼定位。
/// 空结果也走这一行，并按原因分开记 —— 否则白说率永远是一个没法拆的百分比。
/// </summary>
public static class VoiceSessionSummary
{
    public static string Format(
        int sessionId,
        VoiceTriggerMode triggerMode,
        VoiceSessionTiming timing,
        bool targetLockedAtStart,
        VoiceInputOutcome outcome,
        int charCount,
        SpeechEmptyReason emptyReason)
    {
        string modeText = triggerMode == VoiceTriggerMode.HoldToTalk ? "按住" : "点按";

        string targetText = targetLockedAtStart ? "起点已锁" : "起点未锁";

        return $"[session={sessionId}] 触发={modeText} 总={timing.TotalMs}ms" +
               $" 等={timing.WaitMs} 解码={timing.DecodeMs} 注入={timing.InjectMs}" +
               $" 目标={targetText} 结果={DescribeOutcome(outcome, emptyReason)} 字数={charCount}";
    }

    private static string DescribeOutcome(VoiceInputOutcome outcome, SpeechEmptyReason emptyReason) => outcome switch
    {
        VoiceInputOutcome.Inserted => "已发粘贴指令",
        VoiceInputOutcome.InsertFailed => "注入失败",

        // 引擎崩了要跟「没听清」分开记，否则日志里永远看不出这台机器在崩。
        VoiceInputOutcome.RecognizerFailed => "引擎出错",
        _ => emptyReason switch
        {
            SpeechEmptyReason.TooShort => "空(太短)",
            SpeechEmptyReason.TooQuiet => "空(静音)",
            SpeechEmptyReason.NoTranscript => "空(没听清)",
            SpeechEmptyReason.NoEngine => "空(无引擎)",
            _ => "空"
        }
    };
}

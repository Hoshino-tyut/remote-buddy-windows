// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;

namespace RemoteBuddy.App.Services;

/// <summary>
/// 一次语音会话的最终结局。
/// 之所以要区分这三档，是因为「识别出来了」不等于「字打进去了」——
/// 目标窗口一旦在说话期间被切走，识别照样成功，但文字无处可去。
/// 混为一谈会让提示浮层在失败时仍然报「已上屏」。
/// </summary>
public enum VoiceInputOutcome
{
    /// <summary>没识别出任何内容（静音、太短或模型没认出来）。</summary>
    NoSpeech,

    /// <summary>识别出了文字，但没能注入目标窗口（窗口已切换、剪贴板被占用等）。</summary>
    InsertFailed,

    /// <summary>识别出的文字已成功打进目标窗口。</summary>
    Inserted,

    /// <summary>
    /// 识别引擎自己出错了（原生解码崩溃）。
    ///
    /// 必须与 NoSpeech 分开：用户明明说了话，报「没听清」是谎报，
    /// 会让人以为麦克风或自己的嘴有问题，而真正要做的是重启引擎。
    /// </summary>
    RecognizerFailed
}

/// <summary>
/// 一次语音会话的结果：识别出的文字、结局，以及回车是否真的发出去了。
/// </summary>
/// <param name="Text">识别出的文字；没识别出来时为空字符串。</param>
/// <param name="Outcome">会话结局。</param>
/// <param name="EnterSent">是否真的发送了回车。</param>
/// <param name="EmptyReason">没出字时引擎给的原因，用来区分「太短」「静音」「没认出来」。</param>
public readonly record struct VoiceInputResult(
    string Text,
    VoiceInputOutcome Outcome,
    bool EnterSent,
    SpeechEmptyReason EmptyReason = SpeechEmptyReason.None)
{
    /// <summary>是否识别出了文字。</summary>
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    /// <summary>文字是否真的打进了目标窗口。</summary>
    public bool IsInserted => Outcome == VoiceInputOutcome.Inserted;

    /// <summary>引擎自己崩了，不是用户没说清。</summary>
    public bool IsRecognizerFailure => Outcome == VoiceInputOutcome.RecognizerFailed;
}

/// <summary>
/// 本地语音输入服务。
///
/// 流程：会话开始时锁定目标窗口 → 说话期间累积音频 → 松手后一次性识别
/// → 注入目标窗口 → 可选发送回车。
///
/// 采用「松手后一次性上屏」而非「边说边出字」：流式上屏缺少右侧上下文，
/// 同音字判断不准，屏上文字会反复闪烁替换，且会打断口述思路。
///
/// 每次会话结束都写一行摘要（见 <see cref="VoiceSessionSummary"/>）。
/// 那行日志是定位「慢在哪一段、白说是什么原因」的唯一依据，
/// 没有它只能翻散落的七八条记录去对时间戳。
/// </summary>
public sealed class LocalVoiceInputService
{
    /// <summary>
    /// 粘贴与回车之间的空档。
    ///
    /// 文字是走 Ctrl+V 注入的，而目标程序处理粘贴不一定是同步的：黏贴键先到、
    /// 内容后落进输入框。紧接着就按回车，那一记回车会打在还空着的输入框上，
    /// 表现为「字进去了、没发出去」，而且只在部分程序、部分时机出现 —— 正好是
    /// 「有时候不自动回车」的样子。留出这点空档，让内容先落定。
    /// </summary>
    internal static readonly TimeSpan DefaultEnterSettleDelay = TimeSpan.FromMilliseconds(120);

    private static int _nextSessionId;

    private readonly ICommonPhraseInserter _inserter;
    private readonly Func<string> _recognize;
    private readonly Action _resetBuffer;
    private readonly Func<bool> _sendEnter;
    private readonly Func<SpeechEmptyReason>? _emptyReason;
    private readonly TimeSpan _enterSettleDelay;
    private bool _sendEnterAfterInsert;
    private CommonPhraseTarget? _capturedTarget;

    private int _sessionId;
    private bool _sessionActive;
    private long _pressTicks;
    private long _releaseTicks;
    private VoiceTriggerMode _triggerMode = VoiceTriggerMode.HoldToTalk;

    public LocalVoiceInputService(
        ICommonPhraseInserter inserter,
        Func<string> recognize,
        Action resetBuffer,
        Func<bool> sendEnter,
        bool sendEnterAfterInsert = true,
        Func<SpeechEmptyReason>? emptyReason = null,
        TimeSpan? enterSettleDelay = null,
        Func<bool>? recognizerFaulted = null)
    {
        _inserter = inserter ?? throw new ArgumentNullException(nameof(inserter));
        _recognize = recognize ?? throw new ArgumentNullException(nameof(recognize));
        _resetBuffer = resetBuffer ?? throw new ArgumentNullException(nameof(resetBuffer));
        _sendEnter = sendEnter ?? throw new ArgumentNullException(nameof(sendEnter));
        _sendEnterAfterInsert = sendEnterAfterInsert;
        _emptyReason = emptyReason;
        _enterSettleDelay = enterSettleDelay ?? DefaultEnterSettleDelay;
        _recognizerFaulted = recognizerFaulted;
    }

    /// <summary>
    /// 引擎是否已经处在「崩过一次、句柄可能坏了」的状态。
    ///
    /// 蓝牙层会把原生解码的异常吞掉并返回空字符串（它不能让异常顺着音频线程炸出去），
    /// 所以这里必须有第二个信息来源，否则空结果一律会被当成「没听清」。
    /// </summary>
    private readonly Func<bool>? _recognizerFaulted;

    /// <summary>
    /// 最近一次识别出的文字。用于界面展示与排查问题。
    /// </summary>
    public string LastRecognizedText { get; private set; } = string.Empty;

    /// <summary>
    /// 会话进行中被改「识别后自动回车」时只换偏好，不重建服务 ——
    /// 重建会把这次会话已经锁定的目标窗口丢掉，手上正说的这一段就打到别处去了。
    /// </summary>
    public void UpdatePreferences(bool sendEnterAfterInsert) => _sendEnterAfterInsert = sendEnterAfterInsert;

    /// <summary>
    /// 会话开始：清空识别缓冲，并锁定当前前台窗口作为注入目标。
    /// 必须在识别之前锁定，否则文字可能被打进错误的窗口。
    /// </summary>
    public void BeginSession(VoiceTriggerMode triggerMode = VoiceTriggerMode.HoldToTalk)
    {
        _resetBuffer();
        _capturedTarget = _inserter.CaptureTarget();
        LastRecognizedText = string.Empty;

        _triggerMode = triggerMode;
        _sessionId = Interlocked.Increment(ref _nextSessionId);
        _sessionActive = true;
        _pressTicks = Stopwatch.GetTimestamp();
        _releaseTicks = 0;

        if (_capturedTarget is null)
        {
            AppLogger.Warn("语音会话开始时未能锁定目标窗口，识别结果将无法注入", "LocalVoiceInput");
        }
        else
        {
            AppLogger.Info($"语音会话已锁定目标窗口（进程 {_capturedTarget.ProcessId}）", "LocalVoiceInput");
        }
    }

    /// <summary>
    /// 遥控器松手那一刻的时间戳。
    /// 由界面线程在收到「语音会话结束」时立刻调用，早于派发到后台去识别 ——
    /// 否则统计出来的「排空耗时」里会混进线程池排队的空转，白白吓人。
    /// </summary>
    public void MarkKeyReleased()
    {
        if (_sessionActive) _releaseTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// 会话结束：识别本次音频，注入目标窗口，并按配置发送回车。
    /// 返回值如实区分「没识别出来」「识别出来但没打进去」「已上屏」三种结局。
    /// </summary>
    public VoiceInputResult EndSession()
    {
        // 先把目标窗口取走再识别：识别要几百毫秒，这段时间里用户可能又按了一次语音键，
        // 那会把 _capturedTarget 换成新窗口。取走之后再识别，上一段文字才不会打进新窗口。
        var target = _capturedTarget;
        _capturedTarget = null;
        return RunSession(target);
    }

    private VoiceInputResult RunSession(CommonPhraseTarget? target)
    {
        long startTicks = Stopwatch.GetTimestamp();

        // 松手（或上一段结束）到真正开始解码之间的空档：排空残余音频 + 线程调度。
        long baselineTicks = _releaseTicks != 0 ? _releaseTicks : startTicks;
        int waitMs = ElapsedMs(baselineTicks, startTicks);

        var (result, decodeMs, injectMs) = RecognizeAndInsert(target);
        int charCount = result.Text.Length;

        if (_sessionActive)
        {
            int totalMs = ElapsedMs(baselineTicks, Stopwatch.GetTimestamp());
            AppLogger.Info(
                VoiceSessionSummary.Format(
                    _sessionId,
                    _triggerMode,
                    new VoiceSessionTiming(totalMs, waitMs, decodeMs, injectMs),
                    targetLockedAtStart: target is not null,
                    result.Outcome,
                    charCount,
                    _emptyReason?.Invoke() ?? SpeechEmptyReason.None),
                "LocalVoiceInput");
        }

        _sessionActive = false;
        _releaseTicks = 0;

        return result;
    }

    /// <summary>
    /// 异常链里有没有原生崩溃（sherpa-onnx 的 Decode 抛的就是 SEHException）。
    /// 原生层崩过之后句柄通常已经不可用，继续用只会一路返回空。
    /// </summary>
    private static bool IsNativeFault(Exception? error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SEHException) return true;
        }
        return false;
    }

    private (VoiceInputResult Result, int DecodeMs, int InjectMs) RecognizeAndInsert(CommonPhraseTarget? target)
    {
        string text;
        long decodeStart = Stopwatch.GetTimestamp();
        try
        {
            text = _recognize();
        }
        catch (Exception ex)
        {
            AppLogger.Error("语音识别调用失败", ex, "LocalVoiceInput");
            LastRecognizedText = string.Empty;
            return (
                new VoiceInputResult(
                    string.Empty,
                    IsNativeFault(ex) ? VoiceInputOutcome.RecognizerFailed : VoiceInputOutcome.NoSpeech,
                    false),
                ElapsedMs(decodeStart, Stopwatch.GetTimestamp()), 0);
        }

        int decodeMs = ElapsedMs(decodeStart, Stopwatch.GetTimestamp());
        LastRecognizedText = text;

        if (string.IsNullOrWhiteSpace(text))
        {
            SpeechEmptyReason reason = _emptyReason?.Invoke() ?? SpeechEmptyReason.None;

            // 引擎崩过之后每次都会「很快返回空」，这不叫没听清，叫引擎坏了。
            if (_recognizerFaulted?.Invoke() == true)
            {
                AppLogger.Warn("语音识别结果为空，但引擎已报故障，按引擎出错处理", "LocalVoiceInput");
                return (new VoiceInputResult(string.Empty, VoiceInputOutcome.RecognizerFailed, false, reason), decodeMs, 0);
            }

            AppLogger.Info("语音识别结果为空，不执行注入", "LocalVoiceInput");
            return (new VoiceInputResult(string.Empty, VoiceInputOutcome.NoSpeech, false, reason), decodeMs, 0);
        }

        // 只记长度不记内容：转写文本属于用户口述内容，写进日志就会随「复制诊断」外泄。
        // 只记长度不记内容：转写文本属于用户口述内容，写进日志就会随「复制诊断」外泄。
        AppLogger.Info($"语音识别完成，共 {text.Length} 字", "LocalVoiceInput");

        bool inserted;
        long injectStart = Stopwatch.GetTimestamp();
        try
        {
            inserted = _inserter.InsertText(text, target);
        }
        catch (Exception ex)
        {
            int failedInjectMs = ElapsedMs(injectStart, Stopwatch.GetTimestamp());
            AppLogger.Error($"文字注入失败（识别结果共 {text.Length} 字）", ex, "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.InsertFailed, false), decodeMs, failedInjectMs);
        }

        if (!inserted)
        {
            int failedInjectMs = ElapsedMs(injectStart, Stopwatch.GetTimestamp());
            AppLogger.Warn($"文字注入未成功，可能是目标窗口已切换（识别结果共 {text.Length} 字）", "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.InsertFailed, false), decodeMs, failedInjectMs);
        }

        AppLogger.Info($"文字已注入目标窗口，共 {text.Length} 字", "LocalVoiceInput");

        if (!_sendEnterAfterInsert)
        {
            AppLogger.Info("按配置只上屏，不发送回车", "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, false), decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
        }

        // 等粘贴落地再按回车，否则回车会打在还空着的输入框上（见 DefaultEnterSettleDelay）。
        if (_enterSettleDelay > TimeSpan.Zero) Thread.Sleep(_enterSettleDelay);

        try
        {
            // 回车键本身可能按下去了却没送到（被更高权限窗口拦、锁定在工作站等）。
            // 以前这里不看返回值就报「已发送回车」，真出事时日志会把人骗过去。
            if (!_sendEnter())
            {
                AppLogger.Warn("回车键没能发出（文字已上屏）", "LocalVoiceInput");
                return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, false), decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
            }

            AppLogger.Info("已发送回车", "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, true), decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
        }
        catch (Exception ex)
        {
            // 文字已经上屏，回车失败不影响主流程，但必须让用户知道。
            AppLogger.Error("发送回车失败（文字已上屏）", ex, "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, false), decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
        }
    }

    private static int ElapsedMs(long startTicks, long endTicks) =>
        (int)Math.Round((endTicks - startTicks) * 1000.0 / Stopwatch.Frequency);
}

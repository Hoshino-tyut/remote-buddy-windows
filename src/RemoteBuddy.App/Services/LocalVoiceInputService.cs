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

    /// <summary>已对核验过的目标发送粘贴指令。不会回读目标应用中的文字。</summary>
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
    public VoiceFallbackStatus Fallback { get; init; }
    public bool EnterExpected { get; init; }
    internal uint? CopiedSequence { get; init; }

    internal VoiceHudResult ForHud(long operationId, bool quickRelease, uint currentSequence)
    {
        var fallback = Fallback == VoiceFallbackStatus.Copied && CopiedSequence != currentSequence
            ? VoiceFallbackStatus.SkippedChanged : Fallback;
        return new(operationId, Outcome, EmptyReason, fallback, quickRelease, EnterExpected, EnterSent);
    }

    /// <summary>是否识别出了文字。</summary>
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    /// <summary>是否已向目标发送粘贴指令。</summary>
    public bool IsInserted => Outcome == VoiceInputOutcome.Inserted;

    /// <summary>引擎自己崩了，不是用户没说清。</summary>
    public bool IsRecognizerFailure => Outcome == VoiceInputOutcome.RecognizerFailed;
}

/// <summary>
/// 一次语音会话的句柄：锁定的目标窗口、触发方式、松手时刻与音频快照都归它自己。
///
/// 快速连说两句时，上一句还在后台识别，下一句已经开始并清空了实时缓冲。
/// 以前所有会话共用一份字段，旧后台任务会取走新会话的音频和目标窗口；
/// 现在每个句柄只碰自己的东西，两句互不串音、互不抢目标。
/// </summary>
public sealed class VoiceInputSession
{
    private readonly object _captureLock = new();
    private readonly LocalVoiceInputService _owner;
    private long _releaseTicks;
    private bool _captureClaimed;
    private ISpeechRecognition? _capture;
    private int _ended;
    private int _cancelled;
    private VoiceInputResult _result;

    internal VoiceInputSession(
        LocalVoiceInputService owner,
        int sessionId,
        VoiceTriggerMode triggerMode,
        CommonPhraseTarget? target,
        uint clipboardSequence,
        long pressTicks)
    {
        _owner = owner;
        SessionId = sessionId;
        TriggerMode = triggerMode;
        Target = target;
        Scene = SceneVocabulary.Capture(target);
        ClipboardSequence = clipboardSequence;
        PressTicks = pressTicks;
    }

    /// <summary>会话编号，用于会话摘要日志。</summary>
    public int SessionId { get; }

    /// <summary>本次会话的触发方式。</summary>
    public VoiceTriggerMode TriggerMode { get; }

    internal LocalVoiceInputService Owner => _owner;

    internal CommonPhraseTarget? Target { get; }
    internal SpeechScene Scene { get; }
    internal uint ClipboardSequence { get; }

    internal long PressTicks { get; }

    internal long ReleaseTicks => Volatile.Read(ref _releaseTicks);

    internal bool IsCancelled => Volatile.Read(ref _cancelled) != 0;

    internal void MarkReleased()
    {
        Interlocked.CompareExchange(ref _releaseTicks, Stopwatch.GetTimestamp(), 0);
    }

    /// <summary>
    /// 接管开轮前就已取走的音频快照（松手通知先到的那一小段），并把松手时刻记为现在。
    /// 已有快照时不覆盖，多出来的立即释放，避免泄漏。
    /// </summary>
    internal void AdoptReleasedCapture(ISpeechRecognition? capture)
    {
        lock (_captureLock)
        {
            if (_captureClaimed)
            {
                capture?.Dispose();
                return;
            }
            _captureClaimed = true;
            _capture = capture;
        }
        MarkReleased();
    }

    /// <summary>只在第一次调用时把当前识别音频取成快照；后续调用返回同一份。</summary>
    internal void CaptureIfNeeded()
    {
        if (IsCancelled) return;
        lock (_captureLock)
        {
            if (_captureClaimed || IsCancelled) return;
            _captureClaimed = true;
            try
            {
                _capture = _owner.CaptureAudio();
            }
            catch (Exception ex)
            {
                AppLogger.Error("取走本次语音音频快照失败", ex, "LocalVoiceInput");
                _capture = null;
            }
        }
    }

    /// <summary>把音频快照的所有权交给识别流程；之后取消不会再提前释放它。</summary>
    internal ISpeechRecognition? TakeCaptureForRecognition()
    {
        CaptureIfNeeded();
        lock (_captureLock)
        {
            var capture = _capture;
            _capture = null;
            return capture;
        }
    }

    /// <summary>作废这次会话（断开、清理或新会话顶掉旧会话时调用）。</summary>
    internal void Cancel()
    {
        Interlocked.Exchange(ref _cancelled, 1);
        ISpeechRecognition? capture;
        lock (_captureLock)
        {
            _captureClaimed = true;
            capture = _capture;
            _capture = null;
        }
        capture?.Dispose();
    }

    internal VoiceInputResult Complete()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
        {
            return _result;
        }

        if (IsCancelled)
        {
            // 被取消的会话不再解码、不上屏，也不写摘要日志。
            ISpeechRecognition? pending;
            lock (_captureLock)
            {
                pending = _capture;
                _capture = null;
            }
            pending?.Dispose();
            _result = new VoiceInputResult(string.Empty, VoiceInputOutcome.NoSpeech, false);
            return _result;
        }

        long startTicks = Stopwatch.GetTimestamp();

        // 松手（或上一段结束）到真正开始解码之间的空档：排空残余音频 + 线程调度。
        long baselineTicks = ReleaseTicks != 0 ? ReleaseTicks : startTicks;
        int waitMs = LocalVoiceInputService.ElapsedMs(baselineTicks, startTicks);

        var (result, decodeMs, injectMs) = _owner.RecognizeAndInsert(this);
        int charCount = result.Text.Length;
        int totalMs = LocalVoiceInputService.ElapsedMs(baselineTicks, Stopwatch.GetTimestamp());

        AppLogger.Info(
            VoiceSessionSummary.Format(
                SessionId,
                TriggerMode,
                new VoiceSessionTiming(totalMs, waitMs, decodeMs, injectMs),
                targetLockedAtStart: Target is not null,
                result.Outcome,
                charCount,
                result.EmptyReason),
            "LocalVoiceInput");

        _result = result;
        return result;
    }
}

/// <summary>
/// 本地语音输入服务。
///
/// 流程：会话开始时锁定目标窗口 → 说话期间累积音频 → 松手时取走音频快照
/// → 识别 → 注入目标窗口 → 可选发送回车。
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

    private readonly object _sync = new();
    private readonly ICommonPhraseInserter _inserter;
    private readonly Func<string> _recognize;
    private readonly Action _resetBuffer;
    private readonly Func<bool> _sendEnter;
    private readonly Func<SpeechEmptyReason>? _emptyReason;
    private readonly TimeSpan _enterSettleDelay;
    private readonly Func<ISpeechRecognition?>? _captureAudio;
    private readonly Func<bool>? _recognizerFaulted;
    private volatile bool _sendEnterAfterInsert;
    private VoiceInputSession? _latestSession;

    public LocalVoiceInputService(
        ICommonPhraseInserter inserter,
        Func<string> recognize,
        Action resetBuffer,
        Func<bool> sendEnter,
        bool sendEnterAfterInsert = true,
        Func<SpeechEmptyReason>? emptyReason = null,
        TimeSpan? enterSettleDelay = null,
        Func<bool>? recognizerFaulted = null,
        Func<ISpeechRecognition?>? captureAudio = null)
    {
        _inserter = inserter ?? throw new ArgumentNullException(nameof(inserter));
        _recognize = recognize ?? throw new ArgumentNullException(nameof(recognize));
        _resetBuffer = resetBuffer ?? throw new ArgumentNullException(nameof(resetBuffer));
        _sendEnter = sendEnter ?? throw new ArgumentNullException(nameof(sendEnter));
        _sendEnterAfterInsert = sendEnterAfterInsert;
        _emptyReason = emptyReason;
        _enterSettleDelay = enterSettleDelay ?? DefaultEnterSettleDelay;
        _recognizerFaulted = recognizerFaulted;
        _captureAudio = captureAudio;
    }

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
    /// 返回的会话句柄要一路带到松手结束，后续方法只操作句柄对应的那一轮。
    /// </summary>
    public VoiceInputSession BeginSession(VoiceTriggerMode triggerMode = VoiceTriggerMode.HoldToTalk)
    {
        _resetBuffer();
        uint clipboardSequence = _inserter.ClipboardSequence;
        var capturedTarget = _inserter.CaptureTarget();

        var session = new VoiceInputSession(
            this,
            Interlocked.Increment(ref _nextSessionId),
            triggerMode,
            capturedTarget,
            clipboardSequence,
            Stopwatch.GetTimestamp());

        lock (_sync)
        {
            _latestSession = session;
            LastRecognizedText = string.Empty;
        }

        if (capturedTarget is null)
        {
            AppLogger.Warn("语音会话开始时未能锁定目标窗口，识别结果将无法注入", "LocalVoiceInput");
        }
        else
        {
            AppLogger.Info($"语音会话已锁定目标窗口（进程 {capturedTarget.ProcessId}）", "LocalVoiceInput");
        }

        return session;
    }

    /// <summary>
    /// 松手通知先于开始通知被处理时开一轮会话：先把共享缓冲里已录到的音频取成快照，
    /// 再清空缓冲开新一轮。
    ///
    /// 极快一按一松时开始回调晚于结束回调，这一小段音频还留在共享缓冲里；
    /// 若照普通开始流程先清空再取快照，只会取到空音频，整段白白丢掉。
    /// </summary>
    public VoiceInputSession BeginSessionWithReleasedAudio(VoiceTriggerMode triggerMode = VoiceTriggerMode.HoldToTalk)
    {
        ISpeechRecognition? preCaptured = null;
        try
        {
            preCaptured = CaptureAudio();
        }
        catch (Exception ex)
        {
            AppLogger.Error("取走本次语音音频快照失败", ex, "LocalVoiceInput");
        }

        var session = BeginSession(triggerMode);
        session.AdoptReleasedCapture(preCaptured);
        return session;
    }

    /// <summary>
    /// 遥控器松手那一刻的时间戳。
    /// 由界面线程在收到「语音会话结束」时立刻调用，早于派发到后台去识别 ——
    /// 否则统计出来的「排空耗时」里会混进线程池排队的空转，白白吓人。
    /// </summary>
    public void MarkKeyReleased()
    {
        VoiceInputSession? latest;
        lock (_sync) latest = _latestSession;
        if (latest is not null) MarkKeyReleased(latest);
    }

    /// <summary>
    /// 指定会话松手：记下时刻并立刻把本段音频取成快照。
    /// 快照必须在下一轮会话清空共享缓冲之前取走，否则上一句会被清掉或错拿成下一句。
    /// </summary>
    public void MarkKeyReleased(VoiceInputSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        EnsureOwned(session);
        session.MarkReleased();
        session.CaptureIfNeeded();
    }

    /// <summary>
    /// 会话结束：识别本次音频，注入目标窗口，并按配置发送回车。
    /// 返回值如实区分「没识别出来」「识别出来但没打进去」「已上屏」三种结局。
    /// </summary>
    public VoiceInputResult EndSession()
    {
        VoiceInputSession? latest;
        lock (_sync) latest = _latestSession;
        return latest is null
            ? new VoiceInputResult(string.Empty, VoiceInputOutcome.NoSpeech, false)
            : EndSession(latest);
    }

    /// <summary>
    /// 结束指定会话。每个句柄只使用自己锁定的目标和音频快照，
    /// 因此上一句的后台任务晚于下一句开始执行也不会串音或抢窗口。
    /// </summary>
    public VoiceInputResult EndSession(VoiceInputSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        EnsureOwned(session);
        return session.Complete();
    }

    /// <summary>
    /// 作废一轮尚未进入识别的会话（断开、清理或新会话顶掉旧会话时调用）。
    /// 会释放该会话已取走的音频快照，不执行识别与上屏。
    /// </summary>
    public void CancelSession(VoiceInputSession? session)
    {
        if (session is null || !ReferenceEquals(session.Owner, this)) return;
        session.Cancel();
    }

    private void EnsureOwned(VoiceInputSession session)
    {
        if (!ReferenceEquals(session.Owner, this))
        {
            throw new ArgumentException("该语音会话不属于当前语音输入服务。", nameof(session));
        }
    }

    internal static int ElapsedMs(long startTicks, long endTicks) =>
        (int)Math.Round((endTicks - startTicks) * 1000.0 / Stopwatch.Frequency);

    internal ISpeechRecognition? CaptureAudio() => _captureAudio?.Invoke();

    internal void RecordRecognizedText(VoiceInputSession session, string text)
    {
        lock (_sync)
        {
            // 已经开了新一轮会话时不要把上一句的结果写成「最近识别」。
            if (ReferenceEquals(_latestSession, session))
            {
                LastRecognizedText = text;
            }
        }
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

    internal (VoiceInputResult Result, int DecodeMs, int InjectMs) RecognizeAndInsert(VoiceInputSession session)
    {
        string text;
        SpeechEmptyReason emptyReason = SpeechEmptyReason.None;
        bool faultedAtRecognition = false;
        ISpeechRecognition? capture = null;
        long decodeStart = Stopwatch.GetTimestamp();
        var plan = SpeechPersonalization.Current.Plan(session.Scene);

        try
        {
            if (_captureAudio is not null)
            {
                capture = session.TakeCaptureForRecognition();
                if (capture is not null)
                {
                    text = capture.Recognize(plan.Terms);
                    emptyReason = capture.EmptyReason;
                    faultedAtRecognition = capture.IsFaulted;
                }
                else
                {
                    // 快照取不到（引擎未挂上等）：退回旧接口，与原先行为一致。
                    text = _recognize();
                    emptyReason = _emptyReason?.Invoke() ?? SpeechEmptyReason.None;
                }
            }
            else
            {
                text = _recognize();
                emptyReason = _emptyReason?.Invoke() ?? SpeechEmptyReason.None;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("语音识别调用失败", ex, "LocalVoiceInput");
            RecordRecognizedText(session, string.Empty);
            return (
                new VoiceInputResult(
                    string.Empty,
                    IsNativeFault(ex) ? VoiceInputOutcome.RecognizerFailed : VoiceInputOutcome.NoSpeech,
                    false),
                ElapsedMs(decodeStart, Stopwatch.GetTimestamp()), 0);
        }
        finally
        {
            capture?.Dispose();
        }

        text = plan.Apply(text);
        int decodeMs = ElapsedMs(decodeStart, Stopwatch.GetTimestamp());
        RecordRecognizedText(session, text);

        if (string.IsNullOrWhiteSpace(text))
        {
            // 引擎崩过之后每次都会「很快返回空」，这不叫没听清，叫引擎坏了。
            if (faultedAtRecognition || _recognizerFaulted?.Invoke() == true)
            {
                AppLogger.Warn("语音识别结果为空，但引擎已报故障，按引擎出错处理", "LocalVoiceInput");
                return (new VoiceInputResult(string.Empty, VoiceInputOutcome.RecognizerFailed, false, emptyReason), decodeMs, 0);
            }

            AppLogger.Info("语音识别结果为空，不执行注入", "LocalVoiceInput");
            return (new VoiceInputResult(string.Empty, VoiceInputOutcome.NoSpeech, false, emptyReason), decodeMs, 0);
        }

        bool latest;
        lock (_sync) latest = ReferenceEquals(_latestSession, session);
        if (latest) SpeechPersonalization.Current.Remember(text, session.Scene);
        AppLogger.Info($"听写场景={session.Scene}，优先词数={plan.Terms.Length}", "LocalVoiceInput");
        // 只记长度不记内容：转写文本属于用户口述内容，写进日志就会随「复制诊断」外泄。
        AppLogger.Info($"语音识别完成，共 {text.Length} 字", "LocalVoiceInput");

        VoiceDelivery delivery;
        long injectStart = Stopwatch.GetTimestamp();
        try
        {
            delivery = _inserter.InsertVoiceText(text, session.Target, session.ClipboardSequence);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"文字注入出错：{ex.GetType().Name}", "LocalVoiceInput");
            delivery = new(false, VoiceFallbackStatus.Failed);
        }

        if (!delivery.Inserted)
        {
            int failedInjectMs = ElapsedMs(injectStart, Stopwatch.GetTimestamp());
            AppLogger.Warn($"文字注入未成功，兜底={delivery.Fallback}，共 {text.Length} 字", "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.InsertFailed, false)
            {
                Fallback = delivery.Fallback,
                CopiedSequence = delivery.CopiedSequence
            }, decodeMs, failedInjectMs);
        }

        AppLogger.Info(delivery.DirectTyped
            ? $"已向目标窗口直接输入文字，共 {text.Length} 字"
            : $"已向目标窗口发送粘贴指令，共 {text.Length} 字", "LocalVoiceInput");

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
            if (session.Target == null || !_inserter.IsTargetActive(session.Target) || !_sendEnter())
            {
                AppLogger.Warn("已发出粘贴指令，回车键未发出", "LocalVoiceInput");
                return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, false) { EnterExpected = true }, decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
            }

            AppLogger.Info("已发送回车", "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, true) { EnterExpected = true }, decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
        }
        catch (Exception ex)
        {
            // 文字已经上屏，回车失败不影响主流程，但必须让用户知道。
            AppLogger.Warn($"已发出粘贴指令，回车失败：{ex.GetType().Name}", "LocalVoiceInput");
            return (new VoiceInputResult(text, VoiceInputOutcome.Inserted, false) { EnterExpected = true }, decodeMs, ElapsedMs(injectStart, Stopwatch.GetTimestamp()));
        }
    }
}

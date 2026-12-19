// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using RemoteBuddy.Core.Bluetooth;
using RemoteBuddy.Core.Diagnostics;

namespace RemoteBuddy.Platform.Windows.Audio;

/// <summary>
/// 本地语音识别引擎的配置。
/// </summary>
public sealed class LocalSpeechRecognizerOptions
{
    /// <summary>
    /// 模型所在目录。目录内应包含编码器、解码器、连接网络与词表四个文件。
    /// </summary>
    public required string ModelDirectory { get; init; }

    /// <summary>
    /// 推理线程数。实测 4 线程在本机已远超实时，无需占用显卡。
    /// </summary>
    public int NumThreads { get; init; } = 4;

    /// <summary>
    /// 热词列表。留空表示不启用热词。
    /// 启用热词会自动把解码方式切换为改进束搜索——贪心搜索不支持热词，这是引擎的硬限制。
    /// </summary>
    public IReadOnlyList<string> Hotwords { get; init; } = [];

    /// <summary>
    /// 热词提权分值。默认 1.5，通常 2 到 4 即可明显生效；过高会误伤正常语句。
    /// </summary>
    public float HotwordsScore { get; init; } = 3.0f;

    /// <summary>
    /// 原生解码崩溃时的通知。引擎自身没法重建自己（模型路径、热词都在上层），
    /// 只能喊一声，由装载它的人换一个新的上来。
    ///
    /// 回调发生在解码线程上，实现方不要在里面做耗时的事。
    /// </summary>
    public Action? OnFaulted { get; init; }
}

/// <summary>
/// 本地语音识别引擎。
///
/// 负责把遥控器解码后的 16kHz 单声道 16 位音频整段转成文字。
/// 音频在会话期间累积，松手后一次性识别——不做边说边出字，
/// 因为流式上屏会抖动改字、分散注意力，且准确率更低。
/// </summary>
public sealed class LocalSpeechRecognizer : IDisposable
{
    private const string EncoderFile = "encoder-epoch-99-avg-1.int8.onnx";
    private const string DecoderFile = "decoder-epoch-99-avg-1.onnx";
    private const string JoinerFile = "joiner-epoch-99-avg-1.int8.onnx";
    private const string TokensFile = "tokens.txt";

    /// <summary>音频采样率。写入端与模型都固定 16kHz，没有第二个值。</summary>
    private const int SampleRate = 16000;

    /// <summary>
    /// 单次送进原生解码器的音频上限（秒）。
    ///
    /// 真机日志里三次 <c>SEHException @ Decode</c> 的会话时长是 73.8 / 46.4 / 50.3 秒，
    /// 而 30 秒以内的 116 次一次都没崩 —— 原生层对单次输入长度是有上限的。
    /// 原来是「整段一次塞」：说得越久越容易炸，而且一炸之后句柄就废了。
    /// 现在按 20 秒切片分别解码，单次输入恒在安全范围内。
    /// </summary>
    internal const int MaxChunkSeconds = 20;

    private const int ChunkSamples = SampleRate * MaxChunkSeconds;

    private readonly object _gate = new();

    /// <summary>
    /// 解码锁。和 <see cref="_gate"/> 分开是有原因的：<see cref="_gate"/> 在音频帧路径上
    /// 一帧一拿，解码要几十毫秒，两者共用一把锁会把收音频卡住。
    /// 它的另一个职责是让「释放原生句柄」和「正在解码」互斥 —— 见 <see cref="Dispose"/>。
    /// </summary>
    private readonly object _decodeGate = new();
    private readonly List<float> _buffer = new(16000 * 30);
    private SherpaOnnx.OfflineRecognizer? _recognizer;
    private bool _disposed;

    /// <summary>
    /// 正在解码的线程数。热词重载会在解码途中把旧引擎换掉，
    /// 若无条件释放原生句柄，正在跑的那次解码就是 SEH 崩溃（真机上已经崩过两次）。
    /// 现在改成：有人还在用就只打标记，最后一个用完的人负责释放。
    /// </summary>
    private int _activeRecognitions;

    /// <summary>原生解码崩过没有。崩过之后这个句柄就不该再用了。</summary>
    private int _faulted;

    /// <summary>故障通知只发一次：一次会话里崩一段和崩三段，对上层是同一件事。</summary>
    private int _faultNotified;

    private readonly Action? _onFaulted;
    private readonly QwenSpeechClient? _qwen;

    public LocalSpeechRecognizer(LocalSpeechRecognizerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _onFaulted = options.OnFaulted;

        string encoder = Path.Combine(options.ModelDirectory, EncoderFile);
        string decoder = Path.Combine(options.ModelDirectory, DecoderFile);
        string joiner = Path.Combine(options.ModelDirectory, JoinerFile);
        string tokens = Path.Combine(options.ModelDirectory, TokensFile);

        foreach (string required in new[] { encoder, decoder, joiner, tokens })
        {
            if (!File.Exists(required))
            {
                throw new FileNotFoundException($"模型文件缺失：{required}", required);
            }
        }

        var config = new SherpaOnnx.OfflineRecognizerConfig();
        config.ModelConfig.Transducer.Encoder = encoder;
        config.ModelConfig.Transducer.Decoder = decoder;
        config.ModelConfig.Transducer.Joiner = joiner;
        config.ModelConfig.Tokens = tokens;
        config.ModelConfig.NumThreads = Math.Max(1, options.NumThreads);
        config.ModelConfig.Debug = 0;

        bool useHotwords = options.Hotwords.Count > 0;
        if (useHotwords)
        {
            // 引擎硬限制：只有改进束搜索支持热词，贪心搜索会完全忽略热词。
            config.DecodingMethod = "modified_beam_search";

            // ★ 不要设置 ModelingUnit。实测两条自动转码路径都不可用：
            //   · "bpe"      要求词表是「词元 分数」两列，而 bpe.model 是 sentencepiece 二进制格式，
            //                 手工导出两列后引擎能加载，但热词完全不生效；
            //   · "cjkchar"  按裸单字切分，而词表里裸汉字有 0 条（4000 条汉字全带 ▁），直接报错。
            // 所以热词必须由 SpeechVocabulary 自行编码后写入文件。
            var vocabulary = SpeechVocabulary.Load(options.ModelDirectory);
            config.HotwordsFile = WriteHotwordsFile(options.Hotwords, vocabulary);
            config.HotwordsScore = options.HotwordsScore;
        }
        else
        {
            config.DecodingMethod = "greedy_search";
        }

        var recognizer = new SherpaOnnx.OfflineRecognizer(config);
        try
        {
            // 原生库打不开模型时，托管构造函数仍可能成功，直到读取结果才抛异常。
            // 用独立的静音流走完解码和结果读取，不接触遥控器的录音缓冲。
            _ = DecodeOnce(recognizer, new float[SampleRate]);
        }
        catch (Exception ex)
        {
            recognizer.Dispose();
            throw new InvalidOperationException("离线语音引擎未能完成启动自检，请检查模型文件和路径。", ex);
        }
        _recognizer = recognizer;
        HotwordsEnabled = useHotwords;
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "qwen-worker.py")))
            _qwen = new QwenSpeechClient(options.Hotwords);
    }

    /// <summary>
    /// 热词是否已启用。启用时解码方式为改进束搜索。
    /// </summary>
    public bool HotwordsEnabled { get; }

    /// <summary>
    /// 当前已累积的音频时长（秒）。
    /// </summary>
    public double BufferedSeconds
    {
        get { lock (_gate) return _buffer.Count / 16000.0; }
    }

    /// <summary>
    /// 测试用：现在有几路解码在跑。给竞态用例留一个「确实正在解码」的判据，
    /// 免得靠 Sleep 猜时机。
    /// </summary>
    internal int ActiveRecognitions => Volatile.Read(ref _activeRecognitions);

    /// <summary>
    /// 追加一段解码后的音频。样本为 16 位有符号整数，采样率固定 16kHz 单声道。
    /// </summary>
    public void Append(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            for (int i = 0; i < samples.Length; i++)
            {
                _buffer.Add(samples[i] / 32768.0f);
            }
        }
    }

    /// <summary>
    /// 清空已累积的音频，用于开始新一轮说话。
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _buffer.Clear();
        }
    }

    /// <summary>
    /// 对已累积的音频做一次性识别，返回识别文字并清空缓冲。
    /// 音频为空或过短时返回空字符串。
    /// </summary>
    public string Recognize()
    {
        using var snapshot = CaptureRecognition();
        return snapshot.Recognize();
    }

    /// <summary>
    /// 把当前缓冲里的音频原样取成一份独立快照并清空实时缓冲，但暂不解码。
    ///
    /// 松手那一刻调用它：此后新会话开始 / 清空 / 追加音频都碰不到这份快照，
    /// 后台解码晚几秒开始也不会识别成别人的话。
    /// </summary>
    public ISpeechRecognition CaptureRecognition()
    {
        float[]? samples = null;
        SherpaOnnx.OfflineRecognizer? recognizer = null;
        SpeechEmptyReason earlyReason = SpeechEmptyReason.None;
        bool faulted;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // 引擎崩过一次之后句柄就不可用了，再送只会重复崩。
            // 上层看到这个空结果 + 「引擎故障」就会去重建，不是当成用户没说话。
            faulted = IsFaulted;
            if (faulted)
            {
                _buffer.Clear();
                earlyReason = SpeechEmptyReason.NoEngine;
            }
            else if (_buffer.Count < 1600)
            {
                // 少于 0.1 秒的音频几乎必然是误触，不送进模型。
                // 与旧实现一致：极短缓冲不清空，让它自然失效即可。
                earlyReason = SpeechEmptyReason.TooShort;
            }
            else if (_recognizer is null)
            {
                earlyReason = SpeechEmptyReason.NoEngine;
            }
            else
            {
                samples = _buffer.ToArray();
                _buffer.Clear();
                recognizer = _recognizer;

                // 先登记再解码：登记发生在锁内，Dispose 也看这个计数，
                // 所以「登记之后被 Dispose」不会释放到正在使用的句柄。
                _activeRecognitions++;
            }
        }

        if (samples is null)
        {
            LastEmptyReason = earlyReason;
            return new EmptySpeechRecognition(earlyReason, faulted);
        }

        return new CapturedSpeechRecognition(this, recognizer!, samples);
    }

    /// <summary>没拿到任何音频时返回的空快照，只携带原因。</summary>
    private sealed class EmptySpeechRecognition(SpeechEmptyReason reason, bool faulted) : ISpeechRecognition
    {
        public SpeechEmptyReason EmptyReason { get; } = reason;

        public bool IsFaulted { get; } = faulted;

        public string Recognize() => string.Empty;

        public void Dispose() { }
    }

    /// <summary>
    /// 已经从实时缓冲摘出来的一段音频。解码串行在 <see cref="_decodeGate"/> 上，
    /// 无论识别成功、异常还是中途放弃，都必须把占用登记还回去。
    /// </summary>
    private sealed class CapturedSpeechRecognition(
        LocalSpeechRecognizer owner,
        SherpaOnnx.OfflineRecognizer recognizer,
        float[] samples) : ISpeechRecognition
    {
        private int _released;
        private int _recognized;
        private string? _text;
        private SpeechEmptyReason _emptyReason;
        private bool _faulted;

        public SpeechEmptyReason EmptyReason => _emptyReason;

        public bool IsFaulted => _faulted;

        public string Recognize() => Recognize([]);

        public string Recognize(IReadOnlyList<string> preferredTerms)
        {
            if (Interlocked.Exchange(ref _recognized, 1) != 0)
            {
                return _text ?? string.Empty;
            }

            try
            {
                string text;
                // 同一个引擎同时只跑一路解码。原本这里是裸调用，两路进来就是未定义行为。
                lock (owner._decodeGate)
                {
                    text = owner.DecodeInChunks(recognizer, samples, preferredTerms);
                }

                _faulted = owner.IsFaulted;
                // 空结果的两种来源必须分开：静音是采集的锅，没吐出字是模型的锅。
                // 崩过的那一段不算「没听清」—— 那时报告的是引擎状态，不是用户的口齿。
                _emptyReason = text.Length > 0
                    ? SpeechEmptyReason.None
                    : _faulted ? SpeechEmptyReason.NoEngine
                    : IsEssentiallySilent(samples) ? SpeechEmptyReason.TooQuiet
                    : SpeechEmptyReason.NoTranscript;
                owner.LastEmptyReason = _emptyReason;
                _text = text;
                return text;
            }
            finally
            {
                ReleaseOnce();
            }
        }

        public void Dispose() => ReleaseOnce();

        private void ReleaseOnce()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseRecognition();
            }
        }
    }

    /// <summary>
    /// 按 <see cref="MaxChunkSeconds"/> 切片逐段解码，按顺序拼起来。
    ///
    /// 中途某一段把原生层崩掉时，已经解出来的字照旧返回 —— 用户说了一分钟，
    /// 前面几十秒的内容没道理跟着一起丢。故障标记同步置上，上层据此重建引擎。
    /// </summary>
    private string DecodeInChunks(SherpaOnnx.OfflineRecognizer recognizer, float[] samples, IReadOnlyList<string> preferredTerms)
    {
        if (samples.Length <= ChunkSamples)
        {
            try
            {
                return DecodePreferred(recognizer, samples, preferredTerms);
            }
            catch (Exception ex) when (IsNativeFault(ex))
            {
                MarkFaulted(ex, samples.Length / (double)SampleRate);
                return string.Empty;
            }
        }

        var text = new StringBuilder(samples.Length / 3);
        foreach ((int offset, int length) in ChunkPlan(samples.Length))
        {
            try
            {
                text.Append(DecodePreferred(recognizer, samples.AsSpan(offset, length).ToArray(), preferredTerms));
            }
            catch (Exception ex) when (IsNativeFault(ex))
            {
                MarkFaulted(ex, offset / (double)SampleRate);
                break;
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// 把总样本数切成若干段（偏移 + 长度），每段不超过 <see cref="MaxChunkSeconds"/> 秒。
    /// 单独抽出来是因为这段切分是纯算术，能脱离模型直接验边界。
    /// </summary>
    internal static IEnumerable<(int Offset, int Length)> ChunkPlan(int totalSamples)
    {
        for (int offset = 0; offset < totalSamples; offset += ChunkSamples)
        {
            yield return (offset, Math.Min(ChunkSamples, totalSamples - offset));
        }
    }

    private string DecodePreferred(SherpaOnnx.OfflineRecognizer recognizer, float[] samples, IReadOnlyList<string> preferredTerms)
    {
        if (_qwen != null && !IsEssentiallySilent(samples))
        {
            string text = NormalizeRecognizedText(_qwen.TryDecode(samples, preferredTerms));
            if (text.Length > 0) return text;
        }
        return DecodeOnce(recognizer, samples);
    }

    private static string DecodeOnce(SherpaOnnx.OfflineRecognizer recognizer, float[] samples)
    {
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(SampleRate, samples);
        recognizer.Decode(stream);
        return NormalizeRecognizedText(stream.Result.Text);
    }

    /// <summary>
    /// 异常链里有没有原生层崩溃。sherpa-onnx 的 <c>Decode</c> 抛的就是 SEHException。
    /// </summary>
    private static bool IsNativeFault(Exception? error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            if (current is SEHException) return true;
        }

        return false;
    }

    /// <summary>标记故障并通知一次。之后这个实例只会返回空，直到被换掉。</summary>
    private void MarkFaulted(Exception error, double atSecond)
    {
        Volatile.Write(ref _faulted, 1);
        AppLogger.Error(
            $"语音解码原生崩溃（第 {atSecond:F1} 秒处），这个引擎不再使用，等上层重建",
            error,
            "SpeechRecognizer");

        if (Interlocked.Exchange(ref _faultNotified, 1) == 1) return;

        try
        {
            _onFaulted?.Invoke();
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"故障通知回调抛错：{ex.Message}", "SpeechRecognizer");
        }
    }

    /// <summary>
    /// 引擎是否已经崩过。崩过之后本实例的所有识别都返回空。
    /// 上层读它来判断「空结果」是引擎的锅还是用户没说话。
    /// </summary>
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;

    /// <summary>
    /// 测试用：把引擎摆成「已经崩过」的样子。真崩一次要长音频加运气，不可控，
    /// 而「崩了之后不许再说没听清」这条逻辑必须有测试兜住。
    /// </summary>
    internal void MarkFaultedForTest() => Volatile.Write(ref _faulted, 1);


    /// <summary>
    /// 这一段音频是不是基本没声音。
    ///
    /// 门限取 200（约 -44 dBFS）：正常说话的均方根在 1000 以上，底噪通常低于 60。
    /// 宁可把有声音的段判成「没听清」，也不要把用户真说的话报成「没说话」——
    /// 后者会让人以为麦克风坏了。
    /// </summary>
    internal static bool IsEssentiallySilent(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return true;

        // 每 8 个样本取一个就够：语音的过零点远多于 8，抽样不影响判定，只省 8 倍算力。
        double sumSquares = 0;
        int counted = 0;
        for (int i = 0; i < samples.Length; i += 8)
        {
            double value = samples[i];
            sumSquares += value * value;
            counted++;
        }

        double rms = Math.Sqrt(sumSquares / counted) * 32768.0;
        return rms < 200.0;
    }

    /// <summary>
    /// 上一次识别为空的原因。有文字时是 <see cref="SpeechEmptyReason.None"/>。
    /// 由 App 层读出来写进会话摘要，用来把白说率拆开。
    /// </summary>
    public SpeechEmptyReason LastEmptyReason { get; private set; } = SpeechEmptyReason.None;

    /// <summary>解码结束。若这期间有人要求销毁，由最后一个退出的人释放原生句柄。</summary>
    private void ReleaseRecognition()
    {
        SherpaOnnx.OfflineRecognizer? pending = null;
        lock (_gate)
        {
            _activeRecognitions--;
            if (_activeRecognitions <= 0 && _disposed)
            {
                pending = _recognizer;
                _recognizer = null;
            }
        }

        if (pending is not null)
        {
            lock (_decodeGate) { _qwen?.Dispose(); pending.Dispose(); }
        }
    }

    /// <summary>
    /// 把识别结果整理成适合直接上屏的形态。
    ///
    /// 这个模型是中文优先的，输出里带了三处「中文模式」的痕迹，直接上屏很难看：
    ///
    /// 一、空格按中文习惯撒。sherpa 把词首标记「▁」翻成空格，于是英文被拆开后
    ///     每个片段之间都有空格（实测「合并到 M C P 的一个服务」），中文与英文之间
    ///     也塞着空格（实测「那个 wifi 好像」）。上屏规则：
    ///       · 英文单词之间留**一个**半角空格，恢复正常英文写法（this is my text）；
    ///         早先版本改成用逗号分隔，实测直接毁掉整句英文 —— 用户反馈见议题 IL2G7Z，
    ///         逗号只适合「中文句子里夹一个英文词」，不适合成句的英文；
    ///       · 连续三个以上的单字母视作一个缩写词，直接拼起来（M C P → MCP）；
    ///       · 中文与英文之间不加任何分隔（那个wifi好像）；
    ///       · 英文标点后面留一个空格（hello, world），中文标点两侧不留（哈哈，再见）。
    ///
    /// 二、数字用汉字读法（「八幺幺八」「一百二十三」）。上屏改用阿拉伯数字，
    ///     但只动「像编号或数值」的串，避免误伤普通词语：
    ///       · 带位值单位（十百千万亿）的，四字以上才转；
    ///       · 逐位读法（幺、二零二六）的，三字以上才转；
    ///       · 于是「礼拜二」「第一种」「十四五」「十有八九」都不会被改。
    ///
    /// 三、中文标点后面多余的半角空格，以及句末的句号。句号留在末尾是多余噪声；
    ///     问号与叹号承载语气，保留。
    /// </summary>
    internal static string NormalizeRecognizedText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        IReadOnlyList<TextAtom> atoms = SplitAtoms(ModelVersionFormatter.Format(raw.Trim()));

        var sb = new StringBuilder(raw.Length);
        int index = 0;
        while (index < atoms.Count)
        {
            TextAtom atom = atoms[index];

            if (atom.Kind == TextAtomKind.Latin)
            {
                // 收集被空白串起来的英文片段，整串交给同一套规则决定分隔方式。
                var words = new List<string> { atom.Text };
                int next = index + 1;
                while (next + 1 < atoms.Count
                       && atoms[next].Kind == TextAtomKind.Whitespace
                       && atoms[next + 1].Kind == TextAtomKind.Latin)
                {
                    words.Add(atoms[next + 1].Text);
                    next += 2;
                }

                AppendLatinRun(sb, words);
                index = next;
                continue;
            }

            // 空白只剩两种下场：被拉丁组内部消化，或者在这里直接丢掉。
            // 唯一的例外是英文标点后面那个空格 —— hello, world 要读得出来是两句词。
            if (atom.Kind == TextAtomKind.Whitespace)
            {
                if (KeepsSpaceAfterAsciiPunctuation(atoms, index)) sb.Append(' ');
            }
            else
            {
                sb.Append(atom.Text);
            }

            index++;
        }

        string text = sb.ToString();

        // 句末句号只删一次，且只删紧贴末尾的那一个。
        // 省略号（……）由两个「…」组成，不在此列 —— 它不是句号。
        if (text.EndsWith('。')) text = text[..^1];

        return text;
    }

    /// <summary>
    /// 这一处空白要不要换成一个半角空格。
    ///
    /// 只认一种情况：前面是英文标点、后面紧跟英文单词（hello, world）。
    /// 中文标点两侧一律不留空（哈哈， 再见 → 哈哈，再见），
    /// 中文与英文之间也不留（那个 wifi → 那个wifi）。
    /// </summary>
    private static bool KeepsSpaceAfterAsciiPunctuation(IReadOnlyList<TextAtom> atoms, int index)
    {
        int next = index + 1;
        while (next < atoms.Count && atoms[next].Kind == TextAtomKind.Whitespace) next++;
        if (next >= atoms.Count || atoms[next].Kind != TextAtomKind.Latin) return false;

        int previous = index - 1;
        while (previous >= 0 && atoms[previous].Kind == TextAtomKind.Whitespace) previous--;
        if (previous < 0 || atoms[previous].Kind != TextAtomKind.Other) return false;

        string text = atoms[previous].Text;
        return text.Length == 1 && text[0] is ',' or '.' or '?' or '!' or ';' or ':' or ')' or ']';
    }

    /// <summary>
    /// 输出一串被空白隔开的英文片段。
    ///
    /// 单词之间补回一个半角空格，这是英文的正常写法；连续三个以上的单字母
    /// 视作一个缩写词，直接拼起来（M C P → MCP）。
    /// </summary>
    private static void AppendLatinRun(StringBuilder sb, IReadOnlyList<string> words)
    {
        if (words.Count == 1)
        {
            sb.Append(words[0]);
            return;
        }

        bool isAcronym = words.Count >= 3
            && words.All(word => word.Length == 1 && char.IsAsciiLetter(word[0]));

        for (int i = 0; i < words.Count; i++)
        {
            if (i > 0 && !isAcronym) sb.Append(' ');
            sb.Append(words[i]);
        }
    }

    private enum TextAtomKind
    {
        Latin,
        Cjk,
        Other,
        Whitespace,
    }

    private readonly record struct TextAtom(TextAtomKind Kind, string Text);

    /// <summary>
    /// 把文本切成「拉丁片段 / 中日韩字 / 其他符号 / 空白」四类原子。
    /// 汉字片段在这里顺手做一遍数字读法转换。
    /// </summary>
    private static IReadOnlyList<TextAtom> SplitAtoms(string raw)
    {
        var atoms = new List<TextAtom>(raw.Length);
        int index = 0;

        while (index < raw.Length)
        {
            char c = raw[index];
            int start = index;

            if (char.IsWhiteSpace(c))
            {
                while (index < raw.Length && char.IsWhiteSpace(raw[index])) index++;
                atoms.Add(new TextAtom(TextAtomKind.Whitespace, raw[start..index]));
            }
            else if (IsLatinChar(c))
            {
                while (index < raw.Length && IsLatinChar(raw[index])) index++;
                atoms.Add(new TextAtom(TextAtomKind.Latin, raw[start..index]));
            }
            else if (IsCjkChar(c))
            {
                while (index < raw.Length && IsCjkChar(raw[index])) index++;
                atoms.Add(new TextAtom(TextAtomKind.Cjk, ConvertChineseNumerals(raw[start..index])));
            }
            else
            {
                while (index < raw.Length
                       && !char.IsWhiteSpace(raw[index])
                       && !IsLatinChar(raw[index])
                       && !IsCjkChar(raw[index])) index++;
                atoms.Add(new TextAtom(TextAtomKind.Other, raw[start..index]));
            }
        }

        return atoms;
    }

    /// <summary>拉丁字母与 ASCII 数字算一类，分词时整体看待。</summary>
    private static bool IsLatinChar(char c) => char.IsAsciiLetter(c) || char.IsAsciiDigit(c);

    /// <summary>汉字、假名与兼容字形。</summary>
    private static bool IsCjkChar(char c) => c is
        (>= '\u3400' and <= '\u4DBF')
        or (>= '\u4E00' and <= '\u9FFF')
        or (>= '\u3040' and <= '\u30FF')
        or (>= '\uF900' and <= '\uFAFF');

    /// <summary>
    /// 把汉字片段里的数字读法换成阿拉伯数字，非数字部分原样保留。
    /// 判定规则见 <see cref="TryConvertNumeralSegment"/>。
    /// </summary>
    private static string ConvertChineseNumerals(string run)
    {
        var sb = new StringBuilder(run.Length);
        int index = 0;

        while (index < run.Length)
        {
            if (!IsChineseNumeral(run[index]))
            {
                sb.Append(run[index]);
                index++;
                continue;
            }

            int start = index;
            while (index < run.Length && IsChineseNumeral(run[index])) index++;

            string segment = run[start..index];
            sb.Append(TryConvertNumeralSegment(segment) ?? segment);
        }

        return sb.ToString();
    }

    /// <summary>
    /// 尝试把一段数字汉字转成阿拉伯数字。拿不准就返回 null，保持原样。
    ///
    /// 两档规则，都是为了不误伤普通词语：
    /// · 带位值单位（十百千万亿）的读法歧义大（「一百五」既可能指 150 也可能指 105），
    ///   只转四字以上；「十四五」「十有八九」因此保持原样。
    /// · 逐位读法（幺、二零二六）歧义小，但至少三字才当编号，
    ///   否则「礼拜二」「第一种」都会被改成数字。
    /// </summary>
    private static string? TryConvertNumeralSegment(string segment)
    {
        bool hasPlaceUnit = segment.Any(c => c is '十' or '百' or '千' or '万' or '亿');

        if (hasPlaceUnit)
        {
            if (segment.Length < 4) return null;
            long value = ParsePlaceValueNumber(segment);
            return value < 0 ? null : value.ToString(CultureInfo.InvariantCulture);
        }

        if (segment.Length < 3) return null;

        var digits = new StringBuilder(segment.Length);
        foreach (char c in segment)
        {
            int digit = ChineseDigitValue(c);
            if (digit < 0) return null;
            digits.Append((char)('0' + digit));
        }

        return digits.ToString();
    }

    /// <summary>按位值读法解析（一百二十三、一万二千）。失败返回 -1。</summary>
    private static long ParsePlaceValueNumber(string segment)
    {
        long total = 0;     // 「万」「亿」以上已累计的部分
        long section = 0;   // 当前「万」以内的段
        long current = 0;   // 等待乘单位的数字

        foreach (char c in segment)
        {
            int digit = ChineseDigitValue(c);
            if (digit >= 0)
            {
                current = digit;
                continue;
            }

            switch (c)
            {
                case '十':
                    section += (current == 0 ? 1 : current) * 10;
                    current = 0;
                    break;
                case '百':
                    section += (current == 0 ? 1 : current) * 100;
                    current = 0;
                    break;
                case '千':
                    section += (current == 0 ? 1 : current) * 1000;
                    current = 0;
                    break;
                case '万':
                    total += (section + current) * 10_000;
                    section = 0;
                    current = 0;
                    break;
                case '亿':
                    total = (total + section + current) * 100_000_000;
                    section = 0;
                    current = 0;
                    break;
                default:
                    return -1;
            }
        }

        return total + section + current;
    }

    /// <summary>是否属于数字汉字（含读法里的「幺」与「两」）。</summary>
    private static bool IsChineseNumeral(char c) => c is
        '零' or '〇' or '一' or '幺' or '二' or '两' or '三' or '四' or
        '五' or '六' or '七' or '八' or '九' or '十' or '百' or '千' or '万' or '亿';

    /// <summary>单个数字汉字的数值；不是数字时返回 -1。</summary>
    private static int ChineseDigitValue(char c) => c switch
    {
        '零' or '〇' => 0,
        '一' or '幺' => 1,
        '二' or '两' => 2,
        '三' => 3,
        '四' => 4,
        '五' => 5,
        '六' => 6,
        '七' => 7,
        '八' => 8,
        '九' => 9,
        _ => -1,
    };

    /// <summary>
    /// 累积音频后立即识别，不清空缓冲之外的状态。用于调试与测试。
    /// </summary>
    public string RecognizeSamples(ReadOnlySpan<short> samples)
    {
        Append(samples);
        return Recognize();
    }

    /// <summary>
    /// 把热词按模型词表编码成引擎能识别的词元序列。
    ///
    /// 引擎的两条「自动转码」路径都不可用（详见 SpeechVocabulary 的说明），
    /// 所以必须自己切。切不出来的词直接丢弃——宁可少一个热词，
    /// 也不能把非法路径写进热词文件污染正常语句。
    /// </summary>
    internal static IReadOnlyList<string> EncodeHotwords(
        IEnumerable<string> hotwords,
        SpeechVocabulary vocabulary)
    {
        var encoded = new List<string>();

        foreach (string word in hotwords)
        {
            if (string.IsNullOrWhiteSpace(word)) continue;

            string? tokens = vocabulary.Encode(word.Trim());
            if (!string.IsNullOrEmpty(tokens))
            {
                encoded.Add(tokens);
            }
        }

        return encoded;
    }

    /// <summary>
    /// 从 tokens.txt 读取词表（只取词元列）。
    /// </summary>
    internal static SpeechVocabulary LoadVocabulary(string tokensPath) =>
        SpeechVocabulary.FromTokensFile(tokensPath);

    private static string WriteHotwordsFile(IReadOnlyList<string> hotwords, SpeechVocabulary vocabulary)
    {
        string path = Path.Combine(Path.GetTempPath(), "remote-buddy-hotwords.txt");
        File.WriteAllLines(path, EncodeHotwords(hotwords, vocabulary));
        return path;
    }

    /// <summary>
    /// 销毁。有人在解码时不立刻释放原生句柄，只打标记 —— 那次解码跑完后由
    /// <see cref="ReleaseRecognition"/> 收尾。这是修 SEH 崩溃的关键：
    /// 热词重载会「新建引擎 → 替换 → Dispose 旧引擎」，旧引擎此刻可能正在解码。
    ///
    /// 注意这套语义是同步的：真到要释放时会等解码跑完。UI 线程上调用请丢给后台，
    /// 否则会卡住界面（App 层热词重载已经这么做了）。
    /// </summary>
    public void Dispose()
    {
        SherpaOnnx.OfflineRecognizer? pending = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _buffer.Clear();

            if (_activeRecognitions <= 0)
            {
                pending = _recognizer;
                _recognizer = null;
            }
        }

        if (pending is not null)
        {
            lock (_decodeGate) { _qwen?.Dispose(); pending.Dispose(); }
        }
    }
}

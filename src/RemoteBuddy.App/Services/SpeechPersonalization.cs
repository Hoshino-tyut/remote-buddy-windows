using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RemoteBuddy.App.Services;

public enum SpeechScene { General, Coding, Notes, Chat, GitHub }
public sealed record LearnedCorrection(string From, string To, SpeechScene? Scene);
public sealed record LastDictation(string Text, SpeechScene Scene);
internal sealed record SpeechProfile(bool Dynamic, bool Learning, LearnedCorrection[] Rules)
{
    internal static readonly SpeechProfile Default = new(true, true, []);
}

internal static partial class SceneVocabulary
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder title, int count);

    public static SpeechScene Capture(CommonPhraseTarget? target)
    {
        if (target == null || target.ProcessId == 0) return SpeechScene.General;
        try
        {
            using var p = Process.GetProcessById((int)target.ProcessId);
            string exe = p.ProcessName.ToLowerInvariant();
            if (exe is "chrome" or "msedge" or "firefox" or "brave" or "zen" or "vivaldi")
            {
                var title = new StringBuilder(512);
                GetWindowText(target.WindowHandle, title, title.Capacity);
                return Resolve(exe, title.ToString());
            }
            return Resolve(exe, "");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return SpeechScene.General;
        }
    }

    internal static SpeechScene Resolve(string exe, string title) => exe.ToLowerInvariant() switch
    {
        "orca" or "codex" or "code" or "code - insiders" or "cursor" or "devenv" or "qoder" or "dsh"
            or "chatgpt" or "claude" or "deepseek-harness" or "windsurf" => SpeechScene.Coding,
        "obsidian" or "notion" or "typora" => SpeechScene.Notes,
        "wechat" or "weixin" or "qq" or "tim" or "telegram" => SpeechScene.Chat,
        "githubdesktop" or "github" => SpeechScene.GitHub,
        "chrome" or "msedge" or "firefox" or "brave" or "zen" or "vivaldi" when GitHubTitle().IsMatch(title) => SpeechScene.GitHub,
        _ => SpeechScene.General
    };

    [GeneratedRegex(@"(?:^|[\s·\-|/])GitHub(?:$|[\s·\-|/:])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTitle();

    internal static string[] For(SpeechScene scene) => scene switch
    {
        SpeechScene.Coding => ["Orca", "Codex", "MiniMax Code", "GPT-6.3 Astra", "Claude Fable 5.2", "DeepSeek v4.1 Flash 1214",
            "Qwen3-ASR", "GitHub", "API", "WPF", "ViewModel", "前端", "后端", "接口", "剪贴板", "推理", "部署", "回滚"],
        SpeechScene.Notes => ["Obsidian", "Markdown", "双向链接", "知识库", "项目收集箱", "笔记", "标签", "引用", "大纲", "待办"],
        SpeechScene.Chat => ["微信", "朋友圈", "群聊", "语音消息", "收到", "没关系", "等一下", "一会儿", "待会儿", "回头见"],
        SpeechScene.GitHub => ["GitHub", "main", "pull request", "issue", "commit", "merge", "release", "分支", "仓库", "预览版", "合并", "提交", "推送"],
        _ => []
    };
}

/// <summary>Only confirmed terms and preferences are persisted. No input-field or clipboard monitoring.</summary>
public sealed class SpeechPersonalization
{
    public static SpeechPersonalization Current { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteBuddy", "speech-learning.json"));
    private readonly object _gate = new();
    private readonly string _path;
    private SpeechProfile _profile = SpeechProfile.Default;
    private LastDictation? _last;
    private DateTime _expires;
    private System.Threading.Timer? _expiryTimer;
    public bool LoadFailed { get; }
    public event Action? Changed;
    internal SpeechPersonalization(string path)
    {
        _path = path;
        try
        {
            if (!File.Exists(path)) return;
            var state = JsonSerializer.Deserialize<SpeechProfile>(File.ReadAllText(path));
            if (state?.Rules == null || state.Rules.Length > 300 || state.Rules.Any(r => r == null || !Valid(r)))
                throw new InvalidDataException();
            _profile = state;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
        {
            LoadFailed = true;
        }
    }

    public bool DynamicEnabled { get { lock (_gate) return _profile.Dynamic; } }
    public bool LearningEnabled { get { lock (_gate) return _profile.Learning; } }
    public LearnedCorrection[] Rules { get { lock (_gate) return [.. _profile.Rules]; } }
    public LastDictation? Last { get { lock (_gate) return DateTime.UtcNow < _expires ? _last : null; } }

    internal void Remember(string text, SpeechScene scene)
    {
        lock (_gate)
        {
            _last = _profile.Learning && text.Length is > 0 and <= 2000 ? new(text, scene) : null;
            _expires = DateTime.UtcNow.AddMinutes(10);
            _expiryTimer?.Dispose();
            _expiryTimer = _last == null ? null : new System.Threading.Timer(_ =>
            {
                lock (_gate)
                {
                    if (DateTime.UtcNow < _expires) return;
                    _last = null;
                    _expiryTimer?.Dispose();
                    _expiryTimer = null;
                }
            }, null, TimeSpan.FromMinutes(10), Timeout.InfiniteTimeSpan);
        }
        Notify();
    }

    private void Notify()
    {
        foreach (var subscriber in Changed?.GetInvocationList() ?? [])
            try { ((Action)subscriber)(); } catch (Exception) { /* A view closing cannot cancel delivery. */ }
    }

    private bool Update(Func<SpeechProfile, SpeechProfile> edit)
    {
        lock (_gate)
        {
            if (LoadFailed) return false;
            var next = edit(_profile);
            if (next.Rules.Length > 300) return false;
            string tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(tmp, JsonSerializer.Serialize(next));
                File.Move(tmp, _path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception) { }
                return false;
            }
            _profile = next;
            if (!next.Learning)
            {
                _last = null;
                _expiryTimer?.Dispose();
                _expiryTimer = null;
            }
        }
        Notify();
        return true;
    }

    public bool SetEnabled(bool dynamicEnabled, bool learningEnabled) =>
        Update(p => p with { Dynamic = dynamicEnabled, Learning = learningEnabled });

    private static bool Term(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 48 &&
        !text.Any(char.IsControl) && !text.Contains("<|") && text.Any(char.IsLetter);
    public static bool Valid(LearnedCorrection r) => Term(r.From) && Term(r.To) && r.From.Length >= 2 &&
        r.From != r.To && (r.Scene == null || Enum.IsDefined(r.Scene.Value));
    public bool Learn(LearnedCorrection rule)
    {
        if (!Valid(rule)) return false;
        rule = rule with { From = rule.From.Trim(), To = rule.To.Trim() };
        if (!Valid(rule)) return false;
        return Update(p => p with { Rules = [rule, .. p.Rules.Where(r => r.Scene != rule.Scene ||
            !string.Equals(r.From, rule.From, StringComparison.OrdinalIgnoreCase))] });
    }
    public bool Forget(LearnedCorrection rule) => Update(p => p with { Rules = p.Rules.Where(r => r != rule).ToArray() });

    private static bool Latin(char ch) => char.IsAsciiLetterOrDigit(ch) || ch == '_';
    public static LearnedCorrection? Suggest(string original, string edited, SpeechScene? scene)
    {
        if (original.Length == 0 || edited.Length == 0 || original == edited || original.Length > 2000 || edited.Length > 2000) return null;
        int i = 0, a = original.Length, b = edited.Length;
        while (i < Math.Min(a,b) && original[i] == edited[i]) i++;
        while (a > i && b > i && original[a-1] == edited[b-1]) { a--; b--; }
        while (i > 0 && Latin(original[i-1])) i--;
        while (a < original.Length && Latin(original[a])) { a++; b++; }
        // Preserve the shared prefix/suffix of a known term (剪切版 → 剪贴板).
        // Do not expand arbitrary two-character corrections into neighbouring words.
        foreach (var word in Enum.GetValues<SpeechScene>().SelectMany(SceneVocabulary.For)
                     .Distinct().OrderByDescending(w => w.Length))
        {
            if (word.Length <= b-i || !word.Any(c => c > 127)) continue;
            int start = edited.LastIndexOf(word, Math.Min(edited.Length,b + word.Length)-1, StringComparison.Ordinal);
            if (start < 0 || start > i || start + word.Length < b) continue;
            int end = a + start + word.Length - b;
            var candidate = new LearnedCorrection(original[start..end], word, scene);
            if (Valid(candidate)) return candidate;
        }
        // A one-character Chinese substitution needs a neighbouring word fragment.
        if (a-i <= 1 && b-i <= 1)
        {
            if (i > 0 && char.IsLetter(original[i-1])) i--;
            if (a < original.Length && char.IsLetter(original[a])) { a++; b++; }
        }
        var r = new LearnedCorrection(original[i..a].Trim(), edited[i..b].Trim(), scene);
        return Valid(r) ? r : null;
    }

    internal SpeechPlan Plan(SpeechScene scene)
    {
        lock (_gate)
        {
            var p = _profile;
            var active = p.Learning ? p.Rules.Where(r => r.Scene == null || r.Scene == scene)
                .OrderByDescending(r => r.From.Length).ThenByDescending(r => r.Scene != null).ToArray() : [];
            return new SpeechPlan(active, [..active.Select(r => r.To).Take(12), ..(p.Dynamic ? SceneVocabulary.For(scene) : [])]);
        }
    }
}

internal sealed record SpeechPlan(LearnedCorrection[] Rules, string[] Terms)
{
    private static bool Token(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    public string Apply(string text)
    {
        if (Rules.Length == 0 || string.IsNullOrEmpty(text)) return text;
        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length;)
        {
            LearnedCorrection? found = null;
            foreach (var r in Rules)
            {
                int end = i + r.From.Length;
                if (end > text.Length || (Token(r.From[0]) && i > 0 && Token(text[i-1])) ||
                    (Token(r.From[^1]) && end < text.Length && Token(text[end])) ||
                    !text.AsSpan(i, r.From.Length).Equals(r.From, StringComparison.OrdinalIgnoreCase)) continue;
                found = r;
                break;
            }
            if (found == null) sb.Append(text[i++]);
            else { sb.Append(found.To); i += found.From.Length; }
        }
        return sb.ToString();
    }
}

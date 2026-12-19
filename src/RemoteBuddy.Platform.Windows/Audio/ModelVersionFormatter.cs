using System.Text.RegularExpressions;

namespace RemoteBuddy.Platform.Windows.Audio;

/// <summary>Format a spoken decimal only when it directly qualifies a model family.</summary>
internal static partial class ModelVersionFormatter
{
    private const string Digits = "零一二三四五六七八九";
    private const string Part = @"[零〇一二三四五六七八九0-9]{1,3}";
    private const string Separator = @" *[点.．] *";

    [GeneratedRegex(@"(?<![a-zA-Z0-9_./\\])(?<name>ChatGPT|G *P *T|Deep *Seek|Qwen|Claude|Gemini|MiniMax|Grok|GLM)" +
        @" *-? *(?<v>v *)?(?<version>" + Part + "(?:" + Separator + Part + @"){1,3})" +
        @"(?![零〇一二三四五六七八九十0-9]| *[点.．] *[零〇一二三四五六七八九0-9]|分|秒|时|元|%|％)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 100)]
    private static partial Regex FamilyVersion();

    private const string FiveTwo = @"[五5] *[点.．] *[二2](?![0-9零一二三四五六七八九十]|[.点][0-9零一二三四五六七八九])";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"(?<![a-zA-Z0-9_./\\])(?:(?:Claude|Cloud|克劳德) *(?:Fable|Fever|Fibre|Fiber|飞牛)|Fable) *" + FiveTwo, Options, 100)]
    private static partial Regex Fable();

    // Only treat the homophone as a model in an explicit AI context. 飞牛 is also a NAS brand.
    [GeneratedRegex(@"(?<lead>大模型|模型|Anthropic|切换模型到) *飞牛 *" + FiveTwo, Options, 100)]
    private static partial Regex FableInContext();

    [GeneratedRegex(@"(?<![a-zA-Z0-9_./\\])GPT-6\.3 *(?:Astra|阿斯特拉|Orca)(?![a-zA-Z0-9_])", Options, 100)]
    private static partial Regex Astra();

    internal static string Format(string text)
    {
        string formatted = FamilyVersion().Replace(text, FormatVersion);
        formatted = Astra().Replace(formatted, "GPT-6.3 Astra");
        formatted = Fable().Replace(formatted, "Claude Fable 5.2");
        return FableInContext().Replace(formatted, match => match.Groups["lead"].Value + " Claude Fable 5.2");
    }

    private static string FormatVersion(Match match)
    {
        // Leave existing identifiers, paths and already formatted non-GPT versions intact.
        if (!match.Groups["version"].Value.Any(c => c > 127)
            && !match.Groups["name"].Value.Equals("GPT", StringComparison.OrdinalIgnoreCase)
            && !match.Groups["name"].Value.Equals("DeepSeek", StringComparison.OrdinalIgnoreCase))
            return match.Value;
        string family = match.Groups["name"].Value.Replace(" ", "").ToLowerInvariant() switch
        {
            "gpt" => "GPT", "chatgpt" => "ChatGPT", "deepseek" => "DeepSeek",
            "claude" => "Claude", "qwen" => "Qwen", "minimax" => "MiniMax",
            "gemini" => "Gemini", "grok" => "Grok", _ => "GLM"
        };
        string version = match.Groups["version"].Value.Replace(" ", "")
            .Replace('点', '.').Replace('．', '.').Replace('〇', '0');
        for (int i = 0; i < Digits.Length; i++)
            version = version.Replace(Digits[i], (char)('0' + i));
        string join = match.Groups["v"].Success ? " v" : family is "GPT" or "GLM" ? "-" : " ";
        return family + join + version;
    }
}

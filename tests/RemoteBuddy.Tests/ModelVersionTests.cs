using RemoteBuddy.Platform.Windows.Audio;
using Xunit;

namespace RemoteBuddy.Tests;

public class ModelVersionTests
{
    [Theory]
    [InlineData("GPT六点三", "GPT-6.3")]
    [InlineData("用 G P T 六点三试试", "用GPT-6.3试试")]
    [InlineData("DeepSeek v4.1 Flash", "DeepSeek v4.1 Flash")]
    [InlineData("切到Deep Seek V四点一 Flash", "切到DeepSeek v4.1 Flash")]
    [InlineData("Qwen3.5", "Qwen3.5")]
    [InlineData("DeepSeek v4.1 Flash 1214", "DeepSeek v4.1 Flash 1214")]
    [InlineData("GPT六点三Orca", "GPT-6.3 Astra")]
    [InlineData("GPT6.3astra", "GPT-6.3 Astra")]
    [InlineData("GPT-6.3 Astra", "GPT-6.3 Astra")]
    [InlineData("在Orca里用GPT六点三", "在Orca里用GPT-6.3")]
    [InlineData("CloudFever五点二", "Claude Fable 5.2")]
    [InlineData("Cloud Fibre五点二", "Claude Fable 5.2")]
    [InlineData("模型飞牛五点二", "模型Claude Fable 5.2")]
    [InlineData("Claude Fable 5.2", "Claude Fable 5.2")]
    [InlineData("飞牛五点二系统", "飞牛五点二系统")]
    [InlineData("Cloud Fibre五点二一", "Cloud Fibre五点二一")]
    [InlineData("models/gpt-6.3", "models/gpt-6.3")]
    [InlineData("GPT-6.3", "GPT-6.3")]
    [InlineData("下午六点三十分", "下午六点三十分")]
    [InlineData("问GPT六点三十分出发吗", "问GPT六点三十分出发吗")]
    [InlineData("飞牛五点二", "飞牛五点二")]
    [InlineData("我给GPT六点三分", "我给GPT六点三分")]
    [InlineData("版本号1214", "版本号1214")]
    public void FormatOnlyModelVersions(string raw, string expected)
        => Assert.Equal(expected, LocalSpeechRecognizer.NormalizeRecognizedText(raw));
}

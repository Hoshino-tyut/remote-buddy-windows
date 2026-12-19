using System.IO;
using RemoteBuddy.App.Services;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class SpeechPersonalizationTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "rules.json");
    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
        if (Directory.Exists(Path.GetDirectoryName(_path))) Directory.Delete(Path.GetDirectoryName(_path)!);
    }

    [Theory]
    [InlineData("Orca", "", SpeechScene.Coding)]
    [InlineData("Codex", "", SpeechScene.Coding)]
    [InlineData("Obsidian", "", SpeechScene.Notes)]
    [InlineData("Weixin", "GitHub", SpeechScene.Chat)]
    [InlineData("chrome", "Issues · GitHub - Google Chrome", SpeechScene.GitHub)]
    [InlineData("msedge", "NotGitHub - Microsoft Edge", SpeechScene.General)]
    [InlineData("notepad", "GitHub", SpeechScene.General)]
    public void SceneUsesAppAndOnlyBrowserTitle(string exe, string title, SpeechScene expected)
        => Assert.Equal(expected, SceneVocabulary.Resolve(exe, title));

    [Fact]
    public void OneSceneDoesNotChangeAnother()
    {
        var p = new SpeechPersonalization(_path);
        Assert.True(p.Learn(new("飞牛", "Fable", SpeechScene.Coding)));
        Assert.Contains("Fable", p.Plan(SpeechScene.Coding).Terms);
        Assert.DoesNotContain("Fable", p.Plan(SpeechScene.Chat).Terms);
        Assert.Equal("用Fable", p.Plan(SpeechScene.Coding).Apply("用飞牛"));
        Assert.Equal("用飞牛", p.Plan(SpeechScene.Chat).Apply("用飞牛"));
        Assert.Contains("Obsidian",p.Plan(SpeechScene.Notes).Terms);
        Assert.True(p.SetEnabled(false,true));
        Assert.DoesNotContain("Obsidian",p.Plan(SpeechScene.Notes).Terms);
        Assert.True(p.SetEnabled(true,false));
        Assert.Equal("用飞牛",p.Plan(SpeechScene.Coding).Apply("用飞牛"));
        Assert.Null(p.Last);
    }

    [Fact]
    public void ConfirmationPersistsOnlyChangedTermsAndRemovalSurvivesRestart()
    {
        var p = new SpeechPersonalization(_path);
        p.Remember("private sentence Gitub 提交",SpeechScene.GitHub);
        var rule = SpeechPersonalization.Suggest(p.Last!.Text,"private sentence GitHub 提交",SpeechScene.GitHub);
        Assert.Equal(new LearnedCorrection("Gitub","GitHub",SpeechScene.GitHub),rule);
        Assert.False(File.Exists(_path));
        Assert.True(p.Learn(rule!));
        Assert.DoesNotContain("private",File.ReadAllText(_path));
        var loaded = new SpeechPersonalization(_path);
        Assert.Null(loaded.Last);
        Assert.Equal("GitHub gitubplus",loaded.Plan(SpeechScene.GitHub).Apply("gitub gitubplus"));
        Assert.True(loaded.Forget(rule!));
        Assert.Empty(new SpeechPersonalization(_path).Rules);
    }

    [Fact]
    public void LongestMatchAndSpecificRulesWinWithoutChaining()
    {
        var p = new SpeechPersonalization(_path);
        Assert.True(p.Learn(new("欧卡", "Orca", SpeechScene.Coding)));
        Assert.True(p.Learn(new("欧卡", "欧洲卡车", null)));
        Assert.True(p.Learn(new("欧卡模拟器", "卡车模拟器", null)));
        Assert.True(p.Learn(new("Orca", "错误二次替换", null)));
        Assert.Equal("Orca和卡车模拟器", p.Plan(SpeechScene.Coding).Apply("欧卡和欧卡模拟器"));
        Assert.Equal("欧洲卡车", p.Plan(SpeechScene.Chat).Apply("欧卡"));
    }

    [Fact]
    public void BrokenFileIsNeverOverwritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path,"broken");
        var p = new SpeechPersonalization(_path);
        Assert.True(p.LoadFailed);
        Assert.False(p.Learn(new("欧卡","Orca",null)));
        Assert.Equal("broken",File.ReadAllText(_path));
    }

    [Fact]
    public void CorrectedLetterCaseAndWordInsertionTeachOnlyTheMatchingToken()
    {
        Assert.Equal(new LearnedCorrection("gitub", "GitHub", null),
            SpeechPersonalization.Suggest("提交到gitub上", "提交到GitHub上", null));
        Assert.Equal(new LearnedCorrection("剪切版", "剪贴板", null),
            SpeechPersonalization.Suggest("复制到剪切版", "复制到剪贴板", null));
        Assert.Null(SpeechPersonalization.Suggest("昨天", "昨天", null));
        Assert.Null(SpeechPersonalization.Suggest("密码123456", "密码333333", null));
    }

    [Fact]
    public void NewestRuleReplacesOldAndSwitchesAreIndependent()
    {
        var p = new SpeechPersonalization(_path);
        Assert.True(p.Learn(new("飞牛", "Fable", SpeechScene.Coding)));
        Assert.True(p.Learn(new("飞牛", "Claude Fable", SpeechScene.Coding)));
        Assert.Single(p.Rules);
        Assert.True(p.SetEnabled(false,true));
        Assert.Equal("Claude Fable", p.Plan(SpeechScene.Coding).Apply("飞牛"));
        Assert.True(p.SetEnabled(true,false));
        p.Remember("preview only", SpeechScene.Coding);
        Assert.Null(p.Last);
        Assert.Contains("Codex",p.Plan(SpeechScene.Coding).Terms);
        Assert.DoesNotContain("Claude Fable",p.Plan(SpeechScene.Coding).Terms);
        Assert.Equal("飞牛",p.Plan(SpeechScene.Coding).Apply("飞牛"));
    }
}

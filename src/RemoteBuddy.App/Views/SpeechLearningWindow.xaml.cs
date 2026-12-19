using System.Windows;
using System.Windows.Controls;
using RemoteBuddy.App.Services;

namespace RemoteBuddy.App.Views;

public partial class SpeechLearningWindow : Window
{
    private readonly SpeechPersonalization _store;
    private LastDictation? _source;
    private sealed record Choice(SpeechScene? Scene, string Label)
    {
        public override string ToString() => Label;
    }
    private static readonly Choice[] Choices =
    [
        new(SpeechScene.General, "其他应用"), new(SpeechScene.Coding, "编程与 AI"),
        new(SpeechScene.Notes, "笔记"), new(SpeechScene.Chat, "聊天"),
        new(SpeechScene.GitHub, "GitHub"), new(null, "所有场景")
    ];

    public SpeechLearningWindow() : this(SpeechPersonalization.Current) { }

    internal SpeechLearningWindow(SpeechPersonalization store)
    {
        _store = store;
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        Scope.ItemsSource = Choices;
        Refresh();
        LoadLast();
        _store.Changed += OnChanged;
        Closed += (_, _) => _store.Changed -= OnChanged;
    }
    private void OnChanged() => Dispatcher.InvokeAsync(() =>
    {
        if (!IsLoaded) return;
        Refresh();
        if (_store.Last is { } recent && recent != _source)
            Status.Text = "有新的听写，点击「载入最近一句」可替换当前编辑内容。";
    });

    private void Refresh()
    {
        DynamicToggle.IsChecked = _store.DynamicEnabled;
        LearnToggle.IsChecked = _store.LearningEnabled;
        Editor.Visibility = _store.LearningEnabled ? Visibility.Visible : Visibility.Collapsed;
        SceneDetails.Text = _store.DynamicEnabled
            ? "Orca、Codex 优先使用编程词，Obsidian 使用笔记词，微信使用聊天词。浏览器标题含 GitHub 时优先使用仓库词。"
            : "已关闭场景词优先。个人纠错仍按你选择的范围生效。";
        var rules = _store.Rules;
        ListTitle.Text = $"已学词对  ·  {rules.Length}";
        Empty.Visibility = rules.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RuleList.ItemsSource = rules.Select(r => new
        {
            Rule = r, Label = Choices.Single(c => c.Scene == r.Scene).Label, Pair = $"{r.From}  →  {r.To}"
        }).ToArray();
        if (_store.LoadFailed) Status.Text = "本地词库读取失败，未覆盖原文件。";
    }

    private void LoadLast()
    {
        _source = _store.Last;
        var choice = Choices.Single(c => c.Scene == (_source?.Scene ?? SpeechScene.General));
        Scope.SelectedItem = choice;
        RecentLabel.Text = _source == null ? "暂无最近听写，可直接填词" : $"最近一句  ·  {choice.Label}";
        Sentence.IsUndoEnabled = false;
        Sentence.Text = _source?.Text ?? "";
        Sentence.IsEnabled = _source != null;
        Sentence.IsUndoEnabled = true;
        Wrong.Clear();
        RightWord.Clear();
    }

    private void Reload(object sender, RoutedEventArgs e)
    {
        LoadLast();
        Status.Text = _source == null ? "最近 10 分钟内没有可用的听写。" : "已载入最近一句。";
    }

    private void Toggle(object sender, RoutedEventArgs e)
    {
        bool ok = _store.SetEnabled(DynamicToggle.IsChecked == true, LearnToggle.IsChecked == true);
        Refresh();
        if (!_store.LearningEnabled) LoadLast();
        Status.Text = !ok ? "保存失败，请检查本地词库。" : !_store.LearningEnabled
            ? "已暂停个人纠错，原有词对仍保留。" : "设置已保存。";
    }

    private void Suggest(object sender, TextChangedEventArgs e)
    {
        if (_source == null || Wrong == null) return;
        var pair = SpeechPersonalization.Suggest(_source.Text, Sentence.Text, _source.Scene);
        Wrong.Text = pair?.From ?? "";
        RightWord.Text = pair?.To ?? "";
    }

    private void Save(object sender, RoutedEventArgs e)
    {
        if (Scope.SelectedItem is not Choice scope) return;
        var rule = new LearnedCorrection(Wrong.Text.Trim(), RightWord.Text.Trim(), scope.Scene);
        if (!SpeechPersonalization.Valid(rule))
        {
            Status.Text = "请填写两个不同的词，误词至少两个字符，不能只填数字。";
            return;
        }
        var existing = _store.Rules.FirstOrDefault(r => r.Scene == rule.Scene &&
            r.From.Equals(rule.From, StringComparison.OrdinalIgnoreCase));
        if (existing != null && existing.To != rule.To &&
            MessageBox.Show(this, $"「{rule.From}」已学为「{existing.To}」，要改成「{rule.To}」吗？",
                "更新纠错词", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (!_store.Learn(rule)) { Status.Text = "未保存，请检查词库或清理旧词对（最多 300 条）。"; return; }
        Status.Text = $"已记住，适用于{scope.Label}。";
        Wrong.Clear();
        RightWord.Clear();
        Refresh();
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LearnedCorrection rule }) return;
        if (MessageBox.Show(this, $"删除「{rule.From} → {rule.To}」这条纠错规则吗？", "删除纠错词",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Status.Text = _store.Forget(rule) ? "已删除，下次听写不再替换。" : "删除失败，请检查本地词库。";
        Refresh();
    }
}

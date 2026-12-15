// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteBuddy.App.ViewModels;

namespace RemoteBuddy.App.Views;

/// <summary>
/// 「打开仓库 / 提个问题」的仓库选择小窗。三个仓库内容相同，让用户挑一个打得开的。
/// </summary>
public partial class RepositoryChoiceWindow : Window
{
    public sealed record Choice(string Label, string Hint, string TargetUrl);

    public string? SelectedUrl { get; private set; }

    public RepositoryChoiceWindow(string title, bool issueTracker)
        : this(title, issueTracker, null)
    {
    }

    internal RepositoryChoiceWindow(string title, bool issueTracker, ResourceDictionary? testResources)
    {
        // 测试环境不经过 App，先把占位资源塞进来再解析 XAML（同 AboutPage 的做法）。
        if (testResources != null)
        {
            Resources.MergedDictionaries.Add(testResources);
        }

        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        SubtitleText.Text = issueTracker
            ? "三个仓库都能提问题，选一个你常看的。"
            : "三个仓库内容一样，选一个你这边打开最顺手的。";

        ChoicesList.ItemsSource = AboutViewModel.Repositories
            .Select(repo => new Choice(
                repo.Label,
                repo.Hint,
                issueTracker ? repo.IssuesUrl : repo.HomeUrl))
            .ToArray();
    }

    private void OnRepositoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
        {
            SelectedUrl = url;
            DialogResult = true;
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnDragAreaPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}

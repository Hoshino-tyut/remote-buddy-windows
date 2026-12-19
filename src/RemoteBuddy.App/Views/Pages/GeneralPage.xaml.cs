// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Windows.Controls;

namespace RemoteBuddy.App.Views.Pages;

public partial class GeneralPage : UserControl
{
    public GeneralPage()
    {
        InitializeComponent();
    }

    private void OpenSpeechLearning(object sender, System.Windows.RoutedEventArgs e)
    {
        var dialog = new SpeechLearningWindow { Owner = System.Windows.Window.GetWindow(this) };
        dialog.ShowDialog();
    }
}

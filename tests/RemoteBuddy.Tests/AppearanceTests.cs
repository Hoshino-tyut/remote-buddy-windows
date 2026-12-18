// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Core.Config;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class AppearanceTests
{
    [Fact]
    public void ThemeDefaultsToLightAndSurvivesSettingsUpdates()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "config.json");
            var config = new ConfigService(path);
            Assert.False(config.Current.UseDarkTheme);
            config.Update(c => c.UseDarkTheme = true);
            config.Update(c => c.VoiceInput.SendEnterAfterInsert = false);

            var restored = new ConfigService(path);
            Assert.True(restored.Current.UseDarkTheme);
            restored.Update(c => c.UseDarkTheme = false);
            var light = new ConfigService(path).Current;
            Assert.False(light.UseDarkTheme);
            Assert.False(light.VoiceInput.SendEnterAfterInsert);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

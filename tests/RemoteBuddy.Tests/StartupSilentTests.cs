// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Platform.Windows.Services;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class StartupSilentTests
{
    [Fact]
    public void BuildTaskXml_WithSilentStartup_PassesMinimizedArgument()
    {
        string xml = StartupService.BuildTaskXml(@"C:\Tools\RemoteBuddy\RemoteBuddy.App.exe", silentStartup: true);

        Assert.Contains("<Arguments>--minimized</Arguments>", xml);
    }

    [Fact]
    public void BuildTaskXml_WithoutSilentStartup_OmitsMinimizedArgument()
    {
        string xml = StartupService.BuildTaskXml(@"C:\Tools\RemoteBuddy\RemoteBuddy.App.exe", silentStartup: false);

        Assert.DoesNotContain("--minimized", xml);
        Assert.DoesNotContain("<Arguments>", xml);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("--minimized", true)]
    [InlineData("  --minimized  ", true)]
    [InlineData("--minimized --something", true)]
    [InlineData("--MINIMIZED", true)]
    [InlineData("--other", false)]
    public void HasMinimizedArgument_ParsesArgumentList(string? arguments, bool expected)
    {
        Assert.Equal(expected, StartupService.HasMinimizedArgument(arguments));
    }

    [Fact]
    public void ExtractTaskArguments_ReadsEscapedArguments()
    {
        string xml = StartupService.BuildTaskXml(@"C:\Tools\RemoteBuddy\RemoteBuddy.App.exe", silentStartup: true);

        Assert.Equal("--minimized", StartupService.ExtractTaskArguments(xml));
        Assert.Null(StartupService.ExtractTaskArguments("<Task></Task>"));
    }

    [Fact]
    public void IsLaunchAtStartupEnabled_ChecksSilentArgumentMatch()
    {
        string exe = Environment.ProcessPath ?? @"C:\Tools\RemoteBuddy\RemoteBuddy.App.exe";
        string xml = StartupService.BuildTaskXml(exe, silentStartup: true);
        var previous = StartupService.SchtasksRunner;
        try
        {
            StartupService.SchtasksRunner = args =>
                args.StartsWith("/query", StringComparison.OrdinalIgnoreCase)
                    ? (0, xml)
                    : (1, "unexpected");

            Assert.True(StartupService.IsLaunchAtStartupEnabled(silentStartup: true));
            Assert.False(StartupService.IsLaunchAtStartupEnabled(silentStartup: false));
        }
        finally
        {
            StartupService.SchtasksRunner = previous;
        }
    }

    [Fact]
    public void EnsureLaunchAtStartup_RewritesTaskWhenSilentModeChanged()
    {
        string exe = Environment.ProcessPath ?? @"C:\Tools\RemoteBuddy\RemoteBuddy.App.exe";
        string silentXml = StartupService.BuildTaskXml(exe, silentStartup: true);
        var calls = new List<string>();
        var previous = StartupService.SchtasksRunner;
        try
        {
            StartupService.SchtasksRunner = args =>
            {
                calls.Add(args);
                if (args.StartsWith("/query", StringComparison.OrdinalIgnoreCase)) return (0, silentXml);
                if (args.StartsWith("/create", StringComparison.OrdinalIgnoreCase)) return (0, string.Empty);
                return (1, "unexpected");
            };

            Assert.True(StartupService.EnsureLaunchAtStartup(enable: true, silentStartup: false));
            Assert.Contains(calls, call => call.StartsWith("/create", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            StartupService.SchtasksRunner = previous;
        }
    }
}

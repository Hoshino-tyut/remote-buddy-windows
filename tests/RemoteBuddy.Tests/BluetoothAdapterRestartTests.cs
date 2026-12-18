// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Platform.Windows.Bluetooth;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class BluetoothAdapterRestartTests
{
    private const string AdapterId = "USB\\VID_8087&PID_0026\\5&2e815f4&0&14";

    private static async Task<(bool Ok, List<string> Commands)> RunWithAsync(
        Func<string, string, int> handler)
    {
        var commands = new List<string>();
        var previousRunner = BluetoothAdapterHelper.CommandRunnerOverrideForTest;
        var previousDelay = BluetoothAdapterHelper.DelayOverrideForTest;
        try
        {
            BluetoothAdapterHelper.CommandRunnerOverrideForTest = (file, args, _) =>
            {
                commands.Add($"{file} {args}");
                return Task.FromResult(handler(file, args));
            };
            BluetoothAdapterHelper.DelayOverrideForTest = _ => Task.CompletedTask;
            bool ok = await BluetoothAdapterHelper.TryRestartAdapterPnpAsync(AdapterId, isAdmin: true);
            return (ok, commands);
        }
        finally
        {
            BluetoothAdapterHelper.CommandRunnerOverrideForTest = previousRunner;
            BluetoothAdapterHelper.DelayOverrideForTest = previousDelay;
        }
    }

    [Fact]
    public async Task RestartDeviceRebootRequired_IsTreatedAsSuccessWithoutDisableFallback()
    {
        var (ok, commands) = await RunWithAsync((_, args) =>
            args.Contains("/restart-device") ? 3010 : 0);

        Assert.True(ok);
        Assert.Single(commands);
        Assert.Contains("/restart-device", commands[0]);
    }

    [Fact]
    public async Task RestartDeviceSuccess_DoesNotDisableAdapter()
    {
        var (ok, commands) = await RunWithAsync((_, args) =>
            args.Contains("/restart-device") ? 0 : 50);

        Assert.True(ok);
        Assert.Single(commands);
        Assert.Contains("/restart-device", commands[0]);
    }

    [Fact]
    public async Task RestartDeviceFailure_FallsBackToDisableThenEnable()
    {
        var (ok, commands) = await RunWithAsync((_, args) =>
            args.Contains("/restart-device") ? 50 :
            args.Contains("/disable-device") ? 0 : 0);

        Assert.True(ok);
        Assert.Collection(commands,
            command => Assert.Contains("/restart-device", command),
            command => Assert.Contains("/disable-device", command),
            command => Assert.Contains("/enable-device", command));
        Assert.DoesNotContain(commands, command => command.Contains("powershell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EnableFailure_RetriesAndReportsFailureWithoutClaimingSuccess()
    {
        int enableAttempts = 0;
        var (ok, commands) = await RunWithAsync((_, args) =>
        {
            if (args.Contains("/restart-device")) return 50;
            if (args.Contains("/disable-device")) return 0;
            enableAttempts++;
            return 50;
        });

        Assert.False(ok);
        Assert.Equal(3, enableAttempts);
        Assert.Contains(commands, command => command.Contains("/enable-device"));
        Assert.DoesNotContain(commands, command => command.Contains("powershell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DisableTimeout_StillAttemptsToReenableAdapter()
    {
        var (ok, commands) = await RunWithAsync((_, args) =>
        {
            if (args.Contains("/restart-device")) return 50;
            if (args.Contains("/disable-device")) return -1;
            return 0;
        });

        Assert.True(ok);
        Assert.Equal(3, commands.Count);
        Assert.Contains("/enable-device", commands[2]);
    }

    [Fact]
    public async Task DisableRejected_LeavesAdapterUntouched()
    {
        var (ok, commands) = await RunWithAsync((_, args) => 50);

        Assert.False(ok);
        Assert.Equal(2, commands.Count);
        Assert.Contains("/restart-device", commands[0]);
        Assert.Contains("/disable-device", commands[1]);
        Assert.DoesNotContain(commands, command => command.Contains("/enable-device"));
    }
}

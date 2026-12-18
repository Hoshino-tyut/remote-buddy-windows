// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Platform.Windows.Input;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class EtwSessionCleanupTests
{
    private const string MainPrefix = "RemoteBuddy_BthEtw_";
    private const string ProbePrefix = "RemoteBuddy_ProbeEtw_";

    [Theory]
    [InlineData("RemoteBuddy_BthEtw_S2_P54628", true)]
    [InlineData("remotebuddy_bthetw_s2_p1", true)]
    [InlineData("RemoteBuddy_ProbeEtw_S2_P1234", false)]
    [InlineData("EventLog-System", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void MatchesPrefix_OnlyStopsOwnSessionNames(string? name, bool expected)
    {
        Assert.Equal(expected, EtwStaleSessionCleaner.MatchesPrefix(name, MainPrefix));
    }

    [Fact]
    public void MatchesPrefix_DistinguishesMainAndProbeSessions()
    {
        Assert.True(EtwStaleSessionCleaner.MatchesPrefix("RemoteBuddy_ProbeEtw_S2_P42", ProbePrefix));
        Assert.False(EtwStaleSessionCleaner.MatchesPrefix("RemoteBuddy_ProbeEtw_S2_P42", MainPrefix));
        Assert.True(EtwStaleSessionCleaner.MatchesPrefix("RemoteBuddy_BthEtw_S2_P42", MainPrefix));
        Assert.False(EtwStaleSessionCleaner.MatchesPrefix("RemoteBuddy_BthEtw_S2_P42", ProbePrefix));
    }
}

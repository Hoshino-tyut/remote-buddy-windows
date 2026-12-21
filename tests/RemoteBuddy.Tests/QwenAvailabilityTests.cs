using System.IO.Pipes;
using RemoteBuddy.Platform.Windows.Audio;
using Xunit;

namespace RemoteBuddy.Tests;

public class QwenAvailabilityTests
{
    private static readonly SpeechMemory Healthy = new(5200, 7600);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PressureClosesIdleOrWarmingPipeAndSkipsFurtherRequests(bool ready)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        int launches = 0, pressure = 0;
        var created = new TaskCompletionSource<NamedPipeServerStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new QwenSpeechClient([],
            () => Volatile.Read(ref pressure) == 0 ? Healthy : new SpeechMemory(710, 3806),
            token =>
            {
                if (Interlocked.Increment(ref launches) == 1)
                    created.SetResult(new NamedPipeServerStream("RemoteBuddyQwen_" + token,
                        PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous));
            });
        using var server = await created.Task.WaitAsync(ct);
        await server.WaitForConnectionAsync(ct);
        var buffer = new byte[1024];
        if (ready)
        {
            await server.WriteAsync("ready"u8.ToArray(), ct);
            var decode = Task.Run(async () =>
            {
                string? result;
                while ((result = client.TryDecode([0.5f], [])) == null)
                    await Task.Delay(10, ct);
                return result;
            }, ct);
            Assert.True(await server.ReadAsync(buffer, ct) > 0);
            await server.WriteAsync("ok"u8.ToArray(), ct);
            Assert.Equal("ok", await decode.WaitAsync(ct));
        }
        Volatile.Write(ref pressure, 1);
        client.CheckResources();
        Assert.Equal(0, await server.ReadAsync(buffer, ct));
        Assert.Null(client.TryDecode([0.5f], []));
        Volatile.Write(ref pressure, 0);
        client.CheckResources();
        Assert.Null(client.TryDecode([0.5f], []));
        Assert.Equal(1, Volatile.Read(ref launches));
    }

    [Theory]
    [InlineData(710, 3806)]
    [InlineData(5000, 1200)]
    [InlineData(0, 0)]
    public void SkipColdStartAndDropResidentModelWhenLow(long ram, long commit)
    {
        var low = new SpeechMemory(ram, commit);
        var policy = new QwenAvailability();
        Assert.False(policy.Allow(low, false, 0));
        Assert.False(policy.Allow(low, true, 1));
    }

    [Fact]
    public void RequireSustainedHeadroomAfterPressure()
    {
        var policy = new QwenAvailability();
        Assert.True(policy.Allow(Healthy, false, 0));
        Assert.True(policy.Allow(new(2200, 3000), true, 100));
        Assert.False(policy.Allow(new(710, 3806), true, 200));
        Assert.False(policy.Allow(Healthy, false, 3000));
        Assert.False(policy.Allow(new(3900, 7000), false, 31000));
        Assert.False(policy.Allow(Healthy, false, 32000));
        Assert.False(policy.Allow(Healthy, false, 61999));
        Assert.True(policy.Allow(Healthy, false, 62000));
    }

    [Fact]
    public void ConsecutiveTimeoutsBackOffUntilSuccessfulDecode()
    {
        var policy = new QwenAvailability();
        policy.Failed(0, true);
        Assert.False(policy.Allow(Healthy, false, 59999));
        Assert.True(policy.Allow(Healthy, false, 60000));
        policy.Failed(65000, true);
        Assert.False(policy.Allow(Healthy, false, 364999));
        Assert.True(policy.Allow(Healthy, false, 365000));
        policy.Succeeded();
        policy.Failed(370000, true);
        Assert.True(policy.Allow(Healthy, false, 430000));
    }

    [Fact]
    public void ReadsWindowsMemoryInMiB()
    {
        if (!OperatingSystem.IsWindows()) return;
        var actual = SpeechMemory.Read();
        Assert.True(actual.RamMiB > 0 && actual.CommitMiB > 0);
    }
}

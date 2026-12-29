namespace AOOSTAR.Linux.Tests;

public sealed class DesktopSamplingTests
{
    private static readonly Snapshot Sample = new("test", DateTimeOffset.UnixEpoch, null, null,
        "X64", false, "vm", null, null, "processor", 8, 16, 20, 4096, 2048, [], [], null, 0);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RapidPauseResumeDiscardsBothCompletedAndLateSamples(bool finishBeforePause)
    {
        var late = new TaskCompletionSource<Snapshot>();
        var calls = new List<(bool Restart, CancellationToken Token)>();
        using var loop = new DesktopSampling((restart, token) =>
        {
            calls.Add((restart, token));
            return calls.Count == 1 ? late.Task : Task.FromResult(Sample);
        });
        Assert.False(loop.Tick(100, out _));
        if (finishBeforePause) late.SetResult(Sample with { CpuPercent = 99 });
        loop.TogglePause();
        Assert.True(calls[0].Token.IsCancellationRequested);
        loop.TogglePause();
        if (!finishBeforePause)
        {
            Assert.False(loop.Tick(200, out _));
            Assert.Single(calls);
            late.SetResult(Sample with { CpuPercent = 99 });
        }
        Assert.False(loop.Tick(300, out var stale));
        Assert.Null(stale);
        Assert.True(loop.Resuming);
        Assert.True(calls[1].Restart);
        Assert.True(loop.Tick(400, out var fresh));
        Assert.Same(Sample, fresh);
        Assert.False(loop.Resuming);
        Assert.False(loop.Tick(500, out _));
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public void SkipsReadsWhilePausedAndRecoversAfterFailure()
    {
        int calls = 0;
        using var loop = new DesktopSampling((_, _) => ++calls == 1
            ? Task.FromException<Snapshot>(new IOException()) : Task.FromResult(Sample));
        loop.TogglePause();
        Assert.False(loop.Tick(10000, out _));
        Assert.Equal(0, calls);
        loop.TogglePause();
        loop.Tick(11000, out _);
        Assert.True(loop.Tick(11100, out var missing));
        Assert.Null(missing);
        Assert.True(loop.Retrying);
        loop.Tick(13000, out _);
        Assert.True(loop.Tick(13100, out var recovered));
        Assert.Same(Sample, recovered);
        Assert.False(loop.Retrying);
    }
}

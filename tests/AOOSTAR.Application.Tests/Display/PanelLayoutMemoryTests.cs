using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using static AOOSTAR.Application.Tests.Display.DisplayTestData;

namespace AOOSTAR.Application.Tests.Display;

public sealed class PanelLayoutMemoryTests
{
    // Three identical monitors. The primary may change without changing the physical order.
    private static DisplayState Row(int x, int y, string ids = "ABC", char primary = 'B',
        int width = 2560, int height = 1440, int number = 2)
    {
        var targets = new List<DisplayTarget> { Internal(bounds: new(x, y, x + 1920, y + 1080)) };
        foreach (var id in ids)
        {
            int left = (ids.IndexOf(id) - ids.IndexOf(primary)) * width;
            targets.Add(External($@"\\.\DISPLAY{number++}", new(left, 0, left + width, height),
                targetId: id, isPrimary: id == primary) with { MonitorDevicePath = "monitor-" + id });
        }
        return DisplayTestData.State(targets, true);
    }

    [Fact]
    public void GroupsSurviveRestartAndRenumberingAndDistinguishIdenticalModels()
    {
        var memory = new PanelLayoutMemory();
        Assert.True(memory.Remember(Row(320, 1440)));
        Assert.True(memory.Remember(Row(2560, 0, "AB")));
        Assert.True(memory.Remember(Row(-1920, 60, "BC")));
        var json = memory.Serialize();
        Assert.DoesNotContain("monitor-", json);
        Assert.DoesNotContain("DISPLAY", json);
        var next = new PanelLayoutMemory(json);
        Assert.Equal(new LayoutOffset(320, 1440), next.Resolve(Row(5120, 0, number: 7)));
        Assert.Equal(new LayoutOffset(2560, 0), next.Resolve(Row(0, 1440, "AB")));
        Assert.Equal(new LayoutOffset(-1920, 60), next.Resolve(Row(0, 1440, "BC")));
        var shuffled = Row(5120, 0).ActiveTargets.Reverse().ToArray();
        Assert.Equal(new LayoutOffset(320, 1440), next.Resolve(DisplayTestData.State(shuffled, true)));
    }

    [Fact]
    public void NewPrimaryInheritsEdgeThenKeepsItsOwnLayout()
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(320, 1440));
        var other = Row(-2240, 1440, primary: 'C');
        Assert.Equal(new LayoutOffset(320, 1440), memory.Resolve(other));
        memory.Remember(Row(2560, 120, primary: 'C'));
        Assert.Equal(new LayoutOffset(320, 1440), memory.Resolve(Row(5120, 0)));
        Assert.Equal(new LayoutOffset(2560, 120), memory.Resolve(other));
    }

    [Fact]
    public void SecondaryAnchorFollowsItsMonitorOrFallsBackToPrimary()
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(-2240, 1440));
        Assert.Equal(new LayoutOffset(-4800, 1440), memory.Resolve(Row(2560, 0, primary: 'C')));
        Assert.Equal(new LayoutOffset(320, 1440), memory.Resolve(Row(5120, 0, "BC")));
        Assert.Equal(new LayoutOffset(2880, 1440), memory.Resolve(Row(-1920, 0, "BA")));
    }

    [Theory]
    [InlineData(320, 960)]
    [InlineData(0, 0)]
    [InlineData(640, 1920)]
    public void ResolutionChangePreservesAlignment(int saved, int expected)
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(saved, 1440));
        Assert.Equal(new LayoutOffset(expected, 2160), memory.Resolve(Row(7680, 0, width: 3840, height: 2160)));
    }

    [Fact]
    public void OccupiedEdgeUsesAnotherConnectedPosition()
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(2560, 0, "B"));
        var state = Row(5120, 0);
        var offset = Assert.IsType<LayoutOffset>(memory.Resolve(state));
        Assert.Equal(new LayoutOffset(320, 1440), offset);
        Assert.True(GFlipLayout.Read(state)!.Accepts(state, offset));
    }

    [Fact]
    public void WaitsForStableDesktopAndRespectsWindowsEdits()
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(320, 1440));
        var fewer = Row(2560, 0, "AB");
        Assert.False(memory.Observe(fewer, 0, out _));
        Assert.False(memory.Observe(Row(5120, 0), 450, out _));
        Assert.False(memory.Observe(fewer, 850, out _));
        Assert.False(memory.Observe(fewer, 1750, out _));
        Assert.True(memory.Observe(fewer, 1850, out var move));
        Assert.Equal(new LayoutOffset(320, 1440), move);
        Assert.False(memory.Observe(fewer, 3200, out _));
        memory.Remember(Row(320, 1440, "AB"));
        Assert.False(memory.Observe(fewer, 4000, out _));
        Assert.True(memory.Observe(fewer, 5100, out var manual));
        Assert.Null(manual);
        memory.Remember(fewer);
        Assert.Equal(new LayoutOffset(2560, 0), memory.Resolve(fewer));
        memory.Reset();
        var reconnected = Row(5120, 0);
        Assert.False(memory.Observe(reconnected, 6000, out _));
        Assert.True(memory.Observe(reconnected, 7100, out var back));
        Assert.Equal(new LayoutOffset(320, 1440), back);
    }

    [Fact]
    public void NoGuessingForUnknownDuplicateVirtualClonedOrInternalPrimaryScreens()
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(320, 1440));
        var basic = Row(2560, 0, "B");
        var outside = basic.ActiveTargets.Last();
        foreach (var state in new[]
        {
            basic with { Topology = TopologyKind.Cloned },
            DisplayTestData.State([Internal(), outside with { MonitorDevicePath = "" }], true),
            DisplayTestData.State([Internal(), outside, External(gdi: "third") with { MonitorDevicePath = outside.MonitorDevicePath }], true),
            DisplayTestData.State([Internal(), outside, Virtual()], true, true),
            DisplayTestData.State([Internal(isPrimary: true), External()], true),
            DisplayTestData.State([Internal()], topology: TopologyKind.InternalOnly),
            DisplayTestData.State([Internal(active: false), outside], true, topology: TopologyKind.ExternalOnly)
        })
        {
            Assert.False(memory.Remember(state));
            Assert.Null(memory.Resolve(state));
            Assert.False(memory.Observe(state, 0, out _));
            Assert.False(memory.Observe(state, 2000, out _));
        }
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("[null,{}]")]
    [InlineData("null")]
    public void BrokenHistoryDoesNotMoveTheDesktop(string json)
    {
        var memory = new PanelLayoutMemory(json);
        Assert.False(memory.HasEntries);
        Assert.Null(memory.Resolve(Row(5120, 0)));
    }

    [Fact]
    public async Task AutomaticRestoreChecksAllThreeExternalsBeforePersisting()
    {
        using var h = new DisplayHarness();
        var p = h.Platform;
        p.State = Row(5120, 0);
        var revision = GFlipLayout.Read(p.State)!.Revision;
        p.StateAfterPositions = Row(320, 1440);
        var result = await h.Service.RestorePanelPositionAsync(new(320, 1440), revision);
        Assert.True(result.Ok, result.Message);
        Assert.Equal([PositionApplyMode.Exact, PositionApplyMode.Persist], p.PositionModes);
        Assert.All(p.PositionCalls, positions =>
        {
            Assert.Equal(4, positions.Count);
            foreach (var t in p.StateAfterPositions.ActiveTargets)
                Assert.Contains(new DisplayPositionTarget(t.GdiDeviceName, t.Bounds.Left, t.Bounds.Top), positions);
        });
    }

    [Fact]
    public async Task CannotOverwriteManualPreviewOrPersistAfterUnplug()
    {
        using var h = new DisplayHarness();
        var p = h.Platform;
        p.State = Row(5120, 0);
        var id = GFlipLayout.Read(p.State)!.Revision;
        p.StateAfterPositions = Row(320, 1440);
        Assert.True((await h.Service.PreviewLayoutAsync(new(320, 1440), id)).Ok);
        Assert.False((await h.Service.RestorePanelPositionAsync(new(0, -1080), GFlipLayout.Read(p.State)!.Revision)).Ok);
        Assert.True((await h.Service.KeepLayoutAsync()).Ok);
        p.PositionModes.Clear();
        p.StateAfterPositions = Row(0, -1080, "AB");
        Assert.False((await h.Service.RestorePanelPositionAsync(new(0, -1080), GFlipLayout.Read(p.State)!.Revision)).Ok);
        Assert.Equal([PositionApplyMode.Exact], p.PositionModes);
    }

    [Fact]
    public async Task ReopeningAfterHotplugPlansAllScreensEvenWhenPrimaryRightEdgeIsOccupied()
    {
        using var h = new DisplayHarness();
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(320, 1440));
        var p = h.Platform;
        p.State = DisplayTestData.State(Row(5120, 0).ActiveTargets.Skip(1).ToArray(), true, topology: TopologyKind.ExternalOnly);
        p.StateAfterStageA = Row(5120, 0);
        p.StateAfterPositions = Row(320, 1440);
        var result = await h.Service.SetSmallPanelAsync(true, ExtendedLayout.BuiltInRight, memory: memory);
        Assert.True(result.Ok, result.Message);
        Assert.All(p.PositionCalls, positions => Assert.Equal(4, positions.Count));
        Assert.Equal([PositionApplyMode.Exact, PositionApplyMode.Persist], p.PositionModes);
    }

    [Fact]
    public void ReturningToOriginalResolutionKeepsExactPositionAfterAutomaticFit()
    {
        var memory = new PanelLayoutMemory();
        memory.Remember(Row(143, 1440));
        var large = Row(7680, 0, width: 3840, height: 2160);
        var adjusted = Assert.IsType<LayoutOffset>(memory.Resolve(large));
        memory.Remember(Row(adjusted.X, adjusted.Y, width: 3840, height: 2160), automatic: true);
        Assert.Equal(new LayoutOffset(143, 1440), memory.Resolve(Row(5120, 0)));
    }

    [Fact]
    public void HistoryIsBoundedAndOnlyLearnsOnceOnFirstUse()
    {
        var memory = new PanelLayoutMemory();
        var first = Row(0, -1080);
        Assert.False(memory.Observe(first, 0, out _));
        Assert.True(memory.Observe(first, 1200, out var move));
        Assert.Null(move);
        Assert.True(memory.Remember(first));
        Assert.False(memory.Observe(first, 10000, out _));
        foreach (var id in "ABCDEFGHIJKLMNOPQRSTUVWXYZ")
            memory.Remember(Row(320, 1440, id.ToString(), id));
        using var saved = System.Text.Json.JsonDocument.Parse(memory.Serialize());
        Assert.Equal(24, saved.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task FailedSaveRestoresTheSnapshotAndDoesNotLeaveAPreview()
    {
        using var h = new DisplayHarness();
        var p = h.Platform;
        p.State = Row(5120, 0);
        p.StateAfterPositions = Row(320, 1440);
        p.Backup = Backup();
        p.PersistResult = DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "persist failed");
        var result = await h.Service.RestorePanelPositionAsync(new(320, 1440), GFlipLayout.Read(p.State)!.Revision);
        Assert.False(result.Ok);
        Assert.Equal(1, p.RestoreFromBackupCalls);
        Assert.False((await h.Service.KeepLayoutAsync()).Ok);
    }

    [Fact]
    public async Task AutomaticRestoreNeverRelaxesPositioningOrWritesFromStaleData()
    {
        using var h = new DisplayHarness();
        var p = h.Platform;
        p.State = Row(5120, 0);
        int revision = GFlipLayout.Read(p.State)!.Revision;
        h.RemoteSession = true;
        Assert.False((await h.Service.RestorePanelPositionAsync(new(320, 1440), revision)).Ok);
        h.RemoteSession = false;
        Assert.False((await h.Service.RestorePanelPositionAsync(new(320, 1440), revision + 1)).Ok);
        Assert.False((await h.Service.RestorePanelPositionAsync(new(120, 0), revision)).Ok);
        Assert.Empty(p.PositionCalls);
        p.ExactResult = DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "busy");
        Assert.False((await h.Service.RestorePanelPositionAsync(new(320, 1440), revision)).Ok);
        Assert.Equal([PositionApplyMode.Exact], p.PositionModes);
    }
}

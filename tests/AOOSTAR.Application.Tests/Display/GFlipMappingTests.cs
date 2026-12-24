using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using static AOOSTAR.Application.Tests.Display.DisplayTestData;

namespace AOOSTAR.Application.Tests.Display;

public sealed class GFlipMappingTests
{
    [Theory]
    [InlineData("G-FLIP AMD", true)]
    [InlineData("GFLIP Intel", true)]
    [InlineData("GEM12", false)]
    [InlineData("NEX 395", false)]
    [InlineData("HX 370", false)]
    [InlineData(null, false)]
    public void OnlyFirmwareProductIdentifiesTheHost(string? product, bool yes) =>
        Assert.Equal(yes, GFlipTouch.Detected(product));

    [Fact]
    public async Task PreferPanelNameOverInternalAndNeverGuess()
    {
        using var h = new DisplayHarness();
        var other = Internal(friendlyName: "Notebook");
        var gem = External(friendlyName: "  gem12  ");
        h.Platform.State = DisplayTestData.State([other, gem]);
        h.Platform.Bindings = [Bound(PhysicalTouch(monitorGdiName: null), "")];
        h.Platform.BindingsAfterBind = [Bound(PhysicalTouch(monitorGdiName: gem.GdiDeviceName), gem.GdiDeviceName)];
        Assert.True((await h.Service.ApplyDefaultTouchAsync()).Ok);
        Assert.Equal(gem, h.Platform.LastBindTarget);
        Assert.True((await h.Service.ApplyDefaultTouchAsync()).Ok);
        Assert.Equal(1, h.Platform.BindTouchToCalls);
        Assert.Null(GFlipTouch.Target(DisplayTestData.State([other])));
        Assert.Null(GFlipTouch.Target(DisplayTestData.State([External(friendlyName: "GEM12 Pro")])));
        Assert.Null(GFlipTouch.Target(DisplayTestData.State([External(friendlyName: "GEM120")])));
        Assert.Null(GFlipTouch.Target(DisplayTestData.State([Internal(), gem])));
        Assert.Null(GFlipTouch.Target(DisplayTestData.State([Internal(), External()], topology: TopologyKind.Cloned)));
        Assert.False(GFlipTouch.SameTarget(gem with { MonitorDevicePath = "changed" }, gem));
        Assert.False(GFlipTouch.SameTarget(gem with { IsActive = false }, gem));
    }

    [Fact]
    public async Task DisabledRemoteUnknownAndAmbiguousInputsDoNotWrite()
    {
        using var h = new DisplayHarness();
        var device = PhysicalTouch(monitorGdiName: null);
        h.Platform.Bindings = [Bound(device, "")];
        h.Platform.IsGFlip = false;
        Assert.False((await h.Service.BindTouchToBuiltInAsync()).Ok);
        Assert.Empty(h.Service.GetTouchBindings());
        await h.Service.ApplyDefaultTouchAsync();
        h.Platform.IsGFlip = true;
        h.RemoteSession = true;
        Assert.False((await h.Service.BindTouchToBuiltInAsync()).Ok);
        await h.Service.ApplyDefaultTouchAsync();
        h.RemoteSession = false;
        Assert.True(h.Service.SetAutoMapTouch(false));
        await h.Service.ApplyDefaultTouchAsync();
        Assert.DoesNotContain("ReadTouchBindings", h.Platform.Calls);
        h.Platform.Bindings = [Bound(device, ""), Bound(device with { DevicePath = "second" }, "")];
        Assert.True(h.Service.SetAutoMapTouch(true));
        await h.Service.ApplyDefaultTouchAsync();
        Assert.Equal(0, h.Platform.BindTouchToCalls);
    }

    private static DisplayState Both() =>
        DisplayTestData.State([Internal(bounds: RightScreen), External(bounds: FullHd, isPrimary: true)], hasPhysicalExternal: true);
    private static DisplayState Off() =>
        DisplayTestData.State([Internal(active:false), External(bounds: FullHd, isPrimary: true)], hasPhysicalExternal: true,
            topology: TopologyKind.ExternalOnly);

    [Fact]
    public async Task OffTwiceAndOnTwiceKeepTheExternalScreen()
    {
        using var h = new DisplayHarness();
        h.Platform.State = Both();
        h.Platform.StateAfterExternal = Off();
        h.Platform.StateAfterStageA = Both();
        foreach (bool on in new[] { false, false, true, true })
        {
            var result = await h.Service.SetSmallPanelAsync(on, ExtendedLayout.BuiltInRight);
            Assert.True(result.Ok, result.Message);
            Assert.Equal(on, GFlipTouch.Target(h.Platform.State)?.IsActive);
            Assert.Contains(h.Platform.State.ActiveTargets, t => !t.IsInternal);
        }
        Assert.Equal(1, h.Platform.ShowOnlyExternalCalls);
        Assert.Equal(1, h.Platform.SetExtendedTopologyCalls);
        Assert.Equal(0, h.Platform.ShowOnlyInternalCalls);
        Assert.Equal(2, h.Platform.CommitPendingCalls);
    }

    [Fact]
    public async Task ReopeningRespectsSavedOffsetInsteadOfTheDefaultSide()
    {
        using var h = new DisplayHarness();
        h.Platform.State = Off();
        h.Platform.StateAfterStageA = Both();
        h.Platform.StateAfterPositions = DisplayTestData.State(
            [Internal(bounds: new DisplayRect(1920, 120, 3840, 1200)), External(bounds: FullHd, isPrimary: true)],
            hasPhysicalExternal: true);
        var result = await h.Service.SetSmallPanelAsync(true, ExtendedLayout.BuiltInLeft, new LayoutOffset(1920, 120));
        Assert.True(result.Ok, result.Message);
        Assert.Contains(h.Platform.PositionCalls[0], target => target.X == 1920 && target.Y == 120);
    }

    [Fact]
    public async Task LateHidAndSubsequentWindowsRemapAreRecheckedAfterCommit()
    {
        using var h = new DisplayHarness();
        h.Platform.State = Off();
        h.Platform.StateAfterStageA = Both();
        h.Platform.Bindings = [Unmapped(RemoteTouch())];
        h.Platform.BindingsAfterBind = [Bound(PhysicalTouch(), Internal().GdiDeviceName), Unmapped(RemoteTouch())];
        int reads = 0;
        h.OnPanelDelay = _ =>
        {
            Assert.Equal(1, h.Platform.CommitPendingCalls);
            if (++reads is 2 or 3)
                h.Platform.Bindings = [Bound(PhysicalTouch(monitorGdiName: External().GdiDeviceName),
                    External().GdiDeviceName), Unmapped(RemoteTouch())];
        };
        var result = await h.Service.SetSmallPanelAsync(true, ExtendedLayout.BuiltInRight);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(DisplayCode.Ok, result.Code);
        Assert.Contains("panel-touch=confirmed", result.Evidence);
        Assert.Equal(2, h.Platform.BindTouchToCalls);
        Assert.Equal(Internal().MonitorDevicePath, h.Platform.LastBindTarget?.MonitorDevicePath);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("ambiguous")]
    [InlineData("changed")]
    [InlineData("disabled")]
    [InlineData("remote")]
    public async Task NoGuessingWhileWaitingForHid(string scenario)
    {
        using var h = new DisplayHarness();
        h.Platform.State = Both();
        h.Platform.Bindings = [Unmapped(RemoteTouch())];
        int reads = 0;
        h.OnPanelDelay = _ =>
        {
            reads++;
            if (scenario == "missing") return;
            var a = Unmapped(PhysicalTouch(monitorGdiName: null));
            h.Platform.Bindings = [a];
            switch (scenario)
            {
                case "ambiguous": h.Platform.Bindings = [a, Unmapped(a.Device with { DevicePath = "other" })]; break;
                case "disabled": h.Service.SetAutoMapTouch(false); break;
                case "remote": h.RemoteSession = true; break;
                case "changed": h.Platform.State = Off(); break;
            }
        };
        var result = await h.Service.SetSmallPanelAsync(true, ExtendedLayout.BuiltInRight);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(scenario is "disabled" or "remote" ? DisplayCode.Ok : DisplayCode.TouchRebindFailed, result.Code);
        Assert.Equal(0, h.Platform.BindTouchToCalls);
        Assert.InRange(reads, 1, 10);
        Assert.Equal(0, h.Platform.SetExtendedTopologyCalls);
    }

    [Theory]
    [InlineData("driver-ignored")]
    [InlineData("same")]
    [InlineData("different-panel")]
    [InlineData("different-primary")]
    [InlineData("resized")]
    [InlineData("overlap")]
    public async Task CloseAndReopenInDifferentProcessesRestoresOnlyMatchingPhysicalPair(string scenario)
    {
        var left = Internal(bounds: new DisplayRect(-1920, 278, 0, 1358));
        var ext = External(bounds: new DisplayRect(0, 0, 2560, 1440), isPrimary: true);
        using var first = new DisplayHarness();
        first.Platform.State = DisplayTestData.State([left, ext], hasPhysicalExternal:true);
        first.Platform.StateAfterExternal = DisplayTestData.State([ext], hasPhysicalExternal:true,
            topology:TopologyKind.ExternalOnly);
        PanelPlacement? snapshot = null;
        Assert.True((await first.Service.SetSmallPanelAsync(false, ExtendedLayout.BuiltInRight,
            remember: value => snapshot = value)).Ok);
        Assert.NotNull(snapshot);
        Assert.Equal(-1920, snapshot.X);
        Assert.Equal(278, snapshot.Y);
        if (scenario == "different-primary") snapshot = snapshot with { PrimaryPath = "other" };
        if (scenario == "different-panel") snapshot = snapshot with { PanelPath = "other" };
        if (scenario == "resized") snapshot = snapshot with { PrimaryWidth = 1920 };
        if (scenario == "overlap") snapshot = snapshot with { X = 0, Y = 0 };
        using var second = new DisplayHarness();
        second.Platform.State = first.Platform.StateAfterExternal;
        second.Platform.StateAfterStageA = DisplayTestData.State(
            [Internal(bounds: new DisplayRect(2560, 0, 4480, 1080)), ext], hasPhysicalExternal:true);
        second.Platform.StateAfterPositions = DisplayTestData.State([left, ext], hasPhysicalExternal:true);
        if (scenario == "driver-ignored")
        {
            second.Platform.StateAfterPositions = second.Platform.StateAfterStageA;
            second.Platform.Backup = Backup();
        }
        var opened = await second.Service.SetSmallPanelAsync(true, ExtendedLayout.BuiltInRight, placement:snapshot);
        if (scenario == "driver-ignored")
        {
            Assert.False(opened.Ok);
            Assert.Equal(1, second.Platform.RestoreFromBackupCalls);
            return;
        }
        Assert.True(opened.Ok, opened.Message);
        Assert.Equal(scenario == "same", second.Platform.PositionCalls.SelectMany(p => p).Any(t => t.X == -1920 && t.Y == 278));
    }

    [Fact]
    public async Task NeverBlankSingleScreenOrChangeUnknownHardwareAndRollbackOnFailure()
    {
        using var h = new DisplayHarness();
        Task<DisplayOperationResult> Close() => h.Service.SetSmallPanelAsync(false, ExtendedLayout.BuiltInRight);
        h.Platform.State = DisplayTestData.State([Internal()], topology: TopologyKind.InternalOnly);
        Assert.False((await Close()).Ok);
        h.Platform.State = Both();
        h.Platform.IsGFlip = false;
        Assert.False((await Close()).Ok);
        h.Platform.IsGFlip = true;
        h.RemoteSession = true;
        Assert.False((await Close()).Ok);
        h.RemoteSession = false;
        h.Platform.Pending = Pending();
        Assert.False((await Close()).Ok);
        h.Platform.Pending = null;
        Assert.Equal(0, h.Platform.ShowOnlyExternalCalls);
        h.Platform.StateAfterExternal = Off();
        h.Platform.Backup = Backup();
        h.Platform.CommitPendingResult = DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "test");
        Assert.False((await Close()).Ok);
        Assert.Equal(1, h.Platform.RestoreFromBackupCalls);
    }
}

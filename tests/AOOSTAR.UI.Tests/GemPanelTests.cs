using System.IO;
using AOOSTAR.Adapters.UsbPanel;
using AOOSTAR.Application.Display;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Ipc;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class GemPanelTests
{
    private static readonly UsbPanelProfile ProMax = UsbPanelCatalog.ForProduct("GEM12 Pro Max")!;
    private static readonly byte[] Frame = new byte[PanelProtocol.RgbaBytes];

    [Fact]
    public void GenericProductAndProProcessorResolveRetailPanelWithoutChangingPhysicalIdentity()
    {
        const string cpu = "AMD Ryzen 7 PRO 8845HS w/ Radeon 780M Graphics";
        var product = FieldMachines.DisplayProduct("GEM12", cpu);
        Assert.Equal("gem12pluspro", MachineCatalog.Devices.Detect(product + " " + cpu));
        Assert.Equal("gem12pluspro", GemPanelLink.Resolve(product, "auto", false)?.ModelToken);
        Assert.Null(GemPanelLink.Resolve(FieldMachines.DisplayProduct("GEM12", "AMD Ryzen 7 8845HS"), "auto", false));
        Assert.Equal(MachineModel.Gem12, FieldMachines.Product("GEM12"));
    }

    [Theory]
    [InlineData("AOOSTAR GEM12 Pro", "gem12pluspro", null)]
    [InlineData("GEM12", "gem12pro", null)]
    [InlineData("GEM12+ Pro", "gem12", "gem12pluspro")]
    [InlineData("GEM12 Pro Max", "gem12pluspro", "gem12promax")]
    [InlineData(null, "gem12promax", "gem12promax")]
    [InlineData("GEM12", "gem12", null)]
    [InlineData("GEM12+", "gem12plus", null)]
    [InlineData("WTR Max AMD", "gem12pluspro", null)]
    [InlineData("NEX 395", "gem12promax", null)]
    [InlineData("G-FLIP", "aoostaramd", null)]
    public void UsbIsSeparateFromTouchAndOrdinaryGem12(string? product, string token, string? expected)
    {
        Assert.Equal(expected, GemPanelLink.Resolve(product, token, false)?.ModelToken);
        Assert.Null(GemPanelLink.Resolve(product, token, true));
        Assert.True(DesktopHost.CanNavigate("usb-panel"));
        Assert.Null(DesktopHost.TouchDestination("usb-panel"));
    }

    [Fact]
    public async Task ScanningNeverOpensAndSelectionBindsToModelAndPort()
    {
        var fake = new Adapter();
        var link = new GemPanelLink(() => ["COM4", "COM6", "com4", "COM7"], (p, port) =>
        {
            Assert.Equal("COM7", port);
            return fake;
        });
        await link.ScanAsync(ProMax);
        Assert.Equal(["COM6", "COM7"], link.Ports);
        Assert.Equal(PanelState.Choose, link.State);
        Assert.Equal("Usb.Choose", link.StatusKey(ProMax));
        Assert.True(link.ShowPanelChoices(ProMax));
        link.Select(-1);
        link.Select(2);
        Assert.False(link.CanConnect);
        link.Select(1);
        Assert.True(link.CanConnect);
        link.Start(UsbPanelCatalog.ForProduct("GEM12+ Pro")!, () => Frame);
        Assert.Equal(0, fake.Opened);
        link.Start(ProMax, () => Frame);
        link.Start(ProMax, () => Frame);
        Assert.Equal(PanelState.Live, link.State);
        Assert.Equal(1, fake.Opened);
        Assert.Equal(1, fake.Frames);
        Assert.False(link.ShowPanelChoices(ProMax));
        Assert.Equal("Usb.Live", link.StatusKey(ProMax));
        await link.StopAsync();
        await link.StopAsync();
        Assert.Equal(1, fake.Closed);
        Assert.False(link.Active);
        Assert.False(link.CanConnect);
        Assert.Empty(link.Ports);
        await link.ScanAsync(ProMax);
        link.Select(1);
        link.Start(ProMax, () => Frame);
        await link.StopAsync();
        Assert.Equal(2, fake.Closed);
    }

    [Fact]
    public async Task PartialFrameShutdownWaitsForTheWireAndNeverQueuesAnotherFrame()
    {
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Adapter { Wait = wait.Task };
        var link = new GemPanelLink(() => ["COM5"], (_, _) => fake);
        await link.ScanAsync(ProMax);
        link.Start(ProMax, () => Frame);
        Assert.Equal(PanelState.Sending, link.State);
        var stop = link.StopAsync();
        Assert.False(stop.IsCompleted);
        Assert.Equal(0, fake.Closed);
        Assert.False(link.CanScan);
        wait.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, fake.Closed);
        Assert.Equal(1, fake.Frames);
        Assert.Equal(PanelState.Idle, link.State);
    }

    [Theory]
    [InlineData("missing", "Missing")]
    [InlineData("handshake", "Rejected")]
    [InlineData("busy", "Occupied")]
    [InlineData("removed", "Failed")]
    public async Task FailureClearsConnectionAndRequiresNewScan(string error, string state)
    {
        var fake = new Adapter { Error = error };
        var link = new GemPanelLink(() => ["COM9"], (_, _) => fake);
        await link.ScanAsync(ProMax);
        link.Start(ProMax, () => Frame);
        Assert.Equal(state, link.State.ToString());
        Assert.NotEqual("Usb.Live", link.StatusKey(ProMax));
        Assert.Equal(error == "removed" ? 1 : 0, fake.Closed);
        Assert.Equal(error == "removed" ? 1 : 0, fake.Frames);
        Assert.False(link.CanConnect);
        Assert.True(link.CanScan);
    }

    [Fact]
    public async Task ScreenOffWaitsForFrameAndScreenOnResendsWithoutReopening()
    {
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new Adapter { Wait = pending.Task };
        var link = new GemPanelLink(() => ["COM3"], (_, _) => fake);
        await link.ScanAsync(ProMax);
        Assert.Equal("Usb.Idle", link.StatusKey(ProMax));
        Assert.False(link.ShowPanelChoices(ProMax));
        link.Start(ProMax, () => new GemPresentation(Frame, Timeout.Infinite, true));
        Assert.Equal("Usb.Opening", link.StatusKey(ProMax));
        Assert.Equal(PanelState.Sending, link.State);
        link.SetEnabled(false);
        Assert.Equal(PanelState.SwitchingOff, link.State);
        Assert.Empty(fake.Power);
        pending.SetResult();
        await WaitFor(PanelState.Off);
        Assert.Equal([false], fake.Power);
        Assert.Equal("Usb.Live", link.StatusKey(ProMax));
        Assert.False(link.ShowPanelChoices(ProMax));
        Assert.Equal("Usb.Idle", link.StatusKey(UsbPanelCatalog.ForProduct("GEM12+ Pro")));
        link.Wake();
        await Task.Delay(25);
        Assert.Equal(1, fake.Frames);
        Assert.Equal(0, fake.Closed);
        link.SetEnabled(true);
        await WaitFor(PanelState.Live);
        Assert.Equal([false, true], fake.Power);
        Assert.Equal(2, fake.Frames);
        Assert.Equal(1, fake.Opened);
        link.SetEnabled(false);
        await WaitFor(PanelState.Off);
        await link.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, fake.Closed);
        Assert.False(link.Active);
        Assert.False(link.Enabled);
        Assert.Equal("Usb.Idle", link.StatusKey(ProMax));

        async Task WaitFor(PanelState state)
        {
            for (int i = 0; i < 200 && link.State != state; i++) await Task.Delay(10);
            Assert.Equal(state, link.State);
        }
    }

    [Fact]
    public void OnlyCurrentSupportedSensorsAndSelectedGpuReachPanel()
    {
        var now = DateTimeOffset.UtcNow;
        ReadingDto Read(string key, double value, int age = 0) =>
            new(key, default, value, "", CapabilityState.Supported, ErrorCode.Ok, now.AddSeconds(-age));
        var sample = GemSample.Capture(new SensorSnapshot([
            Read("cpu.load.total", 0), Read("mem.load.used", 105), Read("cpu.temperature.package", 69, 5),
            Read("cpu.power.package", 35), Read("fan.rpm.2", 1740), Read("fan.rpm.3", 2200)]),
            now, 1000, FanLayout.CpuOnly, new GpuRouting.Selection([
                new("a", "GPU A", true, 5, null, null), new("b", "GPU B", false, 91, null, null)
            ], "card-b", "b", false), "custom");
        Assert.Equal(0, sample.Cpu);
        Assert.Null(sample.Temperature);
        Assert.Null(sample.Memory);
        Assert.Equal(1740, sample.Fan);
        Assert.Equal(91, sample.Gpu);
        Assert.Equal(35, sample.Power);
    }

    private sealed class Adapter : IUsbPanelAdapter, IUsbPanelSession
    {
        public string Error { get; init; } = "";
        public Task Wait { get; init; } = Task.CompletedTask;
        public int Opened, Frames, Closed;
        public int PixelWidth => PanelProtocol.Width;
        public int PixelHeight => PanelProtocol.Height;
        public ValueTask<IUsbPanelSession?> TryOpenAsync(UsbPanelProfile profile, CancellationToken ct)
        {
            Opened++;
            return ValueTask.FromResult<IUsbPanelSession?>(Error switch
            {
                "missing" => null, "handshake" => throw new InvalidDataException(),
                "busy" => throw new UnauthorizedAccessException(), _ => this
            });
        }
        public List<bool> Power { get; } = [];
        public ValueTask SetEnabledAsync(bool enabled, CancellationToken ct)
        {
            Power.Add(enabled);
            return ValueTask.CompletedTask;
        }
        public ValueTask PresentAsync(ReadOnlyMemory<byte> rgba32, CancellationToken ct)
        {
            Frames++;
            if (Error == "removed") throw new IOException();
            return new(Wait.WaitAsync(ct));
        }
        public ValueTask DisposeAsync() { Closed++; return ValueTask.CompletedTask; }
    }
}

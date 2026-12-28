using System.Buffers.Binary;
using System.IO.Ports;
using System.Text;
using AOOSTAR.Adapters.UsbPanel;
using AOOSTAR.Domain;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.UsbPanel.Tests;

public sealed class ProtocolTests
{
    private sealed class Wire : IPanelWire
    {
        public List<byte[]> Packets { get; } = [];
        public List<int> Delays { get; } = [];
        public int Reads, Closes;
        public byte[] Reply = [0x41];
        public Func<byte[], int>? Send;
        public int Write(byte[] packet)
        {
            Assert.Equal(0, Closes);
            Packets.Add(packet.ToArray());
            return Send?.Invoke(packet) ?? packet.Length;
        }
        public byte[] ReadPending() { Reads++; return Reply; }
        public void Wait(int ms, CancellationToken ct) { ct.ThrowIfCancellationRequested(); Delays.Add(ms); }
        public void Dispose() => Closes++;
    }

    [Theory]
    [InlineData(@"USB\VID_0416&PID_90A1\sample", "USB 串行设备 (COM3)", "COM3")]
    [InlineData(@"USB\VID_0416&PID_90A1\sample", "USB Serial (COM7)", "COM7")]
    [InlineData(@"usb\vid_0416&pid_90a1&mi_01\x", "USB 串行设备 (com12)", "COM12")]
    [InlineData(@"USB\VID_0416&PID_90A10\x", "USB Serial (COM1)", null)]
    [InlineData(@"USB\VID_1416&PID_90A1\x", "USB Serial (COM1)", null)]
    [InlineData(@"HID\VID_0416&PID_90A1\x", "USB Serial (COM1)", null)]
    [InlineData(@"USB\VID_0416&PID_90A1\x", "USB Serial (COM1) extra", null)]
    [InlineData(@"USB\VID_0416&PID_90A1\x", "USB Serial", null)]
    [InlineData(null, null, null)]
    public void MatchesOnlyTheExpectedUsbPort(string? id, string? caption, string? expected) =>
        Assert.Equal(expected, WindowsPanelAdapter.MatchPort(id, caption));

    [Fact]
    public async Task PortConfigurationAndModelMismatchDoNotOpenHardware()
    {
        using var port = WindowsPanelAdapter.Configure("COM99");
        Assert.False(port.IsOpen);
        Assert.Equal(1_500_000, port.BaudRate);
        Assert.Equal((8, Parity.None, StopBits.One), (port.DataBits, port.Parity, port.StopBits));
        Assert.Equal((1000, 1000), (port.ReadTimeout, port.WriteTimeout));
        Assert.Equal(Handshake.None, port.Handshake);
        Assert.True(port.DtrEnable && port.RtsEnable);
        var driver = new WindowsPanelAdapter(UsbPanelCatalog.Reserved[0], port.PortName);
        Assert.Null(await driver.TryOpenAsync(UsbPanelCatalog.Reserved[1], default));
    }

    [Theory]
    [InlineData("A", true)]
    [InlineData("\r\nACK\r\n", true)]
    [InlineData("a", false)]
    [InlineData("", false)]
    [InlineData("OK", false)]
    [InlineData("NAK", true)]
    public void ReproducesLegacySubstringTest(string reply, bool expected) =>
        Assert.Equal(expected, LegacyHandshakeMatches(Encoding.UTF8.GetBytes(reply)));

    [Theory]
    [InlineData("")]
    [InlineData("42")]
    [InlineData("FF41")]
    [InlineData("4E414B")]
    [InlineData("4E41434B0D0A")]
    [InlineData("4641494C")]
    public void NoHandshakeMeansNoFrames(string hex)
    {
        var w = new Wire { Reply = Convert.FromHexString(hex) };
        Assert.Throws<InvalidDataException>(() => PanelSession.Connect(w, true, default));
        Assert.Equal("AA55AA550B000000", Convert.ToHexString(Assert.Single(w.Packets)));
        Assert.Equal(1, w.Closes);
    }

    [Fact]
    public async Task ConnectionPowerCycleAndDisposal()
    {
        var w = new Wire();
        var panel = PanelSession.Connect(w, false, default);
        Assert.Equal([1000, 1000], w.Delays);
        await Assert.ThrowsAsync<InvalidOperationException>(() => panel.SendFrameAsync(new byte[RgbaBytes]).AsTask());
        await panel.SetEnabledAsync(true);
        await panel.SetEnabledAsync(true);
        await panel.SetEnabledAsync(false);
        await panel.SetEnabledAsync(true);
        await panel.DisposeAsync();
        await panel.DisposeAsync();
        Assert.Equal(["AA55AA550A000000","AA55AA550B000000","AA55AA550A000000","AA55AA550B000000","AA55AA550A000000"],
            w.Packets.Select(p => Convert.ToHexString(p)));
        Assert.Equal(1, w.Reads);
        Assert.Equal(1, w.Closes);
    }

    [Fact]
    public async Task FullImagePacketsOffsetsAndSplitPixel()
    {
        var w = new Wire();
        await using var panel = PanelSession.Connect(w, true, default);
        var rgba = new byte[RgbaBytes];
        // Pixel 23 crosses the odd byte boundary. The final pixel verifies the last byte.
        rgba[0] = 255;
        rgba[4 + 1] = 255;
        rgba[8 + 2] = 255;
        rgba[4 * 23] = 255;
        rgba[4 * 23 + 2] = 255;
        rgba[^2] = 255;
        var result = await panel.SendFrameAsync(rgba);
        Assert.Equal(15_360, result.BlocksSent);
        Assert.Equal(906_264, result.WireBytes);
        Assert.Equal(15363, w.Packets.Count);
        Assert.Equal("AA55AA550500000004000F2F00040B00", Convert.ToHexString(w.Packets[1]));
        Assert.Equal("AA55AA5506000000", Convert.ToHexString(w.Packets[^1]));
        for (int i = 0; i < 15_360; i++)
        {
            var packet = w.Packets[2 + i];
            Assert.Equal(59, packet.Length);
            Assert.Equal("AA55AA5508000000", Convert.ToHexString(packet, 0, 8));
            Assert.Equal(i * 47, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(8)));
        }
        Assert.Equal("00F8E0071F00", Convert.ToHexString(w.Packets[2], 12, 6));
        Assert.Equal(0x1F, w.Packets[2][^1]);
        Assert.Equal(0xF8, w.Packets[3][12]);
        Assert.Equal("1F00", Convert.ToHexString(w.Packets[^2], 57, 2));
        Assert.Equal(1, w.Reads);
    }

    [Fact]
    public async Task DeltasUseQuantizedPixelsAndPowerCycleInvalidatesCache()
    {
        var w = new Wire();
        await using var panel = PanelSession.Connect(w, true, default);
        var frame = new byte[RgbaBytes];
        await panel.PresentAsync(frame, default);
        w.Packets.Clear();
        frame[0] = 7;
        frame[3] = 255;
        Assert.Equal(24, (await panel.SendFrameAsync(frame)).WireBytes);
        Assert.Equal([5, 6], w.Packets.Select(p => (int)p[4]));
        w.Packets.Clear();
        frame[4 * 23] = 255;
        frame[4 * 23 + 2] = 255;
        Assert.Equal(2, (await panel.SendFrameAsync(frame)).BlocksSent);
        Assert.Equal([5, 8, 8, 6], w.Packets.Select(p => (int)p[4]));
        Assert.Equal(47, BinaryPrimitives.ReadInt32LittleEndian(w.Packets[2].AsSpan(8)));
        Assert.Equal(Blocks, (await panel.SendFrameAsync(frame, forceFull: true)).BlocksSent);
        await panel.SetEnabledAsync(false);
        await panel.SetEnabledAsync(true);
        Assert.Equal(Blocks, (await panel.SendFrameAsync(frame)).BlocksSent);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(8, 3)]
    [InlineData(6, 3)]
    public async Task ZeroByteWriteExhaustsBudgetAndInvalidatesSession(int command, int attempts)
    {
        var w = new Wire { Send = packet => packet[4] == command ? 0 : packet.Length };
        await using var panel = PanelSession.Connect(w, true, default);
        await Assert.ThrowsAsync<IOException>(() => panel.SendFrameAsync(new byte[RgbaBytes]).AsTask());
        Assert.Equal(attempts, w.Packets.Count(p => p[4] == command));
        Assert.Equal(attempts - 1, w.Delays.Count(d => d == 50));
        Assert.Equal(1, w.Closes);
        Assert.Equal(command, w.Packets[^1][4]);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => panel.SendFrameAsync(new byte[RgbaBytes]).AsTask());
    }

    [Fact]
    public async Task PowerRetriesOnceAndWriteTimeoutDoesNotReplayAnUncertainPacket()
    {
        var attempts = 0;
        var w = new Wire { Send = packet => ++attempts == 1 ? 0 : packet.Length };
        await using var panel = PanelSession.Connect(w, true, default);
        Assert.Equal([50, 1000, 1000], w.Delays);
        Assert.Equal(2, attempts);
        w.Send = _ => throw new TimeoutException();
        await Assert.ThrowsAsync<TimeoutException>(() => panel.SendFrameAsync(new byte[RgbaBytes]).AsTask());
        Assert.Equal(1, w.Closes);
        Assert.Equal([11, 11, 5], w.Packets.Select(p => (int)p[4]));
    }

    [Fact]
    public async Task ShortWriteDoesNotDuplicateAPrefixAndReconnectStartsWithFullImage()
    {
        var w = new Wire { Send = packet => packet[4] == 8 ? 7 : packet.Length };
        var frame = new byte[RgbaBytes];
        await using var panel = PanelSession.Connect(w, true, default);
        await Assert.ThrowsAsync<IOException>(() => panel.SendFrameAsync(frame).AsTask());
        Assert.Equal([11,5,8], w.Packets.Select(p => (int)p[4]));
        Assert.Equal(1, w.Closes);
        await using var fresh = PanelSession.Connect(new Wire(), true, default);
        Assert.Equal(15360, (await fresh.SendFrameAsync(frame)).BlocksSent);
    }

    [Fact]
    public async Task CancellationStopsMidFrameWithoutWritingATrailer()
    {
        using var cancel = new CancellationTokenSource();
        var w = new Wire { Send = packet => { if (packet[4] == 8) cancel.Cancel(); return packet.Length; } };
        await using var panel = PanelSession.Connect(w, true, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => panel.SendFrameAsync(new byte[RgbaBytes], ct: cancel.Token).AsTask());
        Assert.Equal([11,5,8], w.Packets.Select(p => (int)p[4]));
        Assert.Equal(1, w.Closes);
    }

    [Fact]
    public async Task InvalidSizeAndConcurrentUpdatesDoNotInterleave()
    {
        var w = new Wire();
        await using var panel = PanelSession.Connect(w, true, default);
        await Assert.ThrowsAsync<ArgumentException>(() => panel.SendFrameAsync(new byte[16]).AsTask());
        var frame = new byte[RgbaBytes];
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => panel.SendFrameAsync(frame).AsTask()));
        Assert.Equal(15360, results.Sum(r => r.BlocksSent));
        Assert.Equal([11,5,6,5,6,5,6,5,6], w.Packets.Where(p => p[4] != 8).Select(p => (int)p[4]));
    }
}

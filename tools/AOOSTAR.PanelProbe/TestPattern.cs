using System.Security.Cryptography;
using AOOSTAR.Adapters.UsbPanel;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.PanelProbe;

internal static class TestPattern
{
    // Six bars, an inset border and an asymmetric orientation marker.
    public static byte[] Frame(bool right)
    {
        int[] colors = [0xF80000, 0x00FC00, 0x0000F8, 0x00FCF8, 0xF800F8, 0xF8FC00];
        var frame = new byte[RgbaBytes];
        int marker = right ? Width - 128 : 64;
        for (int y = 0, pos = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int color = y < 232 ? colors[x / (Width / colors.Length)] : 0x101820;
            if (x < 4 || y < 4 || x >= Width - 4 || y >= Height - 4 ||
                (x >= marker && x < marker + 64 && y >= 272 && y < 336))
                color = 0xFFFFFF;
            frame[pos++] = (byte)(color >> 16);
            frame[pos++] = (byte)(color >> 8);
            frame[pos++] = (byte)color;
            frame[pos++] = 255;
        }
        return frame;
    }

    public static async Task OfflineAsync(string? file, CancellationToken ct)
    {
        using var stream = file is null ? Stream.Null : new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        // Reference computed independently from the five legacy commands and the RGB565 test image.
        const string expected = "4771EF3E81A545685223763B78E3639D59680E31F6E1EB0424D2027A6C7EE892";
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var wire = new Capture(stream, digest);
        await using (var session = PanelSession.Connect(wire, true, ct))
        {
            var left = Frame(false);
            var right = Frame(true);
            var initial = await session.SendFrameAsync(left, ct: ct);
            var changed = await session.SendFrameAsync(right, ct: ct);
            var repeat = await session.SendFrameAsync(right, ct: ct);
            var full = await session.SendFrameAsync(right, forceFull: true, ct: ct);
            if (initial.BlocksSent != Blocks || full.BlocksSent != Blocks ||
                changed.BlocksSent != 474 || repeat.BlocksSent != 0)
                throw new InvalidDataException("Unexpected frame counts.");
            Console.WriteLine($"FULL={initial.BlocksSent} DELTA={changed.BlocksSent} REPEAT={repeat.BlocksSent} FORCE={full.BlocksSent}");
        }
        if (!wire.Closed || wire.LastCommand != 10) throw new InvalidDataException("Shutdown check failed.");
        var actual = Convert.ToHexString(digest.GetHashAndReset());
        if (actual != expected) throw new InvalidDataException($"Protocol trace changed. SHA256={actual}");
        Console.WriteLine($"PASS  离线模拟完成，共 {wire.TotalBytes:N0} 字节。没有访问串口。");
    }

    private sealed class Capture(Stream output, IncrementalHash digest) : IPanelWire
    {
        public long TotalBytes { get; private set; }
        public byte LastCommand { get; private set; }
        public bool Closed { get; private set; }
        public byte[] ReadPending() => [0x41];
        public void Wait(int milliseconds, CancellationToken ct) => ct.ThrowIfCancellationRequested();
        public void Dispose() => Closed = true;
        public int Write(byte[] packet)
        {
            ObjectDisposedException.ThrowIf(Closed, this);
            LastCommand = packet[4];
            digest.AppendData(packet);
            output.Write(packet);
            TotalBytes += packet.Length;
            return packet.Length;
        }
    }
}

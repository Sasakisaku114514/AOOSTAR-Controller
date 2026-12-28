using System.Buffers.Binary;
using System.Text;

namespace AOOSTAR.Adapters.UsbPanel;

/// <summary>Host protocol observed in AOOSTAR-X 1.3.6. No automatic registration.</summary>
public static class PanelProtocol
{
    public const int Width = 960;
    public const int Height = 376;
    public const int RgbaBytes = Width * Height * 4;
    public const int FrameBytes = Width * Height * 2;
    public const int BlockBytes = 47;
    public const int Blocks = FrameBytes / BlockBytes;
    public const int PacketBytes = 12 + BlockBytes;
    public const int BaudRate = 1_500_000;
    public const int TimeoutMs = 1000;
    public const ushort VendorId = 0x0416;
    public const ushort ProductId = 0x90A1;

    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly byte[] On = Convert.FromHexString("AA55AA550B000000");
    internal static readonly byte[] Off = Convert.FromHexString("AA55AA550A000000");
    internal static readonly byte[] Start = Convert.FromHexString("AA55AA550500000004000F2F00040B00");
    internal static readonly byte[] End = Convert.FromHexString("AA55AA5506000000");
    private static ReadOnlySpan<byte> Data => [0xAA, 0x55, 0xAA, 0x55, 8, 0, 0, 0];

    // AOOSTAR-X tests membership in the decoded reply, not equality with a single byte.
    public static bool LegacyHandshakeMatches(ReadOnlySpan<byte> reply)
    {
        try { return Utf8.GetString(reply).Contains('A'); }
        catch (DecoderFallbackException) { return false; }
    }

    public static void EncodeRgb565(ReadOnlySpan<byte> rgba, Span<byte> pixels)
    {
        if (rgba.Length != RgbaBytes) throw new ArgumentException("Expected one 960 x 376 RGBA32 frame.", nameof(rgba));
        if (pixels.Length != FrameBytes) throw new ArgumentException("Expected one RGB565 buffer.", nameof(pixels));
        for (int i = 0, j = 0; i < rgba.Length; i += 4, j += 2)
        {
            int rgb = (rgba[i] >> 3) << 11 | (rgba[i + 1] >> 2) << 5 | (rgba[i + 2] >> 3);
            BinaryPrimitives.WriteUInt16LittleEndian(pixels[j..], (ushort)rgb);
        }
    }

    internal static void PackBlock(Span<byte> packet, ReadOnlySpan<byte> frame, int offset)
    {
        // Odd block length deliberately splits RGB565 pixels across packet boundaries.
        Data.CopyTo(packet);
        BinaryPrimitives.WriteInt32LittleEndian(packet[8..], offset);
        frame.Slice(offset, BlockBytes).CopyTo(packet[12..]);
    }
}

public readonly record struct PanelFrameResult(int BlocksSent)
{
    public int WireBytes => PanelProtocol.Start.Length + PanelProtocol.PacketBytes * BlocksSent + PanelProtocol.End.Length;
}

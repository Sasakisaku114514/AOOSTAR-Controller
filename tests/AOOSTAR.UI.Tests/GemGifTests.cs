using System.IO;
using AOOSTAR.UI.Services;
using Xunit;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.UI.Tests;

public sealed class GemGifTests
{
    // A two-pixel logical screen with black and red palette entries. Each patch is one pixel.
    private static byte[] Clip(params (int x, int color, int disposal, int delay)[] frames)
    {
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer);
        w.Write("GIF89a"u8);
        w.Write(new byte[] { 2, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 0, 0 });
        foreach (var (x, color, disposal, delay) in frames)
        {
            w.Write(new byte[] { 0x21, 0xf9, 4, (byte)(disposal * 4 + 1) });
            w.Write((ushort)delay);
            w.Write(new byte[] { 0, 0, 0x2c, (byte)x, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, (byte)(0x44 + color * 8), 1, 0 });
        }
        w.Write((byte)0x3b);
        return buffer.ToArray();
    }

    private static string Color(ReadOnlyMemory<byte> data, int x, int y) =>
        Convert.ToHexString(data.Span.Slice(4 * (Width * y + x), 4));

    [Fact]
    public async Task PatchesRespectOffsetsTransparencyDelaysDisposalAndLoopReset()
    {
        var gif = await Task.Run(() => GemGif.Decode(Clip(
            (0, 1, 1, 12), (1, 1, 3, 4), (0, 0, 2, 0), (1, 1, 1, 50))));
        Assert.Equal(4, gif.Count);
        Assert.Equal(2, gif.SourceWidth);
        for (int loop = 0; loop < 2; loop++)
        {
            foreach (var (left, right, delay) in new[]
                { (true, false, 120), (true, true, 67), (true, false, 100), (false, true, 500) })
            {
                var frame = gif.Next(GifScale.Original, out int ms);
                Assert.Equal(delay, ms);
                Assert.Equal(left ? "FF0000FF" : "000000FF", Color(frame, 479, 187));
                Assert.Equal(right ? "FF0000FF" : "000000FF", Color(frame, 480, 187));
            }
        }
    }

    [Fact]
    public void PauseRedrawsWithoutAdvancingEvenWhenChangingScaleOrReachingTheLoopEnd()
    {
        var gif = GemGif.Decode(Clip((0, 1, 2, 10), (1, 1, 2, 10)));
        Assert.Equal("FF0000FF", Color(gif.Next(GifScale.Original, out _, true), 479, 187));
        Assert.Equal("FF0000FF", Color(gif.Next(GifScale.Fill, out var delay, true), 0, 0));
        Assert.Equal(Timeout.Infinite, delay);
        Assert.Equal("000000FF", Color(gif.Next(GifScale.Fill, out _), 0, 0));
        Assert.Equal("000000FF", Color(gif.Next(GifScale.Fill, out _, true), 0, 0));
        Assert.Equal("FF0000FF", Color(gif.Next(GifScale.Fill, out _), 0, 0));
    }

    [Fact]
    public void FittingAndFillingAreCenteredAndStaticImagesWaitForUserInput()
    {
        var gif = GemGif.Decode(Clip((0, 1, 0, 10)));
        var frame = gif.Next(GifScale.Fit, out var wait);
        Assert.Equal(Timeout.Infinite, wait);
        Assert.Equal("000000FF", Color(frame, 103, 0));
        Assert.Equal("FF0000FF", Color(frame, 104, 0));
        Assert.Equal("000000FF", Color(frame, 480, 0));
        frame = gif.Next(GifScale.Fill, out _);
        Assert.Equal("FF0000FF", Color(frame, 0, 0));
        Assert.Equal("000000FF", Color(frame, 480, 375));
    }

    [Fact]
    public void RejectsCorruptOversizeAndOutOfBoundsBeforeRendering()
    {
        var raw = Clip((0, 1, 1, 10));
        Assert.Throws<InvalidDataException>(() => GemGif.Decode("not an image"u8.ToArray()));
        Assert.Throws<EndOfStreamException>(() => GemGif.Decode(raw[..^1]));
        Assert.Throws<InvalidDataException>(() => GemGif.Decode(Clip((2, 1, 1, 1))));
        raw[7] = 128;
        Assert.Throws<GifSizeException>(() => GemGif.Decode(raw));
        Assert.Throws<GifSizeException>(() => GemGif.Decode(Clip(Enumerable.Repeat((0, 1, 1, 10), 501).ToArray())));
    }

    [Fact]
    public void InvalidReplacementKeepsPriorCopyAndRemovePreservesOriginal()
    {
        var dir = Directory.CreateTempSubdirectory();
        string source = Path.Combine(dir.FullName, "original.gif");
        var store = new PanelGifStore(Path.Combine(dir.FullName, "cache"));
        try
        {
            File.WriteAllBytes(source, Clip((0, 1, 1, 9), (1, 1, 1, 9)));
            Assert.Equal(2, store.Load(source).Count);
            File.WriteAllBytes(source, Clip((0, 1, 1, 9)));
            Assert.Throws<OperationCanceledException>(() => store.Load(source, new CancellationToken(true)));
            Assert.Throws<InvalidDataException>(() => store.Load("relative.gif"));
            Assert.Throws<InvalidDataException>(() => store.Load(source + ".txt"));
            Assert.Equal(2, store.Load().Count);
            File.WriteAllText(source, "invalid");
            Assert.Throws<InvalidDataException>(() => store.Load(source));
            Assert.Equal(2, store.Load().Count);
            store.Remove();
            Assert.False(store.Exists);
            Assert.Equal("invalid", File.ReadAllText(source));
        }
        finally { dir.Delete(recursive: true); }
    }
}
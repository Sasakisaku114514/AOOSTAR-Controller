using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.UI.Services;

internal enum GifScale { Fit, Fill, Original }

internal sealed class GemGif
{
    internal const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxFrames = 500, MaxCanvas = 4096 * 1024, MaxPixels = 32 * 1024 * 1024;
    private readonly record struct Region(int X, int Y, int W, int H, int Delay, int Disposal, uint Background);
    private sealed record Patch(Region Region, uint[] Pixels);
    private readonly Patch[] _frames;
    private readonly uint[] _canvas;
    private readonly uint[]? _restore;
    private readonly byte[] _output = new byte[RgbaBytes];
    private readonly int[] _columns = new int[Width], _rows = new int[Height];
    private GifScale? _scale;
    private int _index;
    private bool _composed;

    internal int SourceWidth { get; }
    internal int SourceHeight { get; }
    internal int Count => _frames.Length;

    private GemGif(int width, int height, Patch[] frames)
    {
        SourceWidth = width;
        SourceHeight = height;
        _frames = frames;
        _canvas = new uint[width * height];
        if (frames.Any(f => f.Region.Disposal == 3)) _restore = new uint[_canvas.Length];
    }

    internal static GemGif Decode(byte[] data)
    {
        if (data.Length > MaxFileBytes) throw new GifSizeException();
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(stream);
        var signature = reader.ReadBytes(6).AsSpan();
        if (!signature.SequenceEqual("GIF89a"u8) && !signature.SequenceEqual("GIF87a"u8))
            throw new InvalidDataException();
        int width = reader.ReadUInt16(), height = reader.ReadUInt16();
        if (width == 0 || height == 0) throw new InvalidDataException();
        if (width > 4096 || height > 4096 || width * height > MaxCanvas) throw new GifSizeException();

        // Bound the work before asking WIC to decompress any image data.
        int flags = reader.ReadByte(), backgroundIndex = reader.ReadByte();
        reader.ReadByte();
        uint background = 0xff000000;
        int Colors(int packed) => (packed & 128) == 0 ? 0 : 2 << (packed & 7);
        for (int i = 0; i < Colors(flags); ++i)
        {
            uint rgb = reader.ReadByte() | (uint)reader.ReadByte() << 8 | (uint)reader.ReadByte() << 16;
            if (i == backgroundIndex) background |= rgb;
        }
        void SkipBlocks()
        {
            for (int n = reader.ReadByte(); n != 0; n = reader.ReadByte()) stream.Position += n;
        }

        var regions = new List<Region>();
        int delay = 100, disposal = 0, total = 0;
        bool transparent = false;
        while (true)
        {
            int marker = reader.ReadByte();
            if (marker == 0x3b) break;
            if (marker == 0x21)
            {
                if (reader.ReadByte() != 0xf9) { SkipBlocks(); continue; }
                if (reader.ReadByte() != 4) throw new InvalidDataException();
                int graphics = reader.ReadByte();
                disposal = (graphics >> 2) & 7;
                transparent = (graphics & 1) != 0;
                delay = reader.ReadUInt16() * 10;
                reader.ReadByte();
                if (reader.ReadByte() != 0 || disposal > 3) throw new InvalidDataException();
                continue;
            }
            if (marker != 0x2c) throw new InvalidDataException();
            int x = reader.ReadUInt16(), y = reader.ReadUInt16(), w = reader.ReadUInt16(), h = reader.ReadUInt16();
            if (w == 0 || h == 0 || x + w > width || y + h > height) throw new InvalidDataException();
            if (regions.Count >= MaxFrames || (total += w * h) > MaxPixels) throw new GifSizeException();
            regions.Add(new(x, y, w, h, delay == 0 ? 100 : delay, disposal, transparent ? 0xff000000 : background));
            int colors = Colors(reader.ReadByte());
            stream.Position += 3 * colors;
            reader.ReadByte();
            SkipBlocks();
            (delay, disposal, transparent) = (100, 0, false);
        }
        if (regions.Count == 0) throw new InvalidDataException();
        stream.Position = 0;
        var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        if (decoder.Frames.Count != regions.Count) throw new InvalidDataException();
        var frames = new Patch[regions.Count];
        for (int i = 0; i < frames.Length; ++i)
        {
            var r = regions[i];
            var frame = decoder.Frames[i];
            if (frame.PixelWidth != r.W || frame.PixelHeight != r.H) throw new InvalidDataException();
            var pixels = new uint[r.W * r.H];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, r.W * 4, 0);
            for (int j = 0; j < pixels.Length; ++j)
            {
                uint p = pixels[j];
                pixels[j] = (p & 0xff00ff00) | ((p & 255) << 16) | ((p >> 16) & 255);
            }
            frames[i] = new(r, pixels);
        }
        return new(width, height, frames);
    }

    private void Map(GifScale scale)
    {
        _scale = scale;
        double sx = (double)Width / SourceWidth, sy = (double)Height / SourceHeight;
        double zoom = scale switch
        {
            GifScale.Fill => Math.Max(sx, sy),
            GifScale.Original => 1,
            _ => Math.Min(sx, sy)
        };
        void Axis(int[] map, int source, int stride)
        {
            for (int i = 0; i < map.Length; ++i)
            {
                int at = (int)Math.Floor((i + 0.5 - map.Length / 2.0) / zoom + source / 2.0);
                map[i] = (uint)at < (uint)source ? at * stride : -1;
            }
        }
        Axis(_columns, SourceWidth, 1);
        Axis(_rows, SourceHeight, SourceWidth);
    }

    internal void Rewind() => (_index, _composed) = (0, false);

    // Called only after the previous transfer has completed. One reusable RGBA output buffer.
    internal ReadOnlyMemory<byte> Next(GifScale scale, out int delayMs, bool paused = false)
    {
        if (_scale != scale) Map(scale);
        delayMs = Timeout.Infinite;
        if (!_composed || !paused)
        {
            int duration = Compose();
            _composed = true;
            if (!paused && Count > 1) delayMs = Math.Max(67, duration);
        }
        return Draw();
    }

    private int Compose()
    {
        if (_index == 0) Array.Fill(_canvas, _frames[0].Region.Background);
        else
        {
            var last = _frames[_index - 1].Region;
            if (last.Disposal == 2)
                for (int y = last.Y; y < last.Y + last.H; ++y)
                    _canvas.AsSpan(y * SourceWidth + last.X, last.W).Fill(last.Background);
            if (last.Disposal == 3) _restore!.CopyTo(_canvas, 0);
        }
        var patch = _frames[_index];
        var r = patch.Region;
        if (r.Disposal == 3) _canvas.CopyTo(_restore!, 0);
        for (int y = 0; y < r.H; ++y)
        {
            int dest = (y + r.Y) * SourceWidth + r.X;
            for (int x = 0; x < r.W; ++x)
            {
                uint pixel = patch.Pixels[y * r.W + x];
                if ((pixel >> 24) != 0) _canvas[dest + x] = pixel;
            }
        }
        _index = (_index + 1) % Count;
        return r.Delay;
    }

    private ReadOnlyMemory<byte> Draw()
    {
        var output = MemoryMarshal.Cast<byte, uint>(_output.AsSpan());
        for (int y = 0; y < Height; ++y)
        {
            var row = output.Slice(y * Width, Width);
            int offset = _rows[y];
            if (offset < 0) { row.Fill(0xff000000); continue; }
            for (int x = 0; x < Width; ++x)
                row[x] = _columns[x] < 0 ? 0xff000000 : _canvas[offset + _columns[x]];
        }
        return _output;
    }
}

internal sealed class GifSizeException : Exception;

internal sealed class PanelGifStore(string directory)
{
    private readonly string _path = Path.Combine(directory, "panel.gif");
    internal bool Exists => File.Exists(_path);

    internal GemGif Load(string? import = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (import != null && (!Path.IsPathFullyQualified(import) ||
            !string.Equals(Path.GetExtension(import), ".gif", StringComparison.OrdinalIgnoreCase) ||
            import.StartsWith(@"\\.\", StringComparison.Ordinal) || import.StartsWith(@"\\?\", StringComparison.Ordinal)))
            throw new InvalidDataException();
        byte[] data;
        using (var file = File.OpenRead(import ?? _path))
        {
            if (file.Length > GemGif.MaxFileBytes) throw new GifSizeException();
            data = new byte[(int)file.Length];
            file.ReadExactly(data);
        }
        token.ThrowIfCancellationRequested();
        var gif = GemGif.Decode(data);
        token.ThrowIfCancellationRequested();
        if (import == null) return gif;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            File.WriteAllBytes(temp, data);
            token.ThrowIfCancellationRequested();
            File.Move(temp, _path, true);
        }
        finally { File.Delete(temp); }
        return gif;
    }

    internal void Remove() => File.Delete(_path);
}

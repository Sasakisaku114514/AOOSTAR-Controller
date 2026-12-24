using System.Runtime.InteropServices;

namespace AOOSTAR.Setup;

// Windows GDI+ keeps transparent edges smooth without adding a desktop framework
// to the self-contained bootstrapper. Existing GDI controls remain the fallback.
internal sealed class SetupArt : IDisposable
{
    private nint _token, _stream, _image;

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        internal uint Version;
        internal nint Debug;
        internal int NoThread, NoCodecs;
    }

    internal SetupArt(string resource)
    {
        try
        {
            var options = new Startup { Version = 1, NoCodecs = 1 };
            if (GdiplusStartup(out var token, ref options, 0) != 0) return;
            _token = token;
            using var file = typeof(SetupArt).Assembly.GetManifestResourceStream(resource);
            if (file is null) return;
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            _stream = SHCreateMemStream(bytes, (uint)bytes.Length);
            if (_stream != 0 && GdipLoadImageFromStream(_stream, out var image) == 0) _image = image;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_image != 0) GdipDisposeImage(_image);
        if (_stream != 0) Marshal.Release(_stream);
        if (_token != 0) GdiplusShutdown(_token);
        _token = _stream = _image = 0;
    }

    internal bool Brand(nint dc, int x, int y, int width, int height)
    {
        if (_image == 0 || GdipCreateFromHDC(dc, out var g) != 0) return false;
        try
        {
            GdipSetInterpolationMode(g, 7);
            GdipSetPixelOffsetMode(g, 4);
            return GdipDrawImageRectI(g, _image, x, y, width, height) == 0;
        }
        finally { GdipDeleteGraphics(g); }
    }

    private static uint Argb(int bgr) => 0xff000000u | (uint)((bgr & 255) << 16 | (bgr & 0xff00) | bgr >> 16);

    internal bool Box(nint dc, int x, int y, int w, int h, int radius, int body, int edge, int line)
    {
        if (_token == 0 || w <= line || h <= line || GdipCreateFromHDC(dc, out var g) != 0) return false;
        try
        {
            GdipSetSmoothingMode(g, 4);
            GdipSetPixelOffsetMode(g, 4);
            if (edge == body) return Fill(g, x, y, w, h, radius, body);
            return Fill(g, x, y, w, h, radius, edge) &&
                Fill(g, x + line, y + line, w - line * 2, h - line * 2, radius - line, body);
        }
        finally { GdipDeleteGraphics(g); }
    }

    private static bool Fill(nint g, int x, int y, int w, int h, int radius, int rgb)
    {
        int d = Math.Min(Math.Min(w,h), radius * 2);
        if (d < 1 || GdipCreatePath(0, out var path) != 0) return false;
        try
        {
            if (GdipAddPathArcI(path, x, y, d, d, 180, 90) != 0 ||
                GdipAddPathArcI(path, x+w-d, y, d, d, 270, 90) != 0 ||
                GdipAddPathArcI(path, x+w-d, y+h-d, d, d, 0, 90) != 0 ||
                GdipAddPathArcI(path, x, y+h-d, d, d, 90, 90) != 0 ||
                GdipClosePathFigure(path) != 0 || GdipCreateSolidFill(Argb(rgb), out var ink) != 0) return false;
            try { return GdipFillPath(g, ink, path) == 0; }
            finally { GdipDeleteBrush(ink); }
        }
        finally { GdipDeletePath(path); }
    }

    private const string Plus = "gdiplus.dll";
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport("shlwapi.dll")] private static extern nint SHCreateMemStream(byte[] data, uint count);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdiplusStartup(out nint token, ref Startup options, nint output);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern void GdiplusShutdown(nint token);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipCreateFromHDC(nint dc, out nint g);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipDeleteGraphics(nint g);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipSetInterpolationMode(nint g, int mode);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipSetSmoothingMode(nint g, int mode);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipSetPixelOffsetMode(nint g, int mode);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipLoadImageFromStream(nint stream, out nint image);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipDisposeImage(nint image);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipDrawImageRectI(nint g, nint image, int x, int y, int w, int h);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipCreatePath(int mode, out nint path);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipAddPathArcI(nint path, int x, int y, int w, int h, float a, float b);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipClosePathFigure(nint path);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipDeletePath(nint path);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipCreateSolidFill(uint rgb, out nint brush);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipDeleteBrush(nint brush);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32), DllImport(Plus)] private static extern int GdipFillPath(nint g, nint brush, nint path);
}

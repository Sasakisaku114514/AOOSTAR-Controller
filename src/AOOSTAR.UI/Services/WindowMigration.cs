using System.Runtime.InteropServices;
using AOOSTAR.Application.Display;

namespace AOOSTAR.UI.Services;

internal static class WindowMigration
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        internal uint Size, Flags, Show;
        internal int MinX, MinY, MaxX, MaxY;
        internal Rect Normal;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { internal int Size; internal Rect Full, Work; internal uint Flags; }
    private delegate bool Visitor(nint h, nint state);
    [DllImport("user32")] private static extern bool EnumWindows(Visitor callback, nint state);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32")] private static extern bool IsHungAppWindow(nint h);
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern nint GetWindow(nint h, uint command);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetStyle(nint h, int index);
    [DllImport("user32", EntryPoint = "GetWindowTextLengthW")] private static extern int TitleLength(nint h);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint h, out uint pid);
    [DllImport("user32")] private static extern bool GetWindowPlacement(nint h, ref Placement p);
    [DllImport("user32")] private static extern bool SetWindowPlacement(nint h, in Placement p);
    [DllImport("user32")] private static extern nint MonitorFromRect(in Rect r, uint flags);
    [DllImport("user32")] private static extern nint MonitorFromWindow(nint h, uint flags);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint h, int key, out int value, int size);

    internal static DisplayRect Fit(DisplayRect area, int width, int height, int index)
    {
        width = Math.Clamp(width, 1, area.Width);
        height = Math.Clamp(height, 1, area.Height);
        int x = area.Left + Math.Min(index % 8 * 24, area.Width - width);
        int y = area.Top + Math.Min(index % 8 * 24, area.Height - height);
        return new(x, y, x + width, y + height);
    }

    private sealed record Entry(nint Handle, uint Pid, Placement Before);
    private static bool Place(Entry item, Placement p, nint monitor)
    {
        if (GetWindowThreadProcessId(item.Handle, out var pid) == 0 ||
            pid == 0 || pid != item.Pid || IsHungAppWindow(item.Handle)) return false;
        p.Flags |= 4; // WPF_ASYNCWINDOWPLACEMENT, avoid waiting indefinitely on another UI thread.
        if (!SetWindowPlacement(item.Handle, in p)) return false;
        for (int retry = 0; retry < 20; retry++)
        {
            Thread.Sleep(25);
            var read = new Placement { Size = p.Size };
            if (GetWindowPlacement(item.Handle, ref read) &&
                Math.Abs((long)read.Normal.Left - p.Normal.Left) <= 8 &&
                Math.Abs((long)read.Normal.Top - p.Normal.Top) <= 8 &&
                Math.Abs((long)read.Normal.Right - p.Normal.Right) <= 8 &&
                Math.Abs((long)read.Normal.Bottom - p.Normal.Bottom) <= 8 &&
                (monitor == 0 || MonitorFromWindow(item.Handle, 0) == monitor)) return true;
        }
        return false;
    }

    internal static (string Outcome, int Count) Run(DisplayRect target, IProgress<string> progress, CancellationToken token)
    {
        var full = new Rect { Left = target.Left, Top = target.Top, Right = target.Right, Bottom = target.Bottom };
        var monitor = MonitorFromRect(in full, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info) || !info.Full.Equals(full)) return ("NoPanel", 0);
        // WINDOWPLACEMENT uses workspace coordinates (tool windows are excluded).
        var area = new DisplayRect(full.Left, full.Top, full.Left + info.Work.Right - info.Work.Left,
            full.Top + info.Work.Bottom - info.Work.Top);
        var list = new List<Entry>();
        bool ok = EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || h == GetShellWindow() || GetWindow(h, 4) != 0 ||
                (GetStyle(h, -20) & 0x08000080) != 0 || (GetStyle(h, -16) & 0x40000000) != 0 ||
                TitleLength(h) == 0 || DwmGetWindowAttribute(h, 14, out int cloaked, 4) != 0 || cloaked != 0) return true;
            if (GetWindowThreadProcessId(h, out var pid) == 0 || pid == 0 ||
                pid == Environment.ProcessId || MonitorFromWindow(h, 0) == monitor) return true;
            var p = new Placement { Size = (uint)Marshal.SizeOf<Placement>() };
            if (!GetWindowPlacement(h, ref p) || IsHungAppWindow(h)) return false;
            list.Add(new(h, pid, p));
            return true;
        }, 0);
        if (!ok) return ("RolledBack", 0);
        var changed = new Stack<Entry>();
        try
        {
            var started = Environment.TickCount64;
            foreach (var item in list)
            {
                token.ThrowIfCancellationRequested();
                if (Environment.TickCount64 - started > 15000 || MonitorFromRect(in full, 0) != monitor)
                    throw new TimeoutException();
                var p = item.Before;
                var r = Fit(area, p.Normal.Right - p.Normal.Left, p.Normal.Bottom - p.Normal.Top, changed.Count);
                p.Normal = new Rect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
                if (p.Show == 1) p.Show = 4; // SW_SHOWNOACTIVATE
                changed.Push(item);
                if (!Place(item, p, monitor)) throw new InvalidOperationException();
                progress.Report($"{changed.Count} / {list.Count}");
            }
            return ("Moved", changed.Count);
        }
        catch (Exception)
        {
            int failures = 0;
            foreach (var item in changed)
                if (!Place(item, item.Before, 0)) failures++;
            return failures == 0 ? ("RolledBack", changed.Count) : ("Partial", failures);
        }
    }
}

using System.Runtime.InteropServices;

namespace AOOSTAR.Linux.Control;

internal interface ISmu
{
    Limits Read();
    void Write(int field, int watts);
}

internal sealed class Smu : ISmu, IDisposable
{
    private const string Library = "libryzenadj.so";
    private nint context;

    [DllImport(Library)] private static extern nint init_ryzenadj();
    [DllImport(Library)] private static extern int init_table(nint p);
    [DllImport(Library)] private static extern int get_table_ver(nint p);
    [DllImport(Library)] private static extern int refresh_table(nint p);
    [DllImport(Library)] private static extern void cleanup_ryzenadj(nint p);
    [DllImport(Library)] private static extern float get_stapm_limit(nint p);
    [DllImport(Library)] private static extern float get_slow_limit(nint p);
    [DllImport(Library)] private static extern float get_fast_limit(nint p);
    [DllImport(Library)] private static extern int set_stapm_limit(nint p, uint value);
    [DllImport(Library)] private static extern int set_slow_limit(nint p, uint value);
    [DllImport(Library)] private static extern int set_fast_limit(nint p, uint value);

    static Smu() => NativeLibrary.SetDllImportResolver(typeof(Smu).Assembly, (name, _, _) =>
        name == Library ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, name)) : 0);

    private nint Context
    {
        get
        {
            if (context != 0) return context;
            context = init_ryzenadj();
            if (context == 0 || init_table(context) != 0 || get_table_ver(context) != 0x64020c)
            {
                Dispose();
                throw new IOException("Unrecognized 395 power table");
            }
            return context;
        }
    }

    public Limits Read()
    {
        var p = Context;
        if (refresh_table(p) != 0) throw new IOException("SMU feedback unavailable");
        static int Watts(float value) => float.IsFinite(value) && value is >= 39 and <= 141 &&
            Math.Abs(value - Math.Round(value)) < 0.05 ? (int)Math.Round(value) : throw new IOException("Power outside table");
        var limits = new Limits(Watts(get_stapm_limit(p)), Watts(get_slow_limit(p)), Watts(get_fast_limit(p)));
        return limits.Valid ? limits : throw new IOException("Invalid power hierarchy");
    }

    public void Write(int field, int watts)
    {
        if (watts is < 40 or > 140 || field != 2 && watts > 120) throw new ArgumentOutOfRangeException(nameof(watts));
        uint mw = (uint)watts * 1000;
        int rc = field switch
        {
            0 => set_stapm_limit(Context, mw),
            1 => set_slow_limit(Context, mw),
            2 => set_fast_limit(Context, mw),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        if (rc != 0) throw new IOException($"Power field {field} rejected ({rc})");
    }

    internal void Invalidate()
    {
        if (context != 0) cleanup_ryzenadj(context);
        context = 0;
    }

    public void Dispose() => Invalidate();
}

internal static class PowerWrite
{
    internal static void Apply(ISmu smu, Limits before, Limits target)
    {
        if (!before.Valid || !target.Valid) throw new IOException("Invalid limit");
        if (before == target) return;
        try
        {
            Change(smu, before, target);
        }
        catch (IOException)
        {
            var current = smu.Read();
            if (current != before) Change(smu, current, before);
            throw;
        }
    }

    private static void Change(ISmu smu, Limits before, Limits target)
    {
        int[] old = [before.Stapm, before.Slow, before.Fast];
        int[] next = [target.Stapm, target.Slow, target.Fast];
        // Expand the outer limit first and contract the inner one first.
        for (int i = 2; i >= 0; --i)
            if (next[i] > old[i]) smu.Write(i, next[i]);
        for (int i = 0; i < 3; ++i)
            if (next[i] < old[i]) smu.Write(i, next[i]);
        for (int i = 0; i < 5; i++)
        {
            Thread.Sleep(120);
            if (smu.Read() == target) return;
        }
        throw new IOException("SMU did not acknowledge target");
    }
}

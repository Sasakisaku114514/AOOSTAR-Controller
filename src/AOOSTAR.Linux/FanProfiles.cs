using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AOOSTAR.Domain;

namespace AOOSTAR.Linux;

internal sealed record FanProfile(string Name, int[] Points);

[JsonSerializable(typeof(FanProfile[]))]
internal partial class FanProfileJson : JsonSerializerContext;

internal enum ProfileResult { Ok, Name, Duplicate, Full, Changed, File, Curve }

internal sealed class FanProfiles(string path)
{
    internal const int MaxCount = 20, MaxName = 24;
    internal FanProfile[] Items { get; private set; } = [];
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name)
        && name == name.Trim() && name.EnumerateRunes().Count() <= MaxName && !name.Any(char.IsControl);

    internal static bool ValidCurve(int[]? points)
    {
        try { NexControl.Curve(3, points); return true; }
        catch (ArgumentException) { return false; }
    }

    internal bool Read()
    {
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 32768) return false;
            var data = JsonSerializer.Deserialize(file, FanProfileJson.Default.FanProfileArray);
            if (data == null || data.Length > MaxCount ||
                data.Any(item => item == null || !ValidName(item.Name) || !ValidCurve(item.Points)) ||
                data.Select(item => item.Name).Distinct(Names).Count() != data.Length) return false;
            Items = data;
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { Items = []; return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    internal ProfileResult Save(string name, int[] points, FanProfile? original = null)
    {
        name = name.Trim();
        if (!ValidName(name)) return ProfileResult.Name;
        if (!ValidCurve(points)) return ProfileResult.Curve;
        return Commit(original, new(name, [.. points]));
    }

    internal ProfileResult Delete(FanProfile original) => Commit(original, null);

    private ProfileResult Commit(FanProfile? original, FanProfile? replacement)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var guard = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            // Another desktop window may have saved a different profile while the editor was open.
            if (!Read()) return ProfileResult.File;
            var next = Items.ToList();
            int index = next.FindIndex(p => Names.Equals(p.Name, original?.Name));
            if (original != null && (index < 0 || !original.Points.SequenceEqual(next[index].Points)))
                return ProfileResult.Changed;
            if (replacement == null) next.RemoveAt(index);
            else
            {
                if (next.Any(p => Names.Equals(p.Name, replacement.Name) && !Names.Equals(p.Name, original?.Name)))
                    return ProfileResult.Duplicate;
                if (index >= 0) next[index] = replacement;
                else if (next.Count >= MaxCount) return ProfileResult.Full;
                else next.Add(replacement);
            }
            var items = next.ToArray();
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(file, items, FanProfileJson.Default.FanProfileArray);
                File.Move(temp, path, true);
                Items = items;
                return ProfileResult.Ok;
            }
            finally { File.Delete(temp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ProfileResult.File; }
    }
}

internal readonly record struct CurveRange(int MinTemp, int MaxTemp, int MinDuty, int MaxDuty)
{
    internal static CurveRange For(int[] curve, int point)
    {
        const double slope = FanCurvePresets.MaxSlopePerDegree;
        static int Gap(int duty) => Math.Max(1, (int)Math.Ceiling(duty / slope));
        int i = point * 2;
        int t = curve[i], d = curve[i + 1];
        int left = i == 0 ? 10 : curve[i - 2] + Gap(d - curve[i - 1]);
        int right = curve[i + 2] - Gap(curve[i + 3] - d);
        int low = Math.Max(i == 0 ? 30 : curve[i - 1], curve[i + 3] - (int)((curve[i + 2] - t) * slope));
        int high = Math.Min(curve[i + 3], i == 0 ? 100 : curve[i - 1] + (int)((t - curve[i - 2]) * slope));
        return new(left, i == 0 ? Math.Min(40, right) : right, low, high);
    }
}

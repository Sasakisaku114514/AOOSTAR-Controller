using AOOSTAR.Domain;

namespace AOOSTAR.Linux;

internal sealed class CurveChanges
{
    private readonly List<(int[] Curve, int Point)> undo = [], redo = [];
    internal bool CanUndo => undo.Count > 0;
    internal bool CanRedo => redo.Count > 0;

    internal void Record(int[] before, int[] after, int point)
    {
        if (before.SequenceEqual(after)) return;
        if (undo.Count >= 64) undo.RemoveAt(0);
        undo.Add(([.. before], point));
        redo.Clear();
    }

    internal (int[] Curve, int Point) Step(int[] curve, int point, bool forward)
    {
        var source = forward ? redo : undo;
        if (source.Count == 0) return (curve, point);
        (forward ? undo : redo).Add(([.. curve], point));
        var entry = source[^1];
        source.RemoveAt(source.Count - 1);
        return entry;
    }

    internal static (int[] Curve, int Point)? Resize(int[] points, int point, bool insert)
    {
        int count = points.Length / 2;
        if (!insert)
        {
            if (count <= FanCurve.MinPoints || point <= 0 || point >= count - 1) return null;
            int i = point * 2;
            return ([.. points[..i], .. points[(i + 2)..]], point - 1);
        }

        if (count >= FanCurve.MaxPoints) return null;
        foreach (int slot in Enumerable.Range(0, count - 1).OrderBy(k => Math.Abs(k - point)))
        {
            int i = slot * 2;
            int span = points[i + 2] - points[i];
            for (int left = span / 2; left > 0; left--)
            {
                int duty = points[i + 1] + (int)Math.Round((points[i + 3] - points[i + 1]) * left / (double)span);
                int[] next = [.. points[..(i + 2)], points[i] + left, duty, .. points[(i + 2)..]];
                if (FanProfiles.ValidCurve(next)) return (next, slot + 1);
            }
        }
        return null;
    }
}

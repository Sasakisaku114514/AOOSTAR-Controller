namespace AOOSTAR.Linux.Tests;

public sealed class FanProfileTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string FileName => Path.Combine(directory.FullName, "fan-profiles.json");
    public void Dispose() => directory.Delete(true);

    [Fact]
    public void SaveAsAndDeleteDoNotChangeTheOriginalOrLastAppliedCurve()
    {
        var db = new FanProfiles(FileName);
        int[] balanced = NexControl.Template(1);
        var preferences = new Preferences { SavedCurve = [.. balanced] };
        string settings = Path.Combine(directory.FullName, "desktop.json");
        preferences.Save(settings);
        Assert.Equal(ProfileResult.Ok, db.Save("  夜间  ", balanced));
        balanced[5]++;
        Assert.NotEqual(balanced[5], db.Items[0].Points[5]);
        Assert.Equal(ProfileResult.Ok, db.Save("Office", balanced));
        var reopened = new FanProfiles(FileName);
        Assert.True(reopened.Read());
        Assert.Equal("夜间", reopened.Items[0].Name);
        Assert.Equal(NexControl.Template(1), reopened.Items[0].Points);
        Assert.Equal(balanced, reopened.Items[1].Points);
        Assert.Equal(ProfileResult.Ok, reopened.Delete(reopened.Items[1]));
        Assert.True(db.Read());
        Assert.Single(db.Items);
        Assert.Equal(NexControl.Template(1), Preferences.Load(settings).SavedCurve);
    }

    [Fact]
    public void EditorsMergeDifferentNamesAndRejectStaleOverwrites()
    {
        var a = new FanProfiles(FileName);
        var b = new FanProfiles(FileName);
        Assert.Equal(ProfileResult.Ok, a.Save("Office", NexControl.Template(1)));
        var before = a.Items.Single();
        Assert.True(b.Read());
        Assert.Equal(ProfileResult.Ok, b.Save("Other", NexControl.Template(2)));
        Assert.Equal(ProfileResult.Ok, a.Save("Office", NexControl.Template(0), before));
        Assert.Equal(2, a.Items.Length);
        Assert.Equal(ProfileResult.Changed, b.Delete(before));
        Assert.Equal(ProfileResult.Changed, b.Save("Office", NexControl.Template(2), before));
        Assert.Equal(ProfileResult.Duplicate, a.Save(" OFFICE ", NexControl.Template(0)));
        Assert.True(b.Read());
        Assert.Equal(NexControl.Template(0), b.Items[0].Points);
    }

    [Fact]
    public void RejectsInvalidNamesAndCurvesAndCountsUnicodeCharacters()
    {
        var db = new FanProfiles(FileName);
        var curve = NexControl.Template(2);
        foreach (string name in new[] { " ", "a\nb", new string('x', 25) })
            Assert.Equal(ProfileResult.Name, db.Save(name, curve));
        Assert.Equal(ProfileResult.Curve, db.Save("invalid", [10, 30]));
        Assert.False(File.Exists(FileName));
        Assert.Equal(ProfileResult.Ok, db.Save(new string('风', 23) + "🌙", curve));
        for (int i = 1; i < 20; ++i)
            Assert.Equal(ProfileResult.Ok, db.Save("Fan " + i, curve));
        Assert.Equal(ProfileResult.Full, db.Save("extra", curve));
        Assert.Equal(ProfileResult.Ok, db.Save(db.Items[0].Name, NexControl.Template(0), db.Items[0]));
        Assert.Equal(20, db.Items.Length);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"Name\":\"bad\",\"Points\":null}]")]
    [InlineData("[{\"Name\":\"bad\",\"Points\":[30,200]}]")]
    public void BrokenFilesRemainUntouched(string data)
    {
        File.WriteAllText(FileName, data);
        var db = new FanProfiles(FileName);
        Assert.False(db.Read());
        Assert.Equal(ProfileResult.File, db.Save("test", NexControl.Template(1)));
        Assert.Equal(data, File.ReadAllText(FileName));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void SliderExtremesKeepTemperatureOrderAndDutySlopeValid(int tier)
    {
        var sample = NexControl.Template(tier);
        var rng = new Random(191 + tier);
        for (int i = 0; i < 240; i++)
        {
            int p = rng.Next(7);
            var range = CurveRange.For(sample, p);
            Assert.InRange(sample[2 * p], range.MinTemp, range.MaxTemp);
            Assert.InRange(sample[2 * p + 1], range.MinDuty, range.MaxDuty);
            foreach (var (index, value) in new[] { (0, range.MinTemp), (0, range.MaxTemp), (1, range.MinDuty), (1, range.MaxDuty) })
            {
                int[] copy = [.. sample];
                copy[2 * p + index] = value;
                Assert.True(FanProfiles.ValidCurve(copy));
            }
            if (rng.Next(2) == 0) sample[2 * p] = rng.Next(range.MinTemp, range.MaxTemp + 1);
            else sample[2 * p + 1] = rng.Next(range.MinDuty, range.MaxDuty + 1);
        }
        Assert.Equal(100, sample[^1]);
        Assert.Equal(100, sample[^2]);
    }

    [Fact]
    public void FanEditorPreservesAnchorsAndBranchesHistory()
    {
        int[] original = NexControl.Template(1);
        var h = new CurveChanges();
        Assert.Null(CurveChanges.Resize(original, 2, true));
        Assert.Null(CurveChanges.Resize(original, 0, false));
        Assert.Null(CurveChanges.Resize(original, 7, false));
        var small = CurveChanges.Resize(original, 2, false)!.Value;
        Assert.Equal(14, small.Curve.Length);
        Assert.True(FanProfiles.ValidCurve(small.Curve));
        h.Record(original, small.Curve, 2);
        var back = h.Step(small.Curve, small.Point, false);
        Assert.Equal(original, back.Curve);
        Assert.Equal(2, back.Point);
        Assert.True(h.CanRedo);
        var forward = h.Step(back.Curve, back.Point, true);
        Assert.Equal(small.Curve, forward.Curve);
        var enlarged = CurveChanges.Resize(small.Curve, 1, true)!.Value;
        Assert.True(FanProfiles.ValidCurve(enlarged.Curve));
        Assert.Equal(16, enlarged.Curve.Length);
        h.Step(forward.Curve, forward.Point, false);
        h.Record(original, enlarged.Curve, 2);
        Assert.False(h.CanRedo);
        Assert.Equal(NexControl.Template(1), original);
        while (small.Curve.Length > 6)
            small = CurveChanges.Resize(small.Curve, 1, false)!.Value;
        Assert.Null(CurveChanges.Resize(small.Curve, 1, false));
        Assert.True(FanProfiles.ValidCurve(small.Curve));
    }

    [Theory]
    [InlineData(898, 108)]
    [InlineData(520, 108)]
    [InlineData(1460, 200)]
    public void CurveDraggingUsesRenderedCoordinatesAndLocksTheLastPoint(int width, int height)
    {
        var plot = new CurvePlot(width, height);
        var points = NexControl.Template(1);
        Assert.Equal(-1, plot.Hit(points, 10, 10));
        Assert.Equal(-1, plot.Hit(points, plot.X(100), plot.Y(100)));
        Assert.False(plot.Move(points, 7, 0, 0));
        Assert.Equal(2, plot.Hit(points, plot.X(60), plot.Y(45)));
        Assert.True(plot.Move(points, 2, plot.X(62), plot.Y(50)));
        Assert.Equal(62, points[4]);
        Assert.Equal(50, points[5]);
        for (int i = 0; i < 7; ++i)
        {
            plot.Move(points, i, -100, 2000);
            Assert.True(FanProfiles.ValidCurve(points));
            plot.Move(points, i, 2000, -100);
            Assert.True(FanProfiles.ValidCurve(points));
        }
    }
}

namespace AOOSTAR.Linux.Tests;

public sealed class PowerEditorTests
{
    private static readonly ControlReply Live = new(-1, 1, NexControl.Target(1), 0, 1);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PresetDiscardsCustomDraftAndSendsOnlyPreset(int mode)
    {
        var editor = new PowerEditor();
        Assert.Null(editor.Select(3, Live, 85));
        Assert.Equal(new ControlRequest("power", mode), editor.Select(mode, Live, 85));
        Assert.False(editor.Open);
        Assert.Null(editor.Apply(85));
    }

    [Fact]
    public void OpeningAndClosingEditorNeverWritesPower()
    {
        var editor = new PowerEditor();
        Assert.Null(editor.Select(3, Live, 86));
        Assert.True(editor.Open);
        Assert.Equal(86, editor.InitialWatts);
        Assert.Null(editor.Select(3, Live, 86));
        Assert.False(editor.Open);
        Assert.Null(editor.Apply(86));
    }

    [Fact]
    public void CustomStartsWithCurrentLimitThenSavedStartupThenLocalDraft()
    {
        var editor = new PowerEditor();
        var saved = Live with { Startup = new(true, FanStartup.Never, 3, 76, -1, false, false, false) };
        var active = saved with { Power = 3, Limits = NexControl.Target(3, 98) };
        editor.Select(3, active, 85);
        Assert.Equal(98, editor.InitialWatts);
        editor.Close();
        editor.Select(3, saved, 85);
        Assert.Equal(76, editor.InitialWatts);
        editor.Close();
        editor.Select(3, Live, int.MaxValue);
        Assert.Equal(140, editor.InitialWatts);
    }

    [Fact]
    public void CustomRequiresExplicitApplyAndHonors395Limits()
    {
        var editor = new PowerEditor();
        Assert.Null(editor.Apply(80));
        editor.Select(3, Live, 85);
        Assert.Null(editor.Apply(39));
        Assert.Equal(new ControlRequest("power", 3, 40), editor.Apply(40));
        Assert.Equal(new ControlRequest("power", 3, 140), editor.Apply(140));
        Assert.Null(editor.Apply(141));
    }
}

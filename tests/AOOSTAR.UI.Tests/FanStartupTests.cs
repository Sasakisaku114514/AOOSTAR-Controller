using System.IO;
using AOOSTAR.UI.Services;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class FanStartupTests
{
    [Theory]
    [InlineData(null, FanTakeoverPreference.Never)]
    [InlineData("{}", FanTakeoverPreference.Never)]
    [InlineData("{", FanTakeoverPreference.Never)]
    [InlineData("""{"fanTakeover":"unknown"}""", FanTakeoverPreference.Never)]
    [InlineData("""{"fanTakeover":"ask"}""", FanTakeoverPreference.Ask)]
    [InlineData("""{"fanTakeover":"always"}""", FanTakeoverPreference.Always)]
    [InlineData("""{"fanTakeover":"never"}""", FanTakeoverPreference.Never)]
    public void StartupLeavesFirmwareInChargeUnlessExplicitlyConfigured(string? json, FanTakeoverPreference expected)
    {
        var path = Path.Join(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        try
        {
            if (json is not null) File.WriteAllText(path, json);
            var prefs = new JsonFileUiPreferencesStore(path);
            Assert.Equal(expected, prefs.Read());
            prefs.Save(expected);
            Assert.Equal(expected, prefs.Read());
        }
        finally { File.Delete(path); }
    }
}

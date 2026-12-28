using AOOSTAR.UI.Services;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class UsageNoticeTests
{
    [Fact]
    public void OnlyCurrentInstalledClientCanUseSetupConsent()
    {
        const string root = @"C:\Program Files\AOOSTAR";
        const string client = @"C:\Program Files\AOOSTAR\ui\AOOSTARController.UI.exe";
        Assert.True(UsageNotice.MatchesInstallation(UsageNotice.Revision, root, client));
        Assert.False(UsageNotice.MatchesInstallation("1.0.0", root, client));
        Assert.False(UsageNotice.MatchesInstallation(UsageNotice.Revision, null, client));
        Assert.False(UsageNotice.MatchesInstallation(UsageNotice.Revision, root, @"D:\ui\AOOSTARController.UI.exe"));
    }

    [Fact]
    public void SetupConsentIsSavedForTheDesktopAndDoesNotPromptAgain()
    {
        var saved = "";
        Assert.True(UsageNotice.Decide(saved, () => UsageNotice.Acknowledged,
            value => (saved = value) == UsageNotice.Revision));
        Assert.True(UsageNotice.Decide(saved, () => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException()));
        Assert.False(UsageNotice.Decide("", () => null, _ => throw new InvalidOperationException()));
    }
}

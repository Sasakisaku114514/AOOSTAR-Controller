using System.Reflection;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using Xunit;

namespace AOOSTAR.UI.Tests;

public sealed class VersionTests
{
    [Fact]
    public void InstalledAndReportUseTheFileRevision()
    {
        var file = typeof(UpdateInfo).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version;
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", file);
        Assert.Equal(file, UpdateInfo.Installed.Split('-')[0]);
        Assert.DoesNotContain('+', UpdateInfo.Installed);
        var text = DiagnosticReport.Build(null, "test", DiagnosticSnapshot.Empty);
        Assert.Contains("  版本 : " + UpdateInfo.Installed + Environment.NewLine, text);
    }

    [Theory]
    [InlineData("1.1.1", "1.1.1.0", "UpToDate")]
    [InlineData("1.1.1.0", "1.1.1", "UpToDate")]
    [InlineData("1.1.1.4", "1.1.1", "UpToDate")]
    [InlineData("1.1.1.4", "1.1.1.3", "UpToDate")]
    [InlineData("1.1.1.3", "1.1.1.4", "NewVersion")]
    [InlineData("1.1.1.9", "1.1.1.10", "NewVersion")]
    [InlineData("1.1.1.10", "1.1.2", "NewVersion")]
    [InlineData("1.1.1.4-rc.2", "1.1.1.4", "NewVersion")]
    [InlineData("1.1.1", "1.1.1.0-beta.3", "UpToDate")]
    public void UpdatesCompareNumericRevisions(string installed, string available, string expected) =>
        Assert.Equal(expected, new UpdateInfo("win-x64", available).Status(installed));

    [Theory]
    [InlineData("1.1.2", "1.1.2.0")]
    [InlineData("1.1.2-rc.1", "1.1.2.0-rc.1")]
    [InlineData("1.1.2.9", "1.1.2.9")]
    public void AvailableBuildShowsFourComponents(string input, string expected) =>
        Assert.Equal(expected, new UpdateInfo("win-x64", input).DisplayVersion);

    [Theory]
    [InlineData("1.1")]
    [InlineData("1.1.1.03")]
    [InlineData("1.1.1.3.1")]
    [InlineData("1.1.1.3+unknown")]
    public void InvalidUpdateVersionsAreRejected(string input) =>
        Assert.Throws<CloudError>(() => new UpdateInfo("win-x64", input).Status("1.1.1.3"));
}

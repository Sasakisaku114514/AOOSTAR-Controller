using System.Reflection;
using System.Text.RegularExpressions;

namespace AOOSTAR.UI.Services;

// Only release metadata crosses the boundary. The client cannot execute server content.
internal sealed record UpdateInfo(string Platform, string? Version)
{
    internal static string Installed { get; } = typeof(UpdateInfo).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "";

    private static (System.Version Number, int Channel, int Sequence) Parts(string input)
    {
        if (input.Length > 48) throw new CloudError("Service");
        var match = Regex.Match(input, @"\A((?:0|[1-9][0-9]{0,7})(?:\.(?:0|[1-9][0-9]{0,7})){2,3})(?:-(alpha|beta|rc)(?:\.(0|[1-9][0-9]{0,7}))?)?\z",
            RegexOptions.CultureInvariant);
        if (!match.Success) throw new CloudError("Service");
        int channel = match.Groups[2].Value switch { "alpha" => 0, "beta" => 1, "rc" => 2, _ => 3 };
        var number = System.Version.Parse(match.Groups[1].Value);
        if (number.Revision < 0)
            number = new System.Version(number.Major, number.Minor, number.Build, 0);
        return (number, channel,
            match.Groups[3].Success ? int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : -1);
    }

    internal string DisplayVersion
    {
        get
        {
            if (Version is null) return "";
            var number = Parts(Version).Number;
            int suffix = Version.IndexOf('-');
            return number.ToString(4) + (suffix < 0 ? "" : Version[suffix..]);
        }
    }

    internal string Status(string installed)
    {
        if (Platform != "win-x64") throw new CloudError("Service");
        if (Version is null) return "NoRelease";
        return Parts(Version).CompareTo(Parts(installed)) > 0 ? "NewVersion" : "UpToDate";
    }
}

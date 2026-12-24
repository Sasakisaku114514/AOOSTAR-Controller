using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services;

internal static class PlatformText
{
    internal static string Get(string name) => LocalizerHost.Current.Get(name switch
    {
        "Checking" => "S.Platform.Checking",
        "UpToDate" => "S.Platform.UpToDate",
        "NewVersion" => "S.Platform.NewVersion",
        "NoRelease" => "S.Platform.NoRelease",
        "Conflict" => "S.Platform.Conflict",
        "Denied" => "S.Platform.Denied",
        "Expired" => "S.Platform.Expired",
        "Invalid" => "S.Platform.Invalid",
        "Limited" => "S.Platform.Limited",
        "Moved" => "S.Platform.Moved",
        "NoPanel" => "S.Platform.NoPanel",
        "Offline" => "S.Platform.Offline",
        "Partial" => "S.Platform.Partial",
        "RolledBack" => "S.Platform.RolledBack",
        "Sent" => "S.Platform.Sent",
        "Service" => "S.Platform.Service",
        "Storage" => "S.Platform.Storage",
        "Timeout" => "S.Platform.Timeout",
        "Feedback" => "S.Platform.Feedback",
        "System" => "S.Platform.System",
        "Light" => "S.Platform.Light",
        "Dark" => "S.Platform.Dark",
        "Move" => "S.Platform.Move",
        "PanelFailed" => "S.Platform.PanelFailed",
        _ => "S.Platform.Service"
    });
}

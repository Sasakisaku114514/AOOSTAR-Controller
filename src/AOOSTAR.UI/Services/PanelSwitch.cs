using System.Text.Json;
using AOOSTAR.Application.Display;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

internal static class PanelSwitch
{
    private const string Key = "SmallPanelPlacement";

    internal static PanelPlacement? Decode(string json)
    {
        if (json.Length is 0 or > 8192) return null;
        try { return JsonSerializer.Deserialize<PanelPlacement>(json); }
        catch (JsonException) { return null; }
    }

    public static async Task<DisplayOperationResult> ApplyAsync(DisplaySessionService service, bool on,
        ExtendedLayout layout, IUiPreferencesStore preferences)
    {
        var placement = on ? Decode(DesktopPreferences.Read(Key)) : null;
        var saved = on && placement is null ? preferences.ReadDisplayLayoutOffset() : null;
        var result = await service.SetSmallPanelAsync(on, layout,
            saved is { } offset ? new LayoutOffset(offset.X, offset.Y) : null,
            placement,
            placement =>
            {
                if (!DesktopPreferences.Write(Key, placement is null ? "" : JsonSerializer.Serialize(placement)))
                    UiLog.Write("panel.layout", "save-failed");
            });
        if (result.Ok) DesktopPreferences.PanelOff = !on;
        UiLog.Write("panel.result", $"{(on ? "on" : "off")} {result.Code}");
        return result;
    }
}

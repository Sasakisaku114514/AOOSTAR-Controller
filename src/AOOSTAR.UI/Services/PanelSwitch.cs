using System.Text.Json;
using AOOSTAR.Application.Display;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

internal static class PanelSwitch
{
    private const string Key = "SmallPanelPlacement";

    private const string LayoutsKey = "GFlipMonitorLayoutsV1";
    internal static PanelLayoutMemory ReadLayouts() => new(DesktopPreferences.Read(LayoutsKey));

    internal static void Remember(PanelLayoutMemory memory, DisplayState state, bool automatic = false)
    {
        if (memory.Remember(state, automatic) && !DesktopPreferences.Write(LayoutsKey, memory.Serialize()))
            UiLog.Write("panel.layout", "save-failed");
    }

    internal static PanelPlacement? Decode(string json)
    {
        if (json.Length is 0 or > 8192) return null;
        try { return JsonSerializer.Deserialize<PanelPlacement>(json); }
        catch (JsonException) { return null; }
    }

    public static async Task<DisplayOperationResult> ApplyAsync(DisplaySessionService service, bool on,
        ExtendedLayout layout, IUiPreferencesStore preferences, PanelLayoutMemory? memory = null)
    {
        memory ??= ReadLayouts();
        if (!on && service.CanMapTouch) Remember(memory, service.GetState());
        var placement = on ? Decode(DesktopPreferences.Read(Key)) : null;
        var saved = on && !memory.HasEntries && placement is null ? preferences.ReadDisplayLayoutOffset() : null;
        var result = await service.SetSmallPanelAsync(on, layout,
            saved is { } offset ? new LayoutOffset(offset.X, offset.Y) : null,
            placement,
            placement =>
            {
                if (!DesktopPreferences.Write(Key, placement is null ? "" : JsonSerializer.Serialize(placement)))
                    UiLog.Write("panel.layout", "save-failed");
            }, memory);
        if (result.Ok)
        {
            DesktopPreferences.PanelOff = !on;
            memory.Reset();
        }
        UiLog.Write("panel.result", $"{(on ? "on" : "off")} {result.Code}");
        return result;
    }
}

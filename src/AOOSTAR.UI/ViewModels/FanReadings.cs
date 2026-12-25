using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

public static class FanReadings
{
    public const int CpuChannel = 2;
    public const int SsdChannel = 3;

    public static FanDisplay ResolveChannels(SensorSnapshot snapshot, FanLayout layout,
        Func<string, bool>? fresh = null) =>
        FanDisplay.Resolve(layout, snapshot.Indexed(SensorIds.FanRpmPrefix)
            .Where(c => fresh is null || fresh(c.Id))
            .Select(c => (c.Index, snapshot.Value(c.Id))));

    internal static string Label(FanLayout layout, int slot, ILocalizer? localizer) =>
        (layout, slot) switch
        {
            (FanLayout.CpuSsd or FanLayout.CpuOnly, 0) => LocalizedText.Format(localizer, "S.Fan.Rpm.Cpu"),
            (FanLayout.CpuSsd, 1) => LocalizedText.Format(localizer, "S.Fan.Rpm.System"),
            _ => LocalizedText.Format(localizer, "S.Fan.Rpm.Channel", ("index", slot + 1)),
        };

    internal static string Compose(FanDisplay fans, ILocalizer? localizer)
    {
        string Part(int slot, double? rpm) => Label(fans.Layout, slot, localizer) + " " +
            SensorValueText.Number(rpm, Units.Rpm, 0);
        var first = Part(0, fans.Primary);
        return fans.HasSecond ? first + " · " + Part(1, fans.Secondary) : first;
    }
}

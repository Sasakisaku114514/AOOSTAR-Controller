using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

/// <summary>只用于触控。普通显示器布局仍有独立的目标选择和降级规则。</summary>
public static class GFlipTouch
{
    public static bool Detected(string? product) =>
        MachineCatalog.Devices.BranchFor(MachineCatalog.Devices.Detect(product))?.Id == "gflip";

    // 匹配面板上报的整段型号，也允许应用诊断中附加的“内置屏”标签。
    // 不能将 GEM12 Pro、GEM120 或唯一的外接主屏作为小屏。
    public static DisplayTarget? Target(DisplayState state)
    {
        if (state.Topology == TopologyKind.Cloned) return null;
        DisplayTarget? found = null;
        foreach (var screen in state.AllTargets)
        {
            if (!IsPanelName(screen.FriendlyName)) continue;
            if (found?.IsActive == true && screen.IsActive) return null;
            if (found is null || screen.IsActive) found = screen;
        }
        if (found is not { IsActive: true }) return found;
        if (string.IsNullOrWhiteSpace(found.GdiDeviceName)
            || state.ActiveTargets.Count(t => t.IsActive && string.Equals(t.GdiDeviceName,
                found.GdiDeviceName, StringComparison.OrdinalIgnoreCase)) != 1) return null;
        return found;
    }

    public static bool IsPanelName(string? friendlyName)
    {
        var name = friendlyName?.Trim('\0', ' ', '\t', '\r', '\n');
        return string.Equals(name, BuiltInDisplayResolver.BuiltInNameHint, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "GEM12 内置屏", StringComparison.OrdinalIgnoreCase);
    }

    public static bool SameTarget(DisplayTarget? current, DisplayTarget expected) =>
        current is { IsActive: true } && expected.IsActive &&
        string.Equals(current.GdiDeviceName, expected.GdiDeviceName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(current.MonitorDevicePath, expected.MonitorDevicePath, StringComparison.OrdinalIgnoreCase);
}

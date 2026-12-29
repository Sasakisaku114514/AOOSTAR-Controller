using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private IEnumerable<Reading> Inputs(string unit) =>
        latest?.Sensors.Where(r => r.Unit == unit) ?? [];

    private static string Value(Reading? r) => r == null ? "—" : Report.Sensor(r);

    private void Overview(nint parent)
    {
        Hero(parent);
        Charts(parent, true);
        var summary = Columns(parent);
        var disk = Card(summary);
        Heading(disk, "storage", () => L("System disk", "系统盘"), "storage", 0x72afff);
        Text(disk, "metric", () => Percent(DiskRatio * 100));
        Progress(disk, () => DiskRatio);
        Text(disk, "key", () => $"{L("Available", "可用")}   {Report.Bytes(latest?.RootVolume?.AvailableBytes)}  /  {Report.Bytes(latest?.RootVolume?.TotalBytes)}", true);

        var cooling = Card(summary);
        Heading(cooling, "cooling", () => Caption("cooling"), "cooling");
        Reading? temp() => Inputs("°C").OrderBy(r => r.Chip is "k10temp" or "coretemp" or "zenpower" ? 0 : 1).FirstOrDefault();
        Text(cooling, "metric", () => Value(temp()));
        Text(cooling, "key", () => temp() is { } r ? Channel(r) : L("Temperature", "温度"), true);
        Text(cooling, "reading", () => Inputs("RPM").FirstOrDefault() is { } r
            ? $"{r.Label ?? L("Fan", "风扇")}    {Value(r)}" : L("Fan speed    —", "风扇转速    —"), true);

        var power = Card(summary);
        Heading(power, "power", () => Caption("power"), "power", 0xa58bff);
        Text(power, "metric", () => Value(Inputs("W").FirstOrDefault()));
        Text(power, "key", () => Inputs("W").FirstOrDefault() is { } r ? Channel(r) : L("Power sensor", "功耗传感器"), true);
        Text(power, "status", () => L("Read only", "只读监测"));
    }

    private void Performance(nint parent)
    {
        var section = Card(parent, false);
        Heading(section, "performance", () => L("Processor and memory", "处理器与内存"));
        Text(section, "key", () => L("Up to 60 samples", "最近 60 次采样"));
        Charts(parent, false);
        var gpu = Card(parent, false);
        Heading(gpu, "displays", () => L("Graphics", "显卡"));
        Table(gpu, GpuRows);
    }

    private IEnumerable<(string, string)> GpuRows()
    {
        if (latest?.Graphics.Count is not > 0)
            yield return (L("No readable graphics devices", "未发现可读的显卡"), "—");
        foreach (var gpu in latest?.Graphics ?? [])
        {
            yield return ($"GPU  ·  {gpu.Card}", $"PCI {gpu.PciId}");
            yield return (L("GPU usage", "显卡占用"), Report.Percent(gpu.BusyPercent));
            if (gpu.VramTotalBytes.HasValue || gpu.VramUsedBytes.HasValue)
                yield return (L("VRAM used / total", "已用显存 / 总量"),
                    $"{Report.Bytes(gpu.VramUsedBytes)} / {Report.Bytes(gpu.VramTotalBytes)}");
        }
    }

    private void Storage(nint parent)
    {
        var card = Card(parent, false);
        Heading(card, "storage", () => L("Root filesystem  /", "根分区  /"), color: 0x72afff);
        Text(card, "big", () => Percent(DiskRatio * 100));
        Progress(card, () => DiskRatio);
        var columns = Columns(parent);
        void Size(string en, string cn, Func<VolumeSpace, long> get)
        {
            var tile = Card(columns);
            Text(tile, "key", () => L(en, cn));
            Text(tile, "metric", () => latest?.RootVolume is { } v ? Report.Bytes(get(v)) : "—");
        }
        Size("Total", "总容量", v => v.TotalBytes);
        Size("Used", "已用容量", v => v.UsedBytes);
        Size("Available", "可用容量", v => v.AvailableBytes);
    }

    private void Sensors(nint parent, string unit, Func<string> title)
    {
        var card = Card(parent, false);
        Heading(card, unit == "W" ? "power" : "cooling", title);
        Table(card, () => Inputs(unit).Select(r => (Channel(r), Report.Sensor(r)))
            .DefaultIfEmpty((L("No readable sensors", "未发现可读传感器"), "—")));
    }

    private void Cooling(nint parent)
    {
        Sensors(parent, "°C", () => L("Temperature", "温度"));
        Sensors(parent, "RPM", () => L("Fan speed", "风扇转速"));
    }

    private void Power(nint parent) =>
        Sensors(parent, "W", () => L("Power sensors", "功耗传感器"));

    private void Displays(nint parent)
    {
        var card = Card(parent, false);
        Heading(card, "displays", () => L("Connected outputs", "已连接的显示接口"));
        Table(card, () => latest?.ConnectedDisplays is { } ports
            ? ports.Select(port => (port, L("Connected", "已连接"))).DefaultIfEmpty((L("No connected outputs", "未连接显示设备"), "—"))
            : [(L("Display status unavailable", "无法读取显示状态"), "—")]);
        var panel = Card(parent, false);
        Heading(panel, "displays", () => L("USB panel", "USB 小屏"));
        Table(panel, () => [(L("Candidate devices", "候选设备"), latest?.UsbPanelCandidates?.ToString() ?? "—")]);
        Text(panel, "key", () => L("USB identification only. Panel control is unavailable.", "仅识别 USB 设备，暂不支持小屏控制。"));
    }

    private void Details(nint parent)
    {
        var details = Card(parent, false);
        Heading(details, "details", () => L("Hardware and system", "硬件与系统"));
        Table(details, () => latest == null ? [] : DeviceDetails(latest));
        Text(details, "key", () => $"AOOSTAR Monitor   ·   Linux {LinuxMonitor.Version}");
    }

    private void Settings(nint parent)
    {
        var choices = Card(parent, false);
        Heading(choices, "settings", () => L("Preferences", "偏好设置"));
        void Option(string en, string cn, Func<string> value, Action change)
        {
            var line = Box(choices, false, 12, false, "row");
            Text(line, "reading", () => L(en, cn), true);
            Button(line, value, change, style: "choice");
        }
        Option("Language", "语言", () => zh ? "English" : "简体中文", ToggleLanguage);
        Option("Appearance", "外观", () => light ? L("Use dark mode", "切换至深色") : L("Use light mode", "切换至浅色"), () => SetTheme(!light));
        Option("Live monitoring", "实时监测", () => paused ? L("Resume", "继续") : L("Pause", "暂停"), TogglePause);
        var about = Card(parent, false);
        Heading(about, "details", () => "AOOSTAR Monitor");
        Table(about, () => [
            (L("Version", "版本"), LinuxMonitor.Version),
            (L("Sampling interval", "刷新间隔"), "2 s"),
            (L("Hardware access", "硬件访问"), L("Read only", "只读")),
            (L("Switch pages", "切换页面"), "Ctrl + 1 … 8")
        ]);
    }
}

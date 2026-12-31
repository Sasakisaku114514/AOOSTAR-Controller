using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private IEnumerable<Reading> Inputs(string unit) =>
        latest?.Sensors.Where(r => r.Unit == unit) ?? [];

    private static string Value(Reading? r) => r == null ? "—" : Report.Sensor(r);

    private string PowerName(Reading? r) => r == null
        ? L("No readable power sensor", "未发现可读功耗传感器")
        : Report.PowerLabel(r, true) is { } label ? L(Report.PowerLabel(r, false)!, label) : Channel(r);

    private void Overview(nint parent)
    {
        Hero(parent);
        Charts(parent, true);
        var summary = Columns(parent);
        var disk = Card(summary);
        Heading(disk, "storage", () => L("System disk", "系统盘"), "storage", 0x72afff);
        Text(disk, "metric", () => Percent(DiskRatio * 100));
        Progress(disk, () => DiskRatio);
        Text(disk, "key", () =>
            $"{L(compact ? "Avail." : "Available", "可用")}  {Report.Bytes(latest?.RootVolume?.AvailableBytes)} / {Report.Bytes(latest?.RootVolume?.TotalBytes)}", true);

        var cooling = Card(summary);
        Heading(cooling, "cooling", () => Caption("cooling"), "cooling");
        Reading? temp() => Inputs("°C").OrderBy(r => r.Chip is "k10temp" or "coretemp" or "zenpower" ? 0 : 1).FirstOrDefault();
        Text(cooling, "metric", () => Degrees(temp()?.Value));
        Text(cooling, "key", () => temp() is { } r ? Channel(r) : L("Temperature", "温度"), true);
        Text(cooling, "reading", () => Inputs("RPM").FirstOrDefault() is { } r
            ? $"{r.Label ?? L("Fan", "风扇")}    {Value(r)}" : L("Fan speed    —", "风扇转速    —"), true);

        var power = Card(summary);
        Heading(power, "power", () => Caption("power"), "power", 0xa58bff);
        Text(power, "metric", () => Watts(primaryPower?.Value));
        Text(power, "key", () => PowerName(primaryPower), true);
        Text(power, "status", () => latest?.Profiles is { } p ? ModeName(p.Active) : L("Monitoring", "监测中"));
    }

    private void Performance(nint parent)
    {
        var section = Card(parent, false);
        Heading(section, "performance", () => L("Processor and memory", "处理器与内存"));
        var info = Box(section, false, 12);
        Text(info, "key", () => Mhz(latest?.Cpu?.FrequencyMhz) + "    ·    " + Degrees(CpuTemperature?.Value), true);
        Button(info, () => L("CPU details", "处理器详情"), () => Navigate("cpu"), 'u');
        Charts(parent, false);
        var gpu = Card(parent, false);
        var row = Box(gpu, false, 12);
        Text(row, "section", () => SelectedGpu?.Model ?? L("Graphics", "显卡"), true);
        var detail = Button(row, () => L("GPU details", "显卡详情"), () => Navigate("gpu"), 'g');
        bindings.Add(() => gtk_widget_set_sensitive(detail, SelectedGpu == null ? 0 : 1));
        var metrics = Columns(gpu);
        void Metric(Func<string> label, Func<string> value)
        {
            var box = Box(metrics, true, 5, true);
            Text(box, "key", label, true);
            Text(box, "ring", value);
        }
        Metric(() => L("GPU usage", "显卡占用"), () => Percent(SelectedGpu?.BusyPercent));
        Metric(() => L("Temperature", "显卡温度"), () => Degrees(SelectedGpu?.TemperatureC));
        Metric(() => L("GPU power", "显卡功耗"), () => Watts(SelectedGpu?.PowerW));
        Metric(() => L("Clock", "核心频率"), () => Mhz(SelectedGpu?.FrequencyMhz));
        Table(gpu, GpuRows);
    }

    private IEnumerable<(string, string)> GpuRows()
    {
        if (SelectedGpu is { } gpu)
        {
            if (page == "gpu") yield return (L("GPU usage", "显卡占用"), Report.Percent(gpu.BusyPercent));
            if (gpu.VramTotalBytes.HasValue || gpu.VramUsedBytes.HasValue)
                yield return (L("VRAM used / total", "已用显存 / 总量"),
                    $"{Report.Bytes(gpu.VramUsedBytes)} / {Report.Bytes(gpu.VramTotalBytes)}");
            if (gpu.GttTotalBytes.HasValue)
                yield return (L("Shared memory (GTT) used / total", "共享内存 (GTT) 已用 / 总量"),
                    $"{Report.Bytes(gpu.GttUsedBytes)} / {Report.Bytes(gpu.GttTotalBytes)}");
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
        var disks = Card(parent, false);
        var head = Box(disks, false, 12);
        Text(head, "section", () => L("Physical disks", "物理硬盘"), true);
        var open = Button(head, () => L("Disks & SMART", "物理盘与 SMART"), () => Navigate("smart"), 's');
        bindings.Add(() => gtk_widget_set_sensitive(open, CurrentDisk == null ? 0 : 1));
        Table(disks, () => latest?.Disks.Select(d => (d.Model ?? d.Device,
            $"{d.Kind}    ·    {Report.Bytes(d.SizeBytes)}    ·    {Degrees(d.TemperatureC)}"))
            .DefaultIfEmpty((L("No disks detected", "未发现物理盘"), "—")) ?? []);
    }

    private void Sensors(nint parent, string unit, Func<string> title)
    {
        var card = Card(parent, false);
        Heading(card, "cooling", title);
        string Name(Reading r) => control != null && r.Chip == "it8613" && r.Unit == "RPM"
            ? r.Channel.Split('/')[^1] switch
            {
                "fan2_input" => L("Fan", "风扇") + " A",
                "fan3_input" => L("Fan", "风扇") + " B",
                _ => Channel(r)
            } : Channel(r);
        Table(card, () => Inputs(unit).Select(r => (Name(r), Report.Sensor(r)))
            .DefaultIfEmpty((unit == "RPM" ? L("Fan speed unavailable", "系统未提供风扇转速")
                : L("No readable sensors", "未发现可读传感器"), "—")));
    }

    private void Cooling(nint parent)
    {
        FanCard(parent);
        var other = Box(parent, true, 0);
        bindings.Add(() => gtk_widget_set_visible(other, control == null ? 1 : 0));
        Sensors(other, "RPM", () => L("Fan speed", "风扇转速"));
        var temperatures = Box(parent, true, 0);
        bindings.Add(() => gtk_widget_set_visible(temperatures, profilesOpen && control != null ? 0 : 1));
        Sensors(temperatures, "°C", () => L("Temperature", "温度"));
    }

    private void Power(nint parent)
    {
        BuildPowerPanel(parent);
        SystemMode(parent);
        var readings = Box(parent, true, 0, true);
        bindings.Add(() => gtk_widget_set_visible(readings, control == null ? 1 : 0));
        PowerReadings(readings);
    }

    private void PowerReadings(nint parent)
    {
        var card = Card(parent);
        Heading(card, "power", () => PowerName(primaryPower), color: 0xa58bff);
        var line = Box(card, false, 16);
        Text(line, "big", () => Watts(primaryPower?.Value), true);
        Text(line, "key", () => L("Average", "平均"));
        Text(line, "ring", () => Watts(powerHistory.Average()));
        Text(line, "key", () => L("Peak", "峰值"));
        Text(line, "ring", () => Watts(powerHistory.Max()));
        Add(card, Drawing(0, 98, art => art.History(powerHistory, light,
            Math.Max(1, Math.Ceiling((powerHistory.Max() ?? 0) * 1.1)))), true);
        Text(card, "key", () => primaryPower?.Domain switch
        {
            PowerDomain.CpuPackage when Inputs("W").Any(r => r.Domain == PowerDomain.Apu) =>
                L("Package and APU readings overlap. Do not add them together.", "封装与 APU 的测量范围有重叠，两项功耗不能相加。"),
            PowerDomain.Apu =>
                L("Includes CPU cores, integrated graphics and other on-chip units.", "包含 CPU 核心、核显及其他片上单元。"),
            _ => L("Up to 60 samples", "最近 60 次采样")
        });
        Table(card, () => Inputs("W").Where(r => r != primaryPower).Select(r => (PowerName(r), Watts(r.Value))));
    }

    private void Displays(nint parent)
    {
        MonitorControls(parent);
        var card = Card(parent, false);
        bindings.Add(() => gtk_widget_set_visible(card, latest?.ConnectedDisplays is { Count: > 0 } ? 1 : 0));
        Heading(card, "displays", () => L("Connected outputs", "已连接的显示接口"));
        Table(card, () => latest?.ConnectedDisplays?.Select(port => (port, L("Connected", "已连接"))) ?? []);
        var panel = Card(parent, false);
        Heading(panel, "displays", () => L("USB panel", "USB 小屏"));
        bindings.Add(() => gtk_widget_set_visible(panel, latest?.UsbPanelCandidates > 0 ? 1 : 0));
        Text(panel, "key", () => L("USB identification only. Panel control is unavailable.", "仅识别 USB 设备，暂不支持小屏控制。"));
    }

    private void Details(nint parent)
    {
        var details = Card(parent, false);
        var row = Box(details, false, 12);
        Text(row, "section", () => L("Hardware and system", "硬件与系统"), true);
        var copy = Button(row, () => deviceCopied == 0 ? L("Copy device details", "复制设备信息") : L("Copied", "已复制"), CopyDevice);
        bindings.Add(() => gtk_widget_set_sensitive(copy, latest != null ? 1 : 0));
        Table(details, () => latest == null ? [] : DeviceDetails(latest));
        Text(details, "key", () => $"AOOSTAR Monitor   ·   Linux {LinuxMonitor.Version}");
    }

    private void Settings(nint parent)
    {
        var group = Columns(parent);
        var choices = Card(group);
        Heading(choices, "settings", () => L("Preferences", "偏好设置"));
        void Option(string en, string cn, Func<string> value, Action change)
        {
            var line = Box(choices, false, 8, false, "option");
            Text(line, "reading", () => L(en, cn), true);
            Button(line, value, change, style: "optionValue");
        }
        Option("Language", "语言", () => DesktopLanguage.Choices[language].Name + "  ›", () => Navigate("languages"));
        Option("Appearance", "外观", () => light ? L("Light", "浅色") : L("Dark", "深色"), () => SetTheme(!light));
        Option("Live monitoring", "实时监测", () => paused ? L("Resume", "继续") : L("Pause", "暂停"), TogglePause);
        Option("Sampling interval", "刷新间隔", () => $"{sampling.IntervalMs / 1000.0:0.#} s", () =>
        {
            prefs.Interval = sampling.IntervalMs = sampling.IntervalMs switch { 2000 => 1000, 1000 => 500, _ => 2000 };
            SavePreferences();
            Render();
        });
        string OnOff(bool enabled) => enabled ? L("On", "开启") : L("Off", "关闭");
        choices = Card(group);
        Heading(choices, "displays", () => L("Windows and startup", "窗口与启动"));
        var login = sampleData ? null : LoginEntry.Detect();
        if (login?.State() is bool enabled)
        {
            Option("Start at login", "登录后自动启动", () => OnOff(enabled), () =>
            {
                saveFailed = !login.Set(!enabled);
                if (!saveFailed) enabled = !enabled;
                Render();
            });
        }
        Option("Confirm exit", "关闭窗口前确认", () => OnOff(prefs.ConfirmExit), () =>
        {
            prefs.ConfirmExit = !prefs.ConfirmExit;
            SavePreferences();
            Render();
        });
        Option("Mini always on top", "紧凑小窗置顶", () => OnOff(prefs.KeepAbove), () =>
        {
            prefs.KeepAbove = !prefs.KeepAbove;
            if (capsule != 0) gtk_window_set_keep_above(capsule, prefs.KeepAbove ? 1 : 0);
            SavePreferences();
            Render();
        });
        Option("Compact view", "紧凑小窗", () => OnOff(capsuleOpen), ToggleCapsule);
        var start = Card(parent, false);
        bindings.Add(() =>
        {
            gtk_widget_set_visible(start, control?.Startup != null ? 1 : 0);
            gtk_widget_set_sensitive(start, pending == null ? 1 : 0);
        });
        FanStartupRow(start);
        Text(start, "key", () => ControlNote() is { Length: > 0 } msg ? msg :
            L("Changes take effect on the next startup.", "下次启动时生效。"));
        Diagnostics(parent);
        var about = Card(parent, false);
        var version = Box(about, false, 12);
        Text(version, "section", () => "AOOSTAR Monitor", true);
        Text(version, "key", () => LinuxMonitor.Version);
        Text(about, "key", () => $"Ctrl + 1 … 8   {L("Switch pages", "切换页面")}       Ctrl + K   {L("Compact view", "紧凑小窗")}       Ctrl + E   {L("Save report", "保存报告")}", true);
    }
}

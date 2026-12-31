using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private string Caption(string name) => name switch
    {
        "overview" => L("Overview", "系统总览"),
        "performance" => L("Performance", "性能监控"),
        "storage" => L("Storage", "存储空间"),
        "cooling" => control == null ? L("Cooling", "散热监测") : L("Fan control", "风扇控制"),
        "power" => L("Power", "功率管理"),
        "power-details" => L("Power details", "功耗详情"),
        "displays" => L("Displays", "屏幕管理"),
        "details" => L("Device details", "设备信息"),
        "cpu" => L("Processor", "处理器详情"),
        "gpu" => L("Graphics", "显卡详情"),
        "smart" => L("Disks & SMART", "物理盘与 SMART"),
        "models" => L("Models", "选择机型"),
        "languages" => L("Language", "语言"),
        _ => L("Settings", "设置中心")
    };

    private string Status()
    {
        if (saveFailed) return L("Settings not saved", "设置未保存");
        var state = paused ? L("Paused", "已暂停") : sampling.Retrying ? L("Retrying…", "正在重试…") :
            latest == null || sampling.Resuming ? L("Sampling…", "正在采样…") : L("Live", "实时监测");
        return compact ? $"●   {state}" : $"●   {state}    {latest?.SampledUtc.ToLocalTime():HH:mm:ss}";
    }

    private int Accent => light ? 0x007d77 : 0x4be3dc;

    private void Tab(nint sidebar, string name, Action<nint> build)
    {
        var button = Add(sidebar, gtk_button_new());
        var face = gtk_box_new(0, 14);
        gtk_container_add(button, face);
        var icon = Drawing(20, 20, art => art.Icon(name, ParentPage == name ? Accent : light ? 0x50677e : 0x93a7be));
        gtk_widget_set_valign(icon, 3);
        Add(face, icon);
        Text(face, "navTitle", () => Caption(name), true);
        Connect(button, "clicked", () => Navigate(name));
        Shortcut(button, (char)('1' + tabs.Count));
        tabs.Add((name, button));
        Page(name, build);
    }

    private string ParentPage => page switch
    {
        "cpu" or "gpu" => "performance",
        "smart" => "storage",
        "power-details" => "power",
        "models" => "overview",
        "languages" => "settings",
        _ => page
    };

    private void Page(string name, Action<nint> build)
    {
        var scroll = gtk_scrolled_window_new(0, 0);
        gtk_scrolled_window_set_policy(scroll, 1, 1);
        var content = gtk_box_new(1, 16);
        gtk_widget_set_name(content, "content");
        gtk_container_add(scroll, content);
        gtk_stack_add_named(stack, scroll, name);
        build(content);
    }

    private void BuildShell()
    {
        root = gtk_box_new(0, 0);
        gtk_container_add(window, root);
        var navigation = Add(root, gtk_scrolled_window_new(0, 0));
        gtk_scrolled_window_set_policy(navigation, 2, 1);
        var sidebar = gtk_box_new(1, 6);
        gtk_widget_set_name(sidebar, "sidebar");
        gtk_container_add(navigation, sidebar);
        gtk_widget_set_size_request(sidebar, 202, -1);
        logo = Add(sidebar, gtk_image_new(), false, "brand");
        var main = Box(root, true, 0, true);
        var top = Box(main, false, 9, false, "top");
        var back = Button(top, () => L("‹ Back", "‹ 返回"), () => Navigate(ParentPage));
        gtk_widget_add_accelerator(back, "clicked", keys, 0xff1b, 0, 0);
        bindings.Add(() => gtk_widget_set_visible(back, page == ParentPage ? 0 : 1));
        Text(top, "title", () => Caption(page));
        Text(top, "status", Status, true, true);
        Button(top, () => light ? L("Dark", "深色") : L("Light", "浅色"), () => SetTheme(!light), 'd');
        Button(top, () => language == 2 ? "简体中文" : "English", ToggleLanguage, 'l');
        Button(top, () => paused ? L("Resume", "继续") : L("Pause", "暂停"), TogglePause, 'p');
        var copy = Button(top, () => copiedUntil != 0 ? L("Copied", "已复制") : L("Copy report", "复制报告"), Copy, 'r', "copy");
        bindings.Add(() => gtk_widget_set_sensitive(copy, latest == null ? 0 : 1));

        stack = Add(main, gtk_stack_new(), true);
        gtk_stack_set_homogeneous(stack, 0);
        Text(sidebar, "group", () => L("Workspace", "工作台"));
        Tab(sidebar, "overview", Overview);
        Tab(sidebar, "performance", Performance);
        Tab(sidebar, "storage", Storage);
        Text(sidebar, "group", () => L("Device", "设备管理"));
        Tab(sidebar, "cooling", Cooling);
        Tab(sidebar, "power", Power);
        Tab(sidebar, "displays", Displays);
        Button(sidebar, () => L("Compact view", "紧凑小窗"), ToggleCapsule, 'k', "compactButton");
        Box(sidebar, true, 0, true);
        Tab(sidebar, "details", Details);
        Box(sidebar, true, 0, false, "rule");
        Tab(sidebar, "settings", Settings);
        Page("cpu", Processor);
        Page("gpu", GraphicsDetails);
        Page("smart", DriveDetails);
        Page("power-details", PowerReadings);
        Page("models", Models);
        Page("languages", Languages);
    }

    private static nint Columns(nint parent, bool expand = false)
    {
        var group = Box(parent, false, 16, expand);
        gtk_box_set_homogeneous(group, 1);
        return group;
    }

    private static nint Card(nint parent, bool expand = true) => Box(parent, true, 10, expand, "card");

    private void Heading(nint card, string icon, Func<string> title, string? target = null, int? color = null)
    {
        var row = Box(card, false, 12);
        var drawing = Add(row, Drawing(20, 20, a => a.Icon(icon, color ?? Accent)));
        gtk_widget_set_valign(drawing, 3);
        Text(row, "section", title, true);
        if (target != null) Button(row, () => "›", () => Navigate(target), style: "arrow");
    }

    private void Table(nint parent, Func<IEnumerable<(string, string)>> lines)
    {
        var table = Box(parent, true, 0);
        var previous = new List<(nint, nint)>();
        bindings.Add(() => Rows(table, previous, lines()));
    }

    private void Progress(nint parent, Func<double?> percent)
    {
        var bar = Add(parent, gtk_progress_bar_new());
        bindings.Add(() => gtk_progress_bar_set_fraction(bar, Math.Clamp(percent() ?? 0, 0, 1)));
    }

    private void Hero(nint parent)
    {
        var overlay = Add(parent, gtk_overlay_new(), false, "hero");
        chip = Drawing(0, 190, a => a.Chip());
        gtk_container_add(overlay, chip);
        var panel = gtk_box_new(0, 0);
        gtk_box_set_homogeneous(panel, 1);
        gtk_overlay_add_overlay(overlay, panel);
        var info = Box(panel, true, 4, true, "intro");
        gtk_widget_set_valign(info, 3);
        Box(panel, true, 0, true);
        var model = Button(info, () => "●   " + DisplayModel + "    ›", () => Navigate("models"), 'm', "modelButton");
        gtk_widget_set_halign(model, 1);
        Text(info, "processor", () => latest?.Processor?.Split(" w/ ", 2)[0] ?? "—", true);
        var gpu = Text(info, "sub", () => SelectedGpu?.Model ?? "", true);
        bindings.Add(() => gtk_widget_set_visible(gpu, !compact && SelectedGpu?.Model != null ? 1 : 0));
        Text(info, "sub", () => latest is { } s
            ? $"{s.Cores?.ToString() ?? "—"} {L("cores", "核")}  {s.Threads?.ToString() ?? "—"} {L("threads", "线程")}     /     {s.Os ?? "Linux"}" : "—", true);
        var actions = Box(info, false, 16);
        Button(actions, () => Caption("performance") + "   →", () => Navigate("performance"), style: "heroButton");
        Text(actions, "sub", () => latest?.Kernel ?? "—", true);
    }

    private double? MemoryRatio => latest is { MemoryAvailableKiB: long free, MemoryTotalKiB: > 0 } s
        ? 1 - free / (double)s.MemoryTotalKiB.Value : null;
    private double? DiskRatio => latest?.RootVolume is { TotalBytes: > 0 } v ? v.UsedBytes / (double)v.TotalBytes : null;
    private static string Percent(double? x) => x.HasValue ? $"{x:0} %" : "—";

    private void Charts(nint parent, bool expand)
    {
        var row = Columns(parent, expand);
        var cpu = Card(row);
        var head = Box(cpu, false, 10);
        Add(head, Drawing(20, 20, art => art.Icon("performance", Accent)));
        Text(head, "section", () => L("CPU usage", "CPU 占用"), true);
        Text(head, "key", () => $"{L("Avg", "平均")}  {Percent(history.Average())}");
        Text(cpu, "big", () => Percent(latest?.CpuPercent));
        Add(cpu, Drawing(0, 74, art => art.History(history, light)), true);
        var ram = Card(row);
        Heading(ram, "displays", () => L("RAM", "内存"), color: 0xa58bff);
        var body = Box(ram, false, 18, true);
        var ring = Add(body, gtk_overlay_new());
        var chart = Drawing(128, 128, a => a.Ring(MemoryRatio, light));
        rings.Add(chart);
        gtk_container_add(ring, chart);
        var amount = gtk_label_new("");
        gtk_widget_set_name(amount, "ring");
        gtk_overlay_add_overlay(ring, amount);
        bindings.Add(() => gtk_label_set_text(amount, Percent(MemoryRatio * 100)));
        var stats = Box(body, true, 17, true);
        gtk_widget_set_valign(stats, 3);
        void Stat(string en, string cn, Func<long?> value)
        {
            var line = Box(stats, false, 6);
            Text(line, "key", () => L(en, cn));
            Text(line, "reading", () => Report.Memory(value()), true, true);
        }
        Stat("Used", "已用", () => latest?.MemoryTotalKiB - latest?.MemoryAvailableKiB);
        Stat("Available", "可用", () => latest?.MemoryAvailableKiB);
        Stat("Total", "总量", () => latest?.MemoryTotalKiB);
    }
}

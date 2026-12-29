using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed class Desktop(Func<CancellationToken, Task<Snapshot>> read, bool chinese)
{
    private readonly List<Signal> signals = [];
    private readonly CancellationTokenSource shutdown = new();
    private readonly List<(nint Name, nint Value)> details = [], sensors = [];
    private readonly List<(nint Name, nint Value, nint Bar, nint Hint)> metrics = [];
    private nint title, state, pause, language, copy, deviceTitle, sensorTitle, deviceBox, sensorBox;
    private bool zh = chinese, paused;
    private Task<Snapshot>? pending;
    private Snapshot? latest;
    private long next, copiedUntil;

    private string L(string en, string cn) => zh ? cn : en;

    public static int Run(Func<CancellationToken, Task<Snapshot>> read, bool zh)
    {
        try
        {
            if (gtk_init_check(0, 0) != 0)
            {
                new Desktop(read, zh).Show();
                return 0;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine(zh ? "找不到 GTK 3 运行库。" : "GTK 3 runtime unavailable.");
        }
        Console.Error.WriteLine(zh ? "请在桌面会话中运行，或使用 --watch 查看终端监测。" :
            "Use a graphical session with GTK 3 or run with --watch in a terminal.");
        return 3;
    }

    private void Connect(nint widget, string name, Action action)
    {
        Signal handler = (_, _) => action();
        signals.Add(handler);
        g_signal_connect_data(widget, name, handler, 0, 0, 0);
    }

    private static nint Add(nint parent, nint child, bool expand = false, string? style = null)
    {
        if (style != null) gtk_widget_set_name(child, style);
        gtk_box_pack_start(parent, child, expand ? 1 : 0, 1, 0);
        return child;
    }

    private static nint Box(nint parent, bool vertical, int gap, bool expand = false, string? style = null) =>
        Add(parent, gtk_box_new(vertical ? 1 : 0, gap), expand, style);

    private static nint Label(nint parent, string style, bool expand = false, bool right = false)
    {
        var label = Add(parent, gtk_label_new(""), expand, style);
        gtk_label_set_xalign(label, right ? 1 : 0);
        if (expand) gtk_label_set_ellipsize(label, 3);
        return label;
    }

    private nint Button(nint parent, Action action)
    {
        var button = Add(parent, gtk_button_new_with_label(""));
        gtk_widget_set_valign(button, 3);
        Connect(button, "clicked", action);
        return button;
    }

    private void Show()
    {
        var provider = gtk_css_provider_new();
        gtk_css_provider_load_from_data(provider, Styles, -1, 0);
        gtk_style_context_add_provider_for_screen(gdk_screen_get_default(), provider, 600);
        g_object_unref(provider);
        var window = gtk_window_new(0);
        gtk_window_set_default_size(window, 1000, 710);
        gtk_window_set_title(window, "AOOSTAR Monitor");
        var icon = Path.Combine(AppContext.BaseDirectory, "icon_64.png");
        gtk_window_set_icon_from_file(window, icon, 0);
        Connect(window, "destroy", gtk_main_quit);
        var scroll = gtk_scrolled_window_new(0, 0);
        gtk_scrolled_window_set_policy(scroll, 1, 1);
        gtk_container_add(window, scroll);
        var page = gtk_box_new(1, 18);
        gtk_container_add(scroll, page);
        gtk_container_set_border_width(page, 24);
        var toolbar = Box(page, false, 10);
        Add(toolbar, gtk_image_new_from_file(icon));
        var brand = Box(toolbar, true, 3, true);
        gtk_widget_set_valign(brand, 3);
        title = Label(brand, "title");
        state = Label(brand, "status");
        language = Button(toolbar, () => { zh = !zh; Render(); });
        pause = Button(toolbar, () => { paused = !paused; next = 0; Render(); });
        copy = Button(toolbar, Copy);
        gtk_widget_set_name(copy, "copy");

        var cards = Box(page, false, 14);
        gtk_box_set_homogeneous(cards, 1);
        foreach (var style in new[] { "cpu", "memory", "volume" })
        {
            var card = Box(cards, true, 10, true, "card");
            var heading = Label(card, "metric");
            var value = Label(card, style);
            var bar = Add(card, gtk_progress_bar_new(), false, style);
            var hint = Label(card, "hint", true);
            metrics.Add((heading, value, bar, hint));
        }
        var columns = Box(page, false, 14, true);
        gtk_box_set_homogeneous(columns, 1);
        var device = Box(columns, true, 10, true, "card");
        deviceTitle = Label(device, "section");
        deviceBox = Box(device, true, 0);
        var sensor = Box(columns, true, 10, true, "card");
        sensorTitle = Label(sensor, "section");
        sensorBox = Box(sensor, true, 0);
        Render();
        gtk_widget_show_all(window);
        Gtk.Timer tick = _ => { Tick(); return 1; };
        uint timer = g_timeout_add(125, tick, 0);
        gtk_main();
        g_source_remove(timer);
        shutdown.Cancel();
        GC.KeepAlive(tick);
        GC.KeepAlive(signals);
    }

    private void Copy()
    {
        if (latest is null) return;
        var clipboard = gtk_clipboard_get(gdk_atom_intern("CLIPBOARD", 0));
        gtk_clipboard_set_text(clipboard, Report.Text(latest, zh), -1);
        copiedUntil = Environment.TickCount64 + 1800;
        Render();
    }

    private void Tick()
    {
        long now = Environment.TickCount64;
        if (copiedUntil != 0 && copiedUntil <= now) { copiedUntil = 0; Render(); }
        if (pending is { IsCompleted: true })
        {
            if (pending.IsCompletedSuccessfully)
            {
                if (!paused) { latest = pending.Result; Render(); }
            }
            else
            {
                _ = pending.Exception;
                if (!paused) gtk_label_set_text(state, L("Retrying…", "正在重试…"));
            }
            pending = null;
        }
        if (!paused && pending == null && now >= next)
        {
            next = now + 2000;
            pending = read(shutdown.Token);
        }
    }

    private static void Rows(nint parent, List<(nint Name, nint Value)> existing,
        IEnumerable<(string Name, string Value)> lines)
    {
        int i = 0;
        foreach (var (name, value) in lines)
        {
            if (existing.Count == i)
            {
                var line = Box(parent, false, 10, false, "row");
                existing.Add((Label(line, "key"), Label(line, "reading", true, true)));
                gtk_widget_show_all(line);
            }
            gtk_label_set_text(existing[i].Name, name);
            gtk_label_set_text(existing[i].Value, value);
            gtk_widget_set_tooltip_text(existing[i].Value, value);
            i++;
        }
        while (existing.Count > i)
        {
            gtk_widget_destroy(gtk_widget_get_parent(existing[^1].Name));
            existing.RemoveAt(existing.Count - 1);
        }
    }

    private void Metric(int i, string name, double? fraction, string hint)
    {
        var m = metrics[i];
        gtk_label_set_text(m.Name, name);
        gtk_label_set_text(m.Value, Report.Percent(fraction * 100));
        gtk_progress_bar_set_fraction(m.Bar, Math.Clamp(fraction ?? 0, 0, 1));
        gtk_label_set_text(m.Hint, hint);
        gtk_widget_set_tooltip_text(m.Hint, hint);
    }

    private void Render()
    {
        var s = latest;
        var status = paused ? L("Paused", "已暂停") : s == null ? L("Sampling…", "正在采样…") : L("Live", "实时监测");
        gtk_label_set_text(title, L("AOOSTAR Monitor", "AOOSTAR 硬件监测"));
        gtk_label_set_text(state, $"{status}  ·  {s?.SampledUtc.ToLocalTime().ToString("HH:mm:ss") ?? "—"}  ·  Linux {LinuxMonitor.Version}");
        gtk_button_set_label(language, zh ? "English" : "简体中文");
        gtk_button_set_label(pause, paused ? L("Resume", "继续") : L("Pause", "暂停"));
        gtk_button_set_label(copy, copiedUntil != 0 ? L("Copied", "已复制") : L("Copy report", "复制报告"));
        gtk_widget_set_sensitive(copy, s == null ? 0 : 1);
        gtk_label_set_text(deviceTitle, L("Device details", "设备信息"));
        gtk_label_set_text(sensorTitle, L("Hardware sensors", "硬件传感器"));
        var used = s?.MemoryTotalKiB - s?.MemoryAvailableKiB;
        var disk = s?.RootVolume;
        Metric(0, L("CPU usage", "处理器占用"), s?.CpuPercent / 100,
            s == null ? "—" : $"{s.Cores?.ToString() ?? "—"} {L("cores", "核")}  ·  {s.Threads?.ToString() ?? "—"} {L("threads", "线程")}");
        Metric(1, L("Memory used", "内存占用"), used / (double?)s?.MemoryTotalKiB,
            $"{Report.Memory(used)} / {Report.Memory(s?.MemoryTotalKiB)}");
        Metric(2, L("Root filesystem", "根分区占用"), disk?.UsedBytes / (double?)disk?.TotalBytes,
            $"{Report.Bytes(disk?.UsedBytes)} / {Report.Bytes(disk?.TotalBytes)}");
        if (s == null) return;
        Rows(deviceBox, details, DeviceDetails(s));
        Rows(sensorBox, sensors, SensorReadings(s));
    }

    private IEnumerable<(string, string)> DeviceDetails(Snapshot s)
    {
        yield return (L("Model", "整机型号"), s.Machine ?? "—");
        yield return (L("Processor", "处理器"), s.Processor ?? "—");
        yield return (L("OS", "操作系统"), s.Os ?? "—");
        yield return (L("Kernel", "系统内核"), s.Kernel ?? "—");
        yield return (L("BIOS date", "BIOS 日期"), s.BiosDate ?? "—");
        yield return (L("Available memory", "可用内存"), Report.Memory(s.MemoryAvailableKiB));
        yield return (L("Available space", "可用空间"), Report.Bytes(s.RootVolume?.AvailableBytes));
        if (s.Environment != "unconfirmed")
            yield return (L("Environment", "运行环境"), Report.EnvironmentLabel(s, zh));
        if (s.UsbPanelCandidates > 0)
            yield return (L("USB panel candidates", "小屏候选设备"), s.UsbPanelCandidates.Value.ToString());
    }

    private IEnumerable<(string, string)> SensorReadings(Snapshot s)
    {
        foreach (var gpu in s.Graphics)
        {
            yield return ($"GPU  ·  {gpu.Card}", $"PCI {gpu.PciId}");
            if (gpu.BusyPercent.HasValue)
                yield return (L("GPU usage", "显卡占用"), Report.Percent(gpu.BusyPercent));
            if (gpu.VramTotalBytes.HasValue)
                yield return (L("VRAM", "显存"), $"{Report.Bytes(gpu.VramUsedBytes)} / {Report.Bytes(gpu.VramTotalBytes)}");
        }
        if (s.Sensors.Count == 0)
            yield return (L("No readable sensors", "未发现可读传感器"), "—");
        foreach (var r in s.Sensors) yield return (Channel(r), Report.Sensor(r));
    }

    private static string Channel(Reading r)
    {
        var label = r.Label ?? r.Channel.Split('/')[^1].Split('_')[0];
        if (r.Channel.EndsWith("_average", StringComparison.Ordinal)) label += " (avg)";
        var channel = $"{r.Chip}  ·  {label}";
        return channel.Length > 29 ? channel[..28] + "…" : channel;
    }

    private const string Styles = """
        window, viewport { background: #0b111b; color: #e9f1fc; }
        label { color: #e9f1fc; font-size: 14px; }
        #title { font-size: 23px; font-weight: bold; }
        #status { color: #59dfcd; font-size: 13px; }
        button { min-width: 64px; background: #192636; color: #e9f1fc; border: 1px solid #2f4256; border-radius: 9px; padding: 7px 14px; box-shadow: none; text-shadow: none; }
        button:hover { background: #263c50; }
        button#copy { min-width: 98px; background: #52e0cf; border-color: #52e0cf; }
        button#copy:hover { background: #7bebde; }
        button#copy label { color: #092023; font-weight: bold; }
        #card { padding: 20px; background: #141e2b; border: 1px solid #263546; border-radius: 15px; }
        #metric, #key, #hint { color: #a7bbce; }
        #hint { font-size: 13px; }
        #section { font-size: 18px; font-weight: bold; padding-bottom: 4px; }
        #row { padding: 8px 0; border-top: 1px solid #233243; }
        label#cpu, label#memory, label#volume { font-size: 32px; font-weight: bold; }
        progressbar trough, progressbar progress { min-height: 6px; border: 0; border-radius: 6px; background: #263547; }
        #cpu progress { background: #57e3ce; }
        #memory progress { background: #ad9cfc; }
        #volume progress { background: #73afff; }
        """;
}

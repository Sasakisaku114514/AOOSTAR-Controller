using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop(Func<bool, CancellationToken, Task<Snapshot>> read, bool chinese, bool sampleData)
{
    private readonly List<Delegate> signals = [];
    private readonly List<Action> bindings = [];
    private readonly DesktopSampling sampling = new(read);
    private readonly List<double?> history = [];
    private readonly List<(string Name, nint Button)> tabs = [];
    private nint window, root, logo, stack, keys, chip;
    private readonly List<nint> rings = [];
    private bool compact;
    private bool light;
    private bool paused => sampling.Paused;
    private string page = "overview";
    private Snapshot? latest;
    private Reading? primaryPower;
    private readonly List<double?> powerHistory = [];
    private long copiedUntil;

    public static int Run(Func<bool, CancellationToken, Task<Snapshot>> read, bool zh, IEnumerable<double?>? sampleHistory = null)
    {
        try
        {
            if (gtk_init_check(0, 0) != 0)
            {
                var desktop = new Desktop(read, zh, sampleHistory != null);
                desktop.saveEnabled = sampleHistory == null && Path.IsPathFullyQualified(ConfigPath);
                if (desktop.saveEnabled)
                {
                    desktop.prefs = Preferences.Load(ConfigPath);
                    int selected = Array.FindIndex(DesktopLanguage.Choices, l => l.Code == desktop.prefs.Language);
                    if (selected >= 0) desktop.language = selected;
                    desktop.sampling.IntervalMs = desktop.prefs.Interval;
                }
                if (sampleHistory != null) desktop.history.AddRange(sampleHistory.TakeLast(59));
                desktop.Show();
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

    private nint Text(nint parent, string style, Func<string> value, bool expand = false, bool right = false)
    {
        var label = Label(parent, style, expand, right);
        bindings.Add(() =>
        {
            var text = value();
            gtk_label_set_text(label, text);
            if (expand) gtk_widget_set_tooltip_text(label, text);
        });
        return label;
    }

    private nint Button(nint parent, Func<string> label, Action action, char shortcut = '\0', string? style = null)
    {
        var button = Add(parent, gtk_button_new_with_label(""), false, style);
        gtk_widget_set_valign(button, 3);
        Connect(button, "clicked", action);
        if (shortcut != '\0') Shortcut(button, shortcut);
        bindings.Add(() => gtk_button_set_label(button, label()));
        return button;
    }

    private void Shortcut(nint button, char key)
    {
        gtk_widget_add_accelerator(button, "clicked", keys, key, 4, 0);
        gtk_widget_set_tooltip_text(button, "Ctrl+" + char.ToUpperInvariant(key));
    }

    private nint Drawing(int width, int height, Action<DashboardArt> paint)
    {
        var area = gtk_drawing_area_new();
        gtk_widget_set_size_request(area, width, height);
        DrawHandler draw = (widget, ctx, _) =>
        {
            paint(new(ctx, gtk_widget_get_allocated_width(widget), gtk_widget_get_allocated_height(widget)));
            return 0;
        };
        signals.Add(draw);
        ConnectDraw(area, "draw", draw, 0, 0, 0);
        // Scrolled GTK viewports can cache the child surface across parent redraws.
        bindings.Add(() => gtk_widget_queue_draw(area));
        return area;
    }

    private void Show()
    {
        var provider = gtk_css_provider_new();
        gtk_css_provider_load_from_data(provider, Styles, -1, 0);
        gtk_style_context_add_provider_for_screen(gdk_screen_get_default(), provider, 600);
        g_object_unref(provider);
        window = gtk_window_new(0);
        keys = gtk_accel_group_new();
        gtk_window_add_accel_group(window, keys);
        g_object_unref(keys);
        gtk_window_set_default_size(window, 1200, 756);
        gtk_window_set_title(window, "AOOSTAR Monitor");
        gtk_window_set_icon_from_file(window, Path.Combine(AppContext.BaseDirectory, "icon_64.png"), 0);
        Connect(window, "destroy", gtk_main_quit);
        ConfigureWindow();
        BuildShell();
        SetTheme(prefs.Light, false);
        gtk_widget_show_all(window);
        Navigate("overview");
        Gtk.Timer tick = _ => { Tick(); return 1; };
        uint timer = g_timeout_add(125, tick, 0);
        gtk_main();
        g_source_remove(timer);
        sampling.Dispose();
        GC.KeepAlive(tick);
        GC.KeepAlive(signals);
    }

    private void SetTheme(bool daylight, bool save = true)
    {
        light = daylight;
        if (save) SavePreferences();
        gtk_widget_set_name(window, light ? "day" : "night");
        var file = Path.Combine(AppContext.BaseDirectory, light ? "brand-light.png" : "brand-dark.png");
        var image = gdk_pixbuf_new_from_file_at_scale(file, 154, 30, 1, 0);
        if (image != 0)
        {
            gtk_image_set_from_pixbuf(logo, image);
            g_object_unref(image);
        }
        Render();
    }

    private void Navigate(string name)
    {
        page = name;
        gtk_stack_set_visible_child_name(stack, name);
        foreach (var tab in tabs) gtk_widget_set_name(tab.Button, tab.Name == ParentPage ? "selected" : "nav");
        Render();
    }

    private void ToggleLanguage() => ChooseLanguage(language == 2 ? 0 : 2);
    private void TogglePause()
    {
        sampling.TogglePause();
        if (!paused) { history.Clear(); powerHistory.Clear(); }
        Render();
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
        bool small = gtk_widget_get_allocated_width(window) < 1050 || gtk_widget_get_allocated_height(window) < 705;
        if (compact != small)
        {
            compact = small;
            gtk_widget_set_name(root, small ? "compact" : "normal");
            gtk_widget_set_size_request(chip, 0, small ? 156 : 190);
            foreach (var ring in rings) gtk_widget_set_size_request(ring, small ? 94 : 128, small ? 94 : 128);
            Render();
        }
        long now = Environment.TickCount64;
        UpdateControls(now);
        if (!sampleData) UpdateHardware(now);
        if (copiedUntil != 0 && copiedUntil <= now) { copiedUntil = 0; Render(); }
        if (sampling.Tick(now, out var fresh))
        {
            if (fresh != null)
            {
                latest = fresh;
                if (history.Count >= 60) history.RemoveAt(0);
                history.Add(fresh.CpuPercent);
                var power = Report.PrimaryPower(fresh.Sensors);
                if (power?.Channel != primaryPower?.Channel || power?.Domain != primaryPower?.Domain)
                    powerHistory.Clear();
                primaryPower = power;
                if (powerHistory.Count >= 60) powerHistory.RemoveAt(0);
                powerHistory.Add(power?.Value);
            }
            Render();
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

    private void Render()
    {
        foreach (var update in bindings) update();
        RefreshCapsule();
        if (panelOpen) gtk_widget_queue_draw(panelWindow);
        gtk_widget_queue_draw(window);
    }

    private IEnumerable<(string, string)> DeviceDetails(Snapshot s)
    {
        yield return (L("Model", "整机型号"), DisplayModel);
        yield return (L("Processor", "处理器"), s.Processor ?? "—");
        yield return (L("OS", "操作系统"), s.Os ?? "—");
        yield return (L("Kernel", "系统内核"), s.Kernel ?? "—");
        yield return (L("BIOS date", "BIOS 日期"), s.BiosDate ?? "—");
        yield return ("BIOS", s.BiosVersion ?? "—");
        yield return (L("Available memory", "可用内存"), Report.Memory(s.MemoryAvailableKiB));
        yield return (L("Available space", "可用空间"), Report.Bytes(s.RootVolume?.AvailableBytes));
        if (s.Environment != "unconfirmed")
            yield return (L("Environment", "运行环境"), L(Report.EnvironmentLabel(s, false), Report.EnvironmentLabel(s, true)));
        if (s.UsbPanelCandidates > 0)
            yield return (L("USB panel candidates", "小屏候选设备"), s.UsbPanelCandidates.Value.ToString());
    }

    private static string Channel(Reading r)
    {
        var label = r.Label ?? r.Channel.Split('/')[^1].Split('_')[0];
        if (r.Channel.EndsWith("_average", StringComparison.Ordinal)) label += " (avg)";
        var channel = $"{r.Chip}  ·  {label}";
        return channel.Length > 29 ? channel[..28] + "…" : channel;
    }

}

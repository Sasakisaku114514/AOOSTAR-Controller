using System.Text.Json;
using System.Text.Json.Serialization;
using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

[JsonSerializable(typeof(Preferences))]
internal partial class PreferenceJson : JsonSerializerContext;

internal sealed class Preferences
{
    public string? Model { get; set; }
    public string? Gpu { get; set; }
    public string? Language { get; set; }
    public bool Light { get; set; }
    public bool ConfirmExit { get; set; } = true;
    public int Interval { get; set; } = 2000;
    public bool KeepAbove { get; set; }
    public int[]? SavedCurve { get; set; }
    public int CustomWatts { get; set; } = 85;

    internal static Preferences Load(string path)
    {
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 16384 &&
                JsonSerializer.Deserialize(File.ReadAllText(path), PreferenceJson.Default.Preferences) is { } p)
            {
                if (p.Interval is not (500 or 1000 or 2000)) p.Interval = 2000;
                return p;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, PreferenceJson.Default.Preferences));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed partial class Desktop
{
    private static string ConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData,
        Environment.SpecialFolderOption.DoNotVerify), "aoostar-linux", "desktop.json");
    private Preferences prefs = new();
    private bool saveEnabled, saveFailed;
    private string? profilePending;
    private Task<bool>? profileChange;
    private bool profileError, profileDenied;
    private long profileTime;
    private nint capsule, capsuleButton;
    private bool capsuleOpen, expanded;
    private long nextMetric;
    private int metric;

    private void SavePreferences()
    {
        if (!saveEnabled) return;
        prefs.Light = light;
        try { prefs.Save(ConfigPath); saveFailed = false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { saveFailed = true; }
    }

    private int Ask(string title, string message, string accept, bool closing = false, string? decline = null)
    {
        var dialog = gtk_dialog_new();
        gtk_window_set_title(dialog, title);
        gtk_window_set_transient_for(dialog, window);
        gtk_window_set_resizable(dialog, 0);
        var area = gtk_dialog_get_content_area(dialog);
        gtk_widget_set_name(area, "dialogContent");
        gtk_container_set_border_width(area, 20);
        var caption = Add(area, gtk_label_new(title), style: "section");
        gtk_label_set_xalign(caption, 0);
        var label = Add(area, gtk_label_new(message));
        gtk_label_set_line_wrap(label, 1);
        gtk_label_set_xalign(label, 0);
        gtk_widget_set_size_request(label, 410, -1);
        gtk_widget_set_name(dialog, light ? "day" : "night");
        var cancel = gtk_dialog_add_button(dialog, decline ?? L("Cancel", "取消"), 0);
        if (closing) gtk_dialog_add_button(dialog, L("Minimize", "最小化到任务栏"), 2);
        gtk_dialog_add_button(dialog, accept, 1);
        gtk_widget_show_all(dialog);
        gtk_widget_grab_focus(cancel);
        int result = gtk_dialog_run(dialog);
        gtk_widget_destroy(dialog);
        return result;
    }

    private void ConfigureWindow()
    {
        Gtk.EventHandler onClose = (_, _, _) =>
        {
            if (!prefs.ConfirmExit) return 0;
            var answer = Ask(L("Close AOOSTAR Monitor", "关闭 AOOSTAR Monitor"),
                L("Minimize to keep monitoring, or quit to close all windows.",
                  "最小化后继续监测。退出将关闭所有监测窗口。"), L("Quit", "退出"), true);
            if (answer == 2) gtk_window_iconify(window);
            return answer == 1 ? 0 : 1;
        };
        signals.Add(onClose);
        ConnectEvent(window, "delete-event", onClose, 0, 0, 0);
    }

    private string ModeName(string mode) => mode switch
    {
        "performance" => L("Performance", "性能"),
        "balanced" => L("Balanced", "平衡"),
        "power-saver" => L("Power saver", "节能"),
        _ => "—"
    };

    private void SystemMode(nint parent)
    {
        var card = Card(parent, false);
        bindings.Add(() => gtk_widget_set_visible(card, latest?.Profiles != null && control == null ? 1 : 0));
        var head = Box(card, false, 10);
        Text(head, "section", () => L("System power profile", "系统电源模式"));
        Text(head, "key", () => profilePending != null ? L("Applying…", "正在应用…") :
            profileDenied ? L("Access denied. Try the local desktop.", "系统拒绝切换，请在本机桌面登录后重试。") :
            profileError ? L("Could not verify the change", "未确认切换成功") :
            L("Managed by Linux", "由 Linux 管理"), true, true);
        var modes = Columns(card);
        foreach (string mode in new[] { "power-saver", "balanced", "performance" })
        {
            bool Selected() => latest?.Profiles?.Active == mode;
            var button = Button(modes, () => (Selected() ? "✓  " : "") + ModeName(mode), () => SetMode(mode));
            bindings.Add(() =>
            {
                gtk_widget_set_visible(button, latest?.Profiles?.Available.Contains(mode) == true ? 1 : 0);
                gtk_widget_set_name(button, Selected() ? "modeSelected" : "mode");
                gtk_widget_set_sensitive(button, !paused && profilePending == null && !Selected() ? 1 : 0);
            });
        }
    }

    private void SetMode(string mode)
    {
        if (sampleData || paused || profilePending != null || latest?.Profiles?.Available.Contains(mode) != true) return;
        if (Ask(L("Change power profile", "切换电源模式"), string.Format(L(
            "Switch to {0}? This affects all applications and leaves watt limits and fan settings unchanged.",
            "切换至 {0}？这会影响所有应用，不会改写瓦数上限或风扇设置。"), ModeName(mode)),
            L("Apply", "应用")) != 1) return;
        if (paused || latest?.Profiles?.Available.Contains(mode) != true) return;
        profilePending = mode;
        profileError = profileDenied = false;
        profileTime = Environment.TickCount64;
        profileChange = Task.Run(() => ApplyProfile(mode,
            () => SystemProfiles.Read(CancellationToken.None),
            requested => SystemBus.Request(CancellationToken.None, "set-property", SystemProfiles.Service,
                SystemProfiles.Path, SystemProfiles.Service, "ActiveProfile", "s", requested) != null));
        Render();
    }

    internal static bool ApplyProfile(string mode, Func<SystemProfiles?> query, Func<string, bool> apply)
    {
        if (!SystemProfiles.Known(mode) || query() is not { } p || !p.Available.Contains(mode)) return false;
        return p.Active == mode || apply(mode) && query()?.Active == mode;
    }

    private void ToggleCapsule()
    {
        if (capsule == 0)
        {
            capsule = gtk_window_new(0);
            gtk_window_set_title(capsule, "AOOSTAR Mini");
            var screen = gdk_screen_get_default();
            var visual = gdk_screen_is_composited(screen) != 0 ? gdk_screen_get_rgba_visual(screen) : 0;
            if (visual != 0) gtk_widget_set_visual(capsule, visual);
            gtk_widget_set_name(capsule, visual == 0 ? "miniOpaque" : "mini");
            gtk_window_set_decorated(capsule, 0);
            gtk_window_set_accept_focus(capsule, 0);
            gtk_window_set_skip_taskbar_hint(capsule, 1);
            gtk_window_set_resizable(capsule, 0);
            capsuleButton = gtk_button_new();
            gtk_container_add(capsule, capsuleButton);
            gtk_widget_set_name(capsuleButton, "miniButton");
            Connect(capsuleButton, "clicked", () => { expanded = !expanded; RefreshCapsule(); });
            Gtk.EventHandler drag = (_, evt, _) =>
            {
                if (gdk_event_get_button(evt, out uint button) == 0 || button != 3 ||
                    gdk_event_get_root_coords(evt, out var x, out var y) == 0) return 0;
                gtk_window_begin_move_drag(capsule, 3, (int)x, (int)y, gdk_event_get_time(evt));
                return 1;
            };
            signals.Add(drag);
            ConnectEvent(capsuleButton, "button-press-event", drag, 0, 0, 0);
            Gtk.EventHandler close = (_, _, _) => { capsuleOpen = false; gtk_widget_set_visible(capsule, 0); return 1; };
            signals.Add(close);
            ConnectEvent(capsule, "delete-event", close, 0, 0, 0);
        }
        capsuleOpen = !capsuleOpen;
        if (capsuleOpen)
        {
            nextMetric = Environment.TickCount64 + 3000;
            RefreshCapsule();
            gtk_window_set_keep_above(capsule, prefs.KeepAbove ? 1 : 0);
            gtk_widget_show_all(capsule);
        }
        else gtk_widget_set_visible(capsule, 0);
        Render();
    }

    private void RefreshCapsule()
    {
        if (!capsuleOpen) return;
        var values = new List<string>();
        if (latest?.CpuPercent is double cpu) values.Add($"CPU  {cpu:0}%");
        if (CpuTemperature is { } temp) values.Add("CPU  " + Degrees(temp.Value));
        if (primaryPower is { } power) values.Add(PowerName(power) + "  " + Watts(power.Value));
        if (SelectedGpu?.BusyPercent is long gpu) values.Add($"GPU  {gpu}%");
        if (MemoryRatio is double m) values.Add($"RAM  {m:P0}");
        if (Inputs("RPM").FirstOrDefault() is { } fan) values.Add(Value(fan));
        if (values.Count == 0) values.Add("AOOSTAR");
        var value = expanded ? string.Join("     ·     ", values) : values[metric % values.Count];
        gtk_button_set_label(capsuleButton, (paused ? "Ⅱ   " : "●   ") + value);
        gtk_widget_set_tooltip_text(capsuleButton, L("Click to expand or collapse. Drag with the right button.",
            "单击展开或收起，按住右键拖动。"));
    }

    private void UpdateControls(long now)
    {
        if (deviceCopied != 0 && now >= deviceCopied) { deviceCopied = 0; Render(); }
        if (profileChange is { IsCompleted: true } task)
        {
            profileError = !task.IsCompletedSuccessfully || !task.Result;
            profileDenied = task.Exception?.GetBaseException() is UnauthorizedAccessException;
            profilePending = null;
            profileChange = null;
            profileTime = now;
            Render();
        }
        if (profileError && now - profileTime > 9000) { profileError = profileDenied = false; Render(); }
        if (!paused && prefs.Gpu == null && latest?.Graphics.Count > 1 && now >= rotateAt)
        {
            rotateAt = now + 6000;
            rotation++;
            Render();
        }
        if (capsuleOpen && !paused && !expanded && now >= nextMetric)
        {
            nextMetric = now + 3000;
            metric++;
            RefreshCapsule();
        }
    }
}

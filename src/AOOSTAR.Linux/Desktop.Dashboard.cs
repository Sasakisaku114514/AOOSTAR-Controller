using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed partial class Desktop
{
    private nint panelWindow;
    private bool panelOpen, panelFull;
    private int panelTarget;
    private string panelLayout = "";
    private List<(string Name, string Value)> desktopMonitors = [];

    private void MonitorControls(nint parent)
    {
        var card = Card(parent, false);
        var head = Box(card, false, 10);
        Text(head, "section", () => L("Dashboard", "监控看板"), true);
        Button(head, () => panelOpen ? L("Close dashboard", "关闭看板") : L("Open window", "在窗口打开"),
            () => ShowDashboard(!panelOpen, false), 'j');
        var screen = gdk_screen_get_default();
        var row = Box(card, false, 10);
        Text(row, "key", () => L("Monitor", "显示器"));
        var target = Button(row, () => "", () =>
        {
            panelTarget = (panelTarget + 1) % Math.Max(1, gdk_screen_get_n_monitors(screen));
            Render();
        });
        Text(row, "key", () => L("Esc to exit full screen", "按 Esc 退出全屏"), true, true);
        var full = Button(row, () => L("Full screen", "全屏"), () => ShowDashboard(true, true));
        bindings.Add(() =>
        {
            if (page != "displays" && !panelOpen) return;
            var monitors = new List<string>();
            var layout = new System.Text.StringBuilder();
            desktopMonitors = [];
            for (int i = 0; i < gdk_screen_get_n_monitors(screen); i++)
            {
                gdk_screen_get_monitor_geometry(screen, i, out var bounds);
                int scale = gdk_screen_get_monitor_scale_factor(screen, i);
                var monitor = gdk_display_get_monitor(gdk_display_get_default(), i);
                string? model = monitor != 0 ? System.Runtime.InteropServices.Marshal.PtrToStringUTF8(gdk_monitor_get_model(monitor)) : null;
                int refresh = monitor != 0 ? gdk_monitor_get_refresh_rate(monitor) : 0;
                string hz = refresh > 0 ? $"   ·   {refresh / 1000d:0.##} Hz" : "";
                monitors.Add($"{i + 1}   ·   {bounds.Width} × {bounds.Height}");
                layout.Append($"{i}:{model}@{bounds.X},{bounds.Y}/{bounds.Width}x{bounds.Height}*{scale}|");
                desktopMonitors.Add(($"{i + 1}    {model ?? L("Monitor", "显示器")}",
                    $"{bounds.Width} × {bounds.Height}   ·   {scale}×{hz}"));
            }
            if (layout.ToString() != panelLayout)
            {
                panelTarget = 0;
                panelLayout = layout.ToString();
                if (panelFull) ExitFullScreen();
            }
            gtk_button_set_label(target, monitors.ElementAtOrDefault(panelTarget) ?? "—");
            gtk_widget_set_sensitive(target, monitors.Count > 1 ? 1 : 0);
            gtk_widget_set_sensitive(full, monitors.Count > 0 ? 1 : 0);
        });
        Table(card, () => desktopMonitors);
    }

    private void ExitFullScreen()
    {
        gtk_window_unfullscreen(panelWindow);
        panelFull = false;
    }

    private void ShowDashboard(bool show, bool fullscreen)
    {
        if (panelWindow == 0) BuildDashboard();
        if (panelFull) ExitFullScreen();
        panelOpen = show;
        if (panelOpen)
        {
            gtk_widget_show_all(panelWindow);
            if (fullscreen && panelTarget < gdk_screen_get_n_monitors(gdk_screen_get_default()))
            {
                gtk_window_fullscreen_on_monitor(panelWindow, gdk_screen_get_default(), panelTarget);
                panelFull = true;
            }
        }
        else gtk_widget_set_visible(panelWindow, 0);
        Render();
    }

    private void BuildDashboard()
    {
        panelWindow = gtk_window_new(0);
        gtk_window_set_title(panelWindow, "AOOSTAR Dashboard");
        gtk_widget_set_name(panelWindow, "dashboard");
        gtk_window_set_default_size(panelWindow, 960, 376);
        Gtk.EventHandler close = (_, _, _) => { ShowDashboard(false, false); return 1; };
        Gtk.EventHandler key = (_, e, _) =>
        {
            if (gdk_event_get_keyval(e, out uint code) == 0 || code != 0xff1b) return 0;
            if (panelFull) ExitFullScreen();
            else ShowDashboard(false, false);
            return 1;
        };
        signals.Add(close);
        signals.Add(key);
        ConnectEvent(panelWindow, "delete-event", close, 0, 0, 0);
        ConnectEvent(panelWindow, "key-press-event", key, 0, 0, 0);
        var body = gtk_box_new(1, 12);
        gtk_widget_set_name(body, "panelBody");
        gtk_container_add(panelWindow, body);
        var header = Box(body, false, 14);
        Text(header, "panelClock", () => DateTime.Now.ToString("HH:mm"));
        Text(header, "panelName", () => DateTime.Now.ToString("yyyy-MM-dd"));
        Text(header, "status", Status, true, true);
        var gauges = Columns(body, true);
        void Gauge(string name, Func<double?> get, int ink)
        {
            var overlay = Add(gauges, gtk_overlay_new(), true);
            gtk_container_add(overlay, Drawing(112, 112, a => a.Ring(get(), false, ink)));
            var face = gtk_box_new(1, 1);
            gtk_widget_set_valign(face, 3);
            gtk_widget_set_halign(face, 3);
            gtk_overlay_add_overlay(overlay, face);
            var title = Text(face, "panelName", () => name);
            var value = Text(face, "panelMetric", () => Percent(get() * 100));
            gtk_label_set_xalign(title, .5f);
            gtk_label_set_xalign(value, .5f);
        }
        Gauge("CPU", () => latest?.CpuPercent / 100, 0x52e3df);
        Gauge("RAM", () => MemoryRatio, 0xac94ff);
        Gauge("GPU", () => SelectedGpu?.BusyPercent / 100d, 0x70acff);
        var bottom = Columns(body);
        gtk_widget_set_name(bottom, "panelFoot");
        void Stat(Func<string> value) => gtk_label_set_xalign(Text(bottom, "reading", value, true), .5f);
        Stat(() => "CPU    " + Degrees(CpuTemperature?.Value));
        Stat(() => (primaryPower?.Domain switch
        {
            PowerDomain.Apu => "APU", PowerDomain.CpuPackage => "CPU",
            PowerDomain.IntegratedGraphics => "GPU", _ => L("Power", "功率管理")
        }) + "    " + Watts(primaryPower?.Value));
        Stat(() => "GPU    " + Degrees(SelectedGpu?.TemperatureC));
    }
}

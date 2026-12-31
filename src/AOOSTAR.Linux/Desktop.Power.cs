using static AOOSTAR.Linux.Gtk;

namespace AOOSTAR.Linux;

internal sealed class PowerEditor
{
    internal static int Min => (int)NexControl.Board.HardMinW;
    internal static int Max => (int)NexControl.Board.HardMaxW;
    internal bool Open { get; private set; }
    internal int InitialWatts { get; private set; }

    internal ControlRequest? Select(int mode, ControlReply live, int lastCustom)
    {
        if (mode is >= 0 and <= 2)
        {
            Close();
            return new("power", mode);
        }
        if (mode != 3) throw new ArgumentOutOfRangeException(nameof(mode));
        Open = !Open;
        if (Open)
        {
            int watts = live is { Power: 3, Error: not "power" } ? live.Limits.Fast :
                live.Startup is { Power: 3 } p ? p.Watts : lastCustom;
            InitialWatts = Math.Clamp(watts, Min, Max);
        }
        return null;
    }

    internal ControlRequest? Apply(int watts) =>
        Open && watts >= Min && watts <= Max ? new("power", 3, watts) : null;
    internal void Close() => Open = false;
}

internal sealed partial class Desktop
{
    private readonly PowerEditor powerEditor = new();
    private nint powerScale;

    private void ChoosePower(int mode)
    {
        if (control == null || pending != null) return;
        var request = powerEditor.Select(mode, control, prefs.CustomWatts);
        if (request != null) Send(request);
        else
        {
            if (powerEditor.Open) gtk_range_set_value(powerScale, powerEditor.InitialWatts);
            Render();
            if (powerEditor.Open) gtk_widget_grab_focus(powerScale);
        }
    }

    private string ActivePower() => control switch
    {
        null or { Error: "power" } => "—",
        { Power: 0 } => L("Quiet", "安静档"),
        { Power: 1 } => L("Balanced", "平衡档"),
        { Power: 2 } => L("Performance", "性能档"),
        { Power: 3 } c => $"{TierName(3)}  ·  {c.Limits.Fast} W",
        _ => "—"
    };

    private void BuildPowerPanel(nint parent)
    {
        var offline = Text(parent, "key", ControlNote);
        var card = Box(parent, true, 0, true, "powerPanel");
        bindings.Add(() =>
        {
            gtk_widget_set_visible(offline, control == null && hardwareError == "offline" ? 1 : 0);
            gtk_widget_set_visible(card, control == null ? 0 : 1);
        });
        var top = Box(card, false, 12, style: "powerHeader");
        Text(top, "powerTitle", () => L("Power profiles", "功率档位"), true);
        var metrics = Columns(top, true);
        var watts = Box(metrics, true, 3);
        Text(watts, "key", () => primaryPower?.Domain == PowerDomain.Apu
            ? L("APU power", "APU 功耗") : L("CPU power", "处理器功率"));
        Text(watts, "powerWatts", () => primaryPower is { Domain: PowerDomain.CpuPackage or PowerDomain.Apu } reading
            ? $"{reading.Value:F1} W" : "—");
        var temp = Box(metrics, true, 3);
        Text(temp, "key", () => L("CPU temperature", "处理器温度"));
        Text(temp, "powerTemp", () => CpuTemperature?.Value is double celsius ? $"{celsius:0} °C" : "—");

        var modes = Box(card, false, 12, style: "powerModes");
        gtk_box_set_homogeneous(modes, 1);
        for (int i = 0; i < 4; ++i) BuildPowerTile(modes, i);

        var editor = BuildWattEditor(card);
        var current = Box(card, false, 12, style: "powerStatus");
        Text(current, "key", () => L("Power mode", "功耗模式"), true);
        Text(current, "reading", ActivePower, true);
        Box(current, false, 0, true);
        BuildRestoreSwitch(card);

        var note = Text(card, "key", ControlNote);
        var bottom = Box(card, false, 12, true);
        gtk_widget_set_valign(bottom, 2);
        Button(bottom, () => Caption("power-details") + "  ›", () => Navigate("power-details"), style: "powerLink");
        Box(bottom, false, 0, true);
        var reset = Button(bottom, () => L("Device defaults", "恢复设备默认"), () =>
        {
            if (Ask(L("Restore device defaults?", "恢复设备默认设置？"),
                L("Restore original power limits and automatic fans. Clear startup settings. Named profiles are kept.",
                  "恢复原始功耗和自动调速，清除开机策略。保留已命名的曲线配置。"), L("Restore", "恢复")) == 1)
                Send(new("reset"));
        }, style: "powerLink");
        bindings.Add(() =>
        {
            gtk_widget_set_visible(note, ControlNote().Length > 0 ? 1 : 0);
            gtk_widget_set_visible(reset, control is { CanRestore: true } ||
                control?.Startup is { Power: >= 0 } or { Fan: >= 0 } or { FanPolicy: not FanStartup.Never }
                    or { RestorePower: false } or { StorageError: true } ? 1 : 0);
            int ready = pending == null && control != null ? 1 : 0;
            gtk_widget_set_sensitive(reset, ready);
            gtk_widget_set_sensitive(modes, ready);
            gtk_widget_set_sensitive(editor, ready);
        });
    }

    private void BuildPowerTile(nint modes, int id)
    {
        var tile = Add(modes, gtk_button_new());
        var row = gtk_box_new(0, 6);
        gtk_container_add(tile, row);
        bool active() => control is { Error: not "power" } c && c.Power == id;
        var icon = Add(row, Drawing(24, 28, art => art.PowerIcon(id, light)));
        gtk_widget_set_valign(icon, 3);
        var name = Text(row, "tierName", () => TierName(id), true);
        var tick = Add(row, Drawing(16, 18, art => art.PowerTick(id, light)));
        gtk_widget_set_valign(tick, 3);
        Connect(tile, "clicked", () => ChoosePower(id));
        string[] styles = ["quietTile", "balancedTile", "performanceTile", "customTile"];
        bindings.Add(() =>
        {
            bool selected = active();
            int width = gtk_widget_get_allocated_width(window);
            gtk_widget_set_name(name, width < 1170 ? "smallTierName" : "tierName");
            gtk_widget_set_visible(tick, selected ? 1 : 0);
            gtk_widget_set_visible(icon, width < 960 && selected && TierName(id).Length > 8 ? 0 : 1);
            gtk_widget_set_name(tile, selected ? styles[id] : id == 3 && powerEditor.Open ? "editTile" : "powerTile");
        });
    }

    private nint BuildWattEditor(nint parent)
    {
        var editor = Box(parent, true, 7, style: "wattEditor");
        bindings.Add(() => gtk_widget_set_visible(editor, powerEditor.Open ? 1 : 0));
        Text(editor, "status", () => TierName(3));
        var row = Box(editor, false, 10);
        powerScale = Add(row, gtk_scale_new_with_range(0, PowerEditor.Min, PowerEditor.Max, 1), true);
        gtk_scale_set_draw_value(powerScale, 0);
        var spin = Add(row, gtk_spin_button_new(gtk_range_get_adjustment(powerScale), 1, 0));
        gtk_spin_button_set_numeric(spin, 1);
        gtk_spin_button_set_update_policy(spin, 1); // GTK_UPDATE_IF_VALID
        gtk_widget_set_valign(spin, 3);
        Text(row, "reading", () => "W");
        void Apply()
        {
            gtk_spin_button_update(spin);
            if (powerEditor.Apply(gtk_spin_button_get_value_as_int(spin)) is { } request) Send(request);
        }
        Connect(spin, "activate", Apply);
        Button(row, () => L("Cancel", "取消"), () => { powerEditor.Close(); Render(); }, style: "mode");
        Button(row, () => L("Apply", "应用"), Apply, style: "applyCurve");
        return editor;
    }

    private void BuildRestoreSwitch(nint parent)
    {
        var toggle = Add(parent, gtk_toggle_button_new(), style: "powerRestore");
        var row = gtk_box_new(0, 12);
        gtk_container_add(toggle, row);
        var labels = Box(row, true, 5, true);
        bool enabled() => control?.Startup?.RestorePower == true;
        Text(labels, "reading", () => L("Restore power at startup", "开机恢复功耗设置"));
        Text(labels, "key", () => enabled() ? L("On", "开启") : L("Off", "关闭"));
        var track = Add(row, Drawing(56, 30, art => art.PowerSwitch(enabled(), light)));
        gtk_widget_set_valign(track, 3);
        bool reflecting = false;
        Connect(toggle, "toggled", () =>
        {
            if (reflecting || control?.Startup == null) return;
            Send(new("boot-power", gtk_toggle_button_get_active(toggle) != 0 ? 1 : 0));
        });
        bindings.Add(() =>
        {
            gtk_widget_set_visible(toggle, control?.Startup != null ? 1 : 0);
            gtk_widget_set_sensitive(toggle, pending == null ? 1 : 0);
            reflecting = true;
            gtk_toggle_button_set_active(toggle, enabled() ? 1 : 0);
            reflecting = false;
        });
    }
}

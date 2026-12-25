using System.Text.Json;
using System.Windows.Input;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI;

internal sealed partial class MainWindow
{
    private string _afterCancel = "";
    private LayoutOffset? _pendingOffset;
    private string _ad = "";
    private string _offer = "";
    private async Task CampaignsAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(3000, token);
            while (!token.IsCancellationRequested)
            {
                string device = _settings.DeviceToken;
                foreach (var promo in new[] { false, true })
                {
                    try
                    {
                        var items = await CloudClient.Current.Fetch(promo, device, token) ?? [];
                        if (token.IsCancellationRequested || device != _settings.DeviceToken) break;
                        if (!promo) { _ad = items.FirstOrDefault()?.Text ?? ""; continue; }
                        if (!CanPark || _offer.Length > 0) continue;
                        var now = DateTimeOffset.UtcNow;
                        foreach (var item in items)
                        {
                            var key = "Promo_" + item.Id;
                            if (!CloudClient.CanShow(item, DesktopPreferences.Read(key), now)) continue;
                            if (DesktopPreferences.Write(key, now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)))
                                _offer = item.Text;
                            break;
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested) { UiLog.Write("campaign", ex.GetType().Name); }
                }
                await Task.Delay(TimeSpan.FromMinutes(30), token);
            }
        }
        catch (OperationCanceledException) { }
    }

    private long? _applicationStart;
    private bool _working;
    private string _cloudStatus = "";
    private static string T(string key) => LocalizerHost.Current.Get("S." + key);
    private bool WritableNow => Connected && CanPark && !App.ReadOnly && !_fan.IsProtected && !_power.IsApplying &&
        Environment.TickCount64 - _hub.PublishAt <= Math.Clamp(_refreshIntervalMs, 1000, 5000) * 3 &&
        DesktopHost.Fresh(_hub.Last, "cpu.temperature.package", DateTimeOffset.UtcNow, _refreshIntervalMs);
    private object BuildConsole(bool writable)
    {
        List<object> rows = [];
        List<object> actions = [];
        List<object> points = [];
        string title = "", status = _notice;
        void Row(string label, string? value, string op = "", int index = 0, bool active = false)
        {
            if (rows.Count < 96 && !string.IsNullOrWhiteSpace(value))
                rows.Add(new { label, value, op, index, active });
        }
        void Btn(string op, string key, bool enabled = true, bool active = false, string confirm = "") =>
            actions.Add(new { op, label = T(key), enabled = enabled && !_working, active,
                confirm = confirm == "" ? "" : T(confirm) });
        void Cmd(string op, string key, ICommand command, bool enabled = true, string confirm = "") =>
            Btn(op, key, enabled && command.CanExecute(null), confirm: confirm);
        string Join(params string?[] parts) => string.Join("   ·   ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        var s = _settings;
        var f = _fan;
        var p = _power;
        var api = CloudClient.Current;
        var layout = s.NativeLayout;
        switch (_page)
        {
            case "cpu":
                title = _cpu.CpuModelText;
                Row(T("Cpu.Usage"), _cpu.Load.Text);
                Row(T("Cpu.Temperature"), _cpu.Temperature.Text);
                Row(T("Cpu.PackagePower"), _cpu.PowerText);
                Row(T("Cpu.CoreClock"), _cpu.MaxClockText);
                foreach (var c in _cpu.CoreRows)
                    Row($"CPU {c.Index:00}", Join(c.ClockText, c.PowerText, c.IsRetained ? T("Cpu.PerCore.Retained") : ""));
                break;
            case "gpu":
                title = "GPU   /   " + T("Gpu.Detail");
                Cmd("rescan", "Gpu.Refresh", _gpu.RefreshAdaptersCommand);
                status = _gpu.RefreshHint;
                foreach (var g in _gpu.Adapters)
                {
                    if (g.IsVirtual) continue;
                    Row(g.IsIntegrated ? T("Gpu.Integrated") : "GPU", g.Name);
                    Row("PCI ID", g.PciId);
                    if (g.ShowLoad) Row(T("Gpu.Usage"), g.LoadText);
                    if (g.ShowTemperature) Row(T("Gpu.Temperature"), g.TemperatureText);
                    if (g.ShowMemory) Row(T("Gpu.Memory"), g.MemoryText);
                    Row(T("Gpu.SharedMemory"), g.SharedMemoryText);
                    Row(T("Gpu.Power"), g.ShowPower ? g.PowerText : "—");
                    Row(T("Gpu.CoreClock"), g.CoreClockText);
                    Row(T("Gpu.MemoryClock"), g.MemoryClockText);
                    if (!g.IsIntegrated) Row(T("Gpu.Link"), g.PcieLinkText);
                }
                break;
            case "storage":
                title = "S.M.A.R.T.";
                var disk = _storage.SelectedPartition;
                foreach (var part in _storage.Partitions)
                    Row(part.Name, Join(part.ModelText, part.CapacityDetailText), "disk", part.Index, part.Key == disk?.Key);
                if (disk != null)
                {
                    status = Join(_storage.DetailLoading ? T("Common.Pending") : "", _storage.DetailErrorText, _storage.DetailIdentityWarningText);
                    Cmd("retry", string.IsNullOrEmpty(_storage.DetailErrorText) ? "Storage.SmartRefresh" : "Storage.SmartRetry", _storage.RetrySmartDetailCommand);
                    Row(T("Storage.Temperature"), _storage.DetailTemperatureText);
                    Row(disk.HealthCardLabelText, disk.HealthCardText);
                    if (disk.LifeText != null) Row(T("Storage.Health"), disk.SmartText);
                    Row(T("Storage.Read"), disk.ReadText);
                    Row(T("Storage.Write"), disk.WriteText);
                    Row(T("Storage.Capability.Interface"), Join(disk.InterfaceText, disk.TransferModeText));
                    Row(T("Storage.Capability.Firmware"), disk.FirmwareText);
                    Row(T("Storage.Capability.PowerCycles"), disk.PowerCyclesText);
                    Row(T("Storage.Capability.PowerHours"), disk.PowerHoursText);
                    Row(T("Storage.Capability.HostRead"), disk.HostReadText);
                    Row(T("Storage.Capability.HostWritten"), disk.HostWrittenText);
                    Row(T("Storage.Capability.UnsafeShutdowns"), disk.UnsafeShutdownsText);
                    Row(T("Storage.Capability.MediaErrors"), disk.MediaErrorsText);
                    if (_storage.DetailAttributes is { } attrs)
                        foreach (var a in attrs)
                        {
                            if (a.Name is "PowerCycles" or "PowerHours" or "UnsafeShutdowns" or "MediaErrors") continue;
                            var unit = a.Name switch
                            {
                                "Used" or "Spare" or "SpareLimit" => " %",
                                "BusyMinutes" or "WarmMinutes" or "HotMinutes" => " min",
                                "Sensor" => " °C",
                                _ => ""
                            };
                            string label = a.Name is "WarningBits" or "Spare" or "SpareLimit" or "Used" or "UnitsRead" or
                                "UnitsWritten" or "ReadCommands" or "WriteCommands" or "BusyMinutes" or "ErrorEntries" or
                                "WarmMinutes" or "HotMinutes" or "Sensor" or "Reallocated" or "PowerRaw" or "TempRaw" or
                                "PendingSectors" or "Uncorrectable" or "CrcErrors" or "AtaRaw" ? T("Storage.Attr." + a.Name) : a.Name;
                            Row(a.Id + "  " + label, a.Name == "WarningBits" ? $"0x{a.Value:X2}" : $"{a.Value:N0}{unit}");
                        }
                }
                break;
            case "power":
                title = T("Power.Custom");
                status = p.IsApplying ? T("Power.Applying") : Join(p.StatusSlotText, _notice);
                if (status.Length == 0 && !writable) status = T(Connected ? "Error.ControlUnavailable" : "Power.Hint.NotConnected");
                Row(T("Power.Tiers"), p.CurrentPowerText);
                Row(T("Power.Custom"), p.RangeText);
                Btn("power-silent", "Power.Tier.Quiet", writable && p.CanApplyFromDesktop, p.IsQuietActive);
                Btn("power-balanced", "Power.Tier.Balanced", writable && p.CanApplyFromDesktop, p.IsBalancedActive);
                Btn("power-performance", "Power.Tier.Performance", writable && p.CanApplyFromDesktop, p.IsPerformanceActive);
                Row(T("Power.AutoRestore.Check"), p.AutoApplyStateText);
                Cmd("watts", "Power.Apply", p.ApplyCustomCommand, writable && p.CanApplyFromDesktop && p.HasRange);
                Btn("boot", "Power.AutoRestore.Check", writable && p.IsAutoApplyEnabled && p.IsAutoApplyKnown, p.AutoApplyOnBoot);
                if (p.UndoVisible) Cmd("undo", "Fan.Revert", p.UndoCommand, writable);
                break;
            case "fan":
                title = T("Fan.CurveTitle");
                status = Join(f.BusyText, f.FeedbackText, _notice);
                if (!f.IsAvailable) status = f.StatusText;
                Row(T("Fan.OwnerLabel"), Join(f.ModeText, f.StrategyText, f.StatusText));
                Row("RPM", Join(f.RpmText, f.CurrentTempText, f.MappedDutyText));
                Row(T("Fan.CurveTitle"), Join(f.RangeText, f.AppliedSummaryText));
                Btn("fan-silent", "Fan.Preset.Silent", writable && f.CanPickPreset, f.IsSilentPresetActive);
                Btn("fan-balanced", "Fan.Preset.Standard", writable && f.CanPickPreset, f.IsBalancedPresetActive);
                Btn("fan-performance", "Fan.Preset.Strong", writable && f.CanPickPreset, f.IsPerformancePresetActive);
                Cmd("take", "Fan.Takeover", f.TakeoverCommand, writable);
                Cmd("return", "Fan.ReturnFirmware", f.ReturnCommand, !App.ReadOnly && !p.IsApplying, "Fan.ReturnConfirm");
                Cmd("curve", "Fan.Apply", f.ApplyCurveCommand, writable);
                Cmd("new", "Fan.NewProfile", f.NewProfileCommand);
                Cmd("save", "Fan.Save", f.SaveProfileCommand);
                Cmd("copy", "Fan.SaveAs", f.SaveAsProfileCommand);
                Cmd("revert", "Fan.Revert", f.RevertProfileCommand);
                Cmd("delete", "Fan.Delete", f.DeleteProfileCommand, confirm: "Fan.DeleteConfirm");
                foreach (var pt in f.CurvePoints) points.Add(new { x = pt.TempC, y = pt.DutyPercent });
                int n = 0;
                foreach (var profile in f.Profiles)
                    Row(T("Fan.Profiles"), profile.Name, "profile", n++, profile == f.SelectedProfile);
                break;
            case "touch":
            case "display":
                title = T("Settings.Display.Title");
                status = Join(s.BusyMessage, _notice);
                Row(T("Settings.Display.Mode"), Join(s.DisplayStatusText, s.DisplayModeHint));
                Row(T("Settings.Display.Layout"), s.LayoutHint);
                int m = 0;
                foreach (var monitor in s.DisplayMonitors)
                    Row(s.MonitorLabel(monitor.FriendlyName), Join(monitor.ResolutionText, monitor.PositionText, monitor.StatusText,
                        monitor.IsPrimary ? T("Settings.Display.Monitor.PrimaryBadge") : monitor.CanSetPrimary ? T("Settings.Display.Monitor.SetPrimary") : ""),
                        monitor.CanSetPrimary && !App.ReadOnly ? "primary" : "", m++, monitor.IsPrimary);
                bool edit = s.DisplayWritable && !s.IsBusy;
                Btn("extend", "Settings.Display.Mode.Extended", edit && s.CanSelectExtended, s.IsModeExtended);
                Btn("internal", "Settings.Display.Mode.InternalOnly", edit && s.CanSelectInternalOnly, s.IsModeInternalOnly);
                Btn("external", "Settings.Display.Mode.ExternalOnly", edit && s.CanSelectExternalOnly, s.IsModeExternalOnly);
                Cmd("mode", "Settings.Display.Apply", s.ApplyDisplayModeCommand);
                Cmd("native", "Settings.Display.SetNative", s.ApplyResolutionCommand);
                Cmd("restore", "Settings.Display.Restore", s.RestoreBackupCommand, confirm: "Settings.Display.Restore");
                if (s.CanMapTouch)
                {
                    Btn("left", "Settings.Display.Layout.BuiltInLeft", edit, s.IsLayoutBuiltInLeft);
                    Btn("right", "Settings.Display.Layout.BuiltInRight", edit, s.IsLayoutBuiltInRight);
                    if (layout != null) Btn("offset", "Settings.Display.LayoutEditor.Apply", edit);
                    Btn("auto", "Settings.Display.AutoMap", edit && s.ToggleAutoMapCommand.CanExecute(null), s.AutoMapTouch);
                    Cmd("bind", "Settings.Display.BindTouch", s.BindTouchCommand, edit, "Settings.Display.BindConfirm.Danger");
                    int t = 0;
                    foreach (var touch in s.TouchItems)
                        Row(touch.ProductName, Join(touch.KindText, touch.MappedDisplayText, touch.BindingText),
                            touch.IsPhysicalHid && edit ? "touch" : "", t++, touch.IsSelected);
                }
                if (s.CanUsePanel) Btn("move", "Platform.Move", edit && s.CanMoveWindows);
                break;
            case "account":
                title = T("Platform.Account");
                Row(T("Platform.Installed"), s.VersionText);
                status = _working ? T("Common.Pending") : !api.Enabled ? T("Platform.Offline") : _cloudStatus;
                Btn("update", "Platform.CheckUpdate", api.Enabled);
                if (api.User == null)
                {
                    Btn("login", "Platform.Login", api.Enabled);
                    Btn("register", "Platform.Register", api.Enabled);
                }
                else
                {
                    Row(T("Platform.Email"), api.User.Email);
                    Btn("feedback", "Platform.Send", api.Enabled);
                    Btn("switch", "Platform.Switch");
                    Btn("logout", "Platform.Logout");
                }
                break;
            case "hardware":
            case "panel":
                title = T(_page == "hardware" ? "Settings.Diagnostics.Title" : "Settings.Display.Title");
                Row("AOOSTAR", _ad);
                Row(T("Settings.Machine.Title"), s.MachineProfileSummary);
                Row(T("Platform.Installed"), s.VersionText);
                if (_page == "hardware")
                {
                    Row("CPU", _cpu.CpuModelText);
                    foreach (var g in _gpu.Adapters)
                        if (!g.IsVirtual) Row("GPU", Join(g.Name, g.PciId));
                    Row(T("Settings.Diagnostics.Title"), s.ReportPathText);
                    Cmd("report", "Settings.Diagnostics.Generate", s.GenerateReportCommand);
                    Btn("release-notes", "Platform.NoticeTitle");
                }
                else
                {
                    Row(T("Settings.Display.Mode"), Join(s.DisplayStatusText, s.DisplayModeHint));
                    Row(T("Settings.Display.Layout"), s.LayoutHint);
                }
                if (s.CanUsePanel) Btn("move", "Platform.Move", s.CanMoveWindows && !s.IsBusy);
                break;
            case "settings":
            case "language":
                title = T("Settings.Software.Title");
                void Preference(string key, string value, params string[] controls) =>
                    rows.Add(new { label = T(key), value, op = "", index = 0, active = false, controls });
                Preference("Settings.Software.AutoStart", s.AutoStartText, "start");
                Preference("Settings.CloseConfirm.Title", "", "confirm");
                Preference("Settings.Software.RefreshRate", s.RefreshIntervalMs + " ms", "slow", "normal", "fast");
                Preference("Settings.FanTakeover.Title", T(s.IsFanTakeoverAlways ? "Settings.FanTakeover.Always" :
                    s.IsFanTakeoverNever ? "Settings.FanTakeover.Never" : "Settings.FanTakeover.Ask"), "ask", "always", "never");
                Btn("release-notes", "Platform.NoticeTitle");
                Btn("start", "Settings.Software.AutoStart", true, s.AutoStartEnabled);
                Btn("confirm", "Settings.CloseConfirm.Title", true, s.ConfirmOnClose);
                Btn("slow", "Settings.Software.RefreshRate.Slow", true, s.IsRefreshRateSlow);
                Btn("normal", "Settings.Software.RefreshRate.Normal", true, s.IsRefreshRateNormal);
                Btn("fast", "Settings.Software.RefreshRate.Fast", true, s.IsRefreshRateFast);
                Btn("ask", "Settings.FanTakeover.Ask", true, s.IsFanTakeoverAsk);
                Btn("always", "Settings.FanTakeover.Always", !App.ReadOnly, s.IsFanTakeoverAlways);
                Btn("never", "Settings.FanTakeover.Never", true, s.IsFanTakeoverNever);
                break;
        }
        var prompt = _prompt switch
        {
            "keep" => new { title = T(_pending == PendingKind.Mode ? "Settings.Overlay.Resolution.Title" : "Settings.Overlay.Topology.Title"),
                body = $"{Math.Max(0, (_deadline - Environment.TickCount64 + 999) / 1000)} s", yes = T("Settings.Overlay.Keep"), no = T("Settings.Overlay.Restore") },
            "exit" => new { title = T("Exit.Title"), body = Join(T("Exit.Body.Line1"), T("Exit.Body.Line2")), yes = T("Exit.Exit"), no = T("Action.Cancel") },
            "fan" => new { title = T("FanConsent.Title"), body = T("FanConsent.Hint"), yes = T("Fan.Takeover"), no = T("FanConsent.MonitorOnly") },
            _ => null
        };
        if (p.IsApplying) { _applicationStart ??= Environment.TickCount64; _warnUntil = 0; }
        else _applicationStart = null;
        long elapsed = _applicationStart is { } since ? Math.Max(0L, Environment.TickCount64 - since) / 1000 : 0;
        return new { page = _page, title, status, rows, actions, points, prompt, question = _prompt, busy = _working || (_page == "fan" && f.BusyText.Length > 0),
            fans_linked = _fan.Layout == FanLayout.Linked,
            floor = f.DraftFloor, ceiling = f.DraftCeiling, manual = f.IsManual, mode = f.ShowAppliedRow ? f.AppliedSummaryText : f.ModeText,
            profile_status = _page == "fan" ? f.ProfileStatusText : "",
            warning = Environment.TickCount64 < _warnUntil ? p.LastActionResultText : "",
            elapsed, offer = _offer, applying = p.IsApplying, progress = p.IsApplying ? T("Power.Confirming") : "",
            min = p.SliderMinimum, max = p.SliderMaximum, watts = p.SliderWatts, editable = f.CanEditPoints,
            name = _page == "fan" ? f.ProfileName : "", signed_in = api.User != null,
            layout, offset_x = layout?.X ?? 0, offset_y = layout?.Y ?? 0,
            labels = new[] { T("Action.Back"), T("Action.Confirm"), T("Action.Cancel"), T("Platform.Email"),
                T("Platform.Password"), T("Platform.Feedback"), T("Fan.ProfileName"), T("Settings.Display.Layout"), T("Common.Pending"), T("Power.Tiers"), T("Fan.QuickTitle"),
                T("Fan.Profiles"), T("Fan.Takeover"), T("Curve.Axis"), T("Curve.Target"), T("Fan.AddPoint"),
                T("Fan.RemovePoint"), T("Curve.Undo"), T("Curve.Redo"), T("Curve.Locked"), T("Curve.Draft"),
                T("Curve.Drag"), T("Curve.Reset") } };
    }

    private sealed record CurveInput(double x, double y);
    private sealed record Operation(string page, string op, int index = -1, int x = 0, int y = 0,
        string text = "", string secret = "", string question = "", CurveInput[]? points = null);

    private async Task HandleToolAsync(string action)
    {
        if (action == "request-close") { RequestClose(); return; }
        if (action == "view-close") { _page = ""; _notice = ""; _cloudStatus = ""; return; }
        Operation? a;
        try { a = JsonSerializer.Deserialize<Operation>(action[3..]); }
        catch (JsonException) { return; }
        if (a == null || a.text == null || a.secret == null) return;
        FanCurvePoint[]? Draft() => a.points is { Length: >= FanCurve.MinPoints and <= FanCurve.MaxPoints } input &&
            input.All(p => p != null && double.IsFinite(p.x) && double.IsFinite(p.y))
            ? input.Select(p => new FanCurvePoint(p.x, p.y)).ToArray() : null;
        if (a.op == "dismiss") { _offer = ""; SendDesktopState(null, EventArgs.Empty); return; }
        if (a.op is "yes" or "no" && _prompt.Length > 0 && _prompt == a.question)
        {
            bool yes = a.op == "yes";
            if (_prompt == "keep") { await ResolveDisplayAsync(yes); return; }
            if (_prompt == "exit" && yes) { ExitExplicitly(); return; }
            if (_prompt == "fan")
            {
                _preferences.Save(yes ? FanTakeoverPreference.Always : FanTakeoverPreference.Never);
                _settings.ReloadFanTakeover();
                if (yes && !App.ReadOnly) _ = RunFanAutoTakeoverAsync();
            }
            _prompt = _prompt == "exit" ? _afterCancel : "";
            _afterCancel = "";
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (a.page != _page || !CanPark || _working) return;
        _working = true;
        _notice = "";
        void Run(ICommand cmd, object? arg = null)
        {
            if (cmd.CanExecute(arg)) cmd.Execute(arg);
            else _notice = T("Error.ControlUnavailable");
        }
        var s = _settings;
        var f = _fan;
        var p = _power;
        try
        {
            switch (_page, a.op)
            {
                case ("power", "power-silent" or "power-balanced" or "power-performance"):
                case ("fan", "fan-silent" or "fan-balanced" or "fan-performance"):
                    if (!RequestPreset(a.op, "watch-" + _page)) _notice = T("Error.ControlUnavailable");
                    break;
                case ("gpu", "rescan"): Run(_gpu.RefreshAdaptersCommand); break;
                case ("storage", "disk"):
                    if (_storage.Partitions.FirstOrDefault(t => t.Index == a.index) is { } d)
                        Run(_storage.SelectPartitionCommand, d.Key);
                    break;
                case ("storage", "retry"): Run(_storage.RetrySmartDetailCommand); break;
                case ("power", _) when !WritableNow: _notice = T("Error.ControlUnavailable"); break;
                case ("power", "watts") when p.CanApplyFromDesktop && p.HasRange && a.x >= p.RangeMinW && a.x <= p.RangeMaxW:
                    p.CustomWatts = a.x.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Run(p.ApplyCustomCommand);
                    break;
                case ("power", "boot") when p.IsAutoApplyEnabled && p.IsAutoApplyKnown: p.AutoApplyOnBoot = !p.AutoApplyOnBoot; break;
                case ("power", "undo"): Run(p.UndoCommand); break;
                case ("fan", "return") when !App.ReadOnly && !p.IsApplying: Run(f.ReturnCommand); break;
                case ("fan", "take") when WritableNow: Run(f.TakeoverCommand); break;
                case ("fan", "curve") when WritableNow && f.CanAdjust:
                    if (Draft() is { } curve && f.AcceptsDraft(curve)) await f.ApplyDraftAsync(curve, PageToken);
                    else _notice = T("Fan.Feedback.CurveInvalid");
                    break;
                case ("fan", "new"): Run(f.NewProfileCommand); break;
                case ("fan", "profile") when f.CanAdjust && (uint)a.index < f.Profiles.Count:
                    f.SelectedProfile = f.Profiles[a.index]; break;
                case ("fan", "save" or "copy") when f.CanAdjust && a.text.Length <= 100:
                    if (Draft() is not { } draft || !f.SetProfileDraft(draft))
                    { _notice = T("Fan.Feedback.CurveInvalid"); return; }
                    f.ProfileName = a.text;
                    Run(a.op == "save" ? f.SaveProfileCommand : f.SaveAsProfileCommand); break;
                case ("fan", "delete"): Run(f.DeleteProfileCommand); break;
                case ("fan", "revert"): Run(f.RevertProfileCommand); break;
                case ("display" or "touch" or "hardware" or "panel" or "settings", "move") when s.CanMoveWindows && !s.IsBusy:
                    await MoveWindowsAsync(t => _notice = t); break;
                case ("display" or "touch", _) when !s.DisplayWritable || s.IsBusy: return;
                case ("display" or "touch", "extend") when s.CanSelectExtended: s.IsModeExtended = true; break;
                case ("display" or "touch", "internal") when s.CanSelectInternalOnly: s.IsModeInternalOnly = true; break;
                case ("display" or "touch", "external") when s.CanSelectExternalOnly: s.IsModeExternalOnly = true; break;
                case ("display" or "touch", "mode"): Run(s.ApplyDisplayModeCommand); break;
                case ("display" or "touch", "native"): Run(s.ApplyResolutionCommand); break;
                case ("display" or "touch", "restore"): Run(s.RestoreBackupCommand); break;
                case ("display" or "touch", "primary") when (uint)a.index < s.DisplayMonitors.Count && s.DisplayMonitors[a.index].CanSetPrimary:
                    Run(s.DisplayMonitors[a.index].SetPrimaryCommand); break;
                case ("display" or "touch", _) when !s.CanMapTouch: return;
                case ("display" or "touch", "left"): s.IsLayoutBuiltInLeft = true; break;
                case ("display" or "touch", "right"): s.IsLayoutBuiltInRight = true; break;
                case (_, "offset") when s.NativeLayout is { } current && !_panelSwitching:
                    if (current.Revision != a.index) { s.Refresh(); _tray?.Warn(T("Error.ControlUnavailable")); break; }
                    var origin = new LayoutOffset(a.x, a.y);
                    _pendingOffset = origin;
                    try
                    {
                        var result = await s.ApplyLayoutFromEditorAsync(origin, a.index);
                        if (!result.Ok) _tray?.Warn(_notice = UiText.DescribeCode(result.Code));
                    }
                    finally { if (_pending == null) _pendingOffset = null; }
                    break;
                case ("display" or "touch", "auto"): Run(s.ToggleAutoMapCommand); break;
                case ("display" or "touch", "bind"): Run(s.BindTouchCommand); break;
                case ("display" or "touch", "touch") when (uint)a.index < s.TouchItems.Count && s.TouchItems[a.index].IsPhysicalHid:
                    s.TouchItems[a.index].IsSelected = !s.TouchItems[a.index].IsSelected; break;
                case ("settings" or "hardware" or "panel" or "language", _):
                    switch (a.op)
                    {
                        case "start": s.AutoStartEnabled = !s.AutoStartEnabled; break;
                        case "confirm": s.ConfirmOnClose = !s.ConfirmOnClose; break;
                        case "slow": s.IsRefreshRateSlow = true; break;
                        case "normal": s.IsRefreshRateNormal = true; break;
                        case "fast": s.IsRefreshRateFast = true; break;
                        case "ask": s.IsFanTakeoverAsk = true; break;
                        case "always" when !App.ReadOnly: s.IsFanTakeoverAlways = true; break;
                        case "never": s.IsFanTakeoverNever = true; break;
                        case "release-notes":
                            try { await UsageNotice.ReviewAsync(); }
                            catch (Exception ex) when (ex is not OutOfMemoryException)
                            {
                                _notice = T("Platform.NoticeError");
                            }
                            break;
                        case "report": Run(s.GenerateReportCommand); break;
                    }
                    break;
                case ("account", _):
                    var api = CloudClient.Current;
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(PageToken))
                    {
                        limit.CancelAfter(TimeSpan.FromSeconds(15));
                        _cloudStatus = "";
                        switch (a.op)
                        {
                            case "login" or "register" when api.Enabled && api.User == null && a.secret.Length is >= 10 and <= 128 && a.text.Length <= 320:
                                await api.SignIn(a.text.Trim(), a.secret, a.op == "register", limit.Token); break;
                            case "logout" or "switch": await api.SignOut(limit.Token); break;
                            case "feedback" when api.Enabled && api.User != null && a.text.Trim().Length is > 0 and <= 2000:
                                await api.Feedback(a.text.Trim(), limit.Token); _cloudStatus = T("Platform.Sent"); break;
                            case "update" when api.Enabled:
                                var info = await api.CheckUpdate(limit.Token);
                                var key = info.Status(UpdateInfo.Installed);
                                _cloudStatus = PlatformText.Get(key) + (key == "NewVersion" ? "  " + info.Version : ""); break;
                            default: _cloudStatus = T("Platform.Invalid"); break;
                        }
                    }
                    break;
                default: _notice = T("Error.ControlUnavailable"); break;
            }
        }
        catch (CloudError ex) { _cloudStatus = PlatformText.Get(ex.Message); }
        catch (OperationCanceledException) { _cloudStatus = T("Platform.Timeout"); }
        catch (Exception ex)
        {
            UiLog.Write("console", ex.GetType().Name);
            _cloudStatus = _notice = T("Platform.Service");
        }
        finally { _working = false; SendDesktopState(null, EventArgs.Empty); }
    }
}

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
    private static readonly string? BuildNumber = typeof(MainWindow).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyFileVersionAttribute), false)
        .OfType<System.Reflection.AssemblyFileVersionAttribute>().FirstOrDefault()?.Version;
    private const string IssueUrl = "https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues";
    private static readonly string FeedbackEmail = string.Empty;

    private static void OpenFeedbackDestination(string op)
    {
        string destination = op switch
        {
            "issues" => IssueUrl,
            "email" when FeedbackEmail.Length > 0 => "mailto:" + FeedbackEmail,
            "folder" => System.IO.Directory.CreateDirectory(DiagnosticReport.DirectoryPath).FullName,
            _ => ""
        };
        if (destination.Length == 0) return;
        using var handle = System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(destination) { UseShellExecute = true });
    }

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
    private bool ViewOnly => ProcessorName.Value?.Contains("Intel", StringComparison.OrdinalIgnoreCase) == true ||
        AOOSTAR.Domain.MachineCatalog.ViewOnly(_settings.DetectedProfileToken, _settings.DetectedCpuToken) ||
        AOOSTAR.Domain.MachineCatalog.ViewOnly(_settings.DeviceToken);
    private bool WritableNow => !_fan.IsProtected && ControlReady;
    private bool BootPreferenceReady => !ViewOnly && Connected && CanPark && !_switchingMode && _power.IsAutoApplyEnabled;
    private bool PowerLimited => !_fan.CanPreparePower && (_fan.PowerRestricted || _power.Reduction is not null);
    private PowerModes AvailableModes(bool ready) =>
        _power.Modes(ready, _fan.PowerRestricted, _fan.CanPreparePower);
    private CustomPowerRange? EditablePower(bool ready) =>
        _power.CustomRange(ready, _fan.PowerRestricted, _fan.CanPreparePower);
    private bool ControlReady => !ViewOnly && Connected && !_fan.ControlBusy && CanPark && !App.ReadOnly && !_power.IsApplying &&
        Environment.TickCount64 - _hub.PublishAt <= Math.Clamp(_refreshIntervalMs, 1000, 5000) * 3 &&
        DesktopHost.Fresh(_hub.Last, "cpu.temperature.package", DateTimeOffset.UtcNow, _refreshIntervalMs);
    private object BuildConsole(bool ready)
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
        void Preference(string key, string value, params string[] controls) =>
            rows.Add(new { label = T(key), value, op = "", index = 0, active = false, controls });
        void Btn(string op, string key, bool enabled = true, bool active = false, string confirm = "") =>
            actions.Add(new { op, label = T(key), enabled = enabled && !_working, active,
                confirm = confirm == "" ? "" : T(confirm) });
        void Cmd(string op, string key, ICommand command, bool enabled = true, string confirm = "") =>
            Btn(op, key, enabled && command.CanExecute(null), confirm: confirm);
        string Join(params string?[] parts) => string.Join("   ·   ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        var s = _settings;
        bool limited = PowerLimited;
        bool writable = ready && !_fan.IsProtected;
        var custom = _page == "power" ? EditablePower(ready && !_working) : null;
        var f = _fan;
        var p = _power;
        var api = CloudClient.Current;
        var layout = s.NativeLayout;
        switch (_page)
        {
            case "cpu" or "gpu" or "storage" when RecentSnapshot is not { Readings.Count: > 0 }:
                title = _page switch { "cpu" => "CPU", "gpu" => "GPU", _ => "S.M.A.R.T." };
                if (_page == "gpu") Cmd("rescan", "Gpu.Refresh", _gpu.RefreshAdaptersCommand);
                status = T("Empty.NoData");
                break;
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
                if (string.IsNullOrWhiteSpace(status) && !_gpu.Adapters.Any(g => !g.IsVirtual))
                    status = T("Gpu.None");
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
                if (_storage.Partitions.Count == 0) status = T("Storage.Empty");
                foreach (var part in _storage.Partitions)
                    Row(part.Name, Join(part.ModelText, part.TotalText), "disk", part.Index, part.Key == disk?.Key);
                if (disk != null)
                {
                    status = Join(_storage.DetailLoading ? T("Common.Pending") : "", _storage.DetailErrorText, _storage.DetailIdentityWarningText);
                    Cmd("retry", string.IsNullOrEmpty(_storage.DetailErrorText) ? "Storage.SmartRefresh" : "Storage.SmartRetry", _storage.RetrySmartDetailCommand);
                    Row(T("Storage.Temperature"), _storage.DetailTemperatureText);
                    Row(disk.HealthCardLabelText, disk.HealthCardText);
                    if (disk.LifeText != null) Row(T("Storage.Health"), disk.SmartText);
                    Row(T("Storage.Read"), disk.ReadText);
                    Row(T("Storage.Write"), disk.WriteText);
                    Row(T("Storage.Capability.Interface"), disk.InterfaceSummary);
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
            case "power" or "fan" when ViewOnly:
                title = T("FanConsent.MonitorOnly");
                status = s.MachineProfileSummary;
                break;
            case "power":
                title = T("Power.Tiers");
                var modes = AvailableModes(ready);
                status = Join(LinkNotice, p.StatusSlotText, _notice);
                if (status.Length == 0 && !ready && !_switchingMode)
                    status = T(Connected ? "Error.ControlUnavailable" : "Power.Hint.NotConnected");
                if (status.Length == 0 && limited) status = T("Power.Reduction");
                Row(T("Overview.Status.PowerMode"), p.CurrentPowerText);
                Btn("power-silent", "Power.Tier.Quiet", modes.silent, p.IsQuietActive);
                Btn("power-balanced", "Power.Tier.Balanced", modes.balanced, p.IsBalancedActive);
                Btn("power-performance", "Power.Tier.Performance", modes.performance, p.IsPerformanceActive);
                Btn("power-custom", "Power.Tier.Custom", custom.HasValue, p.IsCustomActive);
                Preference("Power.AutoRestore.Check", p.AutoApplyStateText, "boot");
                Cmd("watts", "Power.Apply", p.ApplyCustomCommand, custom.HasValue);
                Btn("boot", "Power.AutoRestore.Check", BootPreferenceReady, p.AutoApplyOnBoot);
                if (p.UndoVisible) Cmd("undo", "Fan.Revert", p.UndoCommand, ready && !limited);
                break;
            case "fan":
                title = T("Fan.CurveTitle");
                status = Join(f.BusyText, f.FeedbackText, _notice);
                if (!f.IsAvailable) status = f.StatusText;
                Row(T("Fan.OwnerLabel"), Join(f.ModeText, f.StrategyText, f.StatusText));
                Row("RPM", Join(f.RpmText, f.CurrentTempText, f.MappedDutyText));
                Row(T("Fan.CurveTitle"), Join(f.RangeText, f.AppliedSummaryText));
                Btn("fan-silent", "Fan.Preset.Silent", ready && f.CanPickPreset, f.IsSilentPresetActive);
                Btn("fan-balanced", "Fan.Preset.Standard", ready && f.CanPickPreset, f.IsBalancedPresetActive);
                Btn("fan-performance", "Fan.Preset.Strong", ready && f.CanPickPreset, f.IsPerformancePresetActive);
                if (f.CanUnlockFan)
                    Cmd("unlock", "Fan.Takeover", f.TakeoverCommand, ready);
                else
                    Cmd("take", "Fan.Takeover", f.TakeoverCommand, writable);
                Cmd("return", "Fan.ReturnFirmware", f.ReturnCommand, !App.ReadOnly && !_switchingMode && !p.IsApplying);
                Cmd("curve", "Fan.Apply", f.ApplyCurveCommand, writable);
                Btn("template-silent", "Fan.Preset.Silent", f.CanAdjust);
                Btn("template-balanced", "Fan.Preset.Standard", f.CanAdjust);
                Btn("template-performance", "Fan.Preset.Strong", f.CanAdjust);
                Cmd("save", "Fan.Save", f.SaveProfileCommand, f.CanEditPoints);
                Cmd("copy", "Fan.SaveAs", f.SaveAsProfileCommand, f.CanEditPoints && f.SelectedProfile != null);
                Cmd("revert", "Fan.Revert", f.RevertProfileCommand);
                Cmd("delete", "Fan.Delete", f.DeleteProfileCommand, confirm: "Fan.DeleteConfirm");
                foreach (var pt in f.CurvePoints) points.Add(new { x = pt.TempC, y = pt.DutyPercent });
                int n = 0;
                foreach (var profile in f.Profiles)
                    Row(T("Fan.ProfileName"), profile.Name, "profile", n++, profile == f.SelectedProfile);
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
            case "usb-panel":
                title = T("Usb.Title");
                if (GemTarget is not { } target) { status = T("Usb.Missing"); break; }
                var matched = _gem.Matches(target);
                status = T(_gifError.Length > 0 ? _gifError : _gem.StatusKey(target));
                Preference("Usb.Theme", target.DisplayName, "theme-Spring", "theme-Summer", "theme-Autumn", "theme-Winter", "theme-Gaming");
                foreach (var theme in Enum.GetValues<GemTheme>())
                    Btn("theme-" + theme, "Usb." + theme, !_gifImporting, active: !_useGif && theme == _gemTheme);
                Preference("Usb.Gif", _gif is { } gif ? $"{gif.SourceWidth} × {gif.SourceHeight}"
                    : _hasGif ? T("Usb.Saved") : "960 × 376", "gif-import", "gif-use", "gif-remove");
                Btn("gif-import", _gifImporting ? "Common.Pending" : _hasGif ? "Usb.Replace" : "Usb.Import", !_gifImporting);
                var canPause = _useGif && _gem.Active && _gif is { Count: > 1 };
                Btn("gif-use", canPause && !_gifPaused ? "Usb.Pause" : "Usb.Play", !_gifImporting && _hasGif && (!_useGif || canPause), _useGif);
                Btn("gif-remove", "Usb.Remove", !_gifImporting && _hasGif);
                if (_useGif)
                {
                    Preference("Usb.Scale", "", "size-Fit", "size-Fill", "size-Original");
                    foreach (var scale in Enum.GetValues<GifScale>())
                        Btn("size-" + scale, "Usb." + scale, active: scale == _gifScale);
                }
                if (_gem.Active)
                {
                    var powerOp = _gem.Enabled ? "screen-off" : "screen-on";
                    Preference("Usb.Power", "", powerOp);
                    Btn(powerOp, "Usb.Power", _gem.CanSwitch, _gem.Enabled);
                    Btn("stop", "Usb.Stop", _gem.State != PanelState.Stopping);
                }
                else
                {
                    Btn("scan", "Usb.Scan", _gem.CanScan);
                    Btn("connect", "Usb.Connect", matched && _gem.CanConnect && !App.ReadOnly);
                    if (_gem.ShowPanelChoices(target))
                        for (int i = 0; i < _gem.Ports.Count; i++)
                            Row(T("Usb.Title"), $"#{i + 1}", "port", i, _gem.Port == _gem.Ports[i]);
                }
                break;
            case "account":
                title = T("Platform.Account");
                Row(T("Platform.Installed"), BuildNumber ?? s.VersionText);
                status = _working ? T("Common.Pending") : _cloudStatus.Length != 0 ? _cloudStatus : api.Enabled ? "" : T("Platform.OfflineFeedback");
                Btn("issues", "Platform.Issues");
                if (FeedbackEmail.Length > 0) Btn("email", "Platform.Email");
                Cmd("report", "Settings.Diagnostics.Generate", s.GenerateReportCommand);
                Btn("folder", "Platform.LogFolder");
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
                Row(T("Platform.Installed"), BuildNumber ?? s.VersionText);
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
                Preference("Settings.Software.AutoStart", s.AutoStartText, "start");
                Preference("Settings.CloseConfirm.Title", "", "confirm");
                Preference("Settings.Software.RefreshRate", s.RefreshIntervalMs + " ms", "slow", "normal", "fast");
                if (!ViewOnly)
                    Preference("Settings.FanTakeover.Title", T(s.IsFanTakeoverAlways ? "Settings.FanTakeover.Always" :
                        s.IsFanTakeoverNever ? "Settings.FanTakeover.Never" : "Settings.FanTakeover.Ask"), "ask", "always", "never");
                Btn("release-notes", "Platform.NoticeTitle");
                Btn("start", "Settings.Software.AutoStart", true, s.AutoStartEnabled);
                Btn("confirm", "Settings.CloseConfirm.Title", true, s.ConfirmOnClose);
                Btn("slow", "Settings.Software.RefreshRate.Slow", true, s.IsRefreshRateSlow);
                Btn("normal", "Settings.Software.RefreshRate.Normal", true, s.IsRefreshRateNormal);
                Btn("fast", "Settings.Software.RefreshRate.Fast", true, s.IsRefreshRateFast);
                if (ViewOnly) break;
                Btn("ask", "Settings.FanTakeover.Ask", true, s.IsFanTakeoverAsk);
                Btn("always", "Settings.FanTakeover.Always", !App.ReadOnly && !ViewOnly, s.IsFanTakeoverAlways);
                Btn("never", "Settings.FanTakeover.Never", true, s.IsFanTakeoverNever);
                break;
        }
        var warning = FanDialog(ModeSource.Desktop);
        var prompt = _prompt switch
        {
            "lower-fan" when warning != null => new { warning.title, warning.body, warning.yes, warning.no },
            "keep" => new { title = T(_pending == PendingKind.Mode ? "Settings.Overlay.Resolution.Title" : "Settings.Overlay.Topology.Title"),
                body = $"{Math.Max(0, (_deadline - Environment.TickCount64 + 999) / 1000)} s", yes = T("Settings.Overlay.Keep"), no = T("Settings.Overlay.Restore") },
            "exit" => new { title = T("Exit.Title"), body = T("Exit.Body.Line1") + " " + T("Exit.Body.Line2"), yes = T("Exit.Exit"), no = T("Action.Cancel") },
            "fan" => new { title = T("FanConsent.Title"), body = T("FanConsent.Hint"), yes = T("Fan.Takeover"), no = T("FanConsent.MonitorOnly") },
            _ => null
        };
        if (p.IsApplying) { _applicationStart ??= Environment.TickCount64; _warnUntil = 0; }
        else _applicationStart = null;
        long elapsed = _applicationStart is { } since ? Math.Max(0L, Environment.TickCount64 - since) / 1000 : 0;
        return new { page = _page, monitor_only = ViewOnly, title, status, rows, actions, points, prompt, question = warning?.question ?? _prompt, busy = _switchingMode || _working || (_page == "fan" && f.BusyText.Length > 0),
            fans_linked = _fan.Layout == FanLayout.Linked, fan_protected = f.IsProtected,
            floor = f.DraftFloor, ceiling = f.DraftCeiling, manual = f.IsManual, mode = f.IsManual && f.StrategyText.Length > 0 ? f.StrategyText : f.ModeText,
            profile_status = _page == "fan" ? f.ProfileStatusText : "",
            template = f.TemplateLevel, editor_revision = f.EditorRevision, curve_applied = _page == "fan" && f.ShowsAppliedCustom,
            issue_url = _page == "account" ? IssueUrl : "", feedback_email = _page == "account" ? FeedbackEmail : "",
            warning = _page != "power" && Environment.TickCount64 < _warnUntil ? p.StatusSlotText : "",
            elapsed, offer = _offer, applying = p.IsApplying, progress = p.IsApplying ? T("Power.Confirming") : "",
            min = custom?.min ?? 0, max = custom?.max ?? 0, watts = custom?.watts ?? 0,
            editable = !ViewOnly && f.CanEditPoints,
            name = _page == "fan" ? f.ProfileName : "", signed_in = api.User != null,
            layout, offset_x = layout?.X ?? 0, offset_y = layout?.Y ?? 0,
            labels = new[] { T("Action.Back"), T("Action.Confirm"), T("Action.Cancel"), T("Platform.Email"),
                T("Platform.Password"), T("Platform.Feedback"), T("Fan.ProfileName"), T("Settings.Display.Layout"), T("Common.Pending"), T("Power.Tiers"), T("Fan.QuickTitle"),
                T("Fan.NewProfile"), T("Fan.Takeover"), T("Curve.Axis"), T("Curve.Target"), T("Fan.AddPoint"),
                T("Fan.RemovePoint"), T("Curve.Undo"), T("Curve.Redo"), T("Curve.Locked"), T("Curve.Draft"),
                T("Curve.Drag"), T("Curve.Reset"), T("Fan.ReadOnlyPreset"), T("Fan.CopyTemplate"),
                T("Fan.TemplateHint"), T("Fan.NameHint"), T("Fan.SavedProfiles"), T("Fan.EmptyProfiles"),
                T("Platform.AccountTitle"), T("Platform.ReportTitle"), T("Platform.ReportSteps"),
                T("Platform.ReportLogs"), T("Platform.ReportPrivacy"), T("Fan.Feedback.CurveApplied"),
                T("Fan.DraftLabel"), T("Platform.ReportDetails"), T("Platform.NoLogin"), T("Fan.NameLimit"),
                T("Platform.EmailHint"), T("Platform.PasswordHint") } };
    }

    private sealed record CurveInput(double x, double y);
    private sealed record Operation(string page, string op, int index = -1, int x = 0, int y = 0,
        string text = "", string secret = "", string question = "", CurveInput[]? points = null, long editor_revision = -1, bool? enabled = null);

    private async Task RequestCustomPowerAsync(int watts, ModeSource source)
    {
        if (_switchingMode || _working && source != ModeSource.Page ||
            EditablePower(ControlReady) is not { } range ||
            watts < range.min || watts > range.max)
        {
            if (source == ModeSource.Touch) _touchBlocked = true;
            else _notice = T("Error.ControlUnavailable");
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (PowerLimited && !(_power.Reduction?.MaxWatts is int cap && watts <= cap))
        {
            _linkNoticeKey = "Power.Reduction";
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        _power.CustomWatts = watts.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await RequestPresetAsync("watts", "watch-power", source);
    }

    private async Task HandleToolAsync(string action, bool touchReply = false)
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
        if (a.op is "yes" or "no" && _fanChoice is { } choice &&
            (choice.Source == ModeSource.Touch) == touchReply && choice.Question == a.question)
        {
            CancelFanDialog();
            if (a.op == "yes" && Environment.TickCount64 < choice.Expires &&
                (!touchReply || _touchWatch == "watch-fan"))
                await RequestPresetAsync(choice.Action, "watch-fan", choice.Source, choice.Power);
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (touchReply && a is { page: "power", op: "watts" } && _touchWatch == "watch-power" && _prompt.Length == 0)
        {
            await RequestCustomPowerAsync(a.x, ModeSource.Touch);
            return;
        }
        if (touchReply || _prompt == "lower-fan") return;
        if (a.op == "dismiss") { _offer = ""; SendDesktopState(null, EventArgs.Empty); return; }
        if (a.op == "cancel" && a.question == "fan" && _prompt == "fan")
        {
            _prompt = "";
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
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
        if (a.page != _page || !CanPark || _working || _switchingMode) return;
        if (ViewOnly && (a.page is "fan" or "power" || a.op is "ask" or "always" or "never")) return;
        if (_fanChoice?.Source == ModeSource.Touch && _page is "fan" or "power") CancelFanDialog();
        // A slow file or decoder must not take the shared lock for all tool pages.
        if (a is { page: "usb-panel", op: "gif-import" })
        {
            await ImportGifAsync(a.text);
            return;
        }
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
                case ("power", "power-silent" or "power-balanced" or "power-performance" or "undo"):
                case ("fan", "fan-silent" or "fan-balanced" or "fan-performance" or "take" or "unlock"):
                    await RequestPresetAsync(a.op, "watch-" + _page, ModeSource.Page);
                    break;
                case ("usb-panel", _): await GemActionAsync(a.op, a.index); break;
                case ("gpu", "rescan"): Run(_gpu.RefreshAdaptersCommand); break;
                case ("storage", "disk"):
                    if (_storage.Partitions.FirstOrDefault(t => t.Index == a.index) is { } d)
                        Run(_storage.SelectPartitionCommand, d.Key);
                    break;
                case ("storage", "retry"): Run(_storage.RetrySmartDetailCommand); break;
                case ("power", "boot"):
                    if (BootPreferenceReady && a.enabled is bool enabled)
                    {
                        _linkNoticeKey = "";
                        await p.SetAutoApplyOnBootAsync(enabled);
                    }
                    else _notice = T("Error.ControlUnavailable");
                    break;
                case ("power", "watts"):
                    await RequestCustomPowerAsync(a.x, ModeSource.Page);
                    break;
                case ("fan", "return") when !App.ReadOnly && !p.IsApplying: Run(f.ReturnCommand); break;
                case ("fan", "template-silent" or "template-balanced" or "template-performance"):
                    if (!f.CopyTemplate(a.op["template-".Length..])) _notice = T("Error.ControlUnavailable");
                    break;
                case ("fan", "curve") when WritableNow && f.CanEditPoints && a.editor_revision == f.EditorRevision:
                    if (Draft() is { } curve && f.AcceptsDraft(curve)) await f.ApplyDraftAsync(curve, PageToken);
                    else _notice = T("Fan.Feedback.CurveInvalid");
                    break;
                case ("fan", "profile") when f.CanAdjust && (uint)a.index < f.Profiles.Count:
                    f.SelectedProfile = f.Profiles[a.index]; break;
                case ("fan", "save" or "copy") when f.CanEditPoints && a.editor_revision == f.EditorRevision && a.text.Length <= 100:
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
                        case "always" when !App.ReadOnly && !ViewOnly: s.IsFanTakeoverAlways = true; break;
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
                case ("account", "report"):
                    await s.GenerateReportCommand.TryExecuteAsync(null);
                    _cloudStatus = s.ReportPathText;
                    break;
                case ("account", "issues" or "email" or "folder"):
                    OpenFeedbackDestination(a.op);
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

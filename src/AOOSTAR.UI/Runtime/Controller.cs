using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Display;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI;

// Invisible HWND for the single-instance message and the notification area.
// Only the Rust renderer owns visible pages, including all drill-downs.
internal sealed partial class MainWindow : Window
{
    public const string WindowTitle = "AOOSTAR Controller";
    public const long WindowedCommandId = 0x47464C50;
    internal bool EnableDesktop { get; set; }
    private readonly DisplaySessionService _service;
    private readonly PanelLayoutMemory _layouts = PanelSwitch.ReadLayouts();
    private long _checkLayoutAt;
    private bool _displayChanged;
    private readonly UiDataSources _ui;
    private readonly IUiPreferencesStore _preferences = new JsonFileUiPreferencesStore();
    private readonly SnapshotHub _hub = new();
    private readonly SettingsViewModel _settings;
    private readonly CpuViewModel _cpu;
    private readonly GpuViewModel _gpu;
    private readonly StorageViewModel _storage;
    private readonly FanControlViewModel _fan;
    private readonly PowerViewModel _power;
    private TrayAndHotkey? _tray;
    private readonly CancellationTokenSource _campaigns = new();
    private CancellationToken PageToken => _campaigns.Token;
    private int _refreshIntervalMs;
    private string _notice = "";
    private long _warnUntil;
    private string _page = "";
    private string _prompt = "";
    private bool _exiting;
    private bool _overlayBusy;
    private PendingKind? _pending;
    private long _deadline;
    private bool CanPark => !_overlayBusy && !_settings.IsTopologyCommitPending && !_exiting && _prompt == "";
    private bool Connected => App.DiagnosticChannel?.IsConnected == true;

    internal MainWindow(DisplaySessionService service, bool windowed, UiDataSources ui)
    {
        _service = service;
        _ui = ui;
        Title = WindowTitle;
        Width = Height = 1;
        WindowStyle = WindowStyle.None;
        _settings = new SettingsViewModel(service,
            backupExists: () => File.Exists(new DisplayStateFiles(DisplayStateFiles.DefaultDirectory).BackupPath),
            escapeHatchState: () => _tray?.EscapeHatchCode,
            report: Report, preferences: _preferences, diagnosticFacts: DiagnosticFacts, localizer: LocalizerHost.Current,
            detectedMachineName: DetectedMachineName);
        _settings.SwitchSmallPanel = on => SetPanelFromUiAsync(on, notify: true);
        _settings.TopologyChanged += (_, e) => {
            _pending = e.PendingKind;
            _deadline = Environment.TickCount64 + 15000;
            _settings.IsTopologyCommitPending = true;
            _prompt = "keep";
            if (!PresentController()) _ = ResolveDisplayAsync(false);
            SendDesktopState(null, EventArgs.Empty);
        };
        _settings.EffectiveTopologyChanged += (_, _) => RefreshTouchPlacement();
        _settings.RefreshIntervalChanged += (_, _) => _refreshIntervalMs = _preferences.ReadRefreshIntervalMs();
        _refreshIntervalMs = _preferences.ReadRefreshIntervalMs();
        _cpu = new CpuViewModel(ui.Sensors);
        _gpu = new GpuViewModel(ui.Sensors);
        _storage = new StorageViewModel(ui.Sensors, smartDetail: ui.SmartDetail, smartCacheStore: new SmartDetailCacheFile());
        _fan = new FanControlViewModel(ui.Fan, ui.ControlState, new SnapshotHub.FanSource(_hub, () => _refreshIntervalMs), ui.Capabilities,
            footer: new PageFooterService(), localizer: LocalizerHost.Current)
        {
            Layout = FanDisplay.ForDevice(_settings.DetectedProfileToken, _settings.DetectedCpuToken),
            MayReconnect = () => !ViewOnly && !_exiting && !_settings.IsFanTakeoverNever && !PageToken.IsCancellationRequested
        };
        _settings.Fan = _fan;
        _power = new PowerViewModel(ui.PowerRead, ui.Power, ui.Capabilities, delay: null, localizer: LocalizerHost.Current)
        { IsGt37 = _settings.DetectedProfileToken == "gt37" };
        _power.VerificationWarning += text =>
        {
            _warnUntil = Environment.TickCount64 + 12000;
            _tray?.Warn(text);
        };
        _settings.LanguageChanged += (_, _) => {
            _notice = _cloudStatus = "";
            _tray?.RefreshText();
            _fan.OnLanguageChanged();
            _power.OnLanguageChanged();
            _settings.OnLanguageChanged();
            _cpu.OnLanguageChanged();
            _gpu.OnLanguageChanged();
            _storage.OnLanguageChanged();
            PublishLanguage();
        };
        Loaded += OnReady;
        Closing += (_, e) => { if (!_exiting) { e.Cancel = true; RequestClose(); } };
    }

    private void Report(DisplayCode? code, string text) =>
        _notice = code is DisplayCode.Ok or DisplayCode.NoBuiltIn &&
            text.Contains(BuiltInDisplayResolver.BuiltInNameHint, StringComparison.OrdinalIgnoreCase)
            ? UiText.DescribeCode(code.Value)
            : UiText.Sanitize(text);

    private IReadOnlyList<KeyValuePair<string, string>> DiagnosticFacts() =>
    [
        new("Page", _page),
        new("Device", _settings.MachineProfileSummary),
        new("IPC", Connected.ToString()),
        new("IPC status", App.DiagnosticChannel?.LastFailureCode ?? "-"),
        new("IPC last operation", App.DiagnosticChannel?.LastFaultOperation ?? "-"),
        new("IPC last failure", App.DiagnosticChannel?.LastFaultCode ?? "-"),
        new("Fan", _fan.StatusText),
        new("Fan mode", _fan.ModeText),
        new("Fan feedback", _fan.FeedbackText),
        new("Fan strategy", _fan.StrategyText),
        new("Fan preset", _fan.ActivePreset),
        new("Fan editor", _fan.TemplateLevel.Length == 0 ? "custom" : _fan.TemplateLevel),
        .. CurrentReadings(),
        new("Power", _power.CurrentPowerText),
        new("Power mode", _power.DisplayTier),
        new("STAPM / PPT Slow / PPT Fast", _power.DiagnosticLimits),
        new("Power result", _power.LastActionResultText)
    ];

    private IEnumerable<KeyValuePair<string, string>> CurrentReadings()
    {
        if (GemTarget is { } target)
            yield return new("USB panel", $"{target.DisplayName} / {_gem.State} / {(_useGif ? "GIF" : _gemTheme.ToString())}");
        if (_hub.Last is not { } snapshot) yield break;
        var now = DateTimeOffset.UtcNow;
        bool Fresh(string id) => DesktopHost.Fresh(snapshot, id, now, _refreshIntervalMs);
        if (Fresh("cpu.temperature.package"))
            yield return new("CPU temperature (C)", FormattableString.Invariant($"{snapshot.Value("cpu.temperature.package"):F1}"));
        if (Fresh("cpu.power.package"))
            yield return new("CPU package (W)", FormattableString.Invariant($"{snapshot.Value("cpu.power.package"):F1}"));
        var fans = FanReadings.ResolveChannels(snapshot, _fan.Layout, Fresh);
        if (fans.Primary is double first) yield return new("Fan 1 (RPM)", FormattableString.Invariant($"{first:F0}"));
        if (fans.Secondary is double second) yield return new("Fan 2 (RPM)", FormattableString.Invariant($"{second:F0}"));
    }

    private async void OnReady(object sender, RoutedEventArgs args)
    {
        Hide();
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnWindowMessage);
        try
        {
            _tray = new TrayAndHotkey(_service, Report, () => PresentController(), () => _settings.Refresh(), ExitExplicitly)
            {
                ReadModes = ReadTrayModesAsync,
                ApplyMode = ApplyTrayModeAsync
            };
            _tray.Attach();
            await _service.TryResolvePendingAsync();
            _settings.Refresh();
            if (!App.ReadOnly && !DesktopPreferences.PanelOff && _settings.CanMapTouch && !SessionEnvironment.IsRemoteSession())
            {
                var state = _service.GetState();
                if (state.HasPhysicalExternal && state.Topology != TopologyKind.Extended)
                    await (!_layouts.HasEntries && _preferences.ReadDisplayLayoutOffset() is { } o
                        ? _service.EnsureExtendedAsync(new LayoutOffset(o.X, o.Y))
                        : _service.EnsurePanelExtendedAsync(_settings.RelativeLayout, _layouts));
                _settings.Refresh();
                await _settings.ApplyDefaultTouchAsync();
            }
        }
        catch (Exception ex) { UiLog.Write("startup", ex.GetType().Name); }
        if (_exiting) return;
        _ = PanelRequest.ListenAsync(on => SetPanelFromUiAsync(on, notify: false), PageToken, PresentController);
        if (!App.ReadOnly && !ViewOnly)
        {
            var choice = _preferences.Read();
            if (choice == FanTakeoverPreference.Always) _ = RunFanAutoTakeoverAsync();
            else if (choice != FanTakeoverPreference.Never) _prompt = "fan";
        }
        if (CloudClient.Current.Enabled) _ = CampaignsAsync(PageToken);
        _ = KeepControlAliveAsync(PageToken);
        _ = SampleAsync(PageToken);
        StartDesktop();
    }

    private async Task KeepControlAliveAsync(CancellationToken ct)
    {
        // A monitor-only user has no lease renewal traffic. The server closes idle pipes
        // after 15 s. StateGet is read-only and at most one can be outstanding here.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (!Connected || _power.IsApplying) continue;
                try
                {
                    if (_fan.NeedsRecoveryCheck && CanPark && !_working) await _fan.RefreshAsync(ct);
                    else if (_fan.IsManual || !_ui.Power.IsLeaseHeld)
                    {
                        var result = await _ui.ControlState.ReadAsync(ct);
                        if (_fan.IsManual && result.Value is { } state &&
                            (state.SafeMode || state.ManualEntryBlocked || state.ControlState != ControlState.Manual))
                            await _fan.RefreshAsync(ct);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { UiLog.Write("ipc.state", ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task SampleAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _ui.Sensors.ReadAsync(ct);
                if (result.Status == UiReadStatus.Ok && result.Value is { } snapshot)
                {
                    snapshot = SnapshotHub.Current(snapshot, DateTimeOffset.UtcNow, _refreshIntervalMs);
                    result = UiReadResult<SensorSnapshot>.Ok(snapshot);
                    _hub.Publish(snapshot, Environment.TickCount64);
                }
                else _hub.Invalidate();
                ApplyDetailSnapshot(result);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _hub.Invalidate(); UiLog.Write("sample", ex.GetType().Name); }
            try { await Task.Delay(Math.Clamp(_refreshIntervalMs, 250, 5000), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void ApplyDetailSnapshot(UiReadResult<SensorSnapshot> result)
    {
        switch (_page)
        {
            case "cpu": _cpu.Apply(result); break;
            case "gpu": _gpu.Apply(result); break;
            case "storage":
                _storage.Apply(result);
                if (result.Status == UiReadStatus.Ok && result.Value is { Readings.Count: > 0 } &&
                    _storage.SelectedPartition == null && _storage.Partitions.Count == 1)
                    _storage.SelectPartitionCommand.Execute(_storage.Partitions[0].Key);
                break;
        }
    }

    private async Task ResolveDisplayAsync(bool keep)
    {
        if (_pending is not { } kind || _overlayBusy) return;
        _overlayBusy = true;
        try
        {
            if (keep && Environment.TickCount64 < _deadline)
            {
                try
                {
                    var commit = _pendingOffset == null ? await _service.CommitPendingAsync() : await _service.KeepLayoutAsync();
                    if (!commit.Ok) _tray?.Warn(UiText.DescribeCode(commit.Code));
                    Report(commit.Code, commit.Message);
                    if (commit.Ok)
                    {
                        if (_pendingOffset is { } o)
                        {
                            var state = _service.GetState();
                            if (GFlipLayout.Read(state) is { } panel && panel.X == o.X && panel.Y == o.Y)
                                PanelSwitch.Remember(_layouts, state);
                        }
                        return;
                    }
                }
                catch (Exception ex) { UiLog.Write("display.commit", ex.GetType().Name); }
            }
            var result = kind == PendingKind.Mode ? await _service.RestorePendingModeAsync() : await _service.RestoreLastConfigAsync();
            Report(result.Code, result.Message);
        }
        catch (Exception ex) { UiLog.Write("display.restore", ex.GetType().Name); _notice = UiText.DescribeCode(DisplayCode.PlatformUnavailable); }
        finally
        {
            _pendingOffset = null;
            _pending = null;
            _settings.IsTopologyCommitPending = false;
            _overlayBusy = false;
            _prompt = "";
            _settings.Refresh();
            RefreshTouchPlacement();
        }
    }

    private void StartDesktop()
    {
        if (_exiting) return;
        _desktop = DesktopHost.TryStart(Dispatcher, OnDesktopAction);
        if (_desktop == null) { _ = FinishDesktopAsync(false); return; }
        _desktopTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _desktopTimer.Tick += SendDesktopState;
        _desktopTimer.Tick += CheckPanelLayout;
        _desktopTimer.Start();
        SendDesktopState(null, EventArgs.Empty);
    }

    private bool PresentController() => _desktop?.Present(null) == true;
    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0218 && wParam.ToInt64() == 4) _ = _gem.StopAsync(); // PBT_APMSUSPEND
        // WM_DISPLAYCHANGE, DBT_DEVNODES_CHANGED and resume. Coalesce driver notifications.
        if (msg == 0x007E || (msg == 0x0219 && wParam.ToInt64() == 7) ||
            (msg == 0x0218 && wParam.ToInt64() is 7 or 18))
        {
            _checkLayoutAt = Environment.TickCount64 + 900;
            _displayChanged |= msg == 0x007E;
        }
        if (msg != NativeUi.WmCopyData || lParam == IntPtr.Zero ||
            Marshal.PtrToStructure<NativeUi.CopyDataStruct>(lParam).DwData.ToInt64() != WindowedCommandId) return IntPtr.Zero;
        handled = PresentController();
        return handled ? new IntPtr(1) : IntPtr.Zero;
    }

    private async void CheckPanelLayout(object? sender, EventArgs args)
    {
        long now = Environment.TickCount64;
        if (now < _checkLayoutAt || !CanPark || _working || _panelSwitching || _settings.IsBusy) return;
        _checkLayoutAt = now + 5000;
        try
        {
            bool changed = _displayChanged;
            _displayChanged = false;
            if (!_settings.CanMapTouch || DesktopPreferences.PanelOff)
            {
                _layouts.Reset();
                if (changed) _settings.Refresh();
                return;
            }
            var state = _service.GetState();
            var layout = GFlipLayout.Read(state);
            if (changed || layout != _settings.NativeLayout)
                _settings.Refresh();
            if (!_layouts.Observe(state, now, out var move))
            {
                if (_layouts.Settling) _checkLayoutAt = now + 1100;
                else if (changed) RefreshTouchPlacement();
                return;
            }
            if (move is not { } target || layout == null)
            {
                PanelSwitch.Remember(_layouts, state, automatic: _layouts.EnvironmentChanged);
                RefreshTouchPlacement();
                return;
            }

            _settings.IsBusy = true;
            try
            {
                var result = await _service.RestorePanelPositionAsync(target, layout.Revision);
                UiLog.Write("panel.layout", result.Code.ToString());
                if (result.Code is DisplayCode.WatchdogNotAlive or DisplayCode.PendingUnresolved)
                    _layouts.Reset();
                if (!result.Ok) return;
                var actual = _service.GetState();
                if (GFlipLayout.Read(actual) is { } p && p.X == target.X && p.Y == target.Y)
                    PanelSwitch.Remember(_layouts, actual, automatic: true);
            }
            finally
            {
                _settings.IsBusy = false;
                _settings.Refresh();
                RefreshTouchPlacement();
            }
        }
        catch (Exception ex) { UiLog.Write("panel.layout", ex.GetType().Name); }
    }

    private void RequestClose()
    {
        if (_pending != null) { _ = ResolveDisplayAsync(false); return; }
        CancelFanDialog();
        if (_power.IsApplying || _switchingMode || _working || _settings.IsBusy || _panelSwitching) { PresentController(); return; }
        if (_preferences.ReadConfirmOnClose()) { _afterCancel = _prompt == "exit" ? _afterCancel : _prompt; _prompt = "exit"; PresentController(); }
        else ExitExplicitly();
    }

    private async Task FinishDesktopAsync(bool requestedExit)
    {
        StopDesktop();
        if (_pending != null) await ResolveDisplayAsync(false);
        if (!requestedExit && MessageBox.Show(LocalizerHost.Current.Get("S.Shell.DesktopUnavailable"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            _ = Dispatcher.InvokeAsync(StartDesktop);
        else ExitExplicitly();
    }

    private async void ExitExplicitly()
    {
        if (_exiting) return;
        _exiting = true;
        var panelStopped = _gem.StopAsync();
        StopDesktop();
        while (_switchingMode || _overlayBusy || _settings.IsBusy || _panelSwitching || _power.IsApplying || _fan.BusyText.Length > 0) await Task.Delay(100);
        await ResolveDisplayAsync(false);
        _power.StopVerification();
        _campaigns.Cancel();
        _tray?.Dispose();
        _fan.Dispose();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _ui.Fan.ReleaseLeaseAsync(deadline.Token); }
        catch (Exception ex) { UiLog.Write("lease.release", ex.GetType().Name); }
        await panelStopped;
        Close();
    }
    private DesktopHost? _desktop;
    private DispatcherTimer? _desktopTimer;
    private bool _desktopReady;
    private DesktopHost.Navigation? _navigation;
    private string _desktopWatch = "watch-none";
    private DesktopHost? _touchWindow;
    private DisplayRect? _touchBounds;
    private string _touchWatch = "watch-none";
    private bool _touchBlocked;
    private bool _touchReady;
    private bool _touchTierLive;
    private bool _desktopBlocked;
    private long _desktopReadAt;
    private DesktopHost.ProfileUpdate? _profileReceipt;

    private bool _languageUnsaved;
    private readonly GpuRouting _gpuRouting = new(DesktopPreferences.Read("GpuSource"));

    private bool SelectGpuSource(string action)
    {
        if (!GpuRouting.Accepts(action)) return false;
        _gpuRouting.Choose(action[11..], choice => DesktopPreferences.Write("GpuSource", choice));
        SendDesktopState(null, EventArgs.Empty);
        return true;
    }

    private SensorSnapshot? RecentSnapshot =>
        Environment.TickCount64 - _hub.PublishAt <= Math.Clamp(_refreshIntervalMs, 1000, 5000) * 3 ? _hub.Last : null;

    private void SendDesktopState(object? sender, EventArgs args)
    {
        if (_desktop is null) return;
        var snapshot = RecentSnapshot;
        var gem = GemTarget;
        if (_gem.Active && !_gem.Matches(gem)) _ = _gem.StopAsync();
        string power = _power.CurrentPowerText;
        if (_pending != null && Environment.TickCount64 >= _deadline) _ = ResolveDisplayAsync(false);
        if (_fanChoice is { } pending && (!Connected || Environment.TickCount64 >= pending.Expires)) CancelFanDialog();
        if (Environment.TickCount64 - _desktopReadAt >= 1500 && Connected && !_power.IsApplying && !_switchingMode)
        {
            _desktopReadAt = Environment.TickCount64;
            bool modes = _desktopWatch is "watch-fan" or "watch-power" ||
                _touchWatch is "watch-fan" or "watch-power" || _page is "fan" or "power";
            if (modes || _touchTierLive || _gem.Active) _ = _power.RefreshAsync(PageToken);
            if (modes) _ = _fan.RefreshAsync(PageToken);
        }
        var now = DateTimeOffset.UtcNow;
        var graphics = _gpuRouting.Update(GpuRouting.Collect(snapshot, now, _refreshIntervalMs), Environment.TickCount64);
        bool ready = ControlReady && !_switchingMode;
        var powerModes = AvailableModes(ready && !_working);
        // An open clock may be following the confirmed power tier on any page.
        string tier = _power.DisplayTier;
        void Publish(DesktopHost host, string watch, bool blocked)
        {
            string message = ViewOnly ? T("FanConsent.MonitorOnly") : blocked ? LocalizerHost.Current.Get("S.Error.ControlUnavailable") :
                _power.IsApplying ? T("Power.Applying") :
                watch == "watch-fan" ? _fan.StatusText : LinkNotice is { Length: > 0 } note ? note : _power.StatusSlotText;
            var actions = new DesktopHost.Actions(
                ready && _fan.CanPickPreset, ready && !PowerLimited && _power.CanApplyFromDesktop,
                !ViewOnly && Connected && CanPark && !_switchingMode && !_power.IsApplying && _fan.CanReturn,
                _fan.ActivePreset, tier, message, ViewOnly, host == _touchWindow ? FanDialog(ModeSource.Touch) : null,
                powerModes, PowerLimited ? T("Power.Reduction") : "",
                EditablePower(ready && !_working));
            host.Publish(DesktopHost.Snapshot(snapshot, now, _refreshIntervalMs,
                DesktopPreferences.IsLight, _settings.MachineProfileSummary, ViewOnly ? message : _fan.ModeText, ViewOnly ? message : power, actions,
                _settings.SelectedProfileToken, _settings.DetectedProfileToken,
                DesktopHost.DeviceInfo.From(_settings.DetectedCpuToken, _settings.CanUsePanel, _profileReceipt, _settings.CanMapTouch)
                    with
                    {
                        panel_on = CanPark ? _settings.PanelQuickAction : null,
                        usb_panel = gem != null,
                        usb_status = gem == null ? "" : T(_gem.StatusKey(gem))
                    },
                host == _desktop ? _navigation : null, _settings.LanguageTag, _languageUnsaved, graphics,
                Connected, host == _desktop ? BuildConsole(ready) : null, _fan.Layout));
        }
        Publish(_desktop, _desktopWatch, _desktopBlocked);
        if (_touchWindow is { } touch)
        {
            if (_touchBounds is not null && (!_settings.CanUsePanel || DesktopPreferences.PanelOff)) CloseTouchWindow();
            else Publish(touch, _touchWatch, _touchBlocked);
        }
    }

    private DisplayRect? CurrentPanelBounds()
    {
        if (!_settings.CanUsePanel || DesktopPreferences.PanelOff || SessionEnvironment.IsRemoteSession()) return null;
        try { return DesktopHost.PanelBounds(_service.GetState(), allowed: true, remote: false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Services.Diagnostics.UiLog.Write("desktop.panel", ex.GetType().Name);
            return null;
        }
    }


    private void RequestTouchWindow()
    {
        if (!_desktopReady || !CanPark)
        {
            if (!CanPark) PresentController();
            return;
        }
        if (OpenTouchWindow()) return;
        TouchUnavailable();
    }

    private void TouchUnavailable()
    {
        UiLog.Write("touch-window", "renderer-unavailable");
        MessageBox.Show(LocalizerHost.Current.Get("S.Shell.TouchUnavailable"), Title,
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private bool UseCapsule => !_settings.CanUsePanel || DesktopPreferences.PreferCapsule;

    private bool OpenTouchWindow(bool floating = false)
    {
        if (_touchWindow is not null)
        {
            if (!_touchReady || _touchWindow.Present(_touchBounds, activate: !UseCapsule)) return true;
            CloseTouchWindow();
        }
        _touchBounds = floating || UseCapsule ? null : CurrentPanelBounds();
        _touchWindow = DesktopHost.TryStart(Dispatcher, OnTouchAction, compact: true,
            docked: _touchBounds is not null, capsule: UseCapsule);
        if (_touchWindow is null)
        {
            _touchBounds = null;
            return false;
        }
        SendDesktopState(null, EventArgs.Empty);
        return true;
    }

    private void CloseTouchWindow()
    {
        _placementVersion++;
        if (_fanChoice?.Source == ModeSource.Touch) CancelFanDialog();
        _touchWindow?.Dispose();
        _touchWindow = null;
        _touchBounds = null;
        _touchWatch = "watch-none";
        _touchReady = _touchBlocked = _touchTierLive = false;
    }

    private void RefreshTouchPlacement()
    {
        if (_touchWindow is not { } host || _touchBounds is null) return;
        _touchBounds = CurrentPanelBounds();
        if (_touchBounds is not { } target) { CloseTouchWindow(); return; }
        if (!_touchReady) return;
        _ = SettleTouchPlacementAsync(host, target, ++_placementVersion);
    }

    private int _placementVersion;

    private async Task SettleTouchPlacementAsync(DesktopHost host, DisplayRect bounds, int version)
    {
        // SetWindowPos is asynchronous. Verify the actual rectangle after handle creation
        // and the cross-monitor DPI transition before declaring the dock successful.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            host.Present(bounds, activate: false);
            await Task.Delay(350);
            if (version != _placementVersion || host != _touchWindow || bounds != _touchBounds) return;
            if (host.Covers(bounds)) return;
        }
        RecoverTouchWindow();
    }

    private void RecoverTouchWindow()
    {
        bool wasDocked = _touchBounds is not null;
        CloseTouchWindow();
        if (!_desktopReady || !CanPark || DesktopPreferences.PanelOff) return;
        // One retry in a normal Rust window. Never turn a failed dock into a WPF overview.
        if (!wasDocked || !OpenTouchWindow(floating: true)) TouchUnavailable();
    }

    private void OnTouchAction(string action)
    {
        if (_touchWindow is null) return;
        switch (action)
        {
            case "ready":
                _touchReady = true;
                RefreshTouchPlacement();
                return;
            case "exit":
                CloseTouchWindow();
                return;
            case "fallback":
                RecoverTouchWindow();
                return;
            case "desktop":
            case "compact": // Earlier renderers used this for the return action.
                PresentController();
                return;
            case "light":
            case "dark":
            case "system":
                OnDesktopAction(action);
                return;
        }
        if (!_touchReady || SelectGpuSource(action)) return;
        if (action.StartsWith("ui:", StringComparison.Ordinal))
        {
            _ = HandleToolAsync(action, touchReply: true);
            return;
        }
        if (DesktopHost.TierSubscription(action) is { } follow)
        {
            _touchTierLive = follow;
            if (follow) _desktopReadAt = 0;
            return;
        }
        if (DesktopHost.CanRequest(action))
        {
            if (action.StartsWith("watch-", StringComparison.Ordinal))
            {
                if (_fanChoice?.Source == ModeSource.Touch) CancelFanDialog();
                _touchWatch = action;
                if (action == "watch-power") _power.RequestRangeProbe();
                _desktopReadAt = 0;
                _touchBlocked = false;
            }
            else _ = RequestPresetAsync(action, _touchWatch, ModeSource.Touch);
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (DesktopHost.PanelCommand(action))
        {
            if (_settings.CanMapTouch) _ = SetPanelFromUiAsync(action == "panel-on", notify: true);
            return;
        }
        if (!DesktopHost.CanNavigate(action) || (action == "touch" && !_settings.CanMapTouch) ||
            (action == "panel" && !_settings.CanMapTouch)) return;
        // The clock stays on the built-in display. Restore the Rust desktop on the primary
        // display and send an idempotent, read-only page selection.
        if (!_desktopReady || !PresentController() || !CanPark) return;
        if (DesktopHost.TouchDestination(action) is { } destination)
        {
            _page = "";
            _navigation = new((_navigation?.sequence ?? 0) + 1, destination);
            SendDesktopState(null, EventArgs.Empty);
        }
    }

    private void StopDesktop()
    {
        CloseTouchWindow();
        if (_desktopTimer is not null)
        {
            _desktopTimer.Stop();
            _desktopTimer.Tick -= SendDesktopState;
            _desktopTimer.Tick -= CheckPanelLayout;
            _desktopTimer = null;
        }
        _desktop?.Dispose();
        _desktop = null;
        _profileReceipt = null;
        _desktopReady = false;
        _navigation = null;
        _desktopWatch = "watch-none";
        _desktopBlocked = false;
    }

    private void PublishLanguage()
    {
        _languageUnsaved = _preferences.ReadLanguage() != _settings.LanguageTag;
        SendDesktopState(null, EventArgs.Empty);
    }

    private void OnDesktopAction(string action)
    {
        if (RuntimeProtocol.Accepts(action)) { if (_desktopReady) _ = HandleToolAsync(action); return; }
        switch (action)
        {
            case "ready":
                _desktopReady = true;
                SendDesktopState(null, EventArgs.Empty);
                return;
            case "compact":
                RequestTouchWindow();
                return;
            case "desktop":
                PresentController();
                return;
            case "fallback":
            case "exit":
                _ = FinishDesktopAsync(action == "exit");
                return;
            case "light":
            case "dark":
            case "system":
                DesktopPreferences.Select(action switch { "light" => "Light", "dark" => "Dark", _ => "System" });
                SendDesktopState(null, EventArgs.Empty);
                return;
        }
        if (_desktopReady && _settings.CanUsePanel && action is ("compact-panel" or "compact-capsule"))
        {
            bool capsule = action == "compact-capsule";
            bool reopen = _touchWindow is not null && UseCapsule != capsule;
            DesktopPreferences.SelectCompactStyle(capsule);
            if (reopen)
            {
                CloseTouchWindow();
                RequestTouchWindow();
            }
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (_desktopReady && UseCapsule && DesktopHost.CapsulePolicy(action) is { } policy)
        {
            DesktopPreferences.SelectCapsule(policy);
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (_desktopReady && SelectGpuSource(action)) return;
        if (DesktopHost.RequestedLanguage(action) is { } language)
        {
            if (!_desktopReady) return;
            if (_settings.LanguageTag == language)
            {
                // Allow retrying a failed write without rebuilding all the views.
                _preferences.SaveLanguage(language);
                PublishLanguage();
            }
            else _settings.LanguageTag = language;
            return;
        }
        if (DesktopHost.IsProfileSelection(action))
        {
            string target = action[6..];
            string result = "busy";
            if (_desktopReady && CanPark && !(_fan.IsManual && MachineCatalog.ViewOnly(target)))
            {
                _settings.SelectMachineModelCommand.Execute(target);
                result = !_settings.ProfileSaveFailed && _settings.SelectedProfileToken == target ? "saved" : "failed";
            }
            _profileReceipt = new((_profileReceipt?.sequence ?? 0) + 1, target, result);
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (DesktopHost.CanRequest(action))
        {
            if (action.StartsWith("watch-", StringComparison.Ordinal))
            {
                _desktopWatch = action;
                _desktopReadAt = 0;
                _desktopBlocked = false;
            }
            else _ = RequestPresetAsync(action, _desktopWatch, ModeSource.Desktop);
            SendDesktopState(null, EventArgs.Empty);
            return;
        }
        if (DesktopHost.PanelCommand(action))
        {
            if (_settings.CanMapTouch) _ = SetPanelFromUiAsync(action == "panel-on", notify: true);
            return;
        }
        if (!DesktopHost.CanNavigate(action) || (action == "touch" && !_settings.CanMapTouch) ||
            (action == "panel" && !_settings.CanMapTouch)) return;
        if (!CanPark) return;
        if (action == "usb-panel")
        {
            if (GemTarget is not { } target) return;
            if (!_gem.Matches(target) || _gem.State == PanelState.Idle) _ = _gem.ScanAsync(target);
        }
        _page = action;
        _notice = "";
        if (action is "cpu" or "gpu" or "storage" && RecentSnapshot is { Readings.Count: > 0 } current)
            ApplyDetailSnapshot(UiReadResult<SensorSnapshot>.Ok(
                SnapshotHub.Current(current, DateTimeOffset.UtcNow, _refreshIntervalMs)));
        if (action == "power") _power.RequestRangeProbe();
        if (DesktopHost.SettingsTarget(action) is { } section)
        {
            _settings.SelectSectionCommand.Execute(section);
            _settings.Refresh();
        }
        _desktopReadAt = 0;
        SendDesktopState(null, EventArgs.Empty);
    }

    internal const int StartupReadinessRetryDelayMs = 15_000;

    /// <summary>启动静默重试的最大轮数。</summary>
    internal const int StartupReadinessRetryRounds = 40;

    private async Task RunFanAutoTakeoverAsync()
    {
        if (App.ReadOnly || ViewOnly) return;
        try
        {
            var initial = await _ui.ControlState.ReadAsync(PageToken);
            if (initial.Value is { } state && (state.ManualEntryBlocked || state.SafeMode || state.ControlState == ControlState.Locked))
            {
                await _fan.RefreshAsync(PageToken);
                return;
            }
            if (initial.Value is { ControlState: ControlState.Manual, CanResumeLease: true, Lease: null })
            {
                await _ui.Fan.TakeoverAsync(null, PageToken);
                await _fan.RefreshAsync(PageToken);
                return;
            }
            _fan.OnAutoTakeover(started: true);
            var pilot = new FanAutoTakeover(_ui.Fan, localizer: LocalizerHost.Current);
            var result = await RunWithReadinessRetryAsync(
                () => pilot.RunAsync(PageToken),
                milliseconds => Task.Delay(milliseconds, PageToken),
                PageToken).ConfigureAwait(true);
            _fan.OnAutoTakeover(started: false, failureReason: result.Succeeded ? null : result.Reason);

            if (result.Succeeded)
            {
                // 成功后立刻取一拍：让"手动 + 滑块"马上出现，不等下一个 1 s 节拍。
                _ = _fan.RefreshAsync(PageToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 关窗的正常路径。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _fan.OnAutoTakeover(started: false, failureReason: UiText.Sanitize(ex.Message));
        }
    }

    /// <summary>自动接管：就绪类失败（温度还没读上来）静默重试，硬失败立即返回。</summary>
    /// <param name="run">跑一轮编排。</param>
    /// <param name="delay">等待（毫秒 → Task）；用例注入假等待。</param>
    /// <param name="ct">取消。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么要静默重试</b>：服务刚起时 LHM 出数要几秒到几十秒，这段窗口里接管必然回
    /// <c>missing:temps</c>。用户什么都没做，界面却把"还没准备好"报成"失败"并留一条常驻红条
    /// （370 真机每次开机都有，用户 2026-11-13 报的第 5 条）。就绪类结论对用户不是结论，
    /// 等到真做不成（权限/能力/通道）或重试耗尽，才给红条。
    /// </para>
    /// <para>
    /// <b>为什么单独抽成方法</b>：循环 + 上限 + "只有就绪类才重试"这三件事都要能被用例钉住，
    /// 而 <see cref="RunFanAutoTakeoverAsync"/> 依赖真实窗口与计时器；这里只吃两个委托。
    /// </para>
    /// </remarks>
    internal static async Task<FanAutoTakeoverResult> RunWithReadinessRetryAsync(
        Func<Task<FanAutoTakeoverResult>> run,
        Func<int, Task> delay,
        CancellationToken ct)
    {
        var result = await run().ConfigureAwait(false);
        var rounds = 0;

        while (!result.Succeeded
               && FanAutoTakeover.IsReadinessReason(result.RawReason)
               && rounds < StartupReadinessRetryRounds)
        {
            ct.ThrowIfCancellationRequested();
            rounds++;
            await delay(StartupReadinessRetryDelayMs).ConfigureAwait(false);
            result = await run().ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>设置页改了界面语言：重建托盘菜单与 <c>SzTip</c>。</summary>
    private static readonly Lazy<string?> ProcessorName = new(ReadProcessorName);

    private static readonly Lazy<string?> ProductName = new(ReadProductName);

    private static string? ReadProductName()
    {
        try
        {
            using var bios = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            foreach (string key in new[] { "SystemProductName", "BaseBoardProduct", "SystemFamily" })
                if (bios?.GetValue(key) is string name && MachineCatalog.Devices.Detect(name + " " + ProcessorName.Value) != MachineCatalog.TokenAuto)
                    return FieldMachines.DisplayProduct(name, ProcessorName.Value);
        }
        catch (Exception ex) { UiLog.Write("device", ex.GetType().Name); }
        return null;
    }

    private string? DetectedMachineName()
    {
        // 2026-12-03：PROCESSOR_IDENTIFIER 只有 "AMD64 Family 25 Model 116 Stepping 1"，
        // 不含 8945HS 这类营销名 → MachineCatalog.DetectCpu 永远匹配不到，关于页显示"未识别"。
        // 优先取注册表 ProcessorNameString，回退到 Win32_Processor.Name（诊断报告 DiagnosticSnapshot 已在用同一来源）。
        var product = ProductName.Value;
        var cpu = ProcessorName.Value;
        var gpu = _gpu is null
            ? null
            : string.Join(' ', _gpu.Adapters.Select(adapter => adapter.Name));

        var combined = string.Join(' ', new[] { product, cpu, gpu }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return combined.Length == 0 ? null : combined;
    }

    /// <summary>读取启动时登记的 CPU 名称，缺失时才查 WMI。选择机型不依赖管理服务权限。</summary>
    private static string? ReadProcessorName()
    {
        try
        {
            using var cpu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (cpu?.GetValue("ProcessorNameString") is string text && !string.IsNullOrWhiteSpace(text))
                return text.Trim();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            UiLog.Write("device", ex.GetType().Name);
        }
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name FROM Win32_Processor");
            searcher.Options.Timeout = TimeSpan.FromSeconds(2);
            using var rows = searcher.Get();
            foreach (System.Management.ManagementObject item in rows)
            using (item)
            {
                var name = item["Name"] as string;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name.Trim();
                }
            }
        }
        catch (Exception ex) when (ex is System.Management.ManagementException
                                       or UnauthorizedAccessException
                                       or InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
        {
            // WMI 不可用（权限/服务未起）时回退环境变量，不阻断 UI。
        }

        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
    }
    private bool _panelSwitching;

    private async Task<bool> SetPanelFromUiAsync(bool on, bool notify)
    {
        bool success = false;
        if (_panelSwitching || _exiting) return false;
        bool acquired = false;
        _panelSwitching = true;
        try
        {
            if (!CanPark || _settings.IsBusy || !_settings.CanMapTouch) return false;
            acquired = true;
            _settings.IsBusy = true;
            var result = await PanelSwitch.ApplyAsync(_service, on, _settings.RelativeLayout, _preferences, _layouts);
            _checkLayoutAt = 0;
            if (!result.Ok)
            {
                UiLog.Write("panel", result.Code.ToString());
                return false;
            }
            if (result.Code == DisplayCode.TouchRebindFailed)
            {
                // Let the pipe acknowledge the committed display before showing a warning.
                _ = Dispatcher.InvokeAsync(() => MessageBox.Show(
                    LocalizerHost.Current.Get("S.Display.TouchRebindFailed"), Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning));
            }
            success = true;
            RefreshTouchPlacement();
            return true;
        }
        catch (Exception ex) { UiLog.Write("panel", ex.GetType().Name); return false; }
        finally
        {
            _panelSwitching = false;
            if (acquired) _settings.IsBusy = false;
            if (!_exiting)
            {
                _settings.Refresh();
                SendDesktopState(null, EventArgs.Empty);
                if (!success && notify) MessageBox.Show(PlatformText.Get("PanelFailed"), Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    internal async Task MoveWindowsAsync(Action<string> status)
    {
        string Label(string id) => PlatformText.Get(id);
        try
        {
            var state = _service.GetState();
            if (SessionEnvironment.IsRemoteSession() || !_settings.CanMoveWindows || _panelSwitching ||
                _overlayBusy || GFlipTouch.Target(state) is not { IsActive: true } panel)
            {
                status(Label("NoPanel"));
                return;
            }
            status(Label("Move") + " …");
            var progress = new Progress<string>(x => status(x));
            _settings.IsBusy = true;
            try
            {
                var result = await Task.Run(() => WindowMigration.Run(panel.Bounds, progress, _campaigns.Token));
                status(Label(result.Outcome) + "  " + result.Count);
            }
            finally { _settings.IsBusy = false; }
        }
        catch (Exception ex) { UiLog.Write("move", ex.GetType().Name); status(Label("Partial")); }
    }
    private DelegateCommand? PresetCommand(string action, string watch, bool allowReduction = false)
    {
        if (ViewOnly || !Connected || _power.IsApplying || !CanPark || App.ReadOnly || _panelSwitching || _settings.IsBusy) return null;
        if (action != "return-fan" && !ControlReady) return null;
        if (watch == "watch-power")
        {
            if (!_power.CanApplyFromDesktop || PowerLimited && !allowReduction) return null;
            if (action == "watts")
            {
                if (_power.RequestedWatts is not double w ||
                    PowerLimited && !(_power.Reduction?.MaxWatts is int cap && w <= cap)) return null;
            }
            else if (action != "undo" && !AvailableModes(true).Allows(action)) return null;
        }
        var command = (watch, action) switch
        {
            ("watch-fan", "fan-silent") => _fan.SilentCommand,
            ("watch-fan", "fan-balanced") => _fan.StandardCommand,
            ("watch-fan", "fan-performance") => _fan.StrongCommand,
            ("watch-fan", "return-fan") => _fan.ReturnCommand,
            ("watch-fan", "take") when WritableNow => _fan.TakeoverCommand,
            ("watch-fan", "unlock") when _fan.CanUnlockFan => _fan.TakeoverCommand,
            ("watch-power", "watts") => _power.ApplyCustomCommand,
            ("watch-power", "undo") when !PowerLimited => _power.UndoCommand,
            ("watch-power", "power-silent") => _power.ApplyQuietCommand,
            ("watch-power", "power-balanced") => _power.ApplyBalancedCommand,
            ("watch-power", "power-performance") => _power.ApplyPerformanceCommand,
            _ => null
        };
        return command?.CanExecute(null) == true ? command : null;
    }

    private async Task<bool> RefreshTrayAsync()
    {
        if (!Connected || !CanPark || _working || _switchingMode || _power.IsApplying || _fan.BusyText.Length > 0) return false;
        try
        {
            // Only sample on demand. A disconnected service must not block Show / Exit.
            await Task.WhenAll(_fan.ReadForTrayAsync(PageToken), _power.ReadForTrayAsync(PageToken))
                .WaitAsync(TimeSpan.FromMilliseconds(800), PageToken);
            return Connected && CanPark && !_working && !_switchingMode && !_exiting;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("tray.refresh", ex.GetType().Name);
            return false;
        }
    }

    private async Task<TrayAndHotkey.Modes> ReadTrayModesAsync()
    {
        if (ViewOnly) return new([], []);
        bool fresh = await RefreshTrayAsync();
        TrayAndHotkey.Mode Mode(string action, string label, bool active)
        {
            bool ready = fresh && (Watch(action) != "watch-fan" || _fan.TrayReady);
            return new(action, T(label), ready && PresetCommand(action, Watch(action)) != null, ready && active);
        }
        return new(
            [Mode("power-silent", "Power.Tier.Quiet", _power.PanelTier == "silent"),
             Mode("power-balanced", "Power.Tier.Balanced", _power.PanelTier == "balanced"),
             Mode("power-performance", "Power.Tier.Performance", _power.PanelTier == "performance")],
            [Mode("fan-silent", "Fan.Preset.Silent", _fan.IsSilentPresetActive),
             Mode("fan-balanced", "Fan.Preset.Standard", _fan.IsBalancedPresetActive),
             Mode("fan-performance", "Fan.Preset.Strong", _fan.IsPerformancePresetActive),
             Mode("return-fan", "Fan.OwnerFirmware", _fan.ReportedOwner == ControlState.Auto)]);
    }

    private static string Watch(string action) =>
        action.StartsWith("power-", StringComparison.Ordinal) ? "watch-power" : "watch-fan";

    private async Task ApplyTrayModeAsync(string action)
    {
        // Revalidate after the menu's nested event loop, even if the renderer is parked.
        string watch = Watch(action);
        if (!await RefreshTrayAsync() || (watch == "watch-fan" && !_fan.TrayReady))
        {
            _tray?.Warn(T("Error.ControlUnavailable"));
            return;
        }
        await RequestPresetAsync(action, watch, ModeSource.Tray);
        SendDesktopState(null, EventArgs.Empty);
    }
}

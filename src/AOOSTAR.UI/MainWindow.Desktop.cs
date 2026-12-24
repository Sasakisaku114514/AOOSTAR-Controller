using System.Windows;
using System.Windows.Threading;
using AOOSTAR.Application.Display;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI;

public partial class MainWindow
{
    internal bool EnableDesktop { get; set; }
    private DesktopHost? _desktop;
    private DispatcherTimer? _desktopTimer;
    private bool _desktopParked;
    private bool _desktopReady;
    private bool _resumeDesktop;
    private bool _endingDesktop;
    private DesktopHost.Navigation? _navigation;
    private string _desktopWatch = "watch-none";
    private DesktopHost? _touchWindow;
    private DisplayRect? _touchBounds;
    private string _touchWatch = "watch-none";
    private bool _touchBlocked;
    private bool _touchReady;
    private bool _touchTierLive;
    private bool _desktopBlocked;
    private long _desktopRequestedAt;
    private long _desktopReadAt;
    private DesktopHost.ProfileUpdate? _profileReceipt;

    private void StartDesktop()
    {
        if (!EnableDesktop || _uiCapture || IsSelfTest || _desktop is not null ||
            FanConsent.Visibility == Visibility.Visible || !IsLoaded) return;
        _desktop = DesktopHost.TryStart(Dispatcher, OnDesktopAction);
        if (_desktop is null)
        {
            _ = FinishDesktopAsync(false);
            return;
        }
        if (CanPark) ParkPanel();
        _desktopTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(800)
        };
        _desktopTimer.Tick += SendDesktopState;
        _desktopTimer.Start();
        SendDesktopState(null, EventArgs.Empty);
    }

    private bool _languageUnsaved;
    private readonly GpuRouting _gpuRouting = new(DesktopPreferences.Read("GpuSource"));

    private bool SelectGpuSource(string action)
    {
        if (!GpuRouting.Accepts(action)) return false;
        _gpuRouting.Choose(action[11..], choice => DesktopPreferences.Write("GpuSource", choice));
        SendDesktopState(null, EventArgs.Empty);
        return true;
    }

    private void SendDesktopState(object? sender, EventArgs args)
    {
        if (_desktop is null) return;
        var snapshot = Environment.TickCount64 - _hub.PublishAt <= Math.Clamp(_refreshIntervalMs, 1000, 5000) * 3
            ? _hub.Last : null;
        string power = _overview.StatusItems.FirstOrDefault(item => item.Order == 2)?.Value ?? "—";
        if (Environment.TickCount64 - _desktopReadAt >= 1500 && (_desktopParked || _touchReady))
        {
            _desktopReadAt = Environment.TickCount64;
            if ((_desktopWatch == "watch-power" || _touchWatch == "watch-power" || _touchTierLive) &&
                (_desktopParked || _currentPageKey != "power")) _ = _power.RefreshAsync(PageToken);
            if ((_desktopWatch == "watch-fan" || _touchWatch == "watch-fan") &&
                (_desktopParked || _currentPageKey != "fan")) _ = _fan.RefreshAsync(PageToken);
        }
        var now = DateTimeOffset.UtcNow;
        var graphics = _gpuRouting.Update(GpuRouting.Collect(snapshot, now, _refreshIntervalMs), Environment.TickCount64);
        bool writable = CanPark && !App.ReadOnly && !_fan.IsProtected &&
            DesktopHost.Fresh(snapshot, "cpu.temperature.package", now, _refreshIntervalMs);
        // An open clock may be following the confirmed power tier on any page.
        string tier = _power.PanelTier;
        void Publish(DesktopHost host, string watch, bool blocked)
        {
            string message = blocked ? LocalizerHost.Current.Get("S.Error.ControlUnavailable") :
                watch == "watch-fan" ? _fan.StatusText : _power.LastActionResultText;
            var actions = new DesktopHost.Actions(
                writable && _fan.CanPickPreset, writable && _power.CanApplyFromDesktop,
                CanPark && _fan.CanAdjust, _fan.ActivePreset, tier, message);
            host.Publish(DesktopHost.Snapshot(snapshot, now, _refreshIntervalMs,
                DesktopPreferences.IsLight, _settings.MachineProfileSummary, _fan.ModeText, power, actions,
                _settings.SelectedProfileToken, _settings.DetectedProfileToken,
                DesktopHost.DeviceInfo.From(_settings.DetectedCpuToken, _settings.CanUsePanel, _profileReceipt, _settings.CanMapTouch)
                    with { panel_on = CanPark ? _settings.PanelQuickAction : null },
                host == _desktop ? _navigation : null, _settings.LanguageTag, _languageUnsaved, graphics));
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
            if (!CanPark) ShowMainWindow();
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

    private bool OpenTouchWindow(bool floating = false)
    {
        if (_touchWindow is not null)
        {
            if (!_touchReady || _touchWindow.Present(_touchBounds)) return true;
            CloseTouchWindow();
        }
        _touchBounds = floating ? null : CurrentPanelBounds();
        _touchWindow = DesktopHost.TryStart(Dispatcher, OnTouchAction, compact: true, docked: _touchBounds is not null);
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
            host.Present(bounds, activate: attempt == 0);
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
                _touchWatch = action;
                _desktopReadAt = 0;
                _touchBlocked = false;
            }
            else _touchBlocked = !RequestPreset(action, _touchWatch);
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
        // The clock stays on GEM12. Restore the Rust desktop on the primary
        // display and send an idempotent, read-only page selection.
        if (!_desktopReady || !PresentController() || !CanPark) return;
        if (DesktopHost.TouchDestination(action) is { } destination)
        {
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
            _desktopTimer = null;
        }
        _desktop?.Dispose();
        _desktop = null;
        _profileReceipt = null;
        _desktopReady = false;
        _navigation = null;
        _desktopWatch = "watch-none";
        _desktopBlocked = false;
        _desktopParked = false;
    }

    private bool CanPark => !_settings.IsTopologyCommitPending && !_overlayBusy &&
        Rollback.Visibility != Visibility.Visible && ExitConfirm.Visibility != Visibility.Visible &&
        FanConsent.Visibility != Visibility.Visible;

    private void ParkPanel()
    {
        _desktopParked = true;
        Hide();
        if (PageView.Content is not null)
        {
            PageView.Content = null;
            DetailTitle.Text = string.Empty;
            _currentPageKey = "desktop";
            ResetPageToken();
            _ = RefreshOverviewAsync();
        }
    }

    private async Task FinishDesktopAsync(bool requestedExit)
    {
        if (_endingDesktop) return;
        _endingDesktop = true;
        StopDesktop();
        // Never replace a pending display confirmation, including on renderer failure.
        while (IsLoaded && !_exitConfirmed && !CanPark) await Task.Delay(200);
        if (!IsLoaded || _exitConfirmed) return;
        _endingDesktop = false;
        if (requestedExit)
        {
            _resumeDesktop = true;
            if (ShouldConfirmExit(_preferences.ReadConfirmOnClose(), _exitConfirmed))
                ShowMainWindow();
            Close();
            return;
        }
        if (MessageBox.Show(LocalizerHost.Current.Get("S.Shell.DesktopUnavailable"), Title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            _ = Dispatcher.InvokeAsync(StartDesktop);
        else
            ExitExplicitly();
    }

    private void PublishLanguage()
    {
        _languageUnsaved = _preferences.ReadLanguage() != _settings.LanguageTag;
        SendDesktopState(null, EventArgs.Empty);
    }

    private void OnDesktopAction(string action)
    {
        switch (action)
        {
            case "ready":
                _desktopReady = true;
                if (CanPark) ParkPanel();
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
            if (_desktopReady && CanPark)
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
            else _desktopBlocked = !RequestPreset(action, _desktopWatch);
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
        OpenControlPage(action);
    }

    private void OpenControlPage(string action)
    {
        _desktopParked = false;
        if (!CanPark)
        {
            ShowMainWindow();
            return;
        }
        _shell.SwitchToWindowed(onDesktop: true);
        _chromeHidden = false;
        HideFloatingWidget();
        var section = DesktopHost.SettingsTarget(action);
        var detail = section is null ? action : "settings";
        if (!_pages.ContainsKey(detail)) return;
        if (section is not null) _settings.SelectSectionCommand.Execute(section);
        ShowPage(detail);
        ShowMainWindow();
        ApplyScale();
        if (section is not null)
        {
            if (action == "account") OpenAccount();
            if (action == "touch" && _pages["settings"] is Views.Pages.SettingsPage page)
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (_currentPageKey == "settings" && _settings.IsDisplaySection && _settings.CanMapTouch)
                        page.TouchCard.BringIntoView();
                }, DispatcherPriority.Loaded);
        }
    }

    private bool RequestPreset(string action, string watch)
    {
        if (!CanPark || !_desktopReady || App.ReadOnly || _fan.IsProtected) return false;
        if (action != "return-fan" &&
            (!DesktopHost.Fresh(_hub.Last, "cpu.temperature.package", DateTimeOffset.UtcNow, _refreshIntervalMs)
            || Environment.TickCount64 - _desktopRequestedAt < 1200)) return false;
        if (watch == "watch-power" && !_power.CanApplyFromDesktop) return false;
        var command = (watch, action) switch
        {
            ("watch-fan", "fan-silent") => _fan.SilentCommand,
            ("watch-fan", "fan-balanced") => _fan.StandardCommand,
            ("watch-fan", "fan-performance") => _fan.StrongCommand,
            ("watch-fan", "return-fan") => _fan.ReturnCommand,
            ("watch-power", "power-silent") => _power.ApplyQuietCommand,
            ("watch-power", "power-balanced") => _power.ApplyBalancedCommand,
            ("watch-power", "power-performance") => _power.ApplyPerformanceCommand,
            _ => null
        };
        if (command is null || !command.CanExecute(null)) return false;
        _desktopRequestedAt = Environment.TickCount64;
        command.Execute(null);
        return true;
    }
}

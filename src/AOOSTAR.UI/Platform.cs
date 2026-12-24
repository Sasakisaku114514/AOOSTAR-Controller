using System.Windows;
using System.Windows.Controls;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Display;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Views;
using AOOSTAR.UI.Views.Pages;

namespace AOOSTAR.UI;

public partial class MainWindow
{
    private readonly CancellationTokenSource _campaigns = new();
    private AccountWindow? _account;
    private Window? _offer;

    internal void OpenAccount()
    {
        if (_account != null) { _account.Activate(); return; }
        _account = new AccountWindow { Owner = this };
        _account.Closed += (_, _) => _account = null;
        _account.Show();
    }

    private async Task CampaignLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(3000, token);
            while (!token.IsCancellationRequested)
            {
                var device = _settings.DeviceToken;
                foreach (bool promo in new[] { false, true })
                {
                    try
                    {
                        var items = await CloudClient.Current.Fetch(promo, device, token) ?? [];
                        if (token.IsCancellationRequested || device != _settings.DeviceToken) break;
                        if (!promo)
                        {
                            if (_pages["settings"] is SettingsPage page) page.ShowAd(items.FirstOrDefault()?.Text ?? "");
                            continue;
                        }
                        if (_offer != null || !IsActive || _overlayBusy || _settings.IsTopologyCommitPending) continue;
                        var now = DateTimeOffset.UtcNow;
                        foreach (var item in items)
                        {
                            var key = "Promo_" + item.Id;
                            if (!CloudClient.CanShow(item, DesktopPreferences.Read(key), now)) continue;
                            if (DesktopPreferences.Write(key, now.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)))
                                ShowPromotion(item);
                            break;
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested) { UiLog.Write("campaign", ex.GetType().Name); }
                }
                await Task.Delay(TimeSpan.FromMinutes(30), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { UiLog.Write("campaign", ex.GetType().Name); }
    }

    private void ShowPromotion(Campaign item)
    {
        var text = new TextBlock { Text = item.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20), FontSize = 20 };
        text.SetResourceReference(ForegroundProperty, "Brush.TextPrimary");
        var close = new Button { Content = LocalizerHost.Current.Get("S.Action.Close"), Margin = new Thickness(14),
            FontSize = 18, MinHeight = 46, MinWidth = 100, Padding = new Thickness(12) };
        var body = new DockPanel();
        DockPanel.SetDock(close, Dock.Bottom);
        body.Children.Add(close);
        body.Children.Add(new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var window = new Window { Owner = this, Width = 420, Height = 310, ShowActivated = false, ShowInTaskbar = false,
            Title = WindowTitle, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body };
        window.SetResourceReference(BackgroundProperty, "Brush.Panel");
        close.Click += (_, _) => window.Close();
        window.Closed += (_, _) => _offer = null;
        _offer = window;
        window.Show();
    }

    private bool _panelSwitching;

    private async Task<bool> SetPanelFromUiAsync(bool on, bool notify)
    {
        bool success = false;
        if (_panelSwitching || !IsLoaded) return false;
        bool acquired = false;
        _panelSwitching = true;
        try
        {
            if (!CanPark || _settings.IsBusy || !_settings.CanMapTouch || _uiCapture || IsSelfTest) return false;
            acquired = true;
            _settings.IsBusy = true;
            var result = await PanelSwitch.ApplyAsync(_service, on, _settings.RelativeLayout, _preferences);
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
            if (IsLoaded)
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
}

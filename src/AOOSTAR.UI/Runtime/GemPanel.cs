using System.IO;
using Microsoft.Win32;
using AOOSTAR.Adapters.UsbPanel;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services;

namespace AOOSTAR.UI;

internal sealed partial class MainWindow
{
    private readonly GemPanelLink _gem = new(WindowsPanelAdapter.ListPorts,
        (profile, port) => new WindowsPanelAdapter(profile, port));
    private GemTheme _gemTheme = DesktopPreferences.Read("GemPanelTheme") switch
    {
        "Summer" => GemTheme.Summer,
        "Autumn" => GemTheme.Autumn,
        "Winter" => GemTheme.Winter,
        "Gaming" => GemTheme.Gaming,
        _ => GemTheme.Spring
    };

    private UsbPanelProfile? GemTarget => GemPanelLink.Resolve(ProductName.Value, _settings.SelectedProfileToken, _settings.CanUsePanel);

    private static readonly PanelGifStore GifStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AOOSTARController", "media"));
    private bool _hasGif = GifStore.Exists;
    private bool _useGif = GifStore.Exists && DesktopPreferences.Read("GemPanelGif") == "1";
    private GemGif? _gif;
    private bool _gifPaused;
    private GifScale _gifScale = DesktopPreferences.Read("GemGifScale") switch
    {
        "Fill" => GifScale.Fill,
        "Original" => GifScale.Original,
        _ => GifScale.Fit
    };
    private string _gifError = "";

    private void SelectGif(bool enabled)
    {
        _useGif = enabled;
        _gifPaused = false;
        _gif?.Rewind();
        DesktopPreferences.Write("GemPanelGif", enabled ? "1" : "0");
        _gem.Wake();
    }

    private async Task<bool> LoadGifAsync(string? path = null)
    {
        try
        {
            var decoded = await Task.Run(() => GifStore.Load(path));
            if (_exiting) return false;
            _gif = decoded;
            _hasGif = true;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("usb.panel", "gif=" + ex.GetType().Name);
            _gifError = ex is GifSizeException ? "Usb.TooLarge" : "Usb.Invalid";
            if (path is null)
            {
                _hasGif = GifStore.Exists;
                SelectGif(false);
            }
            return false;
        }
    }

    private async Task GemActionAsync(string op, int index)
    {
        _gifError = "";
        if (op == "stop") { _ = _gem.StopAsync(); return; }
        if (GemTarget is not { } target || _exiting) return;
        if (op is "screen-on" or "screen-off") { _gem.SetEnabled(op == "screen-on"); return; }
        if (op == "gif-import")
        {
            var dialog = new OpenFileDialog
            {
                Title = T("Usb.Import"), Filter = "GIF (*.gif)|*.gif",
                CheckFileExists = true, Multiselect = false, AddToRecent = false
            };
            if (dialog.ShowDialog() == true && await LoadGifAsync(dialog.FileName)) SelectGif(true);
            return;
        }
        if (op == "gif-remove" && _hasGif)
        {
            try { GifStore.Remove(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _gifError = "Usb.RemoveFailed";
                return;
            }
            _gif = null;
            _hasGif = false;
            SelectGif(false);
            return;
        }
        if (op == "gif-use" && _hasGif)
        {
            if (_useGif && _gem.Active && _gif is { Count: > 1 })
            {
                _gifPaused = !_gifPaused;
                _gem.Wake();
            }
            else if (_gif != null || await LoadGifAsync()) SelectGif(true);
            return;
        }
        foreach (var scale in Enum.GetValues<GifScale>())
        {
            if (op != "size-" + scale || !_useGif) continue;
            _gifScale = scale;
            DesktopPreferences.Write("GemGifScale", scale.ToString());
            _gem.Wake();
            return;
        }
        if (op == "scan") { _ = _gem.ScanAsync(target); return; }
        if (op == "port" && _gem.Matches(target)) { _gem.Select(index); return; }
        if (op.StartsWith("theme-", StringComparison.Ordinal))
        {
            foreach (var theme in Enum.GetValues<GemTheme>())
            {
                if (op != "theme-" + theme) continue;
                _gemTheme = theme;
                SelectGif(false);
                DesktopPreferences.Write("GemPanelTheme", theme.ToString());
                return;
            }
        }
        if (op != "connect" || App.ReadOnly || !_gem.CanConnect || !_gem.Matches(target)) return;
        if (_useGif && _gif == null && !await LoadGifAsync()) return;
        if (_exiting || GemTarget != target || !_gem.CanConnect) return;
        _gifPaused = false;
        _gif?.Rewind();
        var image = new GemPanelImage();
        _gem.Start(target, () =>
        {
            if (_useGif && _gif != null)
            {
                var pixels = _gif.Next(_gifScale, out var delay, _gifPaused);
                return new GemPresentation(pixels, delay, true);
            }
            var now = DateTimeOffset.UtcNow;
            var snapshot = Connected && Environment.TickCount64 - _hub.PublishAt <= Math.Clamp(_refreshIntervalMs, 1000, 5000) * 3
                ? _hub.Last : null;
            var graphics = _gpuRouting.Update(GpuRouting.Collect(snapshot, now, _refreshIntervalMs), Environment.TickCount64);
            return new GemPresentation(image.Render(target.DisplayName, _gemTheme, GemSample.Capture(snapshot, now, _refreshIntervalMs,
                _fan.Layout, graphics, Connected ? _power.DisplayTier : "")));
        });
    }
}

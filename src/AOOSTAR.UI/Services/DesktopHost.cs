using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Threading;
using AOOSTAR.Application.Display;
using AOOSTAR.Infrastructure.Ipc;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.ViewModels;

namespace AOOSTAR.UI.Services;

/// <summary>Supervises one Rust desktop or touch window. Hardware authority stays with AgentIpcClient.</summary>
internal sealed class DesktopHost : IDisposable
{
    internal const string FileName = "AOOSTARController.Desktop.exe";
    private readonly Process _process;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _route;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<string> _outgoing = Channel.CreateBounded<string>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private bool _disposed;

    private DesktopHost(Process process, Dispatcher dispatcher, Action<string> route)
    {
        _process = process;
        _dispatcher = dispatcher;
        _route = route;
        _ = WriteFramesAsync(_stop.Token);
        _ = ReadActionsAsync(_stop.Token);
    }

    // Enumerated UI commands only. Never accept paths, service opcodes or arbitrary values.
    internal static bool CanNavigate(string action) => CapsulePolicy(action) is not null || action is
        "usb-panel" or "compact-panel" or "compact-capsule" or "compact" or "desktop" or "cpu" or "gpu" or "storage" or "fan" or "power" or "light" or "dark" or "system" ||
        SettingsTarget(action) is not null;

    internal static string? CapsulePolicy(string action) => action switch
    {
        "capsule-hide" => "hide",
        "capsule-edge" => "edge",
        "capsule-top" => "top",
        _ => null
    };

    internal sealed record Navigation(long sequence, string destination);

    internal static string? TouchDestination(string action) => action switch
    {
        "cpu" or "gpu" => "monitor",
        "storage" => "storage",
        "touch" or "display" => "display",
        "settings" => "settings",
        _ => null
    };

    internal static string? SettingsTarget(string action) => action switch
    {
        "display" or "touch" => "Display",
        "panel" or "hardware" => "Hardware",
        "language" => "Language",
        "account" or "settings" => "Software",
        _ => null
    };

    internal static bool PanelCommand(string action) => action is "panel-on" or "panel-off";

    internal static bool? TierSubscription(string action) => action switch
    {
        "tier-live" => true,
        "tier-stop" => false,
        _ => null
    };

    internal static bool CanRequest(string action) => action is
        "watch-power" or "watch-fan" or "watch-none" or "return-fan" or
        "fan-silent" or "fan-balanced" or "fan-performance" or
        "power-silent" or "power-balanced" or "power-performance";

    internal static string? RequestedLanguage(string action) =>
        action.StartsWith("locale:", StringComparison.Ordinal) &&
        LocalizationLanguage.Supported.Contains(action[7..], StringComparer.Ordinal) ? action[7..] : null;

    internal static bool IsProfileSelection(string action) =>
        action.StartsWith("model:", StringComparison.Ordinal) &&
        Domain.MachineCatalog.AllMachineTokens.Contains(action[6..], StringComparer.Ordinal);

    internal sealed record ProfileUpdate(long sequence, string target, string result);

    internal sealed record DeviceInfo(string processor, string[] candidates, bool panel, ProfileUpdate? receipt, bool touch = false)
    {
        public bool? panel_on { get; init; }
        public bool usb_panel { get; init; }
        public string usb_status { get; init; } = "";
        internal static DeviceInfo From(string cpu, bool supportsPanel, ProfileUpdate? last, bool touch = false)
        {
            if (!Domain.MachineCatalog.TryGetCpu(Domain.MachineModel.Auto, cpu, out var match) ||
                match.Token == Domain.MachineCatalog.TokenOther)
                return new("", [], supportsPanel, last, supportsPanel && touch);
            return new(match.DisplayName,
                Domain.MachineCatalog.All.Where(m => m.Cpus.Any(c => c.Token == match.Token))
                    .Select(m => m.Token).ToArray(), supportsPanel, last, supportsPanel && touch);
        }
    }

    private static readonly object[] Profiles = Domain.MachineCatalog.ForPicker(null).Select(item => (object)new
    {
        id = item.Token, name = item.DisplayName, view_only = item.ViewOnly, monitor_cpus = item.MonitorOnlyCpus,
        search = item.SearchText, cpus = item.CpuList, hardware = item.HardwareList,
        family = item.Token.StartsWith("gem", StringComparison.Ordinal) ? "gem" : Domain.MachineCatalog.Devices.BranchFor(item.Token)?.Id
    }).ToArray();

    internal static bool Valid(AOOSTAR.Application.Protocol.ReadingDto reading, DateTimeOffset now, int interval) =>
        reading.State == Domain.CapabilityState.Supported && reading.Code == Domain.ErrorCode.Ok &&
        reading.Value is double n && double.IsFinite(n) && (now - reading.Ts).TotalMilliseconds >= -1000 &&
        (now - reading.Ts).TotalMilliseconds <= Math.Clamp(interval, 1000, 5000) * 3;

    internal static bool Fresh(SensorSnapshot? source, string key, DateTimeOffset now, int interval) =>
        source is not null && source.Readings.Any(r => r.Id == key && Valid(r, now, interval));

    internal sealed record FanDialog(string question, string title, string body, string yes, string no);
    internal sealed record Actions(bool fan, bool power, bool release, string preset, string tier, string message,
        bool monitor_only = false, FanDialog? fan_dialog = null, PowerModes? power_modes = null,
        string power_hint = "", CustomPowerRange? custom_power = null);

    // Label the local civil date too, so a delayed frame at midnight cannot
    // attach yesterday's lunar date to the new day on the panel.
    internal sealed record LunarDate(int date, int cycle, int month, int day, bool leap);
    internal static LunarDate? Lunar(DateTime local, string language)
    {
        if (language is not ("zh-Hans" or "zh-Hant")) return null;
        var calendar = new System.Globalization.ChineseLunisolarCalendar();
        if (local < calendar.MinSupportedDateTime || local > calendar.MaxSupportedDateTime) return null;
        int month = calendar.GetMonth(local);
        int leap = calendar.GetLeapMonth(calendar.GetYear(local));
        return new(local.Year * 10000 + local.Month * 100 + local.Day, calendar.GetSexagenaryYear(local),
            leap > 0 && month >= leap ? month - 1 : month, calendar.GetDayOfMonth(local), month == leap);
    }

    internal static string Snapshot(SensorSnapshot? source, DateTimeOffset now, int interval, bool light,
        string model, string fan, string power, Actions? actions = null, string selected = "auto", string detected = "auto",
        DeviceInfo? device = null, Navigation? navigation = null,
        string language = "zh-Hans", bool languageUnsaved = false, GpuRouting.Selection? graphics = null, bool? connected = null, object? console = null,
        Domain.FanLayout fanLayout = Domain.FanLayout.Numbered)
    {
        graphics ??= new GpuRouting().Update(GpuRouting.Collect(source, now, interval), 0);
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        if (source is not null)
        {
            // LHM keys readings by adapter identity. Only forward one unambiguous
            // integrated adapter under the stable Rust field names.
            var adapters = source.AdapterList;
            string? gpu = adapters.Count == 0 ? "igpu" : null;
            if (adapters.Count > 0)
            {
                var keys = ViewModels.GpuViewModel.ResolveKeys(source, adapters);
                var candidates = Enumerable.Range(0, adapters.Count)
                    .Where(i => !adapters[i].IsVirtual && adapters[i].IsIntegrated).ToArray();
                if (candidates.Length == 1 && keys[candidates[0]] is { Length: > 0 } key &&
                    keys.Count(k => k == key) == 1)
                    gpu = key;
            }
            string? prefix = gpu is null ? null : $"gpu.{gpu}.";
            foreach (var r in source.Readings)
            {
                if (!Valid(r, now, interval) || r.Value is not double n) continue;
                if (r.Id is "cpu.temperature.package" or "cpu.power.package")
                    values[r.Id] = n;
                else if (prefix != null && r.Id.StartsWith(prefix, StringComparison.Ordinal) &&
                    r.Id[prefix.Length..] is "load" or "temperature" or "memory.used" or "power" or "memory.total")
                    values["gpu.igpu." + r.Id[prefix.Length..]] = n;
            }
            var fans = ViewModels.FanReadings.ResolveChannels(source, fanLayout, id => Fresh(source, id, now, interval));
            if (fans.Primary is double first) values["fan.rpm.2"] = first;
            if (fans.Secondary is double second) values["fan.rpm.3"] = second;
        }
        return JsonSerializer.Serialize(new { v = 1, interval, fan_layout = fanLayout.ToString(), graphics, connected, console, online = values.Count > 0 || graphics.cards.Any(c => c.load.HasValue), values, light, model, fan, power, actions,
            profiles = Profiles, selected, detected, device, navigation, cloud = CloudClient.Current.Enabled, theme = DesktopPreferences.Mode,
            language, lunar = Lunar(now.LocalDateTime, language), language_unsaved = languageUnsaved, theme_unsaved = !DesktopPreferences.ThemeSaved,
            prefer_capsule = DesktopPreferences.PreferCapsule, style_unsaved = !DesktopPreferences.StyleSaved,
            capsule_fullscreen = DesktopPreferences.CapsuleFullscreen, capsule_unsaved = !DesktopPreferences.CapsuleSaved });
    }

    // Physical coordinates are only applied to a verified active built-in display.
    // An external 1080p monitor, a cloned desktop or a remote session must stay windowed.
    internal static DisplayRect? PanelBounds(DisplayState state, bool allowed, bool remote)
    {
        if (!allowed || remote || state.Topology is not (Domain.TopologyKind.Extended or Domain.TopologyKind.InternalOnly))
            return null;
        var matches = state.ActiveTargets.Where(t => t.IsActive && (t.IsInternal ||
            GFlipTouch.IsPanelName(t.FriendlyName) ||
            string.Equals(t.FriendlyName?.Trim(), "G-FLIP", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.FriendlyName?.Trim(), "GFLIP", StringComparison.OrdinalIgnoreCase))).ToList();
        if (matches.Count != 1 || matches[0].Bounds is not { Width: 1920, Height: 1080 } bounds) return null;
        return state.ActiveTargets.Count(t => t.Bounds == bounds) == 1 ? bounds : null;
    }

    internal bool Covers(DisplayRect rect)
    {
        try
        {
            _process.Refresh();
            var handle = _process.MainWindowHandle;
            return handle != IntPtr.Zero && NativeUi.GetWindowRect(handle, out var actual)
                && actual.Left == rect.Left && actual.Top == rect.Top
                && actual.Right == rect.Right && actual.Bottom == rect.Bottom;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            UiLog.Write("touch-position", ex.GetType().Name);
            return false;
        }
    }

    internal bool Present(DisplayRect? target, bool activate = true)
    {
        try
        {
            _process.Refresh();
            var handle = _process.MainWindowHandle;
            if (handle == IntPtr.Zero) return false;
            // Cross-process placement must not block the UI on the renderer's message loop.
            const uint asyncPosition = 0x4000, noActivate = 0x0010, noZOrder = 0x0004;
            bool moved = target is not { } r || NativeUi.SetWindowPos(handle, IntPtr.Zero,
                r.Left, r.Top, r.Width, r.Height, NativeUi.SwpShowWindow | asyncPosition |
                (activate ? 0u : noActivate | noZOrder));
            if (activate)
            {
                if (NativeUi.IsIconic(handle)) _ = NativeUi.ShowWindowAsync(handle, 9); // SW_RESTORE
                _ = NativeUi.SetForegroundWindow(handle);
            }
            return moved;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            UiLog.Write("touch-window", ex.GetType().Name);
            return false;
        }
    }

    internal static string RendererArguments(bool compact, bool docked, bool capsule) =>
        !compact ? "--hosted" :
        docked ? "--hosted --compact --docked" :
        capsule ? "--hosted --compact --capsule" : "--hosted --compact";

    internal static DesktopHost? TryStart(Dispatcher dispatcher, Action<string> route, bool compact = false,
        bool docked = false, bool capsule = false)
    {
        try
        {
            var current = Environment.ProcessPath;
            if (current is null) return null;
            string folder = Path.GetDirectoryName(current)!;
            string exe = Path.Combine(folder, FileName);
            if (!File.Exists(exe)) return null;
            using var image = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!Trusted(current, exe, image))
            {
                UiLog.Write("desktop", "Rust desktop integrity check failed");
                return null;
            }
            var child = Process.Start(new ProcessStartInfo(exe, RendererArguments(compact, docked, capsule))
            {
                UseShellExecute = false, WorkingDirectory = folder, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
            });
            return child is null ? null : new DesktopHost(child, dispatcher, route);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            UiLog.Write("desktop", ex.GetType().Name);
            return null;
        }
    }

    internal static bool Trusted(string host, string exe, FileStream file)
    {
        // The release signing step changes the file hash after publish. Verify both signed images in that case.
        var expected = typeof(DesktopHost).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(v => v.Key == "RustDesktopSHA256")?.Value;
        if (expected is { Length: 64 } &&
            string.Equals(expected, Convert.ToHexString(SHA256.HashData(file)), StringComparison.OrdinalIgnoreCase)) return true;
        file.Position = 0;
        var verifier = new WinVerifyTrustVerifier();
        var owner = verifier.Verify(host, null);
        if (!owner.Verified || string.IsNullOrEmpty(owner.SignerThumbprint)) return false;
        var shell = verifier.Verify(exe, file.SafeFileHandle);
        return shell.Verified && string.Equals(owner.SignerThumbprint, shell.SignerThumbprint, StringComparison.OrdinalIgnoreCase);
    }

    internal void Publish(string frame) => _outgoing.Writer.TryWrite(frame);

    private async Task WriteFramesAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _outgoing.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _process.StandardInput.WriteLineAsync(frame.AsMemory(), ct).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            if (!ct.IsCancellationRequested) UiLog.Write("desktop", ex.GetType().Name);
        }
    }

    private async Task ReadActionsAsync(CancellationToken ct)
    {
        string result = "fallback";
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(12));
            if (await _process.StandardOutput.ReadLineAsync(startup.Token).ConfigureAwait(false) != "ready") return;
            await _dispatcher.InvokeAsync(() => { if (!_disposed) _route("ready"); });
            while (await _process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } action)
            {
                if (action == "exit") { result = "exit"; break; }
                if (RuntimeProtocol.Accepts(action) || CanNavigate(action) || CanRequest(action) || GpuRouting.Accepts(action) || RequestedLanguage(action) is not null || IsProfileSelection(action) || PanelCommand(action) || TierSubscription(action) is not null)
                    await _dispatcher.InvokeAsync(() => { if (!_disposed) _route(action); });
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested) UiLog.Write("desktop", ex.GetType().Name);
        }
        finally
        {
            if (!ct.IsCancellationRequested && !_dispatcher.HasShutdownStarted)
                _ = _dispatcher.InvokeAsync(() => { if (!_disposed) _route(result); });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _outgoing.Writer.TryComplete();
        _stop.Cancel();
        _ = CloseChildAsync(_process);
    }

    private static async Task CloseChildAsync(Process process)
    {
        try
        {
            process.StandardInput.BaseStream.Close();
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { UiLog.Write("desktop", ex.GetType().Name); }
        finally { process.Dispose(); }
    }
}

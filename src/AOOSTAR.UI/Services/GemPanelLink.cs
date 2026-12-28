using System.IO;
using AOOSTAR.Adapters.UsbPanel;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

internal enum PanelState
{
    Idle, Scanning, Missing, Choose, Ready, Opening, Sending, Live, SwitchingOff, Off, SwitchingOn, Stopping, Occupied, Rejected, Failed
}

internal readonly record struct GemPresentation(ReadOnlyMemory<byte> Pixels, int DurationMs = 1000, bool IsGif = false);

// Owned by the UI dispatcher. The adapter performs discovery and serial I/O off the dispatcher.
internal sealed class GemPanelLink(Func<IReadOnlyList<string>> scan,
    Func<UsbPanelProfile, string, IUsbPanelAdapter> adapter)
{
    private CancellationTokenSource? _stop;
    private Task _worker = Task.CompletedTask;
    private readonly SemaphoreSlim _wake = new(0, 1);
    internal bool CanSwitch => State is PanelState.Live or PanelState.Sending or PanelState.Off;
    internal bool Enabled { get; private set; }

    internal void Wake()
    {
        if (Active && _wake.CurrentCount == 0) _wake.Release();
    }

    internal void SetEnabled(bool enabled)
    {
        if (!CanSwitch || Enabled == enabled) return;
        Enabled = enabled;
        State = enabled ? PanelState.SwitchingOn : PanelState.SwitchingOff;
        Wake();
    }

    private UsbPanelProfile? _scannedFor;
    internal IReadOnlyList<string> Ports { get; private set; } = [];
    internal string? Port { get; private set; }
    internal PanelState State { get; private set; }
    internal bool Active => _stop != null;
    internal bool CanScan => !Active && State != PanelState.Scanning;
    internal bool CanConnect => State == PanelState.Ready && Port != null && !Active;
    internal bool Matches(UsbPanelProfile? target) => _scannedFor == target;

    internal string StatusKey(UsbPanelProfile? target)
    {
        if (target == null) return "Usb.Missing";
        if (!Matches(target)) return "Usb.Idle";
        return State switch
        {
            PanelState.Scanning => "Usb.Scanning",
            PanelState.Missing => "Usb.Missing",
            PanelState.Choose => "Usb.Choose",
            PanelState.Opening or PanelState.Sending => "Usb.Opening",
            PanelState.Live or PanelState.SwitchingOff or PanelState.Off or PanelState.SwitchingOn => "Usb.Live",
            PanelState.Stopping => "Usb.Stopping",
            PanelState.Occupied => "Usb.Occupied",
            PanelState.Rejected or PanelState.Failed => "Usb.Failed",
            _ => "Usb.Idle"
        };
    }

    internal bool ShowPanelChoices(UsbPanelProfile? target) =>
        Matches(target) && !Active && Ports.Count > 1;

    internal static UsbPanelProfile? Resolve(string? product, string token, bool touchPanel)
    {
        if (touchPanel) return null;
        var detected = UsbPanelCatalog.ForProduct(product);
        if (detected != null) return CanDrive(detected) ? detected : null;
        if (!string.IsNullOrWhiteSpace(product) && MachineCatalog.Devices.Detect(product) is not
            ("gem12" or "gem12plus" or "gem12max" or "auto")) return null;
        return token is "gem12promax" or "gem12pluspro" ? UsbPanelCatalog.ForProduct(token) : null;
    }

    // The legacy screen utility explicitly excludes the original GEM12 Pro.
    private static bool CanDrive(UsbPanelProfile profile) =>
        profile.ModelToken is "gem12promax" or "gem12pluspro" && UsbPanelCatalog.Reserved.Contains(profile);

    internal async Task ScanAsync(UsbPanelProfile target)
    {
        if (!CanScan || !CanDrive(target)) return;
        _scannedFor = target;
        State = PanelState.Scanning;
        Port = null;
        Ports = [];
        try
        {
            var ports = await Task.Run(scan);
            Ports = ports.GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).Select(g => g.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            State = Ports.Count == 0 ? PanelState.Missing : PanelState.Choose;
            if (Ports.Count == 1) Select(0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Fail(ex); }
    }

    internal void Select(int index)
    {
        if (State is not (PanelState.Choose or PanelState.Ready) || (uint)index >= Ports.Count) return;
        Port = Ports[index];
        State = PanelState.Ready;
    }

    internal void Start(UsbPanelProfile target, Func<ReadOnlyMemory<byte>> render) =>
        Start(target, () => new GemPresentation(render()));

    internal void Start(UsbPanelProfile target, Func<GemPresentation> render)
    {
        if (!CanConnect || !Matches(target)) return;
        _wake.Wait(0);
        Enabled = true;
        _stop = new CancellationTokenSource();
        _worker = StreamAsync(target, Port!, render, _stop.Token);
    }

    private async Task StreamAsync(UsbPanelProfile target, string port, Func<GemPresentation> render,
        CancellationToken stop)
    {
        try
        {
            State = PanelState.Opening;
            var started = Environment.TickCount64;
            var endpoint = UsbPanelEndpoint.Resolve(target.ModelToken, adapters:
                new Dictionary<string, IUsbPanelAdapter> { [target.ModelToken] = adapter(target, port) });
            if (endpoint == null || endpoint.IsReserved) { State = PanelState.Missing; return; }
            await using var session = await endpoint.TryOpenAsync(stop);
            if (session == null) { State = PanelState.Missing; return; }
            if (session.PixelWidth != PanelProtocol.Width || session.PixelHeight != PanelProtocol.Height)
                throw new InvalidDataException("Panel size mismatch.");
            stop.ThrowIfCancellationRequested();
            var connected = Environment.TickCount64;
            UiLog.Write("usb.panel", $"{target.ModelToken} {port} handshake_ms={connected - started}");
            bool lit = true, first = true;
            long lastReport = connected, transmitMs = 0;
            int gifFrames = 0;
            State = PanelState.Sending;
            while (!stop.IsCancellationRequested)
            {
                // Serialize screen power commands with complete frames. A dark panel keeps the port.
                if (lit != Enabled)
                {
                    await session.SetEnabledAsync(Enabled, stop);
                    if (stop.IsCancellationRequested) break;
                    lit = Enabled;
                    (gifFrames, transmitMs) = (0, 0);
                    State = lit ? PanelState.Live : PanelState.Off;
                    UiLog.Write("usb.panel", lit ? "screen=on" : "screen=off");
                }
                if (!lit)
                {
                    await _wake.WaitAsync(stop);
                    continue;
                }

                var begin = Environment.TickCount64;
                var next = render();
                using (var frame = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                using (stop.Register(() => frame.CancelAfter(TimeSpan.FromSeconds(8))))
                    await session.PresentAsync(next.Pixels, frame.Token);
                if (stop.IsCancellationRequested) break;
                var now = Environment.TickCount64;
                if (first)
                {
                    UiLog.Write("usb.panel", $"first_frame_ms={now - connected}");
                    first = false;
                }
                if (next.IsGif)
                {
                    transmitMs += now - begin;
                    if (++gifFrames == 1) lastReport = begin;
                    if (now - lastReport >= 10000)
                    {
                        UiLog.Write("usb.panel", $"gif_frames={gifFrames} send_ms={transmitMs} elapsed_ms={now - lastReport}");
                        (gifFrames, transmitMs, lastReport) = (0, 0, now);
                    }
                }
                else (gifFrames, transmitMs, lastReport) = (0, 0, now);
                if (!Enabled) { _wake.Wait(0); continue; }
                State = PanelState.Live;
                int wait = next.DurationMs;
                if (next.IsGif && wait != Timeout.Infinite)
                    wait = (int)Math.Max(1, wait - (now - begin));
                await _wake.WaitAsync(wait, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Fail(ex); }
        finally
        {
            if (State == PanelState.Stopping) State = PanelState.Idle;
            Enabled = false;
            Port = null;
            Ports = [];
            _stop!.Dispose();
            _stop = null;
        }
    }

    internal Task StopAsync()
    {
        if (_stop != null)
        {
            State = PanelState.Stopping;
            _stop.Cancel();
        }
        return _worker;
    }

    private void Fail(Exception ex)
    {
        State = ex switch
        {
            UnauthorizedAccessException => PanelState.Occupied,
            InvalidDataException => PanelState.Rejected,
            _ => PanelState.Failed
        };
        UiLog.Write("usb.panel", ex.GetType().Name);
    }
}

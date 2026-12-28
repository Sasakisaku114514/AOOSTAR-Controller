using System.Text;
using AOOSTAR.Application.Display;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.Adapters.UsbPanel;

internal interface IPanelWire : IDisposable
{
    int Write(byte[] packet);
    byte[] ReadPending();
    void Wait(int milliseconds, CancellationToken ct);
}

/// <summary>One verified serial connection. All operations on the wire are serialized.</summary>
public sealed class PanelSession : IUsbPanelSession
{
    private readonly IPanelWire _wire;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly byte[] _packet = new byte[PacketBytes];
    private byte[] _front = new byte[FrameBytes], _next = new byte[FrameBytes];
    private bool _hasBaseline, _closed;
    private bool _enabled;

    public int PixelWidth => Width;
    public int PixelHeight => Height;
    public ReadOnlyMemory<byte> InitialReply { get; private set; }

    private PanelSession(IPanelWire wire) => _wire = wire;

    internal static PanelSession Connect(IPanelWire wire, bool enabled, CancellationToken ct)
    {
        try
        {
            var session = new PanelSession(wire);
            session.Send(enabled ? On : Off, 2, ct);
            wire.Wait(1000, ct);
            var reply = wire.ReadPending();
            session.InitialReply = reply;
            if (!LegacyHandshakeMatches(reply) || ExplicitRejection(reply))
                throw new InvalidDataException($"Handshake rejected. RX[{reply.Length}]={Convert.ToHexString(reply.AsSpan(0, Math.Min(32, reply.Length)))}");
            session._enabled = enabled;
            wire.Wait(1000, ct);
            return session;
        }
        catch
        {
            wire.Dispose();
            throw;
        }
    }

    // The original substring test also matches the A in a negative acknowledgement.
    private static bool ExplicitRejection(byte[] reply)
    {
        var words = Encoding.UTF8.GetString(reply).ToUpperInvariant()
            .Split([' ', '\r', '\n', '\0', ':', ',', ';', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return words.Any(w => w is "NAK" or "NACK" or "FAIL" or "FAILED" or "ERROR");
    }

    public async ValueTask PresentAsync(ReadOnlyMemory<byte> rgba32, CancellationToken ct) =>
        await SendFrameAsync(rgba32, false, ct).ConfigureAwait(false);

    public async ValueTask<PanelFrameResult> SendFrameAsync(ReadOnlyMemory<byte> rgba32, bool forceFull = false,
        CancellationToken ct = default)
    {
        if (rgba32.Length != RgbaBytes) throw new ArgumentException("Invalid RGBA32 frame length.", nameof(rgba32));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!_enabled) throw new InvalidOperationException("Panel is off.");
            return await Task.Run(() => Transmit(rgba32.Span, forceFull, ct), ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private PanelFrameResult Transmit(ReadOnlySpan<byte> rgba, bool forceFull, CancellationToken ct)
    {
        EncodeRgb565(rgba, _next);
        var compare = _hasBaseline && !forceFull;
        int sent = 0;
        try
        {
            Send(Start, 5, ct);
            for (var offset = 0; offset < FrameBytes; offset += BlockBytes)
            {
                if (compare && _front.AsSpan(offset, BlockBytes).SequenceEqual(_next.AsSpan(offset, BlockBytes))) continue;
                PackBlock(_packet, _next, offset);
                Send(_packet, 3, ct);
                sent++;
            }
            Send(End, 3, ct);
        }
        catch
        {
            // A partial frame has no known recovery marker. Require a fresh handshake.
            Close();
            throw;
        }
        (_front, _next) = (_next, _front);
        _hasBaseline = true;
        return new(sent);
    }

    public async ValueTask SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_enabled == enabled) return;
            try { await Task.Run(() => Send(enabled ? On : Off, 2, ct), ct).ConfigureAwait(false); }
            catch { Close(); throw; }
            _enabled = enabled;
            _hasBaseline = false;
        }
        finally { _gate.Release(); }
    }

    private void Send(byte[] packet, int attempts, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int written = _wire.Write(packet);
            if (written == packet.Length) return;
            if (written != 0 || attempt == attempts)
                throw new IOException($"Panel command 0x{packet[4]:X2} wrote {written}/{packet.Length} bytes on attempt {attempt}.");
            _wire.Wait(50, ct);
        }
    }

    private void Close()
    {
        if (_closed) return;
        _closed = true;
        _hasBaseline = false;
        _wire.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed) return;
            await Task.Run(() =>
            {
                try
                {
                    if (_enabled)
                    {
                        Send(Off, 2, CancellationToken.None);
                        _wire.Wait(1000, CancellationToken.None);
                    }
                }
                finally { Close(); }
            }).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}

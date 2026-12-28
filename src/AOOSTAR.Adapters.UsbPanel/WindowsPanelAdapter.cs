using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using static AOOSTAR.Adapters.UsbPanel.PanelProtocol;

namespace AOOSTAR.Adapters.UsbPanel;

/// <summary>Opt-in Windows adapter for a single model and COM port. Opening rechecks USB identity.</summary>
public sealed class WindowsPanelAdapter(UsbPanelProfile target, string portName) : IUsbPanelAdapter
{
    public static IReadOnlyList<string> ListPorts()
    {
        const string query = "SELECT Name, PNPDeviceID, ConfigManagerErrorCode, Present " +
            "FROM Win32_PnPEntity WHERE PNPClass='Ports'";
        using var search = new ManagementObjectSearcher(query);
        search.Options.Timeout = TimeSpan.FromSeconds(5);
        using var rows = search.Get();
        var matches = new List<string>();
        foreach (ManagementObject row in rows)
        using (row)
        {
            if (row["Present"] is not true || row["ConfigManagerErrorCode"] is not uint err || err != 0) continue;
            if (MatchPort(row["PNPDeviceID"] as string, row["Name"] as string) is { } port)
                matches.Add(port);
        }
        return matches;
    }

    internal static string? MatchPort(string? pnpId, string? caption)
    {
        if (pnpId is null || caption is null) return null;
        var parts = pnpId.Split('\\');
        if (parts.Length != 3 || !parts[0].Equals("USB", StringComparison.OrdinalIgnoreCase) || parts[2].Length == 0)
            return null;
        var ids = parts[1].Split('&');
        if (!ids.Contains($"VID_{VendorId:X4}", StringComparer.OrdinalIgnoreCase) ||
            !ids.Contains($"PID_{ProductId:X4}", StringComparer.OrdinalIgnoreCase)) return null;
        var match = Regex.Match(caption, @"\((COM[1-9][0-9]{0,3})\)\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    public async ValueTask<IUsbPanelSession?> TryOpenAsync(UsbPanelProfile profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (profile != target || !UsbPanelCatalog.Reserved.Contains(target)) return null;
        return await Task.Run(() =>
        {
            var ports = ListPorts().Where(p => p.Equals(portName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (ports.Length != 1) return null;
            ct.ThrowIfCancellationRequested();
            return PanelSession.Connect(new SerialWire(ports[0]), true, ct);
        }, ct).ConfigureAwait(false);
    }

    internal static SerialPort Configure(string port) => new(port, BaudRate, Parity.None, 8, StopBits.One)
    {
        Handshake = Handshake.None, DtrEnable = true, RtsEnable = true,
        ReadTimeout = TimeoutMs, WriteTimeout = TimeoutMs
    };

    private sealed class SerialWire : IPanelWire
    {
        private readonly SerialPort _port;
        public SerialWire(string port)
        {
            _port = Configure(port);
            try
            {
                _port.Open();
                _port.DiscardInBuffer();
            }
            catch { _port.Dispose(); throw; }
        }

        public int Write(byte[] packet)
        {
            _port.Write(packet, 0, packet.Length);
            return packet.Length;
        }

        public byte[] ReadPending()
        {
            int count = _port.BytesToRead;
            if (count > 4096) throw new InvalidDataException("Unexpected panel handshake length.");
            byte[] buffer = new byte[count];
            if (count > 0) _port.BaseStream.ReadExactly(buffer);
            return buffer;
        }

        public void Wait(int milliseconds, CancellationToken ct)
        {
            if (ct.WaitHandle.WaitOne(milliseconds)) ct.ThrowIfCancellationRequested();
        }

        public void Dispose() => _port.Dispose();
    }
}

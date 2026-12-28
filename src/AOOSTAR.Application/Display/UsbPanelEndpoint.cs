using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

/// <summary>Only a model-specific adapter may discover and verify the physical panel.</summary>
public interface IUsbPanelAdapter
{
    ValueTask<IUsbPanelSession?> TryOpenAsync(UsbPanelProfile profile, CancellationToken ct);
}

/// <summary>The adapter owns the connection, pixel conversion and wire protocol.</summary>
public interface IUsbPanelSession : IAsyncDisposable
{
    int PixelWidth { get; }
    int PixelHeight { get; }
    ValueTask SetEnabledAsync(bool enabled, CancellationToken ct);

    /// <summary>One top-down RGBA32 frame, tightly packed. Keep the buffer valid until completion.</summary>
    ValueTask PresentAsync(ReadOnlyMemory<byte> rgba32, CancellationToken ct);
}

public sealed class UsbPanelEndpoint
{
    private readonly IUsbPanelAdapter? _adapter;

    private UsbPanelEndpoint(UsbPanelProfile profile, IUsbPanelAdapter? adapter)
    {
        Profile = profile;
        _adapter = adapter;
    }

    public UsbPanelProfile Profile { get; }
    public bool IsReserved => _adapter is null;

    // No drivers are registered in 1.0.x. G-FLIP display and touch routing stay separate.
    public static UsbPanelEndpoint? Resolve(string? systemProduct, string? cpuVendor = null,
        IReadOnlyDictionary<string, IUsbPanelAdapter>? adapters = null)
    {
        var profile = UsbPanelCatalog.ForProduct(systemProduct, cpuVendor);
        if (profile is null) return null;
        return new UsbPanelEndpoint(profile, adapters?.GetValueOrDefault(profile.ModelToken));
    }

    public ValueTask<IUsbPanelSession?> TryOpenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return _adapter?.TryOpenAsync(Profile, ct) ?? ValueTask.FromResult<IUsbPanelSession?>(null);
    }
}

using AOOSTAR.Infrastructure.Storage;

namespace AOOSTAR.Guardian.Tests;

public sealed class StorageLinkTests
{
    private static StorageSmartReport Disk(int index, string serial, string? link) =>
        new(index, new StorageSmartInfo(index, "SSD", null, StorageBusKind.Nvme, SmartHealthKind.Ok, 0,
            SerialNumber: serial, TransferMode: link), SmartProbeOutcome.Available);

    [Fact]
    public void NegotiatedLinkFollowsTheIdentifiedDiskOnly()
    {
        StorageSmartReport[] reports = [Disk(0, "A", "PCIe 4.0 x4"), Disk(1, "B", "PCIe 3.0 x2")];
        Assert.Null(NativeSmartDetail.Match(reports, null, "SSD").Data);
        Assert.Equal("PCIe 3.0 x2", NativeSmartDetail.Match(reports, "B", "SSD").Data?.TransferMode);
        Assert.Equal("PCIe 4.0 x4", NativeSmartDetail.Match(reports, "A", "SSD").Data?.TransferMode);
    }

    [Fact]
    public void MissingLinkPreservesInterfaceAndHealth()
    {
        var data = NativeSmartDetail.Match([Disk(0, "A", null)], null, "SSD").Data;
        Assert.NotNull(data);
        Assert.Equal("NVMe", data.Interface);
        Assert.Null(data.TransferMode);
        Assert.Equal("Good", data.HealthLabel);
    }
}

using System.Management;

namespace AOOSTAR.Infrastructure.Storage;

public sealed record FixedDrive(int Number, string Name, ulong Size)
{
    public string? TransferMode { get; init; }
}

public static class FixedDrives
{
    // Whitelist internal buses. Win32_DiskDrive.InterfaceType can report SCSI for UASP.
    public static bool IsInternal(int busType) => busType is 3 or 8 or 10 or 11 or 17;

    public static IReadOnlyList<FixedDrive> List() => List(includeLinks: false);

    internal static IReadOnlyList<FixedDrive> List(bool includeLinks)
    {
        var drives = new List<FixedDrive>();
        try
        {
            using var query = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT Number, FriendlyName, Size, BusType, Path FROM MSFT_Disk");
            query.Options.Timeout = TimeSpan.FromSeconds(3);
            using var rows = query.Get();
            foreach (ManagementObject disk in rows)
            using (disk)
            {
                var bus = Convert.ToInt32(disk["BusType"]);
                if (!IsInternal(bus) || disk["Number"] is not uint number ||
                    number > int.MaxValue || disk["FriendlyName"] is not string name) continue;
                drives.Add(new((int)number, name.Trim(), Convert.ToUInt64(disk["Size"]))
                {
                    TransferMode = includeLinks && bus == 17 ? PcieLinkProbe.ReadNvmeController(disk["Path"] as string) : null
                });
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Enumeration denied or unavailable: do not fall back to opening arbitrary physical drives.
            System.Diagnostics.Debug.WriteLine(ex.GetType().Name);
        }
        return drives;
    }
}

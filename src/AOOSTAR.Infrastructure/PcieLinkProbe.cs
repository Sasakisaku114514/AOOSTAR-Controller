using System.Runtime.InteropServices;
using System.Text;

namespace AOOSTAR.Infrastructure;

public static class PcieLinkProbe
{
    // pciprop.h: DEVPKEY_PciDevice_CurrentLinkWidth / CurrentLinkSpeed / MaxLinkWidth / MaxLinkSpeed
    private static readonly Guid PciDeviceGuid = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");

    // Windows SDK shared/pciprop.h, DEVPKEY_PciDevice_*Link*。
    private const int PidCurrentLinkSpeed = 9;
    private const int PidCurrentLinkWidth = 10;
    private const int PidMaxLinkSpeed = 11;
    private const int PidMaxLinkWidth = 12;

    private const int CmLocateDevNodeNormal = 0x00000000;
    private const int CrSuccess = 0;

    public static (int? CurrentGen, int? CurrentWidth, int? MaxGen, int? MaxWidth) ReadDevice(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId) ||
            CM_Locate_DevNodeW(out var device, pnpDeviceId, CmLocateDevNodeNormal) != CrSuccess)
            return default;

        return (ReadInt(device, PidCurrentLinkSpeed), ReadInt(device, PidCurrentLinkWidth),
            ReadInt(device, PidMaxLinkSpeed), ReadInt(device, PidMaxLinkWidth));
    }

    // Resolve the exact MSFT_Disk interface. Never substitute a bridge, a sibling disk or the maximum link.
    internal static string? ReadNvmeController(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var key = new DevPropKey { FormatId = new("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 256 };
            var buffer = new byte[512];
            int size = buffer.Length;
            if (CM_Get_Device_Interface_PropertyW(path, ref key, out int type, buffer, ref size, 0) != CrSuccess ||
                type != 18 || size < 4 || size > buffer.Length || size % 2 != 0) return null;
            string id = Encoding.Unicode.GetString(buffer, 0, size).TrimEnd('\0');
            if (CM_Locate_DevNodeW(out var disk, id, CmLocateDevNodeNormal) != CrSuccess ||
                CM_Get_Parent(out var controller, disk, 0) != CrSuccess) return null;

            return CurrentLinkText(ReadInt(controller, PidCurrentLinkSpeed), ReadInt(controller, PidCurrentLinkWidth));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static string? CurrentLinkText(int? generation, int? width) =>
        generation is >= 1 and <= 7 && width is 1 or 2 or 4 or 8 or 12 or 16 or 32
            ? $"PCIe {generation}.0 x{width}" : null;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_Device_Interface_PropertyW(
        string path, ref DevPropKey key, out int type, [Out] byte[] buffer, ref int size, int flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern int CM_Get_Parent(out uint parent, uint device, int flags);

    private static int? ReadInt(uint devInst, int pid)
    {
        var key = new DevPropKey { FormatId = PciDeviceGuid, Pid = (uint)pid };
        // 属性类型为 DEVPROP_TYPE_UINT32。直接传 4 字节，避免把空缓冲区的
        // CR_BUFFER_SMALL 当成设备不支持该属性。
        var size = sizeof(uint);
        var code = CM_Get_DevNode_PropertyW(devInst, ref key, out var type, out var value, ref size, 0);
        return code == CrSuccess && type == 7 && size == sizeof(uint) && value is > 0 and <= int.MaxValue
            ? (int)value : null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct DevPropKey
    {
        public Guid FormatId;
        public uint Pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Locate_DevNodeW(
        out uint pdnDevInst, [MarshalAs(UnmanagedType.LPWStr)] string pDeviceID, int ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CM_Get_DevNode_PropertyW(
        uint dnDevInst, ref DevPropKey propertyKey, out int propertyType, out uint propertyBuffer, ref int propertyBufferSize, int ulFlags);
}

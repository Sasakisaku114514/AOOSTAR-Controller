using System.Runtime.InteropServices;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 显卡 PCIe 链路探测（Windows PnP 设备属性）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用厂商工具</b>：本仓不想为一张卡的链路速率引入 nvidia-smi / amd 工具依赖，
/// 而 Windows 对任何 PCIe 设备都暴露 <c>DEVPKEY_PciDevice_CurrentLinkSpeed</c> /
/// <c>CurrentLinkWidth</c>（以及 Max 版本）——204 实测 780M 返回 4 / 16，正好是 PCIe 4.0 x16。
/// </para>
/// <para>
/// <b>为什么这对外接显卡有意义</b>：OCuLink / 雷电转 PCIe 时读到的是<b>实际协商结果</b>
/// （例如 Gen3 x4），能直接说明"为什么外接卡带宽不够"；虚拟显示器不是 PCIe 设备，读不到就返回 null。
/// </para>
/// <para>
/// <b>只读、失败即 null</b>：元数据在后台刷新，读取失败不影响温控采样。
/// </para>
/// </remarks>
internal static class GpuPcieLinkProbe
{
    // pciprop.h: DEVPKEY_PciDevice_CurrentLinkWidth / CurrentLinkSpeed / MaxLinkWidth / MaxLinkSpeed
    private static readonly Guid PciDeviceGuid = new("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");

    // Windows SDK shared/pciprop.h, DEVPKEY_PciDevice_*Link*。
    internal const int PidCurrentLinkSpeed = 9;
    internal const int PidCurrentLinkWidth = 10;
    internal const int PidMaxLinkSpeed = 11;
    internal const int PidMaxLinkWidth = 12;

    private const int CmLocateDevNodeNormal = 0x00000000;
    private const int CrSuccess = 0;

    /// <summary>一张卡的链路事实：当前 / 最高各自的 Gen 与 Width（读不到为 <c>null</c>）。</summary>
    internal readonly record struct PcieLink(int? CurrentGen, int? CurrentWidth, int? MaxGen, int? MaxWidth)
    {
        /// <summary>是否至少有一项可用。</summary>
        public bool HasValue => CurrentGen is not null || CurrentWidth is not null;

        /// <summary>
        /// GPU-Z 口径的展示串：<c>PCIe 4.0 x16 @ x16 4.0</c>（当前 @ 最高）。
        /// </summary>
        /// <remarks>
        /// 最高与当前一致时只写一次（<c>PCIe 4.0 x16</c>）；只有当前可用时写当前；
        /// 一项都没有时返回 <c>null</c>（调用方显示「—」），绝不编造。
        /// </remarks>
        public string? ToText()
        {
            var current = Describe(CurrentGen, CurrentWidth, withPrefix: true);
            var max = Describe(MaxGen, MaxWidth, withPrefix: false);

            if (current is null)
            {
                return null;
            }

            // 最高与当前完全一致时只写一次（避免「PCIe 4.0 x16 @ x16 4.0」这种冗余）。
            var same = string.Equals(
                Describe(CurrentGen, CurrentWidth, withPrefix: false),
                max,
                StringComparison.Ordinal);

            return max is null || same ? current : current + " @ " + max;
        }

        /// <summary>
        /// 单侧文本：带前缀时是 <c>PCIe 4.0 x16</c>，不带前缀时是 GPU-Z 右侧的 <c>x16 4.0</c> 形态。
        /// </summary>
        private static string? Describe(int? gen, int? width, bool withPrefix)
        {
            if (gen is null && width is null)
            {
                return null;
            }

            var genText = gen is { } g && g > 0 ? (withPrefix ? "PCIe " + g + ".0" : g + ".0") : (withPrefix ? "PCIe" : string.Empty);
            var widthText = width is { } w && w > 0 ? "x" + w : string.Empty;

            // GPU-Z 的右侧是「x16 4.0」（宽在前、代际在后）；左侧是「PCIe 4.0 x16」。
            var text = (withPrefix ? genText + " " + widthText : widthText + " " + genText).Trim();
            return text.Length == 0 ? null : text;
        }
    }

    /// <summary>按 PnP 实例 ID（<c>PCI\VEN_...</c>）读链路；不是 PCIe 设备或读取失败返回空结果。</summary>
    internal static PcieLink TryRead(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId))
        {
            return default;
        }

        if (CM_Locate_DevNodeW(out var devInst, pnpDeviceId, CmLocateDevNodeNormal) != CrSuccess)
        {
            return default;
        }

        return new PcieLink(
            ReadInt(devInst, PidCurrentLinkSpeed),
            ReadInt(devInst, PidCurrentLinkWidth),
            ReadInt(devInst, PidMaxLinkSpeed),
            ReadInt(devInst, PidMaxLinkWidth));
    }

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

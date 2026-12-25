using System.Text.Json;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>一块 GPU 适配器的展示事实（<c>sense.read</c> 的 <c>gpuAdapters[]</c>）。</summary>
/// <param name="Id">适配器归因键（即读数 id 里的 <c>{key}</c>）；旧服务端不产出时为空串。</param>
/// <param name="Name">适配器名（原样显示，不预设厂商、不清洗）。</param>
/// <param name="IsVirtual">虚拟适配器（如虚拟显示适配器）：不当显卡展示。</param>
/// <param name="IsPrimary">主适配器（D3D 占用/显存读数对应它）。</param>
/// <param name="IsIntegrated">核显（CPU 内置显卡）。多适配器时区分「核显」与"其它"，
/// 不解析的话无法确定"这张卡没有温度/功率是正常的"。</param>
/// <param name="MemoryTotalMb">显存总量（MB，静态事实）；旧服务端不产出时为 <c>null</c>。</param>
public sealed record GpuAdapterView(
    string Id,
    string Name,
    bool IsVirtual,
    bool IsPrimary,
    bool IsIntegrated = false,
    double? MemoryTotalMb = null,
    // 2026-12-02：PCIe 链路（GPU-Z 口径「PCIe 4.0 x16 @ x16 4.0」）；旧服务端缺席 -> null。
    string? PcieLinkText = null,
    string? PciId = null)
{
    /// <summary>解析 <c>gpuAdapters[]</c> 数组；形状不对时跳过该项（不猜、不编）。</summary>
    public static IReadOnlyList<GpuAdapterView> Parse(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var adapters = new List<GpuAdapterView>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString() ?? string.Empty
                : string.Empty;

            adapters.Add(new GpuAdapterView(
                id,
                name.GetString() ?? string.Empty,
                item.TryGetProperty("isVirtual", out var virtualElement) && virtualElement.ValueKind == JsonValueKind.True,
                item.TryGetProperty("isPrimary", out var primaryElement) && primaryElement.ValueKind == JsonValueKind.True,
                // isIntegrated 缺省为 false：旧服务端不产出该字段时回退"非核显"，行为与 S4 之前一致。
                item.TryGetProperty("isIntegrated", out var integratedElement) && integratedElement.ValueKind == JsonValueKind.True,
                // 显存总量缺省为 null：旧服务端不产出时页面改用读数里的 gpu.{key}.memory.total。
                item.TryGetProperty("memoryTotalMb", out var memoryElement)
                    && memoryElement.ValueKind == JsonValueKind.Number
                    && memoryElement.TryGetDouble(out var memoryTotalMb)
                    && double.IsFinite(memoryTotalMb)
                        ? memoryTotalMb
                        : null,
                // 链路文本：服务端读不到（虚拟显示器）时缺席，UI 详情不渲染这一行。
                item.TryGetProperty("pcieLinkText", out var linkElement)
                    && linkElement.ValueKind == JsonValueKind.String
                        ? linkElement.GetString()
                        : null,
                item.TryGetProperty("pciId", out var pci) && pci.ValueKind == JsonValueKind.String
                    ? pci.GetString() : null));
        }

        return adapters;
    }
}

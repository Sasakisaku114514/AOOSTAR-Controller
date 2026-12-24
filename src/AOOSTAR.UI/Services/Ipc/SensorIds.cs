using System.Globalization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 服务端实际产出的传感器 id（<b>逐字</b>来自服务端，界面不得自行拼造）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么集中成常量而不是各页面写字面量</b>：id 是跨进程契约，写错一个字母的结果是
/// "这一项永远是 --"，而界面上与"本机型没有这个传感器"长得一模一样。集中之后，
/// 拼错会在编译期（或常量对照用例）暴露。
/// </para>
/// <para>
/// <b>为什么 GPU 温度/功耗不在列表里</b>：该机型没有这两个传感器。界面因此把这两项
/// 显示为"本机型不支持"，而不是画一个 0 或空白——后者会被读成"传感器坏了"。
/// </para>
/// </remarks>
public static class SensorIds
{
    /// <summary>CPU 封装温度（°C）。</summary>
    public const string CpuTemperaturePackage = "cpu.temperature.package";

    /// <summary>CPU 封装功耗（W）。</summary>
    public const string CpuPowerPackage = "cpu.power.package";

    /// <summary>CPU 总占用（%）。</summary>
    public const string CpuLoadTotal = "cpu.load.total";

    /// <summary>CPU 有效频率（MHz）。</summary>
    public const string CpuClockEffective = "cpu.clock.effective";

    /// <summary>CPU 平均频率（MHz，逐核请求频率的平均值；<b>不是</b>有效频率）。</summary>
    /// <remarks>
    /// 与 <see cref="CpuClockEffective"/> 必须分开取：LHM 的 <c>Cores (Average)</c> 与
    /// <c>Cores (Average Effective)</c> 名字只差一个词，用 <c>Contains("Average")</c> 匹配
    /// 会命中后者，把 APERF/MPERF 的 185 MHz 当成主频显示成 0.2 GHz。
    /// </remarks>
    public const string CpuClockAverage = "cpu.clock.average";

    /// <summary>逐核读数前缀，完整 id 形如 <c>cpu.core.3.clock</c>（编号从 1 起）。</summary>
    public const string CpuCorePrefix = "cpu.core.";

    /// <summary>是否是逐核请求频率 id（<c>cpu.core.N.clock</c>，N ≥ 1）；是则给出核号。</summary>
    /// <param name="id">读数 id。</param>
    /// <param name="index">核号（调用方用不到时传 discard）。</param>
    /// <returns>命中为 <c>true</c>。</returns>
    /// <remarks>
    /// <b>为什么只有这一份</b>（B4 审核 P2-5）：逐核表（CpuViewModel）与趋势图（OverviewViewModel）
    /// 都要判"哪些 id 算逐核请求频率"，各写一份的代价是其中一份在 <c>cpu.core.clock</c> 上
    /// 算出负的切片长度、直接抛 <see cref="ArgumentOutOfRangeException"/>，异常从收帧路径
    /// 冒出去会被当成"读数中断"——整页停更。中间段为空就是"不是逐核 id"，判 false 而不是猜。
    /// <c>.clock.effective</c> 不算（APERF/MPERF 降频口径，不是请求频率）。
    /// </remarks>
    public static bool TryParseCoreClockIndex(string? id, out int index)
    {
        index = 0;
        const string Suffix = ".clock";

        if (id is null
            || !id.StartsWith(CpuCorePrefix, StringComparison.Ordinal)
            || !id.EndsWith(Suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var start = CpuCorePrefix.Length;
        var length = id.Length - start - Suffix.Length;
        if (length <= 0)
        {
            // "cpu.core.clock"：前缀与后缀都命中，但中间没有核号。切片长度会是 −1。
            return false;
        }

        return int.TryParse(id.AsSpan(start, length), NumberStyles.None, CultureInfo.InvariantCulture, out index)
            && index > 0;
    }

    /// <summary>逐核请求频率 id（MHz）。</summary>
    /// <param name="index">核心编号（1 起）。</param>
    public static string CpuCoreClock(int index) => CpuCoreId(index, "clock");

    /// <summary>逐核有效频率 id（MHz）。</summary>
    /// <param name="index">核心编号（1 起）。</param>
    public static string CpuCoreClockEffective(int index) => CpuCoreId(index, "clock.effective");

    /// <summary>逐核功耗 id（W）。</summary>
    /// <param name="index">核心编号（1 起）。</param>
    public static string CpuCorePower(int index) => CpuCoreId(index, "power");

    /// <summary>拼一个逐核 id（编号不补零：id 是契约的一部分，服务端就是这么发的）。</summary>
    private static string CpuCoreId(int index, string suffix) =>
        string.Create(CultureInfo.InvariantCulture, $"{CpuCorePrefix}{index}.{suffix}");

    /// <summary>内存占用（%）。</summary>
    public const string MemoryLoadUsed = "mem.load.used";

    /// <summary>内存总容量（MB；服务端按"已用 + 可用"求和，不猜）。</summary>
    public const string MemoryCapacityTotal = "mem.capacity.total";

    /// <summary>内存已用容量（MB）。</summary>
    public const string MemoryCapacityUsed = "mem.capacity.used";

    /// <summary>GPU（D3D）占用（%）。</summary>
    public const string GpuLoadD3d = "gpu.load.d3d";

    /// <summary>GPU 显存占用（MB）。</summary>
    public const string GpuMemoryUsed = "gpu.memory.used";

    /// <summary>风扇转速前缀，完整 id 为 <c>fan.rpm.{通道号}</c>。</summary>
    public const string FanRpmPrefix = "fan.rpm";

    /// <summary>内存温度前缀（<c>mem.temperature.N</c>）。</summary>
    public const string MemoryTemperaturePrefix = "mem.temperature";

    /// <summary>主板温度前缀（<c>board.temperature.N</c>）。</summary>
    public const string BoardTemperaturePrefix = "board.temperature";

    /// <summary>存储温度前缀（<c>storage.temperature.N</c>）。</summary>
    public const string StorageTemperaturePrefix = "storage.temperature";

    /// <summary>存储总容量前缀，单位 MB（<c>storage.capacity.total.N</c>）。</summary>
    public const string StorageCapacityTotalPrefix = "storage.capacity.total";

    /// <summary>存储剩余容量前缀，单位 MB（<c>storage.capacity.free.N</c>）。</summary>
    public const string StorageCapacityFreePrefix = "storage.capacity.free";

    /// <summary>存储读速率前缀，单位 MB/s（<c>storage.throughput.read.N</c>）。</summary>
    public const string StorageThroughputReadPrefix = "storage.throughput.read";

    /// <summary>存储写速率前缀，单位 MB/s（<c>storage.throughput.write.N</c>）。</summary>
    public const string StorageThroughputWritePrefix = "storage.throughput.write";
}

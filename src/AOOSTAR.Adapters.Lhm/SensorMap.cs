using System.Globalization;
using System.Text.RegularExpressions;
using AOOSTAR.Domain;

namespace AOOSTAR.Adapters.Lhm;

/// <summary>
/// LHM 硬件树拍平后的一行。<b>刻意不引用任何 LHM 类型</b>——映射规则因此可以脱离硬件单测，
/// 也能在没装 PawnIO 的 CI 机上跑（本批次核心交付的前提）。
/// </summary>
/// <param name="HardwareKind">LHM <c>HardwareType.ToString()</c>，例如 <c>Cpu</c> / <c>SuperIO</c> / <c>GpuAmd</c>。</param>
/// <param name="HardwareName">硬件对象名，例如 <c>ITE IT8613E</c>、<c>AMD Radeon 890M</c>。</param>
/// <param name="ParentHardwareKind">父硬件类型（SuperIO 的父是 Motherboard）；顶层为 <c>null</c>。</param>
/// <param name="SensorType">LHM <c>SensorType.ToString()</c>，例如 <c>Temperature</c> / <c>Fan</c> / <c>Control</c>。</param>
/// <param name="SensorName">传感器名，例如 <c>Fan #2</c>、<c>Core (Tctl/Tdie)</c>、<c>DIMM #0</c>。</param>
/// <param name="SensorIndex">LHM <c>ISensor.Index</c>：同类型内的序号，用于同名消歧与稳定排序。</param>
/// <param name="Value">原始值；<c>NaN</c>/<c>Infinity</c>/<c>null</c> 都表示「本次无有效值」。</param>
/// <param name="IsControl">该传感器是否挂有 <c>IControl</c>（即是否是可写控制通道）。</param>
/// <param name="ControlIndex">
/// 控制通道序号。<c>IControl</c> 自身没有序号，因此取该 Control 传感器的 <c>ISensor.Index</c>——
/// 与 SDS §4.2「controlIndex 恒为 LHM 的 ControlIndex」一致。
/// </param>
/// <param name="HardwareInstanceId">
/// 可选的稳定硬件实例 ID（例如 LHM <c>IHardware.Identifier</c>）。同一硬件对象的每条传感器必须给同一个值；
/// 为 <c>null</c> 时沿用旧采集形状，由 <see cref="SensorMap"/> 用同名传感器的重复出现拆分存储实例。
/// </param>
public sealed record LhmSensorSnapshot(
    string HardwareKind,
    string HardwareName,
    string? ParentHardwareKind,
    string SensorType,
    string SensorName,
    int SensorIndex,
    double? Value,
    bool IsControl,
    int? ControlIndex,
    string? HardwareInstanceId = null);

/// <summary>
/// LHM label → 标准 ID 的纯映射层（SDS §4.1 映射表）。
/// </summary>
/// <remarks>
/// <para>
/// <b>零 LHM 依赖、零 IO、零时钟</b>：时间戳由调用方给，因此同一份快照 + 同一时刻必然产出同一结果。
/// 这条不是洁癖——映射规则是本适配器唯一「有判断」的地方（跨硬件、跨机器差异全在这里收敛），
/// 它必须能在 CI 上被逐条断言。
/// </para>
/// <para>
/// <b>三条不可协商的规则</b>：
/// </para>
/// <list type="number">
/// <item><b>找不到就不产出</b>（不是产出 0，也不是产出 <c>null</c> 读数）：890M 没有温度/功耗是实测缺口，
/// 编一条 <c>gpu.temperature.*</c> 会让 UI 渲染一张永远「数据陈旧」的卡片，也会让能力清单与实测脱节。</item>
/// <item><b>有传感器但本次无值 → 产出 <c>null</c> + <see cref="CapabilityState.UnavailableStale"/></b>：
/// 与「这条通道存在但此刻读不到」是同义，ID 集合必须稳定（SDS §4.1、契约 3）。</item>
/// <item><b>ID 稳定</b>：编号由「名字里的硬件通道号」优先、<c>SensorIndex</c> 排序兜底，且做去重，
/// 因此同名重复（如多个 <c>Core #1</c>）不会撞键，两次 Map 同一快照的 ID 集合完全一致。</item>
/// </list>
/// <para>
/// <b>两种匹配语义必须共存</b>（SDS §3.2）：<see cref="PickByName"/> 是 <c>Contains</c>，旧 id 依赖它的
/// 回退（<c>Package→Tctl</c>、<c>D3D</c>、<c>Dedicated/Memory</c>）；新增 id 一律走
/// <see cref="PickByExactName"/>，因为 <c>Cores (Average)</c> 与 <c>Core #1</c> 在 Contains 下会错配到
/// <c>Cores (Average Effective)</c> 与 <c>Core #10</c>。把旧 id 统一改成精确匹配会静默打断关键温度回退，
/// 把新 id 留在 Contains 下则直接复现「5.2 GHz 机器显示 0.2 GHz」的缺陷。两种都不许动。
/// </para>
/// <para>
/// <b>控制通道不产出读数</b>：<c>Control</c> 型传感器（占空比）是写通道，不是遥测项；SDS §4.1 的映射表里
/// 没有 <c>fan.control.*</c>，因此这里不猜。它们由 SuperIO 适配器经 <c>IControl</c> 处理。
/// </para>
/// <para>
/// <b>每条读数都带硬件名</b>（<see cref="SensorReading.Hardware"/>）：CPU/主板/内存/存储/GPU 全部如此。
/// 少带一处，保留层的「按硬件在场过滤」就会把那类读数当成内建传感器一直补值——
/// 拔掉的 eGPU 会在 30 分钟内被补回来，GPU 列表的「连续 3 帧缺席」永远不会成立。
/// </para>
/// </remarks>
public sealed partial class SensorMap
{
    private const string TypeTemperature = "Temperature";
    private const string TypePower = "Power";
    private const string TypeFan = "Fan";
    private const string TypeLoad = "Load";
    private const string TypeSmallData = "SmallData";
    private const string TypeClock = "Clock";
    private const string TypeData = "Data";
    private const string TypeThroughput = "Throughput";

    private const string KindCpu = "Cpu";
    private const string KindSuperIo = "SuperIO";
    private const string KindMotherboard = "Motherboard";
    private const string KindMemory = "Memory";
    private const string KindStorage = "Storage";
    private const string KindGpuAmd = "GpuAmd";

    private const string UnitCelsius = "°C";
    private const string UnitWatt = "W";
    private const string UnitRpm = "rpm";
    private const string UnitPercent = "%";
    private const string UnitMegabyte = "MB";
    private const string UnitMegahertz = "MHz";
    private const string UnitMegabytePerSecond = "MB/s";

    /// <summary>
    /// LHM 的 <c>TotalMemory</c> 硬件名（<b>唯一</b>的整机内存占用来源）。
    /// </summary>
    /// <remarks>
    /// 按硬件名而不是传感器名定位：<c>Memory</c> 这一族硬件里既有 DIMM（温度），
    /// 也有整机合计（<c>Memory Used</c> / <c>Memory Available</c> / <c>Memory</c>）。
    /// 只按传感器名找，一旦某块 DIMM 也暴露出同名项，就会把"某条内存条的读数"
    /// 当成"整机占用率"显示。
    /// </remarks>
    private const string HardwareTotalMemory = "Total Memory";

    /// <summary>LHM 以 GiB 计的容量 → 协议契约的 MB（1 GiB = 1024 MiB）。</summary>
    private const double MegabytePerGigabyte = 1024d;

    /// <summary>LHM <c>Throughput</c>（字节/秒）→ MB/s。</summary>
    private const double MegabytePerSecondInBytes = 1024d * 1024d;

    /// <summary>
    /// 把一帧 LHM 快照映射成标准读数。
    /// </summary>
    /// <param name="snapshot">已拍平的快照（顺序无关，本方法自己排序）。</param>
    /// <param name="at">本帧时间戳，直接写进每条读数。</param>
    /// <returns>按固定顺序排列的读数（CPU → 风扇/主板 → 内存 → 存储 → GPU），空快照返回空列表。</returns>
    public IReadOnlyList<SensorReading> Map(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        IReadOnlyList<GpuThermalSample>? gpuThermals = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var result = new List<SensorReading>(16);
        var used = new HashSet<string>(StringComparer.Ordinal);

        MapCpu(snapshot, at, result, used);
        MapBoard(snapshot, at, result, used);
        MapMemory(snapshot, at, result, used);
        MapStorage(snapshot, at, result, used);
        MapGpu(snapshot, at, result, used, gpuThermals);

        return result;
    }

    // ── CPU ────────────────────────────────────────────────────────────────────────────────

    private static void MapCpu(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used)
    {
        var cpu = snapshot.Where(s => KindIs(s.HardwareKind, KindCpu)).ToList();
        if (cpu.Count == 0)
        {
            return;
        }

        // 「Package」优先、「Tctl」兜底：AMD 上两者常同时存在（Package 是封装，Tctl 是控制环温度），
        // 规格把 Package 列在前面，因此在都命中时取 Package；只有核心温度（Tctl 别名）时仍能定位关键温度。
        var temperature = PickByName(cpu.Where(s => TypeIs(s.SensorType, TypeTemperature)), "Package", "Tctl");
        Emit(result, used, "cpu.temperature.package", SensorKind.Temperature, UnitCelsius, temperature, at);

        var power = PickByName(cpu.Where(s => TypeIs(s.SensorType, TypePower)), "Package");
        Emit(result, used, "cpu.power.package", SensorKind.Power, UnitWatt, power, at);

        var load = PickByName(cpu.Where(s => TypeIs(s.SensorType, TypeLoad)), "Total");
        Emit(result, used, "cpu.load.total", SensorKind.Load, UnitPercent, load, at);

        // 有效频率：AMD（`Amd17Cpu`）的 `Cores (Average Effective)` 是 APERF/MPERF 算出的
        // 真实执行频率（不是请求频率），也是唯一一个"整机平均"的 Clock 传感器——逐核
        // `Core #N (Effective)` 要取最大值就得自己挑一个核，那是"猜一个代表值"。
        // Intel 侧 LHM 没有同类聚合项（只有逐核 `CPU Core #N`），因此那里本项不产出。
        // 注意这里必须保留 Contains 语义：它靠 "Average Effective" 这一整段定位，不会被
        // `Cores (Average)` 抢走（后者不含 " Effective"）。
        var clocks = cpu.Where(s => TypeIs(s.SensorType, TypeClock)).ToList();
        var effective = PickByName(clocks, "Average Effective");
        Emit(result, used, "cpu.clock.effective", SensorKind.Clock, UnitMegahertz, effective, at);

        // 平均请求频率：必须<b>精确</b>等于 `Cores (Average)`。Contains("Average") 会先命中
        // `Cores (Average Effective)`（空载实测 185 MHz），把 5.2 GHz 的机器显示成 0.2 GHz——
        // 那正是本轮要修的缺陷本身（SDS §3.2）。
        var average = PickByExactName(clocks, "Cores (Average)");
        Emit(result, used, "cpu.clock.average", SensorKind.Clock, UnitMegahertz, average, at);

        MapCpuCores(cpu, at, result, used);
    }

    /// <summary>逐核通道的三个家族（族内各自编号，互不共用）。</summary>
    /// <remarks>
    /// 共用编号会把同一物理核的三条通道编成 1/2/3，页面上的「第 1 核」就会指到别的核上
    /// （SDS §3.2 / 审核 P1-3），因此每族各有一个从 1 开始的计数器。
    /// </remarks>
    private enum CoreFamily
    {
        /// <summary>请求频率 <c>Core #N</c>。</summary>
        Clock,

        /// <summary>有效频率 <c>Core #N (Effective)</c>。</summary>
        ClockEffective,

        /// <summary>逐核功耗 <c>Core #N (SMU)</c>。</summary>
        Power,
    }

    /// <summary>
    /// 逐核读数：<c>cpu.core.{n}.clock</c> / <c>.clock.effective</c> / <c>.power</c>（SDS §3.2）。
    /// </summary>
    /// <remarks>
    /// <b>不走 <see cref="Numbered"/></b>：那套编号是「名字里的尾号优先、冲突改号」，
    /// 用在逐核上会让 <c>Core #1</c> 撞车后变成 <c>#5</c>，页面显示的核号与物理核号脱节。
    /// 这里只要名字里的 <c>#N</c>，其余一律不认。
    /// </remarks>
    private static void MapCpuCores(
        IReadOnlyList<LhmSensorSnapshot> cpu,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used)
    {
        foreach (var (sensor, core, family) in CoreSensors(cpu))
        {
            var (id, kind, unit) = family switch
            {
                CoreFamily.ClockEffective => ($"cpu.core.{core}.clock.effective", SensorKind.Clock, UnitMegahertz),
                CoreFamily.Power => ($"cpu.core.{core}.power", SensorKind.Power, UnitWatt),
                _ => ($"cpu.core.{core}.clock", SensorKind.Clock, UnitMegahertz),
            };

            Emit(result, used, id, kind, unit, sensor, at);
        }
    }

    /// <summary>枚举逐核传感器，同号去重后按「族内编号数值升序」返回。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么按数值排序</b>：字符串序会把 <c>core.10</c> 排在 <c>core.2</c> 前面，
    /// CPU 页的核表就会显示 1、10、11、12、2……（SDS §3.2）。
    /// </para>
    /// <para>
    /// <b>同号重复保留首条</b>：LHM 偶尔把同一通道暴露两遍。先到的是
    /// (SensorIndex, 名字) 稳定序里的第一条，因此同一份快照永远保留同一条。这里不写诊断——
    /// 本类是零 IO 纯函数（类型注释第 1 段），可观测性由调用方比对 ID 集合提供。
    /// </para>
    /// </remarks>
    private static List<(LhmSensorSnapshot Sensor, int Core, CoreFamily Family)> CoreSensors(
        IReadOnlyList<LhmSensorSnapshot> cpu)
    {
        var seen = new HashSet<(CoreFamily Family, int Core)>();
        var matched = new List<(LhmSensorSnapshot Sensor, int Core, CoreFamily Family)>();

        foreach (var sensor in Ordered(cpu))
        {
            if (!TryParseCoreName(sensor.SensorName, out var core, out var family))
            {
                continue;
            }

            // 类型是 LHM 给的分类真相、名字只是标签。名字说 Clock 而类型是 Power 时按名字走，
            // 会把瓦特值写进以 MHz 为单位、只做展示不做量纲校验的读数里。
            if (!CoreFamilyMatchesType(family, sensor.SensorType) || !seen.Add((family, core)))
            {
                continue;
            }

            matched.Add((sensor, core, family));
        }

        return matched
            .OrderBy(m => (int)m.Family)
            .ThenBy(m => m.Core)
            .ToList();
    }

    /// <summary>
    /// 从逐核传感器名里取 (核号, 家族)。整串匹配，别名集合为 <c>Core #N</c> / <c>CPU Core #N</c>（Intel 侧）。
    /// </summary>
    /// <remarks>
    /// 必须整串匹配：<c>Contains("Core #1")</c> 会命中 <c>Core #10</c>（SDS §3.2 变异用例 ⑥）。
    /// </remarks>
    private static bool TryParseCoreName(string name, out int core, out CoreFamily family)
    {
        core = 0;
        family = CoreFamily.Clock;

        var match = CoreSensorName().Match(name);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["core"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out core))
        {
            return false;
        }

        var variant = match.Groups["variant"].Value;
        if (string.Equals(variant, " (Effective)", StringComparison.OrdinalIgnoreCase))
        {
            family = CoreFamily.ClockEffective;
        }
        else if (string.Equals(variant, " (SMU)", StringComparison.OrdinalIgnoreCase))
        {
            family = CoreFamily.Power;
        }

        return true;
    }

    private static bool CoreFamilyMatchesType(CoreFamily family, string sensorType) => family switch
    {
        CoreFamily.Power => TypeIs(sensorType, TypePower),
        _ => TypeIs(sensorType, TypeClock),
    };

    /// <summary>逐核传感器名的整串模式；<c>(?&lt;core&gt;\d+)</c> 即 SDS 里的 <c>#(\d+)</c> 捕获。</summary>
    [GeneratedRegex(
        @"^(?:CPU )?Core #(?<core>\d+)(?<variant> \((?:Effective|SMU)\))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoreSensorName();

    // ── 主板（风扇转速 + 板载温度）────────────────────────────────────────────────────────

    private static void MapBoard(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used)
    {
        foreach (var (sensor, number) in Numbered(BoardSensors(snapshot, TypeFan)))
        {
            Emit(result, used, $"fan.rpm.{number}", SensorKind.FanRpm, UnitRpm, sensor, at);
        }

        foreach (var (sensor, number) in Numbered(BoardSensors(snapshot, TypeTemperature)))
        {
            Emit(result, used, $"board.temperature.{number}", SensorKind.Temperature, UnitCelsius, sensor, at);
        }
    }

    /// <summary>
    /// 板载传感器的来源硬件：<b>SuperIO 优先，Motherboard 兜底</b>。
    /// </summary>
    /// <remarks>
    /// 实测（SDS §4.1）：SuperIO 的温度与 Control 传感器挂在 Motherboard 的子硬件上，
    /// 只开 Motherboard+Controller 时它们根本不出现。因此两者都在时若都取，会把同一批通道算两遍；
    /// 而 SuperIO 缺失（不认识的芯片）时 Motherboard 上的 EC 温度又是唯一来源，所以保留兜底。
    /// </remarks>
    private static IEnumerable<LhmSensorSnapshot> BoardSensors(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        string sensorType)
    {
        var superIo = snapshot
            .Where(s => KindIs(s.HardwareKind, KindSuperIo) && TypeIs(s.SensorType, sensorType))
            .ToList();

        if (superIo.Count > 0)
        {
            return superIo;
        }

        return snapshot.Where(s => KindIs(s.HardwareKind, KindMotherboard) && TypeIs(s.SensorType, sensorType));
    }

    // ── 内存 ──────────────────────────────────────────────────────────────────────────────

    private static void MapMemory(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used)
    {
        // 整机占用率：LHM 的 `TotalMemory` 硬件上有一个 `Memory`（Load，%）传感器。
        // 它在 DIMM 驱动加载失败时照样存在（走 GlobalMemoryStatusEx），因此这条与
        // "内存温度读不到"互不影响。
        var totalMemory = snapshot.Where(s =>
            KindIs(s.HardwareKind, KindMemory) &&
            TypeIs(s.SensorType, TypeLoad) &&
            string.Equals(s.HardwareName, HardwareTotalMemory, StringComparison.Ordinal));

        Emit(result, used, "mem.load.used", SensorKind.Load, UnitPercent, PickByName(totalMemory, "Memory"), at);

        // 容量（MB）：同一块 TotalMemory 硬件上的两个 Data 传感器，Used + Available = 总量。
        // 为什么不在 UI 侧用"使用率 × 猜测的总量"反推：那会在缺一侧读数时凭空造出总量，
        // 而"这台机器有多少内存"是用户一眼能核对的事实，猜错就是硬伤。
        var memoryData = snapshot
            .Where(s => KindIs(s.HardwareKind, KindMemory)
                        && TypeIs(s.SensorType, TypeData)
                        && string.Equals(s.HardwareName, HardwareTotalMemory, StringComparison.Ordinal))
            .ToList();

        var usedGb = PickByExactName(memoryData, "Memory Used")?.Value;
        var availableGb = PickByExactName(memoryData, "Memory Available")?.Value;

        // 有值才写 id：没有 TotalMemory 的 Data 传感器时不产出这两条（与 GPU 温度同一条规则——
        // 凭空多出来的 id 会让"本机型没有该项"变成"这一拍没读到"）。
        if (usedGb is { } usedValue && double.IsFinite(usedValue))
        {
            EmitValue(
                result, used, "mem.capacity.used", SensorKind.Memory, UnitMegabyte,
                GigabytesToMegabytes(usedValue), HardwareTotalMemory, at);
        }

        // 总量只在两侧都有值时产出：只拿到一侧时"总量"等于把已用当总量，读起来像"内存快满了"。
        double? totalMb = usedGb is { } u && availableGb is { } a && double.IsFinite(u) && double.IsFinite(a)
            ? GigabytesToMegabytes(u + a)
            : null;

        if (totalMb is { } totalValue)
        {
            EmitValue(result, used, "mem.capacity.total", SensorKind.Memory, UnitMegabyte, totalValue, HardwareTotalMemory, at);
        }

        var dimms = snapshot.Where(s => KindIs(s.HardwareKind, KindMemory) && TypeIs(s.SensorType, TypeTemperature));

        foreach (var (sensor, number) in Numbered(dimms))
        {
            Emit(result, used, $"mem.temperature.{number}", SensorKind.Temperature, UnitCelsius, sensor, at);
        }
    }

    // ── 存储 ──────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 每块盘各自产出温度、容量与读写通量：<c>i</c> 恒为<b>盘序</b>。
    /// 先按硬件名的稳定序，再按稳定实例 ID / 同名实例出现次序排列。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 有 <see cref="LhmSensorSnapshot.HardwareInstanceId"/> 时按实例分组；旧采集形状没有该字段，
    /// 只能利用同一型号每块盘都会重复出现的传感器名（例如两块盘各有 <c>Composite</c>、
    /// <c>Total Space</c> 和 <c>Read Rate</c>）把第 N 次出现归入第 N 块同名盘。
    /// 这不是物理盘的持久身份，但能避免把两块同型号盘合成一块，且不要求同一硬件的传感器在快照中连续。
    /// </para>
    /// <para>
    /// <b>为什么温度不再"只看有温度的那几块盘"</b>：三个 ID 前缀共用同一个 <c>i</c>，
    /// 它必须指同一块物理盘——否则存储页会把 A 盘的容量配 B 盘的温度显示。
    /// 因此盘序取"所有 Storage 硬件"的稳定序，缺某类传感器的盘只是不出对应读数（ID 留空洞），
    /// 而不是让后面的盘前移一位。
    /// </para>
    /// <para>
    /// <b>温度仍只取一条</b>：<c>Composite</c> 优先（NVMe 的"复合温度"是厂商定义的代表值），
    /// 没有则取盘内序号最小的那条。
    /// </para>
    /// <para>
    /// <b>容量与通量的单位换算</b>：LHM 的 <c>Total Space</c> / <c>Free Space</c> 是
    /// <c>SensorType.Data</c>，值以 GiB 计；<c>Read Rate</c> / <c>Write Rate</c> 是
    /// <c>SensorType.Throughput</c>，值以<b>字节/秒</b>计（见 LHM 0.9.6
    /// <c>StorageDevice.UpdatePerformanceSensors</c>）。协议契约的这两个 ID 用 MB / MB/s，
    /// 所以这里做一次显式换算，并把结果保留到 0.1——源数据本来就是 0.01 GiB 量级，
    /// 再往下写小数位是假精度。
    /// </para>
    /// </remarks>
    private static void MapStorage(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used)
    {
        var disks = new List<List<LhmSensorSnapshot>>();
        var namedDisks = snapshot
            .Where(s => KindIs(s.HardwareKind, KindStorage))
            .GroupBy(s => s.HardwareName, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        foreach (var namedDisk in namedDisks)
        {
            var identified = namedDisk
                .Where(s => !string.IsNullOrWhiteSpace(s.HardwareInstanceId))
                .GroupBy(s => s.HardwareInstanceId!, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal);

            foreach (var disk in identified)
            {
                disks.Add(disk.ToList());
            }

            SplitAnonymousStorageInstances(namedDisk, disks);
        }

        var diskIndex = 0;
        foreach (var disk in disks)
        {
            var index = diskIndex++;

            var composite = disk
                .Where(s => TypeIs(s.SensorType, TypeTemperature))
                .Where(s => s.SensorName.Contains("Composite", StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.SensorIndex)
                .ThenBy(s => s.SensorName, StringComparer.Ordinal)
                .FirstOrDefault();

            var temperature = composite ?? disk
                .Where(s => TypeIs(s.SensorType, TypeTemperature))
                .OrderBy(s => s.SensorIndex)
                .ThenBy(s => s.SensorName, StringComparer.Ordinal)
                .FirstOrDefault();

            Emit(result, used, $"storage.temperature.{index}", SensorKind.Temperature, UnitCelsius, temperature, at);

            var data = disk.Where(s => TypeIs(s.SensorType, TypeData)).ToList();
            var throughput = disk.Where(s => TypeIs(s.SensorType, TypeThroughput)).ToList();

            Emit(
                result, used, $"storage.capacity.total.{index}", SensorKind.Memory, UnitMegabyte,
                PickByName(data, "Total Space"), at, GigabytesToMegabytes);

            Emit(
                result, used, $"storage.capacity.free.{index}", SensorKind.Memory, UnitMegabyte,
                PickByName(data, "Free Space"), at, GigabytesToMegabytes);

            Emit(
                result, used, $"storage.throughput.read.{index}", SensorKind.Throughput, UnitMegabytePerSecond,
                PickByName(throughput, "Read Rate"), at, BytesPerSecondToMegabytesPerSecond);

            Emit(
                result, used, $"storage.throughput.write.{index}", SensorKind.Throughput, UnitMegabytePerSecond,
                PickByName(throughput, "Write Rate"), at, BytesPerSecondToMegabytesPerSecond);
        }
    }

    /// <summary>
    /// 旧快照没有实例 ID：按 (类型, 传感器名) 的重复次数拆分同名硬件。
    /// 只使用传感器名而不是 SensorIndex，兼容同型号两块盘各自从 0 编号或使用不同编号的情况。
    /// </summary>
    private static void SplitAnonymousStorageInstances(
        IEnumerable<LhmSensorSnapshot> sensors,
        List<List<LhmSensorSnapshot>> disks)
    {
        var anonymous = sensors
            .Where(s => string.IsNullOrWhiteSpace(s.HardwareInstanceId))
            .ToList();
        if (anonymous.Count == 0)
        {
            return;
        }

        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sensor in anonymous)
        {
            var signature = $"{sensor.SensorType}\u001f{sensor.SensorName}";
            totals[signature] = totals.GetValueOrDefault(signature) + 1;
        }

        // 只有一块盘时所有签名各出现一次。同名盘数量取重复次数最大值，避免把不同盘
        // 的同一类传感器（Total Space、Read Rate……）重新并回一个 GroupBy。
        var instanceCount = Math.Max(1, totals.Values.DefaultIfEmpty(0).Max());
        var instances = Enumerable.Range(0, instanceCount).Select(_ => new List<LhmSensorSnapshot>()).ToList();
        var occurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var sensor in anonymous)
        {
            var signature = $"{sensor.SensorType}\u001f{sensor.SensorName}";
            var occurrence = occurrences.GetValueOrDefault(signature);
            occurrences[signature] = occurrence + 1;
            instances[Math.Min(occurrence, instanceCount - 1)].Add(sensor);
        }

        disks.AddRange(instances);
    }

    // ── GPU ───────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 遍历<b>全部</b> GPU 硬件，按硬件名摘要键产出占用/显存/温度/功率（SDS §3.2）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>不再只挑首选卡</b>：外接卡是用户明确要看的（缺陷 #3），只映射一张卡会让 7600M
    /// 在 GPU 页上根本不存在。旧 id（<c>gpu.load.d3d</c> / <c>gpu.memory.used</c>）另行写出，
    /// 仍指向主显，且保持原来的 <see cref="PickByName"/> 语义——旧客户端只认它们。
    /// </para>
    /// <para>
    /// <b>温度/功率「有才产出」</b>：890M 实测没有这两类传感器，产出空读数会让 GPU 页渲染
    /// 一行永远在等的「读取中…」。这里只在传感器<b>存在</b>时写 id，值是否为空由
    /// <see cref="Emit"/> 的常规规则处理（存在但本拍无值 → null + 陈旧）。
    /// </para>
    /// <para>
    /// <b>显存两项是 MB 原值</b>：<c>GPU Memory Used</c> / <c>D3D Dedicated Memory Total</c> 在 LHM 里
    /// 是 <c>SmallData</c>，单位已是 MB；走 <c>Data</c>（GiB）×1024 的分支会放大 1024 倍。
    /// </para>
    /// </remarks>
    private static void MapGpu(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used,
        IReadOnlyList<GpuThermalSample>? gpuThermals)
    {
        var gpus = snapshot
            .Where(s => s.HardwareKind.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase))
            .GroupBy(s => (Name: s.HardwareName, Instance: s.HardwareInstanceId ?? ""))
            .OrderBy(g => g.Key.Name, StringComparer.Ordinal).ThenBy(g => g.Key.Instance, StringComparer.Ordinal)
            .ToList();

        if (gpus.Count == 0)
        {
            return;
        }

        MapLegacyGpu(snapshot, at, result, used);

        var issuedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gpu in gpus)
        {
            var key = GpuKey(gpu.Key.Name, issuedKeys);
            var sensors = gpu.ToList();
            // Name-only WDDM samples cannot disambiguate two identical GPUs.
            var thermal = gpus.Count(g => CanonicalGpuName(g.Key.Name) == CanonicalGpuName(gpu.Key.Name)) == 1
                ? FindThermal(gpuThermals, gpu.Key.Name) : null;
            var smallData = sensors.Where(s => TypeIs(s.SensorType, TypeSmallData)).ToList();

            Emit(
                result, used, $"gpu.{key}.load", SensorKind.Load, UnitPercent,
                PickByExactName(sensors.Where(s => TypeIs(s.SensorType, TypeLoad)), "D3D 3D")
                    ?? PickByExactName(sensors.Where(s => TypeIs(s.SensorType, TypeLoad)), "GPU Core"), at);

            // 优先聚合项 `GPU Memory Used`；个别驱动/LHM 版本只有 D3D 分项，兜底到它，
            // 否则新 key 的"已用"会一直缺（旧 id 还有值，看起来像新 id 写错了）。
            Emit(
                result, used, $"gpu.{key}.memory.used", SensorKind.Memory, UnitMegabyte,
                PickByExactName(smallData, "GPU Memory Used")
                    ?? PickByExactName(smallData, "D3D Dedicated Memory Used"), at);

            Emit(
                result, used, $"gpu.{key}.memory.total", SensorKind.Memory, UnitMegabyte,
                PickByExactName(smallData, "D3D Dedicated Memory Total"), at);

            // 首个 Temperature/Power：实测同一硬件下可能有多条（如 GPU Core 与 GPU Hot Spot），
            // 规格只承诺「该卡有一个代表值」，按 SensorIndex 稳定序取第一条，不挑名字。
            //
            // LHM 没有温度（本机两张 AMD 卡都是这种形态）时，回填 WDDM 的系统层读数：
            // 任务管理器的 GPU 温度就来自这条内核接口。按型号规范化后匹配（同一套
            // CanonicalGpuName：小写、去 (TM)/(R)、只留字母数字），匹配不上就不补——
            // 宁可没有，也不把 A 卡的温度写到 B 卡上。
            var lhmTemperature = PickFirst(sensors.Where(s => TypeIs(s.SensorType, TypeTemperature)));
            if (lhmTemperature is { Value: { } lhmValue } && double.IsFinite(lhmValue))
            {
                Emit(
                    result, used, $"gpu.{key}.temperature", SensorKind.Temperature, UnitCelsius,
                    lhmTemperature, at);
            }
            else if (thermal?.TemperatureC is { } wddmTemperature)
            {
                // 只有系统层确实给出读数才补这条 id：没有来源时不产出（不猜、不画空卡），
                // 与"本机型没有这个传感器"的既有语义保持一致。
                EmitValue(
                    result, used, $"gpu.{key}.temperature", SensorKind.Temperature, UnitCelsius,
                    wddmTemperature, gpu.Key.Name, at);
            }

            Emit(
                result, used, $"gpu.{key}.power", SensorKind.Power, UnitWatt,
                PickFirst(sensors.Where(s => TypeIs(s.SensorType, TypePower))), at);

            // 2026-12-03：显存频率。LHM 的 AmdGpu 节点不产 Clock（204 的 780M 实测），
            // 用 WDDM ADAPTERPERFDATA 的 MemoryFrequency（N 卡优先 NVML）回填；读不到（0/缺席）不产出。
            if (thermal?.MemoryFrequencyMhz is { } wddmMemMhz)
            {
                EmitValue(
                    result, used, $"gpu.{key}.clock.memory", SensorKind.Clock, UnitMegahertz,
                    wddmMemMhz, gpu.Key.Name, at);
            }

            // 2026-12-03：核心频率。仅 NVIDIA NVML 提供（204 的 3060 实测 210 MHz）；
            // A 卡无来源（ADLX 无 C 导出、D3DKMT node 0xC000000D），缺席不产出。
            if (thermal?.CoreClockMhz is { } coreMhz)
            {
                EmitValue(
                    result, used, $"gpu.{key}.clock.core", SensorKind.Clock, UnitMegahertz,
                    coreMhz, gpu.Key.Name, at);
            }
        }
    }

    /// <summary>按规范化型号找系统层热数据（匹配不上返回 <c>null</c>）。</summary>
    private static GpuThermalSample? FindThermal(
        IReadOnlyList<GpuThermalSample>? thermals,
        string hardwareName)
    {
        if (thermals is null || thermals.Count == 0)
        {
            return null;
        }

        var want = CanonicalGpuName(hardwareName);
        GpuThermalSample? match = null;
        foreach (var thermal in thermals)
        {
            if (CanonicalGpuName(thermal.Name) != want) continue;
            if (match.HasValue) return null;
            match = thermal;
        }
        return match;
    }

    private static void EmitValue(
        List<SensorReading> result,
        HashSet<string> used,
        string id,
        SensorKind kind,
        string unit,
        double? rawValue,
        string sourceName,
        DateTimeOffset at)
    {
        if (!used.Add(id))
        {
            return;
        }

        var (value, state, error) = Normalize(rawValue);
        result.Add(new SensorReading(new SensorId(id), kind, value, unit, at, state, error, sourceName));
    }

    /// <summary>
    /// 旧协议 id（无摘要键）：<c>gpu.load.d3d</c> / <c>gpu.memory.used</c>，仍指向主显。
    /// </summary>
    /// <remarks>
    /// <b>必须保持 <see cref="PickByName"/> 的 Contains 语义</b>：<c>gpu.load.d3d</c> 靠 <c>D3D</c>
    /// 命中 <c>D3D 3D</c>，<c>gpu.memory.used</c> 靠 <c>Dedicated</c> 命中
    /// <c>D3D Dedicated Memory Used</c>。改成精确匹配会让旧 UI 的两张卡同时掉数据（SDS §3.2）。
    /// </remarks>
    private static void MapLegacyGpu(
        IReadOnlyList<LhmSensorSnapshot> snapshot,
        DateTimeOffset at,
        List<SensorReading> result,
        HashSet<string> used)
    {
        var gpu = PreferredGpu(snapshot);
        if (gpu.Count == 0 || gpu.Select(s => s.HardwareInstanceId).Distinct().Skip(1).Any())
        {
            return;
        }

        var d3d = PickByName(gpu.Where(s => TypeIs(s.SensorType, TypeLoad)), "D3D");
        Emit(result, used, "gpu.load.d3d", SensorKind.Load, UnitPercent, d3d, at);

        // 显存「已用」：SmallData 里的内存项优先取 Dedicated（独显/核显的本地显存），
        // 其次才是任何含 Memory 的项；共享内存不是「显存已用」的语义。
        var memory = PickByName(gpu.Where(s => TypeIs(s.SensorType, TypeSmallData)), "Dedicated", "Memory");
        Emit(result, used, "gpu.memory.used", SensorKind.Memory, UnitMegabyte, memory, at);
    }

    /// <summary>
    /// 生成一块 GPU 的稳定键：硬件名规范化后的 FNV-1a 32 位小写 hex；键已存在时追加 <c>-2</c>/<c>-3</c>。
    /// </summary>
    /// <remarks>
    /// <b>不用序号</b>：序号是枚举顺序，插拔外接卡会让后面的卡整体前移，于是这张卡的读数
    /// 会挂到那张卡的卡片上（SDS §3.2）。名字摘要只随名字变，拔卡不会让别的卡改键。
    /// 后缀用于「同一块卡被 LHM 暴露两次」：没有它，<see cref="Emit"/> 的去重会把第二张直接丢掉。
    /// </remarks>
    private static string GpuKey(string hardwareName, HashSet<string> issuedKeys)
    {
        var baseKey = Fnv1a32(CanonicalGpuName(hardwareName));
        if (issuedKeys.Add(baseKey))
        {
            return baseKey;
        }

        var duplicate = 1;
        string key;
        do
        {
            duplicate++;
            key = baseKey + "-" + duplicate.ToString(CultureInfo.InvariantCulture);
        }
        while (!issuedKeys.Add(key));

        return key;
    }

    /// <summary>GPU 键的规范化：小写、去 <c>(tm)</c>/<c>(r)</c>、只留 <c>[a-z0-9]</c>。</summary>
    /// <remarks>
    /// 去商标记号必须在字符过滤<b>之前</b>：只过滤非字母数字会把 <c>(R)</c> 里的 <c>r</c> 留下，
    /// 同一块卡在写了 <c>(R)</c> 与没写 <c>(R)</c> 的两版 LHM 下就会得到两个不同的键。
    /// </remarks>
    private static string CanonicalGpuName(string name)
    {
        var lowered = name
            .ToLowerInvariant()
            .Replace("(tm)", string.Empty, StringComparison.Ordinal)
            .Replace("(r)", string.Empty, StringComparison.Ordinal);

        return string.Concat(lowered.Where(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9')));
    }

    /// <summary>FNV-1a 32 位，输出小写 8 位 hex。</summary>
    /// <remarks>
    /// 输入已规范化为纯 ASCII，因此按 <c>char</c> 累加与按 UTF-8 字节累加等价。
    /// 键是跨进程的归因键（UI 用它把读数配到卡片），换算法必须两端口径一起改，否则会认错卡。
    /// </remarks>
    private static string Fnv1a32(string text)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        foreach (var c in text)
        {
            hash ^= c;
            hash *= prime;
        }

        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 多 GPU 时选一个：优先 <c>GpuAmd</c>（本产品目标机），否则按硬件名取稳定序的第一个。
    /// </summary>
    private static List<LhmSensorSnapshot> PreferredGpu(IReadOnlyList<LhmSensorSnapshot> snapshot)
    {
        var gpu = snapshot
            .Where(s => s.HardwareKind.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (gpu.Count == 0)
        {
            return gpu;
        }

        var amd = gpu.Where(s => KindIs(s.HardwareKind, KindGpuAmd)).ToList();
        var candidates = amd.Count > 0 ? amd : gpu;

        var hardwareName = candidates
            .Select(s => s.HardwareName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .First();

        return candidates
            .Where(s => string.Equals(s.HardwareName, hardwareName, StringComparison.Ordinal))
            .ToList();
    }

    // ── 通用工具 ───────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 按名字里的关键词取一条，关键词按 <b>先后顺序</b> 定优先级（前面的优先）。
    /// </summary>
    /// <remarks>
    /// <b>Contains 语义是既定契约的一部分，不要为了「更精确」改掉它</b>：旧 id 全都依赖它
    /// （<c>Package</c> 缺失时靠 <c>Tctl</c> 兜底、<c>D3D</c> 命中 <c>D3D 3D</c>、
    /// <c>Dedicated</c> 命中 <c>D3D Dedicated Memory Used</c>）。新 id 请用
    /// <see cref="PickByExactName"/>（SDS §3.2）。
    /// </remarks>
    private static LhmSensorSnapshot? PickByName(IEnumerable<LhmSensorSnapshot> sensors, params string[] tokens)
    {
        var ordered = Ordered(sensors);

        foreach (var token in tokens)
        {
            var hit = ordered.FirstOrDefault(
                s => s.SensorName.Contains(token, StringComparison.OrdinalIgnoreCase));

            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>
    /// 按名字<b>完全相等</b>取一条，名字按先后顺序定优先级（用于别名集合，例如 Intel 的 <c>CPU Core #N</c>）。
    /// </summary>
    /// <remarks>
    /// <b>只有新 id 可以用它</b>：<c>Cores (Average)</c> 与 <c>Core #1</c> 在 Contains 下会错配到
    /// <c>Cores (Average Effective)</c> 与 <c>Core #10</c>，那是本轮两个真实缺陷（SDS §3.2）。
    /// </remarks>
    private static LhmSensorSnapshot? PickByExactName(IEnumerable<LhmSensorSnapshot> sensors, params string[] names)
    {
        var ordered = Ordered(sensors);

        foreach (var name in names)
        {
            var hit = ordered.FirstOrDefault(
                s => string.Equals(s.SensorName, name, StringComparison.OrdinalIgnoreCase));

            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    /// <summary>取稳定序里的第一条（「该硬件下首个 Temperature/Power」的判据）。</summary>
    private static LhmSensorSnapshot? PickFirst(IEnumerable<LhmSensorSnapshot> sensors) =>
        Ordered(sensors).FirstOrDefault();

    /// <summary>稳定序：先 <see cref="LhmSensorSnapshot.SensorIndex"/>，再名字（序数比较）。</summary>
    /// <remarks>
    /// 所有「取一条」的规则都经这里排序：LHM 的枚举顺序不做承诺，同一台机器两次启动可能不同。
    /// </remarks>
    private static List<LhmSensorSnapshot> Ordered(IEnumerable<LhmSensorSnapshot> sensors) =>
        sensors
            .OrderBy(s => s.SensorIndex)
            .ThenBy(s => s.SensorName, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// 给一组同类传感器编号：<b>名字里的通道号优先</b>（<c>Fan #2</c> → 2），冲突或无编号时取最小空位。
    /// </summary>
    /// <remarks>
    /// 为什么优先用名字里的号而不是「排序后的位置」：LHM 的 <c>Fan #N</c> / <c>Temperature #N</c> /
    /// <c>DIMM #N</c> 里的 N 是<b>硬件通道号</b>，它与 <c>Control</c> 通道号存在实测不对称
    /// （目标机是 Fan #2/#3 对 Control #1..#4）。用位置编号会把这条信息抹平，
    /// 也让 「fan.rpm.2 是哪个通道」这种问题在日志里无法回答。
    /// 排序（<see cref="LhmSensorSnapshot.SensorIndex"/> 再按名字）保证结果确定；<c>used</c> 保证不撞键。
    /// </remarks>
    private static IEnumerable<(LhmSensorSnapshot Sensor, int Number)> Numbered(
        IEnumerable<LhmSensorSnapshot> sensors)
    {
        var used = new HashSet<int>();

        foreach (var sensor in sensors
                     .OrderBy(s => s.SensorIndex)
                     .ThenBy(s => s.SensorName, StringComparer.Ordinal))
        {
            var preferred = TrailingNumber(sensor.SensorName);
            var number = preferred is int value && !used.Contains(value) ? value : LowestFree(used);

            used.Add(number);
            yield return (sensor, number);
        }
    }

    /// <summary>取名字末尾的十进制数字（<c>Fan #2</c> → 2，<c>DIMM #0</c> → 0）；没有则 <c>null</c>。</summary>
    private static int? TrailingNumber(string name)
    {
        var end = name.Length;
        var start = end;
        while (start > 0 && char.IsAsciiDigit(name[start - 1]))
        {
            start--;
        }

        if (start == end)
        {
            return null;
        }

        return int.TryParse(
            name.AsSpan(start, end - start),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static int LowestFree(HashSet<int> used)
    {
        var candidate = 0;
        while (used.Contains(candidate))
        {
            candidate++;
        }

        return candidate;
    }

    /// <summary>
    /// 写出一条读数。重复 ID 保留首条并跳过后续——快照病态时宁可少一条，也不抛异常打断整帧
    /// （SDS §10：适配器异常不得穿透采样循环）。
    /// </summary>
    /// <remarks>
    /// <see cref="SensorReading.Hardware"/> 取该传感器所属硬件名：它是「这条读数属于哪块硬件」的
    /// 唯一来源，保留层靠它判断硬件是否还在（SDS §3.1 规则 5）。
    /// </remarks>
    private static void Emit(
        List<SensorReading> result,
        HashSet<string> used,
        string id,
        SensorKind kind,
        string unit,
        LhmSensorSnapshot? sensor,
        DateTimeOffset at)
    {
        Emit(result, used, id, kind, unit, sensor, at, static value => value);
    }

    /// <summary>
    /// 写出一条读数，数值先经 <paramref name="project"/> 换算（单位/精度），其余规则同上。
    /// </summary>
    /// <remarks>
    /// 换算放在写盘之前、<see cref="Normalize"/> 之前：坏值（<c>null</c>/<c>NaN</c>）经换算仍是坏值，
    /// 于是"读不到"不会被换算成一个有效数值（例如把 <c>null</c> 当成 0 GB 再乘出 0 MB）。
    /// </remarks>
    private static void Emit(
        List<SensorReading> result,
        HashSet<string> used,
        string id,
        SensorKind kind,
        string unit,
        LhmSensorSnapshot? sensor,
        DateTimeOffset at,
        Func<double, double> project)
    {
        // sensor == null ⇒ 该 ID 在这台机器上没有来源：不产出（不是产出 0）。
        if (sensor is null || !used.Add(id))
        {
            return;
        }

        var (value, state, error) = Normalize(sensor.Value is { } raw ? project(raw) : null);
        result.Add(new SensorReading(new SensorId(id), kind, value, unit, at, state, error, sensor.HardwareName));
    }

    /// <summary>GiB（LHM <c>SensorType.Data</c>）→ MB，保留一位小数。</summary>
    private static double GigabytesToMegabytes(double gigabytes) =>
        Math.Round(gigabytes * MegabytePerGigabyte, 1, MidpointRounding.AwayFromZero);

    /// <summary>字节/秒（LHM <c>SensorType.Throughput</c>）→ MB/s，保留一位小数。</summary>
    private static double BytesPerSecondToMegabytesPerSecond(double bytesPerSecond) =>
        Math.Round(bytesPerSecond / MegabytePerSecondInBytes, 1, MidpointRounding.AwayFromZero);

    /// <summary>
    /// <c>null</c> / <c>NaN</c> / <c>Infinity</c> 一律收敛为 <c>null</c> + <see cref="CapabilityState.UnavailableStale"/>（SDS §3.3 规则 4）。
    /// </summary>
    private static (double? Value, CapabilityState State, ErrorCode Error) Normalize(double? raw)
    {
        if (raw is not double value || double.IsNaN(value) || double.IsInfinity(value))
        {
            return (null, CapabilityState.UnavailableStale, ErrorCode.Stale);
        }

        return (value, CapabilityState.Supported, ErrorCode.Ok);
    }

    private static bool KindIs(string hardwareKind, string expected) =>
        string.Equals(hardwareKind, expected, StringComparison.OrdinalIgnoreCase);

    private static bool TypeIs(string sensorType, string expected) =>
        string.Equals(sensorType, expected, StringComparison.OrdinalIgnoreCase);
}

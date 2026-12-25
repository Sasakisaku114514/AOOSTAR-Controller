using System.Globalization;
using System.Diagnostics.CodeAnalysis;

using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Domain.Power;

/// <summary>
/// 一个 SKU（+ 固件版本 + CPUID 型号）的功耗白名单：硬夹与三档预设（SDS §8.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不持久化、也不从硬件读</b>：这份表是<b>我方对"哪些值可以写"的承诺</b>，
/// 只能随产品发布，不能由现场进程改写（否则一次误配置就能写出 90 W）。
/// 因此它是编译期常量目录 <see cref="Catalog"/>，运行时只做只读查找。
/// </para>
/// <para>
/// <b>BIOS 为什么参与匹配</b>：SMU 的基线随 BIOS 版本变化，"能不能写、写进去是不是这个数"
/// 必须按<b>实测过的固件版本</b>认。未实测的 BIOS 版本一律解析失败 → 上层只读，
/// 与 SDS #96「未实测一律 NotSupported」同一条纪律。
/// 该字段用 <c>init</c> 属性承载而不是位置参数，是为了保持规格给定的四参数构造形状。
/// </para>
/// </remarks>
public sealed record PowerDefaults
{
    /// <summary>硬夹下界默认值（W）。三档所有分量都不得低于它。</summary>
    /// <remarks>
    /// <b>单一来源</b>：<c>SmuPowerLimitProvider.HardMinW</c> 与 <see cref="Catalog"/> 都引用本常量，
    /// 不在别处重复字面量。M10-1 曾放宽到 15（静音档 15/20/18 要能过）；M10-4 三档单值化后
    /// 最低分量回到 30（安静 STAPM），硬夹随之收回 30——自定义输入的下界与它恰齐
    /// （<see cref="WithinClamp"/> 用 <c>&gt;=</c> 放行边界值）。
    /// </remarks>
    public const double DefaultHardMinW = 30.0;

    /// <summary>硬夹上界默认值（W，SDS §8.2）。三档所有分量都不得高于它。</summary>
    public const double DefaultHardMaxW = 70.0;

    /// <summary>创建一条白名单并自检（配置错误在装配期就炸，不留到写硬件时）。</summary>
    /// <exception cref="ArgumentException">
    /// SKU 为空、硬夹非法、预设为空，或有预设分量越出硬夹——越夹的目录行永远写不进去，
    /// 留着只会让 UI 画出三个点了就报错的按钮。
    /// </exception>
    public PowerDefaults(string skuPattern, double hardMinW, double hardMaxW, IReadOnlyList<PowerPreset> presets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skuPattern);
        ArgumentNullException.ThrowIfNull(presets);

        if (!(double.IsFinite(hardMinW) && double.IsFinite(hardMaxW) && hardMinW < hardMaxW))
        {
            throw new ArgumentException($"硬夹非法：[{hardMinW}, {hardMaxW}]", nameof(hardMinW));
        }

        if (presets.Count == 0)
        {
            throw new ArgumentException("白名单至少要有一档预设，否则该 SKU 永远没有可写目标。", nameof(presets));
        }

        foreach (var preset in presets)
        {
            ArgumentNullException.ThrowIfNull(preset);

            if (!WithinClamp(preset, hardMinW, hardMaxW))
            {
                throw new ArgumentException(
                    $"预设 {preset.DisplayName}（{preset.StapmW}/{preset.PptSlowW}/{preset.PptFastW} W）越出硬夹 " +
                    $"[{hardMinW}, {hardMaxW}]：服务层会拒写，这条目录行是死配置。",
                    nameof(presets));
            }
        }

        SkuPattern = skuPattern;
        HardMinW = hardMinW;
        HardMaxW = hardMaxW;
        Presets = presets;
    }

    /// <summary>SKU 匹配串（大小写不敏感、按子串匹配；370 用 <c>G-FLIP</c>，即 <c>Win32_BaseBoard.Product</c> 原串）。</summary>
    public string SkuPattern { get; }

    /// <summary>该行 BIOS 匹配串（点分段前缀匹配，例如 <c>1.28</c> 命中 <c>1.28.0</c>）。空串 = 不限 BIOS。</summary>
    public string BiosPattern { get; init; } = string.Empty;

    /// <summary>实测 CPU 的 AMD Family（CPUID leaf 1 / EAX[27:20]）；目录行必须显式声明。</summary>
    public uint CpuFamily { get; init; } = uint.MaxValue;

    /// <summary>实测 CPU 的 AMD Model（CPUID leaf 1 / EAX[19:4]）；目录行必须显式声明。</summary>
    public uint CpuModel { get; init; } = uint.MaxValue;

    /// <summary>
    /// 该行要求的 CPU 型号串（忽略大小写包含匹配，如 <c>7735U</c>）；空串 = 不限。
    /// </summary>
    /// <remarks>
    /// 2026-12-03：7735U 与 6850H 同 CPUID（0x19/0x44），只能靠型号串区分。
    /// 带本模式的行必须排在通用行之前（首个命中即返回）。
    /// </remarks>
    public string CpuNamePattern { get; init; } = string.Empty;

    /// <summary>硬夹下界（W）。</summary>
    public double HardMinW { get; }

    /// <summary>硬夹上界（W）。</summary>
    public double HardMaxW { get; }

    public double? SustainedMaxW { get; init; }
    public bool IsGt37 => SkuPattern == "GT37";
    public bool IsNex395 => CpuFamily == 0x1A && CpuModel == 0x70 && SkuPattern == "NEX";

    // NEX exposes separate sustained and burst ceilings. A single slider controls the burst ceiling.
    public PowerLimitTarget ResolveCustomTarget(PowerLimitTarget target)
    {
        if (SustainedMaxW is { } cap && target.PptFastW is { } watts && watts > cap
            && target.StapmW == watts && target.PptSlowW == watts)
            return new PowerLimitTarget(cap, watts, cap);
        return target;
    }

    /// <summary>该 SKU 的三档预设（只读）。</summary>
    public IReadOnlyList<PowerPreset> Presets { get; }

    /// <summary>7735U 行硬夹下界（W）：28 W 级，低于全局 30 W 下界。</summary>
    /// <remarks>7735U 三档 15/20/25、20/25/28、25/28/35 最初按保守值设定。发布说明记录了逐档写入和读回。</remarks>
    public const double HardMin7735U = 10.0;

    /// <summary>7735U 行硬夹上界（W）。</summary>
    public const double HardMax7735U = 35.0;

    /// <summary>
    /// 7735U 专属三档。发布说明记录了逐档写入和读回，长期散热表现仍需按机型验证。
    /// </summary>
    /// <remarks>
    /// 用户 2026-12-03 裁决的例外：7735U 是 28 W 级，套 370 的 45/54/65 会推爆。
    /// 值与档位带均为裁决常量（非按比例推算），真机到位后按实测校正。
    /// </remarks>
    private static IReadOnlyList<PowerPreset> Presets7735U { get; } = new[]
    {
        new PowerPreset(PowerModeKind.Quiet, "安静", 15.0, 20.0, 25.0) { BandOverride = (12.0, 27.0) },
        new PowerPreset(PowerModeKind.Balanced, "平衡", 20.0, 25.0, 28.0) { BandOverride = (18.0, 31.0) },
        new PowerPreset(PowerModeKind.Performance, "性能", 25.0, 28.0, 35.0) { BandOverride = (22.0, 38.0) },
    };

    /// <summary>
    /// 白名单目录（SDS §8.2 / #103 / A-8）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>新增 SKU <u>必须</u>先在 370（SYSTEM 权限）实测 CPU 身份、BIOS 串与三档封顶</b>，否则不得加入本目录。
    /// 这不是流程洁癖：目录行是"我方为这台机器的散热与保修负责"的凭据，一行未实测的配置
    /// 就等于放行一次没人验证过的 SMU 写入，而写入是不可回滚地改变硬件功耗状态的动作。
    /// </para>
    /// <para>
    /// <b>为什么只剩 <c>G-FLIP</c> 一条</b>：首版还带一条 <c>HCAIMAX-MI2 / BIOS 1.03</c>，
    /// 它的三档值是按 395 抄来的、<b>从未在 370 上验证过</b>（#103：395 禁止任何真实 SMU 写试验，
    /// 结论不可迁移到 370）。留着它 = 放行未验证写入，故删除；395 若将来要支持，
    /// 只能按同一纪律重新实测后再加行。
    /// </para>
    /// <para>
    /// <b>SKU pattern 为什么是 <c>G-FLIP</c> 而不是 <c>TianBei G-FLIP</c></b>：370 实测
    /// <c>Win32_BaseBoard.Product</c> 就是 <c>G-FLIP</c>（Manufacturer 在另一个属性里，不参与拼接）。
    /// 拼上前缀会让匹配永远 miss → 功耗页永久只读，而这种"看起来配了白名单却完全不可用"
    /// 的故障在日志里只表现为"未知 SKU"。
    /// </para>
    /// <para>
    /// <b>顺序即优先级</b>（首个命中即返回）：将来加入形如 <c>G-FLIP Pro</c> 的行时，
    /// 必须把更长的模式排在前面，否则 <c>G-FLIP</c> 会先截胡。
    /// </para>
    /// </remarks>
    /// <summary>
    /// 三档共用的预设实例（值见 <see cref="PowerPreset"/> 常量，来源为厂商书面口径 + 370 实测）。
    /// </summary>
    /// <remarks>
    /// <b>必须声明在 <see cref="Catalog"/> 之前</b>：静态属性初始化器<b>按声明顺序</b>执行，
    /// 写在后面会让 <see cref="Catalog"/> 构造时读到 <c>null</c>（首版就是这样：编译期 nullable 先报，
    /// 修成非空后运行期才炸）。这类顺序依赖在静态初始化里无编译期保护，只能靠位置表达。
    /// </remarks>
    private static IReadOnlyList<PowerPreset> SharedPresets { get; } = new[]
    {
        PowerPreset.Quiet,
        PowerPreset.Balanced,
        PowerPreset.Performance,
    };

    public static IReadOnlyList<PowerDefaults> Catalog { get; } = new PowerDefaults[]
    {
        new("GT37", 30, 54, new[]
        {
            new PowerPreset(PowerModeKind.Quiet, "安静", 35, 35, 35) { BandOverride = (34, 36) },
            new PowerPreset(PowerModeKind.Balanced, "平衡", 45, 45, 45) { BandOverride = (44, 46) },
            new PowerPreset(PowerModeKind.Performance, "性能", 54, 54, 54) { BandOverride = (53, 54) },
        }) { CpuFamily = 0x1A, CpuModel = 0x24, CpuNamePattern = "HX370" },
        new("WORK", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
            { CpuFamily = 0x19, CpuModel = 0x74, CpuNamePattern = "H255" },
        new("WORK", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
            { CpuFamily = 0x19, CpuModel = 0x75, CpuNamePattern = "H255" },
        new("GEM12", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
            { CpuFamily = 0x19, CpuModel = 0x74, CpuNamePattern = "8845HS" },
        new("GEM12", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
            { CpuFamily = 0x19, CpuModel = 0x75, CpuNamePattern = "8845HS" },
        new("G-FLIP", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
            { CpuFamily = 0x19, CpuModel = 0x74, CpuNamePattern = "8745HS" },
        new("MACO", HardMin7735U, HardMax7735U, Presets7735U)
            { CpuFamily = 0x19, CpuModel = 0x44, CpuNamePattern = "7735U" },
        new("NEX", 40, 140, new[]
        {
            new PowerPreset(PowerModeKind.Quiet, "安静", 55, 65, 80) { BandOverride = (40, 80) },
            new PowerPreset(PowerModeKind.Balanced, "平衡", 85, 95, 110) { BandOverride = (80, 110) },
            new PowerPreset(PowerModeKind.Performance, "性能", 120, 120, 140) { BandOverride = (110, 140) },
        })
        {
            CpuFamily = 0x1A, CpuModel = 0x70, CpuNamePattern = "Ryzen AI Max+ 395",
            BiosPattern = "1.02", SustainedMaxW = 120,
        },
        // 370 实测：Win32_BaseBoard.Product = "G-FLIP"，BIOS 1.28（见 docs/impl/m7-hw-baseline.md）。
        new("G-FLIP", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
        {
            BiosPattern = "1.28",
            CpuFamily = 0x1A,
            CpuModel = 0x24,
        },

        // 2026-12-04 用户裁决：HX470 是 Zen5，MACO 系列放开 Zen5 的 BIOS 1.28 锁。
        // 370 的 G-FLIP+BIOS1.28 实测行保留在上（精确匹配优先），本行只放行 MACO SKU 的 Zen5。
        // 不放宽 G-FLIP 的 BIOS 约束——那是 370 唯一实测组合，锁住是安全证据。

        new("MACO", DefaultHardMinW, DefaultHardMaxW, SharedPresets)

        {

            BiosPattern = string.Empty,

            CpuFamily = 0x1A,

            CpuModel = 0x24,   // Zen5 Strix（HX470）

        },


        // ── Zen4 APU（2026-11-25 用户裁决：全面适配，逐台实测后续修正）───────────────
        // 为什么能共用 370 的三档参数：功耗墙三件套的 SMU 消息号在同一 case 组
        // （RyzenAdj lib/api.c：Phoenix/Hawk Point/Rembrandt/Cezanne/Strix 同为 0x14/0x15/0x16，
        // STAPM 失败回退 PSMU 0x31），产品侧常量与之一致。
        // 为什么不锁 BIOS：这些机型的 BIOS 版本各异且尚未逐台实测，硬凑一个值等于编造证据；
        // 安全性由 SmuPowerLimitProvider 的"写后读回 + 不一致回滚 + 封印"兜底。
        // 7735U 不共用这三档：它是 28 W 级，套 45/54/65 会推爆（改由上方 7735U 专属行处理）。
        // 2026-12-04 用户裁决：G-FLIP 的 Zen4 按 8945HS 适配即可——
        // 只保留 204 真机实测的 Hawk Point 0x19/0x75，按资料推的 Phoenix 0x19/0x74 不再单独放行。
        // 真机若是 Phoenix 会 fail-closed 只读（安全降级），不猜未实测的 CPUID。
        new("G-FLIP", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
        {
            BiosPattern = string.Empty,
            CpuFamily = 0x19,
            CpuModel = 0x75,   // Hawk Point（204 = Ryzen 9 PRO 8945HS 实测）
        },
        // 2026-12-03：7735U 专属行，必须排在通用 Rembrandt(0x44) 之前（首个命中即返回）。
        // 28 W 级的三档 15/20/25、20/25/28、25/28/35 最初按保守值设定。发布说明记录了逐档写入和读回。
        // 初始 SKU/CPUID 使用 G-FLIP/0x19/0x44。SKU 未命中时可按 CPUID 和型号串匹配专属行。
        new("G-FLIP", HardMin7735U, HardMax7735U, Presets7735U)
        {
            BiosPattern = string.Empty,
            CpuFamily = 0x19,
            CpuModel = 0x44,
            CpuNamePattern = "7735U",
        },
        // 2026-12-04 用户裁决：MACO 系列按表格全面适配。
        // Zen3+ = 6850H/7735U（上方专属行），其余 CPU 按 Zen4/Zen5 家族放行，
        // H255 / Pro8845HS / Pro8945HS 走 Zen4（Phoenix 0x74 / Hawk Point 0x75）。
        // 不写死型号串：表格只给型号名、未给这些 CPU 的 CPUID 证据，故按家族 model 放行，
        // 安全性由写后读回 + 回滚 + 封印兜底（与 G-FLIP Zen4 行同口径）。
        new("MACO", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
        {
            BiosPattern = string.Empty,
            CpuFamily = 0x19,
            CpuModel = 0x74,   // Phoenix（H255）
        },
        new("MACO", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
        {
            BiosPattern = string.Empty,
            CpuFamily = 0x19,
            CpuModel = 0x75,   // Hawk Point（Pro8845HS / Pro8945HS）
        },
        // 2026-12-04：245 真机实测 6850H 的 SMBIOS Product = MACO（不是 G-FLIP）。
        // 只放行 MACO + Rembrandt CPUID；不能把通用行改成空 SKU（会让未知 SKU 也命中，
        // 打红 12 条安全守卫）。7735U 由上方专属行先行命中，不会落到这里。
        new("MACO", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
        {
            BiosPattern = string.Empty,
            CpuFamily = 0x19,
            CpuModel = 0x44,
            // 型号串约束：只认 6850H，避免 SKU 兜底时误吃 7735U（同 CPUID）。
            CpuNamePattern = "6850H",
        },
        new("G-FLIP", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
        {
            BiosPattern = string.Empty,
            CpuFamily = 0x19,
            CpuModel = 0x44,   // Rembrandt（6900HX / 6850H）
        },
    };

    /// <summary>按 SKU + BIOS + CPUID Family/Model 解析白名单。</summary>
    /// <param name="sku">SMBIOS <c>BaseBoard Product</c>（或回退的机型串）。</param>
    /// <param name="bios">BIOS 版本串。</param>
    /// <param name="cpuFamily">CPUID leaf 1 / EAX[27:20]。同主板换 CPU 后不能继续沿用旧 SMU 口径。</param>
    /// <param name="cpuModel">CPUID leaf 1 / EAX[19:4]（不含 stepping）；未知或未实测 CPU 一律拒绝。</param>
    /// <param name="defaults">命中的目录行；<b>返回 false 时为 <c>null</c>，调用方只允许只读</b>。</param>
    /// <returns>命中返回 true；未知 SKU / 未实测 BIOS / 未实测 CPU 返回 false。</returns>
    /// <remarks>
    /// <para>
    /// <b>未知一律 false，不猜、不回落默认行</b>：白名单是"我方为这台机器的散热与保修负责"的凭据。
    /// 猜一个近似 SKU 的代价是写到没实测过的机器上（可能把 35 W 的机器推到 65 W），
    /// 而返回 false 的代价只是"这台机器功耗页只读"——后者可接受，前者不可接受。
    /// </para>
    /// <para>
    /// <b>CPU 身份与 SKU/BIOS 同时匹配</b>：同一块 G-FLIP 主板换成 8945HS 后，SKU 与 BIOS 可能
    /// 仍是 HX370 那组；少了 CPU 维度就会把 370 的功耗预设继续写到另一颗 SMU 上。
    /// </para>
    /// <para>
    /// <b>输入不做过度清洗</b>：只做去首尾空白 + 内部连续空白折叠（SMBIOS 里常见双空格），
    /// 不做大小写以外的大小写形态归一（不把 <c>-</c> 折成 <c>_</c>），因为归一规则越多，
    /// "看起来命中但其实是另一台机器"的风险越大。
    /// </para>
    /// </remarks>
    public static bool TryResolve(
        string? sku,
        string? bios,
        uint cpuFamily,
        uint cpuModel,
        [NotNullWhen(true)] out PowerDefaults? defaults) =>
        // 旧重载：名字未知，跳过带 CpuNamePattern 的行（保持既有测试/调用行为）。
        TryResolveCore(sku, bios, cpuFamily, cpuModel, cpuName: null, requireCpuName: false, out defaults);

    /// <summary>
    /// 生产路径重载：额外按 CPU 型号串区分同 CPUID 的机器（2026-12-03，7735U vs 6850H）。
    /// </summary>
    /// <remarks>
    /// <b>名字读不到时 fail-closed</b>：该 family/model 存在带 <see cref="CpuNamePattern"/> 的行，
    /// 而 <paramref name="cpuName"/> 为空 → 返回 false（只读），绝不回落通用行（否则 28 W 级机器会被套 45/54/65）。
    /// </remarks>
    public static bool TryResolve(
        string? sku,
        string? bios,
        uint cpuFamily,
        uint cpuModel,
        string? cpuName,
        [NotNullWhen(true)] out PowerDefaults? defaults) =>
        TryResolveCore(sku, bios, cpuFamily, cpuModel, cpuName, requireCpuName: true, out defaults);

    private static bool TryResolveCore(
        string? sku,
        string? bios,
        uint cpuFamily,
        uint cpuModel,
        string? cpuName,
        bool requireCpuName,
        [NotNullWhen(true)] out PowerDefaults? defaults)
    {
        defaults = null;

        if (string.IsNullOrWhiteSpace(sku))
        {
            return false;
        }

        var normalizedSku = CollapseWhitespace(sku);
        var normalizedBios = bios?.Trim() ?? string.Empty;
        var normalizedCpuName = NormalizeCpuName(cpuName);

        // 生产路径 + 该 CPUID 存在型号串行 + 名字读不到 -> fail-closed。
        if (requireCpuName && normalizedCpuName.Length == 0)
        {
            foreach (var row in Catalog)
            {
                if (row.CpuNamePattern.Length != 0
                    && row.CpuFamily == cpuFamily
                    && row.CpuModel == cpuModel)
                {
                    return false;
                }
            }
        }

        foreach (var row in Catalog)
        {
            if (cpuFamily != row.CpuFamily || cpuModel != row.CpuModel)
            {
                continue;
            }

            if (row.CpuNamePattern.Length != 0)
            {
                if (!requireCpuName)
                {
                    continue;
                }

                if (!normalizedCpuName.Contains(NormalizeCpuName(row.CpuNamePattern), StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (row.IsGt37 || row.SkuPattern is "WORK" or "GEM12")
            {
                var board = FieldMachines.Product(normalizedSku);
                if (!FieldMachines.Matches(board, cpuFamily, cpuModel, cpuName))
                    continue;
            }
            if (row.IsNex395 && (!string.Equals(normalizedSku, row.SkuPattern, StringComparison.OrdinalIgnoreCase)
                || normalizedBios != row.BiosPattern
                || !string.Equals(CollapseWhitespace(cpuName ?? ""), "AMD RYZEN AI MAX+ 395 w/ Radeon 8060S", StringComparison.OrdinalIgnoreCase)))
                continue;

            if (!normalizedSku.Contains(row.SkuPattern, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (row.BiosPattern.Length != 0 && !BiosMatches(normalizedBios, row.BiosPattern))
            {
                continue;
            }

            defaults = row;
            return true;
        }

        // 2026-12-03 用户裁决：真实功耗写入以 CPU 检测为准（机型选择只影响 UI）。
        // SKU 未命中时，按"CPUID + 型号串"唯一命中的专属行仍然生效——
        // 此规则允许 7735U 在 SMBIOS 机型串不同的情况下按 CPU 身份匹配。
        if (requireCpuName && normalizedCpuName.Length != 0)
        {
            foreach (var row in Catalog)
            {
                if (row.IsNex395 || row.IsGt37 || row.SkuPattern is "WORK" or "GEM12" ||
                    row.CpuNamePattern == "8745HS" || row.CpuNamePattern.Length == 0
                    || cpuFamily != row.CpuFamily
                    || cpuModel != row.CpuModel)
                {
                    continue;
                }

                if (!normalizedCpuName.Contains(NormalizeCpuName(row.CpuNamePattern), StringComparison.Ordinal))
                {
                    continue;
                }

                defaults = row;
                return true;
            }
        }

        return false;
    }

    /// <summary>型号串归一：只留字母数字并转小写（与 MachineCatalog 的归一化同口径）。</summary>
    private static string NormalizeCpuName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static bool WithinClamp(PowerPreset preset, double hardMinW, double hardMaxW) =>
        preset.StapmW >= hardMinW
        && preset.StapmW <= hardMaxW
        && preset.PptSlowW >= hardMinW
        && preset.PptSlowW <= hardMaxW
        && preset.PptFastW >= hardMinW
        && preset.PptFastW <= hardMaxW;

    private static string CollapseWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// BIOS 版本前缀匹配：候选的<b>前 N 段</b>与模式逐段相等（N = 模式的段数）。
    /// </summary>
    /// <remarks>
    /// 逐段比而不是字符串前缀：<c>1.28</c> 不能命中 <c>1.280</c>（数值 28 ≠ 280），
    /// 但应命中 <c>1.28.0</c>（厂商同一版本的不同书写）。后缀（如 <c>1.28a</c>）按序数比较，
    /// 因此 <c>1.28a</c> 不会被当成 <c>1.28</c>——它可能带了不同的微码，未实测就不放行。
    /// </remarks>
    private static bool BiosMatches(string candidate, string pattern)
    {
        if (candidate.Length == 0)
        {
            return false;
        }

        var have = candidate.Split('.');
        var want = pattern.Split('.');

        if (have.Length < want.Length)
        {
            return false;
        }

        for (var i = 0; i < want.Length; i++)
        {
            if (!SegmentEquals(have[i], want[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SegmentEquals(string left, string right)
    {
        SplitSegment(left, out var leftNumber, out var leftSuffix);
        SplitSegment(right, out var rightNumber, out var rightSuffix);

        return leftNumber == rightNumber
            && string.Equals(leftSuffix, rightSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static void SplitSegment(string segment, out long number, out string suffix)
    {
        number = -1;
        suffix = string.Empty;

        var digits = 0;
        while (digits < segment.Length && char.IsAsciiDigit(segment[digits]))
        {
            digits++;
        }

        if (digits == 0)
        {
            // 非数字开头的段（如 "R" / "a"）不参与数值比较：number 保持 -1，
            // 两端同为 -1 时才可能相等，避免把 "a" 与 "b" 都当成 0 而误判命中。
            suffix = segment;
            return;
        }

        _ = long.TryParse(
            segment.AsSpan(0, digits),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out number);

        suffix = segment[digits..];
    }
}

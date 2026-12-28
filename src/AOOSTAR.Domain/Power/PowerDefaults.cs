using System.Globalization;
using System.Diagnostics.CodeAnalysis;

using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Domain.Power;

/// <summary>按主板、处理器和可选的 BIOS 条件匹配功耗上下限及预设。</summary>
public sealed record PowerDefaults
{
    /// <summary>通用预设的下限（W），特殊机型使用各自的上下限。</summary>
    public const double DefaultHardMinW = 30.0;

    /// <summary>通用预设的上限（W）。</summary>
    public const double DefaultHardMaxW = 70.0;

    /// <exception cref="ArgumentException">型号为空、功率区间无效、预设缺失或超出区间。</exception>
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

    public string SkuPattern { get; }

    /// <summary>该行 BIOS 匹配串（点分段前缀匹配，例如 <c>1.28</c> 命中 <c>1.28.0</c>）。空串 = 不限 BIOS。</summary>
    public string BiosPattern { get; init; } = string.Empty;

    /// <summary>实测 CPU 的 AMD Family（CPUID leaf 1 / EAX[27:20]）；目录行必须显式声明。</summary>
    public uint CpuFamily { get; init; } = uint.MaxValue;

    /// <summary>实测 CPU 的 AMD Model（CPUID leaf 1 / EAX[19:4]）；目录行必须显式声明。</summary>
    public uint CpuModel { get; init; } = uint.MaxValue;

    public string CpuNamePattern { get; init; } = string.Empty;

    /// <summary>硬夹下界（W）。</summary>
    public double HardMinW { get; }

    /// <summary>硬夹上界（W）。</summary>
    public double HardMaxW { get; }

    public double? SustainedMaxW { get; init; }
    public bool IsGt37 => SkuPattern == "GT37";
    public bool IsAiMax395 => ReferenceEquals(Presets, NexPresets);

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

    // 静态初始化按声明顺序执行，通用预设须先于 Catalog 构建。
    private static IReadOnlyList<PowerPreset> SharedPresets { get; } = new[]
    {
        PowerPreset.Quiet,
        PowerPreset.Balanced,
        PowerPreset.Performance,
    };

    public string PresetTable => ReferenceEquals(Presets, Presets7735U) ? "7735u" :
        IsGt37 ? "gt37" : IsAiMax395 ? "nex395" : "shared";

    public MachineModel Board { get; init; }

    private static IReadOnlyList<PowerPreset> Gt37Presets { get; } =
    [
        new(PowerModeKind.Quiet, "安静", 35, 35, 35) { BandOverride = (34, 36) },
        new(PowerModeKind.Balanced, "平衡", 45, 45, 45) { BandOverride = (44, 46) },
        new(PowerModeKind.Performance, "性能", 54, 54, 54) { BandOverride = (53, 54) },
    ];

    private static IReadOnlyList<PowerPreset> NexPresets { get; } =
    [
        new(PowerModeKind.Quiet, "安静", 55, 65, 80) { BandOverride = (40, 80) },
        new(PowerModeKind.Balanced, "平衡", 85, 95, 110) { BandOverride = (80, 110) },
        new(PowerModeKind.Performance, "性能", 120, 120, 140) { BandOverride = (110, 140) },
    ];

    public static IReadOnlyList<PowerDefaults> Catalog { get; } = BuildCatalog().ToArray();

    private static IEnumerable<PowerDefaults> BuildCatalog()
    {
        foreach (var machine in MachineCatalog.All.Where(m => !m.ViewOnly))
        {
            var board = MachineModelTokens.FromToken(machine.Token);
            foreach (var cpu in machine.Cpus)
            {
                if (MachineCatalog.ViewOnly(machine.Token, cpu.Token)) continue;
                var (family, models) = FieldMachines.CpuIds(cpu.Token);
                foreach (var model in models)
                {
                    PowerDefaults profile = (board, cpu.Token) switch
                    {
                        (MachineModel.Gt37, "hx370") => new("GT37", 30, 54, Gt37Presets),
                        (_, "max395" or "max395s") => new(board == MachineModel.Nex395 ? "NEX" : machine.DisplayName,
                            40, 140, NexPresets)
                            { BiosPattern = board == MachineModel.Nex395 ? "1.02" : "", SustainedMaxW = 120 },
                        (MachineModel.Maco or MachineModel.MacoL or MachineModel.Work, "7735u") =>
                            new(machine.DisplayName, HardMin7735U, HardMax7735U, Presets7735U),
                        (MachineModel.AOOSTARAmd, _) => new("G-FLIP", DefaultHardMinW, DefaultHardMaxW, SharedPresets)
                            { BiosPattern = cpu.Token == "hx370" ? "1.28" : "" },
                        _ => new(machine.DisplayName, DefaultHardMinW, DefaultHardMaxW, SharedPresets),
                    };
                    yield return profile with
                    {
                        Board = board, CpuFamily = family, CpuModel = model, CpuNamePattern = cpu.Token.ToUpperInvariant()
                    };
                }
            }
        }
    }

    // Compatibility for callers without a CPU brand string. Never infer a shared CPUID.
    public static bool TryResolve(
        string? sku, string? bios, uint cpuFamily, uint cpuModel,
        [NotNullWhen(true)] out PowerDefaults? defaults)
    {
        defaults = null;
        return cpuFamily == 0x1A && cpuModel == 0x24 && FieldMachines.Product(sku) == MachineModel.AOOSTARAmd &&
            TryResolve(sku, bios, cpuFamily, cpuModel, "HX370", out defaults);
    }

    public static bool TryResolve(
        string? sku, string? bios, uint cpuFamily, uint cpuModel, string? cpuName,
        [NotNullWhen(true)] out PowerDefaults? defaults)
    {
        defaults = null;
        var board = FieldMachines.Product(sku);
        if (board == MachineModel.Auto) return false;
        var token = FieldMachines.Processor(cpuName);
        if (token.Length == 0) return false;
        // 395S is also a chassis designation. A 395 CPU does not change the board's fan wiring.
        if (board == MachineModel.Nex395S && token == "max395") token = "max395s";
        var version = bios?.Trim() ?? "";
        if (board == MachineModel.Nex395 && (version != "1.02" ||
            !string.Equals(CollapseWhitespace(cpuName ?? ""), "AMD RYZEN AI MAX+ 395 w/ Radeon 8060S",
                StringComparison.OrdinalIgnoreCase))) return false;

        foreach (var row in Catalog)
        {
            if (row.Board != board || row.CpuFamily != cpuFamily || row.CpuModel != cpuModel ||
                !string.Equals(row.CpuNamePattern, token, StringComparison.OrdinalIgnoreCase) ||
                (row.BiosPattern.Length != 0 && !BiosMatches(version, row.BiosPattern))) continue;
            defaults = row;
            return true;
        }
        return false;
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

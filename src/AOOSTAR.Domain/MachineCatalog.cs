namespace AOOSTAR.Domain;

/// <summary>
/// CPU 与机型的适配状态：可选（可点）/ 置灰（本机型暂未适配这颗 CPU）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么两态而不是三态</b>：《机型一览》里「暂未适配」「功耗不同」「不支持」三种备注都是
/// "这台机器用不了这颗 CPU"，置灰与否由"能不能用"决定，备注只是给置灰一个理由，不改变交互——
/// 压成三态会让界面多出一种既不能选又不算不可用的尴尬状态。
/// </para>
/// <para>
/// <b>枚举取值显式写死</b>：与 <see cref="MachineModel"/> 同一条纪律——它将来若进持久化，
/// 顺序变化会把旧值读成另一个状态。
/// </para>
/// </remarks>
public enum CpuFitState
{
    /// <summary>可选（当前只有「先行适配」的 CPU 与 <c>other</c> 兜底项）。</summary>
    Available = 0,

    /// <summary>置灰不可选（备注理由随项显示，理由文案走字典键，见 <see cref="MachineCpu.NoteKey"/>）。</summary>
    Unavailable = 1,
}

/// <summary>
/// 机型清单里的一颗 CPU（机型 → CPU 的成对数据，按机型独立存一份）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么同一颗 CPU 在每个机型下各存一份</b>：当前的适状恰好一致，但这是数据的巧合不是承诺
/// ——下一批目录分叉（某机型先适配了某颗 CPU）时，按机型独立存的数据改一行就行；
/// 共享一份实例则必须先重构才能分叉。
/// </para>
/// <para>
/// <b>为什么备注存 <see cref="NoteKey"/> 而不是文案</b>：置灰理由是界面词（「暂未适配」），
/// 英文界面不能漏出中文——目录里只存字典键名，文案由 UI 层按当前语言现渲染。
/// 自由文本型备注（如「不适配某硬件」）不进目录：不支持机型本就不出现，存了也渲染不出来。
/// </para>
/// </remarks>
/// <param name="Token">持久化与安装脚本共用的白名单标记（小写，如 <c>8845hs</c>）。</param>
/// <param name="DisplayName">界面上直接上屏的名字（产品代号，两种语言写法相同，不进字典）。</param>
/// <param name="FitState">适配状态（可选 / 置灰）。</param>
/// <param name="NoteKey">置灰理由的字典键（<c>null</c> = 无备注；只有 Unavailable 项才有）。</param>
public sealed record MachineCpu(string Token, string DisplayName, CpuFitState FitState, string? NoteKey)
{
    public string? IntegratedGpu => IntegratedGraphics.ForCpu(Token);
    public string HardwareLabel => IntegratedGpu is { } gpu ? $"{DisplayName} · {gpu}"
        : Token == "7435hs" ? $"{DisplayName} · dGPU only" : DisplayName;
}

/// <summary>
/// 机型清单里的一项（一个机型 + 它的 CPU 清单，清单末位恒为 <c>other</c>）。
/// </summary>
/// <param name="Token">持久化 token（小写，与 <see cref="MachineModel"/> 的 token 映射同形）。</param>
/// <param name="DisplayName">界面上直接上屏的名字（产品代号，不进字典）。</param>
/// <param name="Cpus">该机型的 CPU 清单（顺序即界面顺序，<c>other</c> 恒在末位）。</param>
public sealed record MachineOption(string Token, string DisplayName, IReadOnlyList<MachineCpu> Cpus)
{
    // Product families are for navigation only. Hardware capabilities use the physical board.
    public string Series => Token switch
    {
        "maco" or "macol" => "MACO",
        "gem12" or "gem12max" or "gem12plus" or "gem12pro" or "gem12pluspro" or "gem12promax" or "gem12intel" => "GEM12",
        "work" => "WORK",
        "wtrmaxamd" or "wtrmaxintel" => "WTR",
        "aoostaramd" or "aoostarintel" => "G-FLIP",
        "nex395" or "nex395s" => "NEX",
        "gody" or "godz" => "GOD",
        _ => DisplayName,
    };

    public bool ViewOnly => MachineCatalog.ViewOnly(Token);
    public string[] MonitorOnlyCpus => ViewOnly ? [] : Cpus
        .Where(c => MachineCatalog.ViewOnly(Token, c.Token)).Select(c => c.DisplayName).ToArray();
    public string[] Aliases { get; init; } = [];
    public string CpuList => string.Join(" / ", Cpus.Where(c => c.Token != MachineCatalog.TokenOther).Select(c => c.DisplayName));
    public string HardwareList => string.Join("\n", Cpus.Where(c => c.Token != MachineCatalog.TokenOther).Select(c => c.HardwareLabel));
    public string SearchText => string.Join(" ", new[] { DisplayName, Token, CpuList, HardwareList }.Concat(Aliases));

    public bool Matches(string query)
    {
        static string Key(string text) => DetectionText.Normalize(text.Replace("+", "plus"));
        var key = Key(query);
        if (key.Length == 0) return string.IsNullOrWhiteSpace(query);
        return Key(SearchText).Contains(key, StringComparison.Ordinal) ||
            query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(part =>
                Key(SearchText).Contains(Key(part), StringComparison.Ordinal));
    }
}

/// <summary>安装器与控制中心共用的机型目录。选择机型不授予写入权限，写入仍按实机身份和运行状态判定。</summary>
public static class MachineCatalog
{
    /// <summary>「自动」的 token（偏好态首项，不属于任何一台机器）。</summary>
    public const string TokenAuto = "auto";

    /// <summary>「其他」的 token（用户声明的"不在清单里的 CPU"，每机型恒在末位且可选）。</summary>
    public const string TokenOther = "other";

    /// <summary>目录注册顺序固定，选择界面优先显示本机。</summary>
    public static DeviceRegistry Devices { get; } = new(new GemBranch(), new MacoBranch(), new GFlipBranch(),
        new ProductBranch("mini"), new ProductBranch("ai"), new ProductBranch("gaming"), new ProductBranch("inventory"));
    public static bool ViewOnly(string token, string? cpuToken = null) =>
        token is "gody" or "godz" or "aoostarintel" or "gem12intel" ||
        Devices.BranchFor(token)?.Id == "inventory" ||
        cpuToken is "n100" or "n150" or "1235u" or "5825u" or "125h" or "155h" or "12900hk" or "13900h" or "7435hs" or "7940hx";

    public static IReadOnlyList<MachineOption> All => Devices.Models;

    public static IEnumerable<MachineOption> ForPicker(string? detected) =>
        All.OrderBy(m => m.Series switch
            {
                "MACO" => 0,
                "GEM12" => 1,
                "WORK" => 2,
                "WTR" => 3,
                "G-FLIP" => 4,
                "NEX" => 5,
                "GT37" => 6,
                "GEM10" => 7,
                "GOD" => 8,
                _ => 9
            })
            .ThenBy(m => m.Series, StringComparer.Ordinal)
            .ThenBy(m => m.Token != detected)
            .ThenBy(m => m.DisplayName, StringComparer.Ordinal);

    /// <summary>auto 模式的 CPU 聚合（跨机型去重；同 token 状态不一致取更严格者；other 恒末位）。</summary>
    /// <remarks>
    /// <b>声明顺序必须在 AllMachineTokens/AllCpuTokens 之前</b>：静态字段按文本顺序初始化，
    /// 后两个集合的初始化器要读本字段——声明在后面会让它们在类型装载时读到 null。
    /// </remarks>
    private static readonly MachineCpu[] AggregateCpus = BuildAggregate();

    /// <summary>auto + 已注册机型的 token 全集（安装脚本机型白名单对账用，顺序即白名单写法）。</summary>
    public static IReadOnlyList<string> AllMachineTokens { get; } =
        new[] { TokenAuto }.Concat(All.Select(machine => machine.Token)).ToArray();

    /// <summary>
    /// 全部 CPU token 的全集（跨机型去重，<c>other</c> 恒在末位；ps1 白名单/全局校验对账用）。
    /// </summary>
    public static IReadOnlyList<string> AllCpuTokens { get; } =
        AggregateCpus.Select(cpu => cpu.Token).ToArray();

    /// <summary>
    /// 按 token 取机型（大小写不敏感；<c>auto</c> 不是机器，返回 false）。
    /// </summary>
    /// <param name="token">机型 token（持久化/注册表里的值）。</param>
    /// <param name="machine">命中的机型项。</param>
    /// <returns>命中为 true；<c>null</c>/空白/未知/<c>auto</c> 一律 false。</returns>
    public static bool TryGetMachine(string? token, out MachineOption machine)
    {
        machine = default!;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        foreach (var candidate in All)
        {
            if (string.Equals(candidate.Token, token.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                machine = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>按枚举取机型（<see cref="MachineModel.Auto"/> 与废弃值没有机型项，返回 false）。</summary>
    /// <param name="model">机型枚举值。</param>
    /// <param name="machine">命中的机型项。</param>
    /// <returns>命中为 true。</returns>
    public static bool TryGetMachine(MachineModel model, out MachineOption machine)
    {
        if (model == MachineModel.Auto)
        {
            machine = null!;
            return false;
        }

        return TryGetMachine(MachineModelTokens.ToToken(model), out machine);
    }

    /// <summary>
    /// 成对校验：<paramref name="cpuToken"/> 是否属于 <paramref name="model"/> 的清单
    /// （<c>other</c> 恒真；机型为 <see cref="MachineModel.Auto"/> 时按全集聚合校验）。
    /// </summary>
    /// <param name="model">机型意愿。</param>
    /// <param name="cpuToken">CPU token。</param>
    /// <param name="cpu">命中的清单项。</param>
    /// <returns>成对合法为 true；空白/未知/不属于该机型一律 false。</returns>
    /// <remarks>
    /// <b>为什么校验是成对的而不是全局白名单</b>：CPU 的合法性只有"在这台机器的清单里"一种
    /// ——全局认得的 CPU 挂到别的机型上就是错误硬件口径，放行等于按错机器下发参数。
    /// </remarks>
    public static bool TryGetCpu(MachineModel model, string? cpuToken, out MachineCpu cpu)
    {
        cpu = null!;
        if (string.IsNullOrWhiteSpace(cpuToken))
        {
            return false;
        }

        foreach (var candidate in CpusFor(model))
        {
            if (string.Equals(candidate.Token, cpuToken.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                cpu = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 机型的 CPU 清单（界面顺序）：<see cref="MachineModel.Auto"/> → 全部 CPU 聚合；
    /// 具体机型 → 它自己的清单（末位恒 <c>other</c>）；未知/废弃值 → 空。
    /// </summary>
    /// <param name="model">机型意愿。</param>
    /// <returns>界面顺序的 CPU 清单。</returns>
    /// <remarks>
    /// <b>auto 聚合的同 token 状态取更严格者</b>：同一颗 CPU 在不同机型下的适状当前一致，
    /// 但这是数据巧合——聚合端必须先定好"不一致听谁的"，分叉那天才不会摇摆。
    /// 取更严格者（Unavailable 压过 Available）是保守方向：宁可多置灰，不可多放行。
    /// </remarks>
    public static IReadOnlyList<MachineCpu> CpusFor(MachineModel model) => model switch
    {
        MachineModel.Auto => AggregateCpus,
        _ => TryGetMachine(model, out var machine) ? machine.Cpus : [],
    };

    /// <summary>按检测串识别 CPU token（关键词 = 全部 CPU token 聚合）。</summary>
    /// <param name="detectedName">硬件报告串（CPU 名等；可为 <c>null</c>）。</param>
    /// <returns>命中的 token；匹配不到返回空串（= 未识别），<b>不返回 <c>other</c></b>。</returns>
    public static string DetectCpu(string? detectedName)
    {
        var normalized = DetectionText.Normalize(detectedName);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        foreach (var keyword in DetectionKeywords)
        {
            if (normalized.Contains(keyword, StringComparison.Ordinal))
            {
                return keyword;
            }
        }

        return string.Empty;
    }

    /// <summary>检测关键词表（全部 CPU token 聚合，去掉 other——它仅显式选择可达；长 token 优先）。</summary>
    private static readonly string[] DetectionKeywords =
        AllCpuTokens
            .Where(token => token != TokenOther)
            .OrderByDescending(token => token.Length)
            .ThenBy(token => token, StringComparer.Ordinal)
            .ToArray();

    private static MachineCpu[] BuildAggregate()
    {
        // 用"首次出现顺序"保序（目录顺序即界面顺序），再按 token 聚合取最严状态。
        var byToken = new Dictionary<string, MachineCpu>(StringComparer.OrdinalIgnoreCase);
        foreach (var machine in All)
        {
            foreach (var cpu in machine.Cpus)
            {
                if (!byToken.TryGetValue(cpu.Token, out var existing))
                {
                    byToken[cpu.Token] = cpu;
                }
                else if (cpu.FitState == CpuFitState.Unavailable && existing.FitState != CpuFitState.Unavailable)
                {
                    byToken[cpu.Token] = cpu;
                }
            }
        }

        return All
            .SelectMany(machine => machine.Cpus)
            .Select(cpu => cpu.Token)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(token => token != TokenOther)
            .Select(token => byToken[token])
            .Append(byToken[TokenOther])
            .ToArray();
    }
}

/// <summary>One registration supplies discovery, capability flags and installer choices.</summary>
public interface IDeviceBranch
{
    string Id { get; }
    bool SupportsPanel { get; }
    IReadOnlyList<MachineOption> Models { get; }
    string? Detect(string product);
}

public sealed class DeviceRegistry
{
    private readonly IDeviceBranch[] _branches;
    private readonly Dictionary<string, IDeviceBranch> _owners = new(StringComparer.OrdinalIgnoreCase);

    public DeviceRegistry(params IDeviceBranch[] branches)
    {
        _branches = branches.ToArray();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var branch in _branches)
        {
            if (string.IsNullOrWhiteSpace(branch.Id) || !ids.Add(branch.Id))
                throw new ArgumentException("Invalid or duplicate branch");
            foreach (var model in branch.Models)
                if (string.IsNullOrWhiteSpace(model.Token) || model.Token is "auto" or "other"
                    || !_owners.TryAdd(model.Token, branch))
                    throw new ArgumentException("Invalid or duplicate model");
        }
        Models = Array.AsReadOnly(_branches.SelectMany(x => x.Models).ToArray());
    }

    public IReadOnlyList<MachineOption> Models { get; }
    public IDeviceBranch? BranchFor(string token) => _owners.GetValueOrDefault(token);
    public string Detect(string? product)
    {
        if (!string.IsNullOrWhiteSpace(product))
            foreach (var branch in _branches.Reverse())
                if (branch.Detect(product) is { } token && BranchFor(token) == branch) return token;
        return MachineCatalog.TokenAuto;
    }
}

internal sealed class GemBranch : IDeviceBranch
{
    public string Id => "gem";
    public bool SupportsPanel => false;
    public string? Detect(string product)
    {
        var keys = ProductBranch.ProductKeys(product);
        return keys.Contains("gem12max") ? "gem12max" : keys.Contains("gem12plus") ? "gem12plus" :
            keys.Contains("gem12") ? "gem12" : null;
    }
    public IReadOnlyList<MachineOption> Models { get; } =
    [
        new("gem12", "GEM12",
        [
            new MachineCpu("7840hs", "7840HS", CpuFitState.Available, null),
            new MachineCpu("8845hs", "8845HS", CpuFitState.Available, null),
            new MachineCpu("6900hx", "6900HX", CpuFitState.Available, null),
            new MachineCpu("8745hs", "8745HS", CpuFitState.Available, null),
            new MachineCpu("8945hs", "8945HS", CpuFitState.Available, null),
            new MachineCpu("pro8845hs", "PRO 8845HS", CpuFitState.Available, null),
            new MachineCpu("5825u", "5825U", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
        new("gem12max", "GEM12 Max",
        [
            new MachineCpu("6900hx", "6900HX", CpuFitState.Available, null),
            new MachineCpu("8745hs", "8745HS", CpuFitState.Available, null),
            new MachineCpu("8845hs", "8845HS", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
        new("gem12plus", "GEM12+",
        [
            new MachineCpu("8845hs", "8845HS", CpuFitState.Available, null),
            new MachineCpu("pro8845hs", "Pro8845HS", CpuFitState.Available, null),
            new MachineCpu("pro8945hs", "Pro8945HS", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
    ];
}

internal sealed class MacoBranch : IDeviceBranch
{
    public string Id => "maco";
    public bool SupportsPanel => false;
    public string? Detect(string product)
    {
        var keys = ProductBranch.ProductKeys(product);
        return keys.Contains("macol") ? "macol" : keys.Contains("maco") ? "maco" : null;
    }
    public IReadOnlyList<MachineOption> Models { get; } =
    [
        new("macol", "MACO-L",
        [
            new MachineCpu("6850h", "6850H", CpuFitState.Available, null),
            // 7735U 使用专属低功耗预设。
            new MachineCpu("7735u", "7735U", CpuFitState.Available, null),
            new MachineCpu("h255", "H255", CpuFitState.Available, null),
            new MachineCpu("hx470", "HX470", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
        new("maco", "MACO",
        [
            new MachineCpu("7735u", "7735U", CpuFitState.Available, null),
            new MachineCpu("h255", "H255", CpuFitState.Available, null),
            new MachineCpu("pro8845hs", "Pro8845HS", CpuFitState.Available, null),
            new MachineCpu("pro8945hs", "Pro8945HS", CpuFitState.Available, null),
            new MachineCpu("6850h", "6850H", CpuFitState.Available, null),
            new MachineCpu("hx470", "HX470", CpuFitState.Available, null),
            new MachineCpu("8845hs", "8845HS", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
    ];
}

internal sealed class GFlipBranch : IDeviceBranch
{
    public string Id => "gflip";
    public bool SupportsPanel => true;
    public string? Detect(string product)
    {
        var keys = ProductBranch.ProductKeys(product);
        if (keys.Contains("gflipintel")) return "aoostarintel";
        if (keys.Contains("gflipamd")) return "aoostaramd";
        if (!keys.Contains("gflip")) return null;
        return keys.Contains("intel") || keys.Contains("125h") || keys.Contains("155h") ?
            "aoostarintel" : "aoostaramd";
    }
    public IReadOnlyList<MachineOption> Models { get; } =
    [
        new("aoostaramd", "G-FLIP-AMD",
        [
            new MachineCpu("h255", "H255", CpuFitState.Available, null),
            new MachineCpu("8745hs", "8745HS", CpuFitState.Available, null),
            new MachineCpu("8945hs", "8945HS", CpuFitState.Available, null),
            new MachineCpu("pro8845hs", "Pro8845HS", CpuFitState.Available, null),
            new MachineCpu("pro8945hs", "Pro8945HS", CpuFitState.Available, null),
            new MachineCpu("hx370", "HX370", CpuFitState.Available, null),
            new MachineCpu("8845hs", "8845HS", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
        new("aoostarintel", "G-FLIP-Intel",
        [
            new MachineCpu("125h", "125H", CpuFitState.Available, null),
            new MachineCpu("155h", "155H", CpuFitState.Available, null),
            new MachineCpu(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null),
        ]),
    ];
}

// These registrations provide inventory metadata only. They do not grant hardware capabilities.
internal sealed class ProductBranch(string id) : IDeviceBranch
{
    public string Id => id;
    public bool SupportsPanel => false;

    private static MachineOption Item(string token, string name, string[] processors, params string[] aliases) =>
        new(token, name, processors.Select(c => new MachineCpu(c.Replace("+", "").ToLowerInvariant(),
            c == "Pro8845HS" ? "PRO 8845HS" : c, CpuFitState.Available, null))
            .Append(new(MachineCatalog.TokenOther, "其他", CpuFitState.Available, null)).ToArray())
        { Aliases = aliases };

    public IReadOnlyList<MachineOption> Models { get; } = id switch
    {
        "mini" =>
        [
            Item("gem12intel", "GEM12 Intel", ["12900HK", "13900H"], "GEM12+ Intel", "GEM12 Plus Intel"),
            // Controller profiles, independent of whether the original Pro can drive a USB panel.
            Item("gem12pro", "GEM12 Pro", ["8845HS", "Pro8845HS", "6800H", "6850H", "6900HX", "7735H", "7735HS",
                "7840HS", "7940HS", "8745HS", "8945HS", "Pro8945HS", "H255", "HX370", "HX470"]),
            Item("gem12promax", "GEM12 Pro Max", ["8845HS"], "GEM12 ProMax"),
            Item("gem12pluspro", "GEM12+ Pro", ["8845HS", "Pro8845HS"], "GEM12 Plus Pro"),
            Item("gem10", "GEM10", ["6800H", "7735H", "7735HS", "7840HS", "7940HS", "N100"]),
        ],
        "ai" =>
        [
            Item("gt37", "GT37", ["HX370"], "GT37 AI370"),
            Item("nex395", "NEX 395", ["Max+395"], "NEX AI 395"),
            Item("nex395s", "NEX 395S", ["Max+395S"], "NEX AI 395S"),
            Item("work", "WORK AI PC", ["H255", "HX470", "7735U"], "WORK"),
        ],
        "gaming" =>
        [
            Item("gody", "GOD Y", ["7940HX"], "游刃Y"),
            Item("godz", "GOD Z", ["7435HS"], "GODZ 7435H"),
        ],
        "inventory" =>
        [
            Item("wtrmaxamd", "WTR Max AMD", ["8845HS", "Pro8845HS"]),
            Item("wtrmaxintel", "WTR Max Intel", ["1235U"]),
            Item("g5", "G5", ["5825U"]),
        ],
        _ => throw new ArgumentException(nameof(id))
    };

    internal static HashSet<string> ProductKeys(string product)
    {
        // Keep separators as boundaries so a suffix such as 395S,
        // WORKSTATION, or an unrelated GT370 product cannot match a shorter SKU.
        var raw = product.Replace("+", " plus ").ToLowerInvariant();
        var words = new string(raw.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < words.Length; ++i)
        {
            var key = "";
            for (var j = i; j < words.Length && j < i + 5; ++j)
                keys.Add(key += words[j]);
        }

        return keys;
    }

    public string? Detect(string product)
    {
        var keys = ProductKeys(product);
        if (Id == "inventory")
        {
            if (keys.Contains("wtrmax"))
            {
                if (keys.Contains("1235u") || keys.Contains("intel")) return "wtrmaxintel";
                if (keys.Contains("8845hs") || keys.Contains("pro8845hs") || keys.Contains("amd")) return "wtrmaxamd";
                return null;
            }
            // Match the short G5 identifier only in the product position.
            var leading = product.TrimStart();
            foreach (var brand in new[] { "AOOSTAR ", "TianBei ", "天钡 ", "NAS " })
                if (leading.StartsWith(brand, StringComparison.OrdinalIgnoreCase)) leading = leading[brand.Length..].TrimStart();
            var first = leading.Split([' ', '-', '\t'], 2)[0].ToLowerInvariant();
            if (first == "g5") return first;
        }
        if (Id == "ai" && keys.Contains("nex") && !keys.Contains("nex395") && !keys.Contains("nex395s"))
        {
            if (keys.Contains("maxplus395s") || keys.Contains("max395s")) return "nex395s";
            if (keys.Contains("maxplus395") || keys.Contains("max395")) return "nex395";
        }
        if (Id == "mini" && (keys.Contains("gem12") || keys.Contains("gem12plus")) &&
            (keys.Contains("12900hk") || keys.Contains("13900h"))) return "gem12intel";
        string? result = null;
        int best = 0;
        foreach (var model in Models)
        foreach (var name in model.Aliases.Prepend(model.DisplayName))
        {
            if (model.Token == "g5") continue;
            string key = DetectionText.Normalize(name.Replace("+", "plus"));
            if (key.Length > best && keys.Contains(key))
            {
                result = model.Token;
                best = key.Length;
            }
        }
        return result;
    }
}

using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Domain.Power;

/// <summary>功耗档位（SDS #102：厂商 i18n 只有 平衡/性能/节能，本产品实现同名三档 + 手动）。</summary>
/// <remarks>
/// <see cref="Manual"/> 刻意保留：它表达「用户给的一组数，不对应任何一个厂商档位」。
/// 若把它折叠进 <see cref="Performance"/>，UI 与审计里就分不清「用户选了性能档」与
/// 「用户自己填了一组数」——前者应当是白名单内的常量，后者必须单独校验区间（见
/// <see cref="PowerPreset.BandOf"/> 对 <see cref="Manual"/> 返回 <c>null</c>）。
/// </remarks>
public enum PowerModeKind
{
    /// <summary>安静（档位带 28–42 W）。</summary>
    Quiet = 0,

    /// <summary>平衡（档位带 38–56 W）。</summary>
    Balanced = 1,

    /// <summary>性能（档位带 43–70 W）。</summary>
    Performance = 2,

    /// <summary>手动（用户自填，只有硬夹，没有档位区间）。</summary>
    Manual = 3,
}

/// <summary>
/// 一档功耗预设：STAPM / PPT-slow / PPT-fast 三个值（SDS §8.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>数值来源是用户裁决，<u>不得</u>由代码推算</b>（2026-11-04 M10-4 修订）：
/// 三档取 M10 grill 的裁决值（安静 30/35/40、平衡 40/45/54、性能 45/54/65，构造序 STAPM/SLOW/FAST），
/// 上限对应 BIOS 最高三档（40 / 54 / 65 W）。UI 与协议只露单值（Fast 值即"上限"），
/// 三元组是服务端实现细节。
/// 因此这些常量是<b>证据</b>而不是估算：任何"顺便按 ±% 调一调"的改动都会让 P-1 失真。
/// </para>
/// <para>
/// <b>为什么三参数要单调（<c>STAPM ≤ PPT-slow ≤ PPT-fast</c>）</b>：SMU 的三个限制是分层包络——
/// STAPM 是长时间平均，PPT-slow 是数十秒窗口，PPT-fast 是毫秒级尖峰。倒挂（例如 STAPM &gt; PPT-fast）
/// 在固件里是未定义行为：有的 BIOS 会静默取较小值，有的会在写第三项时直接拒绝，
/// 于是我们留下一个「写了一半」的功耗状态。<b>在构造期炸掉</b>比在硬件上发现便宜得多。
/// </para>
/// <para>
/// <b>为什么用显式构造器而不是位置记录</b>：位置记录的主构造器没有方法体，挂不进不变量断言；
/// 本仓库的 <see cref="FanLimits"/> 也是同一写法（构造期校验，非法即 <see cref="ArgumentException"/>）。
/// 成员名与顺序与规格一致，<see cref="Deconstruct"/> 保留以便解构。
/// </para>
/// </remarks>
public sealed record PowerPreset
{
    // 数值来源（2026-11-04 M10-4 起）：M10 grill 用户裁决（上限 性能 65 / 平衡 54 / 安静 40，
    // = BIOS 最高档），构造序 (STAPM, SLOW, FAST)：安静 30/35/40、平衡 40/45/54、性能 45/54/65。
    // UI/协议只露单值（Fast 值即"上限"）；三元组是服务端实现细节。

    /// <summary>
    /// 上浮温度闸阈值（℃，SDS v1.2 §8.8.2）：目标高于当前值且封装温度严格大于该值时拒绝写入。
    /// </summary>
    /// <remarks>
    /// <b>单一来源</b>（Service 与测试都引用它，不写字面量）：判据是 <c>&gt;</c>——
    /// 恰好 85.0 ℃ 放行、85.1 ℃ 拒绝；改成 <c>&gt;=</c> 会让边界档差一拍，由 P4 用例钉死。
    /// </remarks>
    public const double UpshiftTemperatureLimitC = 85.0;

    /// <summary>安静档 STAPM（W）。</summary>
    public const double QuietStapmW = 30.0;

    /// <summary>安静档 PPT-slow（W）。</summary>
    public const double QuietPptSlowW = 35.0;

    /// <summary>安静档 PPT-fast（W）。</summary>
    public const double QuietPptFastW = 40.0;

    /// <summary>平衡档 STAPM（W）。</summary>
    public const double BalancedStapmW = 40.0;

    /// <summary>平衡档 PPT-slow（W）。</summary>
    public const double BalancedPptSlowW = 45.0;

    /// <summary>平衡档 PPT-fast（W）。</summary>
    public const double BalancedPptFastW = 54.0;

    /// <summary>性能档 STAPM（W）。</summary>
    public const double PerformanceStapmW = 45.0;

    /// <summary>性能档 PPT-slow（W）。</summary>
    public const double PerformancePptSlowW = 54.0;

    /// <summary>性能档 PPT-fast（W）。</summary>
    public const double PerformancePptFastW = 65.0;

    /// <summary>创建一档预设并校验不变量。</summary>
    /// <exception cref="ArgumentException">显示名为空、任一值非有限，或 <c>STAPM ≤ PPT-slow ≤ PPT-fast</c> 被违反。</exception>
    public PowerPreset(PowerModeKind kind, string displayName, double stapmW, double pptSlowW, double pptFastW)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        // 用「取反的比较」写法：NaN / ±Infinity 参与比较恒为 false，会自然落进失败分支
        // （与 FanLimits 同一手法）。NaN 若流到 SMU 会被固件当成极大值，等于把档位写成"无限制"。
        if (!(double.IsFinite(stapmW) && stapmW > 0.0))
        {
            throw new ArgumentException($"STAPM 必须是正的有限值，实际 {stapmW}", nameof(stapmW));
        }

        if (!(double.IsFinite(pptSlowW) && pptSlowW > 0.0))
        {
            throw new ArgumentException($"PPT-slow 必须是正的有限值，实际 {pptSlowW}", nameof(pptSlowW));
        }

        if (!(double.IsFinite(pptFastW) && pptFastW > 0.0))
        {
            throw new ArgumentException($"PPT-fast 必须是正的有限值，实际 {pptFastW}", nameof(pptFastW));
        }

        if (!(stapmW <= pptSlowW))
        {
            throw new ArgumentException(
                $"STAPM({stapmW}) 必须不大于 PPT-slow({pptSlowW})：三参数倒挂在固件里是未定义行为。",
                nameof(pptSlowW));
        }

        if (!(pptSlowW <= pptFastW))
        {
            throw new ArgumentException(
                $"PPT-slow({pptSlowW}) 必须不大于 PPT-fast({pptFastW})：三参数倒挂在固件里是未定义行为。",
                nameof(pptFastW));
        }

        Kind = kind;
        DisplayName = displayName;
        StapmW = stapmW;
        PptSlowW = pptSlowW;
        PptFastW = pptFastW;
    }

    /// <summary>档位。</summary>
    public PowerModeKind Kind { get; }

    /// <summary>UI 显示名（中文，与厂商 i18n 同义）。</summary>
    public string DisplayName { get; }

    /// <summary>STAPM（W）。</summary>
    public double StapmW { get; }

    /// <summary>PPT-slow（W）。</summary>
    public double PptSlowW { get; }

    /// <summary>PPT-fast（W）。</summary>
    public double PptFastW { get; }

    /// <summary>安静档（STAPM/SLOW/FAST = 30 / 35 / 40 W，上限 40 W）。</summary>
    public static PowerPreset Quiet { get; } = new(
        PowerModeKind.Quiet,
        "安静",
        QuietStapmW,
        QuietPptSlowW,
        QuietPptFastW);

    /// <summary>平衡档（STAPM/SLOW/FAST = 40 / 45 / 54 W，上限 54 W）。</summary>
    public static PowerPreset Balanced { get; } = new(
        PowerModeKind.Balanced,
        "平衡",
        BalancedStapmW,
        BalancedPptSlowW,
        BalancedPptFastW);

    /// <summary>性能档（STAPM/SLOW/FAST = 45 / 54 / 65 W，上限 65 W）。</summary>
    public static PowerPreset Performance { get; } = new(
        PowerModeKind.Performance,
        "性能",
        PerformanceStapmW,
        PerformancePptSlowW,
        PerformancePptFastW);

    /// <summary>取三档之一；<see cref="PowerModeKind.Manual"/> 没有内置预设，返回 <c>null</c>。</summary>
    public static PowerPreset? For(PowerModeKind kind) => kind switch
    {
        PowerModeKind.Quiet => Quiet,
        PowerModeKind.Balanced => Balanced,
        PowerModeKind.Performance => Performance,
        _ => null,
    };

    /// <summary>
    /// 档位带：该档允许的分量取值范围（闭区间）。<see cref="PowerModeKind.Manual"/> 无带。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么带放在 <see cref="PowerPreset"/> 而不是 <see cref="PowerDefaults"/></b>：带是档位自身的属性，
    /// 与 SKU 无关；放进 SKU 目录会让两个 SKU 各存一份相同的表，改一个漏一个。
    /// </para>
    /// <para>
    /// <b>2026-11-04 M10-4 修订</b>：带改为覆盖本产品新三档（30/35/40、40/45/54、45/54/65），
    /// 即安静 <b>28–42</b>、平衡 <b>38–56</b>、性能 <b>43–70</b>。<b>允许带交叠</b>：
    /// 三档单值化后相邻档的目标值彼此贴近，带必须包住各自的三个分量，交叠不可避免；
    /// 交叠带来的"一个值可能属两档"由 <c>PowerTier</c> 的 STAPM 候选集 + Fast 印证消歧处理
    /// （单一候选即该档，多/零候选即"无法判定"），带本身不再承担唯一性责任。
    /// </para>
    /// <para>
    /// <b>这是全仓唯一的档位带来源</b>：<c>PowerTier</c> 的档位推断也读这里（不再维护第二套区间）,
    /// 否则"能写进去的档"与"UI 说你在哪档"会各说一套。
    /// </para>
    /// </remarks>
    public static (double MinW, double MaxW)? BandOf(PowerModeKind kind) => kind switch
    {
        PowerModeKind.Quiet => (28.0, 42.0),
        PowerModeKind.Balanced => (38.0, 56.0),
        PowerModeKind.Performance => (43.0, 70.0),
        _ => null,
    };

    /// <summary>
    /// 该档的档位带覆盖（W，闭区间）；<c>null</c> = 用静态 <see cref="BandOf"/>。
    /// </summary>
    /// <remarks>
    /// 2026-12-03：7735U 是 28 W 级（静音 15/20/25），落在默认静音带 28–42 之外，
    /// 会让 <c>IsWritablePreset</c> 拒写。按机型覆盖带比把带下沉到 SKU 目录更小，
    /// 也不产生第二套真相源（默认仍只有 <see cref="BandOf"/> 一处）。
    /// 7735U 的覆盖值为保守预设。发布说明记录了逐档写入和读回。
    /// </remarks>
    public (double MinW, double MaxW)? BandOverride { get; init; }

    /// <summary>实际生效的档位带：有覆盖用覆盖，否则用静态 <see cref="BandOf"/>。</summary>
    public (double MinW, double MaxW)? Band => BandOverride ?? BandOf(Kind);

    /// <summary>转成端口目标。<b>注意参数顺序</b>：<see cref="PowerLimitTarget"/> 是 <c>(Stapm, Fast, Slow)</c>。</summary>
    /// <remarks>
    /// 端口记录的参数顺序是 <c>(StapmW, PptFastW, PptSlowW)</c>，而本记录是 <c>(Stapm, Slow, Fast)</c>
    /// （人读的顺序：由慢到快）。两处顺序不一致是既有契约，这里集中做一次映射并显式写名字，
    /// 避免在服务层再展开三个字段——展开就意味着"逐项调用"，正是 #98 禁止的形态。
    /// </remarks>
    public PowerLimitTarget ToTarget() => new(StapmW, PptFastW, PptSlowW);

    /// <summary>解构（与位置记录同名同序）。</summary>
    public void Deconstruct(
        out PowerModeKind kind,
        out string displayName,
        out double stapmW,
        out double pptSlowW,
        out double pptFastW)
    {
        kind = Kind;
        displayName = DisplayName;
        stapmW = StapmW;
        pptSlowW = PptSlowW;
        pptFastW = PptFastW;
    }
}

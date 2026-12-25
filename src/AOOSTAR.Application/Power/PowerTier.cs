using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.Power;

/// <summary>
/// 档位判定结果（SDS v1.2.9 #108 的"区间推断 · 占位"）。
/// </summary>
/// <remarks>
/// <para>
/// <b>"读不到"与"无法判定"必须是两个值</b>：前者是三分量有 <c>null</c>（通道没读上来），
/// 后者是读到了但落位不唯一或落在所有区间之外。合成一个值会让 UI 既无法解释"为什么没有档位"，
/// 也会诱使实现拿 0 去补空值——那正是 #108 明令禁止的折叠。
/// </para>
/// </remarks>
public enum PowerTierKind
{
    /// <summary>任一分量读不到：<b>不做任何判定</b>。</summary>
    Unknown = 0,

    /// <summary>安静（档位带 28–42 W）。</summary>
    Silent = 1,

    /// <summary>平衡（档位带 38–56 W）。</summary>
    Balanced = 2,

    /// <summary>性能（档位带 43–70 W）。</summary>
    Performance = 3,

    /// <summary>读到了，但落位不唯一（带交叠下候选多于一个）或不在任何区间。</summary>
    Indeterminate = 4,
}

/// <summary>档位判定的结果。<see cref="Kind"/> 是唯一结论，不含任何展示文案（文案属于 UI）。</summary>
/// <param name="Kind">判定结论。</param>
public sealed record PowerTierResult(PowerTierKind Kind)
{
    /// <summary>是否得到了一个确定的档位（安静 / 平衡 / 性能）。</summary>
    public bool IsDetermined => Kind is PowerTierKind.Silent or PowerTierKind.Balanced or PowerTierKind.Performance;
}

/// <summary>
/// 由功耗三元组推断所处档位（档位带来源 = <see cref="PowerPreset.BandOf"/>，2026-11-04 统一）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是"推断"</b>：应用能看到的只是 PM table 里的当前 limit，而不是"哪个档位被选中"这个事件。
/// 档位带之间允许交叠（28–42 / 38–56 / 43–70，M10-4 单值化后相邻档的目标值彼此贴近），
/// 用户随手写入的自定义值也可能落在带与带之间，所以规则必须允许"无法判定"这个结论。
/// </para>
/// <para>
/// <b>为什么边界要 Fast 印证、印证不出就报"无法判定"</b>：带交叠下 STAPM 单独定位可能命中多档
/// （例如 45 同时在平衡带与性能带），Fast 必须把候选收敛到唯一；收敛不出（多候选或零候选）时，
/// 猜错的代价是不对称的——用户看到"性能档"却只有 45 W，会去查风扇/温度/是否被降频，
/// 而真相只是我们猜错了一档。报"无法判定"至少是真的；#108 的验收口径也明确写了"不猜"。
/// </para>
/// <para>
/// <b>为什么不在这里读硬件</b>：本类只做纯计算（输入 = <see cref="PowerReadDto"/>），
/// 这样档位规则可以被用例逐条钉死，而"读数从哪来"始终只有 <c>power.read</c> 一条通路。
/// </para>
/// </remarks>
public static class PowerTier
{
    /// <summary>
    /// 档位<b>识别</b>是否已用真机指纹校准（仍为 <c>false</c>：没做过 BIOS 三档指纹采集）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>2026-11-04 复核后维持在 false</b>（曾一度置 true，被独立审核打回）。原因是两件事被混为一谈：
    /// </para>
    /// <list type="number">
    /// <item>档位<b>带</b>的数值已定稿：28–42 / 38–56 / 43–70（允许交叠），依据 M10 grill 裁决
    /// （见 <see cref="PowerPreset.BandOf"/>）。这部分已经不需要再"待校准"。</item>
    /// <item>但"读数能不能反推 BIOS 那档"仍未经校准：带边界是产品约定，不是实测边界；
    /// 而 370 出厂基线 54/54/65（BIOS 为平衡档）会被判成"性能"——
    /// 这正是"推断"与"事实"的差距，必须继续在内部记录。</item>
    /// </list>
    /// <para>
    /// 因此本常量继续为 false。<b>M10-4 起 UI 不再展示"待校准"徽标与"（区间推断）"后缀</b>
    /// （用户裁决：功耗页只保留档位选项与当前选中）——这个常量降级为内部记录项，
    /// 提醒"推断未校准"这件事本身；真正置 true 的条件是把 BIOS 三档指纹采齐
    /// （Silent/Balanced/Performance 各记三元组并逐项比对）。
    /// </para>
    /// </remarks>
    public const bool IsCalibrated = false;

    // 区间不再在这里定义：全仓唯一来源是 PowerPreset.BandOf（2026-11-04 合并）。
    // 曾经这里有第二套（45–54 / 54–65 / 65–70），与 BandOf（35–40 / 45–54 / 54–65）互相矛盾——
    // 写入静音档 15 W 后本类会判"无法判定"，UI 就出现了"能写进去但说不清在哪档"。

    /// <summary>
    /// 推断档位：STAPM 定出候选档集（带交叠，可能多档），Fast 印证把候选收敛到唯一，
    /// 收敛不出（多候选或零候选）即无法判定。
    /// </summary>
    /// <param name="read">一次只读快照（三分量任一为 <c>null</c> → <see cref="PowerTierKind.Unknown"/>）。</param>
    /// <returns>判定结果；永不返回 <c>null</c>。</returns>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> 为 null。</exception>
    public static PowerTierResult Infer(PowerReadDto read, bool gt37 = false)
    {
        ArgumentNullException.ThrowIfNull(read);

        // 空值不参与推断：拿 0 补空会把"没读到"变成"0 W 的某个档"，那是最糟的一种自信。
        if (read.StapmW is not { } stapm || read.PptSlowW is null || read.PptFastW is not { } fast)
        {
            return new PowerTierResult(PowerTierKind.Unknown);
        }

        // 候选集 + Fast 交集消歧（M10-4）：带交叠后 STAPM 单独定位不再唯一
        // （stapm 45 同时落平衡带 38–56 与性能带 43–70），Fast 必须把候选收敛到唯一：
        // stapm 40 fast 54 → {安静,平衡}∩{平衡,性能} = 平衡 ✓；自定义 45/45/45 → 双候选 → 无法判定 ✓。
        // Respect device-specific triples, not just the shared desktop bands.
        foreach (var preset in PowerDefaults.Catalog.Where(row => row.IsGt37 == gt37).SelectMany(row => row.Presets).Where(p => p.BandOverride != null))
        {
            if (Math.Abs(stapm - preset.StapmW) <= 0.5 && Math.Abs(fast - preset.PptFastW) <= 0.5 &&
                Math.Abs(read.PptSlowW.Value - preset.PptSlowW) <= 0.5)
                return new PowerTierResult(preset.Kind switch
                {
                    PowerModeKind.Quiet => PowerTierKind.Silent,
                    PowerModeKind.Balanced => PowerTierKind.Balanced,
                    PowerModeKind.Performance => PowerTierKind.Performance,
                    _ => PowerTierKind.Indeterminate
                });
        }
        if (gt37) return new PowerTierResult(PowerTierKind.Indeterminate);
        return new PowerTierResult(TierOf(stapm, fast) ?? PowerTierKind.Indeterminate);
    }

    /// <summary>
    /// STAPM 候选集与 Fast 印证的交集；恰一档时返回该档，多档或零档返回 <c>null</c>（无法判定）。
    /// </summary>
    /// <remarks>
    /// 带交叠（28–42 / 38–56 / 43–70）后"首中即返"失效——stapm 40 会先中安静带，
    /// 而 fast 54 根本不在安静带里，误判"无法判定"。候选集 + 交集是交叠带下唯一诚实的定位法。
    /// </remarks>
    private static PowerTierKind? TierOf(double stapm, double fast)
    {
        var confirmed = default(PowerTierKind?);
        foreach (var tier in new[] { PowerTierKind.Silent, PowerTierKind.Balanced, PowerTierKind.Performance })
        {
            // 候选 = STAPM 落带的档；再用 Fast 同带印证过滤。
            if (InRange(stapm, tier) && InRange(fast, tier))
            {
                if (confirmed is not null)
                {
                    return null;
                }

                confirmed = tier;
            }
        }

        return confirmed;
    }

    /// <summary>值是否落在该档的档位带内（闭区间，来源见 <see cref="PowerPreset.BandOf"/>）。</summary>
    private static bool InRange(double value, PowerTierKind tier) =>
        PowerPreset.BandOf(ToModeKind(tier)) is { } band && value >= band.MinW && value <= band.MaxW;

    /// <summary>
    /// 推断用的档位枚举 → 预设枚举。
    /// </summary>
    /// <remarks>
    /// 两套枚举不是历史遗留的重复：<see cref="PowerTierKind"/> 描述"读数像哪一档"（含 Unknown/Indeterminate），
    /// <see cref="PowerModeKind"/> 描述"要写哪一档"（含 Manual）。职责不同，但档位带必须同一份，
    /// 所以在这里做一次显式映射，而不是各自维护区间。
    /// </remarks>
    private static PowerModeKind ToModeKind(PowerTierKind tier) => tier switch
    {
        PowerTierKind.Silent => PowerModeKind.Quiet,
        PowerTierKind.Balanced => PowerModeKind.Balanced,
        PowerTierKind.Performance => PowerModeKind.Performance,
        _ => PowerModeKind.Manual,
    };
}

namespace AOOSTAR.Domain.Power;

/// <summary>档位偏好的持久化记录（SDS v1.2 §8.6：<c>%ProgramData%\AOOSTARController\power-preset.json</c>）。</summary>
/// <remarks>
/// <para>
/// <b>它存的是偏好，不是限值</b>（§4 冲突表对 <c>#90</c> 的裁决）：三个功耗限值永远不落盘，
/// 恢复靠固件基线；这里只有"用户上次选了哪一档"与"开机要不要自动恢复"两个事实。
/// </para>
/// <para>
/// <b><see cref="Preset"/> 与 <see cref="Custom"/> 互斥</b>（2026-11-06 自定义恢复设计 §2.1）：
/// <list type="bullet">
/// <item>只有 <see cref="Preset"/> = 最近一次生效的是出厂档位；</item>
/// <item>只有 <see cref="Custom"/> = 最近一次生效的是自定义三元组；</item>
/// <item>两者都为 <c>null</c> = 只存过开关（settings-only），没有任何可恢复目标；</item>
/// <item>两者都非 <c>null</c> = <b>非法</b>，读侧按"无记录"处理。</item>
/// </list>
/// 互斥是"最后生效者胜"的直接编码：一条记录只能描述一个现场，两个都写等于让下次开机
/// 在两种解释之间二选一，而任何选择都会把用户的另一半设置覆盖掉。
/// </para>
/// <para>
/// <b>为什么用 <see cref="PowerLimitTriple"/> 而不是 <see cref="PowerLimitTarget"/> 存自定义值</b>：
/// 后者三个分量各自可空，"半套值"是它的合法状态；但一条可恢复的偏好必须是齐全的三元组，
/// 残缺记录在写入时就该降级成 settings-only。用不可空的类型把这条约束前移到类型上，
/// 比在每个读取点写三处 <c>is null</c> 判断更难写错。
/// </para>
/// <para>
/// <b><see cref="Preset"/> 可为 <c>null</c></b>：用户可能只关掉自动恢复而从没成功写过档位
/// （<c>power.preset</c> 省略 <c>preset</c> 的 settings-only 路径），或者最近一次生效的是自定义值。
/// 此时记录仍然存在，只是没有档位名可恢复。
/// </para>
/// </remarks>
/// <param name="Preset">档位名（<c>quiet</c>/<c>balanced</c>/<c>performance</c>，小写规范形）；没有档位可恢复时为 <c>null</c>。</param>
/// <param name="AutoApplyOnBoot">开机自动恢复开关；文件里缺失时按 <c>true</c>（§8.6 读取规则）。</param>
/// <param name="UpdatedAt">最后一次写入时刻（UTC）。</param>
/// <param name="Custom">
/// 最近一次成功生效的自定义三元组（<c>STAPM / PPT-fast / PPT-slow</c>）；与 <paramref name="Preset"/> 互斥。
/// 读侧还会校验"有限、&gt; 0、<c>STAPM ≤ SLOW ≤ FAST</c>"，不满足即整条记录非法。
/// </param>
public sealed record PowerPresetRecord(
    string? Preset,
    bool AutoApplyOnBoot,
    DateTimeOffset UpdatedAt,
    PowerLimitTriple? Custom = null);

/// <summary>偏好文件读取结论的四态（2026-11-06 自定义恢复设计 · 审核 P2-3 / P2-5 落地）。</summary>
/// <remarks>
/// <para>
/// <b>为什么不能只有"有记录 / 没记录"</b>：写路径是"读 → 拼 → 写"，读失败若折成"没记录"，
/// 拼出来的记录会用缺省值补字段——用户关掉的自动恢复会被一次瞬时的 ACL/共享冲突<b>静默打开</b>。
/// 读失败与"确实没写过"必须是两个结论：前者不许写，后者可以写。
/// </para>
/// <para>
/// <b>"版本不是 1"按 <see cref="Unreadable"/> 而不是 <see cref="Invalid"/></b>：
/// 更高版本写的文件在我们眼里"字段不认识"，用本版本的四字段覆盖它等于把未来版本的设置整份抹掉；
/// 归到 Unreadable 就把"不要碰这份文件"这个判断留在了读侧。
/// </para>
/// </remarks>
public enum PowerPresetReadStatus
{
    /// <summary>文件或目录不存在：从没写过（或已被删）。可以按缺省值写一条新记录。</summary>
    Missing = 0,

    /// <summary>读到一条合法记录。</summary>
    Ok = 1,

    /// <summary>内容非法（坏 JSON / 字段类型不对 / 互斥冲突 / custom 校验失败）。可以覆盖自愈。</summary>
    Invalid = 2,

    /// <summary>读不出来（IO / ACL / 共享冲突 / 未知格式版本）。<b>不得覆盖</b>。</summary>
    Unreadable = 3,
}

/// <summary>
/// 一次偏好读取的完整结论：<see cref="Status"/> 是"能不能信这份文件"，
/// <see cref="Record"/> 只在 <see cref="PowerPresetReadStatus.Ok"/> 时非空。
/// </summary>
/// <param name="Status">四态结论。</param>
/// <param name="Record">读到的记录；非 <see cref="PowerPresetReadStatus.Ok"/> 时恒为 <c>null</c>。</param>
public readonly record struct PowerPresetReadResult(PowerPresetReadStatus Status, PowerPresetRecord? Record)
{
    // A new record inherits the same default as the first successful preset write.
    public bool? BootPreference => Status switch
    {
        PowerPresetReadStatus.Missing => true,
        PowerPresetReadStatus.Ok => Record?.AutoApplyOnBoot,
        _ => null
    };
}

/// <summary>档位偏好存储端口：Domain 定义、Infrastructure 实现（Application 不写盘，计划 v0.3 P1-5）。</summary>
/// <remarks>
/// <b>三个方法都不抛</b>：偏好文件损坏/写失败只影响"下次开机自动恢复到哪一档"，
/// 把它升级成异常会让一次无关紧要的读写失败打断写硬件的主流程。
/// 调用方以返回值判断成败并自行留审计。
/// </remarks>
public interface IPowerPresetStore
{
    /// <summary>读偏好并区分四态；不抛。</summary>
    /// <remarks>写路径必须用它（<see cref="PowerPresetReadStatus.Unreadable"/> 时放弃本次写）。</remarks>
    PowerPresetReadResult Read();

    /// <summary>
    /// 读偏好记录；四态折成"有/没有"（只为兼容既有调用点，<b>新代码用 <see cref="Read"/></b>）。
    /// </summary>
    /// <remarks>
    /// 折叠会丢掉"读不出来"与"没写过"的区别——只读展示可以接受（读到 <c>null</c> 就显示"未知"），
    /// 但任何"读改写"都用它会静默覆盖用户的开关。
    /// </remarks>
    PowerPresetRecord? TryRead() => Read().Record;

    /// <summary>原子替换写入（临时文件 + 替换）；写失败返回 <c>false</c>，不抛。</summary>
    bool TryWrite(PowerPresetRecord record);
}

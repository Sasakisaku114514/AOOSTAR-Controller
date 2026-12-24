namespace AOOSTAR.Domain.Power;

/// <summary>
/// 一对功耗限值三元组（W），语义顺序 <c>STAPM / PPT-fast / PPT-slow</c>（SDS v1.2 §8.7）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么在 Domain 里再定义一个而不是复用 provider 的私有类型</b>：pending 的读取方是
/// Application/Service 层，它引用不到 <c>AOOSTAR.Adapters.Smu</c> 里的私有嵌套类型（计划 v0.6 P1-2）。
/// </para>
/// <para>
/// <b>为什么不加构造期不变量</b>：这个类型同时承载"读到的当前值""事务写前快照""写入目标"三种语义，
/// 其中写前快照可能来自损坏文件的部分字段，构造期抛异常会把"文件坏了"变成"进程起不来"。
/// 不变量（<c>STAPM ≤ Slow ≤ Fast</c>）由 provider 的写前校验与读回校验负责。
/// </para>
/// </remarks>
public readonly record struct PowerLimitTriple(double StapmW, double FastW, double SlowW);

/// <summary>写事务 pending 文件的四态（SDS v1.2 §8.7.2）。</summary>
/// <remarks>
/// 用四态而不是 bool，是因为"文件不存在"与"文件存在但读不出来"必须区分：
/// 前者是干净的（从没写过），后者不能当成干净（读失败 ≠ 没写过）。
/// </remarks>
public enum PowerTransactionState
{
    /// <summary>没有 pending 文件（从没写过，或上次事务已收敛）。</summary>
    Absent = 0,

    /// <summary>事务已开始、未确认完成（崩溃/强杀/超时）。构造期<b>封印</b>。</summary>
    Begun = 1,

    /// <summary>事务全部成功。构造期<b>不封印</b>。</summary>
    Committed = 2,

    /// <summary>文件存在但读不出来（ACL / 共享冲突 / IO）。构造期<b>封印</b>。</summary>
    Unreadable = 3,
}

/// <summary>
/// pending 快照：<see cref="Target"/> 仅在 <see cref="PowerTransactionState.Committed"/> 时非空。
/// </summary>
/// <param name="State">四态。</param>
/// <param name="Target">上次提交的写入目标（仅诊断/审计，恢复不用它）。</param>
public sealed record PowerSealSnapshot(PowerTransactionState State, PowerLimitTriple? Target);

/// <summary>
/// pending 状态读取端口（provider 构造期与 Service 自动恢复共用，SDS v1.2 §8.7.2）。
/// </summary>
/// <remarks>
/// <b>判据写死在这里</b>（SDS v1.2 §8.7.2 要求）：<br/>
/// - <see cref="PowerTransactionState.Absent"/> 是 <c>File.Exists</c> 为 false，
/// <b>或读时抛 <see cref="FileNotFoundException"/></b>（Exists 之后被删的竞态 → 重新判定为 Absent）；<br/>
/// - <see cref="PowerTransactionState.Unreadable"/> 是文件存在但<b>读不出来</b>（ACL 拒绝、共享冲突、IO 错误）；<br/>
/// - <b>内容解析失败（损坏）不是 Unreadable，按 <see cref="PowerTransactionState.Begun"/> 处理</b>：
/// begun 可以走 <c>before</c> 收敛，Unreadable 只能人工介入——把"内容坏"判成"读不出"会让一次
/// 可自愈的损坏变成需要删文件的故障。
/// </remarks>
public interface IPowerSealInspector
{
    /// <summary>读取 pending 快照（不抛：读失败落 <see cref="PowerTransactionState.Unreadable"/>）。</summary>
    /// <returns>四态快照；<c>Target</c> 仅 Committed 时非空。</returns>
    PowerSealSnapshot Read();
}

/// <summary>
/// 固件基线端口（SDS v1.2 §8.7.3）：<c>%ProgramData%\AOOSTARController\trust\power-baseline.json</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>只捕获一次、永不覆盖</b>：覆盖等于把用户改过的值当固件值。
/// </para>
/// <para>
/// <b><see cref="IsTrusted"/> 只影响"能否证明非上浮"</b>（§8.8.3）：ACL 收紧失败/
/// 基线缺失时纯降额仍然放行，只有"目标高于当前值且无法与基线比较"才要求确认。
/// 不退回"信任可篡改文件"。
/// </para>
/// </remarks>
public interface IPowerBaselineStore
{
    /// <summary>读基线；缺失/非法返回 false（<paramref name="baseline"/> 为 default）。</summary>
    /// <param name="baseline">读到的基线三元组。</param>
    /// <returns>成功读到合法基线返回 true。</returns>
    bool TryRead(out PowerLimitTriple baseline);

    /// <summary>捕获基线（原子写）；已存在则<b>不覆盖</b>。</summary>
    /// <param name="baseline">固件基线三元组。</param>
    /// <param name="at">捕获时刻（UTC）。</param>
    /// <returns>本次真正写入返回 true；已存在或写失败返回 false。</returns>
    bool TryCaptureOnce(PowerLimitTriple baseline, DateTimeOffset at);

    /// <summary>基线目录是否已收紧为"仅 SYSTEM + Administrators 可写，Users 只读"。</summary>
    /// <remarks>ACL 收紧失败（非 NTFS / 权限不足）或目录不可用时为 false，且<b>不抛、不阻断</b>。</remarks>
    bool IsTrusted { get; }
}

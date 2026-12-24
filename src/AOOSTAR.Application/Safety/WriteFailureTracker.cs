using AOOSTAR.Domain;

namespace AOOSTAR.Application.Safety;

/// <summary>
/// 写失败滑窗的<b>持有者</b>（SDS §3.3 规则 5、§6.5）：把每次写结果折算成"是否应当触发
/// <see cref="WriteFailedEvent"/>"，并在触发后清零。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这一层包装</b>：领域层的 <see cref="WriteFailureWindow"/> 只提供纯逻辑
/// （<c>Record(at, success)</c> + <c>ShouldTripAt(now)</c>），它不知道"哪些错误码算写失败"，
/// 也不知道"触发之后该怎么办"。SDS §3.3 规则 5 把这两件事划给 <c>ControlWorker</c>；
/// 本类是那条义务的可测试载体，让 <c>ControlWorker</c> 不必同时管状态机、回退与计数口径。
/// </para>
/// <para>
/// <b>计入集（写死，不跟随枚举"自动全收"）</b>：
/// <list type="bullet">
/// <item><see cref="ErrorCode.WriteVerifyFailed"/>：写完了但读不回来（读回 <c>null</c>）。</item>
/// <item><see cref="ErrorCode.ReadbackMismatch"/>：写完了、读回来了，但偏差超容差。</item>
/// </list>
/// 这两条的共同点是「<b>已经下发到硬件、结果不明或不对</b>」，也就是"这次写到底动了什么"无法确认。
/// </para>
/// <para>
/// <b>不计入集与逐条理由</b>（每一条都是有人问过"为什么不计数"的地方）：
/// <list type="bullet">
/// <item><see cref="ErrorCode.DeviceBusy"/>：设备门超时 / 被回退抢占。<b>这一拍根本没写进去</b>，
/// 且它大概率只是采样争用。把它计入意味着<b>一次正常的温度回退期间的 3 次抢占就能把用户锁死</b>
/// —— 安全机制变成故障源的典型形态（SDS §3.3 规则 5 的原文裁决）。</item>
/// <item><see cref="ErrorCode.ControlUnavailable"/>：通道不存在 / 不可写 / 回退执行期间禁写。
/// 这是"能力或时序问题"，不是"写坏了"；把它计入会让"用户点了一下不支持的风扇"变成一次锁定计数。</item>
/// <item><see cref="ErrorCode.OutOfRange"/>：<b>参数校验拦下的，命令根本没到硬件</b>
/// （连 NaN 都在这一层被拒）。没有任何硬件副作用，不构成写失败。
/// 反过来讲，如果参数错误也计数，那么上层一个单位换算 bug 就能稳定地 3 次锁死用户，
/// 而现场看到的却是"硬件写坏了" —— 诊断方向直接跑偏。</item>
/// <item><see cref="ErrorCode.Stale"/>：<c>expectedStateVersion</c> 不匹配，是 UI 的乐观并发失败，
/// 刷新后重试即可；不涉及硬件。</item>
/// <item><see cref="ErrorCode.RateLimited"/>：调用方超过下发频率，属协议限流，未写入。</item>
/// <item><see cref="ErrorCode.Unauthorized"/>：身份/握手/seq 校验失败，未写入。</item>
/// <item><see cref="ErrorCode.LeaseNotHeld"/>：没租约就没下发，未写入。</item>
/// <item><see cref="ErrorCode.NotSupported"/> / <see cref="ErrorCode.DriverUnavailable"/>：
/// 通道或驱动不可用，写路径在到达硬件前就返回了；这是能力/环境问题，
/// 由能力清单降级表达，不该累计成"用户把风扇写坏了"。</item>
/// <item><see cref="ErrorCode.ProtocolMismatch"/> / <see cref="ErrorCode.LeaseHeldByOther"/> /
/// <see cref="ErrorCode.AuditUnavailable"/> / <see cref="ErrorCode.SafeMode"/>：
/// 都是<b>准入失败</b>（协议版本、租约、审计 fail-closed、安全模式），命令从未下发。</item>
/// <item><see cref="ErrorCode.Internal"/>：实现缺陷的兜底码。它<b>不</b>表示"已下发但结果不明"
/// —— 把它计入等于"任何一处与写入无关的内部 bug 都能锁死用户"，与 <see cref="ErrorCode.DeviceBusy"/>
/// 同理。真正"已下发但结果不明"的形态必须由适配器显式映射成上面两个码之一。</item>
/// <item><see cref="ErrorCode.Ok"/>：成功，<b>清零</b>（见下）。</item>
/// </list>
/// </para>
/// <para>
/// <b>没有 <c>WriteTimeout</c> 码</b>：当前 <see cref="ErrorCode"/> 里不存在（SDS §3.1 的数值锁定表），
/// 因此"写超时"只能经由 <see cref="ErrorCode.WriteVerifyFailed"/> 表达（读不回 = 失败）。
/// 若后续枚举新增写超时类错误码，<see cref="IsCounted"/> 必须同步更新并补用例。
/// </para>
/// <para>
/// <b>"不计入"必须留下可观测痕迹（M4 修订 B5）</b>：白名单式判定的风险不在"多算"（多算只会更早回退，
/// 是安全方向），而在<b>"漏算"</b>——如果适配器把真实的写失败误映射成
/// <see cref="ErrorCode.Internal"/> 之类的码，滑窗永远不触发、审计上也没有痕迹，
/// 故障现场就表现为"风扇卡在某个占空比、系统全程绿灯"。
/// 因此凡是"既不计入也不清零"的码，都会累加 <see cref="UnattributedFailures"/>
/// 并调审计钩子（文案只含枚举名，不含用户输入）。
/// 这条计数<b>不参与</b>任何安全判定（计入与否仍由 <see cref="IsCounted"/> 单独决定），
/// 它唯一的作用是让"没人认领的失败"在日志与指标里可见。
/// </para>
/// <para>
/// <b>任一次成功即清零</b>（SDS §3.3 规则 5）。实现上把 <see cref="ErrorCode.Ok"/> 直接喂给
/// <see cref="WriteFailureWindow.Record"/> 的 <c>success: true</c>，由领域层负责"清空"语义，
/// 应用层不重复实现一遍（两处各写一份，迟早会出现一处忘了清）。
/// </para>
/// <para>
/// <b>触发后自动清零，以及为什么必须这样</b>：<see cref="Record"/> 返回 <see langword="true"/> 时窗口已被清空。
/// 若不自动清，下一拍只要再失败一次（窗口里仍是 3 条旧记录）就会<b>再次</b>返回 true，
/// <c>ControlWorker</c> 会重复投递 <see cref="WriteFailedEvent"/>，
/// 状态机就会在 Locked 上反复收到同一个事件（虽然矩阵里是幂等的，但审计链会被刷屏，
/// 且"回退失败 → 重复告警"会掩盖真正的失败原因）。
/// 因此契约写死：<b>返回 true 的那一次，必须由调用方投一次 <see cref="WriteFailedEvent"/>，
/// 不得因为"再检查一次"之类的理由重复投递</b>。
/// </para>
/// <para>
/// <b>线程安全</b>：写路径可能来自 IPC 线程（<c>fan.set</c>）与 1 Hz 曲线线程，两者都会调用
/// <see cref="Record"/>；用 <see langword="lock"/> 保护整个"记录 + 判定 + 清零"，
/// 保证同一次越阈值只被一个线程看到。
/// </para>
/// </remarks>
public sealed class WriteFailureTracker
{
    private readonly object _gate = new();
    private readonly SafetyPolicy _policy;
    private readonly Action<string>? _audit;

    private WriteFailureWindow _window;
    private long _unattributedFailures;

    /// <summary>按安全策略创建（阈值与窗口取自 <see cref="SafetyPolicy"/>，不硬编码 3 / 5 min）。</summary>
    /// <param name="policy">安全策略。</param>
    /// <param name="audit">
    /// 审计钩子（M4-C 接审计链）。只在"既不计入也不清零"的码上被调用（见类型注释的 B5），
    /// 文案形如 <c>write-unattributed:Internal</c>，<b>不含用户输入</b>（SDS §8）。
    /// 钩子抛出的异常会被收敛：计数口径的正确性优先于留痕。
    /// </param>
    public WriteFailureTracker(SafetyPolicy policy, Action<string>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(policy);

        _policy = policy;
        _audit = audit;
        _window = new WriteFailureWindow(policy);
    }

    /// <summary>窗口内的失败次数（诊断用；判定一律用 <see cref="Record"/> 的返回值）。</summary>
    public int FailureCount
    {
        get
        {
            lock (_gate)
            {
                return _window.FailureCount;
            }
        }
    }

    /// <summary>
    /// 累计的"未被认领的失败"次数：既不计入滑窗、也不清零的那些码的调用次数。
    /// </summary>
    /// <remarks>
    /// 非零只说明"写路径上出现了没有被口径覆盖的结果码"，<b>不代表</b>硬件有问题；
    /// 它的用途是让 B5 描述的那种"适配器把真实写失败映射成 Internal"在指标上可见。
    /// </remarks>
    public long UnattributedFailures => Volatile.Read(ref _unattributedFailures);

    /// <summary>该错误码是否计入写失败滑窗（计入集见类型注释，写死并可测）。</summary>
    /// <remarks>
    /// 白名单式判定对"漏算"是 fail-open 的（新增一个码却忘了归类 → 它既不计数也不报警），
    /// 因此 <c>WriteFailureTrackerTests.每个错误码都必须被显式归类</c> 会用
    /// <see cref="Enum.GetValues{TEnum}"/> 穷举，要求每个值都落进三类之一。
    /// </remarks>
    public static bool IsCounted(ErrorCode code) =>
        code is ErrorCode.WriteVerifyFailed or ErrorCode.ReadbackMismatch;

    /// <summary>
    /// 该错误码是否属于「<b>已明确归类为不计入、且不需要留痕</b>」的那些码。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 与 <see cref="IsCounted"/> 的关系：本方法只对「不计入」这一侧做细分，两条<b>互斥</b>
    /// （<c>IsCounted(x) &amp;&amp; IsExplicitlyIgnored(x)</c> 必须是 false）。
    /// </para>
    /// <para>
    /// <b>为什么要再分一层</b>：如果所有「不计入」的码都计 <see cref="UnattributedFailures"/>
    /// 并写审计，那么一次正常的温度回退期间，被 Fallback 抢占的写会成串返回
    /// <see cref="ErrorCode.DeviceBusy"/>，一次回退就能在持久审计链里刷出几十条
    /// <c>write-unattributed</c>——噪音会淹没真正的信号，而
    /// <see cref="UnattributedFailures"/> 这一项指标也会从「有人误映射了失败」退化成
    /// 「系统有多忙」，彻底失去诊断价值。
    /// </para>
    /// <para>
    /// 因此：<b>这里列出的是「我们想清楚了为什么不计数」的码</b>（校验拦下的、没轮到我们写、
    /// 能力缺失、认证失败、协议不匹配……每一条都是"根本没到硬件"或"到了但不是失败"）；
    /// 而<b>没被这条规则覆盖的码</b>（例如 <see cref="ErrorCode.Internal"/>，以及将来新增
    /// 却忘了归类的码）才是真正「没人认领」的，必须留痕。
    /// </para>
    /// </remarks>
    public static bool IsExplicitlyIgnored(ErrorCode code) => code switch
    {
        // 校验在本地就拦下了，压根没有下发（§3.3 规则 4 的顺序保证）。
        ErrorCode.OutOfRange or ErrorCode.Stale => true,

        // 没轮到我们写：被回退抢占 / 控制通道此刻不属于我们 / 能力就不支持。
        ErrorCode.DeviceBusy or ErrorCode.ControlUnavailable or ErrorCode.NotSupported => true,

        // 认证与协议面：不是硬件结果。
        ErrorCode.Unauthorized or ErrorCode.LeaseNotHeld or ErrorCode.LeaseHeldByOther
            or ErrorCode.ProtocolMismatch => true,

        // 让路或整体降级：本来就不该产生"写失败"这一结论。
        ErrorCode.RateLimited or ErrorCode.SafeMode or ErrorCode.DriverUnavailable
            or ErrorCode.AuditUnavailable => true,

        // 只读的存储明细路径（SDS §3.1 的 smart.detail）：这四个码只会由"读一块盘的 SMART"产生，
        // 与写硬件无关。归到这里而不是"未归类"，是为了不让一次 CDI 读盘失败在指标上
        // 冒充"有人把写失败误映射了"——那会让 write-unattributed 失去诊断价值。
        ErrorCode.CdiMissing or ErrorCode.CdiTimeout or ErrorCode.CdiParseEmpty
            or ErrorCode.CdiNoMatch => true,

        // 其余（含 Internal）一律"未归类"，计 UnattributedFailures 并留痕。
        _ => false,
    };

    /// <summary>
    /// 记录一次写结果。
    /// </summary>
    /// <param name="at">该次写入的时刻（由调用方从 <see cref="TimeProvider"/> 取，本类不读时钟）。</param>
    /// <param name="code">写结果码。</param>
    /// <returns>
    /// <see langword="true"/> = 本次达到阈值，调用方<b>应当且只能</b>投递一次
    /// <see cref="WriteFailedEvent"/>（窗口已被本方法清零，不会连续两次返回 true）。
    /// </returns>
    public bool Record(DateTimeOffset at, ErrorCode code)
    {
        if (code == ErrorCode.Ok)
        {
            // 任一次成功即清零（SDS §3.3 规则 5）。交给领域层做清空语义。
            lock (_gate)
            {
                _window.Record(at, success: true);
            }

            return false;
        }

        if (!IsCounted(code))
        {
            // 不计数，也<b>不</b>清零：DeviceBusy 之类的"没写进去"既不是失败也不是成功，
            // 若让它清零，一串抢占就会把真实的写失败记录擦掉。
            //
            // 但"留痕"只针对<b>没人认领</b>的码（见 IsExplicitlyIgnored 的 remarks）：
            // 明确归过类的码（抢占/校验/认证/降级）不写审计，否则一次回退能刷出几十条，
            // 把 UnattributedFailures 从"有人误映射了失败"退化成"系统有多忙"。
            if (!IsExplicitlyIgnored(code))
            {
                Interlocked.Increment(ref _unattributedFailures);
                Audit("write-unattributed:" + code);
            }

            return false;
        }

        lock (_gate)
        {
            _window.Record(at, success: false);

            if (!_window.ShouldTripAt(at))
            {
                return false;
            }

            // 触发后立即清零：避免下一拍重复触发（见类型注释）。
            // 用同一个字段而不是新建实例，是为了让诊断侧的 FailureCount 立刻可见 0。
            _window = new WriteFailureWindow(_policy);
            return true;
        }
    }

    /// <summary>
    /// 调审计钩子。失败<b>不得</b>影响计数：这里可能处在写路径上，
    /// 而"这次写到底算不算失败"的裁决比一条留痕更重要（写类 op 的 fail-closed 由 M4-C 在协议层做）。
    /// </summary>
    private void Audit(string message)
    {
        if (_audit is null)
        {
            return;
        }

        try
        {
            _audit(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计写入器（M4-C）可能因磁盘/ACL 失败而抛；计数口径不能因此中断。
        }
    }
}

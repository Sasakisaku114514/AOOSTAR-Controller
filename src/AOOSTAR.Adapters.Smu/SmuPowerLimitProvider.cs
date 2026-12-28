using System.Globalization;
using AOOSTAR.Adapters.Smu.PawnIo;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Adapters.Smu;

/// <summary>SMU 功耗限制适配器——P0-R3 真实实现。</summary>
/// <remarks>
/// <para>
/// <b>三层 395 硬闸 + 型号闸</b>：<see cref="ProbeAsync"/> 只有编译期通道、<c>AOOSTAR_ALLOW_SMU_WRITE=1</c>、
/// CPUID family/model 白名单、以及一次成功的只读快照全部满足时才返回 <c>IsWritable=true</c>。
/// 任何一层不满足都恒 <c>false</c> 并留审计——<b>不可写就不报范围</b>。
/// </para>
/// <para>
/// <b>写事务（一次 ApplyAsync 内部）</b>：
/// <list type="number">
/// <item>写前快照（版本必须在 0x5D0008/09/0B；三元组不全 → 一个字节都不写）。</item>
/// <item>首笔写前落盘 <c>power-write.pending</c>（<c>state=begun</c> + 本次写前三元组，原子替换），
/// 写不进去 → 拒写；事务全部成功后改 <c>state=committed</c> + 目标。</item>
/// <item>方向化写入：升档 <c>Fast→Slow→Stapm</c>，降档 <c>Stapm→Slow→Fast</c>；
/// 每个分量<b>先发 MP1 再发 RSMU</b>（同一 mW 值），<b>两条都发完</b>才 ≥100 ms 静默 + 读回 + 不变量校验
/// （SDS v1.2 §2.2；MP1 写完立刻读回必然读到旧值，见 <c>docs/impl/m10-0-channel-experiment.md</c>）。</item>
/// <item>任一条超时/忙 → <b>封印</b>（进程内只读），绝不"下一拍再试"；
/// <b>提交超时/忙</b>即使读回显示已生效也照样封印（"不保证未执行"是通道不可信的证据）；
/// 读回不符且至少一条通道为 Ok → 封印；两条都明确拒绝且读回不符 → 回滚、<b>不封印</b>（确定未执行）；
/// 不变量违例 → 立即停 + 回滚（最多一次）。</item>
/// <item>回滚失败 / 延迟读回失败 → 审计 <c>power-rollback-failed</c> / <c>power-write-unconfirmed</c>，同样封印。</item>
/// </list>
/// </para>
/// <para>
/// <b>启动基线语义（v1.2 replaced）</b>：恢复目标改为<b>固件基线</b>
/// （<see cref="IPowerBaselineStore"/>，<c>%ProgramData%\AOOSTARController\trust\power-baseline.json</c>），
/// 不再是"本进程首笔写前读到的值"——后者若在别人写过之后启动，就是别人的值。
/// 构造期按 pending 四态判定：<c>Begun</c> / <c>Unreadable</c> → 本轮<b>封印只读</b>；
/// <c>Committed</c> / <c>Absent</c> → 正常可写。
/// </para>
/// <para>
/// <b>单飞</b>：<see cref="ApplyAsync"/> 与 <see cref="RestoreAsync"/> 共用一把异步锁；
/// 并发调用排队而不是并行写 SMU。读取（<see cref="ReadAsync"/>）不加这把锁——它不改变硬件状态。
/// </para>
/// </remarks>
public sealed class SmuPowerLimitProvider : IPowerLimitProvider
{
    /// <summary>未过门/封印时的通道标识。</summary>
    public const string UnverifiedChannelKind = "smu-unverified";

    /// <summary>过门后的通道标识（审计用）。</summary>
    public const string ChannelKind = "smu-pawnio";

    /// <summary>硬夹下界（W，SDS v1.2 §2.1：M10-1 由 30 改为 15）。</summary>
    /// <remarks>
    /// <b>单一来源</b>：直接引用 <see cref="PowerDefaults.DefaultHardMinW"/>，不独立写字面量。
    /// 两处各写一个字面量时，"目录说 15、provider 说 30"这种漂移只能靠断言发现；
    /// 单一来源下它在物理上不可能发生（同一 <c>const</c> 被两处内联）。
    /// </remarks>
    public const double HardMinW = PowerDefaults.DefaultHardMinW;

    /// <summary>硬夹上界（W，SDS §8.2）。</summary>
    public const double HardMaxW = 70.0;

    /// <summary>写后最小静默。</summary>
    public static readonly TimeSpan MinimumSilence = TimeSpan.FromMilliseconds(100);

    /// <summary>读回与写入值的允许偏差（W，G4 判据）。</summary>
    public const double ReadbackToleranceW = 1.0;

    /// <summary>判定"值发生变化"的最小量（W）。</summary>
    private const double ChangeEpsilonW = 0.01;

    /// <summary>PM table 版本白名单（Strix 家族）。</summary>
    /// <summary>
    /// 认可的 PM table 版本（不在表内 → 不猜布局，<see cref="ReadTriple"/> 返回 null）。
    /// </summary>
    /// <remarks>
    /// <b>0x5D000x 是 Strix（Zen5）</b>；<b>0x4C0009 是 Zen4 APU</b>（2026-11-25 在 204 /
    /// Ryzen 9 PRO 8945HS 实测：version=0x4C0009，读出 STAPM 54 W / PPT fast 65 W / PPT slow 54 W，
    /// 与性能档字段物理吻合，说明三个 float 的偏移（0x0 / 0x8 / 0x10）与 Strix 相同）。
    /// <b>0x450005 是 Zen3+ Rembrandt</b>（2026-12-03 在 242 / Ryzen 7 7735U 实测：
    /// version=0x450005、size=0xD54、读出 STAPM 15 W / PPT fast 25 W / PPT slow 15 W，
    /// 与 7735U 安静档物理吻合，偏移同前）。
    /// <b>只登记实测过的版本</b>：同族其它变体在实测之前不得加入——版本号不同意味着布局
    /// 可能不同，猜一次就是把别的字段当功耗上限写下去。
    /// </remarks>
    private static readonly uint[] KnownTableVersions = { 0x5D0008, 0x5D0009, 0x5D000B, 0x4C0009, 0x450005 };

    /// <summary>延迟读回的时刻（相对写入完成）：1 s / 10 s / 60 s。</summary>
    private static readonly TimeSpan[] DefaultReadbackDelays =
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(9),
        TimeSpan.FromSeconds(50),
    };


    private readonly ISmuMailbox _mailbox;
    private readonly object _mailboxSync = new();
    private readonly ISmuWriteGate _writeGate;
    private readonly TimeProvider _time;
    private readonly Action<string>? _audit;
    private readonly PowerSealStore _sealStore;
    private readonly IPowerBaselineStore _baselineStore;
    private readonly TimeSpan _silence;
    private readonly TimeSpan[] _readbackDelays;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _singleFlight = new(1, 1);
    private readonly double _hardMinW;
    private readonly double _hardMaxW;
    private readonly bool _nex395;
    private readonly bool _gt37;
    private readonly bool _orderedTransition;
    private readonly double? _sustainedMaxW;

    public Func<PowerWriteCondition> WriteCondition { private get; set; } = () => PowerWriteCondition.Normal;
    private int _sealed;
    private bool _pendingReductionAtStartup;
    private bool _restoreReductionOnly;
    private volatile PowerVerification? _verification;
    private CancellationTokenSource? _watch;

    /// <summary>只读形态（stub / No-Go 表达）：无通道、门禁恒拒。</summary>
    /// <param name="timeProvider">时钟。</param>
    public SmuPowerLimitProvider(TimeProvider? timeProvider = null)
        : this(new UnavailableSmuMailbox(), SmuWriteGate.AlwaysDenied, timeProvider)
    {
    }

    /// <summary>真实装配。</summary>
    /// <param name="mailbox">SMU 邮箱。</param>
    /// <param name="writeGate">三层硬闸。</param>
    /// <param name="timeProvider">时钟；<c>null</c> = 系统时钟。</param>
    /// <param name="audit">审计钩子（固定串 + 数值，不含用户输入）。</param>
    /// <param name="sealStore">封印标记；<c>null</c> = 生产路径。</param>
    /// <param name="silence">写后静默，默认 100 ms；<b>不得小于 100 ms</b>。</param>
    /// <param name="readbackDelays">三次延迟读回的间隔，默认 1/9/50 s（绝对 1/10/60 s）。</param>
    /// <param name="delay">延迟实现；<c>null</c> = <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。</param>
    /// <param name="baselineStore">固件基线；<c>null</c> = 禁用（调用方必须按 CPU/SKU/BIOS 身份显式提供）。</param>
    /// <exception cref="ArgumentNullException">必需依赖为 null。</exception>
    /// <exception cref="ArgumentOutOfRangeException">静默小于 100 ms 或读回间隔为负。</exception>
    public SmuPowerLimitProvider(
        ISmuMailbox mailbox,
        ISmuWriteGate writeGate,
        TimeProvider? timeProvider = null,
        Action<string>? audit = null,
        PowerSealStore? sealStore = null,
        TimeSpan? silence = null,
        IReadOnlyList<TimeSpan>? readbackDelays = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IPowerBaselineStore? baselineStore = null,
        PowerDefaults? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(mailbox);
        ArgumentNullException.ThrowIfNull(writeGate);

        _mailbox = mailbox;
        _writeGate = writeGate;
        _time = timeProvider ?? TimeProvider.System;
        _audit = audit;
        _sealStore = sealStore ?? PowerSealStore.Default;
        _baselineStore = baselineStore ?? PowerBaselineStore.Unavailable;
        // 2026-12-03：硬夹按本机白名单（7735U 为 10–35），未注入回落全局常量。
        _hardMinW = defaults?.HardMinW ?? HardMinW;
        _hardMaxW = defaults?.HardMaxW ?? HardMaxW;
        _nex395 = defaults is { CpuFamily: 0x1A, CpuModel: 0x70 };
        _gt37 = defaults?.IsGt37 == true;
        _orderedTransition = defaults is not null;
        _sustainedMaxW = defaults?.SustainedMaxW;

        _silence = silence ?? MinimumSilence;
        if (_silence < MinimumSilence)
        {
            throw new ArgumentOutOfRangeException(nameof(silence), _silence, "写后静默不得小于 100 ms（SDS §18.5）。");
        }

        _readbackDelays = readbackDelays is null ? DefaultReadbackDelays : readbackDelays.ToArray();
        if (_readbackDelays.Length != 3 || _readbackDelays.Any(d => d < TimeSpan.Zero))
        {
            throw new ArgumentOutOfRangeException(nameof(readbackDelays), "读回间隔必须是三个非负值。");
        }

        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));

        // 构造期四态判定（SDS v1.2 §8.7.2）：Begun/Unreadable 封印，Committed/Absent 正常。
        // 封印不持久化：每次进程启动重新读一次，瞬时读失败（杀毒独占、共享冲突）下次启动自动恢复。
        var snapshot = _sealStore.Read();
        switch (snapshot.State)
        {
            case PowerTransactionState.Begun:
                _sealed = 1;
                _pendingReductionAtStartup = snapshot.ReductionOnly;
                Audit("power-sealed:previous-write-unrestored");
                break;
            case PowerTransactionState.Unreadable:
                _sealed = 1;
                Audit("power-sealed:seal-store-unreadable:" + _sealStore.FilePath);
                break;
            case PowerTransactionState.Committed:
            case PowerTransactionState.Absent:
            default:
                break;
        }
    }

    /// <summary>是否已封印（进程内只读）。探测器据此判定"本轮不可能再写"。</summary>
    public bool IsSealed => Volatile.Read(ref _sealed) != 0;

    // Run before capability detection. Never replay an interrupted request or raise a limit.
    public bool TryReconcileStartupReduction()
    {
        if (!_singleFlight.Wait(0)) return false;
        try
        {
            if (!_pendingReductionAtStartup || !IsSealed || !_orderedTransition) return false;
            _pendingReductionAtStartup = false;
            if (!_sealStore.TryGetPendingReduction(out var before, out var record)) return false;
            var expected = AtMailboxPrecision(before);
            if (!PowerReduction.Valid(expected) ||
                !TryValidateTarget(new(expected.StapmW, expected.FastW, expected.SlowW), out _))
                return false;

            uint? version = null;
            for (int i = 0; i < 3; i++)
            {
                if (i != 0) Thread.Sleep(MinimumSilence);
                if (!_writeGate.Evaluate().Allowed || !_mailbox.IsChannelReady) return false;
                var sample = ReadTriple(out var detail, out var table);
                if (sample != expected || (version.HasValue && version != table))
                {
                    Audit($"power-reconcile:held:sample={i + 1}:pm=0x{table:X}:reason={detail}:observed={sample}:before={expected}");
                    return false;
                }
                version = table;
            }
            if (!_sealStore.ConfirmUnchangedReduction(record, expected, _time.GetUtcNow())) return false;
            Volatile.Write(ref _sealed, 0);
            Audit("power-reconcile:unchanged-reduction:samples=3:written=False");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Audit("power-reconcile:held:" + ex.GetType().Name);
            return false;
        }
        finally { _singleFlight.Release(); }
    }

    /// <summary>
    /// 当前读通道标识（诊断用；进 <c>power.read</c> 的 <c>channelKind</c>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么由 provider 自己回答、而不是装配点写死常量</b>：模块未通过大小/哈希校验时通道是
    /// <see cref="UnverifiedChannelKind"/>，装配点写死 <see cref="ChannelKind"/> 会让现场把
    /// "模块没加载"读成"通道正常"。判据与 <see cref="ProbeAsync"/> 同源（同一个 <c>IsChannelReady</c>），
    /// 因此不会出现"探测说没就绪、DTO 说 smu-pawnio"的两套真相。
    /// </remarks>
    public string EffectiveChannelKind => _mailbox.IsChannelReady ? ChannelKind : UnverifiedChannelKind;

    /// <inheritdoc />
    public Task<PowerLimitInfo> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_sealed != 0)
        {
            return Task.FromResult(ReadOnlyInfo());
        }

        var gate = _writeGate.Evaluate();
        if (!gate.Allowed)
        {
            Audit("power-probe:read-only:" + gate.Detail);
            return Task.FromResult(ReadOnlyInfo());
        }

        // P2-8 / G1：IsChannelReady 即执行器 IsModuleLoaded——模块 blob 未通过
        // 大小/哈希校验时连读都不具备前提，不能报可写。
        if (!_mailbox.IsChannelReady)
        {
            Audit("power-probe:channel-unavailable:" + _mailbox.ChannelDetail);
            return Task.FromResult(ReadOnlyInfo());
        }

        var triple = ReadTriple(out var detail);
        if (triple is null)
        {
            Audit("power-probe:snapshot-unavailable:" + detail);
            return Task.FromResult(ReadOnlyInfo());
        }

        if (!InvariantHolds(triple.Value))
        {
            Audit("power-probe:snapshot-invariant");
            return Task.FromResult(ReadOnlyInfo());
        }

        // 2026-12-03：探针回报本机硬夹（7735U 为 10–35），UI 滑块据此取值。
        return Task.FromResult(new PowerLimitInfo(true, _hardMinW, _hardMaxW, ChannelKind) { SustainedMaxW = _sustainedMaxW });
    }

    /// <inheritdoc />
    public Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var at = _time.GetUtcNow();
        var triple = ReadTriple(out _);
        if (triple is null)
        {
            return Task.FromResult(new PowerLimitSnapshot(null, null, null, at) { Verification = _verification });
        }

        return Task.FromResult(new PowerLimitSnapshot(
            triple.Value.StapmW,
            triple.Value.FastW,
            triple.Value.SlowW,
            at) { Verification = _verification });
    }

    /// <inheritdoc />
    public Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct)
        => ApplyAsync(target, PowerVerifyProfile.Full, ct);

    /// <inheritdoc />
    public async Task<PowerApplyResult> ApplyAsync(
        PowerLimitTarget target,
        PowerVerifyProfile verify,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();

        // 启动档只缩短"等多久"，不缩短"校验什么"：不变量校验、mismatch 封印、回滚、
        // pending 事务语义全部照旧（见 PowerVerifyProfile 的说明）。
        //
        // 形状：仍三次读回（构造期契约要求恰好三个非负值），但第三档归零 =
        // "不再等 60 s，与第二档同一时刻再读一次"。前两档沿用注入值，
        // 这样测试注入零延迟时不会被真实的 1 s + 9 s 拖慢。
        var delays = verify == PowerVerifyProfile.Startup
            ? new[] { _readbackDelays[0], _readbackDelays[1], TimeSpan.Zero }
            : _readbackDelays;

        var at = _time.GetUtcNow();

        // 第二个并发 apply 只等一小会儿（2026-11-13 审核 P1-3）：旧行为是无限等，
        // 而一次事务最长 61 s——UI 上表现为"点了没反应"，用户会以为按钮坏了，再点一次又排进队列。
        // 恢复路径（RestoreAsync）**不设**这个上限：停机恢复必须跑完，宁可排队。
        if (!await _singleFlight.WaitAsync(SingleFlightWait, ct).ConfigureAwait(false))
        {
            Audit("power-apply-busy:single-flight-timeout");
            return Failure(ErrorCode.DeviceBusy, at);
        }

        try
        {
            if (_sealed != 0)
            {
                Audit("power-sealed:write-rejected");
                return Failure(ErrorCode.NotSupported, at);
            }

            var gate = _writeGate.Evaluate();
            if (!gate.Allowed)
            {
                Audit("power-write-denied:" + gate.Detail);
                return Failure(ErrorCode.NotSupported, at);
            }

            if (!_mailbox.IsChannelReady)
            {
                Audit("power-write-denied:channel-unavailable:" + _mailbox.ChannelDetail);
                return Failure(ErrorCode.NotSupported, at);
            }

            var reducing = verify == PowerVerifyProfile.ReductionOnly;
            var condition = WriteCondition();
            if (condition == PowerWriteCondition.Blocked || (!reducing && condition != PowerWriteCondition.Normal))
                return Failure(ErrorCode.ControlUnavailable, at);

            if (!TryValidateTarget(target, out var requested))
            {
                Audit("power-target-out-of-range");
                return Failure(ErrorCode.OutOfRange, at);
            }

            var pre = ReadTriple(out var detail);
            if (pre is null)
            {
                Audit("power-snapshot-unavailable:" + detail);
                return Failure(ErrorCode.NotSupported, at);
            }

            if (reducing && !PowerReduction.Allows(pre.Value, target))
            {
                Audit("power-reduction:target-not-lower");
                return Failure(ErrorCode.OutOfRange, at);
            }
            if (!InvariantHolds(pre.Value))
            {
                Audit("power-snapshot-invariant");
                return Failure(ErrorCode.NotSupported, at);
            }

            // 首次写入前把「写前值」登记为固件基线。
            // 为什么必须在这里：恢复路径（RestoreAsync）要求存在可信基线，而 TryCaptureOnce
            // 此前只被「开机自动恢复」路径调用 → 普通机器的**首次**写入必然 baseline-unavailable，
            // 表现为"能力声明可写、read 也正常，preset 就是 NotSupported"
            // （2026-11-25 在 204 上实测踩到）。
            // TryCaptureOnce 本身是"只捕获一次"语义：已有基线时拒绝覆盖，
            // 不会把用户后来改过的值冒充出厂值。
            _baselineStore.TryCaptureOnce(pre.Value, at);

            if (!TryBuildPlan(pre.Value, requested, out var plan, out var planDetail))
            {
                Audit("power-plan-rejected:" + planDetail);
                return Failure(ErrorCode.OutOfRange, at);
            }

            // 注：这里不存在"目标与当前一致则零写"的分支——TryValidateTarget 已拒绝全 null 目标，
            // 而 TryBuildPlan 对每个非 null 请求分量都产出一笔写（同值也写，G4 读回才有一致判据），
            // 因此 plan.Count == 0 不可达；同值写入是"显式设定"语义，不是 no-op。

            if (reducing && plan.All(step => step.Milliwatts / 1000d == ComponentValue(pre.Value, step.Component)))
                return Failure(ErrorCode.OutOfRange, at);

            var written = new List<WriteStep>(plan.Count);
            foreach (var step in plan)
            {
                if (reducing && step.Milliwatts / 1000d == ComponentValue(pre.Value, step.Component)) continue;
                condition = WriteCondition();
                if (condition == PowerWriteCondition.Blocked || (!reducing && condition != PowerWriteCondition.Normal) ||
                    (reducing && !CanLowerStep(step)))
                {
                    Audit("power-write-stopped:condition-or-limits-changed");
                    if (written.Count > 0) Seal("partial-transition");
                    return Failure(ErrorCode.ControlUnavailable, at);
                }
                if (written.Count == 0)
                {
                    if (!_sealStore.BeginTransition(pre.Value, at, reducing))
                    {
                        Audit("power-seal-store-unavailable");
                        return Failure(ErrorCode.NotSupported, at);
                    }
                    StopWatch();
                }
                var outcome = await WriteAndConfirmAsync(step, gate.Detail, ct,
                    acceptEcho: verify == PowerVerifyProfile.Interactive).ConfigureAwait(false);

                if (outcome.Kind == StepKind.Ok)
                {
                    written.Add(step);
                    continue;
                }

                if (outcome.Kind == StepKind.Unconfirmed)
                {
                    // 已经封印：不再写、不回滚（回滚本身也是一次未确认的写）。
                    // 码沿用步骤结论（超时/忙 = DeviceBusy；读回不符 = ReadbackMismatch）。
                    return Failure(outcome.Code, at);
                }

                // Replaying the old high limits is unsafe during a protective reduction.
                if (reducing && (written.Count != 0 || outcome.Kind == StepKind.InvariantViolated))
                {
                    Seal("partial-reduction");
                    return Failure(outcome.Code, at);
                }
                if (outcome.Kind == StepKind.InvariantViolated)
                {
                    // 这一步的写已经落地（只是读回的三元组非法），回滚必须把它算进去，
                    // 否则"回滚到写前快照"会漏掉最后一个已写分量。
                    written.Add(step);
                    Audit("power-invariant-violated");
                }

                // StepKind.Rejected 不进 written：两条通道都明确拒绝 ⇒ 确定未执行，
                // 该分量没有需要撤销的东西；把它塞回滚集合反而可能因回滚失败变成 rollback-failed + 封印。
                if (written.Count > 0)
                {
                    if (!await RollbackAsync(pre.Value, written, gate.Detail, ct).ConfigureAwait(false))
                    {
                        Seal("rollback-failed");
                        Audit("power-rollback-failed");
                        return Failure(ErrorCode.ReadbackMismatch, at);
                    }

                    // 回滚成功 = 已退回写前状态 = 状态已知（SDS §8.6 判据表）：必须删 pending，
                    // 否则下次启动必然按 begun 封印、自动恢复被跳过，而 M10-2 没有 UI 出口。
                    DeletePendingAfterKnownState();
                    return Failure(outcome.Code, at);
                }

                // written 为空 ⇒ 走到这里的只有 Rejected（两条通道都明确拒绝、确定未执行）。
                // 同样属于"状态已知"，删 pending 后下次可再试（P0-3）。
                if (outcome.Kind == StepKind.Rejected)
                {
                    DeletePendingAfterKnownState();
                }

                return Failure(outcome.Code, at);
            }

            if (verify is PowerVerifyProfile.Interactive or PowerVerifyProfile.ReductionOnly)
            {
                // Record submission separately from the asynchronous PM table verification.
                var targetTriple = new PowerLimitTriple(requested.StapmW ?? pre.Value.StapmW,
                    requested.FastW ?? pre.Value.FastW, requested.SlowW ?? pre.Value.SlowW);
                if (!_sealStore.MarkCommitted(targetTriple, _time.GetUtcNow(), reducing))
                {
                    Seal("mark-committed-failed");
                    return Failure(ErrorCode.NotSupported, at);
                }

                var id = Guid.NewGuid();
                _verification = new PowerVerification(id, PowerVerification.Pending);
                _watch = new CancellationTokenSource();
                // Check even the unchanged components omitted from the reduction writes.
                _ = ObserveAsync(id, plan, _watch.Token);
                return new PowerApplyResult(ErrorCode.Ok, null, null, null, null, _time.GetUtcNow())
                    { VerificationId = id };
            }

            var readbacks = await DelayedReadbacksAsync(pre.Value, written, gate.Detail, delays, ct).ConfigureAwait(false);
            if (readbacks.Ok)
            {
                // 事务全部成功 → 落 committed + 本次目标（SDS v1.2 §8.7.1 写序第 2 步）。
                var committed = new PowerLimitTriple(
                    requested.StapmW ?? pre.Value.StapmW,
                    requested.FastW ?? pre.Value.FastW,
                    requested.SlowW ?? pre.Value.SlowW);

                if (!_sealStore.MarkCommitted(committed, _time.GetUtcNow()))
                {
                    // 硬件已写成功但"已提交"没落盘：pending 仍是 begun ⇒ 下次启动封印。
                    // 不能静默返回 Ok（那会让"重启即封印"重新变成无解释现象），按失败报告；
                    // 硬件状态仍可由 RestoreAsync（Begun → before）收敛。
                    Audit("power-write-unconfirmed:mark-committed-failed");
                    return Failure(ErrorCode.NotSupported, at);
                }

                return new PowerApplyResult(
                    ErrorCode.Ok,
                    readbacks.OneSecondStapmW,
                    readbacks.TenSecondStapmW,
                    readbacks.SixtySecondStapmW,
                    SteadyPackagePowerW: null,
                    AppliedAt: at);
            }

            // 回滚成功（延迟读回期间不变量违例且已退回写前状态）同样属于"状态已知"：删 pending。
            if (readbacks.RolledBack)
            {
                DeletePendingAfterKnownState();
            }

            return Failure(readbacks.Code, at);
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>四态分派</b>：<c>Absent</c> → 幂等 Ok（从没写过，无可恢复）；
    /// <c>Committed</c> → 读固件基线回写；<c>Begun</c> → 封印态恢复（目标 = pending 的 <c>before</c>）；
    /// <c>Unreadable</c> → Seal + <c>NotSupported</c>（读失败 ≠ 干净；不猜、不删 pending）。
    /// </remarks>
    public async Task<ErrorCode> RestoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await _singleFlight.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StopWatch();
            var snapshot = _sealStore.Read();
            _restoreReductionOnly = snapshot.ReductionOnly;
            switch (snapshot.State)
            {
                case PowerTransactionState.Absent:
                    // 从没写过：没有需要恢复的东西，幂等返回成功（关机路径每次都调）。
                    return ErrorCode.Ok;

                case PowerTransactionState.Committed:
                    return await RestoreToFirmwareBaselineAsync(ct).ConfigureAwait(false);

                case PowerTransactionState.Begun:
                    // 封印态的唯一出口是「恢复」（写硬件三原则「失效即恢复」）。
                    // G4 实测（2026-10-31）证明旧语义「封印态连恢复都拒」是死锁：pending 在盘上时
                    // 每个新进程启动即封印，残留值永远无法收敛，只能人工删文件。
                    // 恢复目标 = pending 里的写前快照（§8.7.1：before 是 last-known-good）。
                    return await RestoreWhileSealedAsync(ct).ConfigureAwait(false);

                case PowerTransactionState.Unreadable:
                default:
                    Seal("seal-store-unreadable");
                    Audit("power-sealed:seal-store-unreadable:" + _sealStore.FilePath);
                    return ErrorCode.NotSupported;
            }
        }
        finally
        {
            _singleFlight.Release();
        }
    }

    /// <summary><c>Committed</c> 恢复：恢复目标 = <b>固件基线</b>，不是本次写入的 target。</summary>
    /// <remarks>
    /// <b>基线读不到 → Seal + <c>NotSupported</c>，且不删 pending</b>：从没写过（<c>Absent</c>）
    /// 与"写过但不知道固件值"是两种状态，后者不能装作收敛成功。
    /// </remarks>
    private async Task<ErrorCode> RestoreToFirmwareBaselineAsync(CancellationToken ct)
    {
        // 目标来源按可信度排序：可信基线 > 我们自己记录的写前值 > 无（拒绝恢复）。
        // 为什么要这一层：基线文件在不支持 ACL 收紧的环境（非 NTFS、权限不足）里可被普通用户改，
        // 而恢复路径**不过双闸**（§8.7.4）——它是唯一"外部数据直接写进 SMU"的通道。
        // 拿被改成 70 W 的文件当恢复目标，等于绕过所有上浮保护。
        var hasBaseline = _baselineStore.TryRead(out var baseline);
        if (!hasBaseline || !_baselineStore.IsTrusted)
        {
            if (_sealStore.TryReadBefore(out var fallback))
            {
                // 降级：用 pending 里我们亲眼看到的写前值。它不是"出厂值"，但是真实观测值，
                // 比一个可被篡改的文件可靠。审计必须标明用了降级路径。
                baseline = fallback;
                Audit(hasBaseline
                    ? "restore:baseline-untrusted;fallback=before"
                    : "restore:baseline-unavailable;fallback=before");
            }
            else
            {
                Seal(hasBaseline ? "restore-baseline-untrusted" : "restore-baseline-unavailable");
                Audit("power-restore-baseline-unavailable");
                return ErrorCode.NotSupported;
            }
        }

        // 无论来源都必须过硬夹：恢复是唯一不过双闸的写路径，越界目标一律不写。
        if (!InRestoreClamp(baseline.StapmW) || !InRestoreClamp(baseline.FastW) || !InRestoreClamp(baseline.SlowW))
        {
            Seal("restore-target-out-of-range");
            Audit(string.Create(
                CultureInfo.InvariantCulture,
                $"power-restore-target-out-of-range:stapm={baseline.StapmW:F1};fast={baseline.FastW:F1};slow={baseline.SlowW:F1}"));
            return ErrorCode.NotSupported;
        }

        var gate = _writeGate.Evaluate();
        if (!gate.Allowed)
        {
            Audit("power-restore-denied:" + gate.Detail);
            return ErrorCode.NotSupported;
        }

        var current = ReadTriple(out var detail);
        if (current is null)
        {
            Audit("power-restore-snapshot-unavailable:" + detail);
            return ErrorCode.NotSupported;
        }

        if (SameTriple(current.Value, baseline))
        {
            // P2-6：删不掉 = 下一次启动会误判"上次没恢复"而误封印，不能静默吞掉。
            if (!_sealStore.Delete())
            {
                Seal("seal-store-delete-failed");
                Audit("power-seal-store-delete-failed");
                return ErrorCode.ReadbackMismatch;
            }

            Audit("restore:firmware-baseline");
            return ErrorCode.Ok;
        }

        // 计划先建、再落 pending（审核 P2-1）：plan 被拒（restore 场景里 mixed-direction 很常见）
        // 时状态其实已知，不该留下 begun 让下次启动无条件封印。
        var requested = new RequestedTriple(baseline.StapmW, baseline.SlowW, baseline.FastW);
        if (!TryBuildPlan(current.Value, requested, out var plan, out var planDetail))
        {
            Audit("power-restore-plan-rejected:" + planDetail);
            _ = _sealStore.Delete();
            return ErrorCode.NotSupported;
        }

        // 恢复事务自身的 before = 恢复目标（基线），不是恢复前当前值（SDS §8.7.1 例外）：
        // 否则恢复中途崩溃会收敛到"恢复前的值"而不是基线。
        if (!MayRestore(current.Value, baseline)) return ErrorCode.ControlUnavailable;
        if (!_sealStore.BeginTransition(baseline, _time.GetUtcNow(), _restoreReductionOnly))
        {
            Audit("power-seal-store-unavailable");
            return ErrorCode.NotSupported;
        }

        foreach (var step in plan)
        {
            if (!MayRestoreStep(step, _restoreReductionOnly)) return ErrorCode.ControlUnavailable;
            var outcome = await WriteAndConfirmAsync(step, gate.Detail, ct).ConfigureAwait(false);
            if (outcome.Kind != StepKind.Ok)
            {
                if (outcome.Kind != StepKind.Unconfirmed)
                {
                    Seal("restore-failed");
                }

                Audit("power-restore-failed");
                return ErrorCode.ReadbackMismatch;
            }
        }

        if (!_sealStore.Delete())
        {
            // 标记删不掉 = 下一次启动会误判"上次没恢复"。这不能静默：必须报告失败并封印。
            Seal("seal-store-delete-failed");
            Audit("power-seal-store-delete-failed");
            return ErrorCode.ReadbackMismatch;
        }

        Audit("restore:firmware-baseline");
        return ErrorCode.Ok;
    }

    /// <summary>
    /// 封印态恢复：目标 = pending 写前快照；仍过三层写闸 + 完整写事务 + 读回确认；
    /// 成功清 pending，封印保持；任何失败保持封印与 pending（下轮再试或人工介入）。
    /// </summary>
    private async Task<ErrorCode> RestoreWhileSealedAsync(CancellationToken ct)
    {
        Audit("power-sealed:restore-attempt");

        var gate = _writeGate.Evaluate();
        if (!gate.Allowed)
        {
            Audit("power-sealed:restore-denied:" + gate.Detail);
            return ErrorCode.NotSupported;
        }

        if (!_sealStore.TryReadBefore(out var baseline))
        {
            // pending 读不到/损坏：恢复目标无从谈起，只能人工介入（删 pending + 重启）。
            Audit("power-sealed:restore-target-unavailable");
            return ErrorCode.NotSupported;
        }

        // 值域闸（与 RestoreToFirmwareBaselineAsync 的同一条，2026-11-13 审核 P0-1）：
        // pending 落在 %ProgramData%\AOOSTARController 下，普通用户可写、磁盘损坏也能造出越界值，
        // 而 TryBuildPlan 只校验 STAPM ≤ Slow ≤ Fast、WriteAndConfirm 把毫瓦原样发进邮箱。
        // 少了这一道，一次篡改/损坏就会在下一次停机时把 1000 W 这类值写进 SMU。
        if (!InRestoreClamp(baseline.StapmW) || !InRestoreClamp(baseline.FastW) || !InRestoreClamp(baseline.SlowW))
        {
            Seal("sealed-restore-target-out-of-range");
            Audit(string.Create(
                CultureInfo.InvariantCulture,
                $"power-sealed:restore-target-out-of-range:stapm={baseline.StapmW:F1};fast={baseline.FastW:F1};slow={baseline.SlowW:F1}"));

            // 隔离可疑 pending（改名保留证据，不删）：删掉会让下次启动把它当成"从没写过"，
            // 一次篡改被洗成正常；留着又会让每次启动都撞同一道闸。
            var quarantined = _sealStore.Quarantine("out-of-range");
            Audit(quarantined is null
                ? "power-sealed:restore-target-quarantine-failed"
                : "power-sealed:restore-target-quarantined:" + Path.GetFileName(quarantined));

            // pending 不可信，但"可信基线"仍是已知良好状态：退回基线恢复（它自带值域闸与写闸）。
            // 基线不可用/不可信时它返回 NotSupported，与本次拒写同结论。
            var baselineCode = await RestoreToFirmwareBaselineAsync(ct).ConfigureAwait(false);
            return baselineCode == ErrorCode.Ok ? ErrorCode.Ok : ErrorCode.NotSupported;
        }

        var current = ReadTriple(out var readDetail);
        if (current is null)
        {
            Audit("power-sealed:restore-snapshot-unavailable:" + readDetail);
            return ErrorCode.NotSupported;
        }

        if (SameTriple(current.Value, baseline))
        {
            if (!_sealStore.Delete())
            {
                Audit("power-seal-store-delete-failed");
                return ErrorCode.ReadbackMismatch;
            }

            Audit("restore:startup-baseline");
            Audit("power-sealed:restore-completed");
            return ErrorCode.Ok;
        }

        var requested = new RequestedTriple(baseline.StapmW, baseline.SlowW, baseline.FastW);
        if (!TryBuildPlan(current.Value, requested, out var plan, out var planDetail))
        {
            Audit("power-sealed:restore-plan-rejected:" + planDetail);
            return ErrorCode.NotSupported;
        }

        if (!MayRestore(current.Value, baseline)) return ErrorCode.ControlUnavailable;
        foreach (var step in plan)
        {
            if (!MayRestoreStep(step, _restoreReductionOnly)) return ErrorCode.ControlUnavailable;
            var outcome = await WriteAndConfirmAsync(step, gate.Detail, ct).ConfigureAwait(false);
            if (outcome.Kind != StepKind.Ok)
            {
                Audit("power-sealed:restore-failed:" + outcome.Code);
                return ErrorCode.ReadbackMismatch;
            }
        }

        if (!_sealStore.Delete())
        {
            Audit("power-seal-store-delete-failed");
            return ErrorCode.ReadbackMismatch;
        }

        Audit("restore:startup-baseline");
        Audit("power-sealed:restore-completed");
        return ErrorCode.Ok;
    }

    /// <summary>单步写：发 MP1 → 发 RSMU → ≥100 ms 静默 → 读回 + 不变量 + 值校验。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么两条命令都发完才读回</b>：M10-0 A1 已证"MP1 写完立刻读回读到的仍是旧值"（固件接受命令却不采纳）。
    /// 若在 MP1 之后读回，正常写入会被判成 <c>ReadbackMismatch</c> 并封印——把一个本可用的功能直接锁死。
    /// 这是判据与物理时序的耦合，不是实现细节（<c>docs/impl/m10-0-channel-experiment.md</c>）。
    /// </para>
    /// <para>
    /// <b>为什么 MP1 明确拒绝也要照发 RSMU</b>：双写是幂等兼容手段（两通道写同一个 mW 值），
    /// 只认 MP1 与只认 RSMU 的 SKU 结果因此相同。任一条通道非 Ok 都<b>不构成失败</b>，
    /// 该分量成败只由读回裁决；把"任一条非 Ok"当失败，会让只认 MP1 的 SKU 每次写都被回滚。
    /// </para>
    /// <para>
    /// <b>失败分支只有四格</b>（§2.2 表，实现时不得合并）：超时/忙 → 封印且不再发后续命令；
    /// 读回 = 目标 → 成功（通道组合无关）；读回 ≠ 目标且至少一条 Ok → 封印；
    /// 读回 ≠ 目标且两条都明确拒绝 → 回滚、不封印。
    /// </para>
    /// </remarks>
    private async Task<StepOutcome> WriteAndConfirmAsync(WriteStep step, string cpuDetail, CancellationToken ct, bool acceptEcho = false)
    {
        PawnIoExecution mp1;
        lock (_mailboxSync) mp1 = _mailbox.Send(step.Mp1Command, step.Milliwatts);
        AuditNonOkChannel("mp1", mp1.Status);

        if (IsAmbiguous(mp1.Status))
        {
            // 第 1 格：MP1 就没答复 ⇒ 后面一条都不发（状态未知时叠加写会让状态彻底不可知）。
            return await HandleAmbiguousSubmissionAsync(
                    step, mp1.Status, rsmuStatus: null, Rsp0Of(mp1), rsmuRsp0: 0, cpuDetail, ct)
                .ConfigureAwait(false);
        }

        PawnIoExecution rsmu;
        lock (_mailboxSync) rsmu = _mailbox.Send(step.RsmuCommand, step.Milliwatts);
        AuditNonOkChannel("rsmu", rsmu.Status);

        if (IsAmbiguous(rsmu.Status))
        {
            // 第 1 格（RSMU 侧）：MP1 已发是事实，不补发、不回滚，直接封印取证。
            return await HandleAmbiguousSubmissionAsync(
                    step, mp1.Status, rsmu.Status, Rsp0Of(mp1), Rsp0Of(rsmu), cpuDetail, ct)
                .ConfigureAwait(false);
        }

        // 静默期：模块内部已经把 RSP 握手做完了；我方再等 ≥100 ms（一个分量一次，不是每通道一次），
        // 避免"刚写完就读到缓存值"把一次未落地的写判成成功（SDS §18.5 / v1.2 §2.2）。
        await _delay(_silence, ct).ConfigureAwait(false);

        // A matching RSMU reply confirms the submitted limit without a synchronous PM read.
        // MP1 "Ok" alone is inconclusive on both Strix Point and Halo. Older firmware
        // without a target echo must still prove acceptance before we report success.
        if (acceptEcho && rsmu.Status == SmuChannelStatus.Ok && Rsp0Of(rsmu) == step.Milliwatts)
        {
            Audit(FormatWriteAudit(step, mp1.Status, rsmu.Status, Rsp0Of(mp1), Rsp0Of(rsmu), "Acknowledged", cpuDetail));
            return new StepOutcome(StepKind.Ok, ErrorCode.Ok);
        }
        if (acceptEcho && mp1.Status != SmuChannelStatus.Ok && rsmu.Status != SmuChannelStatus.Ok)
            return new StepOutcome(StepKind.Rejected, MapRejectionError(mp1.Status, rsmu.Status));

        var post = ReadTriple(out var detail);
        if (post is null)
        {
            Seal("readback-unavailable:" + detail);
            return new StepOutcome(StepKind.Unconfirmed, ErrorCode.ReadbackMismatch);
        }

        if (!InvariantHolds(post.Value))
        {
            Audit("power-invariant-violated");
            return new StepOutcome(StepKind.InvariantViolated, ErrorCode.ReadbackMismatch);
        }

        var actual = ComponentValue(post.Value, step.Component);
        var matched = actual is { } value && Math.Abs(value - step.TargetW) <= ReadbackToleranceW;

        Audit(FormatWriteAudit(
            step, mp1.Status, rsmu.Status, Rsp0Of(mp1), Rsp0Of(rsmu), matched ? "Ok" : "ReadbackMismatch", cpuDetail));

        if (matched)
        {
            // 第 2 格：读回 = 目标 ⇒ 至少一条生效（F3：两通道写同一个值 ⇒ 通道无关）。
            return new StepOutcome(StepKind.Ok, ErrorCode.Ok);
        }

        if (mp1.Status == SmuChannelStatus.Ok || rsmu.Status == SmuChannelStatus.Ok)
        {
            // 第 3 格：有通道声称成功却没落地 ⇒ 最终状态不可信，封印（沿用原文口径，不重试）。
            // 审计只记实际值与目标值：读回反映的是最后一条成功写入的值，据此推断"某通道失败"是错的。
            Seal("readback-mismatch");
            Audit(string.Create(
                CultureInfo.InvariantCulture,
                $"power-readback-mismatch:expected={step.TargetW:F3};actual={(actual is { } observed ? observed.ToString("F3", CultureInfo.InvariantCulture) : "unavailable")}"));
            return new StepOutcome(StepKind.Unconfirmed, ErrorCode.ReadbackMismatch);
        }

        // 第 4 格（红线的唯一例外）：两条都明确拒绝（Failed/UnknownCmd，且非超时/忙）⇒ 确定未执行。
        // 判据是"确定性"：封印防的是"状态未知时继续写"，而两条通道都明确拒绝时状态已知（没写进去）。
        // 该分量因此<b>不进回滚集合</b>——它压根没落地，再写一遍反而可能自己失败并把"可恢复"变成"rollback-failed + 封印"。
        return new StepOutcome(StepKind.Rejected, MapRejectionError(mp1.Status, rsmu.Status));
    }

    /// <summary>超时/忙 = "不保证未执行"，其余非 Ok（Failed/UnknownCmd）都是明确答复。</summary>
    private static bool IsAmbiguous(SmuChannelStatus status) =>
        status is SmuChannelStatus.Timeout or SmuChannelStatus.Busy;

    /// <summary>"某通道非 Ok 且不是超时/忙"另发一条审计。</summary>
    private void AuditNonOkChannel(string channel, SmuChannelStatus status)
    {
        if (status == SmuChannelStatus.Ok || IsAmbiguous(status))
        {
            return;
        }

        Audit($"power-channel-non-ok:{channel}:{status}");
    }

    /// <summary>两条都拒绝时的错误码：优先取"更说明根因"的那条，UnknownCmd 只表示这个平台不认该命令。</summary>
    private static ErrorCode MapRejectionError(SmuChannelStatus mp1, SmuChannelStatus rsmu) =>
        MapChannelError(mp1 == SmuChannelStatus.UnknownCmd ? rsmu : mp1);

    /// <summary>命令写回的 <c>rsp[0]</c>；失败时模块没有输出字，记 0（不伪造）。</summary>
    private static ulong Rsp0Of(PawnIoExecution execution) =>
        execution.Output.Length > 0 ? execution.Output[0] : 0UL;

    /// <summary>提交超时/忙的保守出口：<b>先封印、再尽力读回、最后审计</b>。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么超时不能只返回 DeviceBusy</b>：PawnIO 的提交超时只表示"没等到响应"，
    /// <b>不保证 SMU 没有执行</b>（SDS §18.5；计划 v0.4 §3.3 / F9 的 Gate 语义同源）。
    /// 若此时只返回错误，下一次 Apply 会把"未知状态"当成基线继续写，等于在未知状态上叠加第二次写。
    /// </para>
    /// <para>
    /// <b>为什么要读回</b>：读回能把"超时但已生效"和"超时且未生效"区分开，写进审计供事后追责；
    /// 但<b>无论读回结论如何都必须封印</b>——超时本身就是"通道不可信"的证据，
    /// 不能因为"看起来写进去了"就继续使用。
    /// </para>
    /// <para>
    /// <b>Busy 为什么也走这条路</b>：HRESULT 无法区分"上一条命令占着 RSP"与"SMU 明确拒绝"，
    /// 前者可能已经发出过写；按最保守的歧义处理，宁可多封印一次。
    /// </para>
    /// <para>
    /// <b>为什么入参带两条 opcode</b>：双写下一个分量的审计必须能说明"哪条发了、哪条没发"
    /// （<paramref name="rsmuStatus"/> 为 <c>null</c> = MP1 就超时、RSMU 一条都没发）。
    /// 只记一条会让事后无法判断是不是"两条都发了但都超时"。
    /// </para>
    /// </remarks>
    private async Task<StepOutcome> HandleAmbiguousSubmissionAsync(
        WriteStep step,
        SmuChannelStatus mp1Status,
        SmuChannelStatus? rsmuStatus,
        ulong mp1Rsp0,
        ulong rsmuRsp0,
        string cpuDetail,
        CancellationToken ct)
    {
        // 触发本次歧义的状态（RSMU 已发则以它为准：它是后发的那条）。
        var trigger = rsmuStatus ?? mp1Status;

        // ① 先封印：此后本进程不再接受任何写（读回仍允许，用来取证）。
        Seal("send-" + trigger.ToString().ToLowerInvariant());
        Audit(FormatWriteAudit(
            step,
            mp1Status,
            rsmuStatus,
            mp1Rsp0,
            rsmuRsp0,
            trigger.ToString(),
            cpuDetail));

        // ② 静默后再读回：与正常写同一套 ≥100 ms 约束，避免读到缓存值。
        await _delay(_silence, ct).ConfigureAwait(false);

        var post = ReadTriple(out var detail);
        if (post is null)
        {
            Audit("power-write-unconfirmed:readback=unavailable:" + detail);
            return new StepOutcome(StepKind.Unconfirmed, ErrorCode.DeviceBusy);
        }

        if (!InvariantHolds(post.Value))
        {
            Audit("power-invariant-violated");
        }

        var actual = ComponentValue(post.Value, step.Component);
        var effective = actual is { } value && Math.Abs(value - step.TargetW) <= ReadbackToleranceW;

        // ③ 审计读回结论：effective 只用于事后判断"到底写没写进去"，不改变封印结论。
        Audit("power-write-unconfirmed:readback=" + (effective ? "effective" : "not-effective"));
        return new StepOutcome(StepKind.Unconfirmed, ErrorCode.DeviceBusy);
    }

    // Only called while holding _singleFlight. No lock, vendor lease or IPC request
    // is held during the 1/10/60 second intervals. A newer write supersedes this observer.
    private void StopWatch()
    {
        _verification = null;
        _watch?.Cancel();
        _watch?.Dispose();
        _watch = null;
    }

    private async Task ObserveAsync(Guid id, List<WriteStep> written, CancellationToken ct)
    {
        try
        {
            for (int i = 0; i < _readbackDelays.Length; i++)
            {
                await _delay(_readbackDelays[i], ct).ConfigureAwait(false);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (attempt != 0) await _delay(TimeSpan.FromMilliseconds(350), ct).ConfigureAwait(false);
                    await _singleFlight.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_verification?.Id != id) return;
                        var reading = ReadTriple(out _, out var version);
                        var observation = CheckReadback(id, written, reading);
                        var limits = reading is { } t
                            ? FormattableString.Invariant($"stapm={t.StapmW:F3};slow={t.SlowW:F3};fast={t.FastW:F3}")
                            : "limits=unavailable";
                        Audit($"power-readback:id={id:N};checkpoint={i + 1};attempt={attempt + 1};pm=0x{version:X};{limits};status={observation.Status}");
                        if (observation.Status == PowerVerification.Matched)
                        {
                            if (i == _readbackDelays.Length - 1) _verification = observation;
                            break;
                        }
                        if (attempt == 0 && !IsSealed) continue;
                        _verification = observation;
                        Audit($"power-verification:{observation.Status};field={observation.Component};expected={observation.ExpectedW};observed={observation.ActualW}");
                        return;
                    }
                    finally { _singleFlight.Release(); }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await _singleFlight.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_verification?.Id == id)
                {
                    _verification = new PowerVerification(id, PowerVerification.Unavailable);
                    Audit("power-verification:unavailable:" + ex.GetType().Name);
                }
            }
            finally { _singleFlight.Release(); }
        }
    }

    private PowerVerification CheckReadback(Guid id, List<WriteStep> written, PowerLimitTriple? read)
    {
        if (read is null) return new PowerVerification(id, PowerVerification.Unavailable);
        if (!InvariantHolds(read.Value))
        {
            // Never initiate a hardware write from a background observer without a lease.
            Seal("power-invariant-violated");
            return new PowerVerification(id, PowerVerification.Mismatch);
        }
        foreach (var step in written)
        {
            var actual = ComponentValue(read.Value, step.Component);
            if (actual is not { } value || Math.Abs(value - step.TargetW) > ReadbackToleranceW)
                return new PowerVerification(id, PowerVerification.Mismatch, step.Component.ToString(), step.TargetW, actual);
        }
        return new PowerVerification(id, PowerVerification.Matched);
    }

    /// <summary>Diagnostic and startup verification runs inside the hardware transaction.</summary>
    private async Task<DelayedReadbackOutcome> DelayedReadbacksAsync(
        PowerLimitTriple pre,
        List<WriteStep> written,
        string cpuDetail,
        TimeSpan[] delays,
        CancellationToken ct)
    {
        var values = new double?[3];

        for (var i = 0; i < 3; i++)
        {
            await _delay(delays[i], ct).ConfigureAwait(false);

            var read = ReadTriple(out var detail);
            if (read is null)
            {
                Seal("delayed-readback-unavailable:" + detail);
                return new DelayedReadbackOutcome(false, null, null, null, ErrorCode.ReadbackMismatch);
            }

            if (!InvariantHolds(read.Value))
            {
                Audit("power-invariant-violated");
                if (!await RollbackAsync(pre, written, cpuDetail, ct).ConfigureAwait(false))
                {
                    Seal("rollback-failed");
                    Audit("power-rollback-failed");
                    return new DelayedReadbackOutcome(false, null, null, null, ErrorCode.ReadbackMismatch);
                }

                // 回滚成功 = 状态已知（SDS §8.6）：由调用方删 pending。
                return new DelayedReadbackOutcome(
                    false, null, null, null, ErrorCode.ReadbackMismatch, RolledBack: true);
            }

            if (written.Any(step =>
                ComponentValue(read.Value, step.Component) is not { } actual
                || Math.Abs(actual - step.TargetW) > ReadbackToleranceW))
            {
                Seal("delayed-readback-mismatch");
                return new DelayedReadbackOutcome(false, null, null, null, ErrorCode.ReadbackMismatch);
            }

            // 上报"本次写过的最大分量"——全三元组写时就是上限（PPT-fast）。
            //
            // 为什么（2026-11-05 真机）：UI/协议对外只露单值，那个单值的口径就是 Fast
            // （见 PowerPreset 注释"UI/协议只露单值（Fast 值即上限）"）。此前这里取 StapmW，
            // 于是"性能档 45/54/65"被回报成 45 W、界面显示"已应用性能（读回 45.0 W）"，
            // 与用户看到的档位上限 65 W 直接矛盾（审计 seq 87: done:Ok;readback=45.0）。
            //
            // 为什么不是无条件 Fast：协议允许部分三元组写（只写 STAPM / 只写 Slow）。
            // 那种情形下 Fast 根本没被碰过，回报旧 Fast 会让"读回"与"刚写的那个数"完全无关
            // （审查 P1）。取"写过的最大分量"让读回始终是本次写入的一个真实值：
            // 全三元组 → Fast（= 上限），只写 STAPM → STAPM，只写 Slow → Slow。
            //
            // 逐分量一致性校验用的是 ComponentValue(step.Component) vs step.TargetW，
            // 与"取哪个分量上报"无关，改这里不影响任何一道闸。
            values[i] = HighestWrittenComponent(written, read.Value);
        }

        return new DelayedReadbackOutcome(true, values[0], values[1], values[2], ErrorCode.Ok);
    }

    /// <summary>本次写过的分量里最高的那一个（STAPM &lt; Slow &lt; Fast）。</summary>
    /// <remarks>
    /// <paramref name="written"/> 为空不会走到这里（调用方只在有写入时读回）；
    /// 保险起见退化为 STAPM——它是三者的下界，语义上最保守。
    /// </remarks>
    private static double HighestWrittenComponent(List<WriteStep> written, PowerLimitTriple read)
    {
        bool sawSlow = false;
        bool sawFast = false;
        foreach (var step in written)
        {
            switch (step.Component)
            {
                case Component.Slow:
                    sawSlow = true;
                    break;
                case Component.Fast:
                    sawFast = true;
                    break;
            }
        }

        if (sawFast)
        {
            return read.FastW;
        }

        return sawSlow ? read.SlowW : read.StapmW;
    }

    /// <summary>回滚最多一次（调用方保证只调一次）；任一步失败返回 false。</summary>
    private async Task<bool> RollbackAsync(
        PowerLimitTriple pre,
        List<WriteStep> written,
        string cpuDetail,
        CancellationToken ct)
    {
        var requested = new RequestedTriple(pre.StapmW, pre.SlowW, pre.FastW);
        var current = ReadTriple(out _);
        if (current is null)
        {
            return false;
        }

        if (!TryBuildPlan(current.Value, requested, out var plan, out _))
        {
            return false;
        }

        foreach (var step in plan)
        {
            // 只回滚已经写过的分量；没写过的分量保持原样（避免把无关项写一遍）。
            if (!written.Any(w => w.Component == step.Component))
            {
                continue;
            }

            if (!MayRestoreStep(step, false)) return false;
            var outcome = await WriteAndConfirmAsync(step, cpuDetail, ct).ConfigureAwait(false);
            if (outcome.Kind != StepKind.Ok)
            {
                return false;
            }
        }

        return InvariantHolds(pre) && (ReadTriple(out _) is { } after && InvariantHolds(after));
    }

    private bool MayRestore(PowerLimitTriple current, PowerLimitTriple baseline)
    {
        var condition = WriteCondition();
        if (condition == PowerWriteCondition.Normal && !_restoreReductionOnly) return true;
        if (condition != PowerWriteCondition.Blocked && PowerReduction.Allows(current,
            new PowerLimitTarget(baseline.StapmW, baseline.FastW, baseline.SlowW))) return true;
        Audit("power-restore-skipped:protected");
        return false;
    }

    private bool MayRestoreStep(WriteStep step, bool reduced) => WriteCondition() switch
    {
        PowerWriteCondition.Normal when !reduced => true,
        PowerWriteCondition.Blocked => false,
        _ => CanLowerStep(step),
    };

    private bool CanLowerStep(WriteStep step)
    {
        if (ReadTriple(out _) is not { } current || !PowerReduction.Valid(current)) return false;
        var watts = step.Milliwatts / 1000d;
        if (ComponentValue(current, step.Component) is not { } existing || watts > existing) return false;
        var next = step.Component switch
        {
            Component.Stapm => current with { StapmW = watts },
            Component.Slow => current with { SlowW = watts },
            Component.Fast => current with { FastW = watts },
            _ => default,
        };
        return PowerReduction.Valid(next);
    }

    private PowerLimitTriple? ReadTriple(out string detail) => ReadTriple(out detail, out _);

    private PowerLimitTriple? ReadTriple(out string detail, out uint version)
    {
        PmTableReadResult result;
        lock (_mailboxSync) result = _mailbox.ReadPowerTable();
        version = result.Version;
        if (!result.Ok)
        {
            detail = result.Detail;
            return null;
        }

        if (_nex395 ? result.Version != 0x64020C : !KnownTableVersions.Contains(result.Version))
        {
            // 版本不在白名单 → 不猜布局（SDS §18.3）。
            detail = "version:0x" + result.Version.ToString("X", CultureInfo.InvariantCulture);
            return null;
        }

        if (result.StapmW is not { } stapm || result.FastW is not { } fast || result.SlowW is not { } slow)
        {
            detail = "values-incomplete";
            return null;
        }

        detail = "ok";
        return AtMailboxPrecision(new(stapm, fast, slow));
    }

    // The SMU takes integer milliwatts. A PM-table float can report 30 W as 30.000001907 W.
    private static PowerLimitTriple AtMailboxPrecision(PowerLimitTriple t)
    {
        static double Watts(double w) => Math.Round(w, 3, MidpointRounding.AwayFromZero);
        return new(Watts(t.StapmW), Watts(t.FastW), Watts(t.SlowW));
    }

    private bool TryValidateTarget(PowerLimitTarget target, out RequestedTriple requested)
    {
        requested = default;

        if (target.StapmW is null && target.PptFastW is null && target.PptSlowW is null)
        {
            return false;
        }

        if (!InClamp(target.StapmW) || !InClamp(target.PptFastW) || !InClamp(target.PptSlowW)
            || target.StapmW > _sustainedMaxW || target.PptSlowW > _sustainedMaxW)
        {
            return false;
        }

        requested = new RequestedTriple(target.StapmW, target.PptSlowW, target.PptFastW);
        return true;
    }

    // GT37 presets and manual targets stop at 54 W. A recorded OEM burst limit
    // can be higher. Preserve the existing platform ceiling only for firmware restore.
    private bool InRestoreClamp(double value) =>
        value >= _hardMinW && value <= (_gt37 ? PowerDefaults.DefaultHardMaxW : _hardMaxW);

    private bool InClamp(double? value)
    {
        if (value is null)
        {
            return true;
        }

        // 用"取反的比较"写法让 NaN/Inf 自然落进失败分支。
        // 2026-12-03：用本机硬夹（实例字段），7735U 为 10–35。
        return value.Value >= _hardMinW && value.Value <= _hardMaxW;
    }

    /// <summary>
    /// 生成方向化写入计划；<b>目标三元组必须满足 STAPM ≤ Slow ≤ Fast</b>，
    /// 且不能同时升/降（混合方向没有安全顺序，直接拒写）。
    /// </summary>
    private bool TryBuildPlan(
        PowerLimitTriple current,
        RequestedTriple requested,
        out List<WriteStep> plan,
        out string detail)
    {
        plan = new List<WriteStep>(3);
        detail = "ok";

        var stapm = requested.StapmW ?? current.StapmW;
        var slow = requested.SlowW ?? current.SlowW;
        var fast = requested.FastW ?? current.FastW;

        if (!(stapm <= slow && slow <= fast))
        {
            detail = "target-invariant";
            return false;
        }

        var up = false;
        var down = false;
        foreach (var (target, existing) in new[]
                 {
                     (requested.StapmW, current.StapmW),
                     (requested.SlowW, current.SlowW),
                     (requested.FastW, current.FastW),
                 })
        {
            if (target is not { } value)
            {
                continue;
            }

            if (value - existing > ChangeEpsilonW)
            {
                up = true;
            }
            else if (existing - value > ChangeEpsilonW)
            {
                down = true;
            }
        }

        if (_sustainedMaxW is { } cap && (stapm > cap + 0.001 || slow > cap + 0.001))
        {
            detail = "sustained-limit";
            return false;
        }
        if (up && down && !_orderedTransition)
        {
            detail = "mixed-direction";
            return false;
        }

        // 升档先抬 Fast（给短时尖峰留余量），降档先降 Stapm（先削长时平均）。
        var order = down && !up
            ? new[] { Component.Stapm, Component.Slow, Component.Fast }
            : new[] { Component.Fast, Component.Slow, Component.Stapm };

        if (up && down)
        {
            // Maintain STAPM <= slow <= fast at every intermediate point.
            order = new[] { Component.Stapm, Component.Slow, Component.Fast }
                .Where(c => requested.ValueOf(c) < ComponentValue(current, c))
                .Concat(order.Where(c => requested.ValueOf(c) >= ComponentValue(current, c))).ToArray();
        }
        foreach (var component in order)
        {
            var target = requested.ValueOf(component);
            if (target is null)
            {
                continue;
            }

            var old = ComponentValue(current, component) ?? target.Value;

            // 一对命令：同一个 mW 值先写 MP1（0x14/0x15/0x16）再写 RSMU（0x31/0x32/0x33）。
            // 次序与方向化顺序是两件事：方向化决定"分量之间的先后"，这里决定"分量内部两条通道的先后"。
            plan.Add(new WriteStep(
                component,
                Mp1CommandOf(component),
                RsmuCommandOf(component),
                old,
                target.Value,
                ToMilliwatts(target.Value)));
        }

        return true;
    }

    private static uint Mp1CommandOf(Component component) => component switch
    {
        Component.Stapm => SmuCommandIds.Stapm,
        Component.Fast => SmuCommandIds.PptFast,
        Component.Slow => SmuCommandIds.PptSlow,
        _ => throw new ArgumentOutOfRangeException(nameof(component), component, "未知分量。"),
    };

    private static uint RsmuCommandOf(Component component) => component switch
    {
        Component.Stapm => SmuCommandIds.StapmRsmu,
        Component.Fast => SmuCommandIds.PptFastRsmu,
        Component.Slow => SmuCommandIds.PptSlowRsmu,
        _ => throw new ArgumentOutOfRangeException(nameof(component), component, "未知分量。"),
    };

    /// <summary>W → mW（调用约定：SMU 收 mW，代码内不做其它换算）。</summary>
    private static uint ToMilliwatts(double watts) =>
        checked((uint)Math.Round(watts * 1000.0, MidpointRounding.AwayFromZero));

    /// <summary>不变量：<c>STAPM ≤ Slow ≤ Fast</c>。</summary>
    private static bool InvariantHolds(PowerLimitTriple triple) =>
        triple.StapmW <= triple.SlowW && triple.SlowW <= triple.FastW;

    private static bool SameTriple(PowerLimitTriple left, PowerLimitTriple right) =>
        Math.Abs(left.StapmW - right.StapmW) <= 0.5
        && Math.Abs(left.FastW - right.FastW) <= 0.5
        && Math.Abs(left.SlowW - right.SlowW) <= 0.5;

    private static ErrorCode MapChannelError(SmuChannelStatus status) => status switch
    {
        SmuChannelStatus.ChannelUnavailable => ErrorCode.DriverUnavailable,
        SmuChannelStatus.Busy or SmuChannelStatus.Timeout => ErrorCode.DeviceBusy,
        _ => ErrorCode.ReadbackMismatch,
    };

    /// <summary>三元组里取某个分量的当前值（<see cref="PowerLimitTriple"/> 是 Domain 类型，不能挂实例方法）。</summary>
    private static double? ComponentValue(PowerLimitTriple triple, Component component) => component switch
    {
        Component.Stapm => triple.StapmW,
        Component.Slow => triple.SlowW,
        Component.Fast => triple.FastW,
        _ => null,
    };

    /// <summary>状态已知（<c>Rejected</c> 且未写入 / 回滚成功）后删 pending（SDS §8.6 判据表）。</summary>
    /// <remarks>
    /// 删不掉不再升级为封印：本进程内状态是已知的，文件残留只会让<b>下次启动</b>按 begun 封印
    /// （保守方向）。留一条审计，避免"删失败"完全无声。
    /// </remarks>
    private void DeletePendingAfterKnownState()
    {
        if (!_sealStore.Delete())
        {
            Audit("power-seal-store-delete-failed");
        }
    }

    /// <summary>封印：进程内只读，直到进程重启。<c>power-write.pending</c> 保留（重启后继续只读）。</summary>
    private void Seal(string reason)
    {
        if (Interlocked.Exchange(ref _sealed, 1) == 0)
        {
            Audit("power-write-unconfirmed:" + reason);
        }
    }

    /// <summary>写审计（SDS v1.2 §2.4，沿用既有 k=v 分号式；M10-1 复审后补 <c>mp1-rsp0=</c>）。</summary>
    /// <remarks>
    /// <para>
    /// 一条串同时表述两条通道：<c>mp1=</c>/<c>rsmu=</c> 是 opcode，<c>mp1-code=</c>/<c>rsmu-code=</c> 是各自响应码，
    /// <c>mp1-rsp0=</c>/<c>rsp0=</c> 是各自写回的 <c>rsp[0]</c>（后者沿用既有名字，指 RSMU）。
    /// 一次 apply 仍是<b>每个分量一条</b>（3 条），不是每通道一条（9 条）——量级不变，只是串变长。
    /// </para>
    /// <para>
    /// <b>为什么 MP1 的 rsp 也必须记</b>：M10-0 的核心发现就是"MP1 的 <c>Ok</c> 是假阳性"（回 <c>0x7530</c>
    /// 而值与写入无关）。只记 RSMU 的 rsp 时，370 现场看到 <c>mp1-code=Ok</c> 却查不到它到底回了什么，
    /// 无法区分"MP1 正常"与"MP1 又在撒谎"——而这两种情况对同一台机器的后续处置完全不同。
    /// </para>
    /// <para>
    /// <b>不写 <c>lock=</c></b>：<c>vendor-tool.lock</c> 由 <c>PowerLimitService</c> 持有，provider 既拿不到也看不到它，
    /// 写一个取不到值的字段等于伪造证据。锁状态归 Service 层的 <c>power.apply</c> 审计。
    /// </para>
    /// <para>
    /// <c>rsmu-code=none</c> = 该命令<b>没发</b>（MP1 就已超时/忙，后面一条都不发），
    /// 与 <c>Ok</c>/<c>Failed</c> 区分开，避免事后把"没发"误读成"发了且成功"。
    /// </para>
    /// </remarks>
    private string FormatWriteAudit(
        WriteStep step,
        SmuChannelStatus mp1Status,
        SmuChannelStatus? rsmuStatus,
        ulong mp1Rsp0,
        ulong rsmuRsp0,
        string code,
        string cpuDetail) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"power-write:channel={ChannelKind};cpu={cpuDetail};mp1=0x{step.Mp1Command:X2};rsmu=0x{step.RsmuCommand:X2};" +
            $"old={step.OldW:F3};new={step.TargetW:F3};mp1-code={mp1Status};mp1-rsp0=0x{mp1Rsp0:X};" +
            $"rsmu-code={(rsmuStatus is { } rsmu ? rsmu.ToString() : "none")};rsp0=0x{rsmuRsp0:X};code={code}");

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
            // 审计写不进去时，硬件状态已经改变：不能让审计异常把一次真实写入伪装成失败。
            System.Diagnostics.Debug.WriteLine("power-audit-failed:" + ex.GetType().Name);
        }
    }

    private static PowerLimitInfo ReadOnlyInfo() =>
        new(IsWritable: false, MinW: null, MaxW: null, ChannelKind: UnverifiedChannelKind);

    /// <summary>并发 apply 的最长排队时间（超过即返回 <see cref="ErrorCode.DeviceBusy"/>）。</summary>
    /// <remarks>
    /// 5 s = 远超一次 SMU 写事务的正常排队（同一时刻只该有一个写者），又远低于用户能忍受的
    /// "点了没反应"。真正的 61 s 事务不会因此被截断——被截断的是<b>排队者</b>，持有者照常跑完。
    /// </remarks>
    internal static readonly TimeSpan SingleFlightWait = TimeSpan.FromSeconds(5);

    private static PowerApplyResult Failure(ErrorCode code, DateTimeOffset at) =>
        new(code, Readback1s: null, Readback10s: null, Readback60s: null, SteadyPackagePowerW: null, AppliedAt: at);

    private enum Component
    {
        Stapm = 0,
        Slow = 1,
        Fast = 2,
    }

    private enum StepKind
    {
        Ok = 0,

        /// <summary>两条通道都明确拒绝且读回不符：确定未执行 → 回滚已写分量，不封印。</summary>
        Rejected = 1,

        InvariantViolated = 2,
        Unconfirmed = 3,
    }

    /// <summary>一个写步骤 = 一个分量的一对命令。<c>Milliwatts</c> 对两条命令相同。</summary>
    private readonly record struct WriteStep(
        Component Component,
        uint Mp1Command,
        uint RsmuCommand,
        double OldW,
        double TargetW,
        uint Milliwatts);

    private readonly record struct StepOutcome(StepKind Kind, ErrorCode Code);

    private readonly record struct RequestedTriple(double? StapmW, double? SlowW, double? FastW)
    {
        public double? ValueOf(Component component) => component switch
        {
            Component.Stapm => StapmW,
            Component.Slow => SlowW,
            Component.Fast => FastW,
            _ => null,
        };
    }

    private readonly record struct DelayedReadbackOutcome(
        bool Ok,
        double? OneSecondStapmW,
        double? TenSecondStapmW,
        double? SixtySecondStapmW,
        ErrorCode Code,
        bool RolledBack = false);

    /// <summary>无通道实现（stub 构造用）。</summary>
    private sealed class UnavailableSmuMailbox : ISmuMailbox
    {
        public bool IsChannelReady => false;

        public string ChannelDetail => "channel-unavailable";

        public PmTableReadResult ReadPowerTable() =>
            new(false, 0, 0, null, null, null, "channel-unavailable");

        public PawnIoExecution Send(uint commandId, uint arg0Milliwatts) =>
            PawnIoExecution.Fail(SmuChannelStatus.ChannelUnavailable, "channel-unavailable");
    }
}

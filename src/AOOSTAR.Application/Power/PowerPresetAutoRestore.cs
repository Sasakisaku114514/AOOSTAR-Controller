using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.Power;

/// <summary>
/// 开机档位自动恢复：宿主在"provider 就绪、IPC 未监听"的窗口调用一次
/// <see cref="RunAsync"/>；内部按五步顺序执行，失败不重试。
/// </summary>
/// <remarks>
/// <para>
/// <b>与风扇的不对称</b>：风扇手动模式冷启动<b>不</b>自动恢复（控制权归属），功耗<b>默认</b>自动恢复
/// （偏好）——档位只影响性能/温度，风扇接管会改变"谁在控制硬件"。
/// </para>
/// <para>
/// <b>五步顺序（§8.6，不得重排）</b>：
/// pending 四态分派 → 读偏好 → 可自动应用条件 → Apply → 不重试。
/// 第 3 步与确认闸同口径（P1-11）：<c>%ProgramData%\AOOSTARController</c> 被 <c>VendorToolLock</c> 授权
/// <c>Users:Modify</c>，偏好文件可被篡改——自动恢复只允许"纯降额"或"不高于可信固件基线"的档位，
/// 其余一律 <c>auto-skip:needs-confirmation</c>。篡改最多能让人降档，不能升档。
/// </para>
/// <para>
/// <b>温度为 <c>null</c> 时上浮自动失败是可接受的</b>（安全侧）：启动早期温度源未就绪，
/// 温度闸以 <c>temperature-gate:unavailable</c> 拒绝，落 <c>auto-done</c> 审计，不重试。
/// </para>
/// <para>
/// <b>可恢复目标有两种，互斥且自定义优先</b>（2026-11-06 自定义恢复设计 §4）：记录里要么是档位名，
/// 要么是一组自定义三元组，要么两者皆空（只存过开关）。两者皆空 = 没有可恢复目标；
/// 两者并存 = 记录非法，跳过而不是挑一个。
/// </para>
/// </remarks>
public sealed class PowerPresetAutoRestore : IPowerPresetAutoRestore
{
    /// <summary>与确认闸一致的"≤ 基线"容差（W，SDS v1.2 §8.8.3）。</summary>
    private const double BaselineToleranceW = 0.5;
    public bool PreviousFanSessionUnsafe { get; init; }

    private readonly IPowerLimitProvider _provider;
    private readonly IPowerSealInspector _sealInspector;
    private readonly IPowerBaselineStore _baselineStore;
    private readonly IPowerPresetStore _presetStore;
    private readonly IPowerApplyGate _gate;
    private readonly TimeProvider _time;
    private readonly Func<string, bool>? _audit;
    private readonly Action<string>? _trace;
    private readonly PowerDefaults? _defaults;

    /// <summary>创建自动恢复编排。</summary>
    /// <param name="provider">功耗通道（读当前值 + 基线捕获的取数口）。</param>
    /// <param name="sealInspector">pending 四态读取口。</param>
    /// <param name="baselineStore">固件基线（捕获 + 第 3 步判据）。</param>
    /// <param name="presetStore">档位偏好。</param>
    /// <param name="gate">写入门（<b>必须</b>经它 Apply：温度/确认双闸在门内，SDS §8.8）。</param>
    /// <param name="time">时钟（捕获时刻）。</param>
    /// <param name="audit">审计钩子（固定串，<c>auto-skip:</c> / <c>auto-done:</c> 家族；返回是否落盘成功）。</param>
    /// <param name="trace">诊断钩子：审计失败只在这里留痕，<b>不改变恢复流程</b>。</param>
    public PowerPresetAutoRestore(
        IPowerLimitProvider provider,
        IPowerSealInspector sealInspector,
        IPowerBaselineStore baselineStore,
        IPowerPresetStore presetStore,
        IPowerApplyGate gate,
        TimeProvider time,
        Func<string, bool>? audit = null,
        Action<string>? trace = null,
        PowerDefaults? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(sealInspector);
        ArgumentNullException.ThrowIfNull(baselineStore);
        ArgumentNullException.ThrowIfNull(presetStore);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(time);

        _provider = provider;
        _sealInspector = sealInspector;
        _baselineStore = baselineStore;
        _presetStore = presetStore;
        _gate = gate;
        _time = time;
        _audit = audit;
        _trace = trace;
        // 2026-12-03：开机恢复也要写本机专属档（7735U 为 15/20/25），不能只用全局单例。
        _defaults = defaults;
    }

    /// <inheritdoc />
    /// <remarks><b>不抛是本方法的契约</b>：自动恢复失败只审计，宿主的启动流程照常继续。</remarks>
    public async Task RunAsync(CancellationToken ct)
    {
        await TryCaptureBaselineAsync(ct).ConfigureAwait(false);
        if (PreviousFanSessionUnsafe)
        {
            Audit("power-preset:auto-skip:previous-fan-session");
            return;
        }

        // ① pending 四态分派（§8.6 第 1 步）：未知状态不叠加写；Unreadable 读失败 ≠ 干净。
        var seal = _sealInspector.Read();
        if (seal.ReductionOnly)
        {
            Audit("power-preset:auto-skip:protective-reduction");
            return;
        }
        switch (seal.State)
        {
            case PowerTransactionState.Begun:
                Audit("power-preset:auto-skip:sealed-pending");
                return;
            case PowerTransactionState.Unreadable:
                Audit("power-preset:auto-skip:seal-store-unreadable");
                return;
        }

        // ② 读偏好并选源（§4）：自定义优先，其次档位；无记录 / 开关关闭 / 两者皆空 → 静默跳过。
        // 四态必须分开处理：只有 Missing 是"正常形态"，读不出来与内容非法都要留痕——
        // 否则现场看到的是"开机没恢复"，日志里却什么都没有，谁也不知道是没设置还是文件坏了。
        var read = _presetStore.Read();
        switch (read.Status)
        {
            case PowerPresetReadStatus.Missing:
                return;
            case PowerPresetReadStatus.Unreadable:
                Audit("power-preset:auto-skip:pref-unreadable");
                return;
            case PowerPresetReadStatus.Invalid:
                Audit("power-preset:auto-skip:invalid-record");
                return;
        }

        var record = read.Record;
        if (record is null || !record.AutoApplyOnBoot)
        {
            return;
        }

        // 读侧已保证互斥（§2.1），这里再防一层：真出现"并存"只能说明记录绕过了读侧校验，
        // 此时不猜哪个才是用户的意图——猜错就是悄悄把另一半设置覆盖掉。
        if (record.Preset is not null && record.Custom is not null)
        {
            Audit("power-preset:auto-skip:invalid-record");
            return;
        }

        PowerLimitTarget target;
        string? presetName = null;
        string source;

        if (record.Custom is { } custom)
        {
            // 自定义值整组恢复：三分量在记录里就是齐全的（PowerLimitTriple 的表达能力保证）。
            target = new PowerLimitTarget(custom.StapmW, custom.FastW, custom.SlowW);
            source = "custom";
        }
        else if (record.Preset is { } name)
        {
            var resolved = _defaults is null
            ? (PowerLimitService.TryResolvePreset(name, out var shared) ? shared : null)
            : (PowerLimitService.TryResolvePreset(name, _defaults, out var scoped) ? scoped : null);
        if (resolved is null)
            {
                // 偏好文件里的名字已不被识别（降级安装/拼写）：按"无法自动应用"跳过。
                // 不删记录——用户偏好不由代码单方面抹掉；审计串沿用既有口径，现场判读不变。
                Audit("power-preset:auto-skip:needs-confirmation");
                return;
            }

            target = resolved.ToTarget();
            presetName = name;
            source = "preset";
        }
        else
        {
            // settings-only：只存过开关，没有可恢复目标（正常启动形态，不是异常）。
            return;
        }

        // ③ 可自动应用条件（§8.6 第 3 步，与确认闸同口径）。
        if (!await TryAllowAutoApplyAsync(target, ct).ConfigureAwait(false))
        {
            Audit("power-preset:auto-skip:needs-confirmation");
            return;
        }

        // ④ Apply（温度闸仍生效；userConfirmed 恒 false——第 3 步已证明这不是越权上浮）。
        // 校验档恒用 Startup：本方法跑在宿主启动路径上（IPC 监听之前），完整 60 s 读回窗口
        // 会把 startup 推到 64 s，超出 Guardian 的判活窗口并触发 SetDefault 回退（2026-11-25 实测）。
        // 先留一条来源审计：现场只能从 <c>auto-done</c> 看见结论，看不见"恢复的是自定义还是档位"。
        Audit("power-preset:auto-source:" + source);

        // persistPreference: false —— 恢复不是用户动作：不刷新 UpdatedAt、不把自定义归并成档位、
        // 写失败也不该在每次开机留一条假告警（§3.5）。
        var outcome = presetName is null
            ? await _gate
                .ApplyAsync(target, userConfirmed: false, persistPreference: false, PowerVerifyProfile.Startup, ct)
                .ConfigureAwait(false)
            : await _gate
                .ApplyAsync(
                    presetName,
                    userConfirmed: false,
                    autoApplyOnBoot: null,
                    persistPreference: false,
                    PowerVerifyProfile.Startup,
                    ct)
                .ConfigureAwait(false);

        // ⑤ 不重试。失败后的 pending 处置（Rejected 删 / 回滚成功删 / 其余置 begun）
        // 由 provider 的事务语义负责（§8.6 判据表），这里只留结论。
        // 带 Reason 时追加原因：只有 Code 的话，OutOfRange 分不清是温度闸、确认闸还是记录越界。
        Audit(outcome.Reason is { Length: > 0 } reason
            ? "power-preset:auto-done:" + outcome.Code + ":" + reason
            : "power-preset:auto-done:" + outcome.Code);
    }

    /// <summary>
    /// 固件基线捕获：仅当 pending 为 <see cref="PowerTransactionState.Absent"/>
    /// 且基线文件不存在时，把当前三元组捕获一次、永不覆盖。
    /// </summary>
    /// <remarks>
    /// <b>为什么挂在自动恢复的开头</b>：此时 provider 已就绪（宿主第 4 步之后），且只跑一次——
    /// 捕获晚了，任何一次成功的档位写入都会让"当前值"永远不再是固件值。
    /// <see cref="PowerTransactionState.Committed"/> 也跳过：当前值是我们上次写的，
    /// 把它当固件基线等于把用户改过的值当出厂值。
    /// </remarks>
    private async Task TryCaptureBaselineAsync(CancellationToken ct)
    {
        if (_sealInspector.Read().State != PowerTransactionState.Absent)
        {
            return;
        }

        // 文件已存在就不读硬件：TryCaptureOnce 也会拒，但那里要先付一次 SMU 读的代价。
        if (_baselineStore.TryRead(out _))
        {
            return;
        }

        var snapshot = await _provider.ReadAsync(ct).ConfigureAwait(false);
        if (snapshot.StapmW is not { } stapm || snapshot.PptFastW is not { } fast || snapshot.PptSlowW is not { } slow)
        {
            // 读不到不猜：等下次启动再试（文件仍未建，判定条件保持成立）。
            return;
        }

        if (_baselineStore.TryCaptureOnce(new PowerLimitTriple(stapm, fast, slow), _time.GetUtcNow()))
        {
            // SDS §8.7.3 未规定捕获审计串；补一条让"这台机器的基线是哪天抓的"有据可查。
            Audit("power-baseline:captured");
        }
    }

    /// <summary>
    /// 第 3 步判据：目标 ≤ 当前值（纯降额）→ 允许；目标 &gt; 当前值且基线可读可信且目标 ≤ 基线 + 0.5 W → 允许；
    /// 其余（含基线缺失/不可信且目标 &gt; 当前值）→ 不允许。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>纯降额不加容差</b>：自定义值本来就是用户填的整数，0.5 W 容差只会把"比当前高一点点"的值
    /// 放进"温度闸还没准备好"的启动窗口——正是闸要挡的那类上浮。基线路径保留容差，
    /// 因为那里比较的是两次读数（基线是捕获时的快照），浮点抖动是真的存在。
    /// </para>
    /// <para>
    /// <b>目标由调用方解析</b>（档位 → 三元组 / 自定义三元组）：源选择与判定分开后，
    /// 本方法不再需要知道"档位名"这种中间形态，也就不可能对同一个名字解析出第二套三元组。
    /// </para>
    /// </remarks>
    private async Task<bool> TryAllowAutoApplyAsync(PowerLimitTarget target, CancellationToken ct)
    {
        var snapshot = await _provider.ReadAsync(ct).ConfigureAwait(false);
        if (snapshot.StapmW is not { } stapm || snapshot.PptFastW is not { } fast || snapshot.PptSlowW is not { } slow)
        {
            // 当前值读不到：无法证明目标不高于它，fail-closed（保守方向）。
            return false;
        }

        if (target.StapmW is not { } targetStapm
            || target.PptFastW is not { } targetFast
            || target.PptSlowW is not { } targetSlow)
        {
            // 目标不齐同样无法证明"不高于当前"；记录里不会出现这种形态，仍按 fail-closed 收敛。
            return false;
        }

        var current = new PowerLimitTriple(stapm, fast, slow);

        var isDownshift = targetStapm <= current.StapmW
            && targetFast <= current.FastW
            && targetSlow <= current.SlowW;
        if (isDownshift)
        {
            return true;
        }

        // 上浮：必须能对着可信固件基线证明"仍不高于出厂值"。
        return _baselineStore.IsTrusted
            && _baselineStore.TryRead(out var firmware)
            && targetStapm <= firmware.StapmW + BaselineToleranceW
            && targetFast <= firmware.FastW + BaselineToleranceW
            && targetSlow <= firmware.SlowW + BaselineToleranceW;
    }

    /// <summary>
    /// 写一条审计；落盘失败只留诊断，<b>绝不取消恢复</b>。
    /// </summary>
    /// <remarks>
    /// 自动恢复兑现的是"用户上次选的档位"（偏好，不是安全动作）。协议层对写类 op 是
    /// fail-closed，但那里"写还没发生"；这里若因审计不可用而放弃，用户每次开机都会退回
    /// 固件默认值——表现等同于设置丢失，代价远大于缺一条日志。
    /// </remarks>
    private void Audit(string message)
    {
        if (_audit is null)
        {
            return;
        }

        bool recorded;
        try
        {
            recorded = _audit(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：审计口是宿主代码，抛异常属宿主缺陷；恢复流程不能被它打断，
            // 也不能把异常抛给宿主的启动步骤（那里没有"审计失败"这个分支）。
            recorded = false;
            Trace("audit-fault:" + ex.GetType().Name);
        }

        if (!recorded)
        {
            Trace("audit-unavailable:" + message);
        }
    }

    /// <summary>调诊断钩子；失败被收敛（一条诊断失败不该改变恢复结论）。</summary>
    private void Trace(string message)
    {
        if (_trace is null)
        {
            return;
        }

        try
        {
            _trace(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：诊断钩子是宿主代码，抛异常属于宿主缺陷；本方法契约是不抛。
        }
    }
}

/// <summary>
/// 档位自动恢复的宿主侧端口：宿主只负责"什么时候跑"（provider 就绪之后、
/// IPC 监听之前、safe-mode 判定之后），判定全部在实现内。
/// </summary>
public interface IPowerPresetAutoRestore
{
    /// <summary>执行一次自动恢复（含基线捕获）；<b>不抛</b>，失败只审计。</summary>
    Task RunAsync(CancellationToken ct);
}

using System.Diagnostics;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;

namespace AOOSTAR.Application.Power;

/// <summary>
/// 一次功耗下发的结果：<see cref="Code"/> 是最终结论，<see cref="Reason"/> 只在<b>没有发生写入</b>时为门禁原因。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么 <see cref="Reason"/> 与 <see cref="Result"/> 互斥</b>：
/// <see cref="PowerApplyResult"/> 里已经带着适配器给的读回与时刻，那是一次真实写入的证据；
/// 门禁拒绝时没有任何读回，若还挂一个"空结果"，UI 很容易把"没写"渲染成"写了但没生效"。
/// 因此被拒时 <see cref="Result"/> 恒为 <c>null</c>，真实写入时 <see cref="Reason"/> 恒为 <c>null</c>。
/// </para>
/// <para>
/// <b>原因串是稳定契约</b>（审计、日志、UI 文案映射共用，SDS §8.4），改动等于改日志格式。
/// </para>
/// </remarks>
/// <param name="Code">结果码。</param>
/// <param name="Reason">门禁原因（<c>vendor-lock-held</c> / <c>dc-not-calibrated</c> /
/// <c>baseline-unavailable</c> / <c>invalid-argument</c>）；写入路径为 <c>null</c>。</param>
/// <param name="Result">适配器原样返回的写入结果；被拒为 <c>null</c>。</param>
/// <param name="At">做出判定的时刻（UTC）。<b>被拒路径没有适配器时刻</b>，UI/审计需要一个时间戳。</param>
public sealed record ApplyOutcome(ErrorCode Code, string? Reason, PowerApplyResult? Result, DateTimeOffset At)
{
    /// <summary>是否真的写下去了（且适配器自认成功）。</summary>
    public bool IsApplied => Code == ErrorCode.Ok && Result is not null;

    /// <summary>被门禁拒绝：<b>未发生任何写入</b>。</summary>
    public static ApplyOutcome Reject(ErrorCode code, string reason, DateTimeOffset at) =>
        new(code, reason, null, at);

    /// <summary>适配器结果原样上抛。</summary>
    public static ApplyOutcome From(PowerApplyResult result, DateTimeOffset at) =>
        new(result.Code, null, result, at);
}

/// <summary>
/// 功耗下发编排（SDS §8.3 / §8.4）：只做<b>门禁顺序 + 白名单校验 + 审计素材</b>，不做事务。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么事务不在服务层（#98）</b>：<see cref="IPowerLimitProvider.ApplyAsync"/> 一次调用内部是
/// 「写前快照 → 三项写入 → 1/10/60 s 三次读回」，整体约 61 s。<see cref="PowerLimitTarget"/> 的
/// <c>null</c> 语义是"该项不改动"，所以逐项调用（三次 <c>ApplyAsync</c>）不只是慢 3 倍，
/// 而是 <b>3 × 61 s ≈ 3 分钟</b>，期间 UI 全程阻塞、设备访问门被反复抢占，且三项之间出现
/// "写了一半"的窗口没有任何人回滚。回滚需要写前快照，而快照只在适配器内部——服务层拿不到，
/// 就算拿到也无权替适配器决定回滚顺序。<b>结论</b>：服务层只构造一次 <see cref="PowerLimitTarget"/>，
/// 调用一次，把 <see cref="PowerApplyResult"/> 原样上抛。
/// </para>
/// <para>
/// <b>门禁顺序固定为 锁 → AC → 基线 → 区间</b>：
/// <list type="number">
/// <item><b>锁</b>最前：厂商工具在写的时候，连"读基线"都会读到对方刚写的值（读也不是只读）。
/// 而且锁拿不到就立刻返回，不产生任何设备 IO。</item>
/// <item><b>AC/DC</b> 第二：DC 的功耗窗没有标定（SDS §8.4），在电池上按 AC 的值写等于把
/// 续航交给一个没测过的假设。<b>先判 DC 再读基线</b>，是为了省掉一次 61 s 级别的 SMU 往返。</item>
/// <item><b>基线</b>第三：见 <see cref="ApplyAsync"/> 的注释——读不到快照就一个字节都不写。</item>
/// <item><b>区间</b>最后：它是纯计算，放在唯一可能失败的 IO 之前的最后一道，且不需要设备。</item>
/// </list>
/// </para>
/// <para>
/// <b>本类不判 capability</b>：写硬件的唯一闸是 capability 五维 match（SDS #96），
/// 那由上层（组合根 / 控制面）在构造或调用前判定。这里再判一次会出现两套真相，
/// 且服务层拿不到 capability 快照就无法判"未实测"。P0-R3 未过时适配器自身返回
/// <see cref="ErrorCode.NotSupported"/>，语义不会漏。
/// </para>
/// </remarks>
public sealed class PowerLimitService : IPowerApplyGate
{
    /// <summary>门禁原因：厂商工具持有互斥锁（SDS §8.4）。</summary>
    public const string ReasonVendorLockHeld = "vendor-lock-held";

    /// <summary>门禁原因：电池供电，DC 白名单未标定（SDS §8.4）。</summary>
    public const string ReasonDcNotCalibrated = "dc-not-calibrated";

    /// <summary>门禁原因：写前快照读不全（SDS §8.3「一个字节都不写」）。</summary>
    public const string ReasonBaselineUnavailable = "baseline-unavailable";

    /// <summary>门禁原因：预设值越出硬夹或不在该档区间（SDS §8.2）。</summary>
    public const string ReasonInvalidArgument = "invalid-argument";

    /// <summary>门禁原因：上浮请求的封装温度超过 <see cref="PowerPreset.UpshiftTemperatureLimitC"/>（SDS v1.2 §8.8.2）。</summary>
    public const string ReasonTemperatureGate = "temperature-gate";

    /// <summary>门禁原因：上浮请求拿不到新鲜封装温度（读不到或帧陈旧，一律 fail-closed，SDS v1.2 §8.8.2）。</summary>
    public const string ReasonTemperatureGateUnavailable = "temperature-gate:unavailable";

    /// <summary>门禁原因：无法证明目标不超过固件基线且用户未确认（SDS v1.2 §8.8.3）。</summary>
    public const string ReasonConfirmationRequired = "confirmation-required";

    /// <summary>门禁原因：档位名不在 quiet/balanced/performance 之内（SDS v1.2 §8.9 ③）。</summary>
    public const string ReasonUnknownPreset = "unknown-preset";

    /// <summary>审计串：拿到厂商工具锁并进入事务（SDS v1.2 §8.5）。</summary>
    public const string AuditPowerLockAcquired = "power-lock:acquired";

    /// <summary>审计串前缀：没拿到厂商工具锁（SDS v1.2 §8.5；<c>:held</c> = 被占用，<c>:unavailable:</c> = 锁建立不起来）。</summary>
    public const string AuditPowerLockMissingPrefix = "power-lock:missing:";

    /// <summary>审计串：偏好写盘失败（档位名 / 自定义三元组 / 开关；只影响"下次开机自动恢复"，不回滚硬件写入）。</summary>
    public const string AuditPresetStoreWriteFailed = "power-preset:store-write-failed";

    /// <summary>审计串：偏好文件读不出来，<b>因此放弃本次写</b>（不让缺省值覆盖一份看不明的文件）。</summary>
    public const string AuditPresetStoreUnreadable = "power-preset:store-unreadable";

    /// <summary>审计串：偏好文件内容非法，已被一条新记录覆盖（自愈）。</summary>
    public const string AuditPresetStoreInvalidReplaced = "power-preset:store-invalid-replaced";

    /// <summary><c>GetSystemPowerStatus</c> 的 <c>ACLINE_STATUS</c>：唯一表示"AC 在线"的值。</summary>
    private const int AcLineOnline = 1;

    /// <summary>审计串：锁没能建立（目录/ACL），与"被厂商工具占用"是两件事。</summary>
    public const string AuditVendorLockUnavailable = "vendor-lock-unavailable";

    /// <summary>审计串：释放厂商工具锁失败（锁还留在手里，后续调用会全部只读降级）。</summary>
    public const string AuditLockReleaseFailed = "power-lock-release-failed";

    /// <summary>确认闸里"目标分量 ≤ 固件基线分量"的容差（W，SDS v1.2 §8.8.3 的 <c>基线 + 0.5</c>）。</summary>
    private const double BaselineToleranceW = 0.5;

    private readonly IPowerLimitProvider _provider;
    private readonly IVendorToolLock _vendorLock;
    private readonly ISystemPowerStatus _powerStatus;
    private readonly PowerDefaults _defaults;
    private readonly TimeProvider _time;
    private readonly TimeSpan _vendorLockWait;
    private readonly Action<string>? _audit;
    private readonly IPowerTemperatureSource? _temperatureSource;
    private readonly IPowerBaselineStore? _baselineStore;
    private readonly IPowerPresetStore? _presetStore;

    /// <summary>
    /// 偏好文件"读 → 拼 → 写"的串行化锁（设计 §3.4）。
    /// </summary>
    /// <remarks>
    /// 一次 <c>power.apply</c> 可能持续约 61 s，期间另一个连接的 settings-only 请求可以交错；
    /// 两次读改写各自读到旧记录，后写的一方会把对方的字段抹掉（"最后完成者"反而丢字段）。
    /// 锁只包内存操作与一次原子写，<b>不覆盖硬件写</b>——否则两个功率请求会互相排队一分钟。
    /// </remarks>
    private readonly object _preferenceSync = new();

    /// <summary>创建编排器。</summary>
    /// <param name="provider">功耗通道（事务在它内部）。</param>
    /// <param name="vendorLock">与厂商工具互斥的锁端口。</param>
    /// <param name="powerStatus">AC/DC 状态。</param>
    /// <param name="defaults">
    /// 本机白名单。<b>必须由调用方用 <see cref="PowerDefaults.TryResolve"/> 解析后传入</b>：
    /// 未知 SKU 解析失败时不应构造本类（返回 null / 只读页面），而不是在这里塞一个默认行。
    /// </param>
    /// <param name="time">时钟（只用于给门禁结论打时间戳）。</param>
    /// <param name="vendorLockWait">
    /// 抢锁等待上限，默认 <see cref="TimeSpan.Zero"/>（只试一次）。<b>不排队是刻意的</b>：
    /// 厂商工具在跑时排队只会在 61 s 的写入之后才失败，UI 会表现为"点了没反应"；
    /// 立刻只读降级并明示原因，才是 SDS §8.4 要的体感。
    /// </param>
    /// <param name="audit">
    /// 审计钩子（可选，同 <c>ControlWorker</c> 的约定）：只写固定串与枚举名，不含用户输入。
    /// 承载"不得静默"的事实：锁建立不起来、锁释放失败、lock 审计（§8.5）、偏好写盘失败。
    /// </param>
    /// <param name="temperatureSource">
    /// 封装温度的新鲜读数源（SDS v1.2 §8.8.2）。<c>null</c> = 温度闸按"读不到"处理：
    /// 纯降额仍可写，任何上浮一律拒绝（fail-closed，方向安全）。
    /// </param>
    /// <param name="baselineStore">
    /// 固件基线（SDS v1.2 §8.8.3 确认闸的参照）。<c>null</c> = 无法证明非上浮：
    /// 纯降额仍放行，上浮必须 <paramref name="userConfirmed"/>。
    /// </param>
    /// <param name="presetStore">
    /// 档位偏好存储（SDS v1.2 §8.6）。<c>null</c> = 不持久化偏好（硬件写入照常，只在内存里生效一次）。
    /// </param>
    /// <exception cref="ArgumentNullException">任一依赖为 null。</exception>
    public PowerLimitService(
        IPowerLimitProvider provider,
        IVendorToolLock vendorLock,
        ISystemPowerStatus powerStatus,
        PowerDefaults defaults,
        TimeProvider time,
        TimeSpan? vendorLockWait = null,
        Action<string>? audit = null,
        IPowerTemperatureSource? temperatureSource = null,
        IPowerBaselineStore? baselineStore = null,
        IPowerPresetStore? presetStore = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(vendorLock);
        ArgumentNullException.ThrowIfNull(powerStatus);
        ArgumentNullException.ThrowIfNull(defaults);
        ArgumentNullException.ThrowIfNull(time);

        if (vendorLockWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(vendorLockWait), vendorLockWait, "等待上限不得为负。");
        }

        _provider = provider;
        _vendorLock = vendorLock;
        _powerStatus = powerStatus;
        _defaults = defaults;
        _time = time;
        _vendorLockWait = vendorLockWait ?? TimeSpan.Zero;
        _audit = audit;
        _temperatureSource = temperatureSource;
        _baselineStore = baselineStore;
        _presetStore = presetStore;
    }

    /// <summary>本机白名单（只读，UI 取三档显示名与硬夹用）。</summary>
    public PowerDefaults Defaults => _defaults;

    /// <summary>下发一档预设（双闸以"未确认"生效；新代码请用带 <paramref name="userConfirmed"/> 的重载）。</summary>
    /// <param name="preset">目标预设；必须落在硬夹与该档区间内。</param>
    /// <param name="ct">取消。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么基线读不到就一个字节都不写</b>（SDS §8.3 的前置硬约束）：适配器的事务内回滚
    /// 目标是「写前快照」。快照缺一项，就意味着这一项<b>写出去之后无法退回</b>——
    /// 例如 STAPM 读到 45 而 PPT-fast 读到 <c>null</c>，写完 PPT-fast 失败时只能退回 STAPM，
    /// 机器停在一个"半新半旧"的功耗状态上，而这个状态没有任何人（我们 / 厂商工具 / 固件）认领。
    /// 更要紧的是：<b>读不到 <c>null</c> 往往不是"没有这一项"，而是"我们根本没有有效读写通道"</b>
    /// （stub 实现三项恒为 null 正是这种情况）。此时写下去大概率也不生效，但 UI 会显示"已应用"。
    /// 因此这条门禁宁可在功能上退化为只读，也不产生不可回滚的写入。
    /// </para>
    /// <para>
    /// <b>取消语义</b>：<paramref name="ct"/> 只作用于适配器调用；<b>已获取的锁在 finally 里释放</b>，
    /// 取消不会把锁泄漏给下一次调用。
    /// </para>
    /// </remarks>
    public Task<ApplyOutcome> ApplyAsync(PowerPreset preset, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preset);

        return ApplyAsync(preset, userConfirmed: false, ct);
    }

    /// <summary>
    /// 下发一档预设并表达"用户已确认"（SDS v1.2 §8.8.1：preset 重载只是"档位 → 三元组"的
    /// 便捷入口，与 <see cref="ApplyAsync(PowerLimitTarget, bool, CancellationToken)"/> 共用同一套双闸）。
    /// </summary>
    /// <param name="preset">目标预设；必须落在硬夹与该档区间内。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="ct">取消。</param>
    public Task<ApplyOutcome> ApplyAsync(PowerPreset preset, bool userConfirmed, CancellationToken ct)
        => ApplyAsync(preset, userConfirmed, PowerVerifyProfile.Full, ct);

    /// <summary>
    /// 下发一档预设并指定写后校验档（开机自动恢复用 <see cref="PowerVerifyProfile.Startup"/>）。
    /// </summary>
    /// <param name="preset">目标预设；必须落在硬夹与该档区间内。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="verify">写后校验档。</param>
    /// <param name="ct">取消。</param>
    public Task<ApplyOutcome> ApplyAsync(
        PowerPreset preset,
        bool userConfirmed,
        PowerVerifyProfile verify,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preset);

        return ApplyCoreAsync(
            preset.ToTarget(),
            userConfirmed,
            () => IsWritablePreset(preset),
            verify,
            ct);
    }

    /// <summary>
    /// 按档位名下发（IPC <c>power.preset</c> 的入口，SDS v1.2 §8.9）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么入口是档位名而不是 <see cref="PowerPreset"/> 对象</b>（计划 v0.2 P2-14）：
    /// 档位语义在<b>服务端</b>映射——UI 只传 <c>quiet</c>/<c>balanced</c>/<c>performance</c>，
    /// 避免客户端与服务端各持一份"档位 → 三元组"的真相；同时"用户选的是哪一档"这个事实
    /// 才能进审计与偏好文件。未知名字在<b>这里</b>拒绝（<see cref="ReasonUnknownPreset"/>），
    /// 分派器不需要第二套词表。
    /// </para>
    /// <para>
    /// <b>settings-only（<paramref name="presetName"/> 省略）</b>：只写 <paramref name="autoApplyOnBoot"/>
    /// 偏好，不碰硬件、不更新档位名（P1-4：否则"想关自动恢复"必须先成功写一次硬件）。
    /// </para>
    /// <para>
    /// <b>偏好写时机（§8.6）</b>：硬件写入<b>成功后</b>才更新档位名；硬件失败时档位名保持旧值，
    /// 但 <paramref name="autoApplyOnBoot"/> 若显式给了仍立即写（它是用户偏好，与硬件结果解耦）。
    /// </para>
    /// </remarks>
    /// <param name="presetName">档位名（大小写不敏感）；<c>null</c> = 只改偏好不碰硬件。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复开关；<c>null</c> = 不改。</param>
    /// <param name="ct">取消。</param>
    public Task<ApplyOutcome> ApplyAsync(
        string? presetName,
        bool userConfirmed,
        bool? autoApplyOnBoot,
        CancellationToken ct) =>
        ApplyAsync(presetName, userConfirmed, autoApplyOnBoot, persistPreference: true, ct);

    /// <summary>
    /// 按档位名下发，并显式声明"这次动作要不要落偏好"（设计 §3.5）。
    /// </summary>
    /// <remarks>
    /// <b>为什么持久化跟着用户动作走、而不跟着"应用"走</b>：开机恢复也会调用本方法，
    /// 若它顺手写盘，每次开机都会刷新 <c>UpdatedAt</c>、把自定义"归并"成档位名，写失败还会
    /// 每次开机留一条假告警。恢复路径因此传 <c>false</c>。
    /// </remarks>
    /// <param name="presetName">档位名（大小写不敏感）；<c>null</c> = 只改偏好不碰硬件。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复开关；<c>null</c> = 不改。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用<b>一个字节都不写</b>偏好文件。</param>
    /// <param name="ct">取消。</param>
    public Task<ApplyOutcome> ApplyAsync(
        string? presetName,
        bool userConfirmed,
        bool? autoApplyOnBoot,
        bool persistPreference,
        CancellationToken ct)
        => ApplyAsync(presetName, userConfirmed, autoApplyOnBoot, persistPreference, PowerVerifyProfile.Full, ct);

    /// <summary>
    /// 按档位名下发并指定写后校验档（开机自动恢复传入 <see cref="PowerVerifyProfile.Startup"/>）。
    /// </summary>
    /// <param name="presetName">档位名（大小写不敏感）；<c>null</c> = 只改偏好不碰硬件。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="autoApplyOnBoot">开机自动恢复开关；<c>null</c> = 不改。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用<b>一个字节都不写</b>偏好文件。</param>
    /// <param name="verify">写后校验档。</param>
    /// <param name="ct">取消。</param>
    public async Task<ApplyOutcome> ApplyAsync(
        string? presetName,
        bool userConfirmed,
        bool? autoApplyOnBoot,
        bool persistPreference,
        PowerVerifyProfile verify,
        CancellationToken ct)
    {
        if (presetName is null)
        {
            // settings-only：调用方（分派器）已按"至少给一个"拒绝过空请求，这里是最后的防线。
            if (autoApplyOnBoot is null)
            {
                return ApplyOutcome.Reject(ErrorCode.OutOfRange, ReasonInvalidArgument, _time.GetUtcNow());
            }

            var at = _time.GetUtcNow();
            if (persistPreference)
            {
                RecordAutoApplyOnly(autoApplyOnBoot.Value);
            }

            return new ApplyOutcome(ErrorCode.Ok, null, Result: null, at);
        }

        if (!TryResolvePreset(presetName, _defaults, out var preset) || preset is null)
        {
            // 未知档位名 = 客户端在问一件我们不提供的事：零设备 IO、零偏好写入。
            return ApplyOutcome.Reject(ErrorCode.OutOfRange, ReasonUnknownPreset, _time.GetUtcNow());
        }

        var outcome = await ApplyAsync(preset, userConfirmed, verify, ct).ConfigureAwait(false);

        if (persistPreference)
        {
            if (outcome.IsApplied)
            {
                // 硬件成功才落档位名（§8.6：文件说有、硬件没有，比反过来危险）；
                // Custom 一并清空——最后生效者胜，否则下一拍读成"并存 = 非法"。
                RecordPreset(CanonicalPresetName(preset.Kind), autoApplyOnBoot);
            }
            else if (autoApplyOnBoot is { } preference)
            {
                // 硬件失败：档位名与自定义一律保持旧值（P16），但开关是用户偏好、立即写（§8.6 例外）。
                RecordAutoApplyOnly(preference);
            }
        }

        return outcome;
    }

    /// <summary>
    /// 按原始三元组下发（IPC <c>power.apply</c> 的入口，M7 P0-R3 #105）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要这个重载</b>：协议里的 <c>stapmW/pptFastW/pptSlowW</c> 是可选字段
    /// （<c>null</c> = 该项不改动），而 <see cref="PowerPreset"/> 是三值齐全的档位对象。
    /// 分派器若为了凑一个 preset 去补当前值，就不得不在服务层之外先读一次硬件——门禁顺序
    /// （锁 → AC → 基线）会被打乱。因此把"原始目标"直接交给同一个内核。
    /// </para>
    /// <para>
    /// <b>区间门退化为硬夹</b>：原始值没有档位名，按 <see cref="PowerModeKind.Manual"/> 的语义
    /// 只受硬夹 <see cref="PowerDefaults.DefaultHardMinW"/>..<see cref="PowerDefaults.DefaultHardMaxW"/>（当前 30–70 W）约束；
    /// 档位区间校验仍由 <see cref="ApplyAsync(PowerPreset, CancellationToken)"/>
    /// 承担。厂商档位按钮走 preset 重载，IPC 手动值走本重载，两条路共用同一套门。
    /// </para>
    /// </remarks>
    public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, CancellationToken ct) =>
        ApplyAsync(target, userConfirmed: false, ct);

    /// <summary>
    /// 按原始三元组下发并表达"用户已确认"（SDS v1.2 §8.8：<c>power.apply</c> 与 <c>power.preset</c>
    /// 共用同一套双闸——只挂 preset 重载等于把确认闸绕过去）。
    /// </summary>
    /// <param name="target">目标三元组（<c>null</c> = 该项不改动，不参与上浮比较）。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="ct">取消。</param>
    public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, bool userConfirmed, CancellationToken ct) =>
        ApplyAsync(target, userConfirmed, persistPreference: true, ct);

    /// <summary>
    /// 按原始三元组下发，并显式声明"这次动作要不要落偏好"（设计 §3.2 / §3.5）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>三分量齐全才记自定义</b>：齐全时记 <c>(null, triple)</c>，下次开机可以整组恢复。
    /// </para>
    /// <para>
    /// <b>部分目标不持久化恢复目标</b>：任一分为 <c>null</c> 时降为 settings-only（<c>(null, null)</c>）。
    /// 保留旧三元组会在下次开机把用户刚改的分量覆盖回去——正是本设计要消灭的"设置莫名丢失"；
    /// 而写一条残缺三元组会让读侧判非法，连开关一起丢。<c>Ok</c> 只代表这次写成功，
    /// 不代表开机会恢复，协议客户端不应期待相反行为。
    /// </para>
    /// <para>
    /// <b>不做"等于某档位就记档位名"的归并</b>：自定义路径恒发 <c>(w, w, w)</c>，与档位三元组
    /// 永不逐分量相等，该分支只可能被协议客户端触发，却会改写用户显式填的自定义语义。
    /// </para>
    /// </remarks>
    /// <param name="target">目标三元组（<c>null</c> = 该项不改动）。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用<b>一个字节都不写</b>偏好文件（开机恢复用）。</param>
    /// <param name="ct">取消。</param>
    public Task<ApplyOutcome> ApplyAsync(
        PowerLimitTarget target,
        bool userConfirmed,
        bool persistPreference,
        CancellationToken ct)
        => ApplyAsync(target, userConfirmed, persistPreference, PowerVerifyProfile.Full, ct);

    /// <summary>
    /// 同上，并指定写后校验档（开机自动恢复走 <see cref="PowerVerifyProfile.Startup"/>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么校验档必须一路透传到 provider</b>：它只影响"等多久给结论"，
    /// 不改变任何一道门（锁 → AC → 基线 → 区间 → 温度 → 确认）的判定顺序与结果。
    /// </remarks>
    /// <param name="target">目标三元组（<c>null</c> = 该项不改动）。</param>
    /// <param name="userConfirmed">用户是否已确认上浮（仅本次有效，不记忆）。</param>
    /// <param name="persistPreference"><c>false</c> = 本次调用<b>一个字节都不写</b>偏好文件。</param>
    /// <param name="verify">写后校验档。</param>
    /// <param name="ct">取消。</param>
    public async Task<ApplyOutcome> ApplyAsync(
        PowerLimitTarget target,
        bool userConfirmed,
        bool persistPreference,
        PowerVerifyProfile verify,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);

        target = _defaults.ResolveCustomTarget(target);
        var outcome = await ApplyCoreAsync(target, userConfirmed, () => IsWritableTarget(target), verify, ct)
            .ConfigureAwait(false);

        if (outcome.IsApplied && persistPreference)
        {
            if (target.StapmW is { } stapm && target.PptFastW is { } fast && target.PptSlowW is { } slow)
            {
                RecordCustom(new PowerLimitTriple(stapm, fast, slow), autoApplyOnBoot: null);
            }
            else
            {
                RecordSettingsOnly(autoApplyOnBoot: null);
            }
        }

        return outcome;
    }

    /// <summary>
    /// 档位名的规范形（偏好文件与自动恢复共用；唯一映射处，避免大小写变体各存一份）。
    /// </summary>
    public static string CanonicalPresetName(PowerModeKind kind) => kind switch
    {
        PowerModeKind.Quiet => "quiet",
        PowerModeKind.Balanced => "balanced",
        PowerModeKind.Performance => "performance",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "手动档没有可持久化的档位名。"),
    };

    /// <summary>
    /// 解析档位名（大小写不敏感）；<see cref="PowerModeKind.Manual"/> 没有名字，恒解析失败。
    /// </summary>
    public static bool TryResolvePreset(string? name, out PowerPreset? preset)
    {
        preset = name?.Trim().ToLowerInvariant() switch
        {
            "quiet" => PowerPreset.Quiet,
            "balanced" => PowerPreset.Balanced,
            "performance" => PowerPreset.Performance,
            _ => null,
        };

        return preset is not null;
    }

    /// <summary>
    /// 按本机白名单解析档位名：先取 <paramref name="defaults"/> 内的同名档（支持 7735U 等专属三档），
    /// 未命中再回落全局单例（370 行为等价）。
    /// </summary>
    /// <remarks>
    /// 2026-12-03：`power.preset="quiet"` 必须写到本机专属值；只用全局单例会永远写 30/35/40。
    /// </remarks>
    public static bool TryResolvePreset(string? name, PowerDefaults defaults, out PowerPreset? preset)
    {
        ArgumentNullException.ThrowIfNull(defaults);

        if (!TryResolvePreset(name, out var shared) || shared is null)
        {
            preset = null;
            return false;
        }

        foreach (var candidate in defaults.Presets)
        {
            if (candidate.Kind == shared.Kind)
            {
                preset = candidate;
                return true;
            }
        }

        preset = shared;
        return true;
    }

    /// <summary>唯一内核：锁 → AC → 当前值 → 区间 → 温度闸 → 确认闸 → 一次事务调用（SDS v1.2 §8.8）。</summary>
    /// <remarks>
    /// <b>双闸只对上浮生效</b>：三分量均不高于当前值（纯降额）时既不读温度也不查基线——
    /// 温度闸的存在理由是"高温不许再加功耗"，纯降额不可能加热；确认闸的存在理由是
    /// "超出厂商设定必须用户点头"，降额永远不超出。基线缺失对纯降额同样放行（§8.8.3），
    /// 否则 ACL 收紧失败的机器上"每次降档都弹框"，用户没有出路。
    /// </remarks>
    private async Task<ApplyOutcome> ApplyCoreAsync(
        PowerLimitTarget target,
        bool userConfirmed,
        Func<bool> rangeOk,
        PowerVerifyProfile verify,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var at = _time.GetUtcNow();

        // ① 厂商工具互斥：锁拿不到 → 只读降级，不产生任何设备 IO（SDS §8.4「不自动杀进程」）。
        if (!TryAcquireVendorLock())
        {
            return ApplyOutcome.Reject(ErrorCode.NotSupported, ReasonVendorLockHeld, at);
        }

        try
        {
            // ② DC 门：ACLineStatus 只有 ==1 才算 AC；255（未知）同样落在这里，fail-closed。
            if (_powerStatus.AcLineStatus != AcLineOnline)
            {
                return ApplyOutcome.Reject(ErrorCode.NotSupported, ReasonDcNotCalibrated, at);
            }

            // ③ 当前值门：三项任一为 null → 不写（理由见 ApplyAsync(PowerPreset) 的注释）。
            var baseline = await _provider.ReadAsync(ct).ConfigureAwait(false);
            if (baseline.StapmW is null || baseline.PptFastW is null || baseline.PptSlowW is null)
            {
                return ApplyOutcome.Reject(ErrorCode.NotSupported, ReasonBaselineUnavailable, at);
            }

            // ④ 区间门：硬夹 + 该档区间。纯计算，不碰硬件。
            if (!rangeOk())
            {
                return ApplyOutcome.Reject(ErrorCode.OutOfRange, ReasonInvalidArgument, at);
            }

            var current = new PowerLimitTriple(
                baseline.StapmW.Value,
                baseline.PptFastW.Value,
                baseline.PptSlowW.Value);

            if (IsUpshift(target, current))
            {
                // ⑤ 温度闸（§8.8.2）：只有"任一分量高于当前值"才读一次温度，纯降额不读。
                var temperature = _temperatureSource?.TryReadFreshPackageC();
                if (temperature is null)
                {
                    // 读不到与"帧陈旧"在这里合流：陈旧帧是 retention 留下的旧值，
                    // 拿旧低温放行上浮等于没有温度闸（P1-10），一律视同读不到。
                    return ApplyOutcome.Reject(ErrorCode.OutOfRange, ReasonTemperatureGateUnavailable, at);
                }

                if (temperature.Value > PowerPreset.UpshiftTemperatureLimitC)
                {
                    return ApplyOutcome.Reject(ErrorCode.OutOfRange, ReasonTemperatureGate, at);
                }

                // ⑥ 确认闸（§8.8.3）：无法证明"非上浮"（目标 ≤ 固件基线）才要求用户确认。
                if (!userConfirmed && !WithinFirmwareBaseline(target))
                {
                    return ApplyOutcome.Reject(ErrorCode.OutOfRange, ReasonConfirmationRequired, at);
                }
            }

            // ⑦ 一次调用、一次事务：三项一起交给适配器（#98），结果原样上抛。
            var result = await _provider.ApplyAsync(target, verify, ct).ConfigureAwait(false);
            return ApplyOutcome.From(result, at);
        }
        finally
        {
            ReleaseVendorLock();
        }
    }

    /// <summary>
    /// 是否上浮：任一非 <c>null</c> 分量高于当前值（保守判据，SDS §8.8.2；
    /// <c>null</c> = 该项不改动，不参与比较）。
    /// </summary>
    private static bool IsUpshift(PowerLimitTarget target, PowerLimitTriple current) =>
        (target.StapmW is { } stapm && stapm > current.StapmW)
        || (target.PptFastW is { } fast && fast > current.FastW)
        || (target.PptSlowW is { } slow && slow > current.SlowW);

    /// <summary>
    /// 确认闸的"非上浮"证明：基线可读、可信，且全部非 <c>null</c> 分量 ≤ 基线 + 0.5 W（§8.8.3）。
    /// </summary>
    /// <remarks>
    /// <b>不使用当前值作参照</b>：用户先降档再升回原档会被误要求确认（那不是"超出厂商设定"）；
    /// 参照只能是固件基线。<see cref="IPowerBaselineStore.IsTrusted"/> 为 <c>false</c>（ACL 收紧失败）
    /// 时视为无法证明——宁可多弹一次确认，也不信任一个可被普通用户改写的文件。
    /// </remarks>
    private bool WithinFirmwareBaseline(PowerLimitTarget target)
    {
        if (_baselineStore is not { } store || !store.IsTrusted || !store.TryRead(out var firmware))
        {
            return false;
        }

        return (target.StapmW is not { } stapm || stapm <= firmware.StapmW + BaselineToleranceW)
            && (target.PptFastW is not { } fast || fast <= firmware.FastW + BaselineToleranceW)
            && (target.PptSlowW is not { } slow || slow <= firmware.SlowW + BaselineToleranceW);
    }

    /// <summary>
    /// 记档位：<c>Preset = name</c>、<c>Custom = null</c>（"最后生效者胜"）。
    /// </summary>
    /// <param name="presetName">规范档位名。</param>
    /// <param name="autoApplyOnBoot">
    /// 本次请求带来的开关；<c>null</c> = 沿用文件里的旧值（无记录按缺省 <c>true</c>，§8.6 读取规则）。
    /// <b>必须在锁内解析</b>：在锁外先读一次再传进来，等于把"读到的旧值"冻结在锁外，
    /// 与并发的 settings-only 请求抢同一份文件时仍会丢开关。
    /// </param>
    private void RecordPreset(string presetName, bool? autoApplyOnBoot) =>
        UpdatePreference((existing, now) => new PowerPresetRecord(
            presetName,
            autoApplyOnBoot ?? existing?.AutoApplyOnBoot ?? true,
            now));

    /// <summary>记自定义：<c>Preset = null</c>、<c>Custom = triple</c>。</summary>
    /// <param name="triple">齐全的三元组（调用方已保证三分量非空）。</param>
    /// <param name="autoApplyOnBoot">同 <see cref="RecordPreset"/>：<c>null</c> = 沿用旧值。</param>
    private void RecordCustom(PowerLimitTriple triple, bool? autoApplyOnBoot) =>
        UpdatePreference((existing, now) => new PowerPresetRecord(
            Preset: null,
            autoApplyOnBoot ?? existing?.AutoApplyOnBoot ?? true,
            now,
            triple));

    /// <summary>
    /// 记 settings-only：<c>(null, null)</c>，只留开关。
    /// </summary>
    /// <remarks>
    /// 这是"现场已无法用一条记录描述"时的唯一正确落点（部分目标成功、旧三元组失效）：
    /// 既不能留着旧恢复目标（会覆盖用户刚改的分量），也不能写残缺三元组（读侧判非法）。
    /// </remarks>
    /// <param name="autoApplyOnBoot">同 <see cref="RecordPreset"/>：<c>null</c> = 沿用旧值。</param>
    private void RecordSettingsOnly(bool? autoApplyOnBoot) =>
        UpdatePreference((existing, now) => new PowerPresetRecord(
            Preset: null,
            autoApplyOnBoot ?? existing?.AutoApplyOnBoot ?? true,
            now,
            Custom: null));

    /// <summary>
    /// 只改开关：<c>Preset</c> 与 <c>Custom</c> 原样保留（硬件失败路径的 §8.6 例外）。
    /// </summary>
    /// <param name="autoApplyOnBoot">用户这次给出的开关值。</param>
    private void RecordAutoApplyOnly(bool autoApplyOnBoot) =>
        UpdatePreference((existing, now) => existing is { } record
            ? record with { AutoApplyOnBoot = autoApplyOnBoot, UpdatedAt = now }
            : new PowerPresetRecord(Preset: null, autoApplyOnBoot, now));

    /// <summary>
    /// 加锁的"读 → 拼 → 写"（设计 §3.1 / §3.4）；写失败只审计，不抛。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 四个入口共用这一处锁与这一处失败处理：分散成四份实现时，任何一份漏了锁或漏了审计，
    /// 症状都是"偶发丢字段 / 静默丢偏好"——线上极难复现，而代价却落在用户的开机设置上。
    /// </para>
    /// <para>
    /// <b>读不出来就放弃本次写</b>：<see cref="PowerPresetReadStatus.Unreadable"/>（IO/ACL/未知版本）
    /// 时旧记录里有什么我们并不知道；用缺省值拼一条写下去，等于把用户关掉的自动恢复
    /// <b>静默打开</b>，还可能抹掉未来版本写的字段。宁可这次设置不落盘，也不能把偏好翻错。
    /// </para>
    /// <para>
    /// <b>内容非法则覆盖自愈</b>：<see cref="PowerPresetReadStatus.Invalid"/> 是"这份文件已经没用了"，
    /// 不覆盖会让用户永远存不进偏好（每次写都读到同一份坏文件）；覆盖是唯一的出路，但要留审计。
    /// </para>
    /// </remarks>
    /// <param name="build">已锁内读到的旧记录与本次时间戳 → 待写记录。</param>
    private void UpdatePreference(Func<PowerPresetRecord?, DateTimeOffset, PowerPresetRecord> build)
    {
        if (_presetStore is null)
        {
            return;
        }

        lock (_preferenceSync)
        {
            var read = _presetStore.Read();

            if (read.Status == PowerPresetReadStatus.Unreadable)
            {
                Audit(AuditPresetStoreUnreadable);
                return;
            }

            var now = _time.GetUtcNow();

            if (!_presetStore.TryWrite(build(read.Record, now)))
            {
                Audit(AuditPresetStoreWriteFailed);
                return;
            }

            if (read.Status == PowerPresetReadStatus.Invalid)
            {
                Audit(AuditPresetStoreInvalidReplaced);
            }
        }
    }

    /// <summary>
    /// 恢复固件默认功耗策略（SDS §8.5）：透传适配器结果，契约是「恢复固件默认、幂等」。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么这里也要拿锁</b>：恢复同样是写硬件。若厂商工具正在写，我们的"恢复默认"会和它的
    /// "设置性能档"互相覆盖<b>并互相触发对方的回写检测</b>——两次写入都被判成"固件接管"。
    /// 拿不到锁就返回 <see cref="ErrorCode.NotSupported"/>，由上层提示"厂商工具正在运行"，
    /// 而不是硬写。
    /// </para>
    /// <para>
    /// <b>为什么不重试</b>：恢复的调用方是停机 / 卸载路径，它有自己的时间预算；
    /// 在这里 sleep 重试会把"停机慢"变成"停机卡住"。锁在对方退出后自然可得，
    /// 下一次启动的恢复会成功——幂等契约允许这样做。
    /// </para>
    /// </remarks>
    /// <param name="ct">取消。</param>
    /// <returns>适配器返回的结果码原样透传；锁拿不到时 <see cref="ErrorCode.NotSupported"/>。</returns>
    public async Task<ErrorCode> RestoreAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!TryAcquireVendorLock())
        {
            return ErrorCode.NotSupported;
        }

        try
        {
            return await _provider.RestoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseVendorLock();
        }
    }

    /// <summary>
    /// 抢厂商工具锁。<see cref="IVendorToolLock.WasAbandoned"/> 只作为诊断素材，不改变放行结论；
    /// <see cref="IVendorToolLock.UnavailableReason"/> 非空时单独留审计——"锁建立不起来"重试无用，
    /// 与"厂商工具正在跑"是两种完全不同的运维结论，混成一条会让排障方向跑偏。
    /// </summary>
    /// <remarks>
    /// <b>结果必须留审计（SDS v1.2 §8.5）</b>：<c>power-lock:acquired</c> / <c>power-lock:missing:&lt;reason&gt;</c>。
    /// M10-1 遗留——现场"读了但写不进去"时无法区分"锁被厂商工具占着"与"我们自己失败"；
    /// provider 内部拿不到锁，锁状态只能由本层留痕。
    /// </remarks>
    private bool TryAcquireVendorLock()
    {
        if (_vendorLock.TryAcquire(_vendorLockWait))
        {
            Audit(AuditPowerLockAcquired);
            return true;
        }

        if (_vendorLock.UnavailableReason is { } unavailable)
        {
            Audit(AuditPowerLockMissingPrefix + "unavailable:" + unavailable);
            Audit(AuditVendorLockUnavailable + ":" + unavailable);
        }
        else
        {
            // 锁对象健康但被占用：厂商工具在跑（正常形态），reason 记 held。
            Audit(AuditPowerLockMissingPrefix + "held");
        }

        return false;
    }

    /// <summary>
    /// 释放厂商工具锁，<b>失败必须留审计</b>：锁留在手里不会报错，只会让此后每一次调用都
    /// 悄悄走 <c>vendor-lock-held</c> 只读降级——用户看到的是"功耗页突然变得不能用了"，
    /// 而日志里没有任何线索。忽略返回值就是把这条线索丢掉。
    /// </summary>
    private void ReleaseVendorLock()
    {
        if (!_vendorLock.TryRelease())
        {
            // 释放失败 = 句柄还留在本进程里，此后每次获取都会被自己挡住（见 IVendorToolLock.TryRecreate）。
            // 重建与审计必须一起做：只重建不记录，现场就只剩"功耗页突然只读"这一条线索。
            _vendorLock.TryRecreate();
            Audit(AuditLockReleaseFailed);
            Audit("power-lock:release-failed:reset");
        }
    }

    /// <summary>写一条审计；钩子缺失或写入失败都不影响本次调用的结论（写硬件已经完成）。</summary>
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
            // 收敛理由：审计写入器可能因磁盘/ACL 失败而抛，但"释放失败"这件事已经在内存里发生，
            // 让 finally 抛出去会把一次成功的写入伪装成失败（同 ControlWorker 的审计兜底策略）。
            // 落一条本地诊断：审计写不进去时，至少调试器/日志监听器还能看到"审计本身失败了"。
            Debug.WriteLine("power-audit-failed:" + ex.GetType().Name);
        }
    }

    /// <summary>
    /// 预设是否可写：三分量都在硬夹内，且（非 <see cref="PowerModeKind.Manual"/> 时）都在该档区间内。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>硬夹与档位区间是两道不同的闸</b>：硬夹（<see cref="PowerDefaults.DefaultHardMinW"/>..<see cref="PowerDefaults.DefaultHardMaxW"/>，当前 15–70 W）是"任何情况下都不许越过的物理边界"；
    /// 档位区间是"这一档的名字所承诺的范围"。把一个 60 W 的预设标成"安静档"能过硬夹但过不了档位区间——
    /// 它没有危险，但它会让 UI 的名字说谎，也让 P-1 的判据无法对齐厂商口径。
    /// </para>
    /// <para>
    /// <b><see cref="PowerModeKind.Manual"/> 只有硬夹</b>：手动档的意义就是"用户自定"，
    /// 给它套一个区间等于把手动档变成第四档预设。
    /// </para>
    /// </remarks>
    private bool IsWritablePreset(PowerPreset preset)
    {
        if (!InClamp(preset.StapmW) || !InClamp(preset.PptSlowW) || !InClamp(preset.PptFastW))
        {
            return false;
        }

        if (preset.Band is not { } band)
        {
            return true;
        }

        return InRange(preset.StapmW, band)
            && InRange(preset.PptSlowW, band)
            && InRange(preset.PptFastW, band);
    }

    private bool InClamp(double value) => value >= _defaults.HardMinW && value <= _defaults.HardMaxW;

    /// <summary>原始目标（IPC 手动值）是否可写：至少一项非 null，且所有非 null 项在硬夹内。</summary>
    private bool IsWritableTarget(PowerLimitTarget target)
    {
        if (target.StapmW is null && target.PptFastW is null && target.PptSlowW is null)
        {
            return false;
        }

        // NaN/±Infinity 参与比较恒为 false，会自然落进拒绝分支（同 InClamp 的写法）。
        return (target.StapmW is not { } stapm || InClamp(stapm))
            && (target.PptFastW is not { } fast || InClamp(fast))
            && (target.PptSlowW is not { } slow || InClamp(slow));
    }

    private static bool InRange(double value, (double MinW, double MaxW) band) =>
        value >= band.MinW && value <= band.MaxW;
}

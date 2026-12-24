using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.Guardian;

/// <summary>回退执行结果（M5 计划 §2.2 交付物 7 / §7 裁决 C3）。</summary>
/// <param name="Outcome">四态结果。</param>
/// <param name="Detail">人读细节（能力验签诊断、错误码、读回模式等）——<b>调用方必须落审计</b>（裁决 C4）。</param>
/// <param name="LockWasAbandoned">本次抢锁是否来自「前持有者异常退出」（服务崩溃的直接证据，进审计）。</param>
public sealed record FallbackResult(FallbackOutcome Outcome, string Detail, bool LockWasAbandoned);

/// <summary>
/// 回退结果四态。无论哪种，调用方都必须继续 <see cref="ServiceRestarter"/>（裁决 C3）。
/// </summary>
public enum FallbackOutcome
{
    /// <summary>写回退完成且读回确认已交还固件。</summary>
    Success = 0,

    /// <summary>抢设备锁超时：跳过写回退（设备可能仍被别的持有者占用），只拉起。</summary>
    SkippedLockTimeout = 1,

    /// <summary>能力门控未过：FR-07 非 Supported（含验签失败/文件缺失），不写硬件，只拉起（SDS §5.5 #70）。</summary>
    SkippedCapability = 2,

    /// <summary>写回退执行了但失败（初始化超时 / SetDefault 失败 / 读回不符）。</summary>
    Failed = 3,
}

/// <summary>能力门控的一次判定（M5 计划 §2.2 交付物 7）。</summary>
/// <param name="Supported">FR-07.fan.fallback 是否 Supported（验签失败/文件缺失 → false）。</param>
/// <param name="Detail">
/// 判定细节，含 capability 加载诊断（<c>SignatureRejected</c>/<c>TrustAnchorMissing</c> 等）——
/// 裁决 C4：这些诊断必须可被调用方拿去落 guardian 审计链，禁止「验签失败仍拉起」成为静默降级。
/// </param>
public sealed record FallbackCapabilityDecision(bool Supported, string Detail);

/// <summary>
/// 能力门控的接缝：Guardian 与服务各自加载 <c>capability.json</c>（SDS §5.5 设备争用顺序 3）。
/// 抽接口是为了让 <see cref="FallbackExecutor"/> 的控制流可单测（假门控注入 Supported/Unsupported），
/// 生产实现见 <c>GuardianCapabilityGate</c>。
/// </summary>
public interface IFallbackCapabilityGate
{
    /// <summary>执行一次门控判定。实现不得抛异常（失败折成 Supported=false + 诊断）。</summary>
    FallbackCapabilityDecision Evaluate();
}

/// <summary>
/// 回退用的设备栈接缝：provider 初始化（全开 Open）+ <see cref="IFanControlProvider"/> +
/// 释放，三件事绑成一个可整体替换的单元（测试注入假件；生产 = LHM 全开组合，见 <c>GuardianDeviceStack</c>）。
/// </summary>
public interface IFallbackDeviceStack : IAsyncDisposable
{
    /// <summary>初始化设备（全开 Open）。实现必须响应 <paramref name="ct"/>（预算由执行器挂）。</summary>
    Task OpenAsync(CancellationToken ct);

    /// <summary>初始化完成后的风扇控制端口。</summary>
    IFanControlProvider Provider { get; }
}

/// <summary>回退执行的预算组（生产 = <see cref="GuardianPolicy"/>；测试注入更小值避免真实等待）。</summary>
public sealed record FallbackOptions
{
    /// <summary>生产默认（全部取 <see cref="GuardianPolicy"/>）。</summary>
    public static FallbackOptions Default { get; } = new()
    {
        LockTimeout = GuardianPolicy.LockTimeout,
        InitBudget = GuardianPolicy.ProviderInitBudget,
        SetDefaultBudget = GuardianPolicy.SetDefaultBudget,
        ReadbackBudget = GuardianPolicy.ReadbackBudget,
    };

    /// <summary>抢设备锁超时。</summary>
    public required TimeSpan LockTimeout { get; init; }

    /// <summary>provider 全开初始化预算（SDS §5.5 #68）。</summary>
    public required TimeSpan InitBudget { get; init; }

    /// <summary>SetDefault 预算。</summary>
    public required TimeSpan SetDefaultBudget { get; init; }

    /// <summary>读回预算。</summary>
    public required TimeSpan ReadbackBudget { get; init; }
}

/// <summary>
/// 回退执行器（M5 计划 §2.2 交付物 7）：抢锁 → 能力门控 → 全开初始化 → SetDefault → 读回 → 释放锁。
/// </summary>
/// <remarks>
/// <para>
/// <b>执行顺序是 SDS §5.5 设备争用顺序第 2 条的直接编码</b>；任何一步失败都收敛成
/// <see cref="FallbackResult"/>（不抛），由调用方继续拉起服务（裁决 C3）。
/// </para>
/// <para>
/// <b>为什么整条管线跑在专用线程上</b>：<see cref="DeviceAccessMutex"/> 的属主是<b>线程</b>，
/// <c>TryAcquire</c> 与释放必须同线程配对；而管线的初始化（~10 s）是真正的异步等待，
/// 如果直接在 async 方法里 await，续体可能落到线程池的任意线程上，释放时内核拒绝
/// （<c>ApplicationException</c>）——锁要等到进程退出才归还，下一次回退永远抢不到。
/// 每次执行起一个后台线程，把「抢锁 → 干活 → 还锁」钉在同一线程上，管线内部用
/// 同步等待衔接（回退本身低频，线程创建成本可忽略）。
/// </para>
/// <para>
/// <b>预算用 <c>CancellationTokenSource.CancelAfter</c> 而不是假时钟</b>：预算保护的是
/// 真实硬件调用（LHM/PawnIO 不会理会假时钟）；取消通过令牌传入底层调用，由底层协作退出。
/// 测试用毫秒级预算 + 假 provider 验证超时分支（必要的极短真实等待）。
/// </para>
/// </remarks>
/// <remarks>
/// <b>类不 sealed、<see cref="ExecuteAsync"/> 为 virtual</b>（M5 批次 2 独立审核修订 A）：
/// 生产实现「永不负异常」是自我约束，但运行时对这条约束的依赖（异常必须被
/// <see cref="GuardianRuntime"/> 兜住，否则状态机卡 Recovering）必须可被测试直接钉死——
/// 测试子类覆写 <see cref="ExecuteAsync"/> 抛异常，验证状态机出口仍然可达。
/// </remarks>
public class FallbackExecutor
{
    // ── 阶段名常量（M5 批次 2 独立审核修订 D）───────────────────────────────────────
    // stage 在 try 内赋值、进 catch 时仍可读（局部变量声明在 try 之外）；DescribeBudget 的
    // switch 认的是同一组常量。曾经「赋值写『全开初始化 provider』、switch 认『初始化设备栈』」
    // 错配，初始化超时的审计 detail 误写「调用方取消」——统一走常量后这种漂移编译期可见。
    private const string StageGate = "能力门控";
    private const string StageInit = "全开初始化 provider";
    private const string StageSetDefault = "SetDefault（交还固件）";
    private const string StageReadback = "读回确认";

    private readonly DeviceAccessMutex _deviceLock;
    private readonly IFallbackCapabilityGate _gate;
    private readonly Func<IFallbackDeviceStack> _stackFactory;
    private readonly FallbackOptions _options;

    /// <summary>创建执行器。</summary>
    /// <param name="deviceLock">跨进程设备锁（生产 = <c>Global\AOOSTAR.DeviceAccess</c>；测试用本地名）。</param>
    /// <param name="gate">能力门控。</param>
    /// <param name="stackFactory">设备栈工厂（每次执行新建；执行器负责释放）。</param>
    /// <param name="options">预算组。</param>
    public FallbackExecutor(
        DeviceAccessMutex deviceLock,
        IFallbackCapabilityGate gate,
        Func<IFallbackDeviceStack> stackFactory,
        FallbackOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(deviceLock);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(stackFactory);

        _deviceLock = deviceLock;
        _gate = gate;
        _stackFactory = stackFactory;
        _options = options ?? FallbackOptions.Default;
    }

    /// <summary>
    /// 执行一次回退。永不负异常（全部收敛为结果）；<paramref name="ct"/> 取消同样折成 <see cref="FallbackOutcome.Failed"/>
    /// ——调用方（tick 循环）在停机时才取消，此时「回退没做完」也要作为事实被审计记录。
    /// </summary>
    public virtual Task<FallbackResult> ExecuteAsync(CancellationToken ct)
    {
        // 见类型注释：专用线程保证互斥体的线程亲和。RunContinuationsAsynchronously 让
        // 调用方（tick 循环）的续体不被钉在回退线程上。
        var completion = new TaskCompletionSource<FallbackResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(RunCore(ct));
            }
            catch (Exception ex)
            {
                // 理论不可达（RunCore 全捕获）；留这道防线避免线程上的异常无声吞掉整个回退。
                completion.TrySetResult(new FallbackResult(
                    FallbackOutcome.Failed,
                    "回退执行线程异常：" + ex.GetType().Name + ":" + ex.Message,
                    LockWasAbandoned: false));
            }
        })
        {
            IsBackground = true,
            Name = "AOOSTAR.Guardian.Fallback",
        };

        thread.Start();
        return completion.Task;
    }

    private FallbackResult RunCore(CancellationToken ct)
    {
        if (!_deviceLock.TryAcquire(_options.LockTimeout))
        {
            return new FallbackResult(
                FallbackOutcome.SkippedLockTimeout,
                "抢设备锁超时（" + _options.LockTimeout.TotalSeconds + " s）：设备可能仍被其它持有者占用，跳过写回退（仍拉起服务）。",
                LockWasAbandoned: false);
        }

        var abandoned = _deviceLock.LastAcquireWasAbandoned;
        var abandonedNote = abandoned ? "；锁来自前持有者异常退出（服务崩溃证据）" : string.Empty;

        // 当前阶段名：进 catch 时仍可读（局部变量声明在 try 之外），异常细节必须带上「死在哪一步」。
        var stage = StageGate;

        try
        {
            var decision = _gate.Evaluate();
            if (!decision.Supported)
            {
                return new FallbackResult(
                    FallbackOutcome.SkippedCapability,
                    "能力门控未过，不写硬件（仍拉起服务）：" + decision.Detail,
                    abandoned);
            }

            IFallbackDeviceStack? stack = null;
            try
            {
                stack = _stackFactory();

                stage = StageInit;
                using (var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    initCts.CancelAfter(_options.InitBudget);
                    stack.OpenAsync(initCts.Token).GetAwaiter().GetResult();
                }

                stage = StageSetDefault;
                ErrorCode code;
                using (var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    writeCts.CancelAfter(_options.SetDefaultBudget);
                    code = stack.Provider.SetDefaultAsync(controlIndex: null, writeCts.Token).GetAwaiter().GetResult();
                }

                if (code != ErrorCode.Ok)
                {
                    return new FallbackResult(
                        FallbackOutcome.Failed,
                        stage + " 失败：" + code,
                        abandoned);
                }

                stage = StageReadback;
                string mode;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    readCts.CancelAfter(_options.ReadbackBudget);
                    // SDS §6.3 的回退读回判据：只有 Default 明确证明已交还固件。
                    // Unknown/未来新增模式必须 fail-closed，不能把"没判出来"当成恢复成功。
                    mode = stack.Provider.ProbeAsync(readCts.Token).GetAwaiter().GetResult().ControlMode;
                }

                if (!string.Equals(mode, FanControlModes.Default, StringComparison.Ordinal))
                {
                    return new FallbackResult(
                        FallbackOutcome.Failed,
                        string.Equals(mode, FanControlModes.Software, StringComparison.Ordinal)
                            ? "读回显示仍有通道处于软件控制（回退未生效）。"
                            : "读回模式 " + mode + " 未明确显示固件控制（回退验证失败）。",
                        abandoned);
                }

                return new FallbackResult(
                    FallbackOutcome.Success,
                    "回退完成：SetDefault Ok，读回模式 " + mode + abandonedNote,
                    abandoned);
            }
            finally
            {
                // 关闭设备栈（CloseAsync 不抛，LHM 契约），失败不影响 outcome。
                stack?.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        catch (OperationCanceledException)
        {
            // 预算超时或调用方取消（停机）：无论哪种，「这一步没做完」都是事实。
            return new FallbackResult(
                FallbackOutcome.Failed,
                stage + " 超过预算或被取消（" + DescribeBudget(stage) + "）。",
                abandoned);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：回退路径上的任何硬件/驱动异常都不得穿透到 tick 循环
            // （穿透 = Guardian 自己挂掉，比回退失败更糟）；折成 Failed + 审计，
            // 由拉起后的服务自己做安全收敛（它启动时会对上次会话做 RestoreAll 判定）。
            return new FallbackResult(
                FallbackOutcome.Failed,
                stage + " 异常：" + ex.GetType().Name + ":" + ex.Message,
                abandoned);
        }
        finally
        {
            // 线程亲和由专用线程保证（见类型注释）；释放失败（非属主）只可能是实现缺陷，
            // TryRelease 返回 false 时说明锁要等进程退出才归还——留进 detail 供审计。
            if (!_deviceLock.TryRelease())
            {
                // 无法在这里再发审计（构造结果已在上面）；诊断留给调用方通过 LastReleaseFailed 查询。
                LastReleaseFailed = true;
            }
        }
    }

    /// <summary>最近一次执行的释放是否失败（诊断/测试观测点；正常恒为 false）。</summary>
    public bool LastReleaseFailed { get; private set; }

    private string DescribeBudget(string stage) => stage switch
    {
        StageInit => "初始化预算 " + _options.InitBudget.TotalSeconds + " s",
        StageSetDefault => "SetDefault 预算 " + _options.SetDefaultBudget.TotalSeconds + " s",
        StageReadback => "读回预算 " + _options.ReadbackBudget.TotalSeconds + " s",
        _ => "调用方取消",
    };
}

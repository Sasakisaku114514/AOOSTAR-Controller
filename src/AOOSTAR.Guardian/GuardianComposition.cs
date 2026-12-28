using AOOSTAR.Adapters.Lhm;
using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.Smu.Detectors;
using AOOSTAR.Adapters.SuperIO;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.Guardian;

/// <summary>能力门控的生产实现：Guardian 自己加载并验签 <c>capability.json</c>（SDS §5.5 设备争用顺序 3）。</summary>
/// <remarks>
/// <para>
/// <b>与服务的加载完全同源</b>：<see cref="CapabilityCatalog.Load"/>（验签 + 匹配）与
/// <see cref="MachineContextProbe.Read"/>（五维上下文，已下沉 Infrastructure）都是同一份代码——
/// 两边对同一台机器必须得出同一个能力结论，否则「服务判可用、Guardian 判不可用」的错位
/// 会让回退能力在真机上无法解释。链是文件级的，服务与 Guardian 各自验一次签不冲突。
/// </para>
/// <para>
/// <b>诊断必须外露</b>（M5 计划 §7 裁决 C4）：验签失败（<c>SignatureRejected</c>）与锚缺失
/// （<c>TrustAnchorMissing</c>）进 <paramref name="detail"/>，调用方落 guardian 审计链——
/// 「验签失败仍拉起」允许，但绝不允许无审计。
/// </para>
/// <para>
    /// <b>Only the CPU/SMU identity detector is revalidated before provider open</b>: it reads CPUID and registry, not LHM.
    /// A same-SKU/same-BIOS 8945HS machine must not inherit the HX370 fallback write permission.
    /// Detectors that require a fully opened provider are intentionally not registered in Guardian.
/// </para>
/// </remarks>
public sealed class GuardianCapabilityGate : IFallbackCapabilityGate
{
    private readonly HostPaths _paths;
    private readonly Action<string>? _warn;

    /// <summary>按路径与诊断回调创建。</summary>
    /// <param name="paths">路径（<see cref="HostPaths.CapabilityJson"/>）。</param>
    /// <param name="warn">诊断回调（探测/加载过程中的 warning；null = 丢弃）。</param>
    public GuardianCapabilityGate(HostPaths paths, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _paths = paths;
        _warn = warn;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 永不抛：<see cref="CapabilityCatalog.Load"/> 的契约就是失败折成「全部 Unsupported」+ 诊断，
    /// 这里再把「不可预期的异常」也折进去，保证 <see cref="FallbackExecutor"/> 的门控步骤无异常出口。
    /// </remarks>
    public FallbackCapabilityDecision Evaluate()
    {
        try
        {
            var context = MachineContextProbe.Read(_warn);
            var result = CapabilityCatalog.Load(_paths.CapabilityJson, context, new RegistryTrustAnchorSource());
            var revalidation = result.Catalog.Revalidate(new DetectorRegistry([new SmuFamilyGateDetector()]));

            var entry = result.Catalog.Query(CapabilityFeatureIds.FallbackFeatureId);
            var supported = entry.State == CapabilityState.Supported;

            // 诊断全量进 detail：审计要能回答「为什么这次没写回退」——
            // 是验签被拒、锚缺失、match 未命中，还是 CPU/SMU 型号闸拒绝，答案都在这里。
            var diagnostics = result.Diagnostics.Count == 0 && revalidation.Count == 0
                ? string.Empty
                : string.Join("; ", result.Diagnostics.Concat(revalidation).Select(static d => d.ToString())) + "；";

            return new FallbackCapabilityDecision(
                supported,
                diagnostics + CapabilityFeatureIds.FallbackFeatureId + "=" + entry.State +
                (string.IsNullOrEmpty(entry.Reason) ? string.Empty : "（" + entry.Reason + "）"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：门控异常 = 能力未知 = 不写硬件（与验签失败同方向），
            // 但必须留痕——静默的「没写回退」就是裁决 C4 要防的形态。
            return new FallbackCapabilityDecision(
                Supported: false,
                Detail: "能力门控异常（按 Unsupported 处理）：" + ex.GetType().Name + ":" + ex.Message);
        }
    }
}

/// <summary>回退设备栈的生产实现：Guardian <b>独立</b>组装 LHM 全开 provider（M5 计划 §2.2 交付物 7）。</summary>
/// <remarks>
/// <para>
/// <b>为什么不复用服务的组合根</b>：Guardian 不引用 AgentService 工程；且「独立实例」是刻意要求
/// ——Guardian 的 provider 生命周期是「每次回退新建 → 用完即弃」，与服务的长驻会话完全不同。
/// 组装方式与服务一致（全开六类开关、经设备访问门串行、同一张映射表），差异只在生命周期。
/// </para>
/// <para>
/// <b>门只管进程内串行，跨进程互斥在锁</b>：<see cref="DeviceAccessGate"/>（专用线程 + 优先级队列）
/// 是进程内纪律；真正的跨进程互斥由 <see cref="FallbackExecutor"/> 持有的
/// <c>Global\AOOSTAR.DeviceAccess</c> 承担。
/// </para>
/// </remarks>
public sealed class GuardianDeviceStack : IFallbackDeviceStack
{
    // 与 ServiceComposition 完全一致的限值：Guardian 的回退写不做限斜率（SetDefault 交还固件），
    // limits 只在 provider 内部参与量化与窗口计算，取值与服务相同避免两套口径。
    private static readonly FanLimits Limits = new(
        minPercent: FanLimits.MinAllowedPercent,
        maxPercent: 100.0,
        maxStepPerSecond: 5.0,
        staleTimeout: TimeSpan.FromSeconds(5));

    private readonly DeviceAccessGate _gate;
    private readonly LhmDeviceSession _session;
    private readonly SuperIoFanControlProvider _provider;

    /// <summary>创建设备栈（不打开设备；打开发生在 <see cref="OpenAsync"/>）。</summary>
    public GuardianDeviceStack()
    {
        _gate = new DeviceAccessGate();
        var identity = new SmuFamilyGate().Evaluate();
        var fanModel = identity.FanModel;
        _session = new LhmDeviceSession(_gate, fanModel, identity.PrimaryOnly);
        var fanHardware = new LhmFanControlHardwareSession(_session, SuperIoFanChannelMap.ForModel(fanModel, identity.PrimaryOnly))
        {
            GuardMacoFan = fanModel == MachineModel.Maco,
        };
        _provider = new SuperIoFanControlProvider(fanHardware, Limits);
    }

    /// <inheritdoc />
    /// <remarks>全开打开（<c>LhmDeviceSession</c> 的六类开关全开是 SDS §4.1 实测结论），失败不抛（会话记录 LastError）。</remarks>
    public Task OpenAsync(CancellationToken ct) => _session.OpenAsync(ct);

    /// <inheritdoc />
    public IFanControlProvider Provider => _provider;

    /// <inheritdoc />
    /// <remarks>关闭失败不抛（<c>LhmDeviceSession.CloseAsync</c> 契约）；门在会话关闭后释放。</remarks>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _gate.Dispose();
        }
    }
}

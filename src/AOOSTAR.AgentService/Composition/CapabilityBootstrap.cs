using AOOSTAR.AgentService.Host;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Capability;
using AOOSTAR.Infrastructure.Security;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// 能力配置加载的生产实现（SDS §6.1 第 2 步、§4.5、§4.4.6）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么「读不出来」不是错误而是降级</b>：<c>capability.json</c> 缺失 / 验签失败 / 锚缺失
/// 对应的是「未安装」或「配置不可信」，此时正确的行为是<b>能力全 Unsupported + UI 横幅</b>，
/// 而不是拒绝启动 —— 只读的实时曲线仍然对用户有价值（SDS §4.5 规则 2「不崩溃、不放行」）。
/// </para>
/// <para>
/// <b>运行时复核（<c>Revalidate</c>）为什么在这里还不可用</b>：M4-C 时全仓没有任何
/// <see cref="IDetector"/> 实现（G0 之前 <c>capability.json</c> 只会有 <c>PendingGate</c> /
/// <c>Unsupported</c>）。用<b>空注册表</b>调 <c>Revalidate</c> 会把每一个 <c>Supported</c>
/// 都收紧成 <c>Unsupported</c>（<c>TryGet</c> 失败 = 无法证明可用），那不是「保守」，
/// 而是把「探测器还没写」伪装成「硬件不支持」，并且会一次性关掉整套手动控制。
/// 因此这里只在注册表确实含探测器时复核，否则记一条诊断 ——
/// 这条取舍已写进 M4-C 的报告，供后续里程碑裁决。
/// </para>
/// </remarks>
public sealed class CapabilityBootstrap : ICapabilityBootstrapper
{
    private readonly HostPaths _paths;
    private readonly IHostDiagnostics _diagnostics;
    private readonly ITrustAnchorSource _anchors;
    private readonly IDetectorRegistry _detectors;

    /// <summary>创建加载器。</summary>
    /// <param name="paths">路径（<c>capability.json</c> 的位置）。</param>
    /// <param name="diagnostics">诊断。</param>
    /// <param name="anchors">注册表信任锚（生产 = <see cref="RegistryTrustAnchorSource"/>）。</param>
    /// <param name="detectors">探测器注册表；<c>null</c> = 空注册表（M4-C 的现状）。</param>
    public CapabilityBootstrap(
        HostPaths paths,
        IHostDiagnostics diagnostics,
        ITrustAnchorSource anchors,
        IDetectorRegistry? detectors = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(anchors);

        _paths = paths;
        _diagnostics = diagnostics;
        _anchors = anchors;
        _detectors = detectors ?? DetectorRegistry.Empty;
    }

    /// <inheritdoc />
    public CapabilityBootResult Load()
    {
        if (!File.Exists(_paths.CapabilityJson))
        {
            var reason = "未安装：capability.json 不存在（" + _paths.CapabilityJson + "）";
            _diagnostics.Warn(reason);

            return new CapabilityBootResult(
                CapabilityCatalog.AllUnsupported(reason),
                [
                    new CapabilityDiagnostic(
                        CapabilityDiagnosticSeverity.Error,
                        CapabilityDiagnosticCodes.DocumentUnreadable,
                        null,
                        reason),
                ],
                TrustAnchorMissing: true);
        }

        var context = MachineContextProbe.Read(_diagnostics.Warn);
        var result = CapabilityCatalog.Load(_paths.CapabilityJson, context, _anchors);
        var anchorMissing = false;

        foreach (var diagnostic in result.Diagnostics)
        {
            if (string.Equals(diagnostic.Code, CapabilityDiagnosticCodes.TrustAnchorMissing, StringComparison.Ordinal))
            {
                anchorMissing = true;
            }
        }

        var catalog = result.Catalog;
        var diagnostics = new List<CapabilityDiagnostic>(result.Diagnostics);

        if (HasAnyDetector())
        {
            // Revalidate 就地收紧目录并返回新增诊断（SDS §4.5 规则 4：运行时只能收紧、不能放宽）。
            var revalidated = catalog.Revalidate(_detectors);
            diagnostics.AddRange(revalidated);

            // 收紧必须留痕：这些诊断此前只回给 UI/诊断报告，日志里查不到，
            // 导致"这台机器为什么只读"只能靠猜（2026-11-25 定位 Zen4 第 4 道闸时踩到：
            // FR-05 声明 Supported、三层闸前两层都过，却仍被降级，日志一片空白）。
            foreach (var d in revalidated)
            {
                _diagnostics.Warn("capability-revalidate:" + d.ToString());
            }
        }
        else
        {
            // 见类型注释：空注册表复核会把所有 Supported 一次性收紧，因此显式跳过并留痕。
            var note = new CapabilityDiagnostic(
                CapabilityDiagnosticSeverity.Warning,
                "capability.revalidate-skipped",
                null,
                "未注册任何 IDetector：跳过运行时复核（G0 前 capability 只有 PendingGate/Unsupported）。");

            diagnostics.Add(note);
            _diagnostics.Warn("capability:" + note.Code + ":" + note.Message);
        }

        return new CapabilityBootResult(catalog, diagnostics, anchorMissing);
    }

    private bool HasAnyDetector()
    {
        foreach (var id in Enum.GetValues<DetectorId>())
        {
            if (_detectors.TryGet(id, out _))
            {
                return true;
            }
        }

        return false;
    }
}

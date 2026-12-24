using System.Diagnostics.CodeAnalysis;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>单个探测器的结论。<see cref="Detail"/> 会被写进审计/日志，便于事后解释"为什么降级了"。</summary>
/// <param name="Available">是否可用。只有 <c>true</c> 才有意义——<c>false</c> 一定是保守结论。</param>
/// <param name="Detail">人读的判定依据（例如"IT8613E 通道 1..3 的 TachIndex 全为 null"）。</param>
public readonly record struct DetectorResult(bool Available, string Detail)
{
    /// <summary>可用。</summary>
    public static DetectorResult Ok(string detail) => new(true, detail);

    /// <summary>不可用。</summary>
    public static DetectorResult Fail(string detail) => new(false, detail);

    /// <summary>缺省细节的副本（<c>default(DetectorResult)</c> 的 <see cref="Detail"/> 为 null）。</summary>
    public string SafeDetail => Detail ?? string.Empty;
}

/// <summary>
/// 单个能力探测器（SDS §4.5 规则 0：每个 <see cref="DetectorId"/> 对应一个实现）。
/// </summary>
/// <remarks>
/// <b>实现必须是"只读探测"</b>：不得改变硬件状态、不得抛异常期望被上层"理解"。
/// 探测器内部允许抛（驱动 IO 会抛），由 <see cref="CapabilityCatalog.Revalidate"/> 兜住并记为失败——
/// 抛异常一律按"不可用"处理，这是唯一安全的方向。
/// </remarks>
public interface IDetector
{
    /// <summary>该实现负责的 ID。</summary>
    DetectorId Id { get; }

    /// <summary>执行探测。可能阻塞（读驱动），调用方在非 UI 线程使用。</summary>
    DetectorResult Detect();
}

/// <summary>按 <see cref="DetectorId"/> 取探测器的注册表。</summary>
/// <remarks>
/// 抽出来的理由与 <c>IAuditHeadStore</c> 一致：测试不依赖管理员权限与真实硬件。
/// 生产实现（M3）在组合根里注册；测试注入假探测器。
/// </remarks>
public interface IDetectorRegistry
{
    /// <summary>取探测器；未注册 → <c>false</c>（调用方必须按"无法证明可用"处理）。</summary>
    bool TryGet(DetectorId id, [NotNullWhen(true)] out IDetector? detector);
}

/// <summary>默认实现：构造时固化，只读，可并发读取。</summary>
public sealed class DetectorRegistry : IDetectorRegistry
{
    private readonly Dictionary<DetectorId, IDetector> _detectors;

    /// <summary>按实现集合创建；同一 ID 重复注册 → 抛异常（组合根接线错误要尽早暴露）。</summary>
    public DetectorRegistry(IEnumerable<IDetector> detectors)
    {
        ArgumentNullException.ThrowIfNull(detectors);

        _detectors = new Dictionary<DetectorId, IDetector>();
        foreach (var detector in detectors)
        {
            ArgumentNullException.ThrowIfNull(detector);

            if (!_detectors.TryAdd(detector.Id, detector))
            {
                throw new ArgumentException($"探测器 {detector.Id} 重复注册。", nameof(detectors));
            }
        }
    }

    /// <summary>空注册表：所有探测都取不到 → <see cref="CapabilityCatalog.Revalidate"/> 全部收紧。</summary>
    public static DetectorRegistry Empty { get; } = new(Array.Empty<IDetector>());

    /// <inheritdoc />
    public bool TryGet(DetectorId id, [NotNullWhen(true)] out IDetector? detector) =>
        _detectors.TryGetValue(id, out detector);
}

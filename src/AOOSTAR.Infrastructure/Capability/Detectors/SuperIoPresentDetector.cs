namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// SuperIO 型号的注入源（M5 批次 1 的骨架接口）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是接口而不是直接依赖 LHM</b>：<see cref="SuperIoPresentDetector"/> 在 Infrastructure 层，
/// 不得引用 Adapters 工程（层次方向）。全开 provider 后由适配器侧（批次 2/3 接线）把
/// SuperIO 硬件对象名（如 <c>ITE IT8613E</c>）回填进来。
/// </para>
/// <para>
/// <b>为什么型号是「最近一次观测值」而不是探测动作</b>：型号只在 <c>Computer.Open()</c>（实测 9805 ms，
/// SDS §5.5 #66）后可读，探测器被调用的时机（Revalidate）不该再触发一次 9.8 s 的全开——
/// 它只读 provider 已经看到的东西。读不到（provider 未开/未识别）→ <c>null</c>（fail-closed）。
/// </para>
/// </remarks>
public interface ISuperIoModelSource
{
    /// <summary>当前观测到的 SuperIO 硬件对象名（如 <c>ITE IT8613E</c>）；未观测到为 <c>null</c>。</summary>
    string? CurrentModel { get; }
}

/// <summary><see cref="ISuperIoModelSource"/> 的可写实现：由接线方（批次 2/3 的采样桥）回填。</summary>
public sealed class MutableSuperIoModelSource : ISuperIoModelSource
{
    /// <inheritdoc />
    public string? CurrentModel { get; set; }
}

/// <summary>
/// <see cref="DetectorId.SuperIOPresent"/> 探测器（M5 新增，SDS §5.5 #71）：
/// 验证「观测到了 SuperIO 硬件对象」。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只验「存在」</b>：FR-07（SetDefault 交还固件）的硬件前提只是「板上有可对话的 SuperIO」，
/// 弱于 FR-06 的「tach→control 映射已建立」。模型名与配置声明的一致性复核（收紧方向）
/// 在批次 2/3 接线后按 SDS §4.5 规则 4 追加，本骨架先钉住「读不到 = 不可用」这条底线。
/// </para>
/// <para>
/// <b>失败方向唯一</b>：型号为 null/空白（provider 未全开、主板未被 LHM 识别、接线未完成）一律
/// <see cref="DetectorResult.Fail"/>——探测器的 false 必须永远是保守结论。
/// </para>
/// </remarks>
public sealed class SuperIoPresentDetector : IDetector
{
    private readonly ISuperIoModelSource _source;

    /// <summary>按型号源创建。</summary>
    /// <param name="source">型号注入源；批次 2/3 由采样路径回填，未回填时恒为 Fail（保守）。</param>
    public SuperIoPresentDetector(ISuperIoModelSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
    }

    /// <inheritdoc />
    public DetectorId Id => DetectorId.SuperIOPresent;

    /// <inheritdoc />
    public DetectorResult Detect()
    {
        var model = _source.CurrentModel;

        if (string.IsNullOrWhiteSpace(model))
        {
            return DetectorResult.Fail("未观测到 SuperIO 硬件对象（provider 未全开、主板未被识别或接线未完成）。");
        }

        return DetectorResult.Ok("SuperIO 型号：" + model);
    }
}

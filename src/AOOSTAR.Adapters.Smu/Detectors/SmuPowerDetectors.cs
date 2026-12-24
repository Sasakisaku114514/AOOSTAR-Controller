using AOOSTAR.Infrastructure.Capability;

namespace AOOSTAR.Adapters.Smu.Detectors;

/// <summary>
/// <see cref="DetectorId.SmuMailboxWritable"/> 探测器（SDS v1.1 §18.7）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只读环境 + 闸，不做写入探测</b>：探测器会在每次能力复核时被调用（启动、配置变化），
/// 而"验证 mailbox 可写"的唯一直接方法是<b>写一次 SMU</b>——那会把探测变成硬件变更，
/// 与 <see cref="IDetector"/> 的"只读探测"契约冲突。因此本探测器回答的是
/// "写通路的静态前提是否成立"；真正的 G4 空转写入证据由 capability.json 的 state 承载
/// （G4 前只能是 <c>PendingGate</c>，G4 后才允许重签为 <c>Supported</c>）。
/// </para>
/// <para>
/// <b>失败方向唯一</b>：三层闸任一不满足、或本轮已封印 → <see cref="DetectorResult.Fail"/>。
/// 探测器的 false 永远是保守结论。
/// </para>
/// </remarks>
public sealed class SmuMailboxWritableDetector : IDetector
{
    private readonly ISmuWriteGate _gate;
    private readonly Func<bool> _isSealed;
    private readonly Func<bool>? _isModuleLoaded;

    /// <summary>创建探测器。</summary>
    /// <param name="gate">三层硬闸。</param>
    /// <param name="isSealed">本轮是否已封印；<c>null</c> = 未接线（按未封印处理，闸仍会拒绝）。</param>
    /// <param name="isModuleLoaded">
    /// 模块 blob 是否通过大小/哈希校验；<c>null</c> = 未接线（跳过该判据）。
    /// 组合根必须传，否则哈希不符时探测器会错误地宣称"可写"。
    /// </param>
    /// <exception cref="ArgumentNullException">闸为 null。</exception>
    public SmuMailboxWritableDetector(
        ISmuWriteGate gate,
        Func<bool>? isSealed = null,
        Func<bool>? isModuleLoaded = null)
    {
        ArgumentNullException.ThrowIfNull(gate);
        _gate = gate;
        _isSealed = isSealed ?? (static () => false);
        _isModuleLoaded = isModuleLoaded;
    }

    /// <inheritdoc />
    public DetectorId Id => DetectorId.SmuMailboxWritable;

    /// <inheritdoc />
    public DetectorResult Detect()
    {
        if (_isModuleLoaded is not null && !_isModuleLoaded())
        {
            return DetectorResult.Fail("RyzenSMU.bin 未通过大小/哈希校验（G1 No-Go）。");
        }

        if (_isSealed())
        {
            return DetectorResult.Fail("power-write 已封印（上一次写入未确认或未恢复）。");
        }

        var verdict = _gate.Evaluate();
        return verdict.Allowed
            ? DetectorResult.Ok("三层硬闸通过：" + verdict.Detail)
            : DetectorResult.Fail("三层硬闸拒绝：" + verdict.Detail);
    }
}

/// <summary>
/// <see cref="DetectorId.SmuFamilyGate"/> 探测器：用 CPUID + SystemProductName 防止换 CPU 后继承旧机型写权限。
/// </summary>
public sealed class SmuFamilyGateDetector : IDetector
{
    private readonly SmuFamilyGate _gate;

    public SmuFamilyGateDetector(SmuFamilyGate? gate = null)
    {
        _gate = gate ?? new SmuFamilyGate();
    }

    /// <inheritdoc />
    public DetectorId Id => DetectorId.SmuFamilyGate;

    /// <inheritdoc />
    public DetectorResult Detect()
    {
        var verdict = _gate.Evaluate();
        return verdict.Allowed
            ? DetectorResult.Ok("CPU/SMU 型号白名单通过：" + verdict.Detail)
            : DetectorResult.Fail("CPU/SMU 型号白名单拒绝：" + verdict.Detail);
    }
}

/// <summary>
/// <see cref="DetectorId.SmuReadbackStable"/> 探测器（SDS v1.1 §18.7 / 计划 Q4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么本轮恒为 Fail</b>：该能力的判据是 G5 的"写后 10 s/60 s 读回与写入值差 ≤ ±1 W"
/// （SDS §18.4）。G5 尚未在 370 上执行，任何返回 true 的实现都是在没有证据的情况下
/// 放行 FR-05 的"读回稳定"前提。探测器只报告"证据是否已登记"，证据本身由
/// <paramref name="g5Evidence"/> 的接线方在 G5 签字后翻真——本轮组合根传 <c>false</c>。
/// </para>
/// </remarks>
public sealed class SmuReadbackStableDetector : IDetector
{
    private readonly Func<bool> _g5Evidence;

    /// <summary>创建探测器。</summary>
    /// <param name="g5Evidence">G5 证据是否已登记；<c>null</c> = 未登记（恒 Fail）。</param>
    public SmuReadbackStableDetector(Func<bool>? g5Evidence = null)
    {
        _g5Evidence = g5Evidence ?? (static () => false);
    }

    /// <inheritdoc />
    public DetectorId Id => DetectorId.SmuReadbackStable;

    /// <inheritdoc />
    public DetectorResult Detect() => _g5Evidence()
        ? DetectorResult.Ok("G5 写后读回稳定性证据已登记。")
        : DetectorResult.Fail("G5 未完成：写后读回稳定性尚未实测（本轮不得为 Supported）。");
}

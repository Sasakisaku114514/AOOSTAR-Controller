using AOOSTAR.Application.Control;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// A-9 裁决（保守默认，可放宽）：曲线启用中拒绝手动 <c>fan.set</c> 的分派器装配层守卫。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么在这一层</b>：曲线泵与手动写共用同一条「虚拟手动源」路径
/// （<see cref="ControlWorker.SetManualTargetAsync"/>）。曲线启用时两者交替写会让占空比
/// 逐拍抖动、审计里出现「同一秒两个写入者」的歧义（A-9 裁决理由）。
/// 拦截点选在 <see cref="IManualTargetSink"/> 的装饰层——组合根装配分派器的地方——
/// <see cref="RequestDispatcher"/>（冻结名单之外但语义冻结的协议层）与
/// <see cref="ControlWorker"/>（冻结核心）都零改动。
/// </para>
/// <para>
/// <b>为什么拒绝码是 <see cref="ErrorCode.DeviceBusy"/></b>：手动写通道当前被曲线占用，
/// 关闭曲线后重试即可成功——语义是「暂时被占用」而不是「永远做不了」
/// （<c>NotSupported</c> 会误导 UI 永久隐藏手动控制）。它也是写失败滑窗明确忽略清单里的码
/// （M3 裁决 7）：「被策略拒绝」不是「写失败」——本守卫不经 <see cref="ControlWorker"/>，
/// 滑窗本就不参与，选它让这一语义在两层保持一致。禁止新增 IPC 契约值（A-9 硬约束）。
/// </para>
/// <para>
/// <b>提示串为什么只能落在审计/诊断</b>：<see cref="ManualTargetResult"/> 与
/// <see cref="DutyWriteResultDto"/> 都没有文本槽，往响应里加字段属于改 IPC 契约（禁止）。
/// 提示串以 <see cref="DenyHint"/> 常量暴露，UI 里程碑据它渲染「曲线已启用，请先关闭曲线」；
/// 服务端在此留一条审计说明拒绝原因（固定串，无用户输入）。
/// </para>
/// </remarks>
public sealed class CurveManualTargetGuard : IManualTargetSink, ICurveManualBypass
{
    /// <summary>拒绝提示串（A-9 裁决原文）。</summary>
    public const string DenyHint = "曲线已启用，请先关闭曲线";

    private readonly IManualTargetSink _inner;
    private readonly Func<bool> _isCurveEnabled;
    private readonly StateStore _state;
    private readonly Action<string>? _audit;

    /// <summary>按内层入口与「曲线是否启用」事实创建。</summary>
    /// <param name="inner">真实入口（<c>ControlWorkerManualTarget</c>）。</param>
    /// <param name="isCurveEnabled">可注入事实：曲线泵的 <c>IsCurveEnabled</c>。</param>
    /// <param name="state">状态快照（<c>ManualTargetResult.StateVersion</c> 与写路径同源）。</param>
    /// <param name="audit">拒绝留痕钩子（组合根接审计链；固定串）。</param>
    public CurveManualTargetGuard(
        IManualTargetSink inner,
        Func<bool> isCurveEnabled,
        StateStore state,
        Action<string>? audit = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(isCurveEnabled);
        ArgumentNullException.ThrowIfNull(state);

        _inner = inner;
        _isCurveEnabled = isCurveEnabled;
        _state = state;
        _audit = audit;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 曲线自己的写入必须绕过本守卫（否则第二次应用曲线必被"曲线已启用"拒绝，
    /// 370 审计 seq 40/46/52 即此现场）。暴露内层入口而不是在守卫里判断"调用者是不是曲线"，
    /// 是因为守卫拿不到调用者身份，猜身份比显式旁路更危险。
    /// </remarks>
    public IManualTargetSink CurveOwned => _inner;

    /// <inheritdoc />
    public bool IsFallingBack => _inner.IsFallingBack;

    /// <inheritdoc />
    public int? ManualChannel => _inner.ManualChannel;

    /// <inheritdoc />
    public Task<ManualTargetResult> SetManualTargetAsync(int callerSessionId, double percent, CancellationToken ct)
    {
        if (_isCurveEnabled())
        {
            _audit?.Invoke("denied:curve-enabled（" + DenyHint + "）");
            return Task.FromResult(new ManualTargetResult(
                ErrorCode.DeviceBusy,
                percent,
                ReadbackPercent: null,
                _state.StateVersion));
        }

        return _inner.SetManualTargetAsync(callerSessionId, percent, ct);
    }
}

/// <summary>
/// 曲线档位 Reset 的挂点判定（纯函数）：组合根的合成多播按它决定是否
/// <see cref="FanCurvePump.RequestReset"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>Reset 的语义</b>（<see cref="FanCurveEvaluator.Reset"/>）：丢弃滞回状态，
/// 下一拍直接按温度落档。凡是「档位历史不再可信」的时刻都必须 Reset，
/// 否则第一拍会沿用旧档位索引——或卡在高位下不来，或跳到与当前温度无关的档。
/// </para>
/// <para>
/// <b>lease 换手为什么按 HolderSessionId 比较而不是按视图相等</b>：renew 只刷新到期时间，
/// 持有者没变、档位历史仍然可信；每次续租都 Reset 会让滞回失效，
/// 温度在阈值附近时风扇反复换档（可听、且磨损）。
/// </para>
/// </remarks>
public static class CurveResetPolicy
{
    /// <summary>lease 换手（获取 / 丢失 / 被抢占）→ Reset。</summary>
    public static bool ShouldResetOnLeaseChanged(LeaseView? before, LeaseView? after) =>
        (before?.HolderSessionId ?? -1) != (after?.HolderSessionId ?? -1);

    /// <summary>
    /// 控制事件处理后的 Reset 判定：RequiresFallback（回退 = 交还固件，硬件被固件接管过）∨
    /// 离开 Manual（含固件接管 / 解锁 / 关机收敛）∨ 挂起唤醒（设备基线已作废）。
    /// </summary>
    public static bool ShouldResetAfterHandle(ControlEvent e, StateChange change) =>
        change.RequiresFallback ||
        (change.From == ControlState.Manual && change.To != ControlState.Manual) ||
        e is SuspendResumeEvent;
}

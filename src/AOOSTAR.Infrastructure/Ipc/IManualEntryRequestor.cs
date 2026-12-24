using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 进入手动控制的结果（<see cref="IManualEntryRequestor.EnterAsync"/> 的返回值）。
/// </summary>
/// <param name="Code">结果码；成功恒为 <see cref="ErrorCode.Ok"/>。</param>
/// <param name="Channel">成功后服务端实际受控的通道（LHM <c>ControlIndex</c>）；失败为 <c>null</c>。</param>
/// <param name="Reason">
/// 固定词表的短原因（<c>entered</c> / <c>timeout</c> / <c>channel-mismatch</c> /
/// <c>queue-full</c> / <c>stopped</c> / <c>cancelled</c>），只用于审计与日志。
/// <b>不得</b>携带任何客户端输入：它会原样进审计链（SDS §8）。
/// </param>
/// <param name="AdmissionReason">
/// 状态机准入拒绝的原始串（<c>missing:temps,confirm,lease,capability,blocked</c>，
/// 来自 <see cref="ControlCoordinator.DescribeMissingAdmission"/>）；非准入失败为 <c>null</c>。
/// <see cref="RequestDispatcher"/> 据它把 <c>data.reason</c> 回传给 UI（SDS §4.4.4 fan.takeover 行），
/// 因此它与 <see cref="Reason"/> 一样<b>只出固定词表</b>、绝不携带异常消息。
/// </param>
/// <remarks>
/// <b>为什么原因用固定词表而不是异常消息</b>：这条字符串会与 <c>attempt</c> 一起进防篡改哈希链，
/// 而异常消息里常带路径、句柄号、甚至设备名。固定词表让"失败到底属于哪一类"可被日志检索，
/// 也让审计内容与硬件拓扑解耦。
/// </remarks>
public sealed record ManualEntryResult(ErrorCode Code, int? Channel, string Reason, string? AdmissionReason = null)
{
    /// <summary>把"状态机已进入 Manual"记成结果。</summary>
    /// <param name="channel">实际受控通道。</param>
    public static ManualEntryResult Entered(int channel) => new(ErrorCode.Ok, channel, "entered");

    /// <summary>投递成功但状态在超时窗口内没有转到 Manual。</summary>
    /// <param name="admissionReason">
    /// 超时窗口内观察到的最后一次准入拒绝串；投递之后没有新的拒绝（事件可能仍在排队或循环停摆）
    /// 时为 <c>null</c>——把上一次接管的遗留原因当成这一次的原因，是编造事实。
    /// </param>
    public static ManualEntryResult Timeout(string? admissionReason = null) =>
        new(ErrorCode.ControlUnavailable, null, "timeout", admissionReason);

    /// <summary>失败（原因取自固定词表）。</summary>
    /// <param name="code">失败码。</param>
    /// <param name="reason">固定词表里的原因。</param>
    /// <param name="admissionReason">准入拒绝串（仅准入类失败携带）。</param>
    public static ManualEntryResult Rejected(ErrorCode code, string reason, string? admissionReason = null) =>
        new(code, null, reason, admissionReason);

    /// <summary>是否成功（<b>只有</b> <see cref="ErrorCode.Ok"/> 且带通道才算）。</summary>
    public bool Succeeded => Code == ErrorCode.Ok && Channel is not null;
}

/// <summary>
/// "请让服务端进入手动控制"的入口（<c>fan.takeover</c> 的唯一依赖）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这个端口</b>：<c>fan.set</c> 只接受"服务端此刻正受手动控制的那个通道"
/// （<see cref="IManualTargetSink.ManualChannel"/>），而 Manual 态只能由
/// <c>EnterManualRequest</c> 驱动状态机达成。此前<b>生产代码零处投递该事件</b>，
/// 于是 <c>fan.set</c> 在任何装配下都恒回 <see cref="ErrorCode.ControlUnavailable"/>。
/// 本端口就是那个缺失的投递者。
/// </para>
/// <para>
/// <b>为什么不直接让分派器持有 <c>ControlWorker</c></b>：冻结核心（SDS M4）不允许协议层
/// 直接驱动控制循环；把"投递 + 等待状态迁移"收成一个端口后，分派器只依赖
/// "给我一个通道或者告诉我为什么不行"，而轮询超时这类实现细节留在组合根。
/// </para>
/// </remarks>
public interface IManualEntryRequestor
{
    /// <summary>
    /// 请求进入手动控制，并等待状态机真正转到 Manual。
    /// </summary>
    /// <param name="channel">
    /// 调用方要求受控的通道；<c>null</c> = 由服务端自己挑一个可写通道
    /// （状态机按"第一个带转速反馈的通道"选，SDS §3.3 规则 4）。
    /// 实现必须校验最终通道与要求一致，不一致即失败——否则 UI 会显示"已接管风扇 2"，
    /// 而服务端实际在写风扇 1。
    /// </param>
    /// <param name="ct">取消（请求结束 / 连接断开）。</param>
    /// <returns>成功带通道；失败带原因，不抛业务异常。</returns>
    ValueTask<ManualEntryResult> EnterAsync(int? channel, CancellationToken ct);
}

/// <summary>
/// 控制类 op 失败响应 <c>data.reason</c> 的<b>固定词表</b>（SDS §4.4.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么存在这个类</b>：失败原因最终要回显给用户（"接管失败：温度无效"）。
/// 若词表散在各调用点，一处顺手拼上异常消息，"绝不带异常消息/路径/客户端输入"的红线
/// （经 <see cref="LogSanitizer"/> 的 SanitizerContext）就只在该处被守住。
/// 收口成一个谓词后，响应侧只接受通过它的串，越界的串会被单元用例拦截。
/// </para>
/// </remarks>
public static class ControlReasons
{
    /// <summary>状态机准入拒绝串前缀（<see cref="ControlCoordinator.DescribeMissingAdmission"/>）。</summary>
    public const string MissingPrefix = "missing:";

    /// <summary>状态在超时窗口内没有迁移到 Manual。</summary>
    public const string Timeout = "timeout";

    /// <summary>控制事件队列已满。</summary>
    public const string QueueFull = "queue-full";

    /// <summary>控制循环已停止。</summary>
    public const string Stopped = "stopped";

    /// <summary>fan.preset 前置条件未满足：服务端尚未进入手动控制（UI 需先 fan.takeover）。</summary>
    public const string NotManual = "not-manual";

    /// <summary>
    /// 该原因串是否允许出现在失败响应的 <c>data.reason</c> 里（固定词表判定）。
    /// </summary>
    /// <remarks>
    /// <c>channel-mismatch</c> / <c>entered</c> 等<b>不</b>在回显集合里：前者是调用方参数错误
    /// （错误码已表达，回显只会多一个要维护的词），后者是成功原因。词表收紧时改这里即可。
    /// </remarks>
    public static bool IsReportable(string? reason) =>
        reason is not null &&
        (reason.StartsWith(MissingPrefix, StringComparison.Ordinal) ||
         reason is Timeout or QueueFull or Stopped or NotManual);
}

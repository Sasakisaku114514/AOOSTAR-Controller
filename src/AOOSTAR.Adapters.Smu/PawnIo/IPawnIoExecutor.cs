namespace AOOSTAR.Adapters.Smu.PawnIo;

/// <summary>
/// 一次 PawnIO 模块调用的通道状态（SDS v1.1 §18.2）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不是直接暴露 HRESULT/NTSTATUS</b>：上层只关心三件事——成功、SMU 说"不认识这条命令"
/// （双写后它只说明"这个平台不认这条通道"，不再是回退触发条件）、以及其它失败。把原始码收敛成枚举，
/// 判定就不会散落在 provider 的 if 里，也不会有人拿 <c>0x80070057</c> 之类的魔法数做业务分支。
/// </para>
/// <para>
/// <b>UnknownCmd 的识别是不精确的（SDS 与模块事实的偏差，实施时记录）</b>：
/// RyzenSMU.p 把 SMUStatus 经 <c>smu_status_to_nt</c> 转成 NTSTATUS，PawnIOLib 再经
/// <c>RtlNtStatusToDosError</c> 转成 HRESULT。UnknownCmd(0xFE) → STATUS_INVALID_INFO_CLASS
/// → DOS 87（ERROR_INVALID_PARAMETER）。模块对尺寸/参数错误也返回同一个 DOS 码，
/// 因此本层只能按"我们固定传正确尺寸"这一前提把它解释为 UnknownCmd。
/// </para>
/// </remarks>
public enum SmuChannelStatus
{
    /// <summary>调用成功（SMU 返回 SMU_OK）。</summary>
    Ok = 0,

    /// <summary>
    /// SMU 不认识该命令。它<b>不构成失败</b>：M10-1 起每个分量都双写（MP1 → RSMU），
    /// 只认 MP1 或只认 RSMU 的 SKU 都会对另一条通道回这个码，成败只由读回裁决
    /// （<c>docs/impl/m10-0-channel-experiment.md</c>、SDS v1.2 §2.2）。
    /// </summary>
    UnknownCmd = 1,

    /// <summary>SMU 忙（RSP 未清或 CmdRejectedBusy）。</summary>
    Busy = 2,

    /// <summary>等待 RSP 超时（模块内部 SMU_RETRIES_MAX 用尽）。</summary>
    Timeout = 3,

    /// <summary>通道不可用：PawnIO 未安装、DLL 加载失败或模块加载失败。</summary>
    ChannelUnavailable = 4,

    /// <summary>其它失败（前置条件不满足 / SMU_Failed / 未识别状态）。</summary>
    Failed = 5,
}

/// <summary>一次模块调用的结果。<see cref="Output"/> 只在 <see cref="Status"/> 为 <see cref="SmuChannelStatus.Ok"/> 时有意义。</summary>
/// <param name="Status">通道状态。</param>
/// <param name="Output">模块写回的 64 位单元（长度 = 调用方请求的 output 数，失败时为空数组）。</param>
/// <param name="Detail">诊断串（HRESULT 十六进制 / 异常类型名），只进日志，不含用户输入。</param>
public readonly record struct PawnIoExecution(SmuChannelStatus Status, ulong[] Output, string? Detail)
{
    /// <summary>成功结果。</summary>
    public static PawnIoExecution Ok(ulong[] output) => new(SmuChannelStatus.Ok, output, null);

    /// <summary>失败结果（无输出）。</summary>
    public static PawnIoExecution Fail(SmuChannelStatus status, string detail) =>
        new(status, Array.Empty<ulong>(), detail);
}

/// <summary>
/// PawnIO 执行器（SDS v1.1 §18.1）：<c>open → load(签名 blob) → execute → close</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把"打开/加载"藏进每次 Execute</b>：SDS §18.2 要求句柄"每次操作后释放（不常驻）"。
/// 常驻句柄会让一次未释放的异常路径把设备锁在进程生命周期里，而 PawnIO 的句柄是全局设备对象，
/// 泄漏的代价不是内存，是"厂商工具/监控软件再也打不开"。
/// </para>
/// <para>
/// <b>为什么接口返回结果而不是抛异常</b>：驱动调用失败是<b>正常业务分支</b>（未安装、被占用、
/// SMU 不支持），与 <see cref="AOOSTAR.Domain.Ports.IPowerLimitProvider"/> 的"运行期失败用
/// ErrorCode 表达、不抛"一致。真实实现只对"进程被取消"让 <see cref="OperationCanceledException"/> 穿过。
/// </para>
/// </remarks>
public interface IPawnIoExecutor
{
    /// <summary>模块 blob 是否已通过大小/哈希校验并缓存。</summary>
    bool IsModuleLoaded { get; }

    /// <summary>模块加载结论（固定词表，例如 <c>ok</c> / <c>sha256-mismatch:...</c>）。</summary>
    string ModuleDetail { get; }

    /// <summary>读取 <c>pawnio_version</c>；失败返回 <c>false</c>（G1 证据要求记录该值）。</summary>
    bool TryGetVersion(out uint version, out string detail);

    /// <summary>
    /// 执行模块函数。实现必须在返回前关闭句柄，关闭失败只记日志。
    /// </summary>
    /// <param name="functionName">模块导出名（例如 <c>ioctl_read_pm_table</c>）。</param>
    /// <param name="input">输入 64 位单元。</param>
    /// <param name="outputCount">期望输出单元数。</param>
    PawnIoExecution Execute(string functionName, ulong[] input, int outputCount);
}

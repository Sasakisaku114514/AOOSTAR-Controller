using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Devices;

/// <summary>
/// 设备不可用路径上的异常，携带 IPC 错误码（SDS §3.1）。
/// 调用方按 <see cref="Code"/> 判定，不要去匹配消息文本。
/// </summary>
public class DeviceAccessException : Exception
{
    /// <summary>按错误码与消息创建。</summary>
    public DeviceAccessException(ErrorCode code, string message)
        : base(message) => Code = code;

    /// <summary>按错误码、消息与内部异常创建。</summary>
    public DeviceAccessException(ErrorCode code, string message, Exception innerException)
        : base(message, innerException) => Code = code;

    /// <summary>错误码（IPC 契约值，见 <see cref="Domain.ErrorCode"/>）。</summary>
    public ErrorCode Code { get; }
}

/// <summary>
/// 排队中的 op 被 <see cref="DeviceOpPriority.Fallback"/> 抢占，<b>未执行</b>。
/// </summary>
/// <remarks>
/// <para>
/// 为什么必须显式抛而不是静默丢弃：调用方的写命令会 <c>await</c> 这个 Task，
/// 静默丢弃等于让那条写命令永远挂着——这是最坏的一种「卡死」，比明确失败糟糕得多。
/// 调用方拿到本异常即知「设备控制权已被安全回退接管」，按回退语义处理（通常是放弃本次写入）。
/// </para>
/// <para>
/// 错误码取 <see cref="ErrorCode.ControlUnavailable"/>（1003）而不是
/// <see cref="ErrorCode.DeviceBusy"/>：这不是「设备忙一会儿再来」，而是
/// 「控制通道此刻不属于你」，重试没有意义。
/// </para>
/// </remarks>
public sealed class DeviceAccessPreemptedException : DeviceAccessException
{
    /// <summary>按被抢占者自身的优先级创建。</summary>
    public DeviceAccessPreemptedException(DeviceOpPriority preemptedPriority)
        : base(
            ErrorCode.ControlUnavailable,
            $"设备控制权已被安全回退接管，优先级 {preemptedPriority} 的 op 未执行。")
        => PreemptedPriority = preemptedPriority;

    /// <summary>被抢占 op 原本的优先级。</summary>
    public DeviceOpPriority PreemptedPriority { get; }
}

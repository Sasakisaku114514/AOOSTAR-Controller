namespace AOOSTAR.Adapters.Lhm;

/// <summary>
/// 找不到承载 <c>IControl</c> 的硬件对象（风扇控制寄存器不可访问）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独定义、而不是复用 <see cref="AOOSTAR.Infrastructure.Devices.DeviceAccessException"/></b>：
/// 后者的语义是「设备门这一层拿不到设备」（超时 / 被回退抢占），上层按
/// <see cref="AOOSTAR.Domain.ErrorCode.DeviceBusy"/> 处理，稍后重试有意义；本异常的含义是
/// 「这台机器、这个驱动版本上根本没有可写风扇通道」，对应
/// <see cref="AOOSTAR.Domain.ErrorCode.ControlUnavailable"/>，重试没有意义。
/// 两者混在同一棵继承树上，收敛顺序就变成隐式契约——写错一行 <c>catch</c> 就会把
/// 「没有通道」报成「设备忙」，让诊断方向跑偏（SDS §3.1 错误码语义）。
/// </para>
/// <para>
/// <b>不受检也不吞</b>：它由 <see cref="ILhmDeviceSession.RunOnControlHardwareAsync{T}"/> 抛出，
/// 由 SuperIO 桥接层/适配器映射成错误码。消息里必须写清原因（设备未打开 / 没有 Control 传感器），
/// 因为这条路径上唯一能进日志的就是它。
/// </para>
/// </remarks>
public sealed class ControlHardwareUnavailableException : Exception
{
    /// <summary>按原因描述创建。</summary>
    public ControlHardwareUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>按原因描述与底层异常创建。</summary>
    public ControlHardwareUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

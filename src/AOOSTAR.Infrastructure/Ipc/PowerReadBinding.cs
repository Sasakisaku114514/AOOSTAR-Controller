using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Infrastructure.Ipc;

/// <summary>
/// 分派器读功耗所需的三个只读依赖（SDS v1.2.9 #108）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独打成一个只读绑定，而不是复用 <see cref="AOOSTAR.Application.Power.IPowerApplyGate"/></b>：
/// 写入口是四道门（锁 / AC / 基线 / 区间）的封装，读若也经它，就会为了看一眼读数去抢厂商锁、
/// 校验 AC、读基线——既慢（每次 ~61 s 量级的门禁链）又会与真正的写互相干扰。
/// 读只需要 <see cref="IPowerLimitProvider.ReadAsync"/>；<b>不经</b>写锁是刻意的（计划 §2）。
/// </para>
/// <para>
/// <see cref="IsSealed"/> 用委托而不是布尔：封印是<b>进程内会变化</b>的状态（写超时后立刻封印），
/// 在分派器构造时取一次快照会让 UI 在封印发生后仍然显示"可写"。委托由装配点接到
/// <c>SmuPowerLimitProvider.IsSealed</c> 这类实时属性上。
/// </para>
/// <para>
/// <see cref="ChannelKind"/> 是"读数来自哪条通道"的诊断标识，与 <c>ProbeAsync</c> 的可写结论无关：
/// G5 判 No-Go 之后通道依旧可读，只是不能写（#102 / #108）。
/// </para>
/// </remarks>
public sealed class PowerReadBinding
{
    /// <summary>建立只读绑定。</summary>
    /// <param name="provider">功耗通道（<b>只</b>调用其 <see cref="IPowerLimitProvider.ReadAsync"/>）。</param>
    /// <param name="isSealed">实时查询"本轮写是否已封印"（P-5）。</param>
    /// <param name="channelKind">读通道标识（非空，进 DTO 供诊断）。</param>
    /// <param name="autoApplyOnBoot">
    /// 实时读取"开机自动恢复档位"偏好（§8.6；M10-3 D0）：<c>null</c> 返回值 = 无偏好记录。
    /// <b>不接线（缺省）时 DTO 恒为 <c>null</c></b>——那表示"这条装配不知道偏好"，
    /// UI 据此显示"未知"，而不是把缺失渲染成"已关闭"。
    /// </param>
    /// <exception cref="ArgumentNullException">任一必填依赖为 null。</exception>
    /// <exception cref="ArgumentException"><paramref name="channelKind"/> 为空。</exception>
    public PowerReadBinding(
        IPowerLimitProvider provider,
        Func<bool> isSealed,
        string channelKind,
        Func<bool?>? autoApplyOnBoot = null)
    {
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
        IsSealed = isSealed ?? throw new ArgumentNullException(nameof(isSealed));

        if (string.IsNullOrWhiteSpace(channelKind))
        {
            throw new ArgumentException("读通道标识不得为空（DTO 的 channelKind 是必填字段）。", nameof(channelKind));
        }

        ChannelKind = channelKind;
        AutoApplyOnBoot = autoApplyOnBoot;
    }

    /// <summary>功耗通道。</summary>
    public IPowerLimitProvider Provider { get; }

    /// <summary>实时封印查询。</summary>
    public Func<bool> IsSealed { get; }

    /// <summary>读通道标识。</summary>
    public string ChannelKind { get; }

    /// <summary>开机自动恢复偏好的实时读取；未接线时为 <c>null</c>（DTO 的对应字段恒 null = 未知）。</summary>
    public Func<bool?>? AutoApplyOnBoot { get; }
}

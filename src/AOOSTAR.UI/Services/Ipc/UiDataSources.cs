using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 界面用到的全部服务端数据源（组合根产出的<b>唯一</b>一组）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么打包成一个类型</b>：数据源必须来自<b>同一条</b>连接——租约凭证绑在连接上，
/// 换个连接就写不了风扇。把它们分开注入，调用点很容易从两个不同来源各拿一个，
/// 而那种错只在"用户点接管"那一刻暴露。
/// </para>
/// <para>
/// <b>为什么不连线时保留 <see cref="NotConnected"/></b>：单测与无服务环境需要一个
/// 不碰管道、且<b>明确声明</b>"本版本没有客户端"的实现。用它时页面显示"数据未接入"，
/// 与"服务没起来"（<see cref="UiReadStatus.Unavailable"/>）是两句不同的实话。
/// </para>
/// </remarks>
public sealed class UiDataSources
{
    /// <summary>构造。</summary>
    /// <param name="sensors"><c>sense.read</c> 数据源。</param>
    /// <param name="capabilities"><c>cap.get</c> 数据源。</param>
    /// <param name="controlState"><c>state.get</c> 数据源。</param>
    /// <param name="fan">风扇控制数据源。</param>
    /// <param name="steadyPower">稳态功耗数据源（<c>power.read</c> 的稳态字段，U9 独立 5 s 节拍）。</param>
    /// <param name="powerRead">功耗页只读快照数据源（<c>power.read</c> 全量，1 s 节拍）。</param>
    /// <param name="power">功耗控制数据源（<c>power.preset</c>，M10-3）。</param>
    /// <param name="smartDetail">
    /// 详情卡的完整 SMART 数据源（<c>smart.detail</c>）；<c>null</c> = 本版本未接入
    /// （与其余"未接入"同形：详情卡只显示描述符层的字段，不显示扩展读取的失败）。
    /// </param>
    public UiDataSources(
        ISensorSnapshotSource sensors,
        ICapabilitySource capabilities,
        IControlStateSource controlState,
        IFanControlSource fan,
        ISteadyPowerSource steadyPower,
        IPowerReadSource powerRead,
        IPowerControlSource power,
        ISmartDetailClient? smartDetail = null)
    {
        Sensors = sensors ?? throw new ArgumentNullException(nameof(sensors));
        Capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        ControlState = controlState ?? throw new ArgumentNullException(nameof(controlState));
        Fan = fan ?? throw new ArgumentNullException(nameof(fan));
        SteadyPower = steadyPower ?? throw new ArgumentNullException(nameof(steadyPower));
        PowerRead = powerRead ?? throw new ArgumentNullException(nameof(powerRead));
        Power = power ?? throw new ArgumentNullException(nameof(power));
        SmartDetail = smartDetail ?? NotConnectedSmartDetailClient.Instance;
    }

    /// <summary>传感器快照。</summary>
    public ISensorSnapshotSource Sensors { get; }

    /// <summary>能力清单。</summary>
    public ICapabilitySource Capabilities { get; }

    /// <summary>控制状态。</summary>
    public IControlStateSource ControlState { get; }

    /// <summary>风扇控制。</summary>
    public IFanControlSource Fan { get; }

    /// <summary>稳态整包功耗（SMU 直读，独立节拍）。</summary>
    public ISteadyPowerSource SteadyPower { get; }

    /// <summary>功耗页只读快照（三元组 + 封印位 + 自动恢复偏好）。</summary>
    public IPowerReadSource PowerRead { get; }

    /// <summary>功耗控制（三档下发 / 自动恢复偏好，与风扇共用同一租约）。</summary>
    public IPowerControlSource Power { get; }

    /// <summary>详情卡的完整 SMART 数据源（<c>smart.detail</c>）。</summary>
    public ISmartDetailClient SmartDetail { get; }

    /// <summary>"本版本未接入"组合（各项都是恒定 <see cref="UiReadStatus.NotConnected"/>）。</summary>
    public static UiDataSources NotConnected { get; } = new(
        NotConnectedSensorSnapshotSource.Instance,
        NotConnectedCapabilitySource.Instance,
        NotConnectedControlStateSource.Instance,
        NotConnectedFanControlSource.Instance,
        NotConnectedSteadyPowerSource.Instance,
        NotConnectedPowerReadSource.Instance,
        NotConnectedPowerControlSource.Instance,
        NotConnectedSmartDetailClient.Instance);

    /// <summary>从一条 IPC 通道组装全部数据源。</summary>
    /// <param name="channel">已连/待连的通道（重连由通道自己负责，数据源不感知）。</param>
    /// <remarks>
    /// 风扇控制源与功耗控制源<b>共享同一个 <see cref="ControlLease"/></b>（M10-3 计划审核 P1）：
    /// 控制权属于这条连接，不属于某个页面——两个页面必须看到同一份租约状态，
    /// 各自 new 一份租约等于把"另一页正在控制"变成不可见事实。
    /// </remarks>
    public static UiDataSources FromChannel(IAgentChannel channel, IAgentChannel? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(channel);

        // localizer 不再传：A2 之后租约/控制源只存事实，渲染在视图模型（构造期装载
        // LocalizerHost 会在无宿主线程上抛 pack URI 异常——探针/用例里实测过）。
        var lease = new ControlLease(channel);

        return new UiDataSources(
            new AgentSensorSnapshotSource(channel, telemetry),
            new AgentCapabilitySource(channel),
            new AgentControlStateSource(channel),
            new AgentFanControlSource(channel, lease: lease, localizer: LocalizerHost.Current),
            new AgentSteadyPowerSource(channel),
            new AgentPowerReadSource(channel),
            new AgentPowerControlSource(channel, lease),
            // Slow storage firmware must not monopolize the write/lease connection.
            new AgentSmartDetailClient(telemetry ?? channel));
    }
}

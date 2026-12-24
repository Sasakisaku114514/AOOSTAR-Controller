namespace AOOSTAR.Domain.Ports;

/// <summary>
/// 传感器源的健康度（SDS §4.1）。它描述的是<b>数据源</b>的可用性，
/// 不是单个传感器的读数质量——后者由 <see cref="SensorReading.State"/> 表达。
/// </summary>
public enum ProviderHealth
{
    /// <summary>尚未初始化（或已释放）。读路径不得在此时被调用。</summary>
    Unknown = 0,

    /// <summary>全部传感器都可读。</summary>
    Healthy = 1,

    /// <summary>可读，但有部分传感器持续取不到值（丢一个传感器不该让整源判死）。</summary>
    Degraded = 2,

    /// <summary>驱动/设备不可用：读路径只能返回空值，宿主应据此转只读降级（SDS §6.1）。</summary>
    Unavailable = 3,
}

/// <summary>健康度的语义扩展。放在领域层是为了让宿主与各适配器对「可用」只有一个定义。</summary>
public static class ProviderHealthExtensions
{
    /// <summary>
    /// 是否处于「能给出数据」的状态。<see cref="ProviderHealth.Healthy"/> 与
    /// <see cref="ProviderHealth.Degraded"/> 都算可用——把 Degraded 判死会让单传感器缺失
    /// 直接把整机读数面板打成只读。
    /// </summary>
    public static bool IsUsable(this ProviderHealth health) =>
        health is ProviderHealth.Healthy or ProviderHealth.Degraded;
}

/// <summary>
/// 传感器源端口（SDS §4.1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>错误传播约定（本端口的核心契约）</b>：运行期失败<b>不抛异常</b>，一律折叠成
/// <see cref="SensorReading.Error"/> + <see cref="SensorReading.State"/> 返回。
/// 采样循环每秒调用一次，抛异常等于把「一个传感器没插」升级成「采样线程挂掉」，
/// 而 SDS §10 要求采样单次异常只记录并继续。
/// </para>
/// <para>
/// 只有<b>配置期错误</b>才抛：构造参数非法、<see cref="InitializeAsync"/> 时发现必需依赖缺失
/// （例如缺少驱动路径配置）。设备/驱动「此刻」不可用不是配置期错误——实现应正常返回并把
/// <see cref="Health"/> 置 <see cref="ProviderHealth.Unavailable"/>，读路径用
/// <see cref="ErrorCode.DriverUnavailable"/> 表达。
/// </para>
/// <para>
/// 例外只有两个，且任何实现都必须照做：<see cref="CancellationToken"/> 取消 →
/// <see cref="OperationCanceledException"/>；释放后再调用 → <see cref="ObjectDisposedException"/>
/// （不得是 <see cref="NullReferenceException"/> 之类的原生失败，设备访问门要能区分
/// 「对象已释放」与「硬件炸了」）。
/// </para>
/// </remarks>
public interface ISensorProvider : IAsyncDisposable
{
    /// <summary>
    /// 稳定短名，用于日志与审计（<c>mock</c> / <c>lhm</c>）。不得含用户、机器或路径信息（SDS §8 脱敏）。
    /// </summary>
    string ProviderName { get; }

    /// <summary>当前健康度。读属性不得抛异常、不得做 IO。</summary>
    ProviderHealth Health { get; }

    /// <summary>
    /// 建立句柄并做一次能力探测。
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>成功后 <see cref="Health"/> 必须是可用态（<see cref="ProviderHealth.Healthy"/> 或
    /// <see cref="ProviderHealth.Degraded"/>）——否则「初始化成功」这个词就没有意义。</item>
    /// <item>可重复调用：已初始化时等价于 <see cref="ReinitializeAsync"/>。</item>
    /// <item>失败语义见类型注释：配置期错误抛，运行期不可用不抛。</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    Task InitializeAsync(CancellationToken ct);

    /// <summary>
    /// 读取一帧全部读数。
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>返回的 <b>ID 集合必须稳定</b>：读数好坏、驱动是否丢失都不改变集合，只改变每条的
    /// <c>State</c>/<c>Value</c>。UI 的卡片集合由能力清单决定，若 ID 集合随读数抖动，
    /// 卡片会闪烁——这条是 UI 侧硬需求。</item>
    /// <item>集合非空：能力清单里登记的每个传感器都应有且仅有一条读数。</item>
    /// <item><c>Value == null</c> 表示无值；<b>任何路径都不得用 0 兜底</b>（SDS §3.3 规则 4 / §3.5）。
    /// <c>State == Supported</c> ⇔ <c>Value != null</c>。</item>
    /// <item><c>NaN</c>/<c>Infinity</c> 必须在适配器边界收敛为 <c>null</c>：NaN 一旦流到曲线计算，
    /// <c>Math.Clamp(NaN)</c> 会原样返回 NaN 并直达硬件（SDS §3.3 规则 4）。</item>
    /// <item>不得返回 <see cref="CapabilityState.PendingGate"/>：那是能力层状态，泄漏到读数是调用方缺陷
    /// （SDS §1.4）。</item>
    /// </list>
    /// </remarks>
    /// <exception cref="OperationCanceledException">取消。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    Task<IReadOnlyList<SensorReading>> ReadAsync(CancellationToken ct);

    /// <summary>
    /// 唤醒 / 驱动恢复后重建句柄（SDS §6.4）。语义与 <see cref="InitializeAsync"/> 一致，但可以
    /// 假设内部状态已脏（句柄可能失效），必须整体重建而不是增量修补。
    /// <para>成功返回后 <see cref="ReadAsync"/> 必须立刻可读——调用方不会在唤醒路径再等一轮采样。</para>
    /// </summary>
    /// <exception cref="OperationCanceledException">取消。</exception>
    /// <exception cref="ObjectDisposedException">已释放。</exception>
    Task ReinitializeAsync(CancellationToken ct);
}

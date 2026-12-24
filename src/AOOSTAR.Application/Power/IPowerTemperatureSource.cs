namespace AOOSTAR.Application.Power;

/// <summary>
/// 封装温度的新鲜读数端口（SDS v1.2 §8.8.2 温度闸的唯一取数口）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是 <c>double?</c> 而不是抛异常</b>：温度闸对"读不到"的处理是拒绝上浮
/// （<c>temperature-gate:unavailable</c>），可空返回让"没有读数"成为普通返回值而不是故障路径。
/// </para>
/// <para>
/// <b>为什么 freshness 判定在实现里而不是调用方</b>：retention 层会保留旧帧（M9.1 修复），
/// "最后一次成功读数"与"现在还能读到"是两件事。判据（<c>CriticalTemperatureMonitor.IsCurrentlyValid</c>
/// + 帧时间戳）依赖采样链路的内部状态，只有实现知道；把新鲜帧的语义收进端口名里
/// （<c>TryReadFreshPackageC</c>），调用方拿到非空即可信，拿到 <c>null</c> 一律按"读不到"fail-closed。
/// </para>
/// </remarks>
public interface IPowerTemperatureSource
{
    /// <summary>当前 CPU 封装温度（℃）；读不到、帧陈旧或关键温度链路失效返回 <c>null</c>。</summary>
    double? TryReadFreshPackageC();
}

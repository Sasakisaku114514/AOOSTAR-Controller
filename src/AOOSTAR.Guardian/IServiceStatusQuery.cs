using System.ServiceProcess;

namespace AOOSTAR.Guardian;

/// <summary>
/// 服务当前状态的窄查询（N8 采用启动的判据，以及 Start 失败后的竞态复核）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独成一个端口</b>：<see cref="System.ServiceProcess.ServiceController"/> 构造即绑 SCM，
/// 无法在单测里伪造；而"开机后服务从未存活、且此刻是 Stopped"这条分支恰恰只能在
/// "刚开机"这个时刻走到，不能靠时序赌。端口让 adopt 条件变成可注入的事实。
/// </para>
/// <para>
/// <b>与 <see cref="IServiceStartAttempt"/> 分开</b>：查状态与下启动命令是两件事，权限要求也不同
/// （前者普通用户可查，后者需要服务控制权）。合成一个接口会让假件必须同时回答它不关心的问题。
/// </para>
/// </remarks>
public interface IServiceStatusQuery
{
    /// <summary>
    /// 指定服务当前是否 <c>Stopped</c>。<b>查询失败一律返回 false</b>（宁可不 adopt，也不误拉）。
    /// </summary>
    bool IsStopped(string serviceName);

    /// <summary>
    /// 查询服务的当前状态；查询失败返回 <c>null</c>。用于复核检查与 Start 之间的竞态，
    /// 不能把查询失败折叠成 Running/StartPending。
    /// </summary>
    ServiceControllerStatus? GetStatus(string serviceName) =>
        IsStopped(serviceName) ? ServiceControllerStatus.Stopped : null;
}

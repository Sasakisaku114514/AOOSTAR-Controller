using System.ServiceProcess;

namespace AOOSTAR.Guardian;

/// <summary>
/// <see cref="IServiceStatusQuery"/> 的生产实现：<see cref="ServiceController"/> 薄壳（无可测逻辑）。
/// </summary>
public sealed class ServiceControllerStatusQuery : IServiceStatusQuery
{
    /// <inheritdoc />
    /// <remarks>
    /// <b>失败为何返回 false</b>：查询不到状态意味着"不知道它停没停"。此时主动去 Start 会把
    /// "服务正常运行但 SCM 查询超时"变成一次多余的启动请求；而漏 adopt 的代价只是回到
    /// 既有路径（判死后拉起），方向上的代价不对称。
    /// </remarks>
    public bool IsStopped(string serviceName) => GetStatus(serviceName) == ServiceControllerStatus.Stopped;

    /// <inheritdoc />
    public ServiceControllerStatus? GetStatus(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return controller.Status;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：SCM 不可达 / 服务名不存在 / 权限不足都是环境事实，不是 Guardian 的缺陷；
            // 查询失败必须保留"未知"语义，既不能授权 adopt，也不能把失败后的 Start 误判为良性。
            _ = ex;
            return null;
        }
    }
}

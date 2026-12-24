using System.ComponentModel;
using System.ServiceProcess;

namespace AOOSTAR.Guardian;

/// <summary>拉起尝试的结果（M5 计划 §2.2 交付物 8）。</summary>
/// <param name="Status">
/// <see cref="ServiceStartStatus.Accepted"/> = SCM 已接受启动请求；
/// <see cref="ServiceStartStatus.AlreadyStarted"/> = Start 失败但复核发现已有启动/运行（均为良性）；
/// 其余为失败（调用方落审计）。
/// </param>
/// <param name="Detail">人读细节（失败原因 / SCM 错误码）。</param>
public sealed record ServiceStartResult(ServiceStartStatus Status, string Detail);

/// <summary>拉起尝试的结果分类。</summary>
public enum ServiceStartStatus
{
    /// <summary>SCM 已接受启动请求（不等待服务就绪——就绪由 Guardian 后续的心跳判定接手）。</summary>
    Accepted = 0,

    /// <summary>Start 失败后复核发现服务已经 Running 或 StartPending；不重复干预已有启动。</summary>
    AlreadyStarted = 3,

    /// <summary>服务未安装（SCM 里查无此名）。</summary>
    ServiceNotInstalled = 1,

    /// <summary>SCM 拒绝（权限不足 / 服务正在停止等）。</summary>
    Rejected = 2,
}

/// <summary>
/// SCM 启动尝试的接缝：<see cref="System.ServiceProcess.ServiceController"/> 无法 mock
/// （构造即绑 SCM），拉起逻辑的成败分支靠它注入假件钉死；生产实现见 <see cref="ServiceControllerStartAttempt"/>。
/// </summary>
public interface IServiceStartAttempt
{
    /// <summary>尝试启动指定服务。实现不得抛异常（全部失败折成结果）。</summary>
    ServiceStartResult TryStart(string serviceName);
}

/// <summary>
/// 服务拉起器（M5 计划 §2.2 交付物 8）：把服务名交给 SCM 启动，失败原因交审计。
/// </summary>
/// <remarks>
/// <para>
/// <b>Accepted 与 AlreadyStarted 都只表达「已有启动被接受或正在进行」</b>，不表达「服务已就绪」：
/// 服务从 START_PENDING 到 RUNNING 要走完 settings/验签/全开 Open（实测 ~10 s）全流程，
/// Guardian 若在这里同步等 RUNNING，等待预算要么虚设（超时误报失败），要么大到拖垮回退链。
/// 就绪与否由 Guardian 自己的心跳判定在之后的 tick 里回答——这正是启动宽限期
/// （<see cref="GuardianPolicy.StartupGrace"/>）存在的理由。
/// </para>
/// </remarks>
public sealed class ServiceRestarter
{
    private readonly IServiceStartAttempt _attempt;
    private readonly IServiceStatusQuery? _status;

    /// <param name="attempt">启动尝试接缝。</param>
    /// <param name="status">
    /// 失败后复核服务状态的端口；生产装配必须与 adopt 使用同一实例。
    /// 省略时不做复核，仅供不关心 SCM 状态的隔离测试使用。
    /// </param>
    public ServiceRestarter(IServiceStartAttempt attempt, IServiceStatusQuery? status = null)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        _attempt = attempt;
        _status = status;
    }

    /// <summary>对指定服务发起一次启动。永不负异常。</summary>
    public ServiceStartResult TryStart(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        ServiceStartResult result;
        try
        {
            result = _attempt.TryStart(serviceName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：接缝实现自身的意外异常不得穿透到 tick 循环（穿透 = Guardian 挂掉，
            // 服务就没人拉了）。与 SCM 拒绝一样，先复核再决定是否真的算失败。
            result = new ServiceStartResult(ServiceStartStatus.Rejected, "启动尝试异常：" + ex.GetType().Name + ":" + ex.Message);
        }

        if (result.Status is ServiceStartStatus.Accepted or ServiceStartStatus.AlreadyStarted
            or ServiceStartStatus.ServiceNotInstalled)
        {
            return result;
        }

        if (_status is null)
        {
            return result;
        }

        // adopt 的 IsStopped 与 Start 之间、或 SCM 拒绝的瞬间，别的启动者可能已经赢下竞态。
        // 此时 Running/StartPending 是良性事实；查询失败仍保持未知，绝不能折成"已在启动"。
        ServiceControllerStatus? current = null;
        try
        {
            current = _status.GetStatus(serviceName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ = ex;
        }

        return current is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending
            ? new ServiceStartResult(
                ServiceStartStatus.AlreadyStarted,
                "复核发现已有启动或服务正在运行（" + current + "）：" + result.Detail)
            : result;
    }
}

/// <summary>
/// <see cref="IServiceStartAttempt"/> 的生产实现：<see cref="ServiceController"/> 薄壳（无可测逻辑）。
/// </summary>
public sealed class ServiceControllerStartAttempt : IServiceStartAttempt
{
    /// <inheritdoc />
    /// <remarks>
    /// 失败分类的依据：<see cref="ServiceController.Start"/> 对「查无此服务」抛
    /// <see cref="InvalidOperationException"/>（内层 <see cref="Win32Exception"/>，
    /// 错误码 1060 = ERROR_SERVICE_DOES_NOT_EXIST）——按未安装归类，运维一眼看出该装服务而不是查权限；
    /// 其余全部按 SCM 拒绝归类。
    /// </remarks>
    public ServiceStartResult TryStart(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            controller.Start();
            return new ServiceStartResult(
                ServiceStartStatus.Accepted,
                "SCM 已接受启动请求（不等待就绪：就绪由心跳宽限期判定）");
        }
        catch (InvalidOperationException ex) when (IsServiceNotFound(ex))
        {
            return new ServiceStartResult(ServiceStartStatus.ServiceNotInstalled, "服务未安装：" + serviceName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：SCM 拒绝（权限、服务正处在删除中等）与环境侧的任何意外都是事实，
            // 不是 Guardian 的缺陷；折成结果让调用方审计 + 下一轮判定重试，绝不向上抛（抛 = Guardian 挂）。
            int? win32 = ex is Win32Exception w ? w.NativeErrorCode : null;
            return new ServiceStartResult(
                ServiceStartStatus.Rejected,
                "SCM 拒绝启动：" + ex.GetType().Name + (win32 is { } code ? "（Win32=" + code + "）" : string.Empty) + ":" + ex.Message);
        }
    }

    private static bool IsServiceNotFound(InvalidOperationException ex) =>
        ex.InnerException is Win32Exception inner && inner.NativeErrorCode == 1060;
}

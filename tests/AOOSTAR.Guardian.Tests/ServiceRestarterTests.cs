using System.ServiceProcess;
using AOOSTAR.Domain;
using AOOSTAR.Guardian;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// 服务拉起器（M5 计划 §2.2 交付物 8）：经 <see cref="IServiceStartAttempt"/> 假件钉死三态与异常收敛
/// （ServiceController 本身绑 SCM 无法 mock，薄壳不测）。
/// </summary>
public sealed class ServiceRestarterTests
{
    [Fact]
    public void SCM接受启动返回Accepted()
    {
        var attempt = new FakeStartAttempt
        {
            Result = new ServiceStartResult(ServiceStartStatus.Accepted, "SCM 已接受启动请求"),
        };
        var restarter = new ServiceRestarter(attempt);

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.Accepted, result.Status);
        Assert.Equal(1, attempt.AttemptCount);
    }

    [Fact]
    public void 服务未安装返回ServiceNotInstalled()
    {
        var restarter = new ServiceRestarter(new FakeStartAttempt
        {
            Result = new ServiceStartResult(ServiceStartStatus.ServiceNotInstalled, "服务未安装：AOOSTARControllerAgentService"),
        });

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.ServiceNotInstalled, result.Status);
    }

    [Fact]
    public void SCM拒绝启动返回Rejected()
    {
        var restarter = new ServiceRestarter(new FakeStartAttempt
        {
            Result = new ServiceStartResult(ServiceStartStatus.Rejected, "SCM 拒绝启动（Win32=1053）"),
        });

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.Rejected, result.Status);
    }

    [Theory]
    [InlineData(ServiceControllerStatus.Running)]
    [InlineData(ServiceControllerStatus.StartPending)]
    public void Start被拒后复核已有启动返回AlreadyStarted(ServiceControllerStatus status)
    {
        var statusQuery = new FakeStatusQuery { Status = status };
        var attempt = new FakeStartAttempt
        {
            Result = new ServiceStartResult(ServiceStartStatus.Rejected, "Win32=1056"),
        };
        var restarter = new ServiceRestarter(attempt, statusQuery);

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.AlreadyStarted, result.Status);
        Assert.Contains(status.ToString(), result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, statusQuery.QueryCount);
    }

    [Fact]
    public void Start异常后复核已有运行返回AlreadyStarted()
    {
        var restarter = new ServiceRestarter(
            new FakeStartAttempt { Thrown = new InvalidOperationException("race") },
            new FakeStatusQuery { Status = ServiceControllerStatus.Running });

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.AlreadyStarted, result.Status);
        Assert.Contains("race", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Start被拒后状态未知仍返回Rejected()
    {
        var restarter = new ServiceRestarter(
            new FakeStartAttempt { Result = new ServiceStartResult(ServiceStartStatus.Rejected, "denied") },
            new FakeStatusQuery());

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.Rejected, result.Status);
        Assert.Equal("denied", result.Detail);
    }

    [Fact]
    public void Start被拒后复核仍Stopped不伪装成已有启动()
    {
        var restarter = new ServiceRestarter(
            new FakeStartAttempt { Result = new ServiceStartResult(ServiceStartStatus.Rejected, "denied") },
            new FakeStatusQuery { Stopped = true });

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.Rejected, result.Status);
    }

    [Fact]
    public void 启动尝试异常折成Rejected而不抛()
    {
        // 接缝实现自身的意外异常不得穿透到 tick 循环（穿透 = Guardian 挂掉，服务就没人拉了）。
        var restarter = new ServiceRestarter(new FakeStartAttempt
        {
            Thrown = new InvalidOperationException("接缝内部意外"),
        });

        var result = restarter.TryStart("AOOSTARControllerAgentService");

        Assert.Equal(ServiceStartStatus.Rejected, result.Status);
        Assert.Contains("接缝内部意外", result.Detail, StringComparison.Ordinal);
    }
}

/// <summary>
/// Guardian 审计链门面：guardian 链独立于 svc 链（链是文件级的），失败不抛。
/// </summary>
public sealed class GuardianAuditSinkTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void 追加的记录落在guardian链且actor为guardian()
    {
        var sink = GuardianTestSupport.CreateAuditSink(_directory);

        var appended = sink.TryAppend(
            GuardianTestSupport.BaseTime,
            "guardian-start",
            "测试",
            ErrorCode.Ok);

        Assert.True(appended);
        var lines = _directory.ReadGuardianLogLines();
        var line = Assert.Single(lines);
        Assert.Contains("\"actor\":\"guardian\"", line, StringComparison.Ordinal);
        Assert.Contains("\"op\":\"guardian-start\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public void 链文件名是guardian前缀()
    {
        // 与 svc-*.log 同目录不同文件 = 独立 prevHash 链（SDS §7 规则 1）。
        var sink = GuardianTestSupport.CreateAuditSink(_directory);
        _ = sink.TryAppend(GuardianTestSupport.BaseTime, "guardian-start", "测试", ErrorCode.Ok);

        var files = Directory.GetFiles(_directory.Path, "*.log");

        var file = Assert.Single(files);
        Assert.Contains("guardian-", Path.GetFileName(file), StringComparison.Ordinal);
    }
}

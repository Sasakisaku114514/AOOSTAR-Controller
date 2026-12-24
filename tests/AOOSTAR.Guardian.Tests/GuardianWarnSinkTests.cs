using System.Globalization;
using System.IO;
using AOOSTAR.Guardian;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Heartbeat;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Guardian.Tests;

/// <summary>
/// Guardian 的诊断通道（N32）：<c>Build(warnSink)</c> 要么整条交给注入方，要么双写 stderr 与日志文件。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这条要端到端</b>：注入参数如果只是"接进来又没用上"，编译不报、审查看不出来，
/// 表现是"回退失败在服务模式下依然没有任何痕迹"。所以这里既钉"注入的通道真的收到循环级异常"，
/// 也钉"注入时不再往真实 ProgramData 里写"。
/// </para>
/// <para>
/// <b>为什么不直接调 <c>Build()</c></b>：它会创建 <c>Global\</c> 互斥体、在
/// <c>%ProgramData%\AOOSTARController</c> 下建审计目录并写 HKLM 审计头——单测不该碰这些。
/// <c>Build()</c> 对诊断通道只有一句 <c>CreateWarnSink(warnSink, …, GuardianWarnLog.For(paths))</c>，
/// 所以这里直接钉这个唯一判定点：注入走注入方、不注入则写 <c>&lt;DataRoot&gt;\logs\guardian.log</c>。
/// </para>
/// </remarks>
public sealed class GuardianWarnSinkTests
{
    [Fact]
    public async Task 注入的诊断通道收到循环级tick故障()
    {
        using var directory = new TempDirectory();
        var time = new FakeTimeProvider(GuardianTestSupport.BaseTime);
        var warnings = new List<string>();
        var logPath = Path.Combine(directory.Path, "logs", "guardian.log");

        var warn = GuardianProcess.CreateWarnSink(
            warnings.Add, time, TextWriter.Null, new GuardianWarnLog(logPath));

        // 首拍抛异常：走 GuardianRuntime 的循环级 catch（那里调 Warn 报 tick-fault）。
        var reads = 0;
        Func<HeartbeatSnapshot?> read = () =>
        {
            reads++;
            if (reads == 1)
            {
                throw new IOException("首拍假故障（注入）");
            }

            return null;
        };

        using var deviceLock = new DeviceAccessMutex("AOOSTARTest.WarnSink." + Guid.NewGuid().ToString("N"));
        var runtime = new GuardianRuntime(new GuardianRuntimeParts
        {
            Time = time,
            Probe = new LivenessProbe(read, serviceAlivePresent: static () => true),
            Machine = new GuardianStateMachine(),
            Fallback = new FallbackExecutor(deviceLock, new FakeCapabilityGate(), static () => new FakeDeviceStack()),
            Restarter = new ServiceRestarter(new FakeStartAttempt()),
            Audit = GuardianTestSupport.CreateAuditSink(directory),
            Status = new FakeStatusQuery { Stopped = false },
            TargetServiceName = "AOOSTARControllerAgentService",
            Warn = warn,
        });

        await runtime.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (runtime.TickCount < 3 && DateTime.UtcNow < deadline)
            {
                time.Advance(runtime.TickPeriod);
                await Task.Delay(10);
            }

            Assert.Contains(warnings, static line => line.StartsWith("tick-fault:", StringComparison.Ordinal));
        }
        finally
        {
            await runtime.StopAsync();
        }

        // 注入即接管：不再往默认落盘位置写东西（否则用例会污染真实 ProgramData 或被权限挡住）。
        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public void 注入的诊断委托原样返回_不被包装()
    {
        var sink = new List<string>();
        Action<string> injected = sink.Add;

        var warn = GuardianProcess.CreateWarnSink(
            injected, TimeProvider.System, TextWriter.Null, new GuardianWarnLog(Path.Combine(Path.GetTempPath(), "aoostar-warn-unused.log")));

        Assert.Same(injected, warn);
    }

    [Fact]
    public void 不注入诊断通道时默认落盘到数据根下的日志目录()
    {
        using var directory = new TempDirectory();

        // 路径注入走 HostPaths（Build() 里就是 HostPaths.Default + 这个派生关系）。
        var paths = new HostPaths(directory.Path, directory.Path);
        var time = new FakeTimeProvider(GuardianTestSupport.BaseTime);
        var console = new StringWriter();

        // warnSink = null 就是生产装配线：Build() 里只有这一句，落盘路径由 GuardianWarnLog.For 派生。
        var warn = GuardianProcess.CreateWarnSink(null, time, console, GuardianWarnLog.For(paths));
        warn("回退失败：假故障");

        var logPath = Path.Combine(directory.Path, "logs", "guardian.log");
        Assert.True(File.Exists(logPath), "默认通道必须落盘到 <DataRoot>\\logs\\guardian.log，实际不存在：" + logPath);

        var content = File.ReadAllText(logPath);
        Assert.Contains("回退失败：假故障", content, StringComparison.Ordinal);
        Assert.Contains("回退失败：假故障", console.ToString(), StringComparison.Ordinal);

        // 时间戳必须是 ISO 8601 往返格式（与审计链 ts 同口径）：只有 HH:mm:ss.fff 时，
        // "这是哪一天的告警"在跨天的日志里无法回答。
        Assert.Contains(
            GuardianTestSupport.BaseTime.ToString("o", CultureInfo.InvariantCulture),
            content,
            StringComparison.Ordinal);
    }

    [Fact]
    public void 默认通道落盘并按一兆三份滚动()
    {
        using var directory = new TempDirectory();
        var logPath = Path.Combine(directory.Path, "logs", "guardian.log");
        var log = new GuardianWarnLog(logPath);
        var console = new StringWriter();
        var warn = GuardianProcess.CreateWarnSink(null, TimeProvider.System, console, log);

        // 8 KiB 一行：400 行≈3.2 MB，足以让 1 MB 的窗口滚动两轮。
        string payload = new('x', 8 * 1024);
        for (var i = 0; i < 400; i++)
        {
            warn("第" + i + "条 " + payload);
        }

        var files = Directory.GetFiles(Path.Combine(directory.Path, "logs"), "guardian*.log");
        Assert.Equal(GuardianWarnLog.MaxFiles, files.Length);
        Assert.All(files, file => Assert.True(
            new FileInfo(file).Length <= GuardianWarnLog.MaxBytes,
            "单份日志超过 " + GuardianWarnLog.MaxBytes + " 字节：" + Path.GetFileName(file)));

        // 最新一条在"当前文件"里，且 stderr 同样收到（控制台模式靠它，服务模式被 SCM 丢弃）。
        Assert.Contains("第399条", File.ReadAllText(logPath), StringComparison.Ordinal);
        Assert.Contains("第399条", console.ToString(), StringComparison.Ordinal);

        // 最旧的文件已经被丢弃：第 0 条不该留在任何一份里。
        Assert.DoesNotContain(
            "第0条",
            string.Concat(files.Select(File.ReadAllText)),
            StringComparison.Ordinal);
    }
}

using AOOSTAR.Application.Diagnostics;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests.Diagnostics;

/// <summary>
/// 故障注入设施（M7 SDS §4/§6，fault=stale,rpm0,restorefail,loopfreeze）。
/// <para>
/// 重点是两条纪律：<b>未启用 = 逐字段透传</b>（生产默认路径零开销），以及
/// <b>注入只发生在数据流上</b>（装饰器改写数据，控制逻辑零改动）。
/// </para>
/// </summary>
public sealed class FaultInjectionTests
{
    [Fact]
    public async Task 未启用时传感器帧逐字段透传()
    {
        var at = TestData.At;
        var frame = new[]
        {
            TestData.Temp(60.0, at),
            Rpm(2400.0, at),
            TestData.Temp(55.5, at, new SensorId("gpu.temperature")),
        };

        var inner = new StubSensorProvider { OnRead = _ => frame };
        var wrapped = new FaultInjectingSensorProvider(inner, new FaultInjector(FaultInjectionOptions.None, at));

        var result = await wrapped.ReadAsync(CancellationToken.None);

        // 逐字段相等 + 引用不变：透传不仅不能改字段，连「重建一个等值数组」都不允许——
        // 采样是 1 Hz 永续路径，每秒一次的分配在零开销要求下不可接受。
        Assert.Same(frame, result);
        Assert.Equal(frame[0], result[0]);
        Assert.Equal(frame[1], result[1]);
        Assert.Equal(frame[2], result[2]);

        // 生产接线入口的同一条纪律：未启用时 Wrap 原样返回内层实例，管道上没有这层对象。
        Assert.Same(inner, FaultInjection.WrapSensorProvider(inner, new FaultInjector(FaultInjectionOptions.None, at)));
    }

    [Fact]
    public async Task 未启用时回退执行器透传到内层()
    {
        var inner = new RecordingFallbackExecutor
        {
            Outcome = new FallbackOutcome(Written: true, Verified: true, ReadbackPercent: 42.0, ErrorCode.Ok),
        };
        var wrapped = new FaultInjectingFallbackExecutor(
            inner,
            new FaultInjector(FaultInjectionOptions.None, TestData.At));

        var outcome = await wrapped.SetFirmwareDefaultAsync([TestData.Cpu], CancellationToken.None);

        Assert.Equal(inner.Outcome, outcome);
        Assert.Equal(1, inner.Calls);
        Assert.Same(inner, FaultInjection.WrapFallbackExecutor(
            inner, new FaultInjector(FaultInjectionOptions.None, TestData.At)));
    }

    [Fact]
    public async Task stale注入把全部读数时间戳固定为启用时刻()
    {
        var at = TestData.At;
        var later = at.AddMinutes(10);
        var frame = new[]
        {
            TestData.Temp(60.0, later),
            Rpm(2400.0, later.AddSeconds(1)),
        };
        var wrapped = new FaultInjectingSensorProvider(
            new StubSensorProvider { OnRead = _ => frame },
            new FaultInjector(new FaultInjectionOptions(Stale: true, Rpm0: false, RestoreFail: false, LoopFreeze: false), at));

        var result = await wrapped.ReadAsync(CancellationToken.None);

        // 时间戳全部钉在启用时刻 → CriticalTemperatureMonitor 的 IsStale 判定自然走进失效分支。
        Assert.Equal(at, result[0].Timestamp);
        Assert.Equal(at, result[1].Timestamp);

        // 其余字段逐字段保留：注入器只伪造数据，不代劳下游判定（State 仍由监视器算）。
        Assert.Equal(frame[0] with { Timestamp = at }, result[0]);
        Assert.Equal(frame[1] with { Timestamp = at }, result[1]);
    }

    [Fact]
    public async Task rpm0注入把全部转速读数改写为零且不动其他读数()
    {
        var at = TestData.At;
        var rpm = Rpm(2400.0, at);
        var temp = TestData.Temp(60.0, at);
        var wrapped = new FaultInjectingSensorProvider(
            new StubSensorProvider { OnRead = _ => new[] { rpm, temp } },
            new FaultInjector(new FaultInjectionOptions(Stale: false, Rpm0: true, RestoreFail: false, LoopFreeze: false), at));

        var result = await wrapped.ReadAsync(CancellationToken.None);

        // F-3 停转判据（RPM==0 && duty≥下限）的输入形态：EC 在报、转速为 0。
        Assert.Equal(0.0, result[0].Value);
        Assert.Equal(rpm with { Value = 0.0 }, result[0]);
        Assert.Same(temp, result[1]);
    }

    [Fact]
    public async Task rpm0注入不把空值转速伪造成有值()
    {
        // ISensorProvider 契约：State == Supported ⇔ Value != null。把 null 改成 0
        // 会伪造「有读数」，破坏帧不变量——rpm0 只对真实读到的转速生效。
        var at = TestData.At;
        var missing = new SensorReading(
            new SensorId("fan.rpm.0"),
            SensorKind.FanRpm,
            null,
            "rpm",
            at,
            CapabilityState.UnavailableStale,
            ErrorCode.Stale,
            Hardware: null);
        var wrapped = new FaultInjectingSensorProvider(
            new StubSensorProvider { OnRead = _ => new[] { missing } },
            new FaultInjector(new FaultInjectionOptions(Stale: false, Rpm0: true, RestoreFail: false, LoopFreeze: false), at));

        var result = await wrapped.ReadAsync(CancellationToken.None);

        Assert.Null(Assert.Single(result).Value);
    }

    [Fact]
    public async Task restorefail注入返回未写结果且不触达内层()
    {
        // F-2 恢复失败路径：ControlWorker 以 Written && Verified 判回退成败。
        // 注入直接返回「未写」，内层（真实硬件写）一次都不被调。
        var inner = new RecordingFallbackExecutor();
        var wrapped = new FaultInjectingFallbackExecutor(
            inner,
            new FaultInjector(new FaultInjectionOptions(Stale: false, Rpm0: false, RestoreFail: true, LoopFreeze: false), TestData.At));

        var outcome = await wrapped.SetFirmwareDefaultAsync([TestData.Cpu], CancellationToken.None);

        Assert.False(outcome.Written);
        Assert.False(outcome.Verified);
        Assert.Null(outcome.ReadbackPercent);
        Assert.Equal(ErrorCode.ControlUnavailable, outcome.Error);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public void loopfreeze注入把帧丢弃控制环拿不到新帧()
    {
        var delivered = 0;
        Action<TelemetryFrame> inner = _ => delivered++;
        var frame = new TelemetryFrame(
            Array.Empty<SensorReading>(),
            TestData.At,
            AnyCriticalInvalid: false,
            Array.Empty<SensorId>(),
            DegradedReason: null,
            ConsecutiveFailures: 0);

        var wrapped = new FaultInjectingFrameSink(
            inner,
            new FaultInjector(new FaultInjectionOptions(Stale: false, Rpm0: false, RestoreFail: false, LoopFreeze: true), TestData.At));
        wrapped.OnFrame(frame);

        Assert.Equal(0, delivered);

        // L-1 判死输入的构造方式是「下游什么都收不到」，而不是收到一帧全陈旧数据：
        // provider 抛异常会被泵收敛成陈旧帧继续投递（SDS §10），只有在这里静默丢弃才成立。
        Assert.IsNotType<FaultInjectingFrameSink>(FaultInjection.WrapFrameSink(
            inner, new FaultInjector(FaultInjectionOptions.None, TestData.At)));
    }

    [Fact]
    public void 未启用时帧出口原样透传()
    {
        var delivered = 0;
        Action<TelemetryFrame> inner = _ => delivered++;
        var frame = new TelemetryFrame(
            Array.Empty<SensorReading>(),
            TestData.At,
            AnyCriticalInvalid: false,
            Array.Empty<SensorId>(),
            DegradedReason: null,
            ConsecutiveFailures: 0);

        var wrapped = FaultInjection.WrapFrameSink(
            inner, new FaultInjector(FaultInjectionOptions.None, TestData.At));

        Assert.Same(inner, wrapped);
        wrapped(frame);
        Assert.Equal(1, delivered);
    }

    [Fact]
    public void 启用与停用各产生固定格式审计串()
    {
        // 格式钉死为 fault-inject:on:<固定顺序名单>（与 SDS 的 fault=stale,rpm0,restorefail,loopfreeze 对齐）。
        Assert.Equal("fault-inject", FaultInjectionAudit.Op);
        Assert.Equal("on:stale,rpm0", FaultInjectionAudit.On(
            new FaultInjectionOptions(Stale: true, Rpm0: true, RestoreFail: false, LoopFreeze: false)));
        Assert.Equal("on:stale,rpm0,restorefail,loopfreeze", FaultInjectionAudit.On(
            new FaultInjectionOptions(Stale: true, Rpm0: true, RestoreFail: true, LoopFreeze: true)));
        Assert.Equal("fault-inject:off", FaultInjectionAudit.Op + ":" + FaultInjectionAudit.Off);
    }

    [Fact]
    public void 解析故障名单()
    {
        Assert.Equal(FaultInjectionOptions.None, FaultInjectionOptions.Parse(null));
        Assert.Equal(FaultInjectionOptions.None, FaultInjectionOptions.Parse(""));
        Assert.Equal(
            new FaultInjectionOptions(Stale: true, Rpm0: true, RestoreFail: false, LoopFreeze: false),
            FaultInjectionOptions.Parse(" stale , rpm0 "));

        // 拼错的故障名必须拒绝启动：运维以为它生效了，静默忽略等于掩盖配置错误。
        Assert.Throws<FormatException>(() => FaultInjectionOptions.Parse("stlae"));
    }

    /// <summary>构造一条转速读数（F-3 的注入对象）。</summary>
    private static SensorReading Rpm(double value, DateTimeOffset at) => new(
        new SensorId("fan.rpm.0"),
        SensorKind.FanRpm,
        value,
        "rpm",
        at,
        CapabilityState.Supported,
        ErrorCode.Ok,
        "ITE IT8613E");
}

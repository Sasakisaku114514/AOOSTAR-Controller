namespace AOOSTAR.Domain.Tests;

/// <summary>
/// 读数四态（SDS v3.1 §3.5）：null / NaN 不得回落为 0；超过 StaleTimeout 未刷新 → 陈旧；
/// 输出域只允许四值。
/// </summary>
public sealed class ReadingStateMachineTests
{
    private static readonly TimeSpan StaleTimeout = TimeSpan.FromSeconds(5);
    private static readonly SensorId TemperatureId = new("cpu.temperature.package");

    [Fact]
    public void 从未读取且能力支持_判为陈旧不可用()
    {
        var state = ReadingStateMachine.Evaluate(
            last: null,
            CapabilityState.Supported,
            TestData.At,
            StaleTimeout);

        Assert.Equal(CapabilityState.UnavailableStale, state);
    }

    [Fact]
    public void 从未读取且能力不支持_判为不支持()
    {
        var state = ReadingStateMachine.Evaluate(null, CapabilityState.Unsupported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.Unsupported, state);
    }

    [Fact]
    public void 从未读取且控制通道不可用_判为控制不可用()
    {
        var state = ReadingStateMachine.Evaluate(
            null,
            CapabilityState.ControlUnavailable,
            TestData.At,
            StaleTimeout);

        Assert.Equal(CapabilityState.ControlUnavailable, state);
    }

    /// <summary>
    /// 开发期状态不得泄漏到读数层（§1.4 / §3.5）。正常路径不该传 `PendingGate` 进来
    /// （G0 前不建视觉树）；万一传了，按 `Unsupported` 处理，审计
    /// <c>capability-pending-leaked-to-reading</c> 由调用方写——状态机无 IO，不负责审计。
    /// </summary>
    [Fact]
    public void 待过门能力_输出为不支持而不是待过门()
    {
        var state = ReadingStateMachine.Evaluate(null, CapabilityState.PendingGate, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.Unsupported, state);
    }

    [Fact]
    public void 读数为null且能力支持_判为陈旧不可用而非零()
    {
        var reading = Reading(TemperatureId, null, TestData.At);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.UnavailableStale, state);
        Assert.Null(reading.Value);
    }

    /// <summary>NaN 与 null 同义（§3.3 规则 4）：关键温度 NaN 必须能触发回退链路。</summary>
    [Fact]
    public void 读数为NaN_判为陈旧不可用()
    {
        var reading = Reading(TemperatureId, double.NaN, TestData.At);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.UnavailableStale, state);
        Assert.True(double.IsNaN(reading.Value!.Value));
    }

    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void 读数为无穷_判为陈旧不可用(double value)
    {
        var reading = Reading(TemperatureId, value, TestData.At);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.UnavailableStale, state);
    }

    [Fact]
    public void 新鲜读数_判为支持()
    {
        var reading = Reading(TemperatureId, 55.5, TestData.At);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.Supported, state);
    }

    [Fact]
    public void 恰好达到陈旧阈值_仍判为支持()
    {
        var reading = Reading(TemperatureId, 55.5, TestData.At);
        var now = TestData.At + StaleTimeout;

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, now, StaleTimeout);

        Assert.Equal(CapabilityState.Supported, state);
    }

    [Fact]
    public void 超过陈旧阈值一个tick_判为陈旧不可用()
    {
        var reading = Reading(TemperatureId, 55.5, TestData.At);
        var now = TestData.At + StaleTimeout + TimeSpan.FromTicks(1);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, now, StaleTimeout);

        Assert.Equal(CapabilityState.UnavailableStale, state);
    }

    [Fact]
    public void 零度读数_是合法值而不是缺失()
    {
        var reading = Reading(TemperatureId, 0.0, TestData.At);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.Supported, state);
        Assert.True(reading.HasValue);
        Assert.Equal(0.0, reading.Value!.Value, precision: 10);
    }

    [Fact]
    public void 能力不支持时_即便有新鲜读数也不宣称支持()
    {
        var reading = Reading(TemperatureId, 55.5, TestData.At);

        var state = ReadingStateMachine.Evaluate(
            reading,
            CapabilityState.Unsupported,
            TestData.At,
            StaleTimeout);

        Assert.Equal(CapabilityState.Unsupported, state);
    }

    [Fact]
    public void 读数状态字段不参与判定_以能力配置为准()
    {
        var reading = Reading(TemperatureId, 55.5, TestData.At) with { State = CapabilityState.UnavailableStale };

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.Supported, state);
    }

    /// <summary>
    /// 时间戳在未来<b>超过一个窗口</b>必须判陈旧（N33，语义变更）。
    /// </summary>
    /// <remarks>
    /// <b>旧语义是"未来永不陈旧"</b>：只看 <c>now - timestamp &gt; staleTimeout</c>，
    /// 未来时间戳的差恒为负，于是时钟回拨一次，那条读数就永远"新鲜"。
    /// 新语义与心跳的 <c>IsFresh</c> 同口径：未来超过一个窗口只能是时钟错了（或对端在伪造），
    /// 此刻的读数不可信——而"不可信"在界面上必须表现为陈旧，不能表现为一个永远不变的正常值。
    /// </remarks>
    [Fact]
    public void 时间戳在未来超过一个窗口_判为陈旧()
    {
        var future = TestData.At + StaleTimeout + TimeSpan.FromSeconds(1);
        var reading = Reading(TemperatureId, 55.5, future);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.UnavailableStale, state);
        Assert.True(ReadingStateMachine.IsStale(future, TestData.At, StaleTimeout));
    }

    /// <summary>
    /// 未来时间戳只要在<b>一个窗口以内</b>仍按新鲜处理：几秒的时钟抖动不该把正常读数打成陈旧。
    /// </summary>
    [Fact]
    public void 时间戳在未来一个窗口以内_不判为陈旧()
    {
        var slightlyAhead = TestData.At + TimeSpan.FromSeconds(1);
        var reading = Reading(TemperatureId, 55.5, slightlyAhead);

        var state = ReadingStateMachine.Evaluate(reading, CapabilityState.Supported, TestData.At, StaleTimeout);

        Assert.Equal(CapabilityState.Supported, state);
        Assert.False(ReadingStateMachine.IsStale(slightlyAhead, TestData.At, StaleTimeout));
    }

    /// <summary>
    /// 输出域不变量：任意能力输入（含 PendingGate 与未知枚举值）× 任意读数形态，
    /// 输出必须落在四个值内。开发期状态泄漏到 UI 是明确禁止的。
    /// </summary>
    [Fact]
    public void 输出域不变量_任意输入只产出四态之一()
    {
        var allowed = new HashSet<CapabilityState>
        {
            CapabilityState.Supported,
            CapabilityState.Unsupported,
            CapabilityState.UnavailableStale,
            CapabilityState.ControlUnavailable,
        };

        var capabilities = Enum.GetValues<CapabilityState>()
            .Concat(new[] { (CapabilityState)99, (CapabilityState)(-1) })
            .ToArray();

        var readings = new SensorReading?[]
        {
            null,
            Reading(TemperatureId, null, TestData.At),
            Reading(TemperatureId, double.NaN, TestData.At),
            Reading(TemperatureId, 42.0, TestData.At),
            Reading(TemperatureId, 42.0, TestData.At - TimeSpan.FromMinutes(1)),
        };

        foreach (var capability in capabilities)
        {
            foreach (var reading in readings)
            {
                var state = ReadingStateMachine.Evaluate(reading, capability, TestData.At, StaleTimeout);

                Assert.Contains(state, allowed);
            }
        }
    }

    [Fact]
    public void 陈旧判定为纯函数_边界严格大于()
    {
        Assert.False(ReadingStateMachine.IsStale(TestData.At, TestData.At + StaleTimeout, StaleTimeout));
        Assert.True(ReadingStateMachine.IsStale(
            TestData.At,
            TestData.At + StaleTimeout + TimeSpan.FromTicks(1),
            StaleTimeout));

        // 未来方向同一个边界：恰好一个窗口不算陈旧，多一个 tick 就算（两侧等号同口径）。
        Assert.False(ReadingStateMachine.IsStale(TestData.At + StaleTimeout, TestData.At, StaleTimeout));
        Assert.True(ReadingStateMachine.IsStale(
            TestData.At + StaleTimeout + TimeSpan.FromTicks(1),
            TestData.At,
            StaleTimeout));
    }

    [Fact]
    public void 传感器标识以规范名为键且可读()
    {
        Assert.Equal("cpu.temperature.package", TemperatureId.ToString());
        Assert.Equal(TemperatureId, new SensorId("cpu.temperature.package"));
        Assert.NotEqual(TemperatureId, new SensorId("gpu.temperature.core"));
    }

    private static SensorReading Reading(SensorId id, double? value, DateTimeOffset timestamp) =>
        new(
            Id: id,
            Kind: SensorKind.Temperature,
            Value: value,
            Unit: "C",
            Timestamp: timestamp,
            State: CapabilityState.Supported,
            Error: ErrorCode.Ok,
            Hardware: null);
}

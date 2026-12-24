namespace AOOSTAR.Domain.Tests;

/// <summary>读回容差（SDS §3.3 规则 2）：把安全机制变成故障源的经典坑在这里。</summary>
public sealed class SafetyPolicyTests
{
    private static readonly SafetyPolicy Policy = SafetyPolicy.Default;

    [Fact]
    public void 容差默认值为二个百分点()
    {
        Assert.Equal(2.0, SafetyPolicy.DefaultReadbackTolerancePercent, precision: 10);
        Assert.Equal(2.0, Math.Max(2.0, 100.0 / 255.0), precision: 10);
        Assert.Equal(2.0, Policy.ReadbackTolerancePercent, precision: 10);
    }

    [Fact]
    public void 请求37读回37点25_判成功()
    {
        // 8 位量化：33/255 % 级别步进，请求 37 % 读回 37.25 % 是正常现象，绝不能判失败。
        Assert.True(Policy.IsWriteSuccessful(37.0, 37.25));
    }

    [Theory]
    [InlineData(37.0, 37.25, true)]
    [InlineData(37.0, 36.75, true)]
    [InlineData(37.0, 38.0, true)]   // 差 1.0 ≤ 2.0：容差是按百分点给的，1 个百分点误差属于可接受范围
    [InlineData(37.0, 39.0, true)]   // 恰好等于容差 → 成功（<=）
    [InlineData(37.0, 39.5, false)]  // 超出容差
    [InlineData(37.0, 0.0, false)]
    [InlineData(100.0, 98.5, true)]
    [InlineData(20.0, 22.5, false)]
    public void 目标与读回差值_按容差判定(double target, double readback, bool expected)
    {
        if (expected)
        {
            Assert.True(Policy.IsWriteSuccessful(target, readback));
        }
        else
        {
            Assert.False(Policy.IsWriteSuccessful(target, readback));
        }
    }

    [Fact]
    public void 读回为null_判失败()
    {
        Assert.False(Policy.IsWriteSuccessful(37.0, null));
    }

    [Fact]
    public void 读回为NaN_判失败()
    {
        Assert.False(Policy.IsWriteSuccessful(37.0, double.NaN));
    }

    [Fact]
    public void 单传感器判定_非关键传感器恒可用()
    {
        var other = new SensorId("gpu.temperature.core");

        Assert.True(Policy.IsCriticalSensorUsable(other, CapabilityState.Unsupported));
        Assert.True(Policy.IsCriticalSensorUsable(SafetyPolicy.DefaultCriticalSensor, CapabilityState.Supported));
        Assert.False(Policy.IsCriticalSensorUsable(SafetyPolicy.DefaultCriticalSensor, CapabilityState.UnavailableStale));
        Assert.False(Policy.IsCriticalSensorUsable(SafetyPolicy.DefaultCriticalSensor, CapabilityState.PendingGate));
    }

    [Fact]
    public void 关键传感器容量表_全部Supported才算可用()
    {
        var key = SafetyPolicy.DefaultCriticalSensor;
        var allSupported = new Dictionary<SensorId, CapabilityState> { [key] = CapabilityState.Supported };

        Assert.True(Policy.IsCriticalSensorUsable(allSupported));

        var stale = new Dictionary<SensorId, CapabilityState> { [key] = CapabilityState.UnavailableStale };
        Assert.False(Policy.IsCriticalSensorUsable(stale));

        var missing = new Dictionary<SensorId, CapabilityState>();
        Assert.False(Policy.IsCriticalSensorUsable(missing));
    }

    [Fact]
    public void 规则4_有通道但全部无转速_必须降级手动能力()
    {
        var capabilities = SupportedCritical();

        Assert.True(Policy.MustDowngradeManual(capabilities, fanChannelCount: 2, tachReadableChannelCount: 0));
    }

    [Fact]
    public void 规则1_关键传感器不可用_必须降级手动能力()
    {
        var stale = new Dictionary<SensorId, CapabilityState>
        {
            [SafetyPolicy.DefaultCriticalSensor] = CapabilityState.UnavailableStale,
        };

        Assert.True(Policy.MustDowngradeManual(stale, fanChannelCount: 2, tachReadableChannelCount: 2));
    }

    [Fact]
    public void 关键传感器与可读转速都在_不降级()
    {
        Assert.False(Policy.MustDowngradeManual(SupportedCritical(), fanChannelCount: 2, tachReadableChannelCount: 2));
    }

    [Fact]
    public void 无风扇通道时_规则4不触发()
    {
        Assert.False(Policy.MustDowngradeManual(SupportedCritical(), fanChannelCount: 0, tachReadableChannelCount: 0));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false)]
    public void 规则3_首启回退唤醒任一成立都需要建立基线(
        bool firstStart,
        bool afterFallback,
        bool afterResume,
        bool expected)
    {
        Assert.Equal(expected, SafetyPolicy.MustEstablishBaseline(firstStart, afterFallback, afterResume));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void 写失败次数达到阈值_判定需要锁定(int failures, bool expected)
    {
        Assert.Equal(expected, Policy.ExceedsWriteFailureThreshold(failures));
    }

    [Fact]
    public void 默认策略参数与SDS一致()
    {
        Assert.Single(Policy.CriticalSensors);
        Assert.Equal(new SensorId("cpu.temperature.package"), Policy.CriticalSensors[0]);
        Assert.Equal(TimeSpan.FromSeconds(5), Policy.StaleTimeout);
        Assert.Equal(3, Policy.WriteFailureThreshold);
        Assert.Equal(TimeSpan.FromMinutes(5), Policy.WriteFailureWindow);
        Assert.Equal(TimeSpan.FromSeconds(30), Policy.ReentryValidDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), Policy.ManualUnlockValidDuration);
    }

    [Fact]
    public void 错误码数值锁定为IPC契约()
    {
        Assert.Equal(0, (int)ErrorCode.Ok);
        Assert.Equal(1001, (int)ErrorCode.NotSupported);
        Assert.Equal(1002, (int)ErrorCode.Stale);
        Assert.Equal(1003, (int)ErrorCode.ControlUnavailable);
        Assert.Equal(1004, (int)ErrorCode.LeaseNotHeld);
        Assert.Equal(1005, (int)ErrorCode.OutOfRange);
        Assert.Equal(1006, (int)ErrorCode.WriteVerifyFailed);
        Assert.Equal(1007, (int)ErrorCode.DriverUnavailable);
        Assert.Equal(1008, (int)ErrorCode.DeviceBusy);
        Assert.Equal(1009, (int)ErrorCode.RateLimited);
        Assert.Equal(1010, (int)ErrorCode.Unauthorized);
        Assert.Equal(1011, (int)ErrorCode.ProtocolMismatch);
        Assert.Equal(1012, (int)ErrorCode.LeaseHeldByOther);
        Assert.Equal(1013, (int)ErrorCode.AuditUnavailable);
        Assert.Equal(1014, (int)ErrorCode.SafeMode);
        Assert.Equal(1015, (int)ErrorCode.ReadbackMismatch);

        // SDS §3.1（内置 CrystalDiskInfo 批次）：四个 CDI 专用码占用 1016–1019，
        // 与 Internal=1099 之间仍留出 1020–1098 给后续批次。
        Assert.Equal(1016, (int)ErrorCode.CdiMissing);
        Assert.Equal(1017, (int)ErrorCode.CdiTimeout);
        Assert.Equal(1018, (int)ErrorCode.CdiParseEmpty);
        Assert.Equal(1019, (int)ErrorCode.CdiNoMatch);
        Assert.Equal(1099, (int)ErrorCode.Internal);
    }

    private static Dictionary<SensorId, CapabilityState> SupportedCritical() => new()
    {
        [SafetyPolicy.DefaultCriticalSensor] = CapabilityState.Supported,
    };
}

/// <summary>枚举成员与数值必须与 SDS §3.1 完全一致（IPC/配置契约）。</summary>
public sealed class EnumContractTests
{
    [Fact]
    public void 控制状态三值()
    {
        Assert.Equal(new[] { "Auto", "Manual", "Locked" }, Enum.GetNames<ControlState>());
    }

    [Fact]
    public void 回退诱因九值()
    {
        Assert.Equal(
            new[]
            {
                "None", "TemperatureInvalid", "Watchdog", "WriteFailure", "FallbackFailed",
                "LeaseLost", "SuspendResume", "FirmwareTakeover", "Shutdown",
            },
            Enum.GetNames<FallbackTrigger>());
    }

    [Fact]
    public void 能力状态五值()
    {
        Assert.Equal(
            new[] { "Supported", "Unsupported", "PendingGate", "UnavailableStale", "ControlUnavailable" },
            Enum.GetNames<CapabilityState>());
    }

    [Fact]
    public void 能力等级四值()
    {
        Assert.Equal(new[] { "L0", "L1", "L2", "L3" }, Enum.GetNames<CapabilityLevel>());
    }

    [Fact]
    public void 传感器类别九值()
    {
        // 追加 Throughput（存储页的读写速率）在本批新增；**只能追加**——数值按值上线，
        // 重排会让老客户端把"时钟"读成"通量"。
        Assert.Equal(
            new[] { "Temperature", "Power", "FanRpm", "Control", "Load", "Memory", "Voltage", "Clock", "Throughput" },
            Enum.GetNames<SensorKind>());
    }
}

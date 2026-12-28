using System.Collections.Concurrent;
using AOOSTAR.Application.Safety;
using AOOSTAR.Application.Telemetry;
using AOOSTAR.Domain;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Telemetry;

/// <summary>
/// 1 s 采样泵（SDS §5.3 / §4.1 / §10）。
/// <para>
/// 重点是"不停摆"与"可确定性推进"：一次异常/空帧之后第 2 拍仍必须采；用假时钟推进 3 s
/// 必须得到 3 帧（不是 1 帧，也不是 4 帧——首帧不提前采）。
/// </para>
/// </summary>
public sealed class TelemetryPumpTests
{
    [Fact]
    public async Task SlowProviderCannotPassAnExpiredSampleAsFresh()
    {
        await using var harness = new PumpHarness();
        harness.Provider.OnRead = index =>
        {
            var timestamp = harness.Time.GetUtcNow();
            if (index == 0) harness.Time.Advance(TimeSpan.FromSeconds(6));
            return TestData.Frame(timestamp);
        };
        await harness.StartAsync();
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WaitForFramesAsync(1);
        Assert.True(harness.Frames[0].AnyCriticalInvalid);
    }

    [Fact]
    public async Task 推进一秒得到一帧()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();

        await harness.AdvanceFramesAsync(1);

        Assert.Single(harness.Frames);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 逐秒推进三秒得到三帧()
    {
        // tick 通道是有界（容量 2）的：一次性推进 3 s 会连投 3 个记号，
        // 消费端来不及取就会丢最老的（见 B7③）。因此"每秒一帧"只能逐秒验证，
        // 这也正是真实运行时的形态（定时器每 1 s 响一次）。
        var harness = new PumpHarness();
        await harness.StartAsync();

        await harness.AdvanceFramesAsync(3);

        Assert.Equal(3, harness.Frames.Count);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 一次性推进十秒不会补采十帧()
    {
        // B7③ 的反向断言：系统休眠/恢复后定时器会一次补投十个记号。
        // 无界通道会让恢复瞬间零间隔连采十帧（补采风暴），有界通道只保留最新的两拍。
        var harness = new PumpHarness();
        await harness.StartAsync();

        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WaitForFramesAsync(1);
        await Task.Yield();

        Assert.InRange(harness.Provider.ReadCount, 1, TelemetryPump.TickCapacity + 1);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 不足一秒不产生帧()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();

        harness.Time.Advance(TimeSpan.FromMilliseconds(999));
        await Task.Yield();

        Assert.Empty(harness.Frames);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 启动后不立刻采样_首帧来自第一个周期()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();
        await Task.Yield();

        Assert.Equal(0, harness.Provider.ReadCount);

        await harness.AdvanceFramesAsync(1);

        Assert.Single(harness.Frames);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 单次异常不会让循环停摆()
    {
        // 第 1 拍抛异常，第 2、3 拍必须照常采（SDS §10）。
        var harness = new PumpHarness();
        harness.Provider.OnRead = index => index == 0
            ? throw new IOException("句柄失效")
            : TestData.Frame(harness.Time.GetUtcNow());

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(3);

        Assert.Equal(3, harness.Provider.ReadCount);
        Assert.Equal(3, harness.Frames.Count);
        Assert.Equal("provider-threw:IOException", harness.Frames[0].DegradedReason);
        Assert.Null(harness.Frames[1].DegradedReason);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 连续异常会累计失败计数()
    {
        var harness = new PumpHarness();
        harness.Provider.OnRead = _ => throw new InvalidOperationException("驱动炸了");

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(2);

        Assert.Equal(1, harness.Frames[0].ConsecutiveFailures);
        Assert.Equal(2, harness.Frames[1].ConsecutiveFailures);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 成功一帧后失败计数归零()
    {
        var harness = new PumpHarness();
        harness.Provider.OnRead = index => index switch
        {
            0 => throw new IOException("抖动"),
            1 => TestData.Frame(harness.Time.GetUtcNow()),
            _ => TestData.Frame(harness.Time.GetUtcNow()),
        };

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(2);

        Assert.Equal(1, harness.Frames[0].ConsecutiveFailures);
        Assert.Equal(0, harness.Frames[1].ConsecutiveFailures);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 空帧折叠成全部陈旧且保留ID集合与硬件名()
    {
        var harness = new PumpHarness();
        harness.Provider.OnRead = index => index == 0
            ? new[] { TestData.Temp(60.0, harness.Time.GetUtcNow(), hardware: "AMD Ryzen AI 9 HX 370") }
            : Array.Empty<SensorReading>();

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(2);

        var empty = harness.Frames[1];
        Assert.Equal("empty-frame", empty.DegradedReason);
        Assert.Single(empty.Readings);
        Assert.Equal(TestData.Cpu, empty.Readings[0].Id);
        Assert.Null(empty.Readings[0].Value);
        Assert.Equal(CapabilityState.UnavailableStale, empty.Readings[0].State);

        // 硬件名必须继承：一次读失败不代表硬件被拔掉，丢了会让保留层的「按硬件在场过滤」
        // 把在插的卡判成缺席，3 帧后从 GPU 列表里消失（SDS §3.1 规则 5）。
        Assert.Equal("AMD Ryzen AI 9 HX 370", empty.Readings[0].Hardware);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 关键温度缺失时帧标记无效()
    {
        var harness = new PumpHarness();
        harness.Provider.OnRead = _ => TestData.Frame(harness.Time.GetUtcNow(), cpuTemp: null);

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(1);

        Assert.True(harness.Frames[0].AnyCriticalInvalid);
        Assert.Equal(new[] { TestData.Cpu }, harness.Frames[0].InvalidCritical);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 关键温度有效时帧不标记无效()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();

        await harness.AdvanceFramesAsync(1);

        Assert.False(harness.Frames[0].AnyCriticalInvalid);
        Assert.Empty(harness.Frames[0].InvalidCritical);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 帧时间戳来自注入的时钟()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();

        await harness.AdvanceFramesAsync(1);

        Assert.Equal(TestData.At.AddSeconds(1), harness.Frames[0].At);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 每拍都写入关键温度监视器()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();

        await harness.AdvanceFramesAsync(3);

        // 三拍连续有效 → 监视器已能看到"连续有效"的起点。
        Assert.True(harness.Monitor.IsCurrentlyValid(harness.Time.GetUtcNow()));
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 停止后不再采样()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();
        await harness.AdvanceFramesAsync(1);

        await harness.Pump.StopAsync();
        var countAfterStop = harness.Provider.ReadCount;
        harness.Time.Advance(TimeSpan.FromSeconds(5));
        await Task.Yield();

        Assert.Equal(countAfterStop, harness.Provider.ReadCount);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 重复启动抛出异常()
    {
        var harness = new PumpHarness();
        await harness.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Pump.StartAsync(CancellationToken.None));
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 宿主回调抛异常也不停摆()
    {
        var harness = new PumpHarness();
        var seen = 0;
        harness.OnFrame = _ =>
        {
            seen++;
            if (seen == 1)
            {
                throw new InvalidOperationException("宿主 bug");
            }
        };

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(2);

        Assert.Equal(2, seen);
        Assert.StartsWith("onFrame-threw:InvalidOperationException", harness.Frames[1].DegradedReason, StringComparison.Ordinal);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 宿主回调抛取消异常也不停摆()
    {
        // B7②：回调自己的 OperationCanceledException（不是泵的 ct）原先会穿出 RunAsync，
        // 采样循环永久停摆 —— 而本文件的注释恰恰写着要防这件事。
        // 症状是"温度从此不再更新"，但进程活着、日志干净。
        var harness = new PumpHarness();
        var seen = 0;
        harness.OnFrame = _ =>
        {
            seen++;
            if (seen == 1)
            {
                throw new OperationCanceledException("宿主内部取消了一个子操作");
            }
        };

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(2);

        Assert.Equal(2, seen);
        Assert.StartsWith("onFrame-threw:OperationCanceledException", harness.Frames[1].DegradedReason, StringComparison.Ordinal);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 采样慢于一拍时不会积压补采()
    {
        // B7③：tick 通道原先无界，一拍慢 10 s 就会积压 10 个 tick、恢复后零间隔连采 10 帧。
        // 上限是 2（容量）+ 1（正在采的那一拍）。
        var harness = new PumpHarness();
        using var gate = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Provider.OnRead = _ =>
        {
            entered.TrySetResult();
            gate.Wait();
            return TestData.Frame(harness.Time.GetUtcNow());
        };

        await harness.StartAsync();
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // 采第一拍的同时时间前进 10 s：定时器照常投 10 个记号。
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        gate.Set();

        await harness.WaitForFramesAsync(TelemetryPump.TickCapacity + 1);
        await Task.Yield();

        Assert.Equal(TelemetryPump.TickCapacity + 1, harness.Provider.ReadCount);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 停止时provider忽略取消也会在超时后放弃等待()
    {
        // B7④：provider 忽略取消令牌是可能的（第三方/内核态实现）。若无超时，
        // 服务停止会挂在这里，Windows 服务控制管理器等不到 SERVICE_STOPPED 就强杀进程。
        var harness = new PumpHarness();
        using var gate = new ManualResetEventSlim(false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Provider.OnRead = _ =>
        {
            entered.TrySetResult();
            gate.Wait();
            return TestData.Frame(harness.Time.GetUtcNow());
        };

        await harness.StartAsync();
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var stop = harness.Pump.StopAsync();

        // 假时钟的推进必须在 StopAsync 已经开始等待之后才生效；用有界轮询避免与它的启动竞争。
        for (var i = 0; i < 12 && !stop.IsCompleted; i++)
        {
            harness.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        try
        {
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            gate.Set();
        }

        Assert.True(harness.Pump.StopTimedOut);
        Assert.Contains("telemetry-stop-timeout", harness.AuditMessages);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task 未初始化就释放后调用采样会被收敛成降级帧()
    {
        // 巡检 provider 已释放的情形：ReadAsync 抛 ObjectDisposedException，泵应记录并继续。
        var harness = new PumpHarness();
        harness.Provider.OnRead = _ => throw new ObjectDisposedException("provider");

        await harness.StartAsync();
        await harness.AdvanceFramesAsync(2);

        Assert.All(harness.Frames, frame =>
            Assert.Equal("provider-threw:ObjectDisposedException", frame.DegradedReason));
        await harness.DisposeAsync();
    }

    /// <summary>采样泵装配：假时钟 + 脚本化 provider + 帧收集器。</summary>
    private sealed class PumpHarness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<TelemetryFrame> _frames = new();
        private readonly SemaphoreSlim _frameSignal = new(0);
        private readonly SafetyPolicy _policy = TestData.FastPolicy();

        public PumpHarness()
        {
            Time = new FakeTimeProvider(TestData.At);
            Monitor = new CriticalTemperatureMonitor(_policy.CriticalSensors, _policy);
            Provider.OnRead = _ => TestData.Frame(Time.GetUtcNow());
            Pump = new TelemetryPump(
                Provider,
                Time,
                Monitor,
                frame =>
                {
                    _frames.Enqueue(frame);
                    _frameSignal.Release();
                    OnFrame?.Invoke(frame);
                },
                audit: Collect);
        }

        public FakeTimeProvider Time { get; }

        public CriticalTemperatureMonitor Monitor { get; }

        public StubSensorProvider Provider { get; } = new();

        public TelemetryPump Pump { get; }

        public Action<TelemetryFrame>? OnFrame { get; set; }

        public List<string> Audit { get; } = new();

        public IReadOnlyList<string> AuditMessages
        {
            get
            {
                lock (Audit)
                {
                    return Audit.ToArray();
                }
            }
        }

        /// <summary>
        /// 取快照副本。回调在采样线程上入队，这里只读副本，避免用例与循环争同一集合。
        /// </summary>
        public IReadOnlyList<TelemetryFrame> Frames => _frames.ToArray();

        public Task StartAsync() => Pump.StartAsync(CancellationToken.None);

        /// <summary>
        /// 等到至少 <paramref name="count"/> 帧（有界等待，不用睡眠）。
        /// 上界是 1 s 而不是 5 s：这些都是内存里的操作，等待只可能因为"循环停了"而超时，
        /// 而失败用例本来就不该让整轮测试多花几秒（M8 下四条就是 20 s）。
        /// </summary>
        public async Task WaitForFramesAsync(int count)
        {
            while (Frames.Count < count)
            {
                var acquired = await _frameSignal.WaitAsync(TimeSpan.FromSeconds(1));
                if (!acquired)
                {
                    throw new TimeoutException($"等待第 {count} 帧超时，当前只有 {Frames.Count} 帧。");
                }
            }
        }

        /// <summary>
        /// 逐秒推进并等每一帧落地。
        /// </summary>
        /// <remarks>
        /// 不能一次 <c>Advance(n 秒)</c> 再等 n 帧：tick 通道是有界（容量 2）的，
        /// 一次性推进会把记号合并掉（那正是 B7③ 想要的行为），于是"n 秒 n 帧"不成立。
        /// 逐秒推进才对应真实运行时的形态：定时器每 1 s 响一次、消费端有时间跟上。
        /// </remarks>
        public async Task AdvanceFramesAsync(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                var before = Frames.Count;
                Time.Advance(TimeSpan.FromSeconds(1));
                await WaitForFramesAsync(before + 1);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Pump.DisposeAsync();
            _frameSignal.Dispose();
        }

        private void Collect(string message)
        {
            lock (Audit)
            {
                Audit.Add(message);
            }
        }
    }
}

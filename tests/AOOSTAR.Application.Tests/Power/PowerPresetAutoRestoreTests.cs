using AOOSTAR.Application.Power;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Power;

/// <summary>
/// 开机档位自动恢复（SDS v1.2 §8.6 五步）与固件基线捕获（§8.7.3）的 Service 层用例
/// （计划 v0.6 §3 的 P10–P13）。宿主顺序由 AgentHostTests 钉死，这里只钉判定本身。
/// </summary>
public sealed class PowerPresetAutoRestoreTests
{
    // ─────────────────────────────────────────────── 基线捕获（§8.7.3）

    [Fact]
    public async Task 从未写过且基线缺失时捕获一次当前值()
    {
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            Current = new PowerLimitSnapshot(54.0, 65.0, 54.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.BaselineStore.CaptureCalls);
        Assert.Equal(new PowerLimitTriple(54.0, 65.0, 54.0), harness.BaselineStore.Captured);
        // 捕获进审计：现场要能回答"这台机器的基线是哪天抓的"。
        Assert.Contains("power-baseline:captured", harness.Audits);
    }

    [Fact]
    public async Task 写过一次之后不再捕获()
    {
        // Committed = 当前值是我们上次写的，把它当固件基线等于把用户改过的值当出厂值。
        var harness = new AutoRestoreHarness { Seal = PowerTransactionState.Committed };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.BaselineStore.CaptureCalls);
    }

    [Fact]
    public async Task 基线文件已存在时不读硬件也不覆盖()
    {
        // "只捕获一次、永不覆盖"：文件在就短路（连一次 SMU 读的代价都不付）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            Baseline = new PowerLimitTriple(54.0, 65.0, 54.0),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.BaselineStore.CaptureCalls);
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Null(harness.BaselineStore.Captured);
    }

    // ─────────────────────────────────────────────── 五步分派

    [Fact]
    public async Task pending处于begun时跳过自动恢复()
    {
        // P10：未知状态不叠加写（计划变异 3：自动恢复不查 state=begun 会被这条杀死）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Begun,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Contains("power-preset:auto-skip:sealed-pending", harness.Audits);
        Assert.Equal(0, harness.Gate.Applies);
    }

    [Fact]
    public async Task pending读不出时跳过自动恢复()
    {
        // Unreadable 读失败 ≠ 干净（§8.7.2）：不能走到 Apply 才以 device-busy 失败。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Unreadable,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Contains("power-preset:auto-skip:seal-store-unreadable", harness.Audits);
        Assert.Equal(0, harness.Gate.Applies);
    }

    [Fact]
    public async Task 开关关闭时静默跳过()
    {
        // P13：autoApplyOnBoot=false → 零调用、零审计（正常启动形态，不是异常）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: false, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.DoesNotContain(harness.Audits, a => a.StartsWith("power-preset:auto-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 无偏好记录时静默跳过()
    {
        var harness = new AutoRestoreHarness { Seal = PowerTransactionState.Absent };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
    }

    [Fact]
    public async Task SkipsSavedPowerAfterUncleanFanSession()
    {
        var harness = new AutoRestoreHarness(unsafeFan: true)
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };
        await harness.Restore.RunAsync(CancellationToken.None);
        Assert.Equal(0, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-skip:previous-fan-session", harness.Audits);
    }

    [Fact]
    public async Task 纯降额档位自动应用一次()
    {
        // P12：目标 30/35/40（安静，M10-4）≤ 当前 45/54/50 → 允许，且落 auto-done:Ok。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.Gate.Applies);
        Assert.Equal("quiet", harness.Gate.LastPresetName);
        Assert.False(harness.Gate.LastUserConfirmed);

        // 恢复不是用户动作：不写偏好（否则每次开机刷新 UpdatedAt、把自定义归并成档位）。
        Assert.False(harness.Gate.LastPersistPreference);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Contains("power-preset:auto-source:preset", harness.Audits);
        Assert.Contains("power-preset:auto-done:" + ErrorCode.Ok, harness.Audits);
    }

    [Fact]
    public async Task 开机恢复使用启动校验档_不等六十秒读回窗口()
    {
        // 2026-11-25 真机 204：开机恢复跑在宿主启动路径上（IPC 监听之前），
        // 完整 60 s 读回窗口把 startup 推到 64386 ms，Guardian 判活窗口只有 6 s + 10 s
        // → 两次 verdict-dead + SetDefault 回退，把刚恢复的档位冲掉。
        // 因此恢复必须显式传 Startup 档（1 s / 10 s 两次实证，不等 60 s）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.Gate.Applies);
        Assert.Equal(PowerVerifyProfile.Startup, harness.Gate.LastVerify);
    }

    [Fact]
    public async Task 审计落盘失败时仍完成档位恢复()
    {
        // N10：自动恢复兑现的是用户的偏好，不是安全动作。因"日志写不进去"而放弃恢复，
        // 表现等同于每次开机都把设置丢掉——代价远大于缺一条审计。
        var harness = new AutoRestoreHarness(auditAvailable: false)
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.Gate.Applies);
        Assert.Empty(harness.Audits);
        Assert.Contains(harness.Traces, trace => trace.StartsWith("audit-unavailable:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 需要确认的上浮被跳过()
    {
        // P11：当前 45/54/50、目标性能 45/54/65（M10-4，上浮）、基线缺失 → 无法证明非上浮 →
        // auto-skip:needs-confirmation（P1-11：篡改偏好文件最多能让人降档，不能升档）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("performance", AutoApplyOnBoot: true, TestData.At),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
            HasBaseline = false,
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Contains("power-preset:auto-skip:needs-confirmation", harness.Audits);
        Assert.Equal(0, harness.Gate.Applies);
    }

    [Fact]
    public async Task 不高于固件基线的上浮允许自动应用()
    {
        // 与确认闸同口径（§8.6 第 3 步）：目标 ≤ 可信基线 → 允许（温度闸在门内仍生效）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord("performance", AutoApplyOnBoot: true, TestData.At),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
            Baseline = new PowerLimitTriple(54.0, 65.0, 54.0),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-done:" + ErrorCode.Ok, harness.Audits);
    }

    // ─────────────────────────────────────────────── 自定义三元组（2026-11-06 设计 §4 / §7.3）

    [Fact]
    public async Task 自定义纯降额自动应用且不写盘()
    {
        // 记录 (40,45,45) ≤ 当前 (45,54,50)：纯降额 → 允许，且整组值原样交给门。
        var record = new PowerPresetRecord(
            Preset: null,
            AutoApplyOnBoot: true,
            TestData.At,
            Custom: new PowerLimitTriple(40.0, 45.0, 45.0));
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = record,
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(1, harness.Gate.Applies);
        Assert.True(harness.Gate.UsesCustomPath);
        Assert.Equal(new PowerLimitTarget(40.0, 45.0, 45.0), harness.Gate.LastTarget);
        Assert.False(harness.Gate.LastUserConfirmed);

        // persistPreference:false 是"恢复路径自己写盘"这个 P1 缺陷的封口：
        // 记录必须逐字段不变（含 UpdatedAt），且一次写都没有。
        Assert.False(harness.Gate.LastPersistPreference);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Equal(record, harness.PresetStore.Record);

        Assert.Contains("power-preset:auto-source:custom", harness.Audits);
        Assert.Contains("power-preset:auto-done:" + ErrorCode.Ok, harness.Audits);
    }

    [Fact]
    public async Task 自定义高于当前且高于基线时要求确认()
    {
        // 当前 45/54/50、基线 54/65/54、自定义 70/70/70：高于当前也高于基线 → 无法证明非上浮。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord(
                Preset: null,
                AutoApplyOnBoot: true,
                TestData.At,
                Custom: new PowerLimitTriple(70.0, 70.0, 70.0)),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
            Baseline = new PowerLimitTriple(54.0, 65.0, 54.0),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-skip:needs-confirmation", harness.Audits);
        Assert.Equal(0, harness.PresetStore.Writes);
    }

    [Fact]
    public async Task 自定义略高于当前时不算纯降额()
    {
        // 当前 50/60/55（用户手动升过）、基线 45/54/50、自定义 50.4/60/55。
        // 若"纯降额"带 0.5 W 容差，50.4 ≤ 50.5 会直接放行——正是温度闸还没就绪时必须挡住的上浮；
        // 严格 ≤ 把它推到基线路径，而基线下 50.4 ≫ 45.5，结论是要求确认。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord(
                Preset: null,
                AutoApplyOnBoot: true,
                TestData.At,
                Custom: new PowerLimitTriple(50.4, 60.0, 55.0)),
            Current = new PowerLimitSnapshot(50.0, 60.0, 55.0, TestData.At),
            Baseline = new PowerLimitTriple(45.0, 54.0, 50.0),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-skip:needs-confirmation", harness.Audits);
    }

    [Fact]
    public async Task 档位名与自定义并存时跳过不猜()
    {
        // 读侧（§2.1）已把并存判成非法记录，这里模拟"绕过读侧"的形态再防一层：
        // 挑任意一方都等于替用户决定，而另一边会被下一次开机覆盖掉。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord(
                Preset: "quiet",
                AutoApplyOnBoot: true,
                TestData.At,
                Custom: new PowerLimitTriple(40.0, 45.0, 45.0)),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-skip:invalid-record", harness.Audits);
    }

    [Fact]
    public async Task 只有开关的记录不恢复也不审计()
    {
        // settings-only：有记录、开关也开着，但没有可恢复目标——正常启动形态，不是异常。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord(Preset: null, AutoApplyOnBoot: true, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.DoesNotContain(harness.Audits, a => a.StartsWith("power-preset:auto-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task 失败审计带上门禁原因()
    {
        // 只有 Code 时，OutOfRange 分不清是温度闸、确认闸还是记录越界；
        // 第 ③ 步放行后仍可能被门拒（温度闸在门内），结论必须带上原因。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ExistingRecord = new PowerPresetRecord(
                Preset: null,
                AutoApplyOnBoot: true,
                TestData.At,
                Custom: new PowerLimitTriple(40.0, 45.0, 45.0)),
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
            GateOutcome = ApplyOutcome.Reject(ErrorCode.OutOfRange, PowerLimitService.ReasonTemperatureGate, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Contains(
            "power-preset:auto-done:" + ErrorCode.OutOfRange + ":" + PowerLimitService.ReasonTemperatureGate,
            harness.Audits);
    }

    [Fact]
    public async Task 偏好内容非法时跳过并留invalid审计()
    {
        // 记录损坏（校验不过）不是"没设置"：静默返回会让现场分不清"用户没开"与"文件坏了"。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ReadStatus = PowerPresetReadStatus.Invalid,
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-skip:invalid-record", harness.Audits);
    }

    [Fact]
    public async Task 偏好读不出时跳过并留unreadable审计()
    {
        // IO/ACL/未知版本：文件里可能有一条我们看不懂的记录，跳过（更不许覆盖）。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ReadStatus = PowerPresetReadStatus.Unreadable,
            Current = new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At),
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.Contains("power-preset:auto-skip:pref-unreadable", harness.Audits);
    }

    [Fact]
    public async Task 完全无记录时静默返回不产审计()
    {
        // Missing 是正常形态（新装机/从没设置过），不该在每次开机留一条噪音。
        var harness = new AutoRestoreHarness
        {
            Seal = PowerTransactionState.Absent,
            ReadStatus = PowerPresetReadStatus.Missing,
        };

        await harness.Restore.RunAsync(CancellationToken.None);

        Assert.Equal(0, harness.Gate.Applies);
        Assert.DoesNotContain(harness.Audits, a => a.StartsWith("power-preset:auto-", StringComparison.Ordinal));
    }

    // ─────────────────────────────────────────────── 装配

    /// <summary>自动恢复组件 + 真实 Service 门 + 全套假件。</summary>
    private sealed class AutoRestoreHarness
    {
        public AutoRestoreHarness(bool auditAvailable = true, bool unsafeFan = false)
        {
            Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x1A, 0x24, out var defaults));
            Gate = new RecordingGate();
            Restore = new PowerPresetAutoRestore(
                Provider,
                SealInspector,
                BaselineStore,
                PresetStore,
                Gate,
                Time,
                audit: message =>
                {
                    if (auditAvailable)
                    {
                        Audits.Add(message);
                    }

                    return auditAvailable;
                },
                trace: Traces.Add) { PreviousFanSessionUnsafe = unsafeFan };
        }

        public PowerTransactionState Seal
        {
            get => SealInspector.State;
            init => SealInspector.State = value;
        }

        public PowerLimitSnapshot? Current
        {
            get => Provider.Current;
            init => Provider.Current = value ?? new PowerLimitSnapshot(45.0, 54.0, 50.0, TestData.At);
        }

        /// <summary>固件基线；<c>null</c> = 缺失。</summary>
        public PowerLimitTriple? Baseline
        {
            get => BaselineStore.Baseline;
            init => BaselineStore.Baseline = value;
        }

        public bool HasBaseline
        {
            get => BaselineStore.Baseline is not null;
            init => BaselineStore.Baseline = value
                ? new PowerLimitTriple(54.0, 65.0, 54.0)
                : null;
        }

        public PowerPresetRecord? ExistingRecord
        {
            get => PresetStore.Record;
            init => PresetStore.Record = value;
        }

        /// <summary>强制偏好读取结论（默认按 <see cref="ExistingRecord"/> 推断 Ok / Missing）。</summary>
        public PowerPresetReadStatus? ReadStatus
        {
            init => PresetStore.Status = value;
        }

        /// <summary>门返回的结论（默认 <c>Ok</c> 且无读回，与自动恢复的"写入已提交"同形）。</summary>
        public ApplyOutcome GateOutcome
        {
            init => Gate.Outcome = value;
        }

        public FakeProvider Provider { get; } = new();

        public FakeSealInspector SealInspector { get; } = new();

        public FakeBaselineStore BaselineStore { get; } = new();

        public FakePresetStore PresetStore { get; } = new();

        public RecordingGate Gate { get; }

        public FakeTimeProvider Time { get; } = new(TestData.At);

        public List<string> Audits { get; } = new();

        /// <summary>诊断行（审计落盘失败时唯一留痕的地方，N10）。</summary>
        public List<string> Traces { get; } = new();

        public PowerPresetAutoRestore Restore { get; }
    }

    /// <summary>可配四态的 seal inspector。</summary>
    private sealed class FakeSealInspector : IPowerSealInspector
    {
        public PowerTransactionState State { get; set; } = PowerTransactionState.Absent;

        public PowerSealSnapshot Read() => new(State, null);
    }

    /// <summary>内存基线 store：记录捕获调用与捕获值。</summary>
    private sealed class FakeBaselineStore : IPowerBaselineStore
    {
        public PowerLimitTriple? Baseline { get; set; }

        public int CaptureCalls { get; private set; }

        public PowerLimitTriple? Captured { get; private set; }

        public bool TryRead(out PowerLimitTriple baseline)
        {
            if (Baseline is { } value)
            {
                baseline = value;
                return true;
            }

            baseline = default;
            return false;
        }

        public bool TryCaptureOnce(PowerLimitTriple baseline, DateTimeOffset at)
        {
            CaptureCalls++;
            Captured = baseline;
            return true;
        }

        public bool IsTrusted => true;
    }

    /// <summary>内存偏好 store（记录写入次数：自动恢复必须一次都不写）。</summary>
    private sealed class FakePresetStore : IPowerPresetStore
    {
        public PowerPresetRecord? Record { get; set; }

        /// <summary>强制读取结论（用于"读不出来"与"内容非法"两条跳过路径）。</summary>
        public PowerPresetReadStatus? Status { get; set; }

        public int Writes { get; private set; }

        public PowerPresetReadResult Read()
        {
            if (Status is { } forced)
            {
                return new PowerPresetReadResult(forced, Record: null);
            }

            return Record is { } record
                ? new PowerPresetReadResult(PowerPresetReadStatus.Ok, record)
                : new PowerPresetReadResult(PowerPresetReadStatus.Missing, null);
        }

        public PowerPresetRecord? TryRead() => Read().Record;

        public bool TryWrite(PowerPresetRecord record)
        {
            Writes++;
            Record = record;
            return true;
        }
    }

    /// <summary>假适配器：当前值可配。</summary>
    private sealed class FakeProvider : IPowerLimitProvider
    {
        public PowerLimitSnapshot Current { get; set; } =
            new(45.0, 54.0, 50.0, TestData.At);

        public int ReadCalls { get; private set; }

        public Task<PowerLimitInfo> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new PowerLimitInfo(true, 30.0, 70.0, "fake"));

        public Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct)
        {
            ReadCalls++;
            return Task.FromResult(Current);
        }

        public Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct) =>
            Task.FromResult(new PowerApplyResult(
                ErrorCode.Ok, null, null, null, null, TestData.At));

        public Task<ErrorCode> RestoreAsync(CancellationToken ct) => Task.FromResult(ErrorCode.Ok);
    }

    /// <summary>
    /// 记录型门（不接真实 Service：自动恢复的闸判定已由 Service 用例钉死，
    /// 这里只需要回答"第 4 步有没有发生、用什么参数"）。
    /// </summary>
    /// <remarks>
    /// 两条路径分开记：自定义走目标三元组重载，档位走档位名重载；<see cref="UsesCustomPath"/>
    /// 让"该走哪条"的断言不必依赖参数为 <c>null</c> 这种间接证据。
    /// </remarks>
    private sealed class RecordingGate : IPowerApplyGate
    {
        public int Applies { get; private set; }

        public bool UsesCustomPath { get; private set; }

        public PowerLimitTarget? LastTarget { get; private set; }

        public string? LastPresetName { get; private set; }

        public bool LastUserConfirmed { get; private set; }

        public bool LastPersistPreference { get; private set; }

        /// <summary>最近一次 Apply 的写后校验档（2026-11-25：开机恢复必须传 Startup）。</summary>
        public PowerVerifyProfile? LastVerify { get; private set; }

        /// <summary>门的结论；默认 <c>Ok</c>（与"写入已提交、无读回"同形）。</summary>
        public ApplyOutcome Outcome { get; set; } = new(ErrorCode.Ok, null, null, TestData.At);

        public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, CancellationToken ct) =>
            ApplyAsync(target, userConfirmed: false, ct);

        public Task<ApplyOutcome> ApplyAsync(PowerLimitTarget target, bool userConfirmed, CancellationToken ct) =>
            ApplyAsync(target, userConfirmed, persistPreference: true, ct);

        public Task<ApplyOutcome> ApplyAsync(
            PowerLimitTarget target,
            bool userConfirmed,
            bool persistPreference,
            CancellationToken ct)
        {
            Applies++;
            UsesCustomPath = true;
            LastTarget = target;
            LastPresetName = null;
            LastUserConfirmed = userConfirmed;
            LastPersistPreference = persistPreference;
            return Task.FromResult(Outcome);
        }

        public Task<ApplyOutcome> ApplyAsync(string? presetName, bool userConfirmed, bool? autoApplyOnBoot, CancellationToken ct) =>
            ApplyAsync(presetName, userConfirmed, autoApplyOnBoot, persistPreference: true, ct);

        public Task<ApplyOutcome> ApplyAsync(
            string? presetName,
            bool userConfirmed,
            bool? autoApplyOnBoot,
            bool persistPreference,
            CancellationToken ct)
        {
            Applies++;
            UsesCustomPath = false;
            LastPresetName = presetName;
            LastTarget = null;
            LastUserConfirmed = userConfirmed;
            LastPersistPreference = persistPreference;
            return Task.FromResult(Outcome);
        }

        // 校验档重载（2026-11-25）：开机恢复必须传 Startup，旧签名一律等价 Full。
        public Task<ApplyOutcome> ApplyAsync(
            PowerLimitTarget target,
            bool userConfirmed,
            bool persistPreference,
            PowerVerifyProfile verify,
            CancellationToken ct)
        {
            LastVerify = verify;
            return ApplyAsync(target, userConfirmed, persistPreference, ct);
        }

        public Task<ApplyOutcome> ApplyAsync(
            string? presetName,
            bool userConfirmed,
            bool? autoApplyOnBoot,
            bool persistPreference,
            PowerVerifyProfile verify,
            CancellationToken ct)
        {
            LastVerify = verify;
            return ApplyAsync(presetName, userConfirmed, autoApplyOnBoot, persistPreference, ct);
        }

        public Task<ErrorCode> RestoreAsync(CancellationToken ct) => Task.FromResult(ErrorCode.Ok);
    }
}

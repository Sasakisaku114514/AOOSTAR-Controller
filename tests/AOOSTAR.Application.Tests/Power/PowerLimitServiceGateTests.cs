using AOOSTAR.Application.Power;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Power;

/// <summary>
/// 双闸（温度 + 确认，SDS v1.2 §8.8）、lock 审计（§8.5）与档位偏好持久化（§8.6）的
/// Service 层用例（计划 v0.6 §3 的 P 系列）。每条拒绝路径都断言"适配器零调用"——
/// 码对了但写下去了，是更严重的事故。
/// </summary>
public sealed class PowerLimitServiceGateTests
{
    // 假件当前值（STAPM/FAST/SLOW 顺序与 PowerLimitSnapshot 一致）：45 / 54 / 50。
    private const double CurrentStapm = 45.0;
    private const double CurrentFast = 54.0;
    private const double CurrentSlow = 50.0;

    [Theory]
    [InlineData(false, 30, 30, 30, false)]
    [InlineData(true, 45, 54, 50, false)]
    [InlineData(true, 30, 55, 50, false)]
    [InlineData(true, 30, 54, 51, false)]
    [InlineData(true, 46, 50, 48, false)]
    [InlineData(true, 30, 40, 35, true)]
    public async Task ReductionRequiresConsentAndNeverPersists(bool confirmed, double a, double f, double s, bool allowed)
    {
        var harness = new GateHarness();
        var result = await harness.Service.ApplyAsync(new PowerLimitTarget(a, f, s), confirmed,
            persistPreference: true, PowerVerifyProfile.ReductionOnly, CancellationToken.None);
        Assert.Equal(allowed, result.IsApplied);
        Assert.Equal(allowed ? 1 : 0, harness.Provider.ApplyCalls);
        Assert.Null(harness.PresetStore.Record);
    }

    // P6b 的三套值（M10-4 九数）：当前=安静 30/35/40、固件基线=性能 45/54/65、目标=平衡 40/45/54。
    // （构造序 STAPM/SLOW/FAST；PowerLimitSnapshot/PowerLimitTarget 是 (STAPM, FAST, SLOW)。）
    private const double QuietStapm = 30.0;
    private const double QuietFast = 40.0;
    private const double QuietSlow = 35.0;
    private const double PerformanceStapm = 45.0;
    private const double PerformanceFast = 65.0;
    private const double PerformanceSlow = 54.0;

    // ─────────────────────────────────────────────── P1 未知档位名

    [Fact]
    public async Task 未知档位名被拒绝且零读零写()
    {
        var harness = new GateHarness();

        var outcome = await harness.Service.ApplyAsync("gaming", userConfirmed: true, autoApplyOnBoot: null, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonUnknownPreset, outcome.Reason);
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    // ─────────────────────────────────────────────── P2 / P8 纯降额

    [Fact]
    public async Task 纯降额在高温下也放行且不读温度()
    {
        // P2：温度闸的存在理由是"高温不许再加功耗"，纯降额不可能加热——90 ℃ 也放行，
        // 且温度源一次都不被读（读了说明"任一分量高于当前值"的判据写反了）。
        var harness = new GateHarness { Temperature = 90.0 };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Quiet, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.True(outcome.IsApplied);
        Assert.Equal(0, harness.TemperatureReads);
    }

    [Fact]
    public async Task 纯降额未确认也放行且基线缺失不影响()
    {
        // P8（+ P1-3 收窄的落点）：基线缺失时纯降额仍放行——否则 ACL 收紧失败的机器上
        // "每次降档都弹框"，用户没有出路。
        var harness = new GateHarness { HasBaseline = false, Temperature = 90.0 };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Quiet, userConfirmed: false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.True(outcome.IsApplied);
    }

    // ─────────────────────────────────────────────── P3 / P4 / P5 温度闸

    [Fact]
    public async Task 上浮且温度超阈值被拒绝()
    {
        var harness = new GateHarness { Temperature = 86.0 };

        var outcome = await harness.Service.ApplyAsync(
            PowerPreset.Performance, userConfirmed: true, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonTemperatureGate, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
        Assert.Equal(1, harness.TemperatureReads);
    }

    [Fact]
    public async Task 上浮且温度恰为阈值时放行()
    {
        // P4 边界：判据是严格大于（>85 拒绝），85.0 放行。温度源只读一次（"任一分量高于当前值才读"）。
        var harness = new GateHarness
        {
            Temperature = PowerPreset.UpshiftTemperatureLimitC,
            Baseline = new PowerLimitTriple(PerformanceStapm, PerformanceFast, PerformanceSlow),
        };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Performance, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.True(outcome.IsApplied);
        Assert.Equal(1, harness.TemperatureReads);
    }

    [Fact]
    public async Task 上浮且温度不可用被拒绝()
    {
        // P5 fail-closed：读不到 ≠ 放行。
        var harness = new GateHarness { Temperature = null };

        var outcome = await harness.Service.ApplyAsync(
            PowerPreset.Performance, userConfirmed: true, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonTemperatureGateUnavailable, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    // ─────────────────────────────────────────────── P6 / P6b / P7 确认闸

    [Fact]
    public async Task 上浮且基线缺失且未确认被拒绝()
    {
        // P6：无法证明非上浮（基线缺失）→ 必须确认。
        var harness = new GateHarness { HasBaseline = false, Temperature = 60.0 };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Performance, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonConfirmationRequired, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 上浮超可信基线且未确认被拒绝()
    {
        // P2-2：第 3 格（上浮 + 基线可读可信 + 存在分量 > 基线 + 0.5）此前无用例——
        // 两条 confirmation-required 用例都是 HasBaseline=false，"基线在但被超"这条最常见路径没被钉住。
        var harness = new GateHarness { Temperature = 60.0 };

        // 目标 FAST=68 > 基线 65 + 0.5 ⇒ 超出厂商设定；未确认 → 拒绝。
        var outcome = await harness.Service.ApplyAsync(
            new PowerLimitTarget(45.0, 68.0, 60.0), userConfirmed: false, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonConfirmationRequired, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 当前低于固件基线时升到基线内不需确认()
    {
        // P6b（计划 v0.6 P1-7，M10-4 九数）：当前=安静 30/35/40、固件=性能 45/54/65、目标=平衡 40/45/54、
        // 未确认。相对当前是上浮（必须显式给 ≤85 ℃ 的温度），但相对固件仍是降额 → 放行。
        // 这是杀死"确认闸参照当前值"变异的唯一用例。
        var harness = new GateHarness
        {
            Current = new PowerLimitSnapshot(QuietStapm, QuietFast, QuietSlow, TestData.At),
            Baseline = new PowerLimitTriple(PerformanceStapm, PerformanceFast, PerformanceSlow),
            Temperature = 60.0,
        };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Balanced, userConfirmed: false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.True(outcome.IsApplied);
    }

    [Fact]
    public async Task 上浮且已确认时放行()
    {
        // P7：基线缺失 + 用户显式确认 → 放行（确认是用户的决定，不是系统的豁免）。
        var harness = new GateHarness { HasBaseline = false, Temperature = 60.0 };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Performance, userConfirmed: true, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.True(outcome.IsApplied);
        Assert.Equal(1, harness.Provider.ApplyCalls);
    }

    // ─────────────────────────────────────────────── P18 power.apply 受双闸

    [Fact]
    public async Task 原始三元组入口同样受确认闸约束()
    {
        // P18（计划变异 5）：闸必须挂在 target 重载上——只挂 preset 重载等于把 grill #3 绕过去。
        // 目标 = 性能档（M10-4：stapm 45 / fast 65 / slow 54），相对当前 45/54/50 是上浮。
        var harness = new GateHarness { HasBaseline = false, Temperature = 60.0 };
        var target = new PowerLimitTarget(45.0, 65.0, 54.0);

        var outcome = await harness.Service.ApplyAsync(target, userConfirmed: false, CancellationToken.None);

        Assert.Equal(ErrorCode.OutOfRange, outcome.Code);
        Assert.Equal(PowerLimitService.ReasonConfirmationRequired, outcome.Reason);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    // ─────────────────────────────────────────────── P15 lock 审计

    [Fact]
    public async Task 取锁失败时审计缺失原因()
    {
        var harness = new GateHarness { LockAvailable = false };

        var outcome = await harness.Service.ApplyAsync(PowerPreset.Quiet, CancellationToken.None);

        Assert.Equal(ErrorCode.NotSupported, outcome.Code);
        Assert.Contains(harness.Audits, a => a.StartsWith("power-lock:missing:held", StringComparison.Ordinal));
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 成功取锁时审计获取事件()
    {
        var harness = new GateHarness { Temperature = 60.0 };

        await harness.Service.ApplyAsync(PowerPreset.Quiet, CancellationToken.None);

        Assert.Contains("power-lock:acquired", harness.Audits);
    }

    // ─────────────────────────────────────────────── P16 偏好写时机

    [Fact]
    public async Task 硬件写失败时档位偏好不更新()
    {
        // P16（计划变异 4）：先写文件后写硬件的顺序会把"文件说有、硬件没有"变成常态。
        var harness = new GateHarness
        {
            Temperature = 60.0,
            ExistingRecord = new PowerPresetRecord("balanced", AutoApplyOnBoot: true, TestData.At),
        };
        harness.Provider.ApplyCode = ErrorCode.WriteVerifyFailed;

        var outcome = await harness.Service.ApplyAsync("performance", userConfirmed: true, autoApplyOnBoot: null, CancellationToken.None);

        Assert.NotEqual(ErrorCode.Ok, outcome.Code);
        var record = harness.PresetStore.Record;
        Assert.NotNull(record);
        Assert.Equal("balanced", record!.Preset);
    }

    [Fact]
    public async Task 硬件写成功后档位偏好才更新()
    {
        // §8.6 写时机：文件说有、硬件没有，比反过来危险——所以必须在 IsApplied 之后落盘。
        var harness = new GateHarness
        {
            Temperature = 60.0,
            ExistingRecord = new PowerPresetRecord("quiet", AutoApplyOnBoot: false, TestData.At),
        };

        var outcome = await harness.Service.ApplyAsync("balanced", userConfirmed: false, autoApplyOnBoot: null, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        var record = harness.PresetStore.Record;
        Assert.NotNull(record);
        Assert.Equal("balanced", record!.Preset);

        // 请求没给 autoApplyOnBoot → 沿用文件里的旧值（false），不是缺省 true 把用户的开关顶掉。
        Assert.False(record.AutoApplyOnBoot);
    }

    [Fact]
    public async Task 硬件失败时开关偏好仍立即更新()
    {
        // §8.6 例外（P1-4）：autoApplyOnBoot 是用户偏好，与硬件结果解耦——
        // 硬件失败时档位名保持旧值，但开关必须写进去（安全偏好 fail-open）。
        var harness = new GateHarness
        {
            Temperature = 60.0,
            ExistingRecord = new PowerPresetRecord("balanced", AutoApplyOnBoot: true, TestData.At),
        };
        harness.Provider.ApplyCode = ErrorCode.WriteVerifyFailed;

        var outcome = await harness.Service.ApplyAsync("performance", userConfirmed: true, autoApplyOnBoot: false, CancellationToken.None);

        Assert.NotEqual(ErrorCode.Ok, outcome.Code);
        var record = harness.PresetStore.Record;
        Assert.NotNull(record);
        Assert.Equal("balanced", record!.Preset);
        Assert.False(record.AutoApplyOnBoot);
    }

    // ─────────────────────────────────────────────── U6 settings-only

    [Fact]
    public async Task BootPreferenceCanBeReenabledWithoutWritingHardware()
    {
        var harness = new GateHarness();
        Assert.True(harness.PresetStore.Read().BootPreference);
        foreach (var enabled in new[] { false, true, false, true })
        {
            var result = await harness.Service.ApplyAsync(presetName: null, userConfirmed: false, autoApplyOnBoot: enabled, CancellationToken.None);
            Assert.Equal(ErrorCode.Ok, result.Code);
            Assert.Equal(enabled, harness.PresetStore.Read().BootPreference);
            Assert.Null(harness.PresetStore.Record!.Preset);
            Assert.Null(harness.PresetStore.Record!.Custom);
        }
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task BootPreferenceSaveFailureLeavesExistingSettingIntact()
    {
        var harness = new GateHarness
        {
            FailPreferenceWrites = true,
            ExistingRecord = new PowerPresetRecord("quiet", false, TestData.At)
        };
        var result = await harness.Service.ApplyAsync(presetName: null, userConfirmed: false, autoApplyOnBoot: true, CancellationToken.None);
        Assert.Equal(ErrorCode.Internal, result.Code);
        Assert.False(harness.PresetStore.Read().BootPreference);
        Assert.Equal("quiet", harness.PresetStore.Record!.Preset);
        Assert.Equal(0, harness.Provider.ApplyCalls);
    }

    [Fact]
    public async Task 只改开关时不碰硬件且偏好已更新()
    {
        // U6（SDS §5 A 类）：省略 preset → 零 Send、返回 Ok、偏好已更新、档位名保持旧值。
        var harness = new GateHarness
        {
            ExistingRecord = new PowerPresetRecord("balanced", AutoApplyOnBoot: true, TestData.At),
        };

        var outcome = await harness.Service.ApplyAsync(null, userConfirmed: false, autoApplyOnBoot: false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Null(outcome.Result);
        Assert.Equal(0, harness.Provider.ReadCalls);
        Assert.Equal(0, harness.Provider.ApplyCalls);

        var record = harness.PresetStore.Record;
        Assert.NotNull(record);
        Assert.Equal("balanced", record!.Preset);
        Assert.False(record.AutoApplyOnBoot);
    }

    // ─────────────────────────────────────────────── 自定义三元组的偏好（2026-11-06 设计 §3 / §7.2）

    [Fact]
    public async Task 自定义成功后记录三元组且记录仍可读()
    {
        // §3.1 的自毁形态：写成 Preset + Custom 并存 → 下一拍读成非法 → 开关一起丢。
        // 这条用"TryRead 非 null"直接钉住并存。
        var harness = new GateHarness();

        var outcome = await harness.Service
            .ApplyAsync(new PowerLimitTarget(45, 45, 45), userConfirmed: false, CancellationToken.None);

        Assert.True(outcome.IsApplied);

        var record = harness.PresetStore.TryRead();
        Assert.NotNull(record);
        Assert.Null(record!.Preset);
        Assert.Equal(new PowerLimitTriple(45.0, 45.0, 45.0), record.Custom);

        // 没有旧记录时开关按缺省 true（§8.6 读取规则）。
        Assert.True(record.AutoApplyOnBoot);
    }

    [Fact]
    public async Task 自定义部分目标成功时降为settings_only()
    {
        // 部分目标无法描述现场：保留旧三元组会在下次开机把用户刚改的分量覆盖回去。
        var harness = new GateHarness
        {
            ExistingRecord = new PowerPresetRecord(
                Preset: null,
                AutoApplyOnBoot: false,
                TestData.At,
                Custom: new PowerLimitTriple(45.0, 45.0, 45.0)),
        };

        var outcome = await harness.Service
            .ApplyAsync(new PowerLimitTarget(30, null, null), CancellationToken.None);

        Assert.True(outcome.IsApplied);

        var record = harness.PresetStore.TryRead();
        Assert.NotNull(record);
        Assert.Null(record!.Preset);
        Assert.Null(record.Custom);

        // 开关沿用旧值：这次请求没提开关，不该把它顶回缺省 true。
        Assert.False(record.AutoApplyOnBoot);
    }

    [Fact]
    public async Task 档位成功后清空自定义()
    {
        // 最后生效者胜：档位写成功之后，开机恢复的目标是档位，不是上一组自定义值。
        var harness = new GateHarness
        {
            ExistingRecord = new PowerPresetRecord(
                Preset: null,
                AutoApplyOnBoot: true,
                TestData.At,
                Custom: new PowerLimitTriple(45.0, 45.0, 45.0)),
        };

        var outcome = await harness.Service
            .ApplyAsync("balanced", userConfirmed: false, autoApplyOnBoot: null, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);

        var record = harness.PresetStore.TryRead();
        Assert.NotNull(record);
        Assert.Equal("balanced", record!.Preset);
        Assert.Null(record.Custom);
        Assert.True(record.AutoApplyOnBoot);
    }

    [Fact]
    public async Task 只改开关时保留自定义()
    {
        var harness = new GateHarness
        {
            ExistingRecord = new PowerPresetRecord(
                Preset: null,
                AutoApplyOnBoot: true,
                TestData.At,
                Custom: new PowerLimitTriple(45.0, 45.0, 45.0)),
        };

        var outcome = await harness.Service
            .ApplyAsync(null, userConfirmed: false, autoApplyOnBoot: false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);

        var record = harness.PresetStore.TryRead();
        Assert.NotNull(record);
        Assert.Null(record!.Preset);
        Assert.Equal(new PowerLimitTriple(45.0, 45.0, 45.0), record.Custom);
        Assert.False(record.AutoApplyOnBoot);
    }

    [Fact]
    public async Task 不持久化时记录逐字段不变()
    {
        // 开机恢复路径（persistPreference:false）：一次写都不许发生，连 UpdatedAt 都不许刷新。
        // 时钟先推进一分钟：任何一次写都会让 UpdatedAt 变掉，断言不必依赖"写了几次"。
        var existing = new PowerPresetRecord(
            Preset: null,
            AutoApplyOnBoot: true,
            TestData.At,
            Custom: new PowerLimitTriple(45.0, 45.0, 45.0));
        var harness = new GateHarness { ExistingRecord = existing };
        harness.Time.SetUtcNow(TestData.At.AddMinutes(1));

        var outcome = await harness.Service.ApplyAsync(
            new PowerLimitTarget(40, 45, 45),
            userConfirmed: false,
            persistPreference: false,
            CancellationToken.None);

        Assert.True(outcome.IsApplied);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Equal(existing, harness.PresetStore.Record);
    }

    [Fact]
    public async Task 档位不持久化时也不写盘()
    {
        var existing = new PowerPresetRecord("quiet", AutoApplyOnBoot: true, TestData.At);
        var harness = new GateHarness { ExistingRecord = existing };
        harness.Time.SetUtcNow(TestData.At.AddMinutes(1));

        var outcome = await harness.Service.ApplyAsync(
            "balanced",
            userConfirmed: false,
            autoApplyOnBoot: null,
            persistPreference: false,
            CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Equal(existing, harness.PresetStore.Record);
    }

    [Fact]
    public async Task 偏好写失败时仍按硬件结论返回并留审计()
    {
        // 偏好丢失只影响"下次开机恢复到哪一组"：让它把一次成功的硬件写入伪装成失败，
        // 用户会反复重试，而每次都真的写成功了。
        var harness = new GateHarness { FailPreferenceWrites = true };

        var outcome = await harness.Service
            .ApplyAsync(new PowerLimitTarget(45, 45, 45), CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.True(outcome.IsApplied);
        Assert.Contains(PowerLimitService.AuditPresetStoreWriteFailed, harness.Audits);
    }

    [Fact]
    public async Task 自定义写失败时偏好逐字段不变()
    {
        // 硬件没写成功就不能改恢复目标：否则下次开机会去恢复一个"从未生效过"的三元组。
        var existing = new PowerPresetRecord(
            Preset: null,
            AutoApplyOnBoot: true,
            TestData.At,
            Custom: new PowerLimitTriple(45.0, 45.0, 45.0));
        var harness = new GateHarness { ExistingRecord = existing };
        harness.Provider.ApplyCode = ErrorCode.WriteVerifyFailed;

        // 时钟推进一分钟：任何一次写都会让 UpdatedAt 变掉，断言不必依赖"写了几次"。
        harness.Time.SetUtcNow(TestData.At.AddMinutes(1));

        var outcome = await harness.Service
            .ApplyAsync(new PowerLimitTarget(40, 45, 45), CancellationToken.None);

        Assert.False(outcome.IsApplied);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Equal(existing, harness.PresetStore.Record);
    }

    [Fact]
    public async Task 只改开关且不持久化时零写()
    {
        var existing = new PowerPresetRecord("balanced", AutoApplyOnBoot: true, TestData.At);
        var harness = new GateHarness { ExistingRecord = existing };
        harness.Time.SetUtcNow(TestData.At.AddMinutes(1));

        var outcome = await harness.Service.ApplyAsync(
            presetName: null,
            userConfirmed: false,
            autoApplyOnBoot: false,
            persistPreference: false,
            CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Equal(existing, harness.PresetStore.Record);
    }

    // ─────────────────────────────────────────────── 读取四态对写路径的影响（审核 P2-3）

    [Fact]
    public async Task 偏好读不出时放弃本次写并留审计()
    {
        // 读不出来 ≠ 没记录：用缺省值拼一条写下去会把用户关掉的自动恢复静默打开。
        var harness = new GateHarness
        {
            ExistingRecord = new PowerPresetRecord("balanced", AutoApplyOnBoot: false, TestData.At),
            ReadStatus = PowerPresetReadStatus.Unreadable,
        };

        var outcome = await harness.Service
            .ApplyAsync(null, userConfirmed: false, autoApplyOnBoot: true, CancellationToken.None);

        Assert.Equal(ErrorCode.Internal, outcome.Code);
        Assert.Equal(0, harness.PresetStore.Writes);
        Assert.Contains(PowerLimitService.AuditPresetStoreUnreadable, harness.Audits);
        Assert.DoesNotContain(PowerLimitService.AuditPresetStoreWriteFailed, harness.Audits);
    }

    [Fact]
    public async Task 偏好内容非法时被新记录覆盖并留审计()
    {
        // 不覆盖 = 用户永远存不进偏好（每次写都读到同一份坏文件）。覆盖是唯一出路，但要留痕。
        var harness = new GateHarness { ReadStatus = PowerPresetReadStatus.Invalid };

        var outcome = await harness.Service
            .ApplyAsync(null, userConfirmed: false, autoApplyOnBoot: false, CancellationToken.None);

        Assert.Equal(ErrorCode.Ok, outcome.Code);
        Assert.Equal(1, harness.PresetStore.Writes);
        Assert.Contains(PowerLimitService.AuditPresetStoreInvalidReplaced, harness.Audits);

        // 读结论仍被固定为 Invalid（假件的强制位没清），所以直接看落点记录本身。
        var record = harness.PresetStore.Record;
        Assert.NotNull(record);
        Assert.False(record!.AutoApplyOnBoot);
        Assert.Null(record.Preset);
    }

    // ─────────────────────────────────────────────── 装配

    /// <summary>Service + 全套假件。默认当前值 45/54/50、基线 54/65/54（可信）、温度不装配。</summary>
    private sealed class GateHarness
    {
        public GateHarness()
        {
            Assert.True(PowerDefaults.TryResolve("G-FLIP", "1.28", 0x1A, 0x24, out var defaults));
            Service = new PowerLimitService(
                Provider,
                Lock,
                Status,
                defaults!,
                Time,
                vendorLockWait: null,
                audit: Audits.Add,
                temperatureSource: TemperatureSource,
                baselineStore: BaselineStore,
                presetStore: PresetStore);
        }

        /// <summary>温度闸读数；<c>null</c> = 读不到。每读一次 <see cref="TemperatureReads"/> 加一。</summary>
        public double? Temperature
        {
            get => TemperatureSource.Value;
            init => TemperatureSource.Value = value;
        }

        public CountingTemperatureSource TemperatureSource { get; } = new();

        public int TemperatureReads => TemperatureSource.Reads;

        /// <summary>固件基线；<c>null</c> = 缺失（确认闸按"无法证明"处理）。</summary>
        public PowerLimitTriple? Baseline
        {
            get => BaselineStore.Baseline;
            init => BaselineStore.Baseline = value;
        }

    public bool HasBaseline
    {
        get => BaselineStore.Baseline is not null;
        init => BaselineStore.Baseline = value
            ? new PowerLimitTriple(45.0, 65.0, 54.0)
            : null;
    }

        /// <summary>假件的当前值（默认 45/54/50）。</summary>
        public PowerLimitSnapshot? Current
        {
            get => Provider.Current;
            init => Provider.Current = value ?? new PowerLimitSnapshot(CurrentStapm, CurrentFast, CurrentSlow, TestData.At);
        }

        /// <summary>预置的偏好记录；<c>null</c> = 无记录。</summary>
        public PowerPresetRecord? ExistingRecord
        {
            get => PresetStore.Record;
            init => PresetStore.Record = value;
        }

        /// <summary>让偏好写盘失败（验证"硬件成功 + 偏好失败"仍按硬件结论返回）。</summary>
        public bool FailPreferenceWrites
        {
            get => PresetStore.FailWrites;
            init => PresetStore.FailWrites = value;
        }

        /// <summary>强制偏好读取结论（不设 = 按 <see cref="ExistingRecord"/> 推断 Ok / Missing）。</summary>
        public PowerPresetReadStatus? ReadStatus
        {
            init => PresetStore.Status = value;
        }

        public FakeProvider Provider { get; } = new();

        public FakeBaselineStore BaselineStore { get; } = new()
        {
            Baseline = new PowerLimitTriple(45.0, 65.0, 54.0),
        };

        public FakePresetStore PresetStore { get; } = new();

        public FakeLock Lock { get; } = new();

        public FakePowerStatus Status { get; } = new();

        public FakeTimeProvider Time { get; } = new(TestData.At);

        public List<string> Audits { get; } = new();

        public bool LockAvailable
        {
            get => Lock.Available;
            init => Lock.Available = value;
        }

        public PowerLimitService Service { get; }
    }

    /// <summary>可计数的温度源：值可变，读一次计一次（"纯降额不读温度"的断言落点）。</summary>
    private sealed class CountingTemperatureSource : IPowerTemperatureSource
    {
        public double? Value { get; set; }

        public int Reads { get; private set; }

        public double? TryReadFreshPackageC()
        {
            Reads++;
            return Value;
        }
    }

    /// <summary>内存基线 store：IsTrusted 恒 true（ACL 路径在 Adapters 工程测）。</summary>
    private sealed class FakeBaselineStore : IPowerBaselineStore
    {
        public PowerLimitTriple? Baseline { get; set; }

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

        public bool TryCaptureOnce(PowerLimitTriple baseline, DateTimeOffset at) => false;

        public bool IsTrusted => true;
    }

    /// <summary>内存偏好 store：单条记录（测试只关心"最后一次写"）。</summary>
    /// <remarks>
    /// <see cref="Read"/> 复刻真实存储的互斥校验（设计 §2.1）：<c>Preset</c> 与 <c>Custom</c>
    /// 并存时返回 <c>null</c>。不这样做，"并存自毁"在内存假件上永远看不出来——
    /// 假件比真件宽松时，用例只能证明假件写得进去。
    /// </remarks>
    private sealed class FakePresetStore : IPowerPresetStore
    {
        public PowerPresetRecord? Record { get; set; }

        public bool FailWrites { get; set; }

        /// <summary>强制读取结论（默认由 <see cref="Record"/> 推断 Ok / Missing；用于模拟读不出 / 内容非法）。</summary>
        public PowerPresetReadStatus? Status { get; set; }

        /// <summary>写调用次数（不持久化路径必须为 0）。</summary>
        public int Writes { get; private set; }

        public PowerPresetReadResult Read()
        {
            if (Status is { } forced)
            {
                return new PowerPresetReadResult(forced, Record: null);
            }

            if (Record is { Preset: not null, Custom: not null })
            {
                return new PowerPresetReadResult(PowerPresetReadStatus.Invalid, null);
            }

            return Record is { } record
                ? new PowerPresetReadResult(PowerPresetReadStatus.Ok, record)
                : new PowerPresetReadResult(PowerPresetReadStatus.Missing, null);
        }

        public PowerPresetRecord? TryRead() => Read().Record;

        public bool TryWrite(PowerPresetRecord record)
        {
            Writes++;

            if (FailWrites)
            {
                return false;
            }

            Record = record;
            return true;
        }
    }

    /// <summary>假适配器：当前值可配（默认 45/54/50），结果码可注入。</summary>
    private sealed class FakeProvider : IPowerLimitProvider
    {
        public PowerLimitSnapshot Current { get; set; } =
            new(CurrentStapm, CurrentFast, CurrentSlow, TestData.At);

        public ErrorCode ApplyCode { get; set; } = ErrorCode.Ok;

        public int ReadCalls { get; private set; }

        public int ApplyCalls { get; private set; }

        public Task<PowerLimitInfo> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new PowerLimitInfo(true, 30.0, 70.0, "fake"));

        public Task<PowerLimitSnapshot> ReadAsync(CancellationToken ct)
        {
            ReadCalls++;
            return Task.FromResult(Current);
        }

        public Task<PowerApplyResult> ApplyAsync(PowerLimitTarget target, CancellationToken ct)
        {
            ApplyCalls++;
            return Task.FromResult(new PowerApplyResult(
                ApplyCode,
                Readback1s: 44.0,
                Readback10s: 44.0,
                Readback60s: 44.0,
                SteadyPackagePowerW: null,
                AppliedAt: TestData.At));
        }

        public Task<ErrorCode> RestoreAsync(CancellationToken ct) => Task.FromResult(ErrorCode.Ok);
    }

    /// <summary>假锁（与 PowerLimitServiceTests 同型）。</summary>
    private sealed class FakeLock : IVendorToolLock
    {
        private bool _held;

        public bool Available { get; set; } = true;

        public string? UnavailableReason => null;

        public string Name => "fake-lock";

        public bool WasAbandoned => false;

        public bool TryAcquire(TimeSpan timeout)
        {
            if (!Available || _held)
            {
                return false;
            }

            _held = true;
            return true;
        }

        public bool TryRelease()
        {
            if (!_held)
            {
                return false;
            }

            _held = false;
            return true;
        }

        public void Dispose()
        {
            _held = false;
        }
    }

    /// <summary>假供电状态：默认 AC 在线。</summary>
    private sealed class FakePowerStatus : ISystemPowerStatus
    {
        public int AcLineStatus { get; set; } = 1;
    }
}

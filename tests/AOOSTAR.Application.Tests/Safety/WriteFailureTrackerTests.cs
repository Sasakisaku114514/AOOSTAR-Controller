using AOOSTAR.Application.Safety;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Safety;

/// <summary>
/// 写失败滑窗的计数口径（SDS §3.3 规则 5、§6.5）。
/// <para>
/// 计入口径与触发语义是这里的全部：只有「已经下发到硬件但结果不明」的两个码计入；
/// <c>DeviceBusy</c> 之类的"没写进去"既不计数也不清零。触发后必须自动清零，
/// 否则下一拍会重复投递同一个事件。
/// </para>
/// </summary>
public sealed class WriteFailureTrackerTests
{
    [Fact]
    public void 三次读回校验失败触发()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        Assert.False(tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed));
        Assert.False(tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed));
        Assert.True(tracker.Record(TestData.At.AddSeconds(2), ErrorCode.WriteVerifyFailed));
    }

    [Fact]
    public void 两次读回校验失败不触发()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        var tripped = tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed);

        Assert.False(tripped);
        Assert.Equal(2, tracker.FailureCount);
    }

    [Fact]
    public void 三次读回不一致同样触发()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        tracker.Record(TestData.At, ErrorCode.ReadbackMismatch);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.ReadbackMismatch);

        Assert.True(tracker.Record(TestData.At.AddSeconds(2), ErrorCode.ReadbackMismatch));
    }

    [Fact]
    public void 两种计入码混合累计()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.ReadbackMismatch);

        Assert.True(tracker.Record(TestData.At.AddSeconds(2), ErrorCode.WriteVerifyFailed));
    }

    [Fact]
    public void DeviceBusy连发一百次也不触发()
    {
        // 这是本文件最重要的一条：设备门超时/被回退抢占不是写失败。
        // 若计入，一次正常的温度回退期间的 3 次抢占就能把用户锁死。
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        for (var i = 0; i < 100; i++)
        {
            Assert.False(tracker.Record(TestData.At.AddMilliseconds(i), ErrorCode.DeviceBusy));
        }

        Assert.Equal(0, tracker.FailureCount);
    }

    [Fact]
    public void ControlUnavailable不计入()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        for (var i = 0; i < 5; i++)
        {
            tracker.Record(TestData.At.AddSeconds(i), ErrorCode.ControlUnavailable);
        }

        Assert.Equal(0, tracker.FailureCount);
    }

    [Fact]
    public void OutOfRange不计入()
    {
        // 参数校验拦下的，命令根本没到硬件。
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        for (var i = 0; i < 5; i++)
        {
            tracker.Record(TestData.At.AddSeconds(i), ErrorCode.OutOfRange);
        }

        Assert.Equal(0, tracker.FailureCount);
    }

    [Theory]
    [InlineData(ErrorCode.Stale)]
    [InlineData(ErrorCode.RateLimited)]
    [InlineData(ErrorCode.Unauthorized)]
    [InlineData(ErrorCode.LeaseNotHeld)]
    [InlineData(ErrorCode.LeaseHeldByOther)]
    [InlineData(ErrorCode.NotSupported)]
    [InlineData(ErrorCode.DriverUnavailable)]
    [InlineData(ErrorCode.ProtocolMismatch)]
    [InlineData(ErrorCode.AuditUnavailable)]
    [InlineData(ErrorCode.SafeMode)]
    [InlineData(ErrorCode.Internal)]
    public void 未到达硬件的码一律不计入(ErrorCode code)
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        for (var i = 0; i < 10; i++)
        {
            Assert.False(tracker.Record(TestData.At.AddSeconds(i), code));
        }

        Assert.Equal(0, tracker.FailureCount);
    }

    [Fact]
    public void 计入集白名单只有两个码()
    {
        Assert.True(WriteFailureTracker.IsCounted(ErrorCode.WriteVerifyFailed));
        Assert.True(WriteFailureTracker.IsCounted(ErrorCode.ReadbackMismatch));
        Assert.False(WriteFailureTracker.IsCounted(ErrorCode.DeviceBusy));
        Assert.False(WriteFailureTracker.IsCounted(ErrorCode.Ok));
        Assert.False(WriteFailureTracker.IsCounted(ErrorCode.OutOfRange));
        Assert.False(WriteFailureTracker.IsCounted(ErrorCode.ControlUnavailable));
    }

    [Fact]
    public void 任一次成功即清零()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);
        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed);

        Assert.False(tracker.Record(TestData.At.AddSeconds(2), ErrorCode.Ok));
        Assert.Equal(0, tracker.FailureCount);

        // 清零后需重新累积 3 次。
        tracker.Record(TestData.At.AddSeconds(3), ErrorCode.WriteVerifyFailed);
        Assert.False(tracker.Record(TestData.At.AddSeconds(4), ErrorCode.WriteVerifyFailed));
    }

    [Fact]
    public void 触发后自动清零_再三次可再次触发()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);

        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed);
        Assert.True(tracker.Record(TestData.At.AddSeconds(2), ErrorCode.WriteVerifyFailed));

        // 触发后计数归零：否则下一拍一次失败就会立刻重复触发。
        Assert.Equal(0, tracker.FailureCount);

        tracker.Record(TestData.At.AddSeconds(3), ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(4), ErrorCode.WriteVerifyFailed);

        Assert.True(tracker.Record(TestData.At.AddSeconds(5), ErrorCode.WriteVerifyFailed));
    }

    [Fact]
    public void 触发后紧跟一次失败不会连续触发()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);
        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed);
        Assert.True(tracker.Record(TestData.At.AddSeconds(2), ErrorCode.WriteVerifyFailed));

        Assert.False(tracker.Record(TestData.At.AddSeconds(3), ErrorCode.WriteVerifyFailed));
    }

    [Fact]
    public void 不计入的码不会清除已有计数()
    {
        // DeviceBusy 既不是失败也不是成功：若让它清零，一串抢占就会把真实的写失败记录擦掉。
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);
        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed);

        tracker.Record(TestData.At.AddSeconds(2), ErrorCode.DeviceBusy);

        Assert.Equal(2, tracker.FailureCount);
        Assert.True(tracker.Record(TestData.At.AddSeconds(3), ErrorCode.WriteVerifyFailed));
    }

    [Fact]
    public void 窗口外的旧失败不计入()
    {
        var tracker = new WriteFailureTracker(SafetyPolicy.Default);
        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed);

        // 6 分钟之后才来第 3 次：前两次已滑出 5 min 窗口，窗口内只剩这一条。
        var tripped = tracker.Record(TestData.At.AddMinutes(6), ErrorCode.WriteVerifyFailed);

        Assert.False(tripped);
        Assert.Equal(1, tracker.FailureCount);
    }

    [Fact]
    public void 阈值与窗口来自策略而不是硬编码()
    {
        var policy = SafetyPolicy.Default with
        {
            WriteFailureThreshold = 2,
            WriteFailureWindow = TimeSpan.FromMinutes(1),
        };
        var tracker = new WriteFailureTracker(policy);

        Assert.False(tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed));
        Assert.True(tracker.Record(TestData.At.AddSeconds(1), ErrorCode.WriteVerifyFailed));

        // 用默认阈值 3 的实现到这里才会触发，所以上面这条同时证明阈值确实取自策略。
        Assert.Equal(2, policy.WriteFailureThreshold);
    }

    [Fact]
    public void 显式Reset已删除_滑窗只能靠成功清零()
    {
        // B10：Reset() 没有任何调用点。留着它等于留一条"谁都能清空安全计数"的后门，
        // 而"安全计数被谁清了"在事后审计里查不出来。若 M4-C 的重启自检真的需要，
        // 那时再加（并同时补上"谁在什么条件下可以清"的约束），而不是现在为一个假设保留入口。
        var methods = typeof(WriteFailureTracker).GetMethods()
            .Select(m => m.Name)
            .ToArray();

        Assert.DoesNotContain("Reset", methods);
    }

    [Fact]
    public void Internal不计数但会留可观测痕迹()
    {
        // B5：白名单式判定对"漏算"是 fail-open 的。若适配器把真实写失败误映射成 Internal，
        // 滑窗永不触发、审计无痕迹，现场表现就是"风扇卡在某个占空比、系统全程绿灯"。
        var audit = new List<string>();
        var tracker = new WriteFailureTracker(SafetyPolicy.Default, audit.Add);

        for (var i = 0; i < 10; i++)
        {
            Assert.False(tracker.Record(TestData.At.AddSeconds(i), ErrorCode.Internal));
        }

        Assert.Equal(0, tracker.FailureCount);
        Assert.Equal(10, tracker.UnattributedFailures);
        Assert.Equal(10, audit.Count);
        Assert.All(audit, entry => Assert.Equal("write-unattributed:Internal", entry));
    }

    [Fact]
    public void 计入的码与成功的码都不产生无人认领计数()
    {
        var audit = new List<string>();
        var tracker = new WriteFailureTracker(SafetyPolicy.Default, audit.Add);

        tracker.Record(TestData.At, ErrorCode.WriteVerifyFailed);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.Ok);

        Assert.Equal(0, tracker.UnattributedFailures);
        Assert.Empty(audit);
    }

    [Fact]
    public void 审计钩子抛异常不影响计数()
    {
        var tracker = new WriteFailureTracker(
            SafetyPolicy.Default,
            _ => throw new IOException("审计盘满了"));

        Assert.False(tracker.Record(TestData.At, ErrorCode.Internal));
        Assert.Equal(1, tracker.UnattributedFailures);
    }

    [Fact]
    public void 每个错误码都必须被显式归类()
    {
        // B6：白名单对外来的"多算"天然 fail-safe（多算只会更早回退），对"漏算"是 fail-open：
        // 新增一个 ErrorCode 却忘了归类，它就会静默地既不计数也不告警。
        //
        // 四类（"不计入"这一侧再细分成"明确忽略"与"未归类"，理由见 IsExplicitlyIgnored）：
        //   counted   —— 计入滑窗
        //   clears    —— 清零（成功）
        //   ignored   —— 不计入且不留痕（已想清楚为什么不到硬件 / 不是失败）
        //   unclaimed —— 不计入但留痕（没人认领，可能是适配器误映射）
        var counted = new HashSet<ErrorCode>
        {
            ErrorCode.WriteVerifyFailed,
            ErrorCode.ReadbackMismatch,
        };

        var clears = new HashSet<ErrorCode>
        {
            ErrorCode.Ok,
        };

        var ignored = new HashSet<ErrorCode>
        {
            ErrorCode.NotSupported,
            ErrorCode.Stale,
            ErrorCode.ControlUnavailable,
            ErrorCode.LeaseNotHeld,
            ErrorCode.LeaseHeldByOther,
            ErrorCode.OutOfRange,
            ErrorCode.DriverUnavailable,
            ErrorCode.DeviceBusy,
            ErrorCode.RateLimited,
            ErrorCode.Unauthorized,
            ErrorCode.ProtocolMismatch,
            ErrorCode.AuditUnavailable,
            ErrorCode.SafeMode,

            // 内置 CrystalDiskInfo（SDS §3.1）：四个码只出现在只读的 smart.detail 路径上，
            // 永远不会是"写硬件的结果"——计入会让一次读盘失败触发风扇回退。
            ErrorCode.CdiMissing,
            ErrorCode.CdiTimeout,
            ErrorCode.CdiParseEmpty,
            ErrorCode.CdiNoMatch,
        };

        var unclaimed = new HashSet<ErrorCode>
        {
            // Internal 是"实现缺陷的兜底码"：它既可能是真写失败被误映射，也可能与硬件无关。
            // 正因为它说不清，才必须留痕，让误映射在指标上可见，而不是静默。
            ErrorCode.Internal,
        };

        // 四类两两不相交：同一个码不能既是"计入"又是"忽略"。
        var groups = new[] { counted, clears, ignored, unclaimed };
        for (var i = 0; i < groups.Length; i++)
        {
            for (var j = i + 1; j < groups.Length; j++)
            {
                Assert.Empty(groups[i].Intersect(groups[j]));
            }
        }

        var declared = new HashSet<ErrorCode>();
        foreach (var group in groups)
        {
            declared.UnionWith(group);
        }

        var all = Enum.GetValues<ErrorCode>().ToHashSet();
        var missing = all.Except(declared).OrderBy(code => (int)code).ToArray();
        Assert.True(
            missing.Length == 0,
            "以下 ErrorCode 未声明计数口径（计入 / 清零 / 明确忽略 / 未归类留痕）：" + string.Join(", ", missing));

        // 声明与实现必须一致，否则白名单只是文档。
        Assert.All(all, code => Assert.Equal(counted.Contains(code), WriteFailureTracker.IsCounted(code)));
        Assert.All(all, code => Assert.Equal(ignored.Contains(code), WriteFailureTracker.IsExplicitlyIgnored(code)));
    }

    [Fact]
    public void 明确忽略的码连发一百次既不计入也不留痕()
    {
        // 这条是"审计噪音"的守门：一次温度回退期间被抢占的写会成串返回 DeviceBusy，
        // 若每个都写一条 write-unattributed 进持久审计链，一次回退就能刷出几十条，
        // 把 UnattributedFailures 从"有人误映射了失败"退化成"系统有多忙"。
        var audits = new List<string>();
        var tracker = new WriteFailureTracker(SafetyPolicy.Default, audits.Add);

        for (var i = 0; i < 100; i++)
        {
            tracker.Record(TestData.At.AddMilliseconds(i * 10), ErrorCode.DeviceBusy);
        }

        Assert.Equal(0, tracker.UnattributedFailures);
        Assert.Equal(0, tracker.FailureCount);
        Assert.Empty(audits);
    }

    [Fact]
    public void 未归类的码每次都会留痕()
    {
        var audits = new List<string>();
        var tracker = new WriteFailureTracker(SafetyPolicy.Default, audits.Add);

        tracker.Record(TestData.At, ErrorCode.Internal);
        tracker.Record(TestData.At.AddSeconds(1), ErrorCode.Internal);

        Assert.Equal(2, tracker.UnattributedFailures);
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.Contains("Internal", a));
    }
}

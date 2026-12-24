using AOOSTAR.Application.Control;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Protocol;

/// <summary>
/// 拒绝类别 → 错误码的映射表、<c>ok</c>/<c>code</c> 一致性规则、以及 13 个 op 的契约表
/// （SDS §4.4.4 / §4.4.3）。
/// </summary>
/// <remarks>
/// 这张表是 UI 的<b>唯一</b>处置依据（<c>RateLimited</c> → 重试、<c>ControlUnavailable</c> →
/// 停重试、<c>Stale</c> → 重取状态）。因此逐条钉死映射，而不是只测"映射非空"。
/// </remarks>
public sealed class ProtocolErrorsTests
{
    [Theory]
    [InlineData(RequestRejection.UnknownOp, ErrorCode.NotSupported)]
    [InlineData(RequestRejection.VersionMismatch, ErrorCode.ProtocolMismatch)]
    [InlineData(RequestRejection.Malformed, ErrorCode.ProtocolMismatch)]
    [InlineData(RequestRejection.NotAuthenticated, ErrorCode.Unauthorized)]
    [InlineData(RequestRejection.DuplicateHello, ErrorCode.Unauthorized)]
    [InlineData(RequestRejection.SequenceViolation, ErrorCode.Unauthorized)]
    [InlineData(RequestRejection.LeaseRequired, ErrorCode.LeaseNotHeld)]
    [InlineData(RequestRejection.StaleVersion, ErrorCode.Stale)]
    [InlineData(RequestRejection.SafeMode, ErrorCode.SafeMode)]
    [InlineData(RequestRejection.AuditUnavailable, ErrorCode.AuditUnavailable)]
    [InlineData(RequestRejection.WriteQueueFull, ErrorCode.RateLimited)]
    [InlineData(RequestRejection.ControlStopped, ErrorCode.ControlUnavailable)]
    // 2026-12-04（S1）：写类 op 的调用方未提权 → Unauthorized（UI 提示"请以管理员身份运行"）。
    [InlineData(RequestRejection.ElevationRequired, ErrorCode.Unauthorized)]
    public void 每个拒绝类别映射到固定的错误码(RequestRejection rejection, ErrorCode expected)
    {
        Assert.Equal(expected, ProtocolErrors.Map(rejection));
    }

    [Fact]
    public void 拒绝类别全部有映射且都不是成功码()
    {
        // 兜底分支返回 Internal：只要有一个类别漏写，这条会指出它被算成了 Internal。
        foreach (var rejection in Enum.GetValues<RequestRejection>())
        {
            var code = ProtocolErrors.Map(rejection);

            Assert.False(ProtocolErrors.IsSuccessful(code), $"{rejection} 被映射成了成功码");
            Assert.NotEqual(ErrorCode.Internal, code);
        }
    }

    [Fact]
    public void 只有Ok算成功()
    {
        Assert.True(ProtocolErrors.IsSuccessful(ErrorCode.Ok));

        foreach (var code in Enum.GetValues<ErrorCode>())
        {
            if (code == ErrorCode.Ok)
            {
                continue;
            }

            Assert.False(ProtocolErrors.IsSuccessful(code), $"{code} 不该被算成成功");
        }
    }

    [Theory]
    [InlineData(true, ErrorCode.Ok, true)]
    [InlineData(true, ErrorCode.WriteVerifyFailed, false)]
    [InlineData(false, ErrorCode.WriteVerifyFailed, true)]
    public void ok与code必须一致(bool ok, ErrorCode code, bool consistent)
    {
        Assert.Equal(consistent, ProtocolErrors.IsConsistent(ok, code));
    }

    [Theory]
    [InlineData(ControlPostResult.Accepted, ErrorCode.Ok)]
    [InlineData(ControlPostResult.QueueFull, ErrorCode.RateLimited)]
    [InlineData(ControlPostResult.Stopped, ErrorCode.ControlUnavailable)]
    public void 控制投递结果映射成可区分的错误码(ControlPostResult result, ErrorCode expected)
    {
        // QueueFull 与 Stopped 在布尔世界里都是 false，但 UI 的处置完全相反：
        // 前者"稍后重试"，后者"停止重试、等重连"。
        Assert.Equal(expected, ProtocolErrors.FromControlPost(result));
    }

    [Fact]
    public void 投递失败的两个码必须不同()
    {
        Assert.NotEqual(
            ProtocolErrors.FromControlPost(ControlPostResult.QueueFull),
            ProtocolErrors.FromControlPost(ControlPostResult.Stopped));
    }

    [Fact]
    public void 契约表恰有SDS的20个op且顺序一致()
    {
        // v1.2.9 #108 新增 power.read（只读采样），紧随 power.apply 之后，与 SDS §4.4.4 的功耗域相邻；
        // B3a-1 新增 power.probe（只读探针），紧随 power.read——它与 power.read 同属功耗域只读事实，
        // 且它的存在正是为了不把"不得缓存"的探针塞进那条 1 Hz 通道；
        // m9 批次（SDS #109）新增 fan.takeover（只改控制状态、不写硬件）与
        // fan.preset（三档预设，写硬件）；M9.1 批次（SDS #111）新增 fan.curve（用户自定义曲线，
        // 写硬件），两者都排在风扇域末尾；M10-2（SDS v1.2 §8.9）新增 power.preset（档位写入 +
        // 偏好，写硬件），紧随 power.apply 之后；GPU 主动刷新批次新增 gpu.rescan（重开驱动枚举，
        // 不写硬件、不要求租约），紧随 sense.read——它刷新的正是那条通道里的适配器列表；
        // 内置 CrystalDiskInfo 批次（SDS §3.1）新增 smart.detail（读一块盘的完整 SMART 明细，
        // 不写硬件、不要求租约），排在只读事实域末尾（power.probe 之后）、租约域之前。
        Assert.Equal(
            new[]
            {
                "hello", "sense.read", "gpu.rescan", "cap.get", "state.get", "settings.get", "fan.probe",
                "fan.set", "fan.default", "fan.takeover", "fan.preset", "fan.curve",
                "power.apply", "power.preset", "power.read", "power.probe", "smart.detail",
                "lease.acquire", "lease.renew", "lease.release",
            },
            ProtocolOps.All.Select(contract => contract.Op).ToArray());
    }

    [Fact]
    public void 写硬件必须持租约且持租约的只能是写硬件或续租()
    {
        // 正向：写硬件必须持租约。漏一条 = 任何已认证会话都能改现场，而现有表格用例
        // 只在"整表相等"层面兜底，单独改一个 op 的 RequiresLease 仍可能被当成合理调整。
        Assert.All(
            ProtocolOps.All.Where(contract => contract.WritesHardware),
            contract => Assert.True(contract.RequiresLease, contract.Op + " 写硬件但未要求租约"));

        // 反向：持租约的只能是"写硬件"或 lease.renew（续租是凭证类动作，不碰硬件）。
        // 这一半专门防"给只读 op 顺手加上租约"——它不会让正向失败，却会让只读页面
        // 必须先抢控制权（#108 的反例：看一眼功耗上限不该先申请控制权）。
        var nonWriting = ProtocolOps.All
            .Where(contract => contract.RequiresLease && !contract.WritesHardware)
            .Select(contract => contract.Op)
            .ToArray();

        Assert.Equal(new[] { ProtocolOps.LeaseRenew }, nonWriting);
    }

    [Fact]
    public void 租约与硬件写入的集合与SDS表格一致()
    {
        // 写硬件的只有六个 op；lease.renew 也需要凭证，但它不碰硬件
        // （续租失败只影响"还能不能继续写"，不会当场改风扇）。
        var writes = ProtocolOps.All.Where(contract => contract.WritesHardware).Select(contract => contract.Op).ToArray();
        var leases = ProtocolOps.All.Where(contract => contract.RequiresLease).Select(contract => contract.Op).ToArray();

        Assert.Equal(new[] { "fan.set", "fan.default", "fan.preset", "fan.curve", "power.apply", "power.preset" }, writes);
        Assert.Equal(new[] { "fan.set", "fan.default", "fan.preset", "fan.curve", "power.apply", "power.preset", "lease.renew" }, leases);
    }

    [Fact]
    public void 除hello外全部需要会话()
    {
        Assert.All(
            ProtocolOps.All.Where(contract => contract.Op != ProtocolOps.Hello),
            contract => Assert.True(contract.RequiresSession, $"{contract.Op} 必须要求会话"));

        Assert.False(ProtocolOps.TryGet(ProtocolOps.Hello, out var hello) && hello.RequiresSession);
    }

    /// <summary>
    /// <c>gpu.rescan</c> 的三条契约判定逐项钉死。
    /// </summary>
    /// <remarks>
    /// 单独一条而不是只靠"整表相等"：整表用例只能证明表里写了什么，证明不了"这三个布尔值各自意味着
    /// 什么"。这里的取舍是<b>要会话、不要租约、不写硬件</b>——重开驱动枚举有可观察副作用（读数短暂中断），
    /// 所以不放给未认证方；但它不碰任何寄存器、也没有"两个窗口同时刷"的冲突语义，
    /// 加租约只会让只读页面为了刷新列表先抢控制权。
    /// </remarks>
    [Fact]
    public void gpu重扫要求会话但不要求租约且不写硬件()
    {
        Assert.True(ProtocolOps.TryGet(ProtocolOps.GpuRescan, out var contract));

        Assert.Equal("gpu.rescan", contract.Op);
        Assert.True(contract.RequiresSession, "重开驱动枚举不得对未认证连接开放");
        Assert.False(contract.RequiresLease, "看有几张卡没有独占语义，不该要求租约");
        Assert.False(contract.WritesHardware, "它不写任何寄存器");
    }

    [Theory]
    [InlineData("Hello")]
    [InlineData("STATE.GET")]
    [InlineData("fan.set ")]
    [InlineData("")]
    public void op名区分大小写且不接受多余空白(string op)
    {
        // 线路上只允许一种写法：大小写不敏感等于把同一个 op 认成多个名字。
        Assert.False(ProtocolOps.TryGet(op, out var contract));
        Assert.Equal(OpContract.Unknown.Op, contract.Op);
    }

    [Fact]
    public void 查不到op时给出未知占位契约()
    {
        Assert.False(ProtocolOps.TryGet("fan.explode", out var contract));
        Assert.Equal(OpContract.Unknown, contract);
        Assert.True(contract.RequiresSession);
    }

    [Fact]
    public void 已知op查到自己的契约()
    {
        Assert.True(ProtocolOps.TryGet(ProtocolOps.FanSet, out var contract));

        Assert.Equal(ProtocolOps.FanSet, contract.Op);
        Assert.True(contract.RequiresSession);
        Assert.True(contract.RequiresLease);
        Assert.True(contract.WritesHardware);
    }
}

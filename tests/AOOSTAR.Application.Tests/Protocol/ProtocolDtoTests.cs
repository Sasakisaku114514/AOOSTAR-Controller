using System.Reflection;
using System.Text.Json;
using AOOSTAR.Application.Control;
using AOOSTAR.Application.Lease;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests.Protocol;

/// <summary>
/// DTO 投影的契约（SDS §4.4.4 + M4-A 移交项）。
/// </summary>
/// <remarks>
/// <b>本文件里最重要的两条</b>：①租约凭证不得出现在任何 DTO 里（用反射遍历断言，
/// 不靠人眼检查）；②"值为 null 有意义"的字段必须显式输出 null。两者都是
/// "看起来没问题、上线才出事"的类型，所以用结构断言而不是行为断言。
/// </remarks>
public sealed class ProtocolDtoTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 29, 1, 2, 3, TimeSpan.Zero);

    [Fact]
    public void 协议层的DTO里除了hello的会话令牌以外没有任何token属性()
    {
        // HelloDto.SessionToken 是 SDS §4.4.2 明文要求回给客户端的"会话令牌"，
        // 它与"租约凭证"是两种东西：前者是连接的身份（客户端必须持有），
        // 后者是服务端内部的租约钥匙（客户端绝不该看到，因为它能替持有者续租/释放）。
        // 因此这里排除 HelloDto，其余协议 DTO 一律不得出现 token 字样。
        var offenders = ProtocolDtoTypes()
            .Where(type => type != typeof(HelloDto))
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.Name.Contains("token", StringComparison.OrdinalIgnoreCase))
                .Select(property => type.Name + "." + property.Name))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void hello的会话令牌字段是唯一允许的令牌字段()
    {
        var tokenProperties = ProtocolDtoTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.Name.Contains("token", StringComparison.OrdinalIgnoreCase))
                .Select(property => type.Name + "." + property.Name))
            .ToArray();

        Assert.Equal(new[] { "HelloDto.SessionToken" }, tokenProperties);
    }

    [Fact]
    public void 租约申请结果投影后不含凭证且与SDS字段一致()
    {
        var token = new LeaseToken("c2VjcmV0LXRva2VuLXZhbHVl", SessionId: 3, T0.AddSeconds(15));
        var result = new LeaseResult(ErrorCode.Ok, LeaseHolders.Self, 15000, T0.AddSeconds(15), 3, token);

        var dto = LeaseAcquireDto.ToDto(result);
        var json = JsonSerializer.Serialize(dto, ProtocolJson.Options);

        Assert.Equal(
            "{\"holder\":\"self\",\"ttlMs\":15000,\"expiresAt\":\"2026-10-29T01:02:18+00:00\",\"holderSessionId\":3}",
            json);

        // 凭证的**值**也不许出现在报文里（字段名改了但值漏出去同样致命）。
        Assert.DoesNotContain(token.Value, json, StringComparison.Ordinal);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void 读数投影保留规范ID与状态()
    {
        var reading = new SensorReading(
            new SensorId("cpu.temperature.package"),
            SensorKind.Temperature,
            61.5,
            "°C",
            T0,
            CapabilityState.Supported,
            ErrorCode.Ok,
            "AMD Ryzen AI 9 HX 370");

        var dto = ReadingDto.ToDto(reading);

        Assert.Equal("cpu.temperature.package", dto.Id);
        Assert.Equal(SensorKind.Temperature, dto.Kind);
        Assert.Equal(61.5, dto.Value);
        Assert.Equal(CapabilityState.Supported, dto.State);
        Assert.Equal(ErrorCode.Ok, dto.Code);
        Assert.Equal(T0, dto.Ts);
    }

    [Fact]
    public void 无转速通道的tachIndex必须显式输出null()
    {
        var channel = new FanChannel(ControlIndex: 0, "Fan #1", TachIndex: null, TachName: string.Empty, RawMin: 0, RawMax: 100);

        var json = JsonSerializer.Serialize(FanChannelDto.ToDto(channel), ProtocolJson.Options);

        Assert.Equal(
            "{\"controlIndex\":0,\"controlName\":\"Fan #1\",\"tachIndex\":null,\"tachName\":\"\",\"rawMin\":0,\"rawMax\":100}",
            json);
    }

    [Fact]
    public void 风扇探测结果投影保留全部通道()
    {
        var info = new FanControlInfo(
            IsWritable: true,
            FanControlModes.Unknown,
            MinPercent: 1,
            MaxPercent: 100,
            Channels:
            [
                new FanChannel(0, "Fan #1", null, string.Empty, 0, 100),
                new FanChannel(1, "Fan #2", 1, "Fan #2", 0, 100),
            ]);

        var dto = FanControlInfoDto.ToDto(info);

        Assert.True(dto.IsWritable);
        Assert.Equal("Unknown", dto.ControlMode);
        Assert.Equal(2, dto.Channels.Count);
        Assert.Null(dto.Channels[0].TachIndex);
        Assert.Equal(1, dto.Channels[1].TachIndex);
    }

    [Fact]
    public void 写结果投影把读回为null的情形如实输出()
    {
        var result = new ManualTargetResult(ErrorCode.WriteVerifyFailed, AppliedPercent: 42.0, ReadbackPercent: null, StateVersion: 9);

        var json = JsonSerializer.Serialize(DutyWriteResultDto.ToDto(result), ProtocolJson.Options);

        // A8：effective=false 才是"真的没生效"。写失败（WriteVerifyFailed）属于这一类。
        Assert.Equal("{\"applied\":42,\"readback\":null,\"stateVersion\":9,\"effective\":false}", json);
    }

    [Fact]
    public void 写成功时effective为true()
    {
        var result = new ManualTargetResult(ErrorCode.Ok, AppliedPercent: 42.0, ReadbackPercent: 42.0, StateVersion: 9);

        var json = JsonSerializer.Serialize(DutyWriteResultDto.ToDto(result), ProtocolJson.Options);

        Assert.Equal("{\"applied\":42,\"readback\":42,\"stateVersion\":9,\"effective\":true}", json);
    }

    [Fact]
    public void 后置审计失败时可以表达已生效但未入审计()
    {
        // A8 的核心语义：ok=false（请求没被完整完成）+ effective=true（硬件确实改了）。
        // UI 据此显示"已生效（未记录）"，而不是"写入未生效"。
        var result = new ManualTargetResult(ErrorCode.Ok, AppliedPercent: 42.0, ReadbackPercent: 42.0, StateVersion: 9);
        var dto = DutyWriteResultDto.ToDto(result);

        var response = ProtocolResponse.Failure("r-1", ErrorCode.AuditUnavailable, dto, T0);

        Assert.False(response.Ok);
        Assert.Equal(ErrorCode.AuditUnavailable, response.Code);
        Assert.True(response.Data!.Value.GetProperty("effective").GetBoolean());
        Assert.Equal(42.0, response.Data!.Value.GetProperty("applied").GetDouble());
    }

    [Fact]
    public void 功耗结果投影把未写入的四个读回全部输出为null()
    {
        var result = new PowerApplyResult(ErrorCode.NotSupported, null, null, null, null, T0);

        var json = JsonSerializer.Serialize(PowerApplyDto.ToDto(result), ProtocolJson.Options);

        Assert.Equal(
            "{\"readback1s\":null,\"readback10s\":null,\"readback60s\":null,\"steadyPackagePowerW\":null,\"effective\":false}",
            json);
    }

    [Fact]
    public void 状态投影按调用方会话显示holder为other()
    {
        // 第二個 UI：租约被会话 7 持有。ProjectFor(3) 必须给出 "other"。
        var store = new StateStore();
        store.UpdateLease(new LeaseView(LeaseHolders.Self, 15000, T0.AddSeconds(15), HolderSessionId: 7));

        var mine = StateDto.ToDto(store.ProjectFor(3));
        var theirs = StateDto.ToDto(store.ProjectFor(7));

        Assert.Equal(LeaseHolders.Other, mine.Lease?.Holder);
        Assert.Equal(LeaseHolders.Self, theirs.Lease?.Holder);
        Assert.Equal(7, mine.Lease?.HolderSessionId);
    }

    [Fact]
    public void 能力清单投影逐项保留reason为空串而不是null()
    {
        var entries = new[]
        {
            new CapabilityEntry("FR-06.fan.manual", CapabilityState.PendingGate, CapabilityLevel.L0, "waiting P0-R1 mapping", "TachMappedToControl", string.Empty),
            new CapabilityEntry("FR-06.fan.read", CapabilityState.Supported, CapabilityLevel.L1, null!, "TachSensorPresent", "G0-FAN-READ"),
        };

        var dto = CapabilityDto.ToDto(schemaVersion: 2, entries);

        Assert.Equal(2, dto.SchemaVersion);
        Assert.Equal("waiting P0-R1 mapping", dto.Entries[0].Reason);
        Assert.Equal(string.Empty, dto.Entries[1].Reason);
    }

    /// <summary>协议命名空间里所有"会被序列化进报文"的 DTO 类型。</summary>
    private static IEnumerable<Type> ProtocolDtoTypes() =>
        typeof(ProtocolRequest).Assembly
            .GetTypes()
            .Where(type => type.Namespace == "AOOSTAR.Application.Protocol")
            .Where(type => type.IsPublic && !type.IsAbstract && !type.IsInterface)
            .Where(type => type.IsClass || (type.IsValueType && !type.IsEnum));

    [Fact]
    public void 反射遍历覆盖到了租约与读数DTO()
    {
        // 守卫上面那条断言：如果反射过滤条件写错（例如 Namespace 拼错），
        // 它会"零命中"从而永远通过——那正是 M2 里 Size 16→20 全绿的同类陷阱。
        var names = ProtocolDtoTypes().Select(type => type.Name).ToArray();

        Assert.Contains(nameof(LeaseAcquireDto), names);
        Assert.Contains(nameof(ReadingDto), names);
        Assert.Contains(nameof(StateDto), names);
        Assert.Contains(nameof(HelloDto), names);
        Assert.True(names.Length >= 12, $"协议 DTO 类型数量异常：{names.Length}");
    }
}

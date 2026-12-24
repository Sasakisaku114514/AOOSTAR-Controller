using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.Application.Tests.Protocol;

/// <summary>
/// <c>power.read</c> 的线上契约（SDS v1.2.9 #108）。
/// </summary>
/// <remarks>
/// <b>重点不是"能序列化"，而是"读不到的分量必须显式出现在线路上"</b>：
/// 协议默认省略 null 字段，一旦 <c>stapmW:null</c> 被省掉，弱类型客户端会把它读成 0，
/// 页面就会显示一个不存在的 0 W 上限。这条用例用 JSON 字面量钉死它，而不是只做往返。
/// </remarks>
public sealed class PowerReadDtoTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void 三个分量读不到时null字段必须出现在线路上()
    {
        var dto = new PowerReadDto(null, null, null, "smu-pawnio", IsSealed: false, T0);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(dto, ProtocolJson.Options));
        var root = document.RootElement;

        Assert.Equal(JsonValueKind.Null, root.GetProperty("stapmW").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("pptSlowW").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("pptFastW").ValueKind);
        Assert.Equal("smu-pawnio", root.GetProperty("channelKind").GetString());
        Assert.False(root.GetProperty("isSealed").GetBoolean());
        Assert.Equal(T0, root.GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public void 字段顺序与SDS一致()
    {
        var dto = new PowerReadDto(54.0, 54.0, 65.0, "smu-pawnio", IsSealed: true, T0);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(dto, ProtocolJson.Options));

        // autoApplyOnBoot 为 null 时也必须显式出现在末尾（显式输出 null 的既有约定）。
        Assert.Equal(
            new[] { "stapmW", "pptSlowW", "pptFastW", "channelKind", "isSealed", "at", "autoApplyOnBoot" },
            document.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
    }

    [Fact]
    public void 自动恢复偏好缺失时null显式出现在线路上()
    {
        // null = 无偏好记录（未知），false = 明确关闭：两者在 UI 上是两个状态。
        // 省略字段会让弱类型客户端把"未知"折叠成"关闭"，与既有分量的 null 约定同一条理由。
        var dto = new PowerReadDto(54.0, 54.0, 65.0, "smu-pawnio", IsSealed: false, T0, AutoApplyOnBoot: null);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(dto, ProtocolJson.Options));

        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("autoApplyOnBoot").ValueKind);
    }

    [Fact]
    public void 自动恢复偏好布尔值往返后语义保留()
    {
        var original = new PowerReadDto(54.0, 54.0, 65.0, "smu-pawnio", IsSealed: false, T0, AutoApplyOnBoot: true);

        var json = JsonSerializer.Serialize(original, ProtocolJson.Options);
        var roundTripped = JsonSerializer.Deserialize<PowerReadDto>(json, ProtocolJson.Options);

        Assert.NotNull(roundTripped);
        Assert.Equal(original, roundTripped);
        Assert.True(roundTripped.AutoApplyOnBoot);
    }

    [Fact]
    public void 往返之后null语义仍然保留()
    {
        var original = new PowerReadDto(54.0, null, 65.0, "smu-pawnio", IsSealed: true, T0);

        var json = JsonSerializer.Serialize(original, ProtocolJson.Options);
        var roundTripped = JsonSerializer.Deserialize<PowerReadDto>(json, ProtocolJson.Options);

        Assert.NotNull(roundTripped);
        Assert.Equal(original, roundTripped);
        Assert.Null(roundTripped.PptSlowW);
    }

    [Fact]
    public void 从快照投影时Slow与Fast不会串位()
    {
        // PowerLimitSnapshot 的字段顺序是 (Stapm, Fast, Slow)，DTO 是 (Stapm, Slow, Fast)。
        // 顺序不同的两个 record 用位置参数投影，串位不会有任何编译期提示——只能靠这条用例。
        var snapshot = new PowerLimitSnapshot(StapmW: 54.0, PptFastW: 65.0, PptSlowW: 60.0, At: T0);

        var dto = PowerReadDto.ToDto(snapshot, "smu-pawnio", isSealed: true, autoApplyOnBoot: null);

        Assert.Equal(54.0, dto.StapmW);
        Assert.Equal(60.0, dto.PptSlowW);
        Assert.Equal(65.0, dto.PptFastW);
        Assert.True(dto.IsSealed);
        Assert.Equal(T0, dto.At);
        Assert.Null(dto.AutoApplyOnBoot);
    }

    [Fact]
    public void 通道标识不得为空()
    {
        var snapshot = new PowerLimitSnapshot(54.0, 65.0, 60.0, T0);

        Assert.ThrowsAny<ArgumentException>(() => PowerReadDto.ToDto(snapshot, "  ", isSealed: false, autoApplyOnBoot: null));
    }


    [Fact]
    public void 自动恢复偏好false往返后语义保留()
    {
        // 审核 P2-④：null 与 true 已钉，false 是"用户明确关闭"的第三态，
        // 线路上必须以显式 false 出现（不是缺省吞掉）。
        var dto = new PowerReadDto(54.0, 54.0, 65.0, "smu-pawnio", IsSealed: false, T0, AutoApplyOnBoot: false);

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(dto, ProtocolJson.Options));
        Assert.Equal(JsonValueKind.False, document.RootElement.GetProperty("autoApplyOnBoot").ValueKind);

        var roundTripped = JsonSerializer.Deserialize<PowerReadDto>(
            JsonSerializer.Serialize(dto, ProtocolJson.Options), ProtocolJson.Options);
        Assert.NotNull(roundTripped);
        Assert.Equal(dto, roundTripped);
        Assert.False(roundTripped.AutoApplyOnBoot);
    }
}
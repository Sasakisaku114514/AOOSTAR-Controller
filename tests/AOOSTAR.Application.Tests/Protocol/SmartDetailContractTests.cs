using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Protocol;

/// <summary>
/// <c>smart.detail</c> 的线上形状（SDS §3.1）：请求 <c>args{serial,model}</c>、响应 <c>data{…13 个字段}</c>、
/// 失败码走数值。
/// </summary>
/// <remarks>
/// <para>
/// <b>钉字面量而不是 round-trip</b>：同一套 <see cref="ProtocolJson.Options"/> 序列化再反序列化，
/// 两边错得一致——把小驼峰改成别的策略、给枚举加 <c>JsonStringEnumConverter</c>，
/// round-trip 全都通过，而真实客户端的字段名/数值解析会同时失效。SDS §3.1 的示例就是字面量，
/// 这里逐字对齐它。
/// </para>
/// <para>
/// <b>可空字段省略（而不是输出 null）</b>：本 DTO 的字段集合是固定契约，
/// "字段缺失"与"字段为 null"在客户端反序列化后是同一个值；省略只让报文更短。
/// 与之相对，<see cref="ReadingDto.Value"/> 那种"null 有语义"的字段必须显式输出——两者的差别
/// 写在这里是为了避免下一次有人"顺手统一风格"。
/// </para>
/// </remarks>
public sealed class SmartDetailContractTests
{
    [Fact]
    public void 请求参数只带SN时序列化成小驼峰的单个字段()
    {
        var json = JsonSerializer.Serialize(new SmartDetailArgs("DEMO-SERIAL-000001", null), ProtocolJson.Options);

        Assert.Equal("""{"serial":"DEMO-SERIAL-000001"}""", json);
    }

    [Fact]
    public void 请求参数带SN与Model时两个字段都出现()
    {
        var json = JsonSerializer.Serialize(
            new SmartDetailArgs("DEMO-SERIAL-000001", "Example NVMe 1TB"),
            ProtocolJson.Options);

        Assert.Equal("""{"serial":"DEMO-SERIAL-000001","model":"Example NVMe 1TB"}""", json);
    }

    /// <summary>
    /// SDS §3.1 的 <c>detail</c> 示例逐字对齐（字段名、顺序、数值形态）。
    /// </summary>
    [Fact]
    public void 明细数据的线上形状与SDS示例逐字一致()
    {
        var data = new SmartDetailData(
            SerialMatched: true,
            Model: "Example NVMe 1TB",
            Firmware: "DEMO0001",
            Serial: "DEMO-SERIAL-000001",
            Interface: "NVM Express",
            PowerOnHours: 737,
            PowerCycles: 283,
            HostReadBytes: 1896000000000,
            HostWrittenBytes: 3107000000000,
            TemperatureCelsius: 46,
            HealthLabel: "Good",
            HealthPercent: 100,
            LifeRemainingPercent: 100);

        var json = JsonSerializer.Serialize(data, ProtocolJson.Options);

        Assert.Equal(
            """{"serialMatched":true,"model":"Example NVMe 1TB","firmware":"DEMO0001","serial":"DEMO-SERIAL-000001","interface":"NVM Express","powerOnHours":737,"powerCycles":283,"hostReadBytes":1896000000000,"hostWrittenBytes":3107000000000,"temperatureCelsius":46,"healthLabel":"Good","healthPercent":100,"lifeRemainingPercent":100}""",
            json);
    }

    /// <summary>
    /// 扩展字段全部读不到时只留 <c>serialMatched</c>——<b>不得</b>用 0 顶替（"0 小时通电"是谎报）。
    /// </summary>
    [Fact]
    public void 明细数据全空时只输出serialMatched且不含0值字段()
    {
        var data = new SmartDetailData(
            SerialMatched: false,
            Model: null,
            Firmware: null,
            Serial: null,
            Interface: null,
            PowerOnHours: null,
            PowerCycles: null,
            HostReadBytes: null,
            HostWrittenBytes: null,
            TemperatureCelsius: null,
            HealthLabel: null,
            HealthPercent: null,
            LifeRemainingPercent: null);

        var json = JsonSerializer.Serialize(data, ProtocolJson.Options);

        Assert.Equal("""{"serialMatched":false}""", json);
        Assert.DoesNotContain("powerOnHours", json, StringComparison.Ordinal);
    }

    /// <summary>
    /// 完整属性表（SDS 2026-11-24-smart-attr-table §2）：小驼峰 <c>attributes[]</c>、
    /// 数值为十进制；报告里没有 S.M.A.R.T. 段时为 null → 整个字段省略（与其他可空字段同约定）。
    /// </summary>
    [Fact]
    public void 属性表随明细输出且无属性表时省略()
    {
        var withTable = JsonSerializer.Serialize(
            new SmartDetailData(
                SerialMatched: false, Model: null, Firmware: null, Serial: null, Interface: null,
                PowerOnHours: null, PowerCycles: null, HostReadBytes: null, HostWrittenBytes: null,
                TemperatureCelsius: null, HealthLabel: null, HealthPercent: null, LifeRemainingPercent: null,
                Attributes: [new SmartAttributeDto("0D", "Unsafe Shutdowns", 25)]),
            ProtocolJson.Options);

        Assert.Contains(
            ""","attributes":[{"id":"0D","name":"Unsafe Shutdowns","value":25}]""",
            withTable, StringComparison.Ordinal);

        var withoutTable = JsonSerializer.Serialize(
            new SmartDetailData(
                SerialMatched: false, Model: null, Firmware: null, Serial: null, Interface: null,
                PowerOnHours: null, PowerCycles: null, HostReadBytes: null, HostWrittenBytes: null,
                TemperatureCelsius: null, HealthLabel: null, HealthPercent: null, LifeRemainingPercent: null),
            ProtocolJson.Options);

        Assert.Equal("""{"serialMatched":false}""", withoutTable);
    }

    /// <summary>
    /// 四个 CDI 错误码的数值就是线上契约（SDS §3.1）。
    /// </summary>
    [Fact]
    public void 四个CDI错误码的数值固定()
    {
        Assert.Equal(1016, (int)ErrorCode.CdiMissing);
        Assert.Equal(1017, (int)ErrorCode.CdiTimeout);
        Assert.Equal(1018, (int)ErrorCode.CdiParseEmpty);
        Assert.Equal(1019, (int)ErrorCode.CdiNoMatch);
    }

    /// <summary>
    /// 失败结果必须带 reason（只进审计），成功结果必须带数据——两者的构造点各自拒绝另一种形态。
    /// </summary>
    [Fact]
    public void 结果类型拒绝自相矛盾的组合()
    {
        Assert.Throws<ArgumentException>(() => SmartDetailResult.Failed(ErrorCode.Ok, "x"));
        Assert.Throws<ArgumentException>(() => SmartDetailResult.Failed(ErrorCode.CdiNoMatch, "  "));
        Assert.Throws<ArgumentNullException>(() => SmartDetailResult.Ok(null!));

        var failed = SmartDetailResult.Failed(ErrorCode.CdiTimeout, "process-timeout");
        Assert.Null(failed.Data);
        Assert.Equal("process-timeout", failed.Reason);
    }
}

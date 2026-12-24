using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Application.State;
using AOOSTAR.Domain;

namespace AOOSTAR.Application.Tests.Protocol;

/// <summary>
/// 信封与 DTO 的<b>线路形态</b>（SDS §4.4.3 / §4.4.4）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这些用例断言的是 JSON 字面量而不是 round-trip</b>：
/// round-trip 对"字段名拼错"是<b>盲的</b>——序列化时写成 <c>StateVersion</c>、反序列化时也认
/// <c>StateVersion</c>，两边错得一致，测试全绿；但真实客户端按 SDS 读 <c>stateVersion</c> 就取不到值，
/// 而这种故障只在跨进程时才出现。因此这里的每个期望值都是<b>手写的 JSON 串</b>，
/// 与 SDS 表格逐字对照。
/// </para>
/// <para>
/// 同理，<c>"seq":"1"</c>（字符串形式的数字）必须解析失败：一旦接受两种写法，
/// "严格递增"就建立在一个有两种字面表达的值上。
/// </para>
/// </remarks>
public sealed class EnvelopeSerializationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 29, 1, 2, 3, TimeSpan.Zero);

    [Fact]
    public void 请求信封的字段名与顺序与SDS逐字一致()
    {
        var request = new ProtocolRequest(
            Id: "req-1",
            Op: "state.get",
            Auth: "tok",
            Seq: 17,
            V: 1,
            Args: JsonSerializer.SerializeToElement(new { }),
            Ts: T0);

        var json = JsonSerializer.Serialize(request, ProtocolJson.Options);

        Assert.Equal(
            "{\"id\":\"req-1\",\"op\":\"state.get\",\"auth\":\"tok\",\"seq\":17,\"v\":1,\"args\":{},\"ts\":\"2026-10-29T01:02:03+00:00\"}",
            json);
    }

    [Fact]
    public void 响应信封的字段名与顺序与SDS逐字一致()
    {
        var response = ProtocolResponse.Success("req-1", new OkDto(true), T0);

        var json = JsonSerializer.Serialize(response, ProtocolJson.Options);

        Assert.Equal(
            "{\"id\":\"req-1\",\"ok\":true,\"code\":0,\"data\":{\"ok\":true},\"ts\":\"2026-10-29T01:02:03+00:00\"}",
            json);
    }

    [Fact]
    public void hello请求省略为空的可选字段()
    {
        // SDS §4.4.2 的 hello 没有 auth、也没有 ts。它们必须被省略而不是写成 null：
        // 让客户端去区分 "auth": null 与"没有 auth" 是无意义的分支。
        var request = new ProtocolRequest(
            Id: "hello-1",
            Op: "hello",
            Auth: null,
            Seq: 1,
            V: 1,
            Args: JsonSerializer.SerializeToElement(new { clientNonce = "AAAA", sessionId = 3 }),
            Ts: null);

        var json = JsonSerializer.Serialize(request, ProtocolJson.Options);

        Assert.Equal(
            "{\"id\":\"hello-1\",\"op\":\"hello\",\"seq\":1,\"v\":1,\"args\":{\"clientNonce\":\"AAAA\",\"sessionId\":3}}",
            json);
    }

    [Fact]
    public void 读数的value为null时必须序列化成null而不是省略()
    {
        var dto = new ReadingDto(
            "cpu.temperature.package",
            SensorKind.Temperature,
            Value: null,
            "°C",
            CapabilityState.UnavailableStale,
            ErrorCode.Stale,
            T0);

        var json = JsonSerializer.Serialize(dto, ProtocolJson.Options);

        Assert.Equal(
            "{\"id\":\"cpu.temperature.package\",\"kind\":0,\"value\":null,\"unit\":\"°C\",\"state\":3,\"code\":1002," +
            "\"ts\":\"2026-10-29T01:02:03+00:00\"}",
            json);
    }

    [Fact]
    public void 读数的value有值时必须序列化成数字而不是字符串()
    {
        var dto = new ReadingDto(
            "fan.rpm.1",
            SensorKind.FanRpm,
            Value: 3110.6,
            "RPM",
            CapabilityState.Supported,
            ErrorCode.Ok,
            T0);

        var json = JsonSerializer.Serialize(dto, ProtocolJson.Options);

        Assert.Contains("\"value\":3110.6", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"value\":\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void 没有租约时state的lease字段必须显式输出null()
    {
        var snapshot = new ControlSnapshot(
            ControlState.Auto,
            StateVersion: 0,
            ManualEntryBlocked: false,
            LastTrigger: null,
            SafeMode: false,
            Lease: null,
            DegradedReason: null);

        var json = JsonSerializer.Serialize(StateDto.ToDto(snapshot), ProtocolJson.Options);

        // M5（SDS §5.5 #69）：state.get 新增恒输出的 guardianPresent（「看门狗缺席」是 UI 必须主动
        // 渲染的状态，不能靠字段缺失暗示）；ToDto(snapshot) 单参形态默认 false。
        Assert.Equal(
            "{\"controlState\":0,\"stateVersion\":0,\"manualEntryBlocked\":false,\"safeMode\":false,\"lease\":null,\"guardianPresent\":false}",
            json);
    }

    [Fact]
    public void 字符串形式的序号必须解析失败()
    {
        const string Json = "{\"id\":\"1\",\"op\":\"state.get\",\"seq\":\"1\",\"v\":1}";

        var parsed = ProtocolJson.TryParseRequest(System.Text.Encoding.UTF8.GetBytes(Json), out var request, out var error);

        Assert.False(parsed);
        Assert.Null(request);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("{\"id\":\"1\",\"op\":\"state.get\",\"seq\":1,\"v\":1,}")]           // 尾逗号
    [InlineData("{\"id\":\"1\",\"op\":\"state.get\",\"seq\":1,/*c*/\"v\":1}")]        // 注释
    [InlineData("{\"id\":\"1\",\"op\":\"state.get\",\"seq\":1,\"v\":\"1\"}")]         // 版本号是字符串
    [InlineData("{\"id\":\"1\",\"op\":\"state.get\",\"seq\":1.5,\"v\":1}")]           // 序号是小数
    [InlineData("not json at all")]                                                  // 根本不是 JSON
    [InlineData("")]                                                                 // 空报文
    public void 宽松形态的报文一律解析失败(string json)
    {
        var parsed = ProtocolJson.TryParseRequest(System.Text.Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(parsed);
        Assert.NotNull(error);
    }

    [Fact]
    public void 超过最大深度的嵌套必须解析失败()
    {
        // 20 层嵌套：深度 20 > MaxDepth(8)。这类报文只有几百字节，靠报文大小上限完全挡不住，
        // 而解析递归会吃掉栈——所以深度上限是独立的一层。
        var nested = string.Concat(Enumerable.Repeat("{\"a\":", 20)) + "1" + new string('}', 20);
        var json = "{\"id\":\"1\",\"op\":\"state.get\",\"seq\":1,\"v\":1,\"args\":" + nested + "}";

        var parsed = ProtocolJson.TryParseRequest(System.Text.Encoding.UTF8.GetBytes(json), out _, out var error);

        Assert.False(parsed);
        Assert.NotNull(error);
    }

    [Fact]
    public void 在深度上限以内的嵌套可以正常解析()
    {
        var nested = string.Concat(Enumerable.Repeat("{\"a\":", 5)) + "1" + new string('}', 5);
        var json = "{\"id\":\"1\",\"op\":\"state.get\",\"seq\":7,\"v\":1,\"args\":" + nested + "}";

        var parsed = ProtocolJson.TryParseRequest(System.Text.Encoding.UTF8.GetBytes(json), out var request, out var error);

        Assert.True(parsed, error);
        Assert.NotNull(request);
        Assert.Equal(7, request.Seq);
        Assert.Equal("state.get", request.Op);
    }

    [Fact]
    public void 字段名大小写不符时不会解析出值()
    {
        // 大小写不敏感会让"同一个字段两个名字"变成合法，客户端与服务端各写一种时谁都不报错。
        const string Json = "{\"Id\":\"1\",\"Op\":\"state.get\",\"Seq\":9,\"V\":1}";

        var parsed = ProtocolJson.TryParseRequest(System.Text.Encoding.UTF8.GetBytes(Json), out var request, out _);

        Assert.True(parsed);
        Assert.NotNull(request);

        // 全大写的字段名被当成"缺失"：Id 为 null、Seq 为 0（分派器据此拒绝）。
        Assert.Null(request.Id);
        Assert.Equal(0, request.Seq);
    }

    [Fact]
    public void 缺少seq与auth的报文能解析但字段为空()
    {
        // 解析器只负责语法：语义判定（"没有 seq 就拒绝"）在分派器里，
        // 这样同一个"缺字段"在 hello 与业务 op 上可以有不同结论。
        const string Json = "{\"id\":\"1\",\"op\":\"fan.set\",\"v\":1}";

        var parsed = ProtocolJson.TryParseRequest(System.Text.Encoding.UTF8.GetBytes(Json), out var request, out var error);

        Assert.True(parsed, error);
        Assert.NotNull(request);
        Assert.Equal(0, request.Seq);
        Assert.Null(request.Auth);
        Assert.Null(request.Args);
    }
}

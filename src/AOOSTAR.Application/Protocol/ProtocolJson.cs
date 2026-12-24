using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AOOSTAR.Application.Protocol;

/// <summary>
/// 协议序列化的<b>唯一</b>配置入口（SDS §4.4.3）。所有请求/响应都必须经过它，
/// 不允许在调用点临时 <c>new JsonSerializerOptions()</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>逐条解释这些开关为什么不能"用默认值"</b>：
/// </para>
/// <list type="bullet">
/// <item><see cref="JsonSerializerOptions.PropertyNamingPolicy"/> = CamelCase：
/// SDS 的字段名是 <c>sessionToken</c> / <c>stateVersion</c> 这种小驼峰，
/// 而 C# 属性是 <c>SessionToken</c>。不显式指定时，线路上的字段名会随属性名一起漂移，
/// 客户端读到的就是 <c>SessionToken</c>——<b>"字段名拼错"是 round-trip 测试抓不到的</b>
/// （同一台机器上序列化再反序列化，两边错得一致）。因此测试里钉死的是 JSON 字面量。</item>
/// <item><see cref="JsonSerializerOptions.PropertyNameCaseInsensitive"/> = false：
/// 大小写不敏感等于把同一个字段认成两个名字，客户端与服务端对"哪个才是规范写法"各执一词时，
/// 谁都不会报错。</item>
/// <item><see cref="JsonSerializerOptions.DefaultIgnoreCondition"/> = WhenWritingNull：
/// 可选的 <c>auth</c> / <c>args</c> / <c>ts</c> 不该出现在 <c>hello</c> 里。
/// <b>但它会连带省略"值为 null 有意义"的字段</b>（例如 <c>reading.value</c> 的 <c>null</c>
/// 表示"读数无效"），所以那些字段必须在 DTO 上用
/// <see cref="JsonIgnoreAttribute"/> 的 <see cref="JsonIgnoreCondition.Never"/> 覆写回来。</item>
/// <item><see cref="JsonSerializerOptions.NumberHandling"/> = <see cref="JsonNumberHandling.Strict"/>：
/// <b>这一条是安全项</b>。放开 <c>AllowReadingFromString</c> 后 <c>"seq":"1"</c> 会被接受，
/// 于是"数字"变成有两种线路写法——重放检测、版本比较、序号单调都建立在一个
/// 可以被两种字面形式表达的值上，任何一处写法不一致的中间层都能让严格递增看起来成立。</item>
/// <item><see cref="JsonSerializerOptions.MaxDepth"/>：见 <see cref="ProtocolConstants.MaxDepth"/>。</item>
/// <item><see cref="JsonSerializerOptions.AllowTrailingCommas"/> = false 与
/// <see cref="JsonSerializerOptions.ReadCommentHandling"/> = Disallow：
/// 二者都是"宽松解析"的入口。允许注释与尾逗号意味着线上格式不是 JSON 而是"类似 JSON"，
/// 那么任何严格实现的客户端与服务端之间都会出现"我发的你能读、你发的我读不了"。</item>
/// </list>
/// <para>
/// <b>枚举一律按数值序列化</b>（<see cref="ErrorCode"/> 的数值是锁定契约，SDS §3.1）。
/// 全部枚举走同一种形式，避免"<c>code</c> 是数字、<c>state</c> 是字符串"这种
/// 需要客户端写两套解析器的形态。
/// </para>
/// </remarks>
public static class ProtocolJson
{
    private static readonly JsonSerializerOptions s_options = CreateOptions();

    /// <summary>序列化/反序列化选项（已只读）。</summary>
    public static JsonSerializerOptions Options => s_options;

    /// <summary>
    /// 解析一个请求信封。<b>任何格式问题都返回 <see langword="false"/> 而不是抛异常</b>：
    /// 调用方（管道读取循环）对"坏报文"的处置是固定的（回 <c>ProtocolMismatch</c> 或断连 + 审计），
    /// 不该让 <see cref="JsonException"/> 决定控制流。
    /// </summary>
    /// <param name="utf8Json">报文体（不含长度前缀）。</param>
    /// <param name="request">解析结果；失败时为 <c>null</c>。</param>
    /// <param name="error">失败原因（进审计，<b>不回显给客户端</b>：区分"字段缺失"与"类型不对"是免费的探测反馈）。</param>
    public static bool TryParseRequest(ReadOnlySpan<byte> utf8Json, out ProtocolRequest? request, out string? error)
    {
        request = null;
        error = null;

        if (utf8Json.IsEmpty)
        {
            error = "空报文";
            return false;
        }

        try
        {
            request = JsonSerializer.Deserialize<ProtocolRequest>(utf8Json, s_options);
        }
        catch (JsonException ex)
        {
            // 收敛理由：解析失败是**输入**问题（截断、类型不符、深度超限、字符串形式的数字），
            // 不是程序缺陷。把 JsonException 转成 false 是为了让调用点只有一条失败路径。
            error = "报文无法解析：" + ex.Message;
            return false;
        }

        if (request is null)
        {
            error = "报文解析为 null";
            return false;
        }

        return true;
    }

    /// <summary>把一个 DTO 序列化进 <c>data</c> 槽位。</summary>
    /// <param name="value">任意 DTO；<c>null</c> 返回 <c>null</c>（信封会把 <c>data</c> 省略）。</param>
    /// <remarks>
    /// 用运行时类型而不是声明的 <see cref="object"/>：否则序列化出来是 <c>{}</c>，
    /// 而这是那种"客户端看到空响应、服务端一切正常"的静默故障。
    /// </remarks>
    public static JsonElement? ToElement(object? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value, value.GetType(), s_options);

    /// <summary>把字节序列化成 UTF-8 JSON（响应体）。</summary>
    public static byte[] SerializeToUtf8Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, s_options);

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.Strict,
            MaxDepth = ProtocolConstants.MaxDepth,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            WriteIndented = false,

            // 中文/度数符号等非 ASCII 字符按 UTF-8 原样写出，不做 \uXXXX 转义。
            // 名字里的 "Unsafe" 指的是"没有做 HTML 转义"（<、>、& 会原样输出），
            // 而本协议的载荷只进命名管道、没有任何 HTML 汇聚点，对端是验签过的本机进程；
            // 反过来，转义会让线路字节与 SDS 里的字面量对不上（"unit":"°C" 变成 \u00B0C），
            // 于是"照着文档写客户端"的人拿到的是一份看起来不同的报文。
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        // 显式钉死解析器：MakeReadOnly 要求选项上已有 TypeInfoResolver，否则抛
        // InvalidOperationException（"must specify a TypeInfoResolver setting"），
        // 而且这个失败发生在静态构造里，表现为整个协议层不可用。
        // 用反射解析器而不是可空回退：null 回退会把上述缺失变成"服务启动后第一次收发才炸"。
        // 本工程不裁剪、不 AOT（依赖 Win32 P/Invoke），反射解析器的启动开销可接受。
        options.TypeInfoResolver = new DefaultJsonTypeInfoResolver();

        // 只读化：任何后续 MakeReadOnly 的时机差异（首次使用才冻结）都会造成
        // "启动早期能改、之后不能改"这种与时间有关的配置，故在这里一次性钉死。
        options.MakeReadOnly();
        return options;
    }
}

/// <summary>
/// 从 <c>args</c> 里按<b>严格类型</b>取字段。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不用 <c>GetProperty(...).GetInt32()</c> 直接写</b>：那会在字段缺失/类型不符时抛
/// <see cref="InvalidOperationException"/> 或 <see cref="KeyNotFoundException"/>，
/// 而这两者都是"程序缺陷"的形态；参数不合法的正确形态是返回 <c>false</c> 让调用方回
/// <c>ProtocolMismatch</c> / <c>OutOfRange</c>。
/// </para>
/// <para>
/// <b>为什么不接受字符串形式的数字</b>：与 <see cref="JsonNumberHandling.Strict"/> 同一理由，
/// 这里再挡一次是因为 <see cref="JsonElement.TryGetInt32"/> 对 <c>"5"</c> 也返回 false——
/// 但它对 <c>5.0</c>（浮点字面量的整数）同样返回 false，所以"比 <see cref="int"/> 宽的整数"
/// 会被显式拒绝而不是静默截断，这正是我们要的方向。
/// </para>
/// </remarks>
public static class ArgsReader
{
    /// <summary>取 <see cref="int"/>；缺失、类型不符或超范围 → <see langword="false"/>。</summary>
    public static bool TryGetInt32(JsonElement? args, string name, out int value)
    {
        value = 0;
        return args is { ValueKind: JsonValueKind.Object } element
            && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt32(out value);
    }

    /// <summary>取可空 <see cref="int"/>：<b>字段缺失或值为 <c>null</c> 都返回 true 且 <paramref name="value"/> 为 <c>null</c></b>。</summary>
    /// <remarks>
    /// 与上面刻意不同：SDS §4.4.4 里 <c>fan.default</c> 的 <c>channel:int?</c> 用 "缺省" 表达"全部通道"，
    /// 若这里也要求字段存在，客户端就得写 <c>"channel":null</c> 才能操作全部通道——
    /// 那等于让一个可选的省略语义变成必填。
    /// </remarks>
    public static bool TryGetOptionalInt32(JsonElement? args, string name, out int? value)
    {
        value = null;

        if (args is not { ValueKind: JsonValueKind.Object } element || !element.TryGetProperty(name, out var property))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>取 <see cref="long"/>（<c>expectedStateVersion</c> / <c>seq</c> 这类）。</summary>
    public static bool TryGetInt64(JsonElement? args, string name, out long value)
    {
        value = 0;
        return args is { ValueKind: JsonValueKind.Object } element
            && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out value);
    }

    /// <summary>取 <see cref="double"/>；<c>NaN</c>/<c>Infinity</c> 无法用 JSON 表达，故只会拿到有限值。</summary>
    public static bool TryGetDouble(JsonElement? args, string name, out double value)
    {
        value = 0;
        return args is { ValueKind: JsonValueKind.Object } element
            && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetDouble(out value)
            && double.IsFinite(value);
    }

    /// <summary>取可空 <see cref="double"/>：缺失或 <c>null</c> → true 且 <c>null</c>（语义见 <see cref="TryGetOptionalInt32"/>）。</summary>
    public static bool TryGetOptionalDouble(JsonElement? args, string name, out double? value)
    {
        value = null;

        if (args is not { ValueKind: JsonValueKind.Object } element || !element.TryGetProperty(name, out var property))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetDouble(out var parsed) || !double.IsFinite(parsed))
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>取 <see cref="bool"/>。</summary>
    public static bool TryGetBoolean(JsonElement? args, string name, out bool value)
    {
        value = false;

        if (args is not { ValueKind: JsonValueKind.Object } element
            || !element.TryGetProperty(name, out var property))
        {
            return false;
        }

        // 只认 JSON 的 true/false：不接受 "true"（字符串形式）或 1/0，理由同 NumberHandling.Strict。
        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = property.GetBoolean();
        return true;
    }

    /// <summary>取可空 <see cref="bool"/>：缺失或 <c>null</c> → true 且 <c>null</c>（语义见 <see cref="TryGetOptionalInt32"/>）。</summary>
    /// <remarks>
    /// <c>power.apply</c> / <c>power.preset</c> 的 <c>userConfirmed</c>（默认 false）与
    /// <c>autoApplyOnBoot</c>（null = 不改）都用"省略 = 缺省值"的语义（SDS v1.2 §8.9），
    /// 不能要求客户端显式写 <c>false</c>。
    /// </remarks>
    public static bool TryGetOptionalBoolean(JsonElement? args, string name, out bool? value)
    {
        value = null;

        if (args is not { ValueKind: JsonValueKind.Object } element || !element.TryGetProperty(name, out var property))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        value = property.GetBoolean();
        return true;
    }

    /// <summary>取可空字符串：缺失或 <c>null</c> → true 且 <c>null</c>（语义见 <see cref="TryGetOptionalInt32"/>）。</summary>
    public static bool TryGetOptionalString(JsonElement? args, string name, out string? value)
    {
        value = null;

        if (args is not { ValueKind: JsonValueKind.Object } element || !element.TryGetProperty(name, out var property))
        {
            return true;
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String || (value = property.GetString()) is null)
        {
            return false;
        }

        return true;
    }

    /// <summary>取字符串；非字符串（含数字/布尔）→ <see langword="false"/>。</summary>
    public static bool TryGetString(JsonElement? args, string name, out string? value)
    {
        value = null;
        return args is { ValueKind: JsonValueKind.Object } element
            && element.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String
            && (value = property.GetString()) is not null;
    }

    /// <summary>
    /// 解读 <c>base64(N bytes)</c> 形态的字段（<c>clientNonce</c> / <c>devToken</c>）。
    /// </summary>
    /// <param name="args">参数字典。</param>
    /// <param name="name">字段名。</param>
    /// <param name="expectedBytes">要求的字节数。</param>
    /// <param name="raw">解码结果；失败时为 <c>null</c>。</param>
    public static bool TryGetBase64(JsonElement? args, string name, int expectedBytes, out byte[]? raw)
    {
        raw = null;

        if (!TryGetString(args, name, out var text) || text is null)
        {
            return false;
        }

        // 上限 512 B：base64 的合法输入长度由 expectedBytes 决定，先挡掉超长串再解码，
        // 否则 Convert.FromBase64String 会为一个 256 KB 的串分配缓冲。
        if (text.Length > 512)
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[512];
        if (!Convert.TryFromBase64String(text, buffer, out var written) || written != expectedBytes)
        {
            return false;
        }

        raw = buffer[..written].ToArray();
        return true;
    }
}

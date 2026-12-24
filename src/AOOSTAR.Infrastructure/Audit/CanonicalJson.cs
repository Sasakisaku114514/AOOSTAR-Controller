using System.Collections;
using System.Globalization;
using System.Text;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 审计记录的规范化 JSON（SDS §7 规则 4）：<b>哈希链能不能对账，全看这一层。</b>
/// </summary>
/// <remarks>
/// <para>
/// 规范形式（写死，改动即等同换链，历史记录全部校验失败）：
/// <list type="bullet">
/// <item>字段名<b>升序</b>（<see cref="StringComparer.Ordinal"/> 而非区域相关比较，
/// 否则同一份数据在 en-US / zh-CN 机器上会算出不同哈希）。</item>
/// <item>键值对之间用 <c>\n</c> 分隔（<b>不是逗号</b>）；数组元素之间同样用 <c>\n</c>。</item>
/// <item>键与值之间用 <c>:</c>。</item>
/// <item>浮点用 <c>"R"</c> 格式（最短往返表示）、整数用不变文化的十进制、不带千分位。</item>
/// <item>时间统一 UTC <c>"o"</c> 格式。</item>
/// <item>枚举按<b>名字</b>（<c>"AuditUnavailable"</c> 而不是 1013）：审计要人读，
/// 而数值契约改不得——名字恰好把「改名 = 篡改」变成可检测事件。</item>
/// <item>字符串转义固定：<c>"</c> <c>\</c> 与控制字符；非 ASCII 原样输出（UTF-8 编码本身是确定的）。</item>
/// </list>
/// </para>
/// <para>
/// <b>顺序无关性</b>是这套规则的验收标准：同样的内容、不同的插入顺序 → 同一个字符串。
/// 哈希链的对账前提就是「内容相同 ⇒ 哈希相同」，靠字典迭代顺序是靠不住的。
/// </para>
/// <para>
/// 未知类型直接抛：哈希输入必须封闭。悄悄走 <c>ToString()</c> 会把「类型名 + 当前文化」
/// 混进哈希，跨机器就再也对不上账。
/// </para>
/// </remarks>
public static class CanonicalJson
{
    /// <summary>键值对分隔符（规范要求为 <c>\n</c>，不是逗号）。</summary>
    public const char PairSeparator = '\n';

    /// <summary>数组元素分隔符（与键值对保持一致）。</summary>
    public const char ItemSeparator = '\n';

    private const char KeyValueSeparator = ':';

    /// <summary>规范化一个字段字典。</summary>
    public static string Serialize(IReadOnlyDictionary<string, object?> value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var builder = new StringBuilder(256);
        WriteValue(builder, value);
        return builder.ToString();
    }

    /// <summary>规范化任意受支持的值（主要用于嵌套内容与测试）。</summary>
    public static string SerializeValue(object? value)
    {
        var builder = new StringBuilder(64);
        WriteValue(builder, value);
        return builder.ToString();
    }

    private static void WriteValue(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                return;
            case string text:
                WriteString(builder, text);
                return;
            case bool flag:
                builder.Append(flag ? "true" : "false");
                return;
            case DateTimeOffset moment:
                WriteString(builder, moment.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                return;
            case DateTime moment:
                WriteString(
                    builder,
                    new DateTimeOffset(DateTime.SpecifyKind(moment, DateTimeKind.Utc))
                        .ToString("o", CultureInfo.InvariantCulture));
                return;
            case double number:
                builder.Append(number.ToString("R", CultureInfo.InvariantCulture));
                return;
            case float number:
                builder.Append(number.ToString("R", CultureInfo.InvariantCulture));
                return;
            case decimal number:
                builder.Append(number.ToString(CultureInfo.InvariantCulture));
                return;
            case Enum enumeration:
                builder.Append(enumeration.ToString());
                return;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                builder.Append(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture));
                return;
            case IReadOnlyDictionary<string, object?> map:
                WriteObject(builder, map);
                return;
            case IEnumerable sequence:
                WriteArray(builder, sequence);
                return;
            default:
                throw new ArgumentException(
                    $"CanonicalJson 不支持类型 {value.GetType().FullName}：哈希输入必须封闭，新增类型需显式定义规范形式。",
                    nameof(value));
        }
    }

    private static void WriteObject(StringBuilder builder, IReadOnlyDictionary<string, object?> map)
    {
        var keys = new List<string>(map.Keys);
        keys.Sort(StringComparer.Ordinal);

        builder.Append('{');
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(PairSeparator);
            }

            WriteString(builder, keys[i]);
            builder.Append(KeyValueSeparator);
            WriteValue(builder, map[keys[i]]);
        }

        builder.Append('}');
    }

    private static void WriteArray(StringBuilder builder, IEnumerable sequence)
    {
        builder.Append('[');
        var first = true;
        foreach (var item in sequence)
        {
            if (!first)
            {
                builder.Append(ItemSeparator);
            }

            WriteValue(builder, item);
            first = false;
        }

        builder.Append(']');
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                default:
                    if (ch < ' ')
                    {
                        builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        builder.Append('"');
    }
}

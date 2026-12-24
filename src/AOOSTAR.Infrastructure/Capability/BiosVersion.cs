using System.Globalization;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// BIOS 版本号，支持区间比较（SDS §4.5 规则 3：BIOS 用 <c>min</c>/<c>max</c> 区间，不是精确相等）。
/// </summary>
/// <remarks>
/// <para>
/// <b>比较规则（写死，不依赖 <see cref="Version"/>）：</b>
/// </para>
/// <list type="number">
/// <item>按 <c>.</c> 分段，逐段比较。</item>
/// <item>段内拆成「数字前缀 + 非数字后缀」：数字前缀按整数比（<c>"4" &lt; "40"</c>），
/// 后缀按序数比（<c>"" &lt; "a"</c>），因此 <c>1.28 &lt; 1.28a &lt; 1.29</c>。</item>
/// <item>段数不等时<b>短者补一段 "0" 空后缀</b>（值语义的补零），所以 <c>1.28 == 1.28.0</c>。</item>
/// </list>
/// <para>
/// <b>为什么不用 <see cref="Version"/>：</b><see cref="Version"/> 解析不了 <c>1.28a</c>（厂商固件常见），
/// 且它把缺省分量当作 <c>-1</c>（<c>1.28 &lt; 1.28.0</c>），语义与「补零」相反。
/// </para>
/// <para>
/// <b><c>1.4</c> vs <c>1.40</c> 的判定：<c>1.4 &lt; 1.40</c></b>。
/// 理由：这是<b>厂商书写</b>的版本串，不是小数；<c>04</c> 与 <c>4</c> 在同一厂商的命名习惯里不会等价
/// （例如 ASUS 的 <c>1.04</c> 与 <c>1.4</c> 是两个不同步进）。因此不能按十进制小数折叠。
/// 代价：若某个机型把 <c>1.40</c> 写成 <c>1.4</c>，区间 <c>[1.40, …]</c> 会判不命中——
/// <b>这个方向是安全的</b>（保守 → 落到 <c>default</c> → <c>Unsupported</c>），且由配置作者用实测串对齐。
/// </para>
/// <para>
/// 未指定（<c>default</c>）的实例小于任何已指定版本，用于表达「该侧不设界」。
/// </para>
/// </remarks>
public readonly struct BiosVersion : IComparable<BiosVersion>, IEquatable<BiosVersion>
{
    private readonly string? _text;

    private BiosVersion(string text) => _text = text;

    /// <summary>规范化后的原始文本（未指定时为空串）。</summary>
    public string Text => _text ?? string.Empty;

    /// <summary>是否携带版本值。</summary>
    public bool IsSpecified => _text is not null;

    /// <summary>
    /// 解析 BIOS 版本串。允许的形态：<c>1.28</c>、<c>1.40</c>、<c>2.10</c>、<c>1.28a</c>、<c>1.28.3</c>。
    /// </summary>
    /// <remarks>
    /// 拒绝：空、非数字开头、含 <c>.</c>/ASCII 字母/数字以外的字符、空段（<c>1..2</c>）、
    /// 数字段溢出 64 位。<b>拒绝即配置错误</b>，由调用方转成 <c>Unsupported</c> 诊断。
    /// </remarks>
    public static bool TryParse(string? text, out BiosVersion version)
    {
        version = default;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        if (!char.IsAsciiDigit(trimmed[0]))
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (ch != '.' && !char.IsAsciiLetterOrDigit(ch))
            {
                return false;
            }
        }

        foreach (var segment in trimmed.Split('.'))
        {
            if (segment.Length == 0)
            {
                return false;
            }

            var digits = 0;
            while (digits < segment.Length && char.IsAsciiDigit(segment[digits]))
            {
                digits++;
            }

            if (digits > 0
                && !long.TryParse(segment.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }

        version = new BiosVersion(trimmed);
        return true;
    }

    /// <inheritdoc />
    public int CompareTo(BiosVersion other)
    {
        if (_text is null)
        {
            return other._text is null ? 0 : -1;
        }

        if (other._text is null)
        {
            return 1;
        }

        var left = _text.Split('.');
        var right = other._text.Split('.');
        var count = Math.Max(left.Length, right.Length);

        for (var i = 0; i < count; i++)
        {
            // 短者补 0（等价于"值语义补零"）：1.28 == 1.28.0。
            var l = i < left.Length ? left[i] : "0";
            var r = i < right.Length ? right[i] : "0";

            var cmp = CompareSegment(l, r);
            if (cmp != 0)
            {
                return cmp < 0 ? -1 : 1;
            }
        }

        return 0;
    }

    /// <inheritdoc />
    public bool Equals(BiosVersion other) => CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is BiosVersion other && Equals(other);

    /// <summary>
    /// 相等性是语义相等（<c>1.28 == 1.28.0</c>），跨文本不同，因此只能用常量哈希保证契约成立。
    /// 本类型不做字典键，性能无关。
    /// </summary>
    public override int GetHashCode() => 0;

    /// <inheritdoc />
    public override string ToString() => Text;

    /// <summary>小于。</summary>
    public static bool operator <(BiosVersion left, BiosVersion right) => left.CompareTo(right) < 0;

    /// <summary>大于。</summary>
    public static bool operator >(BiosVersion left, BiosVersion right) => left.CompareTo(right) > 0;

    /// <summary>小于等于。</summary>
    public static bool operator <=(BiosVersion left, BiosVersion right) => left.CompareTo(right) <= 0;

    /// <summary>大于等于。</summary>
    public static bool operator >=(BiosVersion left, BiosVersion right) => left.CompareTo(right) >= 0;

    /// <summary>相等。</summary>
    public static bool operator ==(BiosVersion left, BiosVersion right) => left.CompareTo(right) == 0;

    /// <summary>不等。</summary>
    public static bool operator !=(BiosVersion left, BiosVersion right) => left.CompareTo(right) != 0;

    private static int CompareSegment(string left, string right)
    {
        SplitSegment(left, out var leftNumber, out var leftSuffix);
        SplitSegment(right, out var rightNumber, out var rightSuffix);

        var cmp = leftNumber.CompareTo(rightNumber);
        return cmp != 0 ? cmp : string.CompareOrdinal(leftSuffix, rightSuffix);
    }

    private static void SplitSegment(string segment, out long number, out string suffix)
    {
        number = 0;

        var digits = 0;
        while (digits < segment.Length && char.IsAsciiDigit(segment[digits]))
        {
            digits++;
        }

        if (digits > 0)
        {
            // TryParse 已在解析期校验过，这里不会溢出；防御性地忽略失败（退化为 0）。
            _ = long.TryParse(
                segment.AsSpan(0, digits),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out number);
        }

        suffix = segment[digits..];
    }
}

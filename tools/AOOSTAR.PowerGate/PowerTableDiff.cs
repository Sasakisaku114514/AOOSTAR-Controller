using System.Globalization;
using System.Security.Cryptography;

namespace AOOSTAR.PowerGate;

/// <summary>
/// 两份 PM table dump 的逐字节 diff（G4 判据工具：全量 0xD54 diff 是 PROCHOT 判据的升级形态）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么 diff 是独立类</b>：它是 G4 取证的<b>判据本体</b>（"写后除预期分量外全表不变"），
/// 必须能被 A 类用例直接钉死（相同 → identical、单字节差 → 精确偏移），而不是藏在控制台
/// Main 的分支里无法测试。G4 的证据效力取决于这条逻辑的正确性，它的正确性必须可验证。
/// </para>
/// <para>
/// <b>为什么逐字节而不是逐 float</b>：判据是"全表不变"，任何字段（float / 标量 / 填充字节）的
/// 意外变化都是证据。按 float 解读会漏掉非 float 区域的变化，还会把 NaN/位模式差异误判成相等。
/// </para>
/// </remarks>
public static class PowerTableDiff
{
    /// <summary>单处差异：偏移（0 基）+ 前后字节值。</summary>
    /// <param name="Offset">差异字节在文件中的偏移。</param>
    /// <param name="Before">写前（before 文件）的字节值。</param>
    /// <param name="After">写后（after 文件）的字节值。</param>
    public readonly record struct ByteDifference(int Offset, byte Before, byte After);

    /// <summary>diff 结论。</summary>
    /// <param name="Identical">两份内容是否完全一致（含长度）。</param>
    /// <param name="BeforeLength">before 文件长度（字节）。</param>
    /// <param name="AfterLength">after 文件长度（字节）。</param>
    /// <param name="BeforeSha256">before 的 SHA-256（取证可复核）。</param>
    /// <param name="AfterSha256">after 的 SHA-256。</param>
    /// <param name="Differences">
    /// 差异列表（按偏移升序）；<see cref="Identical"/> 为 true 时恒为空。
    /// 长度不齐时以公共前缀做逐字节比较，尾部多出的长度差以 <see cref="LengthMismatch"/> 表达。
    /// </param>
    /// <param name="LengthMismatch">长度是否不一致。</param>
    public sealed record Result(
        bool Identical,
        int BeforeLength,
        int AfterLength,
        string BeforeSha256,
        string AfterSha256,
        IReadOnlyList<ByteDifference> Differences,
        bool LengthMismatch);

    /// <summary>对两份 dump 做逐字节 diff。</summary>
    /// <param name="before">写前 dump 的全部字节。</param>
    /// <param name="after">写后 dump 的全部字节。</param>
    public static Result Compare(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
    {
        var commonLength = Math.Min(before.Length, after.Length);
        var differences = new List<ByteDifference>();

        for (var i = 0; i < commonLength; i++)
        {
            if (before[i] != after[i])
            {
                differences.Add(new ByteDifference(i, before[i], after[i]));
            }
        }

        var lengthMismatch = before.Length != after.Length;
        var identical = !lengthMismatch && differences.Count == 0;

        return new Result(
            identical,
            before.Length,
            after.Length,
            Sha256(before),
            Sha256(after),
            differences,
            lengthMismatch);
    }

    /// <summary>读文件后 diff（工具主路径；文件不存在的异常由调用方转成 JSON 错误）。</summary>
    public static Result CompareFiles(string beforePath, string afterPath) =>
        Compare(File.ReadAllBytes(beforePath), File.ReadAllBytes(afterPath));

    /// <summary>结果转 JSON 兼容的对象（差异字节用 0x 前缀十六进制，人读与程序读两便）。</summary>
    public static object ToJsonPayload(Result result) => new
    {
        identical = result.Identical,
        lengthMismatch = result.LengthMismatch,
        before = new { lengthBytes = result.BeforeLength, sha256 = result.BeforeSha256 },
        after = new { lengthBytes = result.AfterLength, sha256 = result.AfterSha256 },
        differenceCount = result.Differences.Count,
        differences = result.Differences
            .Select(d => new
            {
                offset = string.Create(CultureInfo.InvariantCulture, $"0x{d.Offset:X4}"),
                offsetDecimal = d.Offset,
                before = string.Create(CultureInfo.InvariantCulture, $"0x{d.Before:X2}"),
                after = string.Create(CultureInfo.InvariantCulture, $"0x{d.After:X2}"),
            })
            .ToArray(),
    };

    private static string Sha256(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes));
}

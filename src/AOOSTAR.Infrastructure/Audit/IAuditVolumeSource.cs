namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 审计分卷的枚举口。<b>存在的理由是可观测</b>：核对快路径的收益只有"枚举次数不随追加次数增长"
/// 这一个可测事实，直接调 <see cref="Directory.GetFiles(string, string)"/> 的话这条事实无法断言。
/// </summary>
public interface IAuditVolumeSource
{
    /// <summary>列出 <paramref name="logDirectory"/> 下属于 <paramref name="chainName"/> 的全部分卷。</summary>
    /// <returns>按 <see cref="StringComparer.Ordinal"/> 排好序的绝对路径；目录不存在时返回空数组。</returns>
    string[] EnumerateChainFiles(string logDirectory, string chainName);
}

/// <summary>生产实现：按 <c>{chainName}-*.log</c> 枚举，顺序只用于错误报告的稳定性。</summary>
public sealed class DirectoryAuditVolumeSource : IAuditVolumeSource
{
    /// <inheritdoc />
    public string[] EnumerateChainFiles(string logDirectory, string chainName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(chainName);

        if (!Directory.Exists(logDirectory))
        {
            return Array.Empty<string>();
        }

        var files = Directory.GetFiles(logDirectory, $"{chainName}-*.log");

        // 排序只为「解析失败时报告顺序稳定」，<b>不代表链顺序</b>：核对是按 seq 归并的。
        Array.Sort(files, StringComparer.Ordinal);
        return files;
    }
}

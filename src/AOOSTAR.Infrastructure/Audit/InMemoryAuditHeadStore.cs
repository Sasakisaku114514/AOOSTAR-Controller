namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 内存审计头（测试用）。可注入失败，用来验证 fail-closed 路径。
/// </summary>
public sealed class InMemoryAuditHeadStore : IAuditHeadStore
{
    private readonly object _sync = new();
    private readonly Dictionary<string, (long Seq, string Hash)> _heads = new(StringComparer.Ordinal);

    /// <summary>模拟 HKLM 不可写：<see cref="Set"/> 抛异常。</summary>
    public bool FailOnSet { get; set; }

    /// <summary>成功写够这么多条之后开始失败（<c>null</c> = 不启用）。</summary>
    public int? FailAfterSets { get; set; }

    /// <summary>模拟注册表读取故障：<see cref="TryGet"/> 抛异常。</summary>
    public bool FailOnGet { get; set; }

    /// <summary>成功写入次数（测试断言「一条都没提交」时用）。</summary>
    public int SetCount { get; private set; }

    /// <inheritdoc />
    public bool TryGet(string chain, out long seq, out string lastHash)
    {
        lock (_sync)
        {
            if (FailOnGet)
            {
                throw new InvalidOperationException("注入的审计头读取失败。");
            }

            if (_heads.TryGetValue(chain, out var head))
            {
                seq = head.Seq;
                lastHash = head.Hash;
                return true;
            }

            seq = 0;
            lastHash = AuditRecord.GenesisPrevHash;
            return false;
        }
    }

    /// <inheritdoc />
    public void Set(string chain, long seq, string lastHash)
    {
        lock (_sync)
        {
            if (FailOnSet || (FailAfterSets is { } limit && SetCount >= limit))
            {
                throw new IOException("注入的审计头写入失败（模拟 HKLM 不可写）。");
            }

            _heads[chain] = (seq, lastHash);
            SetCount++;
        }
    }

    /// <summary>丢弃某条链的头（测试模拟「头丢失」）。</summary>
    public bool Remove(string chain)
    {
        lock (_sync)
        {
            return _heads.Remove(chain);
        }
    }
}

using AOOSTAR.Domain;
using AOOSTAR.Infrastructure;
using AOOSTAR.Infrastructure.Audit;

namespace AOOSTAR.Guardian;

/// <summary>
/// Guardian 审计链门面（M5 计划 §2.2 交付物 9）：链名 <c>guardian</c>，
/// 落盘 <c>%ProgramData%\AOOSTARController\audit\guardian-yyyyMM.log</c>，actor = <c>guardian</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>与服务链（svc）的关系</b>：<see cref="AuditWriter"/> 的链是<b>文件级</b>的——
/// 不同链名 = 不同文件 = 独立 prevHash 链（SDS §7 规则 1，跨进程不共享一条链）。
/// 因此直接以链名 <c>guardian</c> 构造 <see cref="AuditWriter"/> 即得独立链，
/// 无需任何新的哈希逻辑；审计头同样在注册表（<c>HKLM\...\AuditHead\guardian</c>）。
/// </para>
/// <para>
/// <b>为什么审计失败不阻塞 Guardian</b>：与服务侧 <c>ServiceAuditSink</code> 同理——
/// Guardian 记的是已发生的事实（判死、回退、拉起），没有「拒绝」选项；
/// 审计不可用时只能留诊断继续。差别在于：Guardian 的安全动作（回退/拉起）不依赖审计结论，
/// 阻塞只会让看门狗失明，那比丢一条日志危险得多。
/// </para>
/// </remarks>
public sealed class GuardianAuditSink
{
    /// <summary>链名（SDS §7：guardian 链）。</summary>
    public const string ChainName = "guardian";

    /// <summary>审计主体（SDS §7）。</summary>
    public const string Actor = "guardian";

    private readonly AuditWriter _writer;
    private readonly Action<string>? _warn;

    /// <summary>按路径创建（目录由 <see cref="AuditWriter"/> 构造时创建；不可用 = 配置错误，向上抛）。</summary>
    /// <param name="paths">路径（<see cref="HostPaths.AuditDirectory"/>）。</param>
    /// <param name="warn">诊断回调（审计不可用时留痕；null = 丢弃）。</param>
    public GuardianAuditSink(HostPaths paths, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _writer = new AuditWriter(ChainName, paths.AuditDirectory, new RegistryAuditHeadStore());
        _warn = warn;
    }

    /// <summary>按已建好的写入器创建（测试注入内存头存储用）。</summary>
    public GuardianAuditSink(AuditWriter writer, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        _writer = writer;
        _warn = warn;
    }

    /// <summary>链文件所在目录（诊断用）。</summary>
    public string LogDirectory => _writer.LogDirectory;

    /// <summary>
    /// 追加一条审计；失败折成 false + 诊断（不抛，理由见类型注释）。
    /// </summary>
    public bool TryAppend(
        DateTimeOffset now,
        string op,
        string result,
        ErrorCode code,
        IReadOnlyDictionary<string, object?>? args = null)
    {
        try
        {
            _writer.Append(now, Actor, op, result, code, args);
            return true;
        }
        catch (AuditUnavailableException ex)
        {
            // 审计头不可写（HKLM 无权限）或日志不可写：预期内的运行状态，留诊断继续。
            _warn?.Invoke("audit-unavailable:" + op + ":" + ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 其它缺陷（参数类型、序列化）：同样不得穿透到 tick 循环。
            _warn?.Invoke("audit-fault:" + op + ":" + ex.GetType().Name);
            return false;
        }
    }
}

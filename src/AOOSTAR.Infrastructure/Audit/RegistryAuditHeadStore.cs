using System.Security;
using AOOSTAR.Domain;
using Microsoft.Win32;

namespace AOOSTAR.Infrastructure.Audit;

/// <summary>
/// 注册表审计头（SDS §7）：<c>HKLM\SOFTWARE\AOOSTARController\AuditHead\{svc|guardian}</c>，
/// 每链一个 <c>head</c> 值，内容为 <see cref="AuditHeadBlob"/> 定义的 40 字节 <c>REG_BINARY</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>单值写入</b>：<c>{seq, lastHash}</c> 编码成一个二进制值，一次 <c>SetValue</c> 落盘。
/// 分成两个值写的话，进程崩在两次写之间就会留下错配的头，下次启动必报 <c>HeadMismatch</c>，
/// 每次崩溃都要人工介入——这是「建议采纳」的核心动机。
/// </para>
/// <para>
/// <b>不可写即失败</b>（SDS §7 规则 3）：抛 <see cref="AuditUnavailableException"/>，
/// <b>不降级到文件</b>。文件与审计日志同权限级，能改日志的人也能改头，降级等于自己把
/// 「尾截断检测」这条唯一防线拆了。
/// </para>
/// <para>
/// ACL 由部署侧设置（SYSTEM RW / Admins R）；本类只按当前进程身份访问，
/// 因此非特权进程<b>读得到、写不了</b>——正是服务 vs 普通用户应有的形态。
/// </para>
/// </remarks>
public sealed class RegistryAuditHeadStore : IAuditHeadStore
{
    private const string RootPath = @"SOFTWARE\AOOSTARController\AuditHead";
    private const string HeadValueName = "head";

    private readonly RegistryKey _rootKey;
    private readonly string _rootPath;
    private readonly string _displayRoot;

    /// <summary>生产形态：<c>HKLM\SOFTWARE\AOOSTARController\AuditHead</c>。</summary>
    public RegistryAuditHeadStore()
        : this(Registry.LocalMachine, RootPath)
    {
    }

    /// <summary>
    /// 指定根键与相对路径（<b>仅测试与诊断用</b>）。
    /// </summary>
    /// <param name="rootKey">根键（生产 = <see cref="Registry.LocalMachine"/>；测试 = <see cref="Registry.CurrentUser"/>）。</param>
    /// <param name="rootPath">相对路径（每链一个子键建在它下面）。</param>
    /// <remarks>
    /// 存在的唯一理由：三态语义（键缺失 / 值缺失 / 长度不符 / 类型不符）必须在<b>不碰 HKLM</b>
    /// 的前提下可测——写 HKLM 需要管理员，而"测试不该要求管理员权限"是本项目对审计头存储的
    /// 一贯约束（见 <see cref="InMemoryAuditHeadStore"/> 的存在理由）。生产路径恒用无参构造。
    /// </remarks>
    public RegistryAuditHeadStore(RegistryKey rootKey, string rootPath)
    {
        ArgumentNullException.ThrowIfNull(rootKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        _rootKey = rootKey;
        _rootPath = rootPath;

        // 理由串要能指回真实位置：测试用 HKCU 时写成 HKLM\... 会误导排障。
        _displayRoot = rootKey.Name + @"\" + rootPath;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>三态，不是两态</b>（B7）：只有「子键根本不存在」才返回 <c>false</c>（= 真首写）。
    /// 键在但值缺失 / 类型不是 <c>REG_BINARY</c> / 长度不是 40 都<b>抛</b>——
    /// 它们与「头被删了一半 / 被换成别的东西」不可区分，按 false 处理等于让上层的
    /// fail-closed 变成「先写 genesis 再说」，370 的 seq 2565 → 1 就是这么来的。
    /// </remarks>
    public bool TryGet(string chain, out long seq, out string lastHash)
    {
        ValidateChain(chain);

        seq = 0;
        lastHash = AuditRecord.GenesisPrevHash;

        try
        {
            using var key = _rootKey.OpenSubKey($@"{_rootPath}\{chain}", writable: false);
            if (key is null)
            {
                // 唯一允许的「不存在」：子键没有。这是升级前从未写过该链的形态。
                return false;
            }

            var valueNames = key.GetValueNames();
            if (Array.IndexOf(valueNames, HeadValueName) < 0)
            {
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"审计头 {_displayRoot}\\{chain} 存在，但值 {HeadValueName} 缺失（头被删或被改写）。");
            }

            // 不展开环境变量：即使有人把它写成 REG_EXPAND_SZ，也要按原样判类型，别替它"修好"。
            if (key.GetValue(HeadValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not byte[] blob)
            {
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"审计头 {_displayRoot}\\{chain}\\{HeadValueName} 类型不是 REG_BINARY" +
                    $"（实际 {key.GetValueKind(HeadValueName)}），视为无法读取的头。");
            }

            if (blob.Length != AuditHeadBlob.Size)
            {
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"审计头 {_displayRoot}\\{chain}\\{HeadValueName} 长度 {blob.Length} 字节，期望 {AuditHeadBlob.Size}（头被截断或替换）。");
            }

            if (!AuditHeadBlob.TryDecode(blob, out seq, out lastHash))
            {
                // 长度已核对过，走到这里说明解码契约与长度判据分叉了——按读不出处理，不猜。
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"审计头 {_displayRoot}\\{chain}\\{HeadValueName} 无法解码为 {{seq, hash}}。");
            }

            return true;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"读取审计头 {_displayRoot}\\{chain} 失败：{ex.Message}",
                ex);
        }
    }

    /// <inheritdoc />
    public void Set(string chain, long seq, string lastHash)
    {
        ValidateChain(chain);

        byte[] blob;
        try
        {
            blob = AuditHeadBlob.Encode(seq, lastHash);
        }
        catch (ArgumentException ex)
        {
            // 编码失败是调用方 bug，但绝不能让「写了一半的头」落到注册表里。
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"审计头编码失败（seq={seq}）：{ex.Message}",
                ex);
        }

        try
        {
            using var key = _rootKey.CreateSubKey($@"{_rootPath}\{chain}", writable: true);
            if (key is null)
            {
                throw new AuditUnavailableException(
                    ErrorCode.AuditUnavailable,
                    $"无法创建审计头键 {_displayRoot}\\{chain}（不可写即失败，不降级到文件）。");
            }

            // 原子单位：一次写入 40 字节，不存在「新 seq + 旧 hash」的中间态。
            key.SetValue(HeadValueName, blob, RegistryValueKind.Binary);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // fail-closed：HKLM 不可写 → AuditUnavailable，写类 op 必须被拒绝（SDS §7 规则 5）。
            throw new AuditUnavailableException(
                ErrorCode.AuditUnavailable,
                $"写入审计头 {_displayRoot}\\{chain} 失败（不可写即失败，不降级到文件）：{ex.Message}",
                ex);
        }
    }

    /// <summary>链名会拼进注册表路径，必须是受限字符集，避免路径注入。</summary>
    private static void ValidateChain(string chain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chain);

        foreach (var ch in chain)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
            {
                throw new ArgumentException($"链名只允许 [A-Za-z0-9-]，实际 \"{chain}\"。", nameof(chain));
            }
        }
    }
}

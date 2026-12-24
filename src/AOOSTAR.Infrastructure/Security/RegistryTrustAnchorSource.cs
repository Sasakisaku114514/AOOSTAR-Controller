using System.Security;
using Microsoft.Win32;

namespace AOOSTAR.Infrastructure.Security;

/// <summary>
/// 从注册表读安装器写入的信任锚（SDS §4.4.6）：
/// <c>HKLM\SOFTWARE\AOOSTARController\Trust\CertThumbprints</c>，类型 <c>REG_MULTI_SZ</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是 HKLM 而不是配置文件：</b>这是链条的根。安装器本身是签名产物（SmartScreen/SAC 校验），
/// 写 HKLM 需要管理员；而 <c>%ProgramFiles%</c> 下的 <c>capability.json</c> 是"被验证对象"，
/// 不能同时充当验证者。两者必须落在不同的信任域里。
/// </para>
/// <para>
/// <b>强制 64 位视图</b>：服务是 x64，但若将来有 32 位宿主调用，WOW64 重定向会让它读到
/// <c>WOW6432Node</c> 下的空键——表现为"锚缺失 → 全部能力不可用"，一个很难查的现场故障。
/// 显式 <see cref="RegistryView.Registry64"/> 消除这个歧义。
/// </para>
/// <para>
/// <b>失败一律返回"缺失"</b>：键不存在、值不存在、类型不是 <c>REG_MULTI_SZ</c>、无权限读取——
/// 全部等价于"未安装"。绝不退化成"空白名单 → 接受任意签名"。
/// </para>
/// </remarks>
public sealed class RegistryTrustAnchorSource : ITrustAnchorSource
{
    /// <summary>生产键路径（相对 HKLM）。</summary>
    public const string DefaultSubKey = @"SOFTWARE\AOOSTARController\Trust";

    /// <summary>值名。</summary>
    public const string ValueName = "CertThumbprints";

    private readonly RegistryHive _hive;
    private readonly string _subKey;

    /// <summary>生产用：<c>HKLM\SOFTWARE\AOOSTARController\Trust\CertThumbprints</c>。</summary>
    public RegistryTrustAnchorSource()
        : this(RegistryHive.LocalMachine, DefaultSubKey)
    {
    }

    /// <summary>
    /// 指定配置单元与子键。<b>仅为测试注入</b>（用 HKCU 子键验证 <c>REG_MULTI_SZ</c> 解析），
    /// 生产组合根必须用无参构造。
    /// </summary>
    /// <param name="hive">配置单元。</param>
    /// <param name="subKey">子键路径。</param>
    public RegistryTrustAnchorSource(RegistryHive hive, string subKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subKey);

        _hive = hive;
        _subKey = subKey;
    }

    /// <inheritdoc />
    public TrustAnchorSnapshot Load()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(_hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(_subKey, writable: false);

            if (key is null)
            {
                return TrustAnchorSnapshot.Missing(
                    $"未安装：注册表锚不存在（{_hive}\\{_subKey}）。");
            }

            if (key.GetValue(ValueName) is not { } value)
            {
                return TrustAnchorSnapshot.Missing(
                    $"未安装：注册表锚缺少值 {ValueName}（{_hive}\\{_subKey}）。");
            }

            if (value is not string[] raw)
            {
                return TrustAnchorSnapshot.Missing(
                    $"注册表锚类型不是 REG_MULTI_SZ（实际 {key.GetValueKind(ValueName)}）。");
            }

            var anchors = TrustAnchorSet.Create(raw);
            if (anchors.Count == 0)
            {
                return TrustAnchorSnapshot.Missing("未安装：注册表锚为空（REG_MULTI_SZ 里没有有效指纹）。");
            }

            return new TrustAnchorSnapshot(anchors, null);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // 读不到 = 不知道信任谁。不能"当作没限制"。
            return TrustAnchorSnapshot.Missing($"注册表锚不可读：{ex.Message}（视为未安装）");
        }
    }
}

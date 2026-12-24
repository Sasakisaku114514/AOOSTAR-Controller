namespace AOOSTAR.Infrastructure.Security;

/// <summary>信任锚快照。</summary>
/// <param name="CertThumbprints">允许的证书指纹（已规范化，见 <see cref="TrustAnchorSet"/>）。空集 = 没有信任根。</param>
/// <param name="Detail">读取失败/缺失的原因（进审计，解释为什么全部能力不可用）。</param>
public sealed record TrustAnchorSnapshot(IReadOnlySet<string> CertThumbprints, string? Detail)
{
    /// <summary>是否读到了可用锚。</summary>
    public bool HasAnchors => CertThumbprints.Count > 0;

    /// <summary>锚缺失。</summary>
    public static TrustAnchorSnapshot Missing(string detail) => new(TrustAnchorSet.Empty, detail);
}

/// <summary>
/// 信任锚的来源（SDS §4.4.6）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么必须有这一层：</b><c>capability.json</c> 自己带 <c>trust.certThumbprints</c>。
/// 若直接拿它当验签白名单，就是"用配置证明配置"——攻击者改配置的同时把锚也改成自己的证书即可自洽。
/// 真正的根必须是<b>安装器</b>写入的、配置无法触及的位置（HKLM）。
/// </para>
/// <para>
/// 生产实现只有 <see cref="RegistryTrustAnchorSource"/>；测试注入静态实现。
/// 接口返回快照而不是抛异常：锚缺失是<b>预期的运行状态</b>（未安装、便携运行），
/// 必须变成"能力全部不可用 + 诊断"，而不是启动崩溃。
/// </para>
/// </remarks>
public interface ITrustAnchorSource
{
    /// <summary>读取安装器写入的锚。实现不应抛异常（抛出会被调用方当作"缺失"）。</summary>
    TrustAnchorSnapshot Load();
}

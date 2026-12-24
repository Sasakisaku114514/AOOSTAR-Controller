namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// 无条件放行的验签器。
/// </summary>
/// <remarks>
/// <para>
/// <b style="color:#b00">仅测试用。禁止用于发布构建。</b>
/// </para>
/// <para>
/// 它让"任何能写 <c>%ProgramFiles%\AOOSTARController\capability.json</c> 的人"直接决定本机的能力集合，
/// 包括把 <c>FR-06.fan.manual</c> 打开成 <c>Supported</c>。安装目录 ACL 只挡住普通用户，
/// 挡不住管理员级恶意软件，也挡不住"升级包被替换"。
/// </para>
/// <para>
/// <b>防误用</b>：
/// </para>
/// <list type="bullet">
/// <item>本类型只应出现在 <c>tests/</c> 工程的<b>源码字面量</b>里，发布产物中不得出现（CI grep 项）；</item>
/// <item>生产组合根（M4）必须硬编码 <see cref="CmsSignatureVerifier"/>，不得把它做成可配置开关；</item>
/// <item>类型名刻意不含 <c>Test</c> 之外的修饰，便于 CI 用 <c>MetadataLoadContext</c> 断言产物里没有它。</item>
/// </list>
/// </remarks>
public sealed class AlwaysTrustVerifier : ISignatureVerifier
{
    /// <summary>共享实例（无状态）。</summary>
    public static AlwaysTrustVerifier Instance { get; } = new();

    /// <inheritdoc />
    public SignatureVerificationResult Verify(string contentPath, string? signaturePath = null) =>
        SignatureVerificationResult.Trusted("AlwaysTrustVerifier：无条件放行（仅测试）。");
}

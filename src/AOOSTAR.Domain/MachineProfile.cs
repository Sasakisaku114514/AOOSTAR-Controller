namespace AOOSTAR.Domain;

/// <summary>
/// 机型档案的来源（这条"当前生效"的值是哪儿来的）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么三态而不是只存"谁选的"</b>：<see cref="MachineProfileResolver.Resolve"/>
/// 的三条规则按"软件内显式 &gt; 安装器 &gt; 自动检测"取值，来源决定界面如何向用户交代
/// （「来源：软件内 / 安装器 / 默认」）；来源同时是排障锚——部署记录里的一条 GEM12
/// 到底是装机的人选的，还是程序默认的，必须一眼可辨。
/// </para>
/// </remarks>
public enum MachineProfileOrigin
{
    /// <summary>谁都没选过：按自动检测走（= 出厂默认）。</summary>
    Default = 0,

    /// <summary>安装器写进 HKLM 的值被采用（用户在软件内从未选过）。</summary>
    Installer = 1,

    /// <summary>用户在软件内显式选过（含显式选「自动」）。</summary>
    User = 2,
}

/// <summary>
/// 本次生效的机型档案：机器型号意愿 + CPU 型号 token + 来源。
/// </summary>
/// <remarks>
/// <para>
/// <b>Model 存的是"意愿"而不是检测结果</b>：<see cref="MachineModel.Auto"/> 会原样保留，
/// 检测只在渲染时做（<see cref="MachineModelResolver.Resolve"/>）。意愿进持久化与日志，
/// 检测结果只上屏——混在一起时，"用户选了自动"会被静默改写成"用户选了 GEM12"，
/// 下一次安装器值是否该被采用就判断不了了。
/// </para>
/// <para>
/// <b>CpuToken 为空串 = 未识别/未指定</b>：与 <see cref="MachineCatalog.DetectCpu"/> 的
/// 空串约定一致；<c>other</c> 只在用户显式选择时出现。
/// </para>
/// </remarks>
/// <param name="Model">机器型号意愿（原始值，不做检测替换）。</param>
/// <param name="CpuToken">CPU 型号 token（空串 = 未识别/未指定）。</param>
/// <param name="Origin">本档案的来源。</param>
public readonly record struct MachineProfile(MachineModel Model, string CpuToken, MachineProfileOrigin Origin);

/// <summary>
/// 机型档案的预留读取口（M14 只留接口，capability 匹配<b>本批不接线</b>）。
/// </summary>
/// <remarks>
/// <b>为什么现在就定接口</b>：后续按机型/CPU 分支的能力判定必须只从这一个口取值——
/// 各自直接读偏好/注册表，就会在"偏好文件损坏回落默认"这类边界上各写一套，
/// 行为分叉只会在特定机器上出现。实现本接口的注入点由壳层提供。
/// </remarks>
public interface IMachineProfileProvider
{
    /// <summary>当前生效的机型档案。</summary>
    MachineProfile Current { get; }
}

/// <summary>
/// 机型档案解析器：把"软件内偏好 / 安装器值 / 检测串"三路输入折成一份当前生效的档案。
/// </summary>
/// <remarks>
/// <para>
/// <b>优先级为什么是"软件内显式 &gt; 安装器 &gt; 自动检测"</b>（SDS v1.0 §2.3，顺序即优先级）：
/// 软件内显式选择是用户在本机上做的最新决定，必须压过装机时写下的记录；
/// 安装器值是装机人的明确意愿，必须压过"程序自己猜"；
/// 自动检测排在最后，是因为它识别不了时只能"承认认不出来"，永远不该顶掉任何一方。
/// </para>
/// <para>
/// <b>Unset 与 ExplicitAuto 必须可区分</b>：这是安装器值能被采用的唯一前提——
/// 用户从没在软件内选过 ≠ 用户选了自动。压平了之后，装完机打开设置页一次（哪怕没动）
/// 安装器写下的机型就永远失效，或者反过来软件内永远显示装机时的旧型号。
/// </para>
/// </remarks>
public static class MachineProfileResolver
{
    /// <summary>
    /// 解析出当前生效的机型档案。
    /// </summary>
    /// <param name="userModel">软件内保存的机型意愿。</param>
    /// <param name="userSource">软件内偏好的来源三态。</param>
    /// <param name="userCpu">软件内保存的 CPU token（空/空白 = 未选过）。</param>
    /// <param name="installerModel">安装器写下的机型（HKLM）。</param>
    /// <param name="installerCpu">安装器写下的 CPU token（空 = 未写）。</param>
    /// <param name="detectedName">检测到的硬件报告串（可为 <c>null</c>）。</param>
    /// <returns>当前生效的档案；来源与三条规则一一对应。</returns>
    /// <remarks>
    /// CPU 的取法三条规则同构：<b>该来源给了 CPU 就用该来源的</b>，没给才落到检测——
    /// 不允许"用户选了 GEM12 没选 CPU，就把检测到的 CPU 顶上去"这种跨来源拼接，
    /// 否则"哪个维度来自哪个来源"再也说不清。
    /// </remarks>
    public static MachineProfile Resolve(
        MachineModel userModel,
        MachineModelSource userSource,
        string? userCpu,
        MachineModel installerModel,
        string? installerCpu,
        string? detectedName)
    {
        // 规则 1（最高优先级）：软件内显式选过（选自动也算显式）→ 安装器值必须让位。
        if (userSource != MachineModelSource.Unset)
        {
            return new MachineProfile(
                userModel,
                ResolveCpu(userCpu, detectedName),
                MachineProfileOrigin.User);
        }

        // 规则 2：用户从未在软件内选过，但安装器记了东西（机型或 CPU 任一非缺省）→ 采用安装器。
        // 两个维度独立判定：只写了 CPU 时机型仍按检测走，反之亦然。
        // resolver 只做优先级与归一化（SDS §3）：成对校验（CPU 不在机型清单 → 清空）由调用方
        // 经 MachineModelMigration.Normalize 完成——这里清空会让三条规则的语义混在一起。
        var canonicalInstallerCpu = CanonicalToken(installerCpu);
        if (installerModel != MachineModel.Auto || canonicalInstallerCpu.Length > 0)
        {
            return new MachineProfile(
                installerModel,
                canonicalInstallerCpu.Length > 0 ? canonicalInstallerCpu : MachineCatalog.DetectCpu(detectedName),
                MachineProfileOrigin.Installer);
        }

        // 规则 3：谁都没选过 → 出厂默认（自动 + 按检测识别 CPU）。
        return new MachineProfile(
            MachineModel.Auto,
            MachineCatalog.DetectCpu(detectedName),
            MachineProfileOrigin.Default);
    }

    /// <summary>
    /// 软件内 CPU 的取法：给了 token 就归一化后原样采用，没给才按检测串识别。
    /// </summary>
    /// <param name="userCpu">软件内保存的 token。</param>
    /// <param name="detectedName">检测串。</param>
    /// <returns>归一化 token 或检测结果（都可能是空串 = 未指定/未识别）。</returns>
    private static string ResolveCpu(string? userCpu, string? detectedName)
    {
        var canonical = CanonicalToken(userCpu);
        return canonical.Length > 0 ? canonical : MachineCatalog.DetectCpu(detectedName);
    }

    /// <summary>
    /// 把持久化里的 CPU token 折成规范形态（去空白 + 转小写）。
    /// </summary>
    /// <param name="token">原始 token。</param>
    /// <returns>规范 token；空白输入折成空串。</returns>
    /// <remarks>
    /// <b>为什么 trim + lower 而不是 <see cref="DetectionText.Normalize"/></b>：token 是
    /// 白名单标记（<c>8845hs</c>），不是硬件报告串——Normalize 会把字母数字之外全丢掉，
    /// 对 token 是无意义的变形。展示端 <see cref="MachineCatalog.TryGetCpu"/> 本就大小写不敏感，
    /// 这里折成小写只为持久化与日志里的形态稳定。
    /// </remarks>
    private static string CanonicalToken(string? token) =>
        string.IsNullOrWhiteSpace(token) ? string.Empty : token.Trim().ToLowerInvariant();
}

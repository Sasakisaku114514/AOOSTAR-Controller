namespace AOOSTAR.Adapters.Smu;

/// <summary>三层硬闸结论。</summary>
/// <param name="Allowed">三层全部满足才为 true。</param>
/// <param name="Detail">失败层名（固定词表，不含用户输入）。</param>
public readonly record struct SmuWriteGateVerdict(bool Allowed, string Detail)
{
    /// <summary>拒绝。</summary>
    public static SmuWriteGateVerdict Deny(string detail) => new(false, detail);

    /// <summary>允许。</summary>
    public static SmuWriteGateVerdict Allow { get; } = new(true, "ok");
}

/// <summary>写门禁端口（测试注入用）。</summary>
public interface ISmuWriteGate
{
    /// <summary>判定当前是否允许真实 SMU 写入。</summary>
    SmuWriteGateVerdict Evaluate();
}

/// <summary>
/// 395 三层硬闸（SDS v1.1 §18.5 / 计划 v0.4 §1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是三层而不是一层</b>：任何单独一层都能被"人"绕过——编译期闸挡不住"在 395 上跑
/// 370 的发布物"，环境变量挡不住"运维顺手 export 了变量"，型号闸挡不住"白名单写错"。
/// 三层同时满足才放行，且<b>每一层失败都在审计里点名</b>，事后能回答"为什么这台机器只读"。
/// </para>
/// <list type="number">
/// <item><b>编译期</b>：<c>AOOSTAR_SMU_CHANNEL</c>（Windows + x64 构建才有真实 P/Invoke 代码）
/// ∧ <see cref="Environment.Is64BitProcess"/>（防止 32 位宿主加载到错误通道）。</item>
/// <item><b>运行期环境变量</b>：<c>AOOSTAR_ALLOW_SMU_WRITE=1</c>，<b>默认拒绝</b>；
/// 370 门禁时显式解锁，395 永不设置。</item>
/// <item><b>型号闸</b>：CPUID family/model + <c>SystemProductName</c> 双源白名单。</item>
/// </list>
/// <para>
/// <b>为什么门禁在 provider 里而不是只在组合根</b>：组合根可以在测试/工具里被绕过，
/// 而 provider 是唯一真正发 SMU 命令的对象。把闸放在最靠近硬件的那一层，
/// 才能做到"即使被误调用也只读"。
/// </para>
/// </remarks>
public sealed class SmuWriteGate : ISmuWriteGate
{
    /// <summary>解锁变量名（370 门禁时设为 <c>1</c>）。</summary>
    public const string AllowWriteVariable = "AOOSTAR_ALLOW_SMU_WRITE";

    /// <summary>解锁值：只有字面量 <c>1</c> 才算解锁（<c>true</c>/<c>yes</c> 一律不放行）。</summary>
    public const string AllowWriteValue = "1";

    /// <summary>
    /// 运行期"立刻停写"开关：机器级环境变量，值为 <c>1</c> 时无论其它层是否放行一律拒写。
    /// </summary>
    /// <remarks>
    /// <b>为什么要有它</b>（2026-11-13 审核 P1-4）：服务进程是功耗写的生产主体，组合根把
    /// <c>AOOSTAR_ALLOW_SMU_WRITE</c> 短路成常量 <c>"1"</c>（否则服务永远写不了），代价是
    /// <b>没有任何运行期手段能让服务停止写 SMU</b>——现场若出现异常升温，只能卸载或改代码。
    /// 这个开关只做"拒绝"，不承担"放行"：默认不设 = 保持现状，设 <c>1</c> = 立即只读，
    /// 每次拒绝都会在审计里留一行 <c>power-write-denied:env-gate:AOOSTAR_DENY_SMU_WRITE</c>。
    /// 注意它必须是<b>机器级</b>变量（SCM 启动的服务读不到用户级 <c>setx</c>）。
    /// </remarks>
    public const string DenyWriteVariable = "AOOSTAR_DENY_SMU_WRITE";

    private readonly SmuFamilyGate _familyGate;
    private readonly Func<string, string?> _environment;
    private readonly bool _channelCompiled;
    private readonly bool _is64BitProcess;

    /// <summary>生产实现。</summary>
    /// <param name="familyGate">型号闸。</param>
    public SmuWriteGate(SmuFamilyGate familyGate)
        : this(
            familyGate,
            Environment.GetEnvironmentVariable,
            channelCompiled: IsChannelCompiled(),
            is64BitProcess: Environment.Is64BitProcess)
    {
    }

    /// <summary>测试实现：四层输入全部可注入（含编译期闸的"假装已编译"）。</summary>
    /// <param name="familyGate">型号闸。</param>
    /// <param name="environment">环境变量读取。</param>
    /// <param name="channelCompiled">编译期闸结果。</param>
    /// <param name="is64BitProcess">运行期位数。</param>
    /// <exception cref="ArgumentNullException">任一依赖为 null。</exception>
    public SmuWriteGate(
        SmuFamilyGate familyGate,
        Func<string, string?> environment,
        bool channelCompiled,
        bool is64BitProcess)
    {
        ArgumentNullException.ThrowIfNull(familyGate);
        ArgumentNullException.ThrowIfNull(environment);

        _familyGate = familyGate;
        _environment = environment;
        _channelCompiled = channelCompiled;
        _is64BitProcess = is64BitProcess;
    }

    /// <summary>永不放行的闸（stub / No-Go 表达）。</summary>
    public static ISmuWriteGate AlwaysDenied { get; } = new DeniedGate();

    /// <inheritdoc />
    public SmuWriteGateVerdict Evaluate()
    {
        // 第一层：编译期通道 + 运行期位数。
        if (!_channelCompiled)
        {
            return SmuWriteGateVerdict.Deny("compile-gate:channel-not-compiled");
        }

        if (!_is64BitProcess)
        {
            return SmuWriteGateVerdict.Deny("compile-gate:not-x64");
        }

        // 第二层之前：运行期紧急停写开关（只拒不放，见 DenyWriteVariable 的 remarks）。
        var deny = _environment(DenyWriteVariable);
        if (string.Equals(deny, AllowWriteValue, StringComparison.Ordinal))
        {
            return SmuWriteGateVerdict.Deny("env-gate:" + DenyWriteVariable);
        }

        // 第二层：显式解锁，默认拒绝。
        var allow = _environment(AllowWriteVariable);
        if (!string.Equals(allow, AllowWriteValue, StringComparison.Ordinal))
        {
            return SmuWriteGateVerdict.Deny("env-gate:" + AllowWriteVariable);
        }

        // 第三层：型号白名单。
        var family = _familyGate.Evaluate();
        return family.Allowed
            ? new SmuWriteGateVerdict(true, family.Detail)
            : SmuWriteGateVerdict.Deny("family-gate:" + family.Detail);
    }

    /// <summary>编译期闸：真实 P/Invoke 是否编进本程序集。</summary>
    public static bool IsChannelCompiled()
    {
#if AOOSTAR_SMU_CHANNEL
        return true;
#else
        return false;
#endif
    }

    private sealed class DeniedGate : ISmuWriteGate
    {
        public SmuWriteGateVerdict Evaluate() => SmuWriteGateVerdict.Deny("gate-not-configured");
    }
}

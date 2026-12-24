using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace AOOSTAR.Infrastructure.Capability;

/// <summary>
/// 机器的匹配上下文探测（SDS §4.5 <c>match</c> 的五个维度）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么下沉到 Infrastructure（M5 批次 2）</b>：Guardian 是独立进程，不引用 AgentService，
/// 但能力门控（M5 计划 §2.2 交付物 7）需要与<b>服务完全同源</b>的 match 上下文——
/// 上下文不同源，两边会对同一台机器得出不同的能力结论：服务判 Supported、Guardian 判
/// Unsupported（或反过来），能力门控就失去「服务与 Guardian 看到同一份真相」的前提。
/// 原先放在服务组合根（<c>CapabilityBootstrap.cs</c>）会让 Guardian 只能复制一份（漂移）
/// 或反向依赖宿主（层次倒置）。
/// </para>
/// <para>
/// <b>取不到就留 <c>null</c>，绝不猜</b>：SDS §4.5 规则 3 明确「缺省维度 = 不命中」，
/// 所以 <c>null</c> 会让该条目被跳过（fail-closed）。反过来，随便填一个
/// <c>"G-FLIP"</c> 就会让「未验证平台只开 L0/L1」这条硬规矩失效。
/// </para>
/// <para>
/// <b>SuperIO 不是 match 维度</b>（M5，SDS §5.5 #66）：型号只能全开 provider 后读到，
/// 而配置加载必须早于全开——验证移入 <see cref="DetectorId.SuperIOPresent"/> 复核。
/// <c>Hvci</c>/<c>Sac</c> 来自 WMI <c>Win32_DeviceGuard</c>（本类 <see cref="Read"/> 内探测，
/// 归一化规则见 <see cref="NormalizeGuard"/>）。
/// </para>
/// <para>
/// 诊断通过 <paramref name="warn"/> 回调外露而非绑定 <c>IHostDiagnostics</c>：
/// 那是 AgentService 的类型，下沉后本层不得反向依赖宿主；调用方（服务 / Guardian）
/// 各自决定诊断去哪里（服务的诊断面板 / Guardian 的控制台）。
/// </para>
/// </remarks>
public static class MachineContextProbe
{
    public static MatchContext Read(Action<string>? warn = null)
    {
        string? sku = null;
        BiosVersion? bios = null;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS", writable: false);

            if (key?.GetValue("SystemProductName") is string product && !string.IsNullOrWhiteSpace(product))
            {
                sku = product;
            }

            if (key?.GetValue("BIOSVersion") is string biosText &&
                BiosVersion.TryParse(biosText, out var parsed))
            {
                bios = parsed;
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // 收敛理由：读不到 SMBIOS 字符串属于权限/环境问题，不是配置错误。
            // 留 null 会让相关条目「不命中」（fail-closed），并留一条诊断。
            warn?.Invoke("machine-context-unreadable:" + ex.GetType().Name);
        }

        // HVCI 与 SAC 各自独立 fail-closed：一个维度查询失败不得影响另一个维度，
        // 也不得让整次 match 失败（SMBIOS 仍可用时，只依赖 sku/bios 的条目应照常命中）。
        var (hvci, sac) = ProbeDeviceGuard(warn);

        return new MatchContext(
            Sku: sku,
            Bios: bios,
            OsVersion: Environment.OSVersion.Version,
            Hvci: NormalizeGuard(hvci),
            Sac: NormalizeGuard(sac));
    }

    /// <summary>
    /// DeviceGuard 返回值的归一化（SDS §5.5 #67，钉死）：<b>0→0、1→1、2→null、其他→null</b>。
    /// </summary>
    /// <remarks>
    /// 2 = AuditMode（HVCI）/ Evaluation（SAC），是「未强制/观察期」的暧昧态——把它当 1（Enforce）
    /// 放行等于用「大概已经开了」替代「已验证」，违反 fail-closed；把它当 0（Off）则会在
    /// 「配置允许 [0]」时错误命中。任何非 0/1 的返回值（含 2 与未知值）一律 <c>null</c>（不命中）。
    /// 抽成纯静态函数是为了单测：CI 没有 <c>Win32_DeviceGuard</c>，WMI 实调无法在 CI 上覆盖。
    /// </remarks>
    internal static int? NormalizeGuard(int? raw) => raw is 0 or 1 ? raw : null;

    /// <summary>
    /// WMI 返回值的安全解析（M5 批次 1 审核修订 1）：<b>绝不抛</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Convert.ToInt32(object?, IFormatProvider)"/> 对非数值字符串抛
    /// <see cref="FormatException"/>、超范围抛 <see cref="OverflowException"/>、类型不兼容抛
    /// <see cref="InvalidCastException"/>——三者都不在 <see cref="ProbeDeviceGuard"/> 的
    /// <c>when</c> 过滤器里，会穿透 try/catch 一路抛到启动路径（fail-closed 变 fail-crash）。
    /// 因此改为：int 直接用；其余一律 <c>ToString</c> 后 <see cref="int.TryParse"/>
    /// （WMI 某些 provider 确实返回字符串数字，TryParse 能处理）；解析失败返回 <c>null</c>。
    /// </para>
    /// <para>
    /// 抽成纯静态函数是为了单测：CI 没有 <c>Win32_DeviceGuard</c>，WMI 实调无法在 CI 上覆盖。
    /// </para>
    /// </remarks>
    internal static int? ParseDeviceGuardValue(object? value) =>
        value is int i ? i :
        int.TryParse(value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    /// <summary>
    /// 查询 <c>Win32_DeviceGuard</c> 的 HVCI 与 SAC（类不存在 / 属性为空 / 查询失败 → <c>null</c>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>必须显式指定命名空间</b>（M6 B0 真机缺陷）：<c>Win32_DeviceGuard</c> 只存在于
    /// <c>root\Microsoft\Windows\DeviceGuard</c>，默认的 <c>root\cimv2</c> 在本机（Win11 26300）
    /// 直接返回「无效类」。用默认作用域查询会让 HVCI/SAC <b>恒为 null</b>，
    /// 而 <see cref="MatchSpec.Matches"/> 要求五维齐全——于是<b>任何条目都永不命中</b>，
    /// 能力配置在目标机上永远只落到 <c>default</c>。这个缺陷不会报错，只会让能力门控静默失效。
    /// </para>
    /// <para>
    /// <b>HVCI 还要有派生兜底</b>：本机该类存在但 <c>HypervisorEnforcedCodeIntegrity</c> 为空，
    /// 真实值在 <c>SecurityServicesRunning</c>（<c>2</c> = HVCI）。顺序是「先读专有属性，读不到再派生」，
    /// 派生不出来就留 null——<b>不猜</b>。
    /// </para>
    /// <para>
    /// <b>SAC 的注册表兜底</b>：<c>SmartAppControlState</c> 同样可能为空，而 SAC 状态在
    /// <c>HKLM\SYSTEM\CurrentControlSet\Control\CI\Policy\VerifiedAndReputablePolicyState</c>
    /// 有同一套取值（0=Off / 1=Enforce / 2=Evaluation），与 <see cref="NormalizeGuard"/> 的语义一致。
    /// </para>
    /// </remarks>
    private static (int? Hvci, int? Sac) ProbeDeviceGuard(Action<string>? warn)
    {
        ManagementObjectCollection? instances = null;

        try
        {
            // ManagementScope 不实现 IDisposable：不用 using，直接构造即可（不持有非托管句柄）。
            // 必须显式 Connect：不连的 scope 在部分 provider 上直接抛「Invalid namespace / 无法连接」。
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\DeviceGuard");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM Win32_DeviceGuard"));

            instances = searcher.Get();
            foreach (var instance in instances)
            {
                using (instance)
                {
                    // 每一维独立读取（审核 M4）：一维的属性缺失或读取异常不得连带丢掉另一维。
                    // 旧实现把两维合进同一个 try，HVCI 一抛就同时放弃 SAC——那是能力回退，不是简化。
                    var hvci = TryReadGuardValue(instance, "HypervisorEnforcedCodeIntegrity", warn)
                        ?? DeriveHvci(ReadIntArray(TryReadGuardRaw(instance, "SecurityServicesRunning", warn), warn), warn);

                    var sac = TryReadGuardValue(instance, "SmartAppControlState", warn)
                        ?? ReadSacFromRegistry(warn);

                    return (hvci, sac);
                }
            }

            // 类存在但没有实例（未启用虚拟化安全）：按「探测不到」处理，但仍给注册表兜底机会。
            warn?.Invoke("device-guard:empty");
            return (ReadHvciFromRegistry(warn), ReadSacFromRegistry(warn));
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException
            or TimeoutException or InvalidOperationException)
        {
            // WMI 连不上/枚举失败是环境问题：降级到注册表兜底（配置级），并留类型名供排查。
            // 诊断只写异常类型名，不写 Message——Message 是本地化自由文本，会破坏日志脱敏判据。
            warn?.Invoke("device-guard-unreadable:" + ex.GetType().Name);
            return (ReadHvciFromRegistry(warn), ReadSacFromRegistry(warn));
        }
        finally
        {
            // 集合持有 IEnumWbemClassObject：只 Dispose instance 不够。
            instances?.Dispose();
        }
    }

    /// <summary>
    /// 从 <c>Win32_DeviceGuard</c> 实例读一个原始属性值；<b>属性不在实例上时返回 <c>null</c> 而不是抛</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不用 <c>GetPropertyValue</c></b>（M6 B0 真机缺陷）：WMI 对空值属性是**整个键不返回**，
    /// 而 <c>GetPropertyValue(name)</c> 与 <c>Properties[name]</c> 在键不存在时都抛
    /// <c>ManagementException</c>（消息形如「找不到 」，<c>HResult</c> 在 .NET 10 下还是 0，无法按码分类）。
    /// 于是「属性为空」被误判成「WMI 不可用」，派生逻辑永远不会执行——这是会被注册表兜底悄悄掩盖的失效。
    /// 只有枚举 <c>Properties</c> 才能区分「缺失」与「异常」。
    /// </para>
    /// </remarks>
    private static object? TryReadGuardRaw(ManagementBaseObject instance, string name, Action<string>? warn)
    {
        try
        {
            foreach (PropertyData property in instance.Properties)
            {
                if (string.Equals(property.Name, name, StringComparison.Ordinal))
                {
                    return property.Value;
                }
            }

            warn?.Invoke("device-guard:property-absent:" + name);
            return null;
        }
        catch (Exception ex) when (ex is ManagementException or COMException or InvalidOperationException)
        {
            warn?.Invoke("device-guard:property-unreadable:" + name + ":" + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>读一个整数属性；缺失/不可解析 → <c>null</c>（fail-closed，不猜）。</summary>
    private static int? TryReadGuardValue(ManagementBaseObject instance, string name, Action<string>? warn)
    {
        var raw = TryReadGuardRaw(instance, name, warn);
        if (raw is null)
        {
            return null;
        }

        var parsed = ParseDeviceGuardValue(raw);
        if (parsed is null)
        {
            warn?.Invoke("device-guard:unparseable:" + name + ":" + raw.GetType().Name);
        }

        return parsed;
    }

    /// <summary>
    /// 从 <c>SecurityServicesRunning</c> 派生 HVCI：含 <c>2</c>（HVCI）→ 1，否则 0。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="services"/> 为 <c>null</c>（属性缺失/不可解析）时返回 <c>null</c> 而不是 0：
    /// 「读不到」与「确认没开」必须区分，前者会让条目不命中，后者会让本该关闭的条目命中。
    /// </para>
    /// <para>
    /// <b>派生值与专有属性的语义差别必须留痕</b>：<c>SecurityServicesRunning</c> 只说明「HVCI 在跑」，
    /// 不含 AuditMode 信息（audit 模式下也在跑），所以派生值比专有属性弱。留
    /// <c>device-guard:hvci-derived</c> 诊断，才能在排障时回答「这个 1 是 enforce 还是 audit」。
    /// </para>
    /// </remarks>
    internal static int? DeriveHvci(IReadOnlyList<int>? services, Action<string>? warn = null)
    {
        if (services is null)
        {
            warn?.Invoke("device-guard:services-unreadable");
            return null;
        }

        var running = services.Contains(2);
        warn?.Invoke("device-guard:hvci-derived");
        return running ? 1 : 0;
    }

    /// <summary>把 WMI 的整数数组属性读成 <see cref="List{T}"/>；缺失/类型不符 → <c>null</c>。</summary>
    private static IReadOnlyList<int>? ReadIntArray(object? value, Action<string>? warn)
    {
        if (value is null)
        {
            return null;
        }

        if (value is not Array array)
        {
            warn?.Invoke("device-guard:services-not-array:" + value.GetType().Name);
            return null;
        }

        var result = new List<int>(array.Length);
        foreach (var item in array)
        {
            var parsed = ParseDeviceGuardValue(item);
            if (parsed is null)
            {
                warn?.Invoke("device-guard:services-unparseable");
                return null;
            }

            result.Add(parsed.Value);
        }

        return result;
    }

    /// <summary>
    /// 从注册表读 HVCI 开关（<c>DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity\Enabled</c>）。
    /// </summary>
    /// <remarks>
    /// WMI 不可用时的**配置级**兜底：该键表达「策略要求开启」，取值 0/1 与
    /// <see cref="NormalizeGuard"/> 前两态语义一致；键不存在或读不到仍留 <c>null</c>（不猜）。
    /// 运行期实际状态由 WMI 的 <c>SecurityServicesRunning</c> 表达，两者不一致本身是排查信号，
    /// 因此 WMI 可用时永远优先 WMI。
    /// </remarks>
    private static int? ReadHvciFromRegistry(Action<string>? warn) =>
        ReadGuardRegistryValue(
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity",
            "Enabled",
            "device-guard:hvci",
            warn);

    /// <summary>从注册表读 SAC 状态（0/1/2）；读不到 → <c>null</c>。</summary>
    private static int? ReadSacFromRegistry(Action<string>? warn) =>
        ReadGuardRegistryValue(
            @"SYSTEM\CurrentControlSet\Control\CI\Policy",
            "VerifiedAndReputablePolicyState",
            "device-guard:sac",
            warn);

    /// <summary>从注册表读一个整数守卫状态值；键或值缺失 → <c>null</c>（不猜）。</summary>
    private static int? ReadGuardRegistryValue(
        string subKey, string valueName, string sourceTag, Action<string>? warn)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            return MapGuardRegistryValue(key?.GetValue(valueName), sourceTag, warn);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            warn?.Invoke(sourceTag + "-unreadable:" + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// 把注册表原始值映射成守卫状态；<b>只有 <see cref="int"/> 才算确定值</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 抽成纯函数是为了可测（审核 M3）：原来两个读取器直接读注册表、无法注入，
    /// 「键缺失返回 0」这种变异能全绿通过——那正是 fail-open 的写法。
    /// </para>
    /// <para>
    /// <b>非 <see cref="int"/> 一律 <c>null</c></b>：<c>REG_SZ "1"</c> 这类形态说明写入方不是安装器
    /// （安装器写 DWORD），按不可信处理比猜一个 1 安全。
    /// </para>
    /// </remarks>
    internal static int? MapGuardRegistryValue(object? raw, string sourceTag, Action<string>? warn)
    {
        if (raw is int value)
        {
            warn?.Invoke(sourceTag + ":from-registry");
            return value;
        }

        if (raw is null)
        {
            warn?.Invoke(sourceTag + ":registry-missing");
            return null;
        }

        warn?.Invoke(sourceTag + ":registry-unparseable:" + raw.GetType().Name);
        return null;
    }

    /// <summary>
    /// 把上下文的可读形式写进诊断——<b>排障工具，不参与任何判定</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 用途：现场排查「为什么全部 Unsupported」时，能力门控的结论只给出「不命中」，
    /// 而不知道<b>本机探测到的五维上下文是什么</b>。把本方法输出（sku/bios/os/hvci/sac）
    /// 随诊断（服务的诊断面板 / Guardian 的控制台）一并取回，与 capability.json 的 match
    /// 条目逐维对照，就能定位是哪个维度取值与预期不符（常见：SMBIOS 读不到 → null →
    /// 该维条目按规则 3 不命中）。
    /// </para>
    /// <para>
    /// 保留为 public 是因为它属于诊断面（不是死代码）：<c>&lt;unknown&gt;</c> 占位与
    /// <see cref="Read"/> 的「取不到留 null，绝不猜」一一对应。
    /// </para>
    /// </remarks>
    public static string Describe(MatchContext context) =>
        "sku=" + (context.Sku ?? "<unknown>") +
        ",bios=" + (context.Bios?.Text ?? "<unknown>") +
        ",os=" + (context.OsVersion?.ToString() ?? "<unknown>") +
        ",hvci=" + (context.Hvci?.ToString(CultureInfo.InvariantCulture) ?? "<unknown>") +
        ",sac=" + (context.Sac?.ToString(CultureInfo.InvariantCulture) ?? "<unknown>");
}

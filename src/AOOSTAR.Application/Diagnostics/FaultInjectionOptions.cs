namespace AOOSTAR.Application.Diagnostics;

/// <summary>
/// 故障注入的启用集合（M7 SDS §4 的 <c>IFaultInjector</c> 设施；<b>仅诊断，绝不参与任何安全判定</b>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么生产默认关闭（全 <c>false</c>）</b>：注入器的每一类故障都对应一条真实的安全路径
/// （stale → 温度窗口失效；rpm0 → F-3 停转；restorefail → F-2 恢复失败；loopfreeze → L-1 判死）。
/// 让它们默认开启等于在出厂状态就把安全网逐个剪断；让它们「默认开、需要时关」则把一次配置遗漏
/// 变成一次真实的安全事件。因此唯一的正确形态是：没有任何配置 = 纯透传，启用必须由
/// machine settings（settings.json 的 <c>faultInjection</c> 键）<b>显式</b>声明。
/// </para>
/// <para>
/// <b>为什么四类是独立开关且可叠加</b>：它们注入的是数据流上不同的端口（见各装饰器注释），
/// 组合起来才能构造「陈旧 + 停转」这类复合现场；一个总开关做不到这个。
/// </para>
/// </remarks>
public sealed record FaultInjectionOptions(bool Stale, bool Rpm0, bool RestoreFail, bool LoopFreeze)
{
    /// <summary>生产默认：全部关闭，注入器是纯透传（零开销路径）。</summary>
    public static FaultInjectionOptions None { get; } = new(false, false, false, false);

    /// <summary>是否有任何一类注入被启用。</summary>
    public bool HasAny => Stale || Rpm0 || RestoreFail || LoopFreeze;

    /// <summary>
    /// 启用的故障名，固定顺序固定小写名（审计串 <c>fault-inject:on:stale,rpm0</c> 的后半段）。
    /// 顺序固定是为了让同一条配置在不同时间产生<b>逐字节相同</b>的审计串。
    /// </summary>
    public string Describe()
    {
        var names = new List<string>(4);
        if (Stale)
        {
            names.Add("stale");
        }

        if (Rpm0)
        {
            names.Add("rpm0");
        }

        if (RestoreFail)
        {
            names.Add("restorefail");
        }

        if (LoopFreeze)
        {
            names.Add("loopfreeze");
        }

        return string.Join(",", names);
    }

    /// <summary>
    /// 解析 settings.json 里 <c>faultInjection</c> 的逗号分隔串，例如 <c>"stale,rpm0"</c>。
    /// </summary>
    /// <exception cref="FormatException">
    /// 出现未知故障名。<b>必须拒绝启动而不是静默忽略</b>：运维写下 <c>"stlae"</c> 时，
    /// 他以为 stale 已生效；静默忽略等于让一次拼错的诊断配置伪装成「系统正常」。
    /// </exception>
    public static FaultInjectionOptions Parse(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return None;
        }

        var stale = false;
        var rpm0 = false;
        var restoreFail = false;
        var loopFreeze = false;

        foreach (var raw in csv.Split(','))
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "stale":
                    stale = true;
                    break;
                case "rpm0":
                    rpm0 = true;
                    break;
                case "restorefail":
                    restoreFail = true;
                    break;
                case "loopfreeze":
                    loopFreeze = true;
                    break;
                case "":
                    // 尾逗号之类的空段：与「没写」等价，不算配置错误。
                    break;
                default:
                    throw new FormatException("未知故障注入名：" + raw.Trim() + "（合法值：stale,rpm0,restorefail,loopfreeze）");
            }
        }

        return new FaultInjectionOptions(stale, rpm0, restoreFail, loopFreeze);
    }
}

/// <summary>
/// 故障注入器端口（SDS §4「IFaultInjector（新，仅诊断）」）：向各数据流装饰器提供
/// 「本会话启用哪些注入」与「启用时刻」两个事实。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么只有读没有写</b>：注入集合在组合根读 settings 时一次定死，会话内不可变。
/// 运行中可开关的注入器意味着安全路径的数据在某一拍是真的、下一拍是假的——
/// 排障时无法回答「这条审计对应的数据到底可不可信」，比一直假更糟。
/// 要换注入集合就重启服务（配置改变本来就该随重启生效）。
/// </para>
/// <para>
/// <b>为什么在 Application 层</b>：装饰器包装的端口（<c>ISensorProvider</c> /
/// <c>IFallbackExecutor</c> / 帧回调）都在 Domain 与 Application，
/// 注入器必须与它们同层才能「只装饰、不改端口」。
/// </para>
/// </remarks>
public interface IFaultInjector
{
    /// <summary>本会话启用的注入集合（<see cref="FaultInjectionOptions.None"/> = 纯透传）。</summary>
    FaultInjectionOptions Options { get; }

    /// <summary>注入启用时刻（<c>stale</c> 把传感器时间戳固定在这里，制造陈旧）。</summary>
    DateTimeOffset EnabledAt { get; }
}

/// <summary><see cref="IFaultInjector"/> 的唯一实现：组合根在装配期构造，会话内不可变。</summary>
public sealed class FaultInjector : IFaultInjector
{
    /// <summary>按启用集合与启用时刻创建。</summary>
    public FaultInjector(FaultInjectionOptions options, DateTimeOffset enabledAt)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        EnabledAt = enabledAt;
    }

    /// <inheritdoc />
    public FaultInjectionOptions Options { get; }

    /// <inheritdoc />
    public DateTimeOffset EnabledAt { get; }
}

/// <summary>启用/停用注入时写入审计链的固定串（复用宿主 <c>IAuditSink</c> 的 op/result 风格）。</summary>
public static class FaultInjectionAudit
{
    /// <summary>审计 op 名（与 <c>vendor-lock</c> / <c>sampling</c> 等同级，固定串）。</summary>
    public const string Op = "fault-inject";

    /// <summary>停用（或本会话未启用任何注入）时的 result 固定串。</summary>
    public const string Off = "off";

    /// <summary>启用时的 result 固定串，例如 <c>on:stale,rpm0</c>。</summary>
    public static string On(FaultInjectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return "on:" + options.Describe();
    }
}

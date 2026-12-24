using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 把"内部原因"折成用户能读的一句话（M9.1 E2：界面文案治理）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这一层而不是直接拼接服务端 reason</b>：<c>reason</c> 有两类来源——
/// 服务端 <c>data.reason</c> 词表（<c>missing:temps</c>、<c>curve:slope</c>）与传输层/异常消息
/// （英文异常文本、<c>ControlUnavailable</c> 之类的枚举名）。直接把它们拼进状态行，
/// 用户看到的是实现细节，而"我该做什么"反而不见了。
/// </para>
/// <para>
/// <b>不再用"有没有汉字"判断"是否已翻译"</b>（B0-3 / U-60）：那条启发式在中文界面里看起来能用，
/// 接了 i18n 之后立刻反向——英文界面下所有中文都是**未翻译**，而英文异常消息却是"已翻译"。
/// 判据改成"<c>reason</c> 去掉首尾空白后非空即原样返回"：谁该翻译由 <c>ILocalizer</c> 负责，
/// 这一层只做"空串是否要显示整行"的判断，不再猜文本的语义。
/// </para>
/// <para>
/// <b>为什么不在这里兜底成"操作未完成，请稍后重试"</b>：兜底句会把真正的失败原因（协议词表键
/// <c>missing:temps</c>、异常类型）一起吃掉，用户与支持都只看到一句没有信息量的套话，
/// 而服务端本来就会给出 <c>Code</c>（<see cref="DescribeCode"/> 负责把它翻成人话）。
/// 完整原因仍留在日志与证据串里，排查能力不丢。
/// </para>
/// </remarks>
public static class UiText
{
    /// <summary>
    /// 把 <see cref="DisplayCode"/> 折成状态条上的短句（M9.1 P1-5；文案随当前语言）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么枚举名不能出现在界面上</b>：<c>PlatformUnavailable</c> 是给代码与证据串看的标识，
    /// 用户读到的应该是"系统接口不可用"。这条规则此前在 <c>MainWindow</c> 里已经成立（状态码格），
    /// 但失败提示句仍然把 <c>result.Code</c> 拼进文案，等于同一条规则被绕开了。
    /// </para>
    /// <para>
    /// <b>未知码给通用句而不是"提示"</b>：新增枚举却没有映射时，用户仍要知道"该重试"；
    /// 枚举名本身留在证据串与操作日志里，排查能力不丢。
    /// </para>
    /// </remarks>
    /// <param name="code">服务返回的码。</param>
    /// <returns>不超过 8 个字的中文短语。</returns>
    public static string DescribeCode(DisplayCode code, ILocalizer? localizer = null) =>
        LocalizedText.Format(localizer, DisplayKeyFor(code));

    /// <summary>显示码 → 字典键（M11-A1）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是显式字典而不是 <c>switch</c> + <c>_</c> 兜底</b>：兜底会把"新增枚举值忘了配文案"
    /// 变成静默绿——用户看到一句通用失败语，没人发现少了映射。字典配完备性用例
    /// （<c>条目数 == 非过时成员数</c>）才能让漏配当场变红。
    /// </para>
    /// <para>
    /// <b>有 5 个码刻意指向兜底键</b>（`PendingUnresolved` / `NoPathForTarget` / `InvalidConfig` /
    /// `TopologyFailed` / `TouchIdentityMismatch`）：它们在用户侧都只表现为"这次没成"，细分原因进证据串。
    /// 指向同一个键是**决定**，不是遗漏——所以它们出现在字典里，而不是靠 `_` 兜住。
    /// 第 6 个"没有专属文案"的是 <c>PrimaryNotExternal</c>，它已过时、代码里不能引用，由
    /// <see cref="DisplayKeyFor"/> 的兜底分支接住。
    /// </para>
    /// <para>
    /// <b>不能引用 <c>DisplayCode.PrimaryNotExternal</c></b>：它带 <c>[Obsolete]</c>，
    /// 而本仓 <c>TreatWarningsAsErrors=true</c>，引用即编译失败。该值继续走兜底键。
    /// </para>
    /// </remarks>
    internal static IReadOnlyDictionary<DisplayCode, string> DisplayKeys { get; } =
        new Dictionary<DisplayCode, string>
        {
            [DisplayCode.Ok] = "S.Display.Ok",
            [DisplayCode.NoActiveDisplay] = "S.Display.NoActiveDisplay",
            [DisplayCode.RemoteSession] = "S.Display.RemoteSession",
            [DisplayCode.ModeUnsupported] = "S.Display.ModeUnsupported",
            [DisplayCode.ReadbackMismatch] = "S.Display.ReadbackMismatch",
            [DisplayCode.PlatformUnavailable] = "S.Display.PlatformUnavailable",
            [DisplayCode.AccessDenied] = "S.Display.AccessDenied",
            [DisplayCode.WrongSession] = "S.Display.WrongSession",
            [DisplayCode.NoBuiltIn] = "S.Display.NoBuiltIn",
            [DisplayCode.NoTouchDevice] = "S.Display.NoTouchDevice",
            [DisplayCode.BuiltInInactive] = "S.Display.BuiltInInactive",
            [DisplayCode.TouchMappingApiMissing] = "S.Display.TouchMappingApiMissing",
            [DisplayCode.TouchMappingApiMismatch] = "S.Display.TouchMappingApiMismatch",
            [DisplayCode.NoExternalDisplay] = "S.Display.NoExternalDisplay",
            [DisplayCode.BlockedByVirtualOnly] = "S.Display.BlockedByVirtualOnly",
            [DisplayCode.WatchdogNotAlive] = "S.Display.WatchdogNotAlive",
            [DisplayCode.NoBackup] = "S.Display.NoBackup",
            [DisplayCode.RolledBack] = "S.Display.RolledBack",
            [DisplayCode.HotkeyUnavailable] = "S.Display.HotkeyUnavailable",
            [DisplayCode.EscapeHatchMissing] = "S.Display.EscapeHatchMissing",
            [DisplayCode.PartialRestore] = "S.Display.PartialRestore",
            [DisplayCode.TouchRebindFailed] = "S.Display.TouchRebindFailed",
            [DisplayCode.PrimaryMismatch] = "S.Display.PrimaryMismatch",

            // 这 5 个共用兜底句：用户只需要知道"没成"，细分原因在证据串里（见上方 remarks）。
            [DisplayCode.PendingUnresolved] = "S.Display.Fallback",
            [DisplayCode.NoPathForTarget] = "S.Display.Fallback",
            [DisplayCode.InvalidConfig] = "S.Display.Fallback",
            [DisplayCode.TopologyFailed] = "S.Display.Fallback",
            [DisplayCode.TouchIdentityMismatch] = "S.Display.Fallback",
        };

    /// <summary>显示码对应的字典键（未知/过时值 → 兜底键）。</summary>
    /// <param name="code">服务返回的码。</param>
    public static string DisplayKeyFor(DisplayCode code) =>
        DisplayKeys.TryGetValue(code, out var key) ? key : "S.Display.Fallback";

    /// <summary>「<paramref name="prefix"/>（<paramref name="code"/> 的人话）」——状态条失败句的唯一拼法。</summary>
    /// <param name="prefix">失败动作（中文），例如"提交失败"。</param>
    /// <param name="code">服务返回的码（只有映射结果进句子，码本身不进）。</param>
    public static string DescribeFailure(string prefix, DisplayCode code, ILocalizer? localizer = null) =>
        LocalizedText.Format(
            localizer,
            "S.Display.FailureFormat",
            ("prefix", prefix),
            ("reason", DescribeCode(code, localizer)));

    /// <summary>
    /// 规整一段原因文本：空/空白折成空串，其余原样返回（去掉首尾空白）。
    /// </summary>
    /// <param name="reason">服务端 reason / 异常消息 / 错误码描述。</param>
    /// <returns>
    /// 空串 = "没有可显示的内容"（调用方据此决定是否显示整行）；
    /// 非空 = 原样透传（翻译交给 <c>ILocalizer</c>，这一层不猜语言）。
    /// </returns>
    public static string Sanitize(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? string.Empty : reason.Trim();
}

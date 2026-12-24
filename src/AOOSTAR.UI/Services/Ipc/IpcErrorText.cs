using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 协议错误码 → 用户能读的短句（文案在资源字典里，随当前语言）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不让界面直接显示枚举名</b>：<c>LeaseHeldByOther</c> 对用户没有意义，
/// 而它对应的真实处境（"另一个窗口正在控制风扇"）才决定了用户下一步该做什么。
/// 枚举名仍进证据与日志，排查时贴出来就能定位。
/// </para>
/// <para>
/// <b>为什么集中在一处</b>：同一个码在风扇区、监控页、状态条上必须说同一句话；
/// 分散写会出现"风扇页说被占用、状态条说不可用"的同码两解。
/// </para>
/// </remarks>
public static class IpcErrorText
{
    /// <summary>把一个错误码折成一句人话（不超过一句，供按钮旁/状态行直接显示）。</summary>
    /// <param name="code">协议错误码。</param>
    public static string Describe(ErrorCode code, ILocalizer? localizer = null) =>
        LocalizedText.Format(localizer, KeyFor(code));

    /// <summary>错误码 → 字典键（M11-A1）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么每个码（含 <c>Ok</c> 与 <c>Internal</c>）都显式列出</b>：漏一个就会落进兜底句，
    /// 而兜底句与真实语义往往相反（<c>Ok</c> 显示"服务端返回错误"）。完备性由用例按
    /// <c>Keys.Count == Enum.GetValues&lt;ErrorCode&gt;().Length</c> 钉住。
    /// </para>
    /// <para>
    /// <b><c>Internal</c> 有自己的措辞</b>（"服务端内部错误"）：它与兜底句
    /// （"服务端返回错误"，用于<b>未知码</b>）语义不同——一个是"我知道是内部错"，一个是"我不知道是什么"。
    /// 合成一条会让排查时无法区分"服务端自报内部错误"与"界面拿到了没登记的码"。
    /// </para>
    /// </remarks>
    internal static IReadOnlyDictionary<ErrorCode, string> Keys { get; } = new Dictionary<ErrorCode, string>
    {
        [ErrorCode.Ok] = "S.Error.Ok",
        [ErrorCode.NotSupported] = "S.Error.NotSupported",
        [ErrorCode.Stale] = "S.Error.Stale",
        [ErrorCode.ControlUnavailable] = "S.Error.ControlUnavailable",
        [ErrorCode.LeaseNotHeld] = "S.Error.LeaseNotHeld",
        [ErrorCode.OutOfRange] = "S.Error.OutOfRange",
        [ErrorCode.WriteVerifyFailed] = "S.Error.WriteVerifyFailed",
        [ErrorCode.DriverUnavailable] = "S.Error.DriverUnavailable",
        [ErrorCode.DeviceBusy] = "S.Error.DeviceBusy",
        [ErrorCode.RateLimited] = "S.Error.RateLimited",
        [ErrorCode.Unauthorized] = "S.Error.Unauthorized",
        [ErrorCode.ProtocolMismatch] = "S.Error.ProtocolMismatch",
        [ErrorCode.LeaseHeldByOther] = "S.Error.LeaseHeldByOther",
        [ErrorCode.AuditUnavailable] = "S.Error.AuditUnavailable",
        [ErrorCode.SafeMode] = "S.Error.SafeMode",
        [ErrorCode.ReadbackMismatch] = "S.Error.ReadbackMismatch",
        [ErrorCode.Internal] = "S.Error.Internal",
        [ErrorCode.CdiMissing] = "S.Error.CdiMissing",
        [ErrorCode.CdiTimeout] = "S.Error.CdiTimeout",
        [ErrorCode.CdiParseEmpty] = "S.Error.CdiParseEmpty",
        [ErrorCode.CdiNoMatch] = "S.Error.CdiNoMatch",
    };

    /// <summary>错误码对应的字典键（未登记的值 → 兜底键）。</summary>
    /// <param name="code">协议错误码。</param>
    public static string KeyFor(ErrorCode code) =>
        Keys.TryGetValue(code, out var key) ? key : "S.Error.Fallback";
}

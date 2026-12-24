using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>
/// 风扇控制相关固定词表 → 人话（M9 U8/S2 契约；M9.1 E2 扩表并把兜底改成人话）。
/// </summary>
/// <remarks>
/// <para>
/// <b>词表来源</b>：服务端 <c>fan.takeover</c> 失败响应 <c>data.reason</c> 只出固定词表
/// （<c>missing:temps</c> / <c>missing:confirm</c> / <c>timeout</c> / <c>queue-full</c> /
/// <c>stopped</c> / <c>missing:lease</c>），<c>fan.curve</c> / <c>fan.preset</c> 另有
/// <c>curve:*</c> 与错误码描述。
/// </para>
/// <para>
/// <b>为什么兜底不再是"原样显示"</b>（M9.1 E2）：原文会把 <c>ControlUnavailable</c>、
/// <c>missing:xxx</c> 这类内部标识直接印在用户面前。改成"—操作未完成，请稍后重试—"后，
/// 用户至少知道"该重试"，而原始原因仍在日志与响应报文里可查。
/// 不在词表里的原因照旧透传给调用方——<see cref="UiText.Sanitize"/> 只负责"空串不显示"（B0-3 起
/// 不再按"有没有汉字"判断是否已翻译：英文界面下中文才是未翻译的那一侧），
/// 词表命中与否则由本类自己决定。
/// </para>
/// </remarks>
public static class FanReasonText
{
    /// <summary>把服务端 reason 折成一句用户能行动的话。</summary>
    /// <param name="reason">服务端 <c>data.reason</c> 或错误码描述。</param>
    public static string Describe(string? reason, ILocalizer? localizer = null)
    {
        // 空/未给：不显示任何东西（调用方据此决定"整行要不要出现"），与旧行为一致。
        if (reason is null or "")
        {
            return string.Empty;
        }

        // 词表外的一律兜底：这条通道上的输入只可能是内部标识（词表键、错误码名、异常类型）。
        // **不做 Enum.TryParse**：它会接受 "1013"/"ok" 这类字符串，把数字串解释成错误码，
        // 于是"接管失败：成功"这种句子会真的出现在界面上（审核实测提出）。
        return LocalizedText.Format(
            localizer,
            Keys.TryGetValue(reason, out var key) ? key : "S.Fan.Reason.Unknown");
    }

    /// <summary>服务端 <c>reason</c> 原文 → 字典键（M11-A1）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么是显式白名单</b>：这张表是"内部标识 → 人话"的唯一入口，收什么必须写死在代码里。
    /// 用 <c>Enum.TryParse</c> 合流会把任意数字串/大小写变体变成错误码，且新枚举值会自动被"翻译"，
    /// 而文案根本不存在——那是最典型的假绿。
    /// </para>
    /// <para>
    /// <b>13 个错误码名里，9 个复用 <c>S.Error.*</c></b>（措辞本来就与 <see cref="IpcErrorText"/> 一致）；
    /// <b>4 个保留风扇通道自己的措辞</b>（<c>ControlUnavailable</c> 多一句"请稍后重试"、
    /// <c>AuditUnavailable</c> 语序不同、<c>Unauthorized</c>/<c>ProtocolMismatch</c> 更简短）。
    /// 这不是遗漏：合并会改变用户已看到的文案，属产品决策，先原样保留并记录待确认。
    /// </para>
    /// <para>
    /// <b><c>LeaseHeld</c> 不是 <see cref="ErrorCode"/> 成员</b>（枚举里叫 <c>LeaseHeldByOther</c>），
    /// 它和 <c>missing:lease</c> 一样指"控制权被别人占着"，共用 <c>S.Fan.Reason.LeaseTaken</c>。
    /// </para>
    /// </remarks>
    internal static IReadOnlyDictionary<string, string> Keys { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // 服务端 data.reason 固定词表（fan.takeover / fan.preset）
            ["missing:temps"] = "S.Fan.Reason.MissingTemps",
            ["missing:confirm"] = "S.Fan.Reason.MissingConfirm",
            ["timeout"] = "S.Fan.Reason.Timeout",
            ["queue-full"] = "S.Fan.Reason.QueueFull",
            ["stopped"] = "S.Fan.Reason.Stopped",
            ["missing:lease"] = "S.Fan.Reason.LeaseTaken",

            // 租约类：两种写法同一句话
            ["LeaseHeld"] = "S.Fan.Reason.LeaseTaken",
            ["LeaseHeldByOther"] = "S.Fan.Reason.LeaseTaken",

            // 错误码名：与 IpcErrorText 措辞完全一致的 9 个直接复用
            ["NotSupported"] = "S.Error.NotSupported",
            ["Stale"] = "S.Error.Stale",
            ["DriverUnavailable"] = "S.Error.DriverUnavailable",
            ["DeviceBusy"] = "S.Error.DeviceBusy",
            ["RateLimited"] = "S.Error.RateLimited",
            ["SafeMode"] = "S.Error.SafeMode",
            ["OutOfRange"] = "S.Error.OutOfRange",
            ["WriteVerifyFailed"] = "S.Error.WriteVerifyFailed",
            ["ReadbackMismatch"] = "S.Error.ReadbackMismatch",

            // 措辞有意不同（见 remarks）：保留风扇通道的说法
            ["ControlUnavailable"] = "S.Fan.Reason.ControlUnavailable",
            ["AuditUnavailable"] = "S.Fan.Reason.AuditUnavailable",
            ["Unauthorized"] = "S.Fan.Reason.Unauthorized",
            ["ProtocolMismatch"] = "S.Fan.Reason.ProtocolMismatch",
        };
}

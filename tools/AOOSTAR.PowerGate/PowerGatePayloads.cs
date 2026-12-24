using System.Globalization;
using AOOSTAR.Application.Power;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;

namespace AOOSTAR.PowerGate;

/// <summary>
/// apply / restore 的 JSON 载荷构造（与 stdout 输出一一对应的纯函数）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么独立成类</b>：载荷结构是 370 取证脚本的解析契约，必须被单测钉死；
/// 而 apply 主体在 395 上永远走不到"写入"分支（三层硬闸 fail-closed），纯函数 +
/// 假件数据是验证 JSON 结构的唯一可行路径（特别是 <c>NotSupported</c> 拒绝形态与
/// 成功形态的字段形状必须一致，脚本才能用同一套解析器）。
/// </para>
/// </remarks>
public static class PowerGatePayloads
{
    /// <summary>apply 的载荷：门禁结论 + 三次延迟读回 + 写后逐分量现状 + 封印状态。</summary>
    public static object Apply(
        PowerLimitTarget target,
        ApplyOutcome outcome,
        PowerLimitSnapshot current,
        bool providerSealed) => new
    {
        command = "apply",
        target = new { target.StapmW, target.PptFastW, target.PptSlowW },
        code = outcome.Code.ToString(),
        reason = outcome.Reason,
        isApplied = outcome.IsApplied,
        appliedAt = outcome.At,
        readback1sW = outcome.Result?.Readback1s,
        readback10sW = outcome.Result?.Readback10s,
        readback60sW = outcome.Result?.Readback60s,
        providerSealed,
        current = new
        {
            stapmW = current.StapmW,
            pptFastW = current.PptFastW,
            pptSlowW = current.PptSlowW,
        },
    };

    /// <summary>restore 的载荷：结果码 + 封印状态。</summary>
    public static object Restore(ErrorCode code, bool providerSealed) => new
    {
        command = "restore",
        code = code.ToString(),
        ok = code == ErrorCode.Ok,
        providerSealed,
    };

    /// <summary>preset 的载荷：请求回显 + 门禁结论 + 写后逐分量现状（与 apply 同一套字段口径）。</summary>
    public static object Preset(
        string kind,
        bool userConfirmed,
        bool? autoApplyOnBoot,
        ApplyOutcome outcome,
        PowerLimitSnapshot current,
        bool providerSealed) => new
    {
        command = "preset",
        kind,
        userConfirmed,
        autoApplyOnBoot,
        code = outcome.Code.ToString(),
        reason = outcome.Reason,
        isApplied = outcome.IsApplied,
        appliedAt = outcome.At,
        readback1sW = outcome.Result?.Readback1s,
        providerSealed,
        current = new
        {
            stapmW = current.StapmW,
            pptFastW = current.PptFastW,
            pptSlowW = current.PptSlowW,
        },
    };

    /// <summary>目标三元组的 W → 命令行回显（四舍五入到 3 位小数，取证对齐审计串格式）。</summary>
    public static string FormatWatts(double value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value:F3}");
}

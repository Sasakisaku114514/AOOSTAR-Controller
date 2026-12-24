using System;
using System.Globalization;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// <see cref="Stepper"/> 的步进与格式化规则（UI 2.0 SDS §1.3：`Value`/`Step`/`Min`/`Max`/`Unit`）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要单独抽出来</b>：步进的坑全在数值边界上——0.1 的步长连加三次是 0.30000000000000004、
/// 顶到 Max 后再按一次必须<b>停住</b>而不是回绕、Step 为负时方向要按绝对值算。
/// 这些用"点按钮读文本"验不出来（文本是格式化过的，恰好掩盖了浮点残差）。
/// </para>
/// <para>
/// <b>为什么不实现长按连发</b>（SDS §1.3 的明确排除项）：触屏按住不放是常态（手指落点微动、
/// 思考一下再松手），连发会让"想加 1"变成"加了 7"。要连续调整有多点几下一条路，
/// 慢一点但不会改错值。
/// </para>
/// </remarks>
public static class StepperRules
{
    /// <summary>显示用小数位上限：与 <see cref="NumericPadRules"/> 的口径分开，这里由 Step 推导。</summary>
    public const int MaxDecimals = 3;

    /// <summary>按 <paramref name="direction"/>（正数加、负数减）走一步，并按 Step 的小数位消除浮点残差。</summary>
    public static double Step(double value, double step, double min, double max, int direction)
    {
        var size = Math.Abs(step);
        if (size <= 0 || direction == 0)
        {
            return value;
        }

        var next = value + (direction > 0 ? size : -size);
        next = Math.Round(next, DecimalsOf(size), MidpointRounding.AwayFromZero);

        var (low, high) = Bounds(min, max);
        return Math.Clamp(next, low, high);
    }

    /// <summary>Step 的小数位（1 → 0，0.5 → 1，0.25 → 2）：决定显示与舍入精度，两者必须同源。</summary>
    public static int DecimalsOf(double step)
    {
        var text = Math.Abs(step).ToString("0.######", CultureInfo.InvariantCulture);
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? 0 : Math.Min(MaxDecimals, text.Length - dot - 1);
    }

    /// <summary>按 Step 的小数位格式化（与 <see cref="DecimalsOf"/> 同源，避免"步进 0.5 却显示 60"）。</summary>
    public static string Format(double value, double step) =>
        value.ToString(
            "F" + DecimalsOf(step).ToString(CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);

    private static (double Low, double High) Bounds(double min, double max) =>
        min <= max ? (min, max) : (max, min);
}

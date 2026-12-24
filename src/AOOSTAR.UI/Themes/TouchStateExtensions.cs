using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AOOSTAR.UI.Themes;

/// <summary>
/// 七态按钮的"瞬态回退"（UI 2.0 SDS §1.2 的 <c>TouchButton</c> 行：成功/失败 3 s 回默认，B0-2 补齐）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么回退不在模板里</b>：<c>ControlTemplate.Triggers</c> 只能表达"属性等于某个值时长什么样"，
/// 表达不了"这个值 3 秒后自己变回去"。用 <c>Storyboard</c> + <c>ObjectAnimationUsingKeyFrames</c>
/// 硬做，就得给每个状态写一条"3 秒后回到 Normal"的离散关键帧——而那正是 SDS 点名否决的写法：
/// 动画值会在离开状态后滞留，宿主再设一次 <c>Success</c> 时时间轴不重启。
/// </para>
/// <para>
/// <b>为什么用 <see cref="ConditionalWeakTable{TKey,TValue}"/></b>：定时器必须活着才能触发
/// <c>Tick</c>，而 <see cref="DispatcherTimer"/> 被调度器持有，等于"只要按钮进入过瞬态，
/// 它就被全局表钉住"。条件弱表以按钮为弱键、值里只放 <see cref="WeakReference{T}"/>，
/// 页面被回收时不做任何清理也不会泄漏按钮（值里的定时器最多多转一圈，第一次 Tick 发现
/// 目标已死就停表并把自己从表里删掉）。
/// </para>
/// <para>
/// <b>为什么是 <see cref="Button"/> 而不是任意 <see cref="DependencyObject"/></b>：七态样式
/// （<c>x:Key="TouchButton"</c>）的 <c>TargetType</c> 就是 Button；放宽类型只会让调用方
/// 在一个套不上模板的元素上设状态，然后困惑"为什么没反应"。
/// </para>
/// </remarks>
public static class TouchStateExtensions
{
    private static readonly ConditionalWeakTable<Button, TransientSlot> Slots = new();

    /// <summary>
    /// 置一个瞬态（<see cref="TouchState.Success"/>/<see cref="TouchState.Failure"/>），
    /// 经过 <paramref name="hold"/> 后自动回到 <see cref="TouchState.Normal"/>。
    /// </summary>
    /// <param name="button">目标按钮。</param>
    /// <param name="state">瞬态值（通常 Success / Failure）。</param>
    /// <param name="hold">保持时长；<c>&lt;= 0</c> 视为立即回默认（只置 Normal）。</param>
    /// <remarks>
    /// 同一按钮重复调用会重启计时（"又成功了一次"应该是新的 3 秒，而不是接着上一次的余量）。
    /// 瞬态期间宿主不要再手动改状态：计时器到点会无条件写回 Normal。
    /// </remarks>
    public static void SetTransient(this Button button, TouchState state, TimeSpan hold)
    {
        ArgumentNullException.ThrowIfNull(button);

        if (hold <= TimeSpan.Zero)
        {
            TouchButton.SetTouchState(button, TouchState.Normal);
            Slots.Remove(button);
            return;
        }

        TouchButton.SetTouchState(button, state);
        Slots.GetValue(button, static _ => new TransientSlot()).Restart(button, hold);
    }

    /// <summary>一个按钮的计时槽：持弱引用，不把按钮钉在内存里。</summary>
    private sealed class TransientSlot
    {
        private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
        private WeakReference<Button>? _target;

        public TransientSlot() => _timer.Tick += OnTick;

        public void Restart(Button button, TimeSpan hold)
        {
            _target = new WeakReference<Button>(button);
            _timer.Stop();
            _timer.Interval = hold;
            _timer.Start();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            _timer.Stop();

            if (_target is { } weak && weak.TryGetTarget(out var button))
            {
                TouchButton.SetTouchState(button, TouchState.Normal);
                Slots.Remove(button);
            }
        }
    }
}

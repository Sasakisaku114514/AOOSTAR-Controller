using System.Windows.Input;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 极简 <see cref="ICommand"/>：包一个 <c>Func&lt;Task&gt;</c> + 一个可执行判定。
/// </summary>
/// <remarks>
/// <para>
/// <b><c>Execute</c> 是 <c>async void</c>，但异常不会漏到 Dispatcher</b>：
/// <c>ICommand.Execute</c> 的签名要求 <c>void</c>，异常一旦穿出去就是"点一下程序崩"。
/// 因此这里接一个 <c>onError</c> 回调（设置页把它接到状态条：显示 <c>DisplayCode</c> + 文案）。
/// 显示/触控服务按契约不抛异常（SDS #81.2），这条兜底针对的是 UI 自身的缺陷。
/// </para>
/// <para>
/// <b>执行期间不可重入</b>：切拓扑会短暂改变桌面，连点两次会把"读回"与"下一次写入"交错，
/// 表现为用户看到一次成功一次失败。用 <c>_running</c> 把按钮在执行期内锁住。
/// </para>
/// </remarks>
public sealed class DelegateCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private bool _running;

    /// <summary>构造。</summary>
    /// <param name="execute">动作（服务返回已完成的 Task，不会长时间占用 UI 线程）。</param>
    /// <param name="canExecute">可执行判定；省略表示恒可执行。</param>
    /// <param name="onError">执行中抛出异常时的上报回调。</param>
    public DelegateCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged;

    /// <inheritdoc />
    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke() ?? true);

    /// <inheritdoc />
    public async void Execute(object? parameter) => await TryExecuteAsync(parameter);

    internal async Task<bool> TryExecuteAsync(object? parameter)
    {
        if (!CanExecute(parameter)) return false;

        _running = true;
        RaiseCanExecuteChanged();
        try
        {
            await _execute().ConfigureAwait(true);
            return true;
        }
        catch (OperationCanceledException)
        {
            // 切页/关窗导致的取消不是错误：既不上报也不记日志。
            // 没有这一条时，下面的兜底会把每次正常取消都写成一条错误。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_onError is not null)
            {
                _onError(ex);
            }
            else
            {
                // 兜底（2026-11-13 审核 P1-6）：没有 onError 时异常原本会从 async void Execute
                // 逃出去，而全局钩子的 Handled=false 会直接结束进程——一条 IO 异常就能让界面消失。
                // 命令边界是最后一道防线：记下来、吞掉，让用户看到"这次没成功"而不是程序没了。
                UiLog.Error("command", "命令执行失败：" + ex.GetType().Name, ex);
            }
        }
        finally
        {
            _running = false;
            RaiseCanExecuteChanged();
        }
        return false;
    }

    /// <summary>让按钮重新求值（状态刷新后调用）。</summary>
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>
/// 带 <c>CommandParameter</c> 的极简命令（B4-2：GPU 多卡列表里"点开这一张"）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不给 <see cref="DelegateCommand"/> 加一个可空参数</b>：那个类的执行体是
/// <c>Func&lt;Task&gt;</c>，为了吃参数要么改成 <c>Func&lt;object?, Task&gt;</c>（所有既有调用点都得
/// 改签名），要么在内部存两个委托再分支。列表项点击是<b>唯一</b>需要参数的场景，
/// 单独一个类型比把两种语义压进一个类更省阅读成本。
/// </para>
/// <para>
/// <b>为什么执行体是同步的</b>：点开/返回只改视图模型里的选中键，没有任何 I/O；
/// 声明成 <c>Action&lt;object?&gt;</c> 就不必为一次赋值包一层 <c>Task.CompletedTask</c>。
/// 需要异步时把动作写成 <c>_ = SomeAsync()</c> 是错的（异常会逃逸），所以这里不提供异步重载。
/// </para>
/// </remarks>
public sealed class ParameterDelegateCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    /// <summary>构造。</summary>
    /// <param name="execute">动作（参数来自 <c>CommandParameter</c>）。</param>
    /// <param name="canExecute">可执行判定；省略表示恒可执行。</param>
    public ParameterDelegateCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged;

    /// <inheritdoc />
    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    /// <inheritdoc />
    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
        {
            _execute(parameter);
        }
    }

    /// <summary>让按钮重新求值（状态刷新后调用）。</summary>
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

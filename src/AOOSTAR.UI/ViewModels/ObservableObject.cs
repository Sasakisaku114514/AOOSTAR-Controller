using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 最小可用的 <see cref="INotifyPropertyChanged"/> 实现。
/// </summary>
/// <remarks>
/// <para>
/// 手写而不是引 <c>CommunityToolkit.Mvvm</c>：本轮只用到"改字段 + 通知"这一件事，
/// 为一个基类加一个 NuGet 依赖会让 self-contained 发布的体积与供应链管理都多一份负担
/// （M6 的依赖清单里没有它，M6x 也不该偷偷加）。
/// </para>
/// <para>
/// <see cref="SetProperty{T}"/> 用 <c>EqualityComparer&lt;T&gt;.Default</c> 而不是 <c>==</c>：
/// 值类型装箱比较与 <c>double</c> 的 <c>NaN</c> 都需要它，手写 <c>==</c> 在这两种情形下会漏通知。
/// </para>
/// </remarks>
public abstract class ObservableObject : INotifyPropertyChanged
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>字段赋值并在值变化时通知（字段与属性名一致时 <paramref name="propertyName"/> 可省略）。</summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>显式通知（用于计算属性：它们的值随别的字段变，但没有自己的字段）。</summary>
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

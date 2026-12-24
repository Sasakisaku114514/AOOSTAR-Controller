namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 趋势图的定长采样缓冲：只保留最近 <c>capacity</c> 拍，按"旧 → 新"输出快照。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不在控件里裁剪</b>：<c>TrendChart</c> 只吃一份快照，窗口口径由数据源决定
/// （见 <c>Views/Controls/TrendChart.cs</c> 类注释）。缓冲放在视图模型这一层，
/// 采样周期（0.5 / 1 / 2 Hz）改档时只需要改容量，控件不用跟着知道任何时间概念。
/// </para>
/// <para>
/// <b>缺拍写 <see cref="double.NaN"/> 而不是沿用上一值</b>：趋势图把 NaN 当作断点（不连线、不画尾点），
/// 这正是"这一拍没读到"的正确画法。沿用旧值会把断连画成一条水平直线，看起来设备稳定得很。
/// </para>
/// <para>
/// 快照每次都是新数组：<c>TrendChart.Values</c> 是依赖属性，引用不变时 WPF 不会重绘；
/// 复用同一个 <c>List</c> 会让曲线停在第一拍。
/// </para>
/// </remarks>
public sealed class TrendBuffer
{
    private readonly double[] _values;
    private int _next;
    private int _count;

    /// <summary>构造。</summary>
    /// <param name="capacity">保留的采样点数（必须 ≥ 2，否则画不出折线）。</param>
    public TrendBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        _values = new double[capacity];
    }

    /// <summary>容量（采样点数）。</summary>
    public int Capacity => _values.Length;

    /// <summary>当前已有的采样点数。</summary>
    public int Count => _count;

    /// <summary>追加一拍；缓冲满时覆盖最旧的一点。</summary>
    /// <param name="value">本拍数值；无有效读数时传 <see cref="double.NaN"/>。</param>
    public void Add(double value)
    {
        _values[_next] = value;
        _next = (_next + 1) % _values.Length;
        if (_count < _values.Length)
        {
            _count++;
        }
    }

    /// <summary>按"旧 → 新"输出快照（长度 = <see cref="Count"/>）。</summary>
    public double[] Snapshot()
    {
        var result = new double[_count];
        var start = _count == _values.Length ? _next : 0;
        for (var i = 0; i < _count; i++)
        {
            result[i] = _values[(start + i) % _values.Length];
        }

        return result;
    }
}

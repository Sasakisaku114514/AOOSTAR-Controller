using AOOSTAR.UI.Services.Ipc;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 四态对应的界面文案。
/// </summary>
/// <remarks>
/// <b>为什么 <see cref="UiValueState.Fresh"/> / <see cref="UiValueState.Retained"/> 没有文案</b>：
/// 这两态必须由调用方把数值格式化出来（单位、小数位各不相同）。给它们一句通用文案，
/// 就会出现"沿用文案而不是重新格式化"的捷径，最终把旧值原样贴到别的单位上。
/// </remarks>
public static class UiValueText
{
    /// <summary>还没有拿到有效值（四态 <see cref="UiValueState.Pending"/>，也是所有卡片的初值）。</summary>
    public const string Pending = "读取中…";
}

/// <summary>
/// 一张读数卡片的可见状态：数值文本。
/// </summary>
/// <remarks>
/// <b>为什么只剩一个文本属性</b>：V0.07 删除了「数据过期」角标与整卡隐藏，卡片的可见状态
/// 就是那句话本身。四态的判决仍集中在 <see cref="SensorPageViewModel.ObserveCard"/>，
/// 卡片不自己判断状态，避免"文本说读取中、角标却说已过期"这种自相矛盾。
/// </remarks>
public sealed class SensorCardViewModel : ObservableObject
{
    private string _text;
    private bool _isRetained;

    /// <summary>构造。</summary>
    /// <param name="text">初始文本；默认「读取中…」（第一帧之前不该显示 <c>--</c>）。</param>
    public SensorCardViewModel(string text = UiValueText.Pending)
    {
        _text = text;
    }

    /// <summary>数值文本（四态文案之一，或格式化后的数值；绝不出现 <c>--</c>）。</summary>
    public string Text
    {
        get => _text;
        set => SetProperty(ref _text, value);
    }

    /// <summary>
    /// 本拍显示的是保留旧值（四态 <see cref="UiValueState.Retained"/>）。
    /// </summary>
    /// <remarks>
    /// <b>为什么 B4-1 又把状态暴露出来</b>：V0.07 删角标时 Retained 的场景只有"单拍抖动"，
    /// 旧值与新值肉眼无差、不打标是对的；但保留值可能连续多拍（服务端单传感器缺线），
    /// 用户分不清"实时 62 °C"与"几分钟前的 62 °C"。文本没法携带这个信息
    /// （文本就是数字本身），所以状态单独走一个布尔，由页面决定画不画标记。
    /// </remarks>
    public bool IsRetained
    {
        get => _isRetained;
        private set => SetProperty(ref _isRetained, value);
    }

    /// <summary>按一拍观察结果刷新文本。</summary>
    /// <param name="sample">四态状态机的结论。</param>
    /// <param name="format">数值 → 展示文本。<b>只接受有值的输入</b>，从根上排除 <c>format(null)</c>。</param>
    public void Apply(GraceSample sample, Func<double, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);

        Text = sample.State switch
        {
            UiValueState.Pending => UiValueText.Pending,
            UiValueState.Unsupported => SensorValueText.Unsupported,

            // Fresh / Retained 必有值；万一状态机将来被改坏，退化成"读取中"而不是 format(null)。
            _ => sample.Value is { } value ? format(value) : UiValueText.Pending,
        };

        IsRetained = sample.State == UiValueState.Retained;
    }
}

/// <summary>
/// 传感器页视图模型的公共部分：一帧 → 四态文案。
/// </summary>
public abstract partial class SensorPageViewModel : ObservableObject
{
    private readonly SensorGraceTracker _grace = new();

    /// <summary>
    /// 对一个 id 做观察并刷新对应卡片（四态判决只有这一处）。
    /// </summary>
    /// <param name="card">目标卡片。</param>
    /// <param name="snapshot">本拍快照（必须是非空帧）。</param>
    /// <param name="id">传感器 id。</param>
    /// <param name="format">数值 → 展示文本（通常 <see cref="SensorValueText.Number"/> 的偏函数）。</param>
    protected void ObserveCard(SensorCardViewModel card, SensorSnapshot snapshot, string id, Func<double, string> format)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(snapshot);

        card.Apply(_grace.Observe(id, snapshot.Contains(id), snapshot.Value(id)), format);
    }

    /// <summary>
    /// 对一个 id 做四态观察并直接产出文本（表格行、非卡片型读数用）。
    /// </summary>
    /// <param name="snapshot">本拍快照（必须是非空帧）。</param>
    /// <param name="id">传感器 id。</param>
    /// <param name="format">数值 → 展示文本。</param>
    protected string ObserveText(SensorSnapshot snapshot, string id, Func<double, string> format)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(format);

        return TextOf(_grace.Observe(id, snapshot.Contains(id), snapshot.Value(id)), format);
    }

    /// <summary>
    /// 对一个 id 做四态观察，返回<b>完整结论</b>（文本与保留态需要同源时用）。
    /// </summary>
    /// <param name="snapshot">本拍快照（必须是非空帧）。</param>
    /// <param name="id">传感器 id。</param>
    /// <remarks>
    /// <b>为什么 B4-1 加了这个入口</b>：逐核行的频率文本与「保留」小标必须来自<b>同一次</b>
    /// 四态判决——分开调用 <see cref="ObserveText"/> 与状态查询会观察两次，两次的记账
    /// （缺值计数）互相污染，还可能拿到不一致的结论。
    /// </remarks>
    protected GraceSample ObserveSample(SensorSnapshot snapshot, string id)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return _grace.Observe(id, snapshot.Contains(id), snapshot.Value(id));
    }

    /// <summary>四态结论 → 展示文本（<see cref="ObserveText"/> 的共用尾部）。</summary>
    /// <remarks>protected static：调用方（如逐核行）要先拿 <see cref="GraceSample"/>
    /// 自己出「保留」标记，再复用同一套文本规则，保证文本与标记同源。</remarks>
    protected static string TextOf(GraceSample sample, Func<double, string> format) => sample.State switch
    {
        UiValueState.Pending => UiValueText.Pending,
        UiValueState.Unsupported => SensorValueText.Unsupported,
        _ => sample.Value is { } value ? format(value) : UiValueText.Pending,
    };

    /// <summary>
    /// 对一个 id 做四态观察，直接返回"应显示的数值"（Fresh / Retained 才有值）。
    /// </summary>
    /// <param name="snapshot">本拍快照（必须是非空帧）。</param>
    /// <param name="id">传感器 id。</param>
    /// <returns>数值；Pending / Unsupported 是 <c>null</c>。</returns>
    /// <remarks>
    /// <b>为什么总览的 96 号读数要走这里而不是直接 <c>snapshot.Value</c></b>：直接取值会让
    /// "这一拍缺键"立刻把大字号读数清成 <c>--</c>，而服务端偶发漏一条读数（保留层重建、单拍超时）
    /// 在一秒节拍下非常常见。四态的核心承诺是"非空帧缺键时保留上一值"（SDS §2.1b），
    /// 大字号读数没有理由比原来的卡片更脆弱。
    /// </remarks>
    protected double? ObserveNumber(SensorSnapshot snapshot, string id)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var sample = _grace.Observe(id, snapshot.Contains(id), snapshot.Value(id));
        return sample.State is UiValueState.Fresh or UiValueState.Retained ? sample.Value : null;
    }

    /// <summary>该 id 是否在本会话的非空帧里出现过（区分"没有这个传感器"与"这一拍读不到"）。</summary>
    protected bool WasEverPresent(string id) => _grace.WasEverPresent(id);
}

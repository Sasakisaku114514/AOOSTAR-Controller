namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 一个传感器 id 在本拍的展示结论。
/// </summary>
/// <param name="Value">
/// 可渲染的数值。<see cref="UiValueState.Fresh"/> / <see cref="UiValueState.Retained"/> 一定有值；
/// <see cref="UiValueState.Pending"/> / <see cref="UiValueState.Unsupported"/> 一定为 <c>null</c>。
/// </param>
/// <param name="State">四态（见 <see cref="SensorGraceTracker"/> 的伪代码）。</param>
public readonly record struct GraceSample(double? Value, UiValueState State);

/// <summary>
/// 读数四态（V0.07，替代 M9 的 <c>SensorFreshness</c> 三态）。
/// </summary>
/// <remarks>
/// <b>为什么取消 Stale / Hidden</b>：那两态把"这一拍没读到"渲染成 <c>--</c> 与「数据过期」角标，
/// 并最终整卡隐藏。上游已经补值（保留层），界面上再折成缺席，等于把一次正常的采样抖动
/// 报成硬件故障——用户看到的是"数据丢了"。四态里没有"无值但可见"这种状态：
/// 要么有值（Fresh/Retained），要么明说是"还没读到"（Pending）或"本机没有"（Unsupported）。
/// </remarks>
public enum UiValueState
{
    /// <summary>尚未拿到有效值：显示「读取中…」。</summary>
    Pending = 0,

    /// <summary>本拍有值：显示新值。</summary>
    Fresh = 1,

    /// <summary>本拍无值但曾经有过有效值：显示上一值，不加任何标记。</summary>
    Retained = 2,

    /// <summary>连续多个非空帧里该 id 从未出现：显示「本机型不支持」。</summary>
    Unsupported = 3,
}

/// <summary>
/// 四态状态机（按传感器 id 逐键记账，帧级计数由页面级状态承担）。
/// </summary>
/// <remarks>
/// <para>
/// <b>规则表（docs/sds/2026-11-05-v07-data-stability-sds.md §4.1）</b>：
/// </para>
/// <list type="bullet">
/// <item>空帧（<c>Readings.Count == 0</c>）→ 不推进任何计数，一律 <see cref="UiValueState.Pending"/>；</item>
/// <item>本拍有有效值 → <see cref="UiValueState.Fresh"/>，缺值计数清零；</item>
/// <item>本拍无值、但该 id 曾出现过且有旧值 → <see cref="UiValueState.Retained"/>（显示旧值）；</item>
/// <item>本拍无值、该 id 曾出现过却从未给出有效值 → <see cref="UiValueState.Pending"/>；</item>
/// <item>该 id 从未出现且已收到 ≥5 个非空帧 → <see cref="UiValueState.Unsupported"/>；</item>
/// <item>该 id 从未出现且非空帧不足 5 → <see cref="UiValueState.Pending"/>。</item>
/// </list>
/// <para>
/// <b><c>present</c> 与 <c>hasValue</c> 必须分开</b>：<c>SensorMap</c> 对"传感器在、本次无值"
/// 会产出 <c>value=null</c> 的读数。若把这种帧当成"缺席"，服务刚起或空载的那几百毫秒里
/// 界面会闪「本机型不支持」——那是一句错话。<see cref="UiValueState.Unsupported"/> 只判
/// "从未出现"。
/// </para>
/// <para>
/// <b><see cref="UiValueState.Retained"/> 以"曾有有效值"为前提</b>：没有这个前提，
/// 代码就必须写出 <c>format(null)</c> 分支，而它只能落到 <c>--</c> 或 0——
/// 前者是被本轮明确删除的占位符，后者是假读数。
/// </para>
/// <para>
/// <b>为什么帧级计数在 <see cref="BeginFrame"/></b>：按卡累加会让"第 5 帧"取决于该卡被观察了几次，
/// 而一帧里各卡的观察次数并不相同（有的页面只观察 2 张卡）。帧级入口保证"5 帧"就是 5 秒。
/// </para>
/// </remarks>
public sealed class SensorGraceTracker
{
    // 连续多少个非空帧里从未出现，才判"本机型不支持"：5 s 足够覆盖服务刚起时的首帧空窗。
    private const int UnsupportedAfterNonEmptyFrames = 5;

    private sealed class KeyState
    {
        /// <summary>该 id 是否在本会话的某个非空帧里出现过（哪怕值为 null）。</summary>
        public bool PresentSeen { get; set; }

        /// <summary>最近一次有效值（只由 Fresh 写入）。</summary>
        public double? LastValue { get; set; }

        /// <summary>连续无值的帧数（仅诊断用，不参与判决）。</summary>
        public int Misses { get; set; }
    }

    private readonly Dictionary<string, KeyState> _states = new(StringComparer.Ordinal);

    /// <summary>本帧是否为空帧（由 <see cref="BeginFrame"/> 设定）。</summary>
    public bool FrameIsEmpty { get; private set; } = true;

    /// <summary>本会话累计收到的非空帧数。</summary>
    public int NonEmptyFrames { get; private set; }

    /// <summary>
    /// 标记一帧开始。<b>每个页面每帧必须调用一次且只一次</b>。
    /// </summary>
    /// <param name="frameIsEmpty">本帧是否没有任何读数。</param>
    /// <remarks>
    /// 空帧不推进 <see cref="NonEmptyFrames"/>：整帧失败（服务重启、管道重建）不等于"这些传感器
    /// 都不存在"。若空帧也计数，一次重启就会把所有卡片打成「本机型不支持」。
    /// </remarks>
    public void BeginFrame(bool frameIsEmpty)
    {
        FrameIsEmpty = frameIsEmpty;
        if (!frameIsEmpty)
        {
            NonEmptyFrames++;
        }
    }

    /// <summary>
    /// 观察一帧里某个 id 的情况。
    /// </summary>
    /// <param name="id">传感器 id。</param>
    /// <param name="present">本帧的读数列表里是否出现了该 id（值为 null 也算出现）。</param>
    /// <param name="value">本帧值（<c>null</c> / 非有限值按无值处理）。</param>
    /// <returns>应显示的数值与四态。</returns>
    public GraceSample Observe(string id, bool present, double? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        if (FrameIsEmpty)
        {
            // 空帧不记账：既不清零，也不累加缺值计数。
            return new GraceSample(null, UiValueState.Pending);
        }

        if (!_states.TryGetValue(id, out var state))
        {
            state = new KeyState();
            _states[id] = state;
        }

        var hasValue = value is { } candidate && double.IsFinite(candidate);
        if (present)
        {
            state.PresentSeen = true;
        }

        if (hasValue)
        {
            var number = value.GetValueOrDefault();
            state.Misses = 0;
            state.LastValue = number;
            return new GraceSample(number, UiValueState.Fresh);
        }

        state.Misses++;

        if (state.PresentSeen && state.LastValue is { } last)
        {
            return new GraceSample(last, UiValueState.Retained);
        }

        if (state.PresentSeen)
        {
            // 传感器在，但至今一个有效值都没给过：仍是"读取中"，不是"不支持"。
            return new GraceSample(null, UiValueState.Pending);
        }

        return NonEmptyFrames >= UnsupportedAfterNonEmptyFrames
            ? new GraceSample(null, UiValueState.Unsupported)
            : new GraceSample(null, UiValueState.Pending);
    }

    /// <summary>该 id 是否在本会话的非空帧里出现过（哪怕值为 null）。</summary>
    public bool WasEverPresent(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return _states.TryGetValue(id, out var state) && state.PresentSeen;
    }

    /// <summary>清空全部记账（换数据源 / 重新接入时用，帧计数一并归零）。</summary>
    public void Reset()
    {
        _states.Clear();
        NonEmptyFrames = 0;
        FrameIsEmpty = true;
    }
}

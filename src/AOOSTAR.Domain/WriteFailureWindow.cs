namespace AOOSTAR.Domain;

/// <summary>
/// 写失败滑窗（SDS §3.3 规则 5）：纯逻辑计数，<b>不持时钟、不做 IO</b>。
/// 时间戳由调用方随每次写入结果一起传入，计数状态由 ControlWorker 持有。
/// </summary>
/// <remarks>
/// 语义：
/// <list type="bullet">
/// <item>窗口内失败次数达到阈值 → <see cref="ShouldTripAt"/> 为 true（首发 3 次 / 5 min）。</item>
/// <item><b>任何一次成功即清零</b>——连续失败才有意义，偶发失败不该锁用户。</item>
/// <item>窗口外的旧记录在每次 <see cref="Record"/> 时淘汰，因此内存不会无限增长。</item>
/// <item>乱序时间戳不得倒退窗口：以「已见过的最大时刻」为窗口右端，
/// 且已被判定过期的乱序记录直接丢弃、不计入。</item>
/// </list>
/// <para>
/// <b>判定必须显式传 <c>now</c></b>（<see cref="ShouldTripAt"/> 是唯一的判定入口）：
/// 本类零时钟依赖，因此不存在「无参自判」这种会随真实时间失效的用法。
/// 若提供无参版本并以「最后一次 <see cref="Record"/> 的时刻」当窗口右端，5 分钟无新写入时
/// 结果会停在之前算出的 true 上，形成<b>幽灵触发</b>——下游据此强制回退，这个洞不能留。
/// </para>
/// </remarks>
public sealed class WriteFailureWindow
{
    private readonly List<DateTimeOffset> _failures = new(capacity: 8);
    private readonly int _threshold;
    private readonly TimeSpan _window;
    private DateTimeOffset? _lastSeen;

    /// <summary>按阈值与窗口创建。</summary>
    /// <exception cref="ArgumentException">阈值 &lt; 1 或窗口 &lt;= 0。</exception>
    public WriteFailureWindow(int threshold, TimeSpan window)
    {
        if (threshold < 1)
        {
            throw new ArgumentException($"threshold 必须 >= 1，实际 {threshold}", nameof(threshold));
        }

        if (!(window > TimeSpan.Zero))
        {
            throw new ArgumentException($"window 必须 > 0，实际 {window}", nameof(window));
        }

        _threshold = threshold;
        _window = window;
    }

    /// <summary>按安全策略的 <see cref="SafetyPolicy.WriteFailureThreshold"/> / <see cref="SafetyPolicy.WriteFailureWindow"/> 创建。</summary>
    public WriteFailureWindow(SafetyPolicy policy)
        : this(ThresholdOf(policy), policy.WriteFailureWindow)
    {
    }

    /// <summary>
    /// 内部缓冲区里当前的失败记录条数。<b>仅用于诊断/测试</b>：它按「最后一次
    /// <see cref="Record"/> 的时刻」裁剪，不随真实时间推进；任何安全判定都必须用
    /// <see cref="ShouldTripAt"/>。
    /// </summary>
    public int FailureCount => _failures.Count;

    /// <summary>
    /// 按给定的「现在」判定是否已越阈值；不改变内部状态，也不会把过期记录算进去。
    /// <b>这是唯一的判定入口</b>——必须由调用方提供时刻，本类不读时钟。
    /// </summary>
    public bool ShouldTripAt(DateTimeOffset now) =>
        _failures.Count(at => now - at <= _window) >= _threshold;

    /// <summary>记录一次写入结果。</summary>
    /// <param name="at">该次写入的时刻。</param>
    /// <param name="success">写后读回是否在容差内。</param>
    public void Record(DateTimeOffset at, bool success)
    {
        // 乱序时间戳：窗口右端只前进不后退。
        var now = _lastSeen is { } seen && seen > at ? seen : at;
        _lastSeen = now;

        PruneExpired(now);

        if (success)
        {
            _failures.Clear();
            return;
        }

        if (now - at > _window)
        {
            // 迟到的旧记录已落在窗口外，不能计入。
            return;
        }

        _failures.Add(at);
    }

    private void PruneExpired(DateTimeOffset now) => _failures.RemoveAll(at => now - at > _window);

    private static int ThresholdOf(SafetyPolicy policy) =>
        (policy ?? throw new ArgumentNullException(nameof(policy))).WriteFailureThreshold;
}

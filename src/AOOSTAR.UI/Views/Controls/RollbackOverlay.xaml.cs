using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AOOSTAR.UI.Views.Controls;

/// <summary>
/// 15 s 倒计时覆盖层：「保持」提交，「立即恢复」或超时回滚（SDS #80.7 / #80.9）。
/// </summary>
/// <remarks>
/// <para>
/// <b>本控件只管计时与发事件，不碰任何平台调用</b>：提交与回滚都由壳层转给
/// <c>DisplaySessionService</c>（<c>CommitPendingAsync</c> / <c>RestoreLastConfigAsync</c> /
/// <c>RestorePendingModeAsync</c>）。
/// 控件自己调服务会绕开"窗口迁移 → 覆盖层可见性确认 → 开始计时"的顺序约束（P0-4）。
/// </para>
/// <para>
/// <b>计时为什么由外层启动</b>：起点必须后移到"窗口已迁到剩余活动屏、覆盖层确认可见"之后。
/// 若在构造函数/显示时自动开表，拓扑切换失败的窗口可能还停在被关掉的那块屏上，
/// 用户既看不到也点不到「保持」，功能会退化成"必然自动回滚"。
/// </para>
/// </remarks>
public partial class RollbackOverlay : UserControl
{
    private readonly DispatcherTimer _timer;
    private int _remainingSeconds;

    /// <summary>构造。</summary>
    public RollbackOverlay()
    {
        InitializeComponent();

        // 1 s 的倒计时：只用整数秒显示，不需要更高精度；与"单一数据刷新计时器"分开是刻意的——
        // 它只在拓扑切换后的 15 s 内存在，混进 1 s 数据计时器会让节拍互相拖累。
        _timer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _timer.Tick += OnCountdownTick;
    }

    /// <summary>用户点了「保持」。</summary>
    public event EventHandler? KeepRequested;

    /// <summary>用户点了「立即恢复」，或倒计时归零（两者语义相同：回滚）。</summary>
    public event EventHandler? RestoreRequested;

    /// <summary>是否正在倒计时。</summary>
    public bool IsCountingDown => _timer.IsEnabled;

    /// <summary>覆盖层标题（拓扑/分辨率各一套文案，由壳层按 pending 类型传入）。</summary>
    public string Title
    {
        get => TitleLabel.Text;
        set => TitleLabel.Text = value ?? string.Empty;
    }

    /// <summary>倒计时下方的说明（"秒后自动恢复上次显示配置" / "秒后自动恢复原分辨率"）。</summary>
    public string Subtitle
    {
        get => SubtitleLabel.Text;
        set => SubtitleLabel.Text = value ?? string.Empty;
    }

    /// <summary>「保持」按钮文案。</summary>
    /// <remarks>
    /// <b>为什么保持按钮也要能改</b>：拓扑路径的"保持"意味着"接受新布局"，分辨率路径意味着
    /// "接受新分辨率"——动作后果不同，按钮却叫同一个名字时，用户只能靠标题去猜。
    /// 本批两条路径的文案恰好都是"保持"，但参数化之后将来加第三条（如刷新率）不必再改控件。
    /// </remarks>
    public string KeepText
    {
        get => KeepButton.Content as string ?? string.Empty;
        set => KeepButton.Content = value ?? string.Empty;
    }

    /// <summary>
    /// 显示覆盖层（<b>不</b>开始计时）。
    /// </summary>
    /// <param name="detail">副标题（服务返回的短文案）。</param>
    /// <remarks>
    /// 显示与计时分开，是为了让壳层能在"显示之后、计时之前"做
    /// <c>PointToScreen</c> 复核（<c>IsVisible</c> 只有在 <c>Visibility=Visible</c>
    /// 且布局跑完之后才为真）。
    /// </remarks>
    public void Present(string detail)
    {
        DetailLabel.Text = detail ?? string.Empty;
        CountdownLabel.Text = "—";
        Visibility = Visibility.Visible;
        UpdateLayout();
    }

    /// <summary>
    /// 显示覆盖层并应用本次变更类型的文案（B3b-1 参数化）。
    /// </summary>
    /// <param name="detail">服务返回的短文案。</param>
    /// <param name="title">标题（本地化后）。</param>
    /// <param name="subtitle">倒计时说明（本地化后）。</param>
    /// <param name="keepText">「保持」按钮文案（本地化后）。</param>
    public void Present(string detail, string title, string subtitle, string keepText)
    {
        Title = title;
        Subtitle = subtitle;
        KeepText = keepText;
        Present(detail);
    }

    /// <summary>开始倒计时（秒数为 <paramref name="timeout"/> 向上取整）。</summary>
    /// <param name="timeout">倒计时长度（生产为 15 s）。</param>
    public void StartCountdown(TimeSpan timeout)
    {
        _remainingSeconds = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds));
        CountdownLabel.Text = _remainingSeconds.ToString(CultureInfo.InvariantCulture);
        _timer.Start();
    }

    /// <summary>停止计时但保留覆盖层（用于"提交失败 → 立刻回滚"这类需要保留信息的路径）。</summary>
    public void StopCountdown() => _timer.Stop();

    /// <summary>收起覆盖层并停止计时。</summary>
    public void Dismiss()
    {
        _timer.Stop();
        Visibility = Visibility.Collapsed;
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        _remainingSeconds--;

        if (_remainingSeconds <= 0)
        {
            // 超时与「立即恢复」同义：先停表再抛事件，避免处理过程中又跳一拍。
            _timer.Stop();
            RestoreRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        CountdownLabel.Text = _remainingSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private void OnKeepClick(object sender, RoutedEventArgs e) => KeepRequested?.Invoke(this, EventArgs.Empty);

    private void OnRestoreClick(object sender, RoutedEventArgs e) => RestoreRequested?.Invoke(this, EventArgs.Empty);
}

using System.Windows;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Views.Controls;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 状态条消息的生命周期（D2，审计 #10）：错误 10 s 后收成可点的 <c>!</c>，普通消息 5 s 后清除。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么状态条需要生命周期</b>：以前的 <c>Report</c> 是"写上去就不管了"，一句
/// "已切换到窗口化"会挂到用户关窗为止。状态条是这一屏唯一的常驻事实区，旧消息赖着不走，
/// 就等于让用户以为那件事还在发生。
/// </para>
/// <para>
/// <b>为什么错误收成标记而不是清掉</b>：错误是用户<b>需要</b>读到的信息，10 s 后自动消失等于
/// "看漏了就没了"。收起成 <c>!</c> 保留了"这里有过一条坏消息"的痕迹，点开能重新读全文，
/// 顺手把全文放进剪贴板——真机排障时用户第一件事就是复制那句话。
/// </para>
/// <para>
/// <b>为什么计时在视图模型里、且可注入</b>：计时若写在视图的事件里，切页/重绘会打断它；
/// 而"真的等 10 秒"的用例在 CI 上等于随机失败。因此等待器与复制动作都是构造参数，
/// 生产走默认实现，用例走可控实现。
/// </para>
/// </remarks>
public sealed class StatusMessageViewModel : ObservableObject, IDisposable
{
    /// <summary>错误消息的展开时长（超过即收起为标记）。</summary>
    public static readonly TimeSpan ErrorLifetime = TimeSpan.FromSeconds(10);

    /// <summary>普通/成功消息的显示时长（到点清除，不留标记）。</summary>
    public static readonly TimeSpan InfoLifetime = TimeSpan.FromSeconds(5);

    /// <summary>收起后的小标记（一个字符，但它把"这里有过错误"留在了屏幕上）。</summary>
    public const string MarkerText = "!";

    // 三个键：空闲文案 + 点「!」后的两条提示。`const` 取不到资源——留着就等于把
    // "就绪/已复制/复制失败"钉成永久中文（en 状态条上唯一残留的那三个字就是它）。
    private const string IdleKey = "S.Status.Ready";
    private const string CopiedKey = "S.Status.Copied";
    private const string CopyFailedKey = "S.Status.CopyFailed";

    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<string> _copy;
    private readonly ILocalizer? _localizer;

    private string _codeText = string.Empty;
    private string _messageText = string.Empty;
    private string _copyHintText = string.Empty;
    private bool _hasMarker;
    private bool _isExpanded;
    private StatusSeverity _severity = StatusSeverity.Normal;

    /// <summary>是否仍处于"空闲"（还没有任何消息）：只有这个状态会在切语言后重渲染。</summary>
    /// <remarks>
    /// 消息正文是调用方给的**渲染快照**（A2 之前都是字符串），切语言后本来就停在旧语言；
    /// 只有"就绪"这一格的文案来源是我们自己——它必须跟着语言走，否则 en 状态条上
    /// 永远挂着那两个字（370 实测）。
    /// </remarks>
    private bool _isIdle;

    // 全文只在"收起/展开"之间搬运，两条字段是它唯一的存放处：标记态下 MessageText 已清空，
    // 但用户点一下仍要能拿回完整内容（包括前半段的错误码）。
    private string _fullCodeText = string.Empty;
    private string _fullMessageText = string.Empty;

    private CancellationTokenSource? _cts;
    private Task _expiry = Task.CompletedTask;
    private bool _disposed;

    /// <summary>创建状态条消息模型（生产路径：真实等待器 + 系统剪贴板）。</summary>
    public StatusMessageViewModel()
        : this(delay: null, copy: null)
    {
    }

    /// <summary>创建状态条消息模型。</summary>
    /// <param name="delay">
    /// 等待器（时长 + 取消 → 任务）。<c>null</c> = <see cref="Task.Delay(TimeSpan, CancellationToken)"/>。
    /// </param>
    /// <param name="copy">复制动作。<c>null</c> = 写系统剪贴板（失败只记日志，不抛给用户）。</param>
    /// <param name="localizer">
    /// 文案来源（空闲文案与复制提示）。<c>null</c> = 按宿主解析；无宿主（纯逻辑用例）时
    /// 这三处为空串——不回落键名，状态条上出现 <c>S.Status.Ready</c> 比空白更难解释。
    /// </param>
    internal StatusMessageViewModel(
        Func<TimeSpan, CancellationToken, Task>? delay,
        Action<string>? copy,
        ILocalizer? localizer = null)
    {
        _delay = delay ?? ((duration, ct) => Task.Delay(duration, ct));
        _copy = copy ?? CopyToClipboard;
        _localizer = localizer;

        SetIdle();
    }

    /// <summary>状态条左侧的错误码前缀（非错误消息时为空串）。</summary>
    public string CodeText
    {
        get => _codeText;
        private set => SetProperty(ref _codeText, value);
    }

    /// <summary>状态条右侧的消息正文（收起/清除后为空串）。</summary>
    public string MessageText
    {
        get => _messageText;
        private set => SetProperty(ref _messageText, value);
    }

    /// <summary>是否有真实消息（空闲态为 false）。</summary>
    /// <remarks>
    /// 2026-12-01 用户裁决：状态条不再常驻显示「就绪」——空闲时整行收起，
    /// 有新消息才展开。视口因此多出约 67 DIP 给页面内容。
    /// </remarks>
    public bool HasMessage => !_isIdle;

    /// <summary>是否显示 <c>!</c> 标记（只对错误消息为真，且仅在收起之后）。</summary>
    public bool HasMarker
    {
        get => _hasMarker;
        private set => SetProperty(ref _hasMarker, value);
    }

    /// <summary>
    /// 是否处于"展开"态：正文换行显示全文（平时单行省略）。
    /// </summary>
    /// <remarks>
    /// 省略仍然保留（一屏放不下长句），但展开是"我现在就要读完这句话"的明确动作，
    /// 这时再省略就没意义了——用户点这一下就是为了看全文。
    /// </remarks>
    public bool IsExpanded
    {
        get => _isExpanded;
        private set => SetProperty(ref _isExpanded, value);
    }

    /// <summary>点标记后的提示（"已复制" / "复制失败"；空串时不占位）。</summary>
    public string CopyHintText
    {
        get => _copyHintText;
        private set => SetProperty(ref _copyHintText, value);
    }

    /// <summary>
    /// 当前消息的严重程度（决定状态条的颜色：<see cref="StatusSeverity.Normal"/> 绿 /
    /// <see cref="StatusSeverity.Warn"/> 黄 / <see cref="StatusSeverity.Danger"/> 红）。
    /// </summary>
    /// <remarks>
    /// 复用总览页的同一个枚举（<c>Views.Controls.StatusSeverity</c>）：两处表达的是同一件事
    /// （"这条事实有多严重"），再造一个同名列会让 XAML 里出现两个 <c>StatusSeverity</c>，
    /// 每处引用都要先确认是哪一个。
    /// </remarks>
    public StatusSeverity Severity
    {
        get => _severity;
        private set => SetProperty(ref _severity, value);
    }

    /// <summary>当前这条消息的全文（含错误码前缀）：复制与展开都用它。</summary>
    public string FullText => _fullCodeText.Length == 0
        ? _fullMessageText
        : _fullCodeText + " " + _fullMessageText;

    /// <summary>当前这条消息的过期任务（用例据此"等它到期"，不必真的 sleep）。</summary>
    internal Task Expiry => _expiry;

    /// <summary>
    /// 上一条消息（新消息覆盖旧消息并重置计时）。
    /// </summary>
    /// <param name="codeText">错误码前缀（普通消息传空串）。</param>
    /// <param name="message">消息正文。</param>
    /// <param name="isError">
    /// 是否错误类。类别决定时长（10 s / 5 s）与到期形态（留标记 / 清空）——
    /// 由调用方按"是不是非 Ok 的码"判定，本类不认识 <c>DisplayCode</c>。
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> 为 null。</exception>
    public void Report(string? codeText, string message, bool isError) =>
        Report(isError ? StatusSeverity.Danger : StatusSeverity.Normal, codeText, message);

    /// <summary>
    /// 上一条消息（带严重程度的重载，SDS §5.4 的三态）。
    /// </summary>
    /// <param name="severity">
    /// 严重程度：决定颜色、时长（非 <see cref="StatusSeverity.Normal"/> 走错误档 10 s）与到期形态（留标记 / 清空）。
    /// </param>
    /// <param name="codeText">错误码前缀（普通消息传空串）。</param>
    /// <param name="message">消息正文。</param>
    /// <remarks>
    /// <b>为什么保留 <c>bool</c> 重载</b>：13 处既有调用表达的是"这是不是错误"，语义没问题；
    /// 加一个重载而不是改签名，是让三态<b>只</b>落在需要它的显示路径上，其余调用方一行都不用动。
    /// 「不是 Normal」的判定（10 s 与 <c>!</c> 标记）仍按"是否正常"算——部分回滚也要用户读到，
    /// 黄与红只差颜色。
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> 为 null。</exception>
    public void Report(StatusSeverity severity, string? codeText, string message)
    {
        // 窗口已经关了：再写就是往一个已销毁的控件上推属性，绑定会抛在 UI 线程上
        // （关窗期间后台任务还在报"已停止采样"这类结论）。
        if (_disposed)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(message);

        // 上新消息先掐掉上一条的计时：否则旧的回调会把刚写上去的新消息一起抹掉。
        CancelPending();

        _isIdle = false;
        OnPropertyChanged(nameof(HasMessage));

        _fullCodeText = codeText ?? string.Empty;
        _fullMessageText = message;

        CodeText = _fullCodeText;
        MessageText = _fullMessageText;
        Severity = severity;
        HasMarker = false;
        IsExpanded = false;
        CopyHintText = string.Empty;

        Start(severity == StatusSeverity.Normal ? InfoLifetime : ErrorLifetime, leaveMarker: severity != StatusSeverity.Normal);
    }

    /// <summary>
    /// 点 <c>!</c> 标记：重新展开全文 10 s，并把全文复制到剪贴板。
    /// </summary>
    /// <remarks>
    /// 非标记态调用是空操作：标记只在错误收起后存在，此时屏幕上本来就有正文，
    /// 再"展开"一次只会让计时莫名其妙地重置。
    /// </remarks>
    public void Expand()
    {
        if (!_hasMarker)
        {
            return;
        }

        CancelPending();

        HasMarker = false;
        IsExpanded = true;
        CodeText = _fullCodeText;
        MessageText = _fullMessageText;

        CopyHintText = TryCopy(FullText) ? Render(CopiedKey) : Render(CopyFailedKey);

        // 展开也是 10 s：这一条仍然是错误，收起后必须重新变成标记（否则读漏一次就再也找不回来）。
        Start(ErrorLifetime, leaveMarker: true);
    }

    /// <summary>语言已切换：空闲态的"就绪"按新语言重渲染（消息正文是快照，A2 才改）。</summary>
    public void OnLanguageChanged()
    {
        if (_isIdle && !_disposed)
        {
            SetIdle();
        }
    }

    /// <summary>回到空闲：正文与全文都置为当前语言的"就绪"。</summary>
    private void SetIdle()
    {
        _isIdle = true;
        var idle = Render(IdleKey);
        _fullMessageText = idle;
        MessageText = idle;
        OnPropertyChanged(nameof(HasMessage));
    }

    /// <summary>取一条本地化文案；<b>没有语言服务也没有宿主时为空串</b>（不回落键名）。</summary>
    private string Render(string key) =>
        _localizer is { } localizer
            ? LocalizedText.Format(localizer, key)
            : System.Windows.Application.Current is null
                ? string.Empty
                : LocalizedText.Format(key);

    /// <summary>关窗时停表（不再有任何回调会碰已经销毁的控件）。</summary>
    public void Dispose()
    {
        _disposed = true;
        CancelPending();
        _expiry = Task.CompletedTask;
    }

    private void Start(TimeSpan lifetime, bool leaveMarker)
    {
        // 关窗后不再起新计时：起来了也只有一次注定要回写已销毁控件的回调。
        if (_disposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _cts = cts;
        _expiry = ExpireAsync(cts, lifetime, leaveMarker);
    }

    private async Task ExpireAsync(CancellationTokenSource cts, TimeSpan lifetime, bool leaveMarker)
    {
        try
        {
            await _delay(lifetime, cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 已被下一条消息替换 / 窗口已关：这条的使命结束了，不是错误。
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 等待器自己出错（注入实现有 bug / 计时器被环境打断）不等于"这条消息永不过期"：
            // 那样状态条会把一条已经过时的结论一直挂在屏幕上，而唯一的计时器已经死了。
            // 记一笔诊断，然后照常走到期逻辑。
            UiLog.Error("status.expire", "状态条计时失败，按到期处理：" + ex.GetType().Name, ex);
        }

        if (cts.IsCancellationRequested || _disposed)
        {
            // 等待器可能不理会取消令牌，所以再确认一次"我还是当前这条"。
            return;
        }

        // Keep the actual task until its final notification has been published.
        if (!ReferenceEquals(Interlocked.CompareExchange(ref _cts, null, cts), cts)) return;
        cts.Dispose();

        CodeText = string.Empty;
        MessageText = string.Empty;
        IsExpanded = false;
        CopyHintText = string.Empty;
        HasMarker = leaveMarker;
    }

    private void CancelPending()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
    }

    private bool TryCopy(string text)
    {
        try
        {
            _copy(text);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 剪贴板是全局资源，别的进程正开着它时 SetText 会抛。用户点了复制却没复制上，
            // 必须说出来（提示改成"复制失败"），而不是静默当作成功。
            UiLog.Error("status.copy", "复制状态条全文失败：" + ex.GetType().Name, ex);
            return false;
        }
    }

    /// <summary>默认复制实现：写系统剪贴板（只在这里碰 WPF 的剪贴板，便于用例替换）。</summary>
    private static void CopyToClipboard(string text) => Clipboard.SetText(text);
}

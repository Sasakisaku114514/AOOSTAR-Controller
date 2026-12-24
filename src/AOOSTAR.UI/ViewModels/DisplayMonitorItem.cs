using System.ComponentModel;
using System.Globalization;
using AOOSTAR.Application.Display;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 设置页逐显示器列表的一行（B1.5-d）：友好名、内置/外接、连接状态、主屏徽标、分辨率、相对位置。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是不可变的普通对象而不是带通知的 VM</b>：列表在每次 <see cref="SettingsViewModel.Refresh"/>
/// 时整表重建（热插拔会让 GDI 名与 Bounds 一起重排，逐项 diff 的成本高于重建），
/// 单行的属性没有任何"就地更新"的场景。
/// </para>
/// <para>
/// <b>状态的三档是刻意的</b>：活动（在当前拓扑里）≠ 可接入（target 可用但没点亮，比如
/// 「仅内置」下的外接屏）≠ 离线（连 target 都不可用）。把后两档合并成"未活动"会让用户
/// 分不清"插着没点亮"和"根本没插好"，两种情况的排查动作完全不同。
/// </para>
/// <para>
/// <b>M11-C2a：三处文案改为"存键 + 现渲染"</b>。<see cref="Create"/> 原先在构造期就把
/// <c>TagText</c>/<c>StatusText</c>/<c>PositionText</c> 渲染成字符串，而列表**不随语言切换重建**
/// （重建要等下一拍 <c>Refresh</c>，最多 5 s 且会闪）——切语言后这三处会停在旧语言。
/// 现在行对象持有键与 <see cref="ILocalizer"/>，属性每次取值现渲染，并由
/// <see cref="RaiseLanguageChanged"/> 发通知让绑定重取。
/// </para>
/// </remarks>
public sealed class DisplayMonitorItem : INotifyPropertyChanged
{
    private readonly ILocalizer? _localizer;
    private readonly string _tagKey;
    private readonly string _statusKey;
    private readonly L10n? _positionMessage;
    private readonly DisplayMode? _mode;

    private DisplayMonitorItem(
        string friendlyName,
        string tagKey,
        string statusKey,
        bool isPrimary,
        bool canSetPrimary,
        DisplayMode? mode,
        L10n? positionMessage,
        DelegateCommand setPrimaryCommand,
        ILocalizer? localizer)
    {
        FriendlyName = friendlyName;
        _tagKey = tagKey;
        _statusKey = statusKey;
        IsPrimary = isPrimary;
        CanSetPrimary = canSetPrimary;
        _mode = mode;
        _positionMessage = positionMessage;
        SetPrimaryCommand = setPrimaryCommand;
        _localizer = localizer;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>友好名（EDID 或驱动提供的显示名）。</summary>
    public string FriendlyName { get; }

    /// <summary>内置/外接标签文案。</summary>
    public string TagText => Render(_tagKey);

    /// <summary>连接状态文案（活动 / 可接入 / 离线）。</summary>
    public string StatusText => Render(_statusKey);

    /// <summary>是否为 Windows 主屏（MONITORINFO 口径，画布与「设为主屏」都以它为锚）。</summary>
    public bool IsPrimary { get; }

    /// <summary>「设为主屏」按钮是否可点：当前主屏行禁用（把自己设为主屏是空操作）。</summary>
    public bool CanSetPrimary { get; }

    /// <summary>当前分辨率文案（读不到时为空串，不编 0×0）。</summary>
    public string ResolutionText => _mode is { } mode ? mode.ToString() : string.Empty;

    /// <summary>桌面相对位置文案（Bounds 原点相对主屏，形如 <c>位置 +1920,0</c>）。</summary>
    public string PositionText => _positionMessage is { } message ? Render(message) : string.Empty;

    /// <summary>「设为主屏」（走服务的 pending + watchdog 链）。</summary>
    public DelegateCommand SetPrimaryCommand { get; }

    /// <summary>语言已切换：三个"存键 + 现渲染"的属性逐个重发通知（列表本身不重建）。</summary>
    public void RaiseLanguageChanged()
    {
        OnPropertyChanged(nameof(TagText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(PositionText));
    }

    /// <summary>把待渲染文案折成当前语言的字符串。</summary>
    private string Render(L10n message) => Render(message.Key, message.Args);

    /// <summary>
    /// 取文案：注入了语言服务就按它渲染；没注入则沿用旧的宿主口径（无 <c>Application</c> 时返回空串，
    /// 不去装载资源字典——MTA 用例线程首次装载会抛）。
    /// </summary>
    private string Render(string key, params (string Name, object? Value)[] arguments) =>
        _localizer is { } localizer
            ? LocalizedText.Format(localizer, key, arguments)
            : System.Windows.Application.Current is null
                ? string.Empty
                : LocalizedText.Format(key, arguments);

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// 从读回的 target 构造一行。
    /// </summary>
    /// <param name="target">读回的显示器。</param>
    /// <param name="primary">当前主屏（读不到为 <c>null</c>；此时没有任何一行带徽标）。</param>
    /// <param name="setPrimary">「设为主屏」的动作（闭包捕获本行 target）。</param>
    /// <param name="localizer">文案来源；<c>null</c> = 按宿主解析（与 <see cref="SettingsViewModel"/> 同口径）。</param>
    public static DisplayMonitorItem Create(
        DisplayTarget target,
        DisplayTarget? primary,
        Func<Task> setPrimary,
        ILocalizer? localizer = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(setPrimary);

        var statusKey = StateKey(target.IsActive, target.TargetAvailable);

        // 位置相对主屏锚：主屏读不到时不编一个"(0,0)"——没有锚的坐标比没有坐标更误导。
        var positionMessage = primary is null
            ? (L10n?)null
            : L10n.Of("S.Settings.Display.Monitor.Position", ("position", FormatOffset(target, primary)));

        return new DisplayMonitorItem(
            target.FriendlyName,
            target.IsInternal
                ? "S.Settings.Display.Monitor.Tag.Internal"
                : "S.Settings.Display.Monitor.Tag.External",
            statusKey,
            primary is not null && target.IsPrimary,
            !target.IsPrimary,
            target.CurrentMode,
            positionMessage,
            new DelegateCommand(setPrimary),
            localizer);
    }

    /// <summary>连接状态 → 字典键（internal：状态映射是本行的唯一业务规则，用例直接钉键名）。</summary>
    internal static string StateKey(bool isActive, bool targetAvailable) => isActive
        ? "S.Settings.Display.Monitor.State.Active"
        : targetAvailable
            ? "S.Settings.Display.Monitor.State.Available"
            : "S.Settings.Display.Monitor.State.Offline";

    /// <summary>原点相对主屏的偏移（物理像素，符号恒显：<c>+1920,0</c> / <c>-1920,0</c>）。</summary>
    /// <remarks>internal：符号规则（非负补 <c>+</c>）是文案契约，用例直接钉字符串。</remarks>
    internal static string FormatOffset(DisplayTarget target, DisplayTarget primary)
    {
        var x = target.Bounds.Left - primary.Bounds.Left;
        var y = target.Bounds.Top - primary.Bounds.Top;
        return string.Create(CultureInfo.InvariantCulture, $"{Sign(x)}{x.ToString(CultureInfo.InvariantCulture)},{Sign(y)}{y.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>非零偏移前补 <c>+</c>：正负是相对位置唯一的可读信息；0 不加号（+0 只会造成误读）。</summary>
    private static string Sign(int value) => value > 0 ? "+" : string.Empty;
}

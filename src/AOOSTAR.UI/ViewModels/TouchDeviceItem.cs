using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 设置页「触控绑定」区里的一行设备（#78.3 的逐设备勾选单元）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把"是否物理 HID"做成只读文案而不是可编辑</b>：分类是
/// <c>PhysicalHidClassifier</c> 的正向白名单结论（SDS #78.2），用户在界面上能改的只有
/// "这次参不参与绑定"，不是"它是不是物理设备"。把分类做成可编辑会让
/// "虚拟设备被误标成物理"这种错误在 UI 上合法化，而它正是 R-5 要防的形态。
/// </para>
/// <para>
/// <b>设备路径只在这里</b>：它是身份（刷新后用来保持勾选状态），<b>不进日志、不进证据</b>
/// （含序列号，SDS §10 白名单之外）。界面上也不显示。
/// </para>
/// <para>
/// <b>文案"存事实 + 现渲染"（M11-C2d）</b>：这一行原来是"构造时把中文拼进字符串"
/// （<c>ProductName + " · " + "物理 HID"</c>），切语言后停在旧语言；而列表**不重建**，
/// 所以看不出任何异常——页面其余部分已经是英文，只有这几行还是中文。
/// 现在只存事实（是否物理 HID、映射到哪块屏、是否已绑），文案由键现渲染，
/// 切语言时由 <see cref="RaiseLanguageChanged"/> 通知绑定重取。
/// </para>
/// </remarks>
public sealed class TouchDeviceItem : ObservableObject
{
    private readonly ILocalizer? _localizer;
    private string? _mappedDisplay;
    private bool _boundToBuiltIn;
    private bool _isSelected;

    /// <summary>构造。</summary>
    /// <param name="devicePath">设备接口路径（身份，界面不显示）。</param>
    /// <param name="productName">产品名（界面显示的就是它）。</param>
    /// <param name="isPhysicalHid">是否物理 HID（实现层分类结论，原样展示）。</param>
    /// <param name="mappedDisplay">
    /// 当前映射到的显示器 GDI 名；<b><c>null</c> = 未映射</b>（界面文案由字典给，
    /// 不再由调用方塞一句中文进来——那样"未映射"就成了第二份文案，改字典不会同步）。
    /// </param>
    /// <param name="boundToBuiltIn">是否已绑到自带屏（<c>TouchBindingMatcher.IsBoundTo</c> 的结论）。</param>
    /// <param name="monitorDevicePath">
    /// 该设备所映射显示器的<b>设备接口路径</b>（<c>\\?\DISPLAY#…</c>），<c>null</c> = 读不到。
    /// 与枚举来的 <c>TouchDeviceView.MonitorDevicePath</c> 同源，绑定请求按它带上身份。
    /// </param>
    /// <param name="localizer">
    /// 文案来源；<c>null</c> = 按宿主解析（有 <c>Application</c> 取字典，否则返回键名）。
    /// </param>
    public TouchDeviceItem(
        string devicePath,
        string productName,
        bool isPhysicalHid,
        string? mappedDisplay,
        bool boundToBuiltIn,
        string? monitorDevicePath,
        ILocalizer? localizer = null)
    {
        DevicePath = devicePath;
        ProductName = productName;
        IsPhysicalHid = isPhysicalHid;
        _mappedDisplay = mappedDisplay;
        _boundToBuiltIn = boundToBuiltIn;
        MonitorDevicePath = monitorDevicePath;
        _localizer = localizer;
    }

    /// <summary>设备接口路径（仅用于刷新时保持勾选身份）。</summary>
    public string DevicePath { get; }

    /// <summary>
    /// 该设备所映射显示器的设备接口路径（<c>null</c> = 读不到）。
    /// </summary>
    /// <remarks>
    /// <b>与 <see cref="DevicePath"/> 一样不进日志、不进证据</b>（含序列号）。
    /// 它存在的唯一理由：绑定请求要带的是"映射到哪块玻璃"的身份，而枚举来的
    /// <c>TouchDeviceView</c> 本来就带着它——手工构视图时不复制，请求里的身份就比枚举结果少一格，
    /// 与 <c>TouchBindingMatcher</c> 的口径对不上。
    /// </remarks>
    public string? MonitorDevicePath { get; private set; }

    /// <summary>产品名（数据，不翻译）。</summary>
    public string ProductName { get; }

    /// <summary>是否物理 HID。</summary>
    public bool IsPhysicalHid { get; }

    /// <summary>分类文案（虚拟/远程设备必须显式标注"默认不绑"）。</summary>
    public string KindText => Render(KindMessage);

    /// <summary>列表主行文案（产品名 + 分类）。</summary>
    public string DisplayLine =>
        Render(L10n.Of("S.Settings.Touch.Line", ("name", ProductName), ("kind", KindMessage)));

    /// <summary>当前映射到的显示器 GDI 名；<c>null</c> = 未映射（<b>原始事实</b>，不参与显示）。</summary>
    public string? MappedDisplay => _mappedDisplay;

    /// <summary>映射列的显示值（未映射时给"未映射"，由字典渲染）。</summary>
    public string MappedDisplayText => _mappedDisplay ?? Render(L10n.Of("S.Settings.Touch.Unmapped"));

    /// <summary>是否已绑到自带屏。</summary>
    public bool BoundToBuiltIn => _boundToBuiltIn;

    /// <summary>映射列文案（已绑自带屏时显式标出来，便于对照「一键绑定」的结果）。</summary>
    public string BindingText => Render(_boundToBuiltIn
        ? L10n.Of("S.Settings.Touch.Binding.Bound", ("display", DisplayArgument))
        : L10n.Of("S.Settings.Touch.Binding.Plain", ("display", DisplayArgument)));

    /// <summary>是否参与本次绑定（用户勾选；默认值由默认集合决定，即物理 HID 为真）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>语言已切换：重发本行三处文案的通知（列表不重建，漏一格就停在旧语言）。</summary>
    public void RaiseLanguageChanged()
    {
        OnPropertyChanged(nameof(KindText));
        OnPropertyChanged(nameof(DisplayLine));
        OnPropertyChanged(nameof(MappedDisplayText));
        OnPropertyChanged(nameof(BindingText));
    }

    /// <summary>用最新一次读回刷新映射状态（不改勾选）。</summary>
    /// <param name="mappedDisplay">当前映射到的显示器 GDI 名；<c>null</c> = 未映射。</param>
    /// <param name="boundToBuiltIn">是否已绑到自带屏。</param>
    /// <param name="monitorDevicePath">
    /// 最新一次读回里该设备所映射显示器的设备接口路径（<c>null</c> = 读不到）。
    /// 必须一起刷新：重新绑定后映射目标会变，留着旧 path 等于拿上一块屏的身份去比这一次的绑定。
    /// </param>
    public void UpdateMapping(string? mappedDisplay, bool boundToBuiltIn, string? monitorDevicePath)
    {
        MonitorDevicePath = monitorDevicePath;

        if (SetProperty(ref _mappedDisplay, mappedDisplay, nameof(MappedDisplay)))
        {
            OnPropertyChanged(nameof(MappedDisplayText));
            OnPropertyChanged(nameof(BindingText));
        }

        if (SetProperty(ref _boundToBuiltIn, boundToBuiltIn, nameof(BoundToBuiltIn)))
        {
            OnPropertyChanged(nameof(BindingText));
        }
    }

    /// <summary>分类对应的待渲染文案。</summary>
    private L10n KindMessage => L10n.Of(IsPhysicalHid
        ? "S.Settings.Touch.Kind.Physical"
        : "S.Settings.Touch.Kind.Virtual");

    /// <summary>
    /// 映射值的占位实参：有名字给名字，没名字给"未映射"这条**待渲染**文案。
    /// </summary>
    /// <remarks>
    /// 这里必须传 <see cref="L10n"/> 而不是先渲染成字符串：否则切到英文后整句变英文、
    /// 括号里的"未映射"仍是中文（M11-A1 留下的混排形状）。
    /// </remarks>
    private object DisplayArgument =>
        _mappedDisplay is { } name ? name : L10n.Of("S.Settings.Touch.Unmapped");

    private string Render(L10n message) => LocalizedText.Format(_localizer, message.Key, message.Args);
}

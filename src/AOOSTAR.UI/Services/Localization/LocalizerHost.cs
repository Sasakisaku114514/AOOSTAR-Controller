using System.ComponentModel;

namespace AOOSTAR.UI.Services.Localization;

/// <summary>
/// XAML 绑定的宿主：把 <see cref="ILocalizer.Get"/> 暴露成一个索引器，语言切换时通知 <c>Item[]</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要宿主这一层</b>：<see cref="LocalizedText"/> 返回的必须是 <see cref="System.Windows.Data.Binding"/>
/// 而不是 string——string 是一次性求值，切语言后界面上还是旧文案。WPF 的绑定只能挂到"有属性变更通知的对象"上，
/// 而 <see cref="ILocalizer"/> 是个接口、没有索引器也没有 <c>INotifyPropertyChanged</c>；
/// 宿主把这层适配做掉：索引器读到某个键，<see cref="OnLanguageChanged"/> 一发
/// <c>PropertyChanged("Item[]")</c>，WPF 会重算**所有**索引器绑定（`Item[]` 是 WPF 约定的"下标全失效"）。
/// </para>
/// <para>
/// <b>为什么单例</b>：绑定源必须是同一个实例，否则每次求值都建一份宿主、事件订阅散落各处，
/// 切语言时"通知谁"就没法收敛。进程内只有一门界面语言，这也符合产品语义。
/// </para>
/// <para>
/// <b>为什么默认实例是懒创建的</b>：XAML 解析期就会求值标记扩展，若宿主在静态构造里装载资源字典，
/// 设计器/单元测试一碰类型就要求 pack 资源齐备。懒创建把"装载"推迟到第一次真正需要文案时。
/// </para>
/// </remarks>
public sealed class LocalizerHost : INotifyPropertyChanged
{
    /// <summary>索引器绑定的通知名：WPF 约定 <c>Item[]</c> = "全部下标属性都可能变了"。</summary>
    public const string IndexerNotification = "Item[]";

    private static readonly Lazy<LocalizerHost> Shared = new(() => new LocalizerHost());

    private readonly object _sync = new();
    private ILocalizer? _localizer;

    private LocalizerHost()
    {
    }

    /// <summary>进程内唯一宿主。</summary>
    public static LocalizerHost Instance => Shared.Value;

    /// <summary>当前语言服务（首次访问时创建真实实现）。</summary>
    public static ILocalizer Current => Instance.Localizer;

    /// <summary>当前语言服务。</summary>
    public ILocalizer Localizer
    {
        get
        {
            lock (_sync)
            {
                return _localizer ??= Track(new ResourceDictionaryLocalizer());
            }
        }
    }


    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>xaml 绑定入口：<c>{Binding Item[S.Nav.Fan], Source=LocalizerHost.Instance}</c>。</summary>
    /// <param name="key">字典键。</param>
    /// <returns>当前语言的文案（缺失时按 当前语言 → 英文 → 键名 回落）。</returns>
    public string this[string key] => Localizer.Get(key);

    /// <summary>
    /// 按语言标记初始化（<c>App.OnStartup</c> 在建窗之前调用）。
    /// </summary>
    /// <param name="tag">语言标记；无法识别时回默认语言。</param>
    /// <remarks>
    /// <para>
    /// <b>诊断覆盖在这里也赢</b>：调用方传进来的是产品优先级链算出的结果，而
    /// <see cref="LocalizationLanguage.OverrideVariable"/> 是验收开关——真实启动会先按 env 建好
    /// 语言服务，若这里再按链上的值设一次，开关对真实 UI 就失效了。
    /// </para>
    /// <para>
    /// <b>覆盖的另一半在 <c>ResourceDictionaryLocalizer</c> 的构造里</b>（那是"进程自己装真字典"
    /// 的唯一时刻）。两处必须一致：少了构造那一半，用例把实现还原成真字典时语言会掉回默认值，
    /// en 套跑就会中途失效。
    /// </para>
    /// </remarks>
    public static void Initialize(string? tag) =>
        Current.SetLanguage(
            LocalizationLanguage.FromEnvironment()
                ?? LocalizationLanguage.Normalize(tag)
                ?? LocalizationLanguage.Default);

    /// <summary>确保宿主已建好并处于可用状态（不改变当前语言）。</summary>
    /// <remarks>
    /// 用例直接 <c>new MainWindow()</c> 时没有 <c>App.OnStartup</c>，XAML 里第一次求值标记扩展
    /// 也会走到这里；显式调用一次只是让"什么时候装载字典"变得可读。
    /// </remarks>
    public static void EnsureInitialized() => _ = Current;

    /// <summary>换一个语言服务实现（用例注入内存字典）。</summary>
    /// <param name="localizer">新的语言服务。</param>
    internal static void SetLocalizer(ILocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var host = Instance;
        lock (host._sync)
        {
            host.Detach();
            host._localizer = host.Track(localizer);
        }

        // 换了实现等于换了一整份文案：让已存在的绑定重算一次。
        host.PropertyChanged?.Invoke(host, new PropertyChangedEventArgs(IndexerNotification));
    }

    /// <summary>订阅语言变化（订阅时加锁，避免与替换实现并发）。</summary>
    private ILocalizer Track(ILocalizer localizer)
    {
        localizer.LanguageChanged += OnLanguageChanged;
        return localizer;
    }

    private void Detach()
    {
        if (_localizer is not null)
        {
            _localizer.LanguageChanged -= OnLanguageChanged;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(IndexerNotification));
}

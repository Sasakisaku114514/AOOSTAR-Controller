using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace AOOSTAR.UI.Services.Localization;

/// <summary>基于两份 <c>ResourceDictionary</c> 的语言服务（UI 2.0 §4.1，B0-3）。</summary>
/// <remarks>
/// <para>
/// <b>语言槽位</b>：本类持有一个空的 <see cref="ResourceDictionary"/>（<c>_slot</c>），把它 merge 进
/// <c>Application.Current.Resources.MergedDictionaries</c>，切换语言时只换槽位里的那一份。
/// 不用"把两份字典都 merge、靠顺序决定谁赢"的做法：那样英文永远压在中文下面，
/// 中文缺一个键会静默显示英文（看着像"漏翻"），而且切换时得把整棵字典树重排一遍。
/// </para>
/// <para>
/// <b>为什么不吞异常</b>：字典装载失败是"安装包缺文件"级别的错误，启动时当场炸掉比
/// 让用户看一个全是键名的界面更容易定位。取文案（<see cref="Get"/>）走的也是已装载好的字典，
/// 不会在运行期碰 IO。
/// </para>
/// <para>
/// <b>不修改线程的 <c>CurrentUICulture</c></b>：那会顺带改变 <c>ToString</c> 的默认格式、
/// 资源查找与排序，影响面远超"界面文案"。数字格式另走 <see cref="NumberFormat.F"/>（明确按
/// <c>CurrentCulture</c>，与用户区域设置一致，不跟界面语言走）。
/// </para>
/// </remarks>
public sealed class ResourceDictionaryLocalizer : ILocalizer
{
    /// <summary>字典资源的 pack 路径模板（程序集内资源，随 exe 走）。</summary>
    private const string DictionaryPathFormat = "/AOOSTARController.UI;component/Resources/Strings.{0}.xaml";

    /// <summary>进程内唯一的语言槽位。</summary>
    private static readonly ResourceDictionary Slot = new();

    private static readonly object SlotSync = new();

    /// <summary>槽位所在线程的调度器（只在挂进 App 级资源后才有值）。</summary>
    /// <remarks>
    /// <see cref="ResourceDictionary"/> 不是 <see cref="DispatcherObject"/>，没有 <c>Dispatcher</c> 属性；
    /// 而它确实只能在创建它的线程上使用（跨线程改 <c>MergedDictionaries</c> 会抛
    /// <c>InvalidOperationException</c>）。线程归属只能由"挂进 Application 的那一刻"记下来。
    /// </remarks>
    private static Dispatcher? _slotDispatcher;

    private readonly Dictionary<string, ResourceDictionary> _dictionaries;
    private readonly object _sync = new();

    private string _tag = LocalizationLanguage.Default;
    private CultureInfo _current = CultureInfo.GetCultureInfo(LocalizationLanguage.Default);

    /// <summary>构造：装载真实的两份字典，并把语言槽位挂进 App 级资源（没有 App 时留待首次切换再挂）。</summary>
    /// <remarks>
    /// <b>这里的初始语言会读 <see cref="LocalizationLanguage.OverrideVariable"/></b>：覆盖要落在
    /// "进程自己装真字典"这一刻，而不是落在宿主身上。原因是宿主的实现会被替换——用例注入内存字典
    /// 再还原成真字典（<c>new ResourceDictionaryLocalizer()</c>）时，如果覆盖挂在宿主的创建路径上，
    /// 还原出来的实例会回到默认中文，于是 en 套跑（<c>AOOSTAR_UI_LANG=en</c>）被中途洗掉，
    /// 每次跑出来的失败集合都不一样。
    /// </remarks>
    public ResourceDictionaryLocalizer()
        : this(CreateDictionaries(), attachSlot: true, initialTag: LocalizationLanguage.FromEnvironment())
    {
    }

    /// <summary>
    /// 构造：用调用方给的两份字典（用例注入，不碰 pack 资源，也不需要 <c>Application</c>）。
    /// </summary>
    /// <param name="dictionaries">规范语言标记 → 字典。</param>
    /// <param name="attachSlot">
    /// 是否把槽位挂进 App 级资源。<c>false</c> = 只在内存里换（纯逻辑用例）。
    /// </param>
    /// <param name="initialTag">
    /// 初始语言（<c>null</c> = 默认语言）。注入字典的用例传 <c>null</c>：它们要自己决定语言。
    /// </param>
    internal ResourceDictionaryLocalizer(
        IReadOnlyDictionary<string, ResourceDictionary> dictionaries,
        bool attachSlot,
        string? initialTag = null)
    {
        ArgumentNullException.ThrowIfNull(dictionaries);
        _dictionaries = new Dictionary<string, ResourceDictionary>(dictionaries, StringComparer.Ordinal);

        if (initialTag is not null && _dictionaries.ContainsKey(initialTag))
        {
            _tag = initialTag;
            _current = CultureInfo.GetCultureInfo(initialTag);
        }

        if (attachSlot)
        {
            AttachSlot();
        }

        SwapSlot();
    }

    /// <inheritdoc />
    public CultureInfo Current
    {
        get
        {
            lock (_sync)
            {
                return _current;
            }
        }
    }

    /// <summary>当前语言标记（<c>zh-Hans</c> / <c>en</c>）。</summary>
    public string CurrentTag
    {
        get
        {
            lock (_sync)
            {
                return _tag;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? LanguageChanged;

    /// <inheritdoc />
    public string Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            // 唯一允许返回空白的入口：调用方自己给了空键，那是编程错误，没有可回落的东西。
            return key ?? string.Empty;
        }

        lock (_sync)
        {
            if (TryLookup(_tag, key, out var value))
            {
                return value;
            }

            if (TryLookup(LocalizationLanguage.English, key, out var english))
            {
                return english;
            }
        }

        // 三级回落的最后一档：键名上屏。它比空白有用——空白没有任何信息量，键名直接指出缺哪条。
        return key;
    }

    /// <inheritdoc />
    public void SetLanguage(string tag)
    {
        var canonical = LocalizationLanguage.Normalize(tag)
            ?? throw new ArgumentException( // i18n:ignore 编程错误消息，只进开发者控制台
                "不支持的语言标记：" + tag + "（支持：" // i18n:ignore 同上
                + string.Join(", ", LocalizationLanguage.Supported) + "）", // i18n:ignore 同上
                nameof(tag));

        bool changed;
        lock (_sync)
        {
            changed = !string.Equals(_tag, canonical, StringComparison.Ordinal);
            _tag = canonical;
            _current = CultureInfo.GetCultureInfo(canonical);
        }

        // 槽位替换要在 UI 线程上做（ResourceDictionary 是 DispatcherObject）。
        // 非 UI 线程调用（用例里的纯逻辑路径）就把这一步投递过去：Get 读的是内存字典，
        // 文案已经切好了，槽位只是给 `TryFindResource` / `DynamicResource` 用的第二条通道。
        var dispatcher = _slotDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            SwapSlot();
        }
        else
        {
            dispatcher.BeginInvoke(new Action(SwapSlot));
        }

        if (changed)
        {
            LanguageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal static void ValidateResources()
    {
        var dictionaries = CreateDictionaries();
        var expected = dictionaries[LocalizationLanguage.Default].Keys.Cast<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var (tag, dictionary) in dictionaries)
        {
            if (expected.Count == 0 || !expected.SetEquals(dictionary.Keys.Cast<string>()))
                throw new InvalidOperationException($"Inconsistent resource keys in {tag}.");

            // WPF defers loading individual values until they are requested.
            foreach (var key in expected)
                if (dictionary[key] is not string { Length: > 0 })
                    throw new InvalidOperationException($"Missing string {tag}/{key}.");
        }
    }

    private static IReadOnlyDictionary<string, ResourceDictionary> CreateDictionaries()
    {
        var dictionaries = new Dictionary<string, ResourceDictionary>(StringComparer.Ordinal);
        foreach (var tag in LocalizationLanguage.Supported)
        {
            dictionaries[tag] = new ResourceDictionary
            {
                Source = new Uri(
                    string.Format(CultureInfo.InvariantCulture, DictionaryPathFormat, tag),
                    UriKind.Relative),
            };
        }

        return dictionaries;
    }

    private bool TryLookup(string tag, string key, out string value)
    {
        value = string.Empty;
        if (!_dictionaries.TryGetValue(tag, out var dictionary))
        {
            return false;
        }

        // 索引器查不到键时返回 null（不抛）：这正是"缺失键回落"要观察的状态。
        if (dictionary[key] is not string text || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        value = text;
        return true;
    }

    private void SwapSlot()
    {
        ResourceDictionary current;
        lock (_sync)
        {
            current = _dictionaries[_tag];
        }

        lock (SlotSync)
        {
            Slot.MergedDictionaries.Clear();
            Slot.MergedDictionaries.Add(current);
        }
    }

    /// <summary>把语言槽位挂进 App 级资源（只挂一次）。</summary>
    private static void AttachSlot()
    {
        // 显式限定 System.Windows：本工程引用了 AOOSTAR.Application，裸写 Application 会命中命名空间（CS0234）。
        var application = System.Windows.Application.Current;
        if (application is null)
        {
            // 无 Application（纯逻辑用例）：没有地方可挂，Get 仍然能用。
            return;
        }

        if (!application.Dispatcher.CheckAccess())
        {
            return;
        }

        if (!application.Resources.MergedDictionaries.Contains(Slot))
        {
            application.Resources.MergedDictionaries.Add(Slot);
        }

        _slotDispatcher = application.Dispatcher;
    }
}

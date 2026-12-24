using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Threading;

namespace AOOSTAR.UI.Services.Localization;

/// <summary>
/// XAML 里的文案引用：<c>Text="{ui:LocalizedText S.Nav.Fan}"</c>（UI 2.0 §4.1，B0-3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么产出的是 <see cref="Binding"/> 而不是 string</b>：<c>MarkupExtension.ProvideValue</c> 返回的
/// string 在解析期就被写死进属性，切语言后不会重算——那是"看起来接了 i18n、实际只有第一次对"的假实现。
/// 绑定到 <see cref="LocalizerHost"/> 的索引器之后，语言切换发一次 <c>PropertyChanged("Item[]")</c>
/// 就能让所有引用同一宿主的位置一起更新。
/// </para>
/// <para>
/// <b>为什么要在 <c>ProvideValue</c> 里自己 <c>SetBinding</c></b>：WPF 的 XAML 解析器**不接受**
/// <c>ProvideValue</c> 直接返回一个 <see cref="Binding"/>——它会把这个对象当成属性值去 <c>SetValue</c>，
/// 于是 <c>Text</c>（string）上得到 <c>"Binding 不是属性的有效值"</c>。稳定做法是取
/// <see cref="IProvideValueTarget"/>，对目标依赖属性调 <see cref="BindingOperations.SetBinding"/>，
/// 并返回 <see cref="DependencyProperty.UnsetValue"/> 让解析器不要把 Binding 当值写进去。
/// 挂绑定这一步还要**推到解析操作之后**（见 <see cref="ProvideValue"/> 里的注释）：
/// 解析器收到 UnsetValue 后仍会写一次属性，而写 UnsetValue 等于 ClearValue，会把绑定清掉。
/// </para>
/// <para>
/// <b>为什么不用 <c>DynamicResource</c></b>：资源查找只认当前槽位里的字典，键缺失时静默回落到继承值
/// （界面上是空白或旧值），而 <see cref="ILocalizer.Get"/> 有"当前语言 → 英文 → 键名"的回落链。
/// 另外视图模型也要用文案（<see cref="Format"/>），两条通道都得有。
/// </para>
/// </remarks>
/// <summary>
/// "待渲染的文案"：键 + 参数（M11-B1）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要这个类型而不是直接传字符串</b>：push 字段要存"文案"而不是"渲染结果"，
/// 否则切语言后旧语言会一直留在界面上。而当一段文案要嵌进另一段（<c>"接管失败：{reason}"</c>）时，
/// 参数也必须是"待渲染的"，不能是渲染好的字符串——那正是 A1 之后 en 下中英混排的根因。
/// </para>
/// <para>
/// <b>为什么是 <c>readonly record struct</c></b>：它的用途只是"装两个值传下去"，不该分配堆对象
/// （push 字段每秒都在重算）；`record struct` 同时白送可读的 <c>ToString</c> 便于排障。
/// 参数数组按引用比较——本类型不用于相等性判断。
/// </para>
/// </remarks>
/// <param name="Key">字典键。</param>
/// <param name="Args">命名占位参数（值可以是另一个 <see cref="L10n"/>）。</param>
public readonly record struct L10n(string Key, (string Name, object? Value)[] Args)
{
    /// <summary>构造一段待渲染文案。</summary>
    /// <param name="key">字典键。</param>
    /// <param name="args">命名占位参数。</param>
    public static L10n Of(string key, params (string Name, object? Value)[] args) => new(key, args);
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class LocalizedText : MarkupExtension
{
    /// <summary>构造（XAML 用）。</summary>
    public LocalizedText()
    {
    }

    /// <summary>构造（位置参数写法 <c>{ui:LocalizedText S.Nav.Fan}</c>）。</summary>
    /// <param name="key">字典键。</param>
    public LocalizedText(string key)
    {
        Key = key;
    }

    /// <summary>字典键（<c>S.</c> 前缀）。</summary>
    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    /// <inheritdoc />
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (string.IsNullOrWhiteSpace(Key))
        {
            // 空键是写错了 XAML：给空串比抛异常好——抛在这里会把设计器整体打红，看不出是哪一处。
            return string.Empty;
        }

        var target = serviceProvider?.GetService(typeof(IProvideValueTarget)) as IProvideValueTarget;
        if (target?.TargetObject is DependencyObject host && target.TargetProperty is DependencyProperty property)
        {
            var binding = CreateBinding(Key);

            // 必须**推迟**到当前解析操作之后再挂：返回 UnsetValue 只是让 XAML 解析器"别把 Binding
            // 当属性值塞进去"，但它仍会对该属性写一次 UnsetValue——那等价于 ClearValue，
            // 会把刚挂上的绑定一起清掉（实测：SetValue(dp, UnsetValue) 之后 Text 变空、绑定消失）。
            // 推到 DataBind 优先级，解析器那一轮已经跑完，绑定才留得住。
            // 这里不判 CheckAccess 再走跨线程 SetBinding：那个分支只会在非 UI 线程被解析时
            // 命中，而跨线程 SetBinding 必抛 InvalidOperationException——是"看起来能用的死代码"。
            host.Dispatcher.BeginInvoke(
                DispatcherPriority.DataBind,
                new Action(() => BindingOperations.SetBinding(host, property, binding)));

            return DependencyProperty.UnsetValue;
        }

        if (target?.TargetObject is not DependencyObject && target?.TargetProperty is DependencyProperty)
        {
            // **模板/样式内部**：WPF 给的 TargetObject 是 `System.Windows.SharedDp`（不是元素）、
            // 或 TargetProperty 是 PropertyInfo（Setter.Value）。这时如果直接返回字符串，
            // 模板实例化时**不会**再算一次 —— 结果不是空白、也不抛，而是永久冻结在"解析那一刻"
            // 的语言（实测：切 en 后模板里的文字仍是中文）。返回 this 让 XAML 在实例化时
            // 带真实元素再进一次 ProvideValue，绑定才挂得上。
            return this;
        }

        // 其余情况（设计器预览、非 DP 的 CLR 属性）：只能给一次性的字符串。
        // 这条路径不参与产品运行期，但比抛异常好——XAML 预览至少能看见文字。
        return LocalizerHost.Current.Get(Key);
    }

    /// <summary>
    /// 产出"绑定到宿主索引器"的绑定（语言切换时由 <c>PropertyChanged("Item[]")</c> 触发重算）。
    /// </summary>
    /// <param name="key">字典键。</param>
    /// <returns>单向下标绑定。</returns>
    internal static Binding CreateBinding(string key) => new("[" + key + "]")
    {
        Source = LocalizerHost.Instance,
        Mode = BindingMode.OneWay,
    };

    /// <summary>
    /// 视图模型用的命名占位替换：<c>Format("S.Fan.Map.WithRpm", ("current", "40 %"), ("measured", "1980 RPM"))</c>。
    /// </summary>
    /// <param name="key">字典键；缺失时按回落链取，最终可能是键名本身。</param>
    /// <param name="arguments">占位名与取值（词典里写 <c>"已用 {used} / 共 {total}"</c>）。</param>
    /// <returns>替换后的文案。</returns>
    /// <remarks>
    /// <para>
    /// <b>缺占位不抛</b>：文案与调用点由不同批次迁移，一条文案早改晚改都可能与调用点短暂对不上。
    /// 抛异常会让整页在启动时崩掉；保留 <c>{name}</c> 原样则一眼能看出"这个占位没被替换"。
    /// </para>
    /// <para>
    /// <b>为什么是命名占位而不是 <c>string.Format</c> 的 <c>{0}</c></b>：复合句翻译时语序会变
    /// （中文"已用 3 / 共 10"、英文"3 of 10 used"），位置号让译者只能靠数数对齐；
    /// 命名占位在字典里自带说明，漏翻译时也不会错位。
    /// </para>
    /// </remarks>
    public static string Format(string key, params (string Name, object? Value)[] arguments) =>
        // 没有 WPF 宿主（纯逻辑用例 / 控制台探针）时回落到键名：装载 pack 资源字典会在这里抛
        // NotSupportedException（"The URI prefix is not recognized"），而"取一句文案"不该成为
        // 环境依赖。键名上屏与 OverviewViewModel.Localize 的缺省同一口径。
        System.Windows.Application.Current is null
            ? key
            : Format(LocalizerHost.Current, key, arguments);

    /// <summary>
    /// 同上，但文案来源由调用方指定（视图模型持有注入的 <see cref="ILocalizer"/> 时用这一个）。
    /// </summary>
    /// <param name="localizer">
    /// 文案来源（用例注入内存字典，不碰 pack 资源）。
    /// <b><c>null</c> = 走宿主</b>（等同于 <see cref="Format(string, (string, object?)[])"/>：
    /// 有 <c>Application</c> 时取字典、没有时返回键名）。
    /// </param>
    /// <param name="key">字典键。</param>
    /// <param name="arguments">占位名与取值。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么要这个重载而不是让调用方自己 <c>string.Replace</c></b>：占位替换是"命名 → 当前区域格式"
    /// 的完整规则（<see cref="IFormattable"/> 按 <see cref="CultureInfo.CurrentCulture"/> 格式化，
    /// <c>null</c> 折成空串）。复制一份到视图模型里，两处对"数字怎么显示"迟早会分叉。
    /// </para>
    /// <para>
    /// <b>为什么 <c>null</c> 不等于"抛异常"</b>：错误码/原因映射表（M11-A1）是静态函数，
    /// 大部分调用点还没有 localizer 可传。让 <c>null</c> 明确表示"按宿主解析"，映射表就不必各写一遍
    /// 三元兜底；而"按宿主解析"本身有 <c>Application</c> 判空（无宿主时给键名，不会去装 pack 字典）。
    /// </para>
    /// </remarks>
    public static string Format(ILocalizer? localizer, string key, params (string Name, object? Value)[] arguments)
    {
        if (localizer is null)
        {
            return Format(key, arguments);
        }

        var text = localizer.Get(key);
        if (arguments is null || arguments.Length == 0)
        {
            return text;
        }

        // 单遍替换：模板里每个 {name} 只看一遍，替换进去的参数值**不再**参与占位扫描。
        // 旧实现是逐参数 Replace：先替换进去的参数文本若恰好含 "{<后续占位名>}" 字面量
        // （异常消息、JSON 回显很常见），会被后续轮次二次替换——M11-A2 审核 Y4。
        var builder = new System.Text.StringBuilder(text.Length);
        var scanStart = 0;
        while (true)
        {
            var open = text.IndexOf('{', scanStart);
            if (open < 0)
            {
                builder.Append(text, scanStart, text.Length - scanStart);
                break;
            }

            var close = text.IndexOf('}', open + 1);
            if (close < 0)
            {
                // 只有开括号没有闭括号：整段按字面量收尾（模板写错了也不抛——缺占位不抛的同口径）。
                builder.Append(text, scanStart, text.Length - scanStart);
                break;
            }

            builder.Append(text, scanStart, open - scanStart);
            builder.Append(Resolve(text[(open + 1)..close], arguments, localizer));
            scanStart = close + 1;
        }

        return builder.ToString();
    }

    /// <summary>求一个占位的值；名字为空或不在参数里 → 保留原样（缺占位不抛的口径）。</summary>
    private static string Resolve(string name, (string Name, object? Value)[] arguments, ILocalizer localizer)
    {
        foreach (var (argName, value) in arguments)
        {
            if (!string.Equals(argName, name, StringComparison.Ordinal))
            {
                continue;
            }

            return value switch
            {
                null => string.Empty,

                // 参数本身也是文案（例如"接管失败：{reason}"里的 reason）：递归按当前语言渲染。
                // 不做这一步，切到英文后模板变英文、参数仍是中文——M11-A1 留下的混排就是这个形状。
                // 只递归一层：再深就该改用 (code, args) 的树模型（计划 §3 D12），不在这里堆。
                L10n nested => Format(localizer, nested.Key, nested.Args),

                IFormattable formattable => formattable.ToString(null, CultureInfo.CurrentCulture),
                _ => value.ToString() ?? string.Empty,
            };
        }

        // 没有这个参数：把 {name} 原样留下，一眼能看出"这个占位没被替换"。
        return "{" + name + "}";
    }
}

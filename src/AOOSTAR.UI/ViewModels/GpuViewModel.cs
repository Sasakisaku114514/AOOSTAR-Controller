using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Views.Controls;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>GPU 页里一块适配器的展示行。</summary>
/// <param name="Key">
/// 选中用的稳定身份（<b>不上屏</b>）：服务端给的归因键（<c>gpu.{key}.*</c> 的 <c>{key}</c>），
/// 没有 key 时退化成 <c>#序号</c>。
/// </param>
/// <param name="Name">适配器型号（原样显示，不清洗）。</param>
/// <param name="IsIntegrated">是否核显（显示「核显」标签，且不渲染温度/功率行）。</param>
/// <param name="ShowLoad">是否有占用读数（无读数整行不渲染）。</param>
/// <param name="LoadText">占用文本。</param>
/// <param name="ShowMemory">是否有显存读数（已用或总量任一即可）。</param>
/// <param name="MemoryText">显存文本（已用 / 总量）。</param>
/// <param name="ShowTemperature">是否有温度读数（核显恒 false）。</param>
/// <param name="TemperatureText">温度文本。</param>
/// <param name="ShowPower">是否有功率读数（核显恒 false）。</param>
/// <param name="PowerText">功率文本。</param>
/// <param name="LoadPercent">占用原始值（0–100；无读数为 <c>null</c>）。总览的进度条与阈值要用数值，不解析文本。</param>
/// <param name="TemperatureCelsius">温度原始值（无读数为 <c>null</c>）。核显恒 <c>null</c>（与 <paramref name="TemperatureText"/> 同源）。</param>
public sealed record GpuAdapterItemView(
    string Key,
    string Name,
    bool IsVirtual,
    bool IsIntegrated,
    bool ShowLoad,
    string LoadText,
    bool ShowMemory,
    string MemoryText,
    string MemoryUsedText,
    bool ShowTemperature,
    string TemperatureText,
    bool ShowPower,
    string PowerText,
    double? LoadPercent = null,
    double? TemperatureCelsius = null,
    // 2026-12-02：PCIe 链路（GPU-Z 口径）。空串 = 该卡没有 PCIe 属性（虚拟显示器/桥接盘）。
    string PcieLinkText = "",
    // 2026-12-03：显存频率（MHz）。空串 = 无读数（核显不显示，避免"核显显存频率"误导）。
    string MemoryClockText = "",
    // 2026-12-03：核心频率（MHz）。空串 = 无来源（仅 N 卡 NVML 提供）。
    string CoreClockText = "")
{
    /// <summary>温度严重度（&gt;75 Warn、&gt;85 Danger；无读数为 Normal）。</summary>
    /// <remarks>
    /// 2026-12-01 真机：GPU 页温度是黑字，原因是模板绑了这条属性而记录上根本没有它，
    /// 绑定失败后前景回落到继承值（黑）。这里把口径补上，与总览同一套阈值。
    /// </remarks>
    public StatusSeverity TemperatureSeverity => OverviewViewModel.SeverityForTemperature(TemperatureCelsius);

    /// <summary>占用严重度（&gt;80 Warn、&gt;95 Danger；无读数为 Normal）。</summary>
    public StatusSeverity Severity => OverviewViewModel.SeverityForLoad(LoadPercent);

    // record 默认 ToString 会把整条记录（含未渲染的占位文本）喂给 UI Automation，
    // 于是读屏/自动化会看到 "--"，而界面上根本没有那个字。给人看的只有型号。
    /// <summary>是否有 PCIe 链路文本（详情卡的「接口」行用它决定显隐）。</summary>
    public bool HasPcieLink => PcieLinkText.Length > 0;

    /// <summary>是否有显存频率文本（详情卡的「显存频率」行用它决定显隐）。</summary>
    public bool HasMemoryClock => MemoryClockText.Length > 0;

    /// <summary>是否有核心频率文本（详情卡的「核心频率」行用它决定显隐）。</summary>
    public bool HasCoreClock => CoreClockText.Length > 0;

    public override string ToString() => Name;
}

/// <summary>
/// GPU 页：逐卡展示型号 + 占用 + 显存 + （有读数的）温度/功率。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不再有"主适配器/外接/独显"标签</b>（V0.07 用户裁决）：这些词是推测——
/// 非主显未必是外接（MUX 直连时核显非主），主显也未必是独显。只有白名单命中的核显有
/// 明确硬件事实可言，所以只有「核显」一个标签，其余卡只显示型号。
/// </para>
/// <para>
/// <b>为什么温度/功率"无值就不渲染整行"而不是画占位符</b>：本机的两张 AMD 卡经 LHM 都不产出
/// Temperature/Power（真机证据：ADL2 与 D3DKMT 两条通道都不可用）。画「本机型不支持」会把
/// 一款可换卡的机器说死；画 0 W 是假读数。留白是唯一不说谎的形态。
/// </para>
/// <para>
/// <b>读数归因</b>：每张卡的占用/显存/温度/功率都取自 <c>gpu.{key}.*</c>，<c>{key}</c>
/// 就是 <see cref="GpuAdapterView.Id"/>。旧服务端没有 key 时只对主适配器回退旧 id
/// （<c>gpu.load.d3d</c> / <c>gpu.memory.used</c>），否则宁可留白也不串卡。
/// </para>
/// <para>
/// <b>增删卡不残留状态</b>：<see cref="Adapters"/> 是<b>整表替换</b>（每帧重建，没有"就地改某一项"
/// 的路径），所以拔掉的卡不会留下半张卡的行；<see cref="HasAdapters"/> 与 <see cref="PendingHint"/>
/// 也随同一次重建一起通知。<see cref="SelectedAdapterKey"/> 是唯一跨帧存活的状态，
/// 它的失效清理挂在 <see cref="RebuildAdapters"/>（见那里的三条退出条件）。
/// </para>
/// <para>
/// <b>单卡直展 / 多卡下钻（B4-2，D3 用户裁决）</b>：只有一张卡时不该逼用户点开一层详情
/// （U-27：底部空 540 的根因就是"单卡也走列表"）；两张及以上才给列表 + 点开详情 + 返回。
/// 详情卡与单卡卡是<b>同一份模板</b>——两种形态的信息完全一样，分成两份迟早只改一边。
/// </para>
/// <para>
/// <b>拔卡的时序</b>（别把"不残留"读成"立刻消失"）：服务端要<b>连续 3 帧</b>缺席才把适配器从列表里
/// 移除（SDS §3.3，防一帧抖动把卡删掉）。重扫后立刻取的那一帧只让缺席计数 +1，因此"拔卡 → 点刷新"
/// 之后最长还会留约 2 s。本类保证的是"列表一旦更新就是整表替换、不留半张卡"，
/// 不是"点一下即消失"。
/// </para>
/// <para>
/// <b>主动刷新</b>（<see cref="RefreshAdaptersCommand"/>）：热插的卡在服务端 LHM 硬件树里根本不存在
/// （树只在启动时枚举一次），重启服务才认到。命令让用户能主动重开一次枚举，并在成功后立刻重取一帧。
/// </para>
/// </remarks>
public sealed class GpuViewModel : SensorPageViewModel
{
    /// <summary>
    /// "还没拿到过列表"时的占位提示（<b>不是</b>"本机没有卡"）。
    /// </summary>
    /// <remarks>
    /// 空态有两种，判据是 <see cref="_adaptersResolved"/>：
    /// ① 从未拿到过一份列表 → 本条（读取中…）；
    /// ② 拿到过、但列表是空的 → <c>S.Gpu.None</c>（未检测到显卡）。
    /// 旧注释写的"旧服务端没有 <c>gpuAdapters</c> 是常态"已不成立：版本握手会挡掉混版，
    /// 服务端一定会发这个字段（空数组表示"这台机器没有卡"）。
    /// </remarks>
    public static string PendingText => LocalizedText.Format("S.Common.Pending");

    /// <summary>新 id 的指标后缀（剥 key 用）。旧的 <c>gpu.load.d3d</c> 不在其中。</summary>
    private static readonly string[] MetricSuffixes =
    [
        ".memory.total",
        ".memory.used",
        ".temperature",
        ".power",
        ".load",
        ".clock.memory",
        ".clock.core",
    ];

    private IReadOnlyList<GpuAdapterItemView> _adapters = [];

    /// <summary>可选的重扫能力（数据源实现了 <see cref="IGpuRescanSource"/> 才有）。</summary>
    private readonly IGpuRescanSource? _rescan;

    /// <summary>注入的文案来源；<c>null</c> = 有 WPF 宿主时取字典，没有时回落到键名。</summary>
    private readonly ILocalizer? _localizer;

    /// <summary>是否已经拿到过一份"有明确结论的适配器列表"（空列表也算）。</summary>
    /// <remarks>
    /// 用来区分两种"列表为空"：<b>还没读到过</b>（读取中…）与<b>读到了、但没有卡</b>
    /// （未检测到显卡）。把后者也说成"读取中…"，用户会一直等一个永不会变的结果。
    /// </remarks>
    private bool _adaptersResolved;

    private bool _isRefreshing;
    private string _refreshHint = string.Empty;

    /// <summary>多卡下钻的选中键（<c>null</c> = 停在列表态）。单卡/无卡时恒为 <c>null</c>。</summary>
    /// <remarks>
    /// 存的是 <see cref="GpuAdapterItemView.Key"/> 而不是对象引用：列表每帧整表替换，
    /// 引用比较会让"选中的卡还在"在下一秒变成"选中项悬空"。
    /// </remarks>
    private string? _selectedAdapterKey;

    /// <summary>构造。</summary>
    /// <param name="source">传感器快照数据源（<c>sense.read</c>）。</param>
    /// <param name="localizer">
    /// 文案来源；<c>null</c> = 有 WPF 宿主时用 <see cref="LocalizerHost.Current"/>，没有（纯逻辑用例）时回落到键名。
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>重扫能力用 <c>as</c> 探测而不是加构造参数</b>：<c>MainWindow</c> 只传一个数据源，
    /// 而那处装配属于另一批改动；把"能不能重扫"做成可选接口（同 <c>ICurveManualBypass</c> 的先例），
    /// 生产实现（<see cref="AgentSensorSnapshotSource"/>）自动具备，测试替身不必跟着改。
    /// </para>
    /// <para>
    /// <b>为什么 <c>null</c> 时不直接 <see cref="LocalizerHost.Current"/></b>：那会在<b>没有任何
    /// <c>Application</c></b> 的纯逻辑用例里装载 pack 资源字典（实测抛
    /// <c>NotSupportedException: The URI prefix is not recognized</c>）。判据用
    /// <c>Application.Current</c>，与 <c>FanControlViewModel.MapText</c> 同一口径。
    /// </para>
    /// </remarks>
    public GpuViewModel(ISensorSnapshotSource source, ILocalizer? localizer = null)
        : base(source)
    {
        _rescan = source as IGpuRescanSource;
        _localizer = localizer;

        // 第三个参数是<b>必须</b>传的：<see cref="DelegateCommand.Execute"/> 是 <c>async void</c>，
        // 而 <c>AgentIpcClient.SendAsync</c> 在客户端已释放时会抛 <see cref="ObjectDisposedException"/>
        // （关窗、页面已销毁时点击）。没有 onError，那个异常就是进程级未处理异常（点一下崩界面）；
        // 有了它，最坏结果只是这一行提示。
        RefreshAdaptersCommand = new DelegateCommand(
            RefreshAdaptersAsync,
            () => !IsRefreshing,
            _ => RefreshHint = Text("S.Gpu.Refresh.Fault"));

        SelectAdapterCommand = new ParameterDelegateCommand(
            SelectAdapter,
            _ => HasAdapters);

        ClearSelectionCommand = new DelegateCommand(() =>
        {
            ClearSelection();
            return Task.CompletedTask;
        });
    }

    /// <summary>适配器列表（逐帧重建）。</summary>
    public IReadOnlyList<GpuAdapterItemView> Adapters => _adapters;

    /// <summary>是否已有适配器（false 时页面显示 <see cref="PendingHint"/>）。</summary>
    /// <summary>是否有适配器。</summary>
    public bool HasAdapters => _adapters.Count > 0;

    /// <summary>唯一一张卡（单卡直展用；多卡或没有卡时是 <c>null</c>）。</summary>
    public GpuAdapterItemView? SingleAdapter => _adapters.Count == 1 ? _adapters[0] : null;

    /// <summary>是否单卡。</summary>
    public bool IsSingleAdapter => _adapters.Count == 1;

    /// <summary>单卡摘要态（单卡且未点开详情）。</summary>
    /// <remarks>
    /// 2026-11-30 用户裁决「GPU 默认折叠详情」：单卡也不再直展整张详情卡，
    /// 先给一行摘要（型号 + 显存 + 占用 + 温度 + 「详情」），点开才铺详情——
    /// 与存储页"先列盘、点详情才看 SMART"同一套交互，两页不用各记一套。
    /// </remarks>
    public bool IsSingleAdapterSummary => IsSingleAdapter && !HasSelection;

    /// <summary>是否多卡（页面走"列表 → 点开 → 返回"）。</summary>
    public bool HasMultipleAdapters => _adapters.Count > 1;

    /// <summary>当前选中的那张卡；没有选中（或选中键已失效）时 <c>null</c>。</summary>
    public GpuAdapterItemView? SelectedAdapter
    {
        get
        {
            if (_selectedAdapterKey is not { Length: > 0 } key)
            {
                return null;
            }

            foreach (var adapter in _adapters)
            {
                if (string.Equals(adapter.Key, key, StringComparison.Ordinal))
                {
                    return adapter;
                }
            }

            return null;
        }
    }

    /// <summary>选中键（<c>null</c> = 列表态）。</summary>
    public string? SelectedAdapterKey => SelectedAdapter is null ? null : _selectedAdapterKey;

    /// <summary>是否处于详情态（多卡下钻）。</summary>
    public bool HasSelection => SelectedAdapter is not null;

    /// <summary>是否显示多卡列表（多卡<b>且</b>没有点开某一张时才有列表）。</summary>
    public bool IsAdapterListVisible => HasMultipleAdapters && !HasSelection;

    /// <summary>列表区渲染的卡：详情态为空；否则单卡给一张、多卡给全部。</summary>
    /// <remarks>
    /// 单卡摘要与多卡列表共用同一个 <c>ItemsControl</c>——若改用 <c>ContentControl</c>，
    /// Content 为 null 时模板照样实例化，会多渲染一份带空参数的「详情」按钮（2026-11-30 实测 3 个）。
    /// </remarks>
    public IReadOnlyList<GpuAdapterItemView> ListedAdapters => HasSelection ? [] : _adapters;

    /// <summary>点开某一张卡（<c>CommandParameter</c> 是该卡的 <see cref="GpuAdapterItemView.Key"/>）。</summary>
    public ParameterDelegateCommand SelectAdapterCommand { get; }

    /// <summary>从详情返回列表。</summary>
    public DelegateCommand ClearSelectionCommand { get; }

    /// <summary>空列表提示（XAML 绑它，避免文案在两处各写一遍）。</summary>
    /// <remarks>
    /// 两种空态的区分见 <see cref="_adaptersResolved"/>：没读到过说"读取中…"，
    /// 读到了但没有卡说"未检测到显卡"。后者在"拔掉最后一张卡"之后是<b>正常结论</b>，
    /// 说成"读取中…"会让用户一直等。
    /// </remarks>
    public string PendingHint => _adaptersResolved
        ? Text("S.Gpu.None")
        : PendingText;

    /// <summary>重扫命令（执行中禁用，避免连点把两次重开叠在一起）。</summary>
    public DelegateCommand RefreshAdaptersCommand { get; }

    /// <summary>是否正在重新枚举（按钮据此禁用）。</summary>
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
            {
                RefreshAdaptersCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>刷新结果提示（空串 = 不显示）。</summary>
    public string RefreshHint
    {
        get => _refreshHint;
        private set
        {
            if (SetProperty(ref _refreshHint, value))
            {
                OnPropertyChanged(nameof(HasRefreshHint));
            }
        }
    }

    /// <summary>是否有刷新提示（XAML 据此收起整行，空串不占位）。</summary>
    public bool HasRefreshHint => _refreshHint.Length > 0;

    /// <inheritdoc />
    protected override void ShowSnapshot(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        RebuildAdapters(snapshot);
    }

    private void RebuildAdapters(SensorSnapshot snapshot)
    {
        _adapters = BuildAdapterViews(snapshot);

        // 一份"有明确结论的列表"到了（哪怕是空列表）：此后空态不再说"读取中…"。
        _adaptersResolved = true;

        // 下钻状态机的三条退出条件（P2-3）：
        // ① 一张卡都没有（拔了最后一张 / 读取中）→ 详情态没有对象可指；
        // ② 选中的键已经不在列表里（卡被拔掉）→ 悬空选中必须清，否则返回列表会回到一张不存在的卡。
        // 只在这里清 0 张：单卡也从摘要行点进详情（2026-11-30 用户裁决），
        // 原来 count<=1 会在下一帧把选中键清掉，表现就是"点开详情自动回缩"。
        if (_adapters.Count == 0)
        {
            _selectedAdapterKey = null;
        }
        else if (_selectedAdapterKey is { Length: > 0 } key)
        {
            var alive = false;
            foreach (var adapter in _adapters)
            {
                if (string.Equals(adapter.Key, key, StringComparison.Ordinal))
                {
                    alive = true;
                    break;
                }
            }

            if (!alive)
            {
                _selectedAdapterKey = null;
            }
        }

        OnPropertyChanged(nameof(Adapters));
        OnPropertyChanged(nameof(HasAdapters));
        OnPropertyChanged(nameof(PendingHint));
        OnPropertyChanged(nameof(SingleAdapter));
        OnPropertyChanged(nameof(IsSingleAdapter));
        OnPropertyChanged(nameof(HasMultipleAdapters));
        RaiseSelectionChanged();
    }

    /// <summary>点开一张卡；参数是过期/不存在的键时什么都不做（不猜最近似的一张）。</summary>
    private void SelectAdapter(object? parameter)
    {
        if (!HasAdapters || parameter is not string key || key.Length == 0)
        {
            return;
        }

        foreach (var adapter in _adapters)
        {
            if (string.Equals(adapter.Key, key, StringComparison.Ordinal))
            {
                _selectedAdapterKey = key;
                RaiseSelectionChanged();
                return;
            }
        }
    }

    private void ClearSelection()
    {
        if (_selectedAdapterKey is null)
        {
            return;
        }

        _selectedAdapterKey = null;
        RaiseSelectionChanged();
    }

    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedAdapter));
        OnPropertyChanged(nameof(SelectedAdapterKey));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsAdapterListVisible));
        OnPropertyChanged(nameof(IsSingleAdapterSummary));
        OnPropertyChanged(nameof(ListedAdapters));
    }

    /// <summary>
    /// 主动刷新：请服务端重开驱动枚举，然后<b>立刻</b>重取一帧。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么要重取一帧</b>：服务端重扫后事实汇集已经更新，但本页的 <see cref="Adapters"/> 只会在
    /// 下一次 <c>sense.read</c> 后重建。只发命令不重取，用户会看到"提示说 3 张、列表还是 2 张"，
    /// 而那个差值几乎必然被当成"刷新没生效"。
    /// </para>
    /// <para>
    /// <b>为什么异常不在这里兜</b>：数据源契约是"失败用三态结论表达、不抛业务异常"，
    /// 真抛了属于实现缺陷（唯一已知的一条是客户端已释放时 <c>SendAsync</c> 抛
    /// <c>ObjectDisposedException</c>）。这里不写"宽 catch 就报失败"的分支——那会让真实缺陷变得不可见；
    /// 兜底放在 <see cref="DelegateCommand"/> 的 <c>onError</c>（构造处已接线），
    /// 那里能同时做到"不崩界面"与"只显示一句界面内部错误"。
    /// </para>
    /// <para>
    /// <b>为什么用 <see cref="CancellationToken.None"/></b>：按钮点击没有页面级令牌（切页时页面不会
    /// 取消这个命令）。重扫本身有 60 s 上界（服务端 <c>OpenBudget</c>），不会无限挂住；
    /// 而"点了刷新、切走页面、回来发现卡列表没变"比多一次设备重开更难解释。
    /// </para>
    /// </remarks>
    private async Task RefreshAdaptersAsync()
    {
        if (_rescan is null)
        {
            // 数据源没声明重扫能力（测试替身 / 旧组合根）：明说，而不是让按钮什么都不做。
            RefreshHint = Text("S.Gpu.Refresh.Unavailable");
            return;
        }

        IsRefreshing = true;
        RefreshHint = Text("S.Gpu.Refresh.Busy");

        try
        {
            var result = await _rescan.RescanAdaptersAsync(CancellationToken.None).ConfigureAwait(true);

            // 装配期事实（没有客户端）与运行期失败是两句不同的话：前者说"本版本没接服务"，
            // 后者才说"重新枚举失败"。折在一起会把用户引向排查驱动。
            if (result.Status == UiReadStatus.NotConnected)
            {
                RefreshHint = Text("S.Gpu.Refresh.Unavailable");
                return;
            }

            if (!result.IsOk)
            {
                RefreshHint = Text("S.Gpu.Refresh.Failed", ("reason", result.Failure.AsArgument()));
                return;
            }

            // 重取一帧：列表与"共 N 张"必须同源，否则用户看到的是两套结论。
            await RefreshAsync(CancellationToken.None).ConfigureAwait(true);

            RefreshHint = Text("S.Gpu.Refresh.Done", ("count", result.Value!.AdapterCount));
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    /// <summary>
    /// 取一条文案（可带命名占位）。
    /// </summary>
    /// <param name="key">字典键。</param>
    /// <param name="arguments">占位名与取值。</param>
    /// <remarks>
    /// 注入的 <see cref="ILocalizer"/> 优先（用例的内存字典不会被进程级宿主串台）；没有时走
    /// <see cref="LocalizedText.Format(string, (string Name, object? Value)[])"/>，它在无 WPF 宿主时
    /// 回落到键名——与 <c>OverviewViewModel.Localize</c> 的"缺省回落到键名"同一口径。
    /// </remarks>
    private string Text(string key, params (string Name, object? Value)[] arguments) =>
        _localizer is { } localizer
            ? LocalizedText.Format(localizer, key, arguments)
            : LocalizedText.Format(key, arguments);

    /// <summary>
    /// 把一帧读数合成为逐卡展示行（GPU 页与总览「图形设备」区共用，<b>归因规则只有这一处</b>）。
    /// </summary>
    /// <param name="snapshot">本拍快照。</param>
    /// <returns>逐卡行（虚拟适配器也在其中，由调用点决定是否显示）。</returns>
    /// <remarks>
    /// 总览如果另写一份"哪张卡对应哪组读数"的配对逻辑，两页在缺 key 的机器上就会各配各的
    /// ——一边把核显的占用算到独显头上，界面上两页都像正常读数。
    /// </remarks>
    internal static IReadOnlyList<GpuAdapterItemView> BuildAdapterViews(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var source = snapshot.AdapterList;
        var keys = ResolveKeys(snapshot, source);
        var items = new List<GpuAdapterItemView>(source.Count);

        for (var index = 0; index < source.Count; index++)
        {
            var adapter = source[index];
            var key = keys[index];

            // 连 key 都推不出来时才回退旧 id，且只给主适配器：其它卡留白，绝不拿主显读数顶替。
            var useLegacyIds = key.Length == 0 && adapter.IsPrimary;

            var load = Read(snapshot, key, "load", SensorIds.GpuLoadD3d, useLegacyIds);
            var used = Read(snapshot, key, "memory.used", SensorIds.GpuMemoryUsed, useLegacyIds);
            var total = Read(snapshot, key, "memory.total", legacyId: null, useLegacyIds: useLegacyIds)
                ?? adapter.MemoryTotalMb;

            // 温度：核显也给。2026-11-11 之前这里按"核显没有独立传感器、那是封装温度"过滤掉，
            // 但温度来源换成 WDDM（D3DKMT 的 GPU 核心温度，任务管理器同源）后这条前提不成立了：
            // 890M 实测 41 ℃ 就是它自己的核心温度。用户要求两张卡各自枚举温度，这里照办。
            var temperature = Read(snapshot, key, "temperature", legacyId: null, useLegacyIds: useLegacyIds);
            // 功率仍只给独显：LHM 的 Package Power 是 CPU 封装，不是核显的功耗（读数会张冠李戴）。
            var power = adapter.IsIntegrated
                ? null
                : Read(snapshot, key, "power", legacyId: null, useLegacyIds: useLegacyIds);
            // 显存频率只给独显：核显是共享内存，标"显存频率"会误导（2026-12-03）。
            var memClock = adapter.IsIntegrated || adapter.IsVirtual
                ? null
                : Read(snapshot, key, "clock.memory", legacyId: null, useLegacyIds: useLegacyIds);
            // 核心频率：仅 N 卡 NVML 有；虚拟卡不读。
            var coreClock = adapter.IsVirtual
                ? null
                : Read(snapshot, key, "clock.core", legacyId: null, useLegacyIds: useLegacyIds);

            items.Add(new GpuAdapterItemView(
                // 选中身份：优先用归因键；服务端没给 key 时退化成序号（只用于同一帧内区分两张卡，
                // 顺序变了选中项会跟着序号走——这是"没有硬件键"时唯一不编造的选择）。
                key.Length > 0 ? key : "#" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                adapter.Name,
                adapter.IsVirtual,
                adapter.IsIntegrated,
                // 虚拟适配器（IDD 等）不是显卡：不渲染任何读数，只保留一行名字 + 标签。
                !adapter.IsVirtual && load is not null,
                SensorValueText.Number(load, Units.Percent, 0),
                !adapter.IsVirtual && (used is not null || total is not null),
                DescribeMemory(used, total),
                // 单列的"已用"与上面那句共用一套小数位（由卡的总显存定值域），
                // 否则同一张 12 GB 卡会在两处写成「6 / 12 GB」与「6.0 GB」。
                SensorValueText.Gigabytes(used, MemoryDecimals(total ?? used)),
                !adapter.IsVirtual && temperature is not null,
                SensorValueText.Number(temperature, Units.Celsius, 0),
                !adapter.IsVirtual && power is not null,
                SensorValueText.Number(power, Units.Watt, 1),
                // 原始值只给"确实展示了读数"的卡：总览的进度条/大字号读数与文本必须同源，
                // 否则会出现"数字写着 12 %、条停在 0"这种两套口径。
                !adapter.IsVirtual ? load : null,
                !adapter.IsVirtual ? temperature : null,
                // 虚拟显示器没有 PCIe 属性：不给它挂链路文本，详情里也不会出现空行。
                adapter.IsVirtual ? string.Empty : adapter.PcieLinkText ?? string.Empty,
                // 显存频率：无读数给空串，详情卡整行收起。
                !adapter.IsVirtual && memClock is not null
                    ? SensorValueText.Number(memClock, Units.MegaHertz, 0)
                    : string.Empty,
                // 核心频率：无来源给空串，详情卡整行收起。
                !adapter.IsVirtual && coreClock is not null
                    ? SensorValueText.Number(coreClock, Units.MegaHertz, 0)
                    : string.Empty));
        }

        return items;
    }

    /// <summary>取某张卡的一个指标；没有该读数（含无值与无 key）返回 <c>null</c>。</summary>
    private static double? Read(
        SensorSnapshot snapshot,
        string key,
        string suffix,
        string? legacyId,
        bool useLegacyIds)
    {
        if (useLegacyIds)
        {
            return legacyId is null ? null : snapshot.Value(legacyId);
        }

        return key.Length == 0 ? null : snapshot.Value("gpu." + key + "." + suffix);
    }

    /// <summary>
    /// 每张卡的归因键：优先用服务端给的 <see cref="GpuAdapterView.Id"/>；
    /// 缺 key 时按读数自带的 <c>Hardware</c> 名与适配器型号<b>精确相等</b>来配对。
    /// </summary>
    /// <remarks>
    /// <b>为什么需要这条回退</b>：服务端的适配器列表目前只发 name/isPrimary/isIntegrated 等静态事实，
    /// 没有把 <c>{key}</c> 放上线；而读数侧已经同时具备 <c>gpu.{key}.*</c> 与 <c>Hardware</c>。
    /// 两者都是 LHM 的硬件名，精确相等是唯一不猜的配对方式（不做包含匹配：同名双卡无法区分，
    /// 宁可让第二张留白，也不能把两张卡的读数混在一起）。key 上线后这段自动不再生效。
    /// </remarks>
    internal static string[] ResolveKeys(SensorSnapshot snapshot, IReadOnlyList<GpuAdapterView> adapters)
    {
        var keys = new string[adapters.Count];
        for (var i = 0; i < adapters.Count; i++)
        {
            keys[i] = adapters[i].Id;
        }

        if (Array.TrueForAll(keys, static key => key.Length > 0))
        {
            return keys;
        }

        // 硬件名 → 该硬件产出的 key 队列（同名双卡按首次出现顺序取，保证不共用同一个 key）。
        var byHardware = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reading in snapshot.Readings)
        {
            if (reading.Hardware is not { Length: > 0 } hardware
                || !TryKeyOf(reading.Id, out var key)
                || !seen.Add(key))
            {
                continue;
            }

            if (!byHardware.TryGetValue(hardware, out var queue))
            {
                queue = new Queue<string>();
                byHardware[hardware] = queue;
            }

            queue.Enqueue(key);
        }

        for (var i = 0; i < keys.Length; i++)
        {
            if (keys[i].Length > 0)
            {
                continue;
            }

            keys[i] = byHardware.TryGetValue(adapters[i].Name, out var queue) && queue.Count > 0
                ? queue.Dequeue()
                : string.Empty;
        }

        return keys;
    }

    /// <summary>从 <c>gpu.{key}.{指标}</c> 里剥出 key；旧 id（<c>gpu.load.d3d</c> 等）不参与。</summary>
    private static bool TryKeyOf(string id, out string key)
    {
        key = string.Empty;
        if (!id.StartsWith("gpu.", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var suffix in MetricSuffixes)
        {
            if (id.Length > "gpu.".Length + suffix.Length && id.EndsWith(suffix, StringComparison.Ordinal))
            {
                key = id["gpu.".Length..^suffix.Length];
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 显存文本：两边都有时"已用 / 总量"（单位只在末尾出现一次）；总量缺失时统一为「已用 / —」。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不再"只有一边就只说那一边"（V0.9.1 F2 / 审计 #2）</b>：370 实测同一页上
    /// RTX 3060 显示「0.2 GB」、RX 7600M 显示「0.0 / 8.0 GB」——两种并存格式让用户把
    /// "只有已用"误读成"用了 0.2 GB 就满了"。同页同格式是底线；总量缺失用「—」传达
    /// "未知"，而不是把语义藏起来。
    /// </para>
    /// <para>
    /// <b>小数位按值域定（U-28）</b>：12 GB 的卡写成「12.0 GB」是纯噪声，而核显的 0.6 GB 去掉小数位
    /// 就只剩 0 或 1。同一句里的"已用"与"总量"共用一套小数位——一边整数一边一位看着像两个单位。
    /// </para>
    /// </remarks>
    private static string DescribeMemory(double? used, double? total)
    {
        var decimals = MemoryDecimals(Math.Max(used ?? 0d, total ?? 0d));
        return (used, total) switch
        {
            ({ } u, { } t) => SensorValueText.Number(u / 1024d, string.Empty, decimals)
                + " / " + SensorValueText.Gigabytes(t, decimals),
            ({ } u, null) => SensorValueText.Number(u / 1024d, string.Empty, decimals) + " / —",
            (null, { } t) => LocalizedText.Format("S.Overview.Metric.MemoryTotalOnly", ("value", SensorValueText.Gigabytes(t, decimals))),
            _ => SensorValueText.Missing,
        };
    }

    /// <summary>显存容量的小数位：≥10 GB 取整，否则 1 位（U-28）。</summary>
    private static int MemoryDecimals(double? megabytes) => (megabytes ?? 0d) >= 10d * 1024d ? 0 : 1;
}

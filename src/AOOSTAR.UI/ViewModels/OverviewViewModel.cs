using System.Globalization;
using System.Windows.Input;
using AOOSTAR.Application.Power;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Power;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Views.Controls;

namespace AOOSTAR.UI.ViewModels;

/// <summary>总览「图形」区的一行：一张次卡的型号、占用（进度条 + 百分比）与显存。</summary>
/// <param name="Name">适配器型号（原样显示）。</param>
/// <param name="LoadText">占用数字（不含 <c>%</c>；无读数时 <c>--</c>）。</param>
/// <param name="LoadPercent">占用原始值（0–100，进度条用）；无读数是 0。</param>
/// <param name="MemoryText">显存（已用 / 总量；无读数时 <c>--</c>）。</param>
public sealed record OverviewGpuRow(
    string Name,
    string TemperatureText,
    string LoadText,
    double LoadPercent,
    string MemoryUsedText)
{
    /// <summary>这一张卡的占用严重度（跑满时变黄，与 CPU/内存同一条口径）。</summary>
    public StatusSeverity Severity { get; init; }

    /// <summary>这一张卡的温度严重度（&gt;75 Warn、&gt;85 Danger）。</summary>
    public StatusSeverity TemperatureSeverity { get; init; }
}

/// <summary>总览「存储」区的一行：一块盘的编号、型号、使用率条与具体参数。</summary>
/// <param name="Name">编号（<c>SSD {index}</c>：服务端按盘序编号，不编造盘符）。</param>
/// <param name="Model">型号（读数自带的硬件名，如 <c>Ti600 1TB</c>；没有时是空串）。</param>
/// <param name="UsageText">使用率数字（不含 <c>%</c>；两侧容量缺一时是 <c>--</c>）。</param>
/// <param name="UsedPercent">使用率（0–100，进度条用）；<see cref="HasUsage"/> 为 false 时是 0。</param>
/// <param name="FreeText">剩余容量（如 <c>100.0 GB</c>）。</param>
/// <param name="HasUsage">两侧容量都有值（能算出使用率）时为 true。</param>
public sealed record OverviewStorageRow(
    string Name,
    string Model,
    string UsageText,
    double UsedPercent,
    bool HasUsage,
    string UsedText,
    string TotalText,
    string FreeText,
    string DetailText,
    string TemperatureText,
    bool ShowTemperature)
{
    /// <summary>这一块盘的严重度（快满时变黄，见 <see cref="OverviewViewModel.SeverityForLoad"/>）。</summary>
    public StatusSeverity Severity { get; init; }

    /// <summary>这一块盘的温度严重度（&gt;75 Warn、&gt;85 Danger）。</summary>
    public StatusSeverity TemperatureSeverity { get; init; }

    /// <summary>带单位的占用率（<c>19 %</c>）：与 GPU 行同一口径——一个读数一个 TextBlock。</summary>
    /// <remarks>无读数时原样返回 <c>--</c>，不拼成 <c>-- %</c>（那是两个占位符叠在一起）。</remarks>
    public string UsageWithUnitText => HasUsage ? UsageText + " %" : UsageText;
}

/// <summary>
/// 总览底部状态行的一格：标签键 + 已本地化的读数 + 严重度 + 业务次序。
/// </summary>
/// <param name="Label">标签（已本地化）。</param>
/// <param name="Value">读数（已本地化；无读数时是 <c>--</c>）。</param>
/// <param name="Severity">严重度（列序重排的唯一依据）。</param>
/// <param name="Order">同档内的业务次序（CPU 风扇 → SSD 风扇 → 功率模式）。</param>
public sealed record OverviewStatusItem(string Label, string Value, StatusSeverity Severity, int Order);

/// <summary>
/// 总览页（UI 2.0 SDS §2.3，B2 布局重做）：2×2 四张信息卡 + 页标题徽标 + 底部三格状态。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么重做（用户否决了 B1 的四区竖排）</b>：B1 把六个环形仪表换成四张可点大卡、
/// 下面再竖排"图形 / 存储 / 状态"三块，结果同一屏里数值的长相不统一：温度在大卡里是 56 号，
/// 在图形区是 32 号；占用率在大卡里是数字，在存储区是条。<b>一条读数只能有一种长相</b>——
/// 本批按 HWiNFO 的信息布局重排：温度只以大字号（<c>Text.Hero</c>）出现，
/// 占用率只以"进度条 + 百分比"出现，谁也不再重复谁。
/// </para>
/// <para>
/// <b>为什么四张卡是 CPU / 处理器与内存 / 图形 / 存储</b>：这四块回答四个不同的问题
/// （热不热 / 卡不卡、内存够不够 / 显卡在干什么 / 盘满没满）。环形仪表删掉后，
/// 2×2 是唯一能把四个答案同时放在首屏、且每块都有 900 DIP 宽的排法。
/// </para>
/// <para>
/// <b>为什么控制器状态搬到页标题徽标</b>：它回答的是"现在谁在控制"，属于全局状态而不是
/// 某一项读数；放在底部三格会与"风扇转速 / 功率模式"这类读数混在一起，而且异常时
/// 顶部比底部更容易被看到。底部因此只剩三格：CPU 风扇 / SSD 风扇 / 功率模式。
/// </para>
/// <para>
/// <b>为什么状态格仍按严重度重排</b>：底部是"扫一眼有没有事"的位置。异常项若固定在第三格，
/// 侧视角度下只会看到前两格的正常值；按 <see cref="StatusRow.SortKey"/> 排序后，
/// 有事的永远在最左边。排序键来自控件（唯一来源），排序本身在这里——控件看不见其他行。
/// </para>
/// <para>
/// <b>为什么功率模式要从 <c>power.read</c> 取、而不是自己维护一份"用户点过哪档"</b>：写入到生效
/// 有 60 s 稳定窗口，界面上的"当前档位"只能是硬件此刻的限额推断（<see cref="PowerTier.Infer"/>）。
/// 拿点击记录冒充现状，会在温度闸拒绝时继续显示一个没生效的档位。
/// </para>
/// <para>
/// <b>为什么不新建第二份连接</b>：功耗读源与控制源都由 <see cref="UiDataSources"/> 的组合根产出，
/// 控制源又和风扇页共享同一个 <c>ControlLease</c>（控制权属于连接，不属于页面）。
/// 本类只持有注入进来的实例，既不 new <c>AgentPowerControlSource</c>，也不申请租约——
/// 总览是只读页，一旦它自己申租约，风扇页的续租会被顶掉。
/// </para>
/// <para>
/// <b>为什么文案不在这里拼中文</b>：新文案一律走字典（<c>S.Overview.*</c>），本类只拿
/// <see cref="ILocalizer"/> 取词。缺省（用例不注入）时回落到键名——键名上屏能一眼看出漏了哪条，
/// 比在 VM 里再写一份中文、再由门禁追着记账要干净。语言切换后下一拍（1 s）即刷新。
/// </para>
/// </remarks>
public sealed class OverviewViewModel : SensorPageViewModel, IDisposable
{
    /// <summary>CPU 风扇的通道号（370 实机 <c>fan.rpm.2</c>；见 <see cref="FanReadings"/> 的通道语义）。</summary>
    public const int CpuFanChannel = 2;

    /// <summary>底部 SSD 散热风扇的通道号（370 实机 <c>fan.rpm.3</c>）。</summary>
    public const int SsdFanChannel = 3;

    /// <summary>
    /// 图形卡里"次卡"最多画几行（主卡占大字号那一行，所以总覆盖仍是两张卡）。
    /// </summary>
    /// <remarks>
    /// 没有上限时机型差异会直接顶破 800 DIP：每多一行 48 DIP，而总览的高度预算
    /// 是"页标题 96 + 2×2 + 底部 48"。超出部分不画，而不是让页面悄悄长高。
    /// </remarks>
    /// <summary>
    /// 图形区最多列几张卡（**含主卡**）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 上一版把主卡摘出去单独用一条"占用"行、只列次卡，结果是同一张卡里出现两种行结构：
    /// 主卡的行叫"占用"（没有名字），次卡的行以型号开头。用户要的是"每张卡一行：名称 + 占用 + 显存"，
    /// 所以主卡也回到 <see cref="GpuRows"/> 里。
    /// </para>
    /// <para>
    /// <b>2 → 3（2026-11-11 真机）</b>：用户在 370 上加了第三块显卡（核显 890M + RX 7600M +
    /// RTX 3060），上限 2 会把刚插上的那张直接吞掉——而"插了卡看不见"正是用户报的形态。
    /// 3 覆盖"核显 + 双独显"这种游戏本/迷你主机常见搭配；超过 3 块仍合并成"另有 N 块"附注
    /// （GPU 页列全量），避免总览被显卡占满。
    /// </para>
    /// </remarks>
    public const int MaxGpuRows = 3;

    /// <summary>存储区最多列几张卷（2026-12-03：改为滚动容器，不再折叠）。</summary>
    /// <remarks>
    /// 原上限 2 且超出折叠成"另有 N 卷"；用户裁决改为 ScrollViewer 滚动查看，
    /// 页面高度固定（ScrollViewer MaxHeight=228），因此这里只留一个极高上限防异常输入。
    /// </remarks>
    public const int MaxStorageRows = 64;


    /// <summary>温度告警阈值（℃，严格大于才升级）：>75 → Warn。</summary>
    public const double TemperatureWarnCelsius = 75d;

    /// <summary>
    /// 温度危险阈值（℃，严格大于才升级）：>85 → Danger。
    /// </summary>
    /// <remarks>
    /// <b>与 SDS v1.2 §8.8.2 的上浮温度闸同源</b>：直接引用
    /// <see cref="PowerPreset.UpshiftTemperatureLimitC"/>，不写第二份 85.0——
    /// 否则闸与界面会在某次调参后各说一套，而这种不一致没有任何运行期信号。
    /// 判据同为严格大于：85.0 仍算正常，85.1 才是危险。
    /// </remarks>
    public const double TemperatureDangerCelsius = PowerPreset.UpshiftTemperatureLimitC;

    /// <summary>占用率告警阈值（%）：>90 → Warn（占用没有 Danger 档：跑满不是故障）。</summary>
    public const double LoadWarnPercent = 90d;

    private readonly IPowerReadSource? _powerRead;
    private readonly IPowerControlSource? _powerControl;
    private readonly ILocalizer? _localizer;

    private readonly TrendBuffer _temperatures = new(60);
    public IReadOnlyList<double> TemperatureTrend { get; private set; } = [];
    private double? _cpuTemperature;
    private double? _cpuPower;
    private double? _cpuLoad;
    private double? _memoryUsed;
    private double? _memoryTotal;
    private double? _memoryUsedCapacity;


    private double? _ssdTemperature;

    private IReadOnlyList<OverviewGpuRow> _gpuRows = [];

    /// <summary>卡数超限时的合并说明（如「另有 2 块」；无超出时是空串）。</summary>
    private string _gpuMoreText = string.Empty;
    private IReadOnlyList<OverviewStorageRow> _storageRows = [];
    private string _storageMoreText = string.Empty;
    private OverviewStatusItem[] _statusItems = [];
    private string _controllerBadgeText;
    private StatusSeverity _controllerSeverity = StatusSeverity.Normal;

    private double? _cpuFanRpm;
    private double? _ssdFanRpm;

    /// <summary>本机是否真有第二路风扇（单风扇机不出 SSD 那一格）。</summary>
    private bool _hasSsdFanChannel;

    private PowerReadResult? _powerReadResult;
    private bool _controlLost;

    /// <summary>是否已经收到过至少一帧快照（首帧前所有"缺读数"都不算异常）。</summary>
    private bool _hasFrame;
    private bool _disposed;

    /// <summary>构造。</summary>
    /// <param name="source">传感器快照数据源。</param>
    /// <param name="powerRead">
    /// 功耗只读数据源（<c>power.read</c>）；<c>null</c> = 不显示功率模式（底部该项恒为 <c>--</c>）。
    /// </param>
    /// <param name="powerControl">
    /// 功耗控制数据源——必须是主窗口持有的<b>同一个实例</b>（与风扇页共享租约）。
    /// 这里只读 <see cref="IPowerControlSource.IsLeaseHeld"/> 并订阅 <see cref="IPowerControlSource.LeaseLost"/>，
    /// 不下发任何写命令、不申请租约。
    /// </param>
    /// <param name="localizer">界面语言服务；<c>null</c> = 用键名兜底（用例/无窗口场景）。</param>
    public OverviewViewModel(
        ISensorSnapshotSource source,
        IPowerReadSource? powerRead = null,
        IPowerControlSource? powerControl = null,
        ILocalizer? localizer = null)
        : base(source)
    {
        _powerRead = powerRead;
        _powerControl = powerControl;
        _localizer = localizer;

        if (_powerControl is not null)
        {
            _powerControl.LeaseLost += OnLeaseLost;
        }

        _controllerBadgeText = Localize("S.Overview.Status.Controller");

        RebuildStatusItems();
    }

    /// <summary>
    /// 功耗只读数据源是否已接入。
    /// </summary>
    /// <remarks>
    /// 未接入时底部的"功率模式"是 <c>--</c>（Warn）：没有读源就没有档位可报，
    /// 画成"安静"或"平衡"都是替硬件作证；而"未接入"是装配期事实，不该冒充"服务未连接"。
    /// </remarks>
    public bool HasPowerSource => _powerRead is not null;

    /// <summary>CPU 温度大字号读数（不含单位；无读数时 <c>--</c>）。</summary>
    public string CpuTemperatureHeroText => HeroText(_cpuTemperature);

    /// <summary>CPU 温度严重度（&gt;75 Warn、&gt;85 Danger）。</summary>
    public StatusSeverity CpuTemperatureSeverity => SeverityForTemperature(_cpuTemperature);

    /// <summary>CPU 功率数字（不含单位；1 位小数，无读数时 <c>--</c>）。</summary>
    public string CpuPowerText => SensorValueText.Number(_cpuPower, string.Empty, 1);

    /// <summary>CPU 占用百分比（进度条用；无读数时 0）。</summary>
    public double CpuLoadPercent => PercentOf(_cpuLoad);

    /// <summary>CPU 占用数字（不含 <c>%</c>；无读数时 <c>--</c>）。</summary>
    public string CpuLoadText => SensorValueText.Number(_cpuLoad, string.Empty, 0);

    /// <summary>CPU 占用严重度（&gt;90 Warn）。</summary>
    public StatusSeverity CpuLoadSeverity => SeverityForLoad(_cpuLoad);

    /// <summary>内存使用百分比（进度条用；无读数时 0）。</summary>
    public double MemoryUsedPercent => PercentOf(_memoryUsed);

    /// <summary>内存使用数字（不含 <c>%</c>；无读数时 <c>--</c>）。</summary>
    public string MemoryUsedText => SensorValueText.Number(_memoryUsed, string.Empty, 0);

    /// <summary>内存使用严重度（&gt;90 Warn）。</summary>
    public StatusSeverity MemoryUsedSeverity => SeverityForLoad(_memoryUsed);

    /// <summary>内存总容量（如 <c>32.0 GB</c>；无读数时 <c>--</c>）。</summary>
    public string MemoryTotalText => SensorValueText.Gigabytes(_memoryTotal);

    /// <summary>内存已用容量（如 <c>21.8 GB</c>；无读数时 <c>--</c>）。</summary>
    public string MemoryUsedCapacityText => SensorValueText.Gigabytes(_memoryUsedCapacity);

    /// <summary>使用率行的附注（"已用 21.8 GB"）。</summary>
    public string MemoryUsedDetailText =>
        Localized("S.Overview.Metric.MemoryUsed", ("size", MemoryUsedCapacityText));

    /// <summary>SSD 温度（<c>storage.temperature.0</c>，带单位；无值 <c>--</c>）。</summary>
    public string SsdTemperatureText => SensorValueText.Number(_ssdTemperature, Units.Celsius, 0);

    /// <summary>SSD 温度严重度（&gt;75 Warn、&gt;85 Danger）。</summary>
    public StatusSeverity SsdTemperatureSeverity => SeverityForTemperature(_ssdTemperature);

    /// <summary>CPU 风扇转速（<c>fan.rpm.2</c>，带单位；无读数时 <c>--</c>）。</summary>
    public string CpuFanRpmText => SensorValueText.Number(_cpuFanRpm, Units.Rpm, 0);

    /// <summary>SSD 风扇转速（<c>fan.rpm.3</c>，带单位；无读数时 <c>--</c>）。</summary>
    public string SsdFanRpmText => SensorValueText.Number(_ssdFanRpm, Units.Rpm, 0);

    /// <summary>图形卡里的次卡行（主卡之外，最多 <see cref="MaxGpuRows"/> 行）。</summary>
    public IReadOnlyList<OverviewGpuRow> GpuRows => _gpuRows;

    /// <summary>是否有次卡行（false 时列表整块收起，主卡那行仍在）。</summary>
    public bool HasGpuRows => _gpuRows.Count > 0;
    public bool HasSingleGpu => _gpuRows.Count == 1;

    /// <summary>卡数超限时的合并说明（如「另有 2 块」；无超出时是空串）。</summary>
    /// <remarks>
    /// 总览只给三行，超出的卡在 GPU 页仍能看全。没有这一行时「第四张卡消失了」与
    /// 「枚举漏掉了」在界面上完全同形——用户只能去翻日志。
    /// </remarks>
    public string GpuMoreText => _gpuMoreText;

    /// <summary>是否有「另有 N 块」这一行（空串与折叠由它一个条件决定）。</summary>
    public bool HasGpuMore => _gpuMoreText.Length > 0;

    /// <summary>图形区无卡时的空态文案（"未检测到显卡"）。</summary>
    /// <remarks>
    /// 没有这一条时，无显卡/首帧前的图形卡里只有一个 <c>-- °C</c> 和空白，
    /// 用户看不出是"没装"还是"还没读到"。
    /// </remarks>
    public string GpuEmptyText => Localize("S.Overview.Gpu.None");

    /// <summary>存储区各行（每块盘一行：编号 + 型号 + 使用率 + 具体参数）。</summary>
    public IReadOnlyList<OverviewStorageRow> StorageRows => _storageRows;

    /// <summary>是否有可显示的卷。</summary>
    public bool HasStorageRows => _storageRows.Count > 0;
    public IReadOnlyList<OverviewStorageRow> SummaryDisks { get; private set; } = [];
    public string SummaryMoreText { get; private set; } = string.Empty;

    /// <summary>卷数超限时的合并说明（如"另有 2 卷"；无超出时是空串）。</summary>
    public string StorageMoreText => _storageMoreText;

    /// <summary>是否有"另有 N 卷"这一行（空串与折叠由它一个条件决定）。</summary>
    public bool HasStorageMore => _storageMoreText.Length > 0;

    /// <summary>存储区空态文案。</summary>
    public string StorageEmptyText => Localize("S.Overview.Storage.None");

    /// <summary>底部三格（已按严重度重排：Danger → Warn → Normal，同档按业务次序）。</summary>
    /// <remarks>
    /// 类型是数组而不是 <c>IReadOnlyList&lt;T&gt;</c>：XAML 要按 <c>StatusItems[0]</c> 逐格绑定，
    /// 而 WPF 的路径索引器只对实现了非泛型 <c>IList</c> 的集合（数组、List）稳妥可用。
    /// </remarks>
    public IReadOnlyList<OverviewStatusItem> StatusItems => _statusItems;

    /// <summary>页标题徽标文案（"控制器状态" + 当前值）。</summary>
    public string ControllerBadgeText => _controllerBadgeText;

    /// <summary>控制器徽标严重度（未连接 / 丢租约 = Danger；读不到 = Warn）。</summary>
    public StatusSeverity ControllerSeverity => _controllerSeverity;

    /// <summary>
    /// 温度 → 严重度（严格大于：75.0 正常、75.1 Warn、85.1 Danger）。
    /// </summary>
    /// <param name="celsius">摄氏度；<c>null</c> = 无读数（不告警）。</param>
    public static StatusSeverity SeverityForTemperature(double? celsius) => celsius switch
    {
        { } value when value > TemperatureDangerCelsius => StatusSeverity.Danger,
        { } value when value > TemperatureWarnCelsius => StatusSeverity.Warn,
        _ => StatusSeverity.Normal,
    };

    /// <summary>占用率 → 严重度（严格大于：90.0 正常、90.1 Warn；占用没有 Danger 档）。</summary>
    /// <param name="percent">百分比；<c>null</c> = 无读数（不告警）。</param>
    public static StatusSeverity SeverityForLoad(double? percent) =>
        percent is { } value && value > LoadWarnPercent ? StatusSeverity.Warn : StatusSeverity.Normal;

    /// <summary>释放对功耗控制源的订阅（关窗时由壳层调用）。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_powerControl is not null)
        {
            _powerControl.LeaseLost -= OnLeaseLost;
        }
    }

    protected override void OnMissingFrame() => RecordTemperature(null);

    private void RecordTemperature(double? sample)
    {
        // 本帧缺测就断线，不能将宽限期内保留的卡片数字补入温度走势。
        _temperatures.Add(sample is double t && double.IsFinite(t) ? t : double.NaN);
        TemperatureTrend = _temperatures.Snapshot();
        OnPropertyChanged(nameof(TemperatureTrend));
    }

    /// <summary>
    /// 把一拍功耗读数画到界面（由壳层的 1 s 节拍调用，与传感器读数同频）。
    /// </summary>
    /// <param name="result">三态结论。</param>
    /// <remarks>
    /// <b>读不到就不报档名</b>：档名是"硬件此刻的限额像哪一档"的陈述，一次超时还照抄上一拍的
    /// "平衡"，等于替硬件作证。所以 <see cref="PowerReadState.Unavailable"/> 落成
    /// "读取失败"（Warn），<see cref="PowerReadState.NotConnected"/> 则把"控制器状态"升到
    /// Danger（服务不在 = 谁都没在控制，这件事比"档位不明"更严重）。
    /// </remarks>
    public void ApplyPower(PowerReadResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        _powerReadResult = result;
        RebuildStatusItems();

        // 2026-11-13 用户裁决：不要曲线图。趋势的"拍末断口"记账随趋势卡一起删除，
        // 本入口因此只负责把档位与控制器状态画到界面（后台采样器仍照常维护 _lastSnapshot）。
    }

    /// <inheritdoc />
    protected override void ShowSnapshot(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // 从这一刻起"缺读数"才算异常（首帧前只显示占位，不报警）。
        _hasFrame = true;

        // 四态取值（ObserveNumber）：非空帧缺键时保留上一值，不把大字号读数清成 `--`。
        _cpuTemperature = ObserveNumber(snapshot, SensorIds.CpuTemperaturePackage);
        RecordTemperature(snapshot.Value(SensorIds.CpuTemperaturePackage));
        _cpuPower = ObserveNumber(snapshot, SensorIds.CpuPowerPackage);
        _cpuLoad = ClampPercent(ObserveNumber(snapshot, SensorIds.CpuLoadTotal));
        _memoryUsed = ClampPercent(ObserveNumber(snapshot, SensorIds.MemoryLoadUsed));

        // 容量（MB）：总容量与已用容量是两条独立读数，缺哪条显示哪条（不互相推算）。
        _memoryTotal = ObserveNumber(snapshot, SensorIds.MemoryCapacityTotal);
        _memoryUsedCapacity = ObserveNumber(snapshot, SensorIds.MemoryCapacityUsed);

        // SSD 温度取第 0 块盘：服务端按"盘序"编号（SDS §4.1），多盘时总览只报主盘，
        // 逐盘读数在存储页。没有该读数就是 --，不拿第 1 块顶替。
        _ssdTemperature = ObserveNumber(snapshot, SensorIds.StorageTemperaturePrefix + ".0");

        // 通道号 2/3 **不是固件契约**：`fan.rpm.N` 的 N 来自 LHM 的 `Fan #N` 尾号，
        // 没有尾号时按空闲序号补 0/1/2…。所以别的机型可能是 `Fan #1/#2`、也可能只有一路。
        // 直取 2/3 会有两种真实故障：①单风扇机两格都是 `--` 且各带一条 Warn（正常机器报两条黄）：
        // ②`Fan #1/#2` 机型把第 2 个风扇标成"CPU 风扇"（张冠李戴，比 `--` 更糟）。
        // 因此：先按 2/3 取（本机型语义），取不到就按读数升序兜底，仍取不到就 `--` 且**不带告警**
        // ——"这一路没接"与"这一路坏了"是两件事，不能都报黄。
        var fanChannels = FanReadings.ResolveChannels(snapshot);
        _cpuFanRpm = fanChannels.CpuRpm;
        _ssdFanRpm = fanChannels.SsdRpm;
        _hasSsdFanChannel = fanChannels.HasSsdChannel;

        RebuildGpu(snapshot);
        RebuildStorageRows(snapshot);
        RebuildStatusItems();

        NotifyReadings();
    }

    /// <summary>
    /// 把驱动给的显卡全名压成能在 200 DIP 里认出来的短名。
    /// </summary>
    /// <param name="name">适配器全名，如 <c>AMD Radeon(TM) 890M Graphics</c>。</param>
    /// <remarks>
    /// <b>为什么必须短名</b>：真机上两张卡的全名是
    /// <c>AMD Radeon(TM) 890M Graphics</c> 与 <c>AMD Radeon RX 7600M</c>，
    /// 在 2×2 的卡里型号列只有约 200 DIP，两条都会被截成 <c>AMD Radeo...</c>——
    /// <b>看起来像同一张卡写了两遍</b>，用户完全分不清哪个是核显、哪个是独显。
    /// 这里只做机械压缩（去商标符号、去厂商前缀、去 "Graphics" 后缀），不改写型号本身。
    /// </remarks>
    public static string ShortGpuName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return SensorValueText.Missing;
        }

        var text = name
            .Replace("(TM)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(R)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("(C)", string.Empty, StringComparison.OrdinalIgnoreCase);

        foreach (var prefix in new[] { "AMD Radeon ", "AMD ", "NVIDIA GeForce ", "NVIDIA ", "Intel " })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..];
                break;
            }
        }

        const string Suffix = " Graphics";
        if (text.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^Suffix.Length];
        }

        text = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? name : text;
    }

    /// <summary>
    /// 逐卡重建 GPU 行：<b>每张卡一行，各自带温度与占用</b>，虚拟适配器不当显卡列。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不再有"主卡大字号"</b>（2026-11-11 用户裁决）：原来只有主卡有大字温度，
    /// 第二张卡既没有温度也没有同口径的读数，两张卡的信息量不对等；而"温度只给一个"
    /// 在双卡机上等于让用户猜另一张卡多少度。现在每行都是
    /// <c>型号 · 温度 · 占用条 · 占用% · 显存已用</c>，字段顺序与字号完全一致。
    /// </para>
    /// <para>
    /// 数值取 <see cref="GpuViewModel.BuildAdapterViews"/> 的<b>原始值</b>，不解析格式化文本：
    /// 文本的小数位与单位是展示口径，本地化后反推会失效。
    /// </para>
    /// </remarks>
    private void RebuildGpu(SensorSnapshot snapshot)
    {
        // 独显在前、核显在后（同为独显时保持服务端顺序）：独显是用户真正在跑负载的那张，
        // 也是"最近插上的外接卡"最可能改成的那张。只排序不改字段，两行结构完全一致。
        var ordered = GpuViewModel.BuildAdapterViews(snapshot)
            .Where(adapter => !adapter.IsVirtual)
            .OrderBy(adapter => adapter.IsIntegrated ? 1 : 0)
            .ToArray();

        // 截断与附注一起做：先 Take 再判「有没有超出」永远判不出来（Take 之后长度就是上限）。
        _gpuMoreText = string.Empty;
        if (ordered.Length > MaxGpuRows)
        {
            _gpuMoreText = Localized("S.Overview.Gpu.More", ("count", ordered.Length - MaxGpuRows));
            ordered = ordered.Take(MaxGpuRows).ToArray();
        }

        var adapters = ordered;

        var rows = new List<OverviewGpuRow>(adapters.Length);
        foreach (var adapter in adapters)
        {
            rows.Add(new OverviewGpuRow(
                ShortGpuName(adapter.Name),
                adapter.TemperatureText,
                // 行内只放"一个 40 号读数"，单位跟着数字走：拆成三个 TextBlock 就是三种字号。
                SensorValueText.Number(adapter.LoadPercent, Units.Percent, 0),
                ClampPercent(adapter.LoadPercent) ?? 0d,
                adapter.MemoryUsedText)
            {
                // 严重度按各卡自己的读数算：两张卡共用一个颜色会让"哪张过热"看不出来。
                Severity = SeverityForLoad(adapter.LoadPercent),
                TemperatureSeverity = SeverityForTemperature(adapter.TemperatureCelsius),
            });
        }

        _gpuRows = rows;
        OnPropertyChanged(nameof(GpuRows));
        OnPropertyChanged(nameof(HasGpuRows));
        OnPropertyChanged(nameof(HasSingleGpu));
        OnPropertyChanged(nameof(GpuMoreText));
        OnPropertyChanged(nameof(HasGpuMore));
    }

    /// <summary>一个卷一行（使用率条 + 剩余）；两侧容量缺一整块跳过，不按 0 计。</summary>
    /// <remarks>
    /// <b>为什么缺一侧就跳过</b>：按 0 计会得到"盘满"或"盘空"两个凭空的结论，
    /// 而存储页对同一个卷显示的是"剩余 --"。两页各说一套时，界面上不会有任何东西报错。
    /// </remarks>
    private void RebuildStorageRows(SensorSnapshot snapshot)
    {
        var rows = new List<OverviewStorageRow>();

        // 以"总容量"这一路为主干遍历：它和温度共用同一个盘序 N（服务端按硬件名稳定排序），
        // 因此 SSD 0 的容量与 SSD 0 的温度必然是同一块盘。
        foreach (var (index, id) in snapshot.Indexed(SensorIds.StorageCapacityTotalPrefix))
        {
            var suffix = "." + index.ToString(CultureInfo.InvariantCulture);
            var total = snapshot.Value(SensorIds.StorageCapacityTotalPrefix + suffix);
            var free = snapshot.Value(SensorIds.StorageCapacityFreePrefix + suffix);
            var temperature = snapshot.Value(SensorIds.StorageTemperaturePrefix + suffix);

            var hasUsage = total is { } t && t > 0 && free is { } f && double.IsFinite(f);
            var percent = hasUsage
                ? Math.Clamp((total!.Value - free!.Value) / total.Value * 100d, 0d, 100d)
                : 0d;

            var used = hasUsage ? total!.Value - free!.Value : (double?)null;

            // 型号来自读数自带的 Hardware 名：协议没有独立的型号字段，再枚举一次硬件
            // 反而可能与读数来源错配（本机是 Ti600 1TB）。
            var model = snapshot.HardwareOf(SensorIds.StorageCapacityTotalPrefix + suffix) ?? string.Empty;

            // 已用那一项不带单位：同一句里后面紧跟 "/ {total} GB"，写两次 GB 会把这行
            // 顶到卡片右边缘（1920 下实测最后一位贴边），读起来也啰嗦。
            var detail = hasUsage
                ? Localized(
                    "S.Overview.Storage.Detail",
                    ("used", SensorValueText.Number(used / 1024d, string.Empty, 1)),
                    ("total", SensorValueText.Gigabytes(total)),
                    ("free", SensorValueText.Gigabytes(free)))
                : Localized("S.Overview.Storage.Detail", ("used", SensorValueText.Missing),
                    ("total", SensorValueText.Missing), ("free", SensorValueText.Missing));

            rows.Add(new OverviewStorageRow(
                Localized("S.Overview.Storage.Disk", ("index", index)),
                model,
                hasUsage ? SensorValueText.Number(percent, string.Empty, 0) : SensorValueText.Missing,
                percent,
                hasUsage,
                SensorValueText.Gigabytes(used),
                SensorValueText.Gigabytes(total),
                SensorValueText.Gigabytes(free),
                detail,
                SensorValueText.Number(temperature, Units.Celsius, 0),
                temperature is { } tv && double.IsFinite(tv))
            {
                Severity = hasUsage ? SeverityForLoad(percent) : StatusSeverity.Normal,
                TemperatureSeverity = SeverityForTemperature(temperature),
            });
        }

        // 盘数无上限时"一屏放完"只对两块盘成立；超出部分合并成一行附注，而不是让页面长高。
        SummaryDisks = rows.Take(2).ToArray();
        SummaryMoreText = rows.Count > 2 ? Localized("S.Overview.Storage.More", ("count", rows.Count - 2)) : string.Empty;
        OnPropertyChanged(nameof(SummaryDisks));
        OnPropertyChanged(nameof(SummaryMoreText));
        _storageMoreText = string.Empty;
        if (rows.Count > MaxStorageRows)
        {
            var extra = rows.Count - MaxStorageRows;
            rows = rows.Take(MaxStorageRows).ToList();
            _storageMoreText = Localized("S.Overview.Storage.More", ("count", extra));
        }

        _storageRows = rows;
        OnPropertyChanged(nameof(StorageRows));
        OnPropertyChanged(nameof(HasStorageRows));
        OnPropertyChanged(nameof(StorageMoreText));
        OnPropertyChanged(nameof(HasStorageMore));
    }

    /// <summary>
    /// 重建底部三格与控制器徽标，状态格按 <see cref="StatusRow.SortKey"/> 重排（异常优先）。
    /// </summary>
    private void RebuildStatusItems()
    {
        var items = new List<OverviewStatusItem>(3)
        {
            FanItem("S.Overview.Status.CpuFan", _cpuFanRpm, order: 0),
        };

        // 只有真的存在第二路时才出 SSD 那一格：单风扇机多一格恒为 `--`，
        // 用户会以为是故障。底部宁可少一格，也不要画一个"不存在"的东西。
        if (_hasSsdFanChannel)
        {
            items.Add(FanItem("S.Overview.Status.SsdFan", _ssdFanRpm, order: 1));
        }

        items.Add(PowerModeItem(order: 2));

        // OrderBy 是稳定排序：同档内保持业务次序，不需要再 ThenBy（但显式写出来，
        // 让"同档怎么排"成为一条可读的规则而不是"恰好稳定"）。
        _statusItems = items
            .OrderBy(item => item.Severity switch { StatusSeverity.Danger => 0, StatusSeverity.Warn => 1, StatusSeverity.Normal => 2, _ => 3 })
            .ThenBy(item => item.Order)
            .ToArray();

        var (value, severity) = ControllerState();
        _controllerBadgeText = Localize("S.Overview.Status.Controller") + " " + value;
        _controllerSeverity = severity;

        OnPropertyChanged(nameof(StatusItems));
        OnPropertyChanged(nameof(ControllerBadgeText));
        OnPropertyChanged(nameof(ControllerSeverity));
    }

    /// <summary>风扇一格：无读数 = Warn（这一路没有反馈，用户必须知道）。</summary>
    private OverviewStatusItem FanItem(string labelKey, double? rpm, int order)
    {
        // 首帧前"没有读数"不是异常：启动瞬间风扇还没上报，界面却立刻亮一条黄，
        // 用户会以为机器有问题。等真收到一帧后再按下面的规则判定。
        if (!_hasFrame)
        {
            return new OverviewStatusItem(Localize(labelKey), SensorValueText.Missing, StatusSeverity.Normal, order);
        }

        // 0 RPM 是"风扇停转"，不是"正常"——底部状态存在的意义就是抓这一格。
        // 负值是传感器异常（不可能出现），按"读不到"处理而不是画一个负数。
        var severity = rpm switch
        {
            null => StatusSeverity.Warn,
            double raw when !double.IsFinite(raw) || raw <= 0 => StatusSeverity.Warn,
            _ => StatusSeverity.Normal,
        };

        return new OverviewStatusItem(
            Localize(labelKey),
            rpm is double shown && double.IsFinite(shown) && shown >= 0
                ? SensorValueText.Number(shown, Units.Rpm, 0)
                : SensorValueText.Missing,
            severity,
            order);
    }

    private void OnLeaseLost(object? sender, LeaseLostEventArgs e)
    {
        // 只置位、不在这里改界面：事件可能在非 UI 线程上抛（续租循环里）。
        // 下一拍（≤1 s）的 RebuildStatusItems 会把"控制权已丢失"反映到徽标上。
        _controlLost = true;
    }

    /// <summary>功率模式一格：读不到 / 未接入 / 无法判定 = Warn；确定档位 = Normal。</summary>
    private OverviewStatusItem PowerModeItem(int order)
    {
        const string LabelKey = "S.Overview.Status.PowerMode";

        if (!HasPowerSource || _powerReadResult is null)
        {
            // 首帧前没读过功耗是"还没读到"，不是"读不到"——先给中性占位，不要一亮就报黄。
            var missingSeverity = _hasFrame ? StatusSeverity.Warn : StatusSeverity.Normal;
            return new OverviewStatusItem(Localize(LabelKey), SensorValueText.Missing, missingSeverity, order);
        }

        if (_powerReadResult.State != PowerReadState.Ok || _powerReadResult.Dto is not { } dto)
        {
            return new OverviewStatusItem(
                Localize(LabelKey),
                Localize("S.Overview.PowerMode.Unavailable"),
                StatusSeverity.Warn,
                order);
        }

        var kind = PowerTier.Infer(dto).Kind;
        var (valueKey, severity) = kind switch
        {
            PowerTierKind.Silent => ("S.Overview.PowerMode.Silent", StatusSeverity.Normal),
            PowerTierKind.Balanced => ("S.Overview.PowerMode.Balanced", StatusSeverity.Normal),
            PowerTierKind.Performance => ("S.Overview.PowerMode.Performance", StatusSeverity.Normal),
            _ => ("S.Overview.PowerMode.Indeterminate", StatusSeverity.Warn),
        };

        return new OverviewStatusItem(Localize(LabelKey), Localize(valueKey), severity, order);
    }

    /// <summary>
    /// 控制器状态（页标题徽标）：服务未连接 / 控制权丢失 = Danger；读不到档位 = Warn；
    /// 其余按"谁在控制"事实陈述（Normal）。
    /// </summary>
    /// <remarks>
    /// "谁在控制"只有两个确定来源：租约是否在本进程手里（<see cref="IPowerControlSource.IsLeaseHeld"/>）
    /// 与服务是否在线（<c>power.read</c> 的三态）。两者都不猜"大概在自动"——猜错会让用户以为
    /// 风扇由固件管着，而实际上另一个实例正在写。
    /// </remarks>
    private (string Value, StatusSeverity Severity) ControllerState()
    {
        // 租约丢失后若用户在风扇页重新下发、租约回到本进程，这里必须回到正常。
        // 只置位不清零会让徽标永久挂在"控制权已丢失"，与 `IsLeaseHeld` 的事实互相矛盾。
        var held = _powerControl?.IsLeaseHeld == true;
        if (held)
        {
            _controlLost = false;
        }

        if (_controlLost)
        {
            return (Localize("S.Overview.Control.Lost"), StatusSeverity.Danger);
        }

        if (_powerReadResult?.State == PowerReadState.NotConnected)
        {
            return (Localize("S.Overview.Control.Disconnected"), StatusSeverity.Danger);
        }

        if (_powerReadResult is null && _powerControl is null)
        {
            return (SensorValueText.Missing, StatusSeverity.Normal);
        }

        // 读不到当前档位（超时/断链/未就绪）时不能推断"固件自管"：另一个实例可能正持着租约，
        // 而 `IsLeaseHeld` 只反映**本进程**。读不到就只说读不到。
        if (_powerReadResult?.State != PowerReadState.Ok)
        {
            return (SensorValueText.Missing, StatusSeverity.Warn);
        }

        return (Localize(held ? "S.Overview.Control.Held" : "S.Overview.Control.Firmware"), StatusSeverity.Normal);
    }

    /// <summary>一帧刷新后统一通知（只在这一处列属性名，漏一个就少一个实时更新的格子）。</summary>
    private void NotifyReadings()
    {
        OnPropertyChanged(nameof(CpuTemperatureHeroText));
        OnPropertyChanged(nameof(CpuTemperatureSeverity));
        OnPropertyChanged(nameof(CpuPowerText));
        OnPropertyChanged(nameof(CpuLoadPercent));
        OnPropertyChanged(nameof(CpuLoadText));
        OnPropertyChanged(nameof(CpuLoadSeverity));
        OnPropertyChanged(nameof(MemoryUsedPercent));
        OnPropertyChanged(nameof(MemoryUsedText));
        OnPropertyChanged(nameof(MemoryUsedSeverity));
        OnPropertyChanged(nameof(MemoryTotalText));
        OnPropertyChanged(nameof(MemoryUsedCapacityText));
        OnPropertyChanged(nameof(MemoryUsedDetailText));
        OnPropertyChanged(nameof(SsdTemperatureText));
        OnPropertyChanged(nameof(SsdTemperatureSeverity));
        OnPropertyChanged(nameof(CpuFanRpmText));
        OnPropertyChanged(nameof(SsdFanRpmText));
        OnPropertyChanged(nameof(StorageEmptyText));
    }

    /// <summary>大字号读数：只要数字，单位由 XAML 用 <c>S.Unit.*</c> 并排画（96 号带单位会撑破卡宽）。</summary>
    private static string HeroText(double? value) => SensorValueText.Number(value, string.Empty, 0);

    /// <summary>百分比字段收敛到 0–100；<c>null</c> 保持 <c>null</c>（"没有读数"不是 0）。</summary>
    private static double? ClampPercent(double? value) =>
        value is { } number && double.IsFinite(number) ? Math.Clamp(number, 0d, 100d) : null;

    /// <summary>进度条用的 double：无读数时给 0（条不画，但绑定不需要 nullable）。</summary>
    private static double PercentOf(double? value) => ClampPercent(value) ?? 0d;

    private string Localize(string key) => _localizer?.Get(key) ?? key;

    /// <summary>带命名占位的文案（缺占位时保留 <c>{name}</c>，一眼能看出没替换）。</summary>
    private string Localized(string key, params (string Name, object? Value)[] arguments)
    {
        var text = Localize(key);
        foreach (var (name, value) in arguments)
        {
            text = text.Replace(
                "{" + name + "}",
                Convert.ToString(value, CultureInfo.CurrentCulture) ?? string.Empty,
                StringComparison.Ordinal);
        }

        return text;
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.ViewModels;

/// <summary>一个核心在表格里的一行。</summary>
/// <param name="Index">核心编号（1 起，来自 id 里的数字）。</param>
/// <param name="ClockText">请求频率（GHz，2 位小数）。</param>
/// <param name="PowerText">该核功耗（W，多数平台没有这个传感器）。</param>
/// <param name="IsRetained">本行频率是否为缺拍沿用的旧值（B4-1 U-25：行尾出「保留」小标）。</param>
public sealed record CpuCoreRow(int Index, string ClockText, string PowerText, bool IsRetained)
{
    // 同 GpuAdapterItemView：别让 record 默认 ToString 把整条数据喂给 UI Automation。
    public override string ToString() => "核心 " + Index;
}

/// <summary>
/// CPU 页：四张主卡（占用 / 温度 / 封装功率 / 当前核心频率）+ 逐核折叠区。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么主卡是"当前核心频率"而不是平均有效频率</b>：真机上 <c>Cores (Average Effective)</c>
/// 空载只有 185 MHz（APERF/MPERF 口径），把它当"频率"显示就是用户反馈的"有效频率读成 0.1 GHz"。
/// 用户问"现在跑多快"看的是最快的那个核，所以主卡取 <c>max(cpu.core.n.clock)</c>；
/// 没有逐核数据时退回 <c>cpu.clock.average</c>（平均请求频率），仍没有才是「读取中…」。
/// </para>
/// <para>
/// <b>为什么全页统一 GHz（B4-1，D2 用户裁决）</b>：原先主卡 GHz、表格 MHz 的分工被推翻——
/// 两个单位同屏需要心算换算（U-23）。逐核表用 2 位小数：5.21 GHz 保留抖动可见性，
/// 空闲核 0.19 GHz 在 1 位下会折成 0.2 GHz，负载抖动也就看不见了。
/// </para>
/// <para>
/// <b>为什么逐核区默认折叠</b>：逐核行数随核心数增长（24 核机型展开近两屏），
/// 而用户问"现在跑多快"的答案在主卡上。首屏 = 汇总主卡 + 折叠区（U-22），
/// 展开后的滚动交给 MainWindow 唯一的 <c>PageScroll</c>（不引入内滚），
/// 列名行由页面代码钉在卡片顶部（sticky，见 CpuPage.xaml.cs）。
/// </para>
/// <para>
/// <b>为什么按"已出现过的最大编号"展开行</b>：逐核 id 是稀疏出现的一一某几拍可能只报 4 个核。
/// 按本拍实际出现的编号建表会让行数每秒抖动（行会消失再出现），按最大值稳定展开则只增不减，
/// 缺数据的那行显示上一值并出「保留」小标（四态 <see cref="UiValueState.Retained"/>），不是删行。
/// 整帧中断（空帧）期间 <see cref="SensorPageViewModel.Apply"/> 不调用
/// <see cref="ShowSnapshot"/>，行既不刷新也不出标记——连接级静默沿用 Q12 既定豁免，
/// 「保留」只描述"单传感器缺线"，不把整次断连放大成 N 个告警。
/// </para>
/// </remarks>
public sealed class CpuViewModel : SensorPageViewModel
{
    /// <summary>逐核 id 的形状：<c>cpu.core.{n}.clock</c>。</summary>
    /// <remarks>
    /// <para>
    /// E2 起逐核有效频率（<c>cpu.core.{n}.clock.effective</c>）UI 不再消费（服务端照发），
    /// 正则只收请求频率——有效频率既不进表格也不参与最大值。
    /// </para>
    /// <para>
    /// 解析规则收敛在 <see cref="SensorIds.TryParseCoreClockIndex"/>（B4 审核 P2-5）：
    /// 趋势图要判同一件事，两处各写一份的结果是其中一份在畸形 id 上抛异常。
    /// </para>
    /// </remarks>
    private readonly SensorCardViewModel _load = new();
    private readonly SensorCardViewModel _temperature = new();

    // 占用率/温度趋势：120 拍容量（1 Hz 节拍 ≈ 2 分钟；改采样档位时只影响窗口长度）。
    private readonly TrendBuffer _loadTrend = new(120);
    private readonly TrendBuffer _temperatureTrend = new(120);
    private IReadOnlyList<double> _loadTrendValues = [];
    private IReadOnlyList<double> _temperatureTrendValues = [];

    private SteadyPowerSample? _lastSteady;
    private SensorSnapshot _lastValidFrame = SensorSnapshot.Empty;

    private string _powerText = UiValueText.Pending;
    private string _maxClockText = UiValueText.Pending;
    private IReadOnlyList<CpuCoreRow> _coreRows = [];
    private bool _isCoresExpanded;

    // 最近一次的有效值（MHz / W）：缺拍时沿用，避免主卡在负载抖动时闪回「读取中…」。
    private double? _lastPowerWatts;
    private double? _lastMaxCoreClock;

    // 已出现过的最大核心编号：只增不减，决定表格行数。
    private int _coreCount;

    /// <summary>构造。</summary>
    /// <param name="source">传感器快照数据源（1 s 节拍）。</param>
    public CpuViewModel(ISensorSnapshotSource source)
        : base(source)
    {
        ToggleCoresCommand = new DelegateCommand(() =>
        {
            IsCoresExpanded = !IsCoresExpanded;
            return Task.CompletedTask;
        });
    }

    /// <summary>CPU 完整型号（注册表原文：不清洗、不截断）。</summary>
    /// <remarks>
    /// 2026-12-02 用户要求：只显示名字，不加线程数——
    /// <c>AMD Ryzen AI 9 HX 370 w/ Radeon 890M</c> 这类原文后半段对判断机型有意义。
    /// </remarks>
    public string CpuModelText { get; } = ReadCpuModel();

    private static string ReadCpuModel()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? string.Empty;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return string.Empty;
        }
    }

    /// <summary>占用率卡片。</summary>
    public SensorCardViewModel Load => _load;

    /// <summary>封装温度卡片。</summary>
    public SensorCardViewModel Temperature => _temperature;

    /// <summary>占用率趋势快照（旧 → 新；缺拍是 <see cref="double.NaN"/>，图上断开）。</summary>
    /// <remarks>每次都是新数组：引用不变时 <c>TrendChart</c> 不会重绘。</remarks>
    public IReadOnlyList<double> LoadTrend
    {
        get => _loadTrendValues;
        private set => SetProperty(ref _loadTrendValues, value);
    }

    /// <summary>封装温度趋势快照（旧 → 新；缺拍是 <see cref="double.NaN"/>，图上断开）。</summary>
    public IReadOnlyList<double> TemperatureTrend
    {
        get => _temperatureTrendValues;
        private set => SetProperty(ref _temperatureTrendValues, value);
    }

    /// <summary>封装功率（SMU 直读优先，回退 LHM）。</summary>
    public string PowerText
    {
        get => _powerText;
        private set => SetProperty(ref _powerText, value);
    }

    /// <summary>当前核心频率（逐核请求频率的最大值，GHz）。</summary>
    public string MaxClockText
    {
        get => _maxClockText;
        private set => SetProperty(ref _maxClockText, value);
    }

    /// <summary>逐核表格行（编号升序；本机没有逐核数据时为空集合，页面整表收起）。</summary>
    public IReadOnlyList<CpuCoreRow> CoreRows
    {
        get => _coreRows;
        private set
        {
            // 每秒重建一次列表会让滚动位置与选中项每秒丢失；内容没变就不通知。
            if (_coreRows.SequenceEqual(value))
            {
                return;
            }

            _coreRows = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCoreRows));
        }
    }

    /// <summary>是否有逐核数据（没有时折叠区给一句空态说明，展开按钮不可用）。</summary>
    public bool HasCoreRows => _coreRows.Count > 0;

    /// <summary>逐核折叠区是否展开（默认收起：首屏留给汇总主卡，U-22）。</summary>
    /// <remarks>展开/收起两个文案在 XAML 里用可见性互斥（同 SettingsPage 的「高级」区），
    /// 文案走字典，切语言时绑定自己重算，视图模型不出文案。</remarks>
    public bool IsCoresExpanded
    {
        get => _isCoresExpanded;
        private set => SetProperty(ref _isCoresExpanded, value);
    }

    /// <summary>切换逐核折叠区（折叠头按钮的命令）。</summary>
    public DelegateCommand ToggleCoresCommand { get; }

    /// <inheritdoc />
    protected override void ShowSnapshot(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        _lastValidFrame = snapshot;

        ObserveCard(_load, snapshot, SensorIds.CpuLoadTotal, value => SensorValueText.Number(value, Units.Percent, 0));

        // 趋势与卡片同源同拍：卡片显示"保留"的那一拍，折线在这里断开（不沿用旧值）。
        _loadTrend.Add(FiniteOrGap(snapshot.Value(SensorIds.CpuLoadTotal)));
        LoadTrend = _loadTrend.Snapshot();
        _temperatureTrend.Add(FiniteOrGap(snapshot.Value(SensorIds.CpuTemperaturePackage)));
        TemperatureTrend = _temperatureTrend.Snapshot();
        ObserveCard(
            _temperature,
            snapshot,
            SensorIds.CpuTemperaturePackage,
            value => SensorValueText.Number(value, Units.Celsius, 0));


        ApplyPower();
        UpdateCores(snapshot);
    }

    /// <summary>
    /// SMU 稳态功耗这一拍的结果（独立 5 s 节拍；由窗口计时器调用）。
    /// </summary>
    /// <remarks>
    /// 只更新功率显示，不碰温度/占用卡片：两条节拍各自的失败互不污染。
    /// 取数失败时保留上一个稳态值（5 s 节拍下的单次失败不构成"SMU 没有了"），
    /// 连续失败自然被下一次成功覆盖。
    /// </remarks>
    /// <param name="result">稳态功耗取数结论。</param>
    public void ApplySteadyPower(UiReadResult<SteadyPowerSample> result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.IsOk && result.Value is { } sample)
        {
            _lastSteady = sample;
        }

        ApplyPower();
    }

    private void ApplyPower()
    {
        // SMU 直读优先；没有就用 LHM 包功耗。两路都没有 → 读取中…（绝不落 0 W）。
        var watts = _lastSteady?.Watts ?? _lastValidFrame.Value(SensorIds.CpuPowerPackage);
        if (watts is { } value)
        {
            _lastPowerWatts = value;
        }

        PowerText = _lastPowerWatts is { } latest
            ? SensorValueText.Number(latest, Units.Watt, 1)
            : UiValueText.Pending;
    }

    /// <summary>收集逐核 id，更新当前核心频率与表格行。</summary>
    private void UpdateCores(SensorSnapshot snapshot)
    {
        var maxIndex = 0;
        double? maxClock = null;

        foreach (var reading in snapshot.Readings)
        {
            if (!SensorIds.TryParseCoreClockIndex(reading.Id, out var index))
            {
                continue;
            }

            maxIndex = Math.Max(maxIndex, index);

            if (UsableValue(reading) is { } value)
            {
                // 主卡取"最快的那颗核"；逐核有效频率已不消费（E2），不参与最大值。
                maxClock = Math.Max(maxClock ?? value, value);
            }
        }

        // 本拍完全没有逐核数据时才回退平均频率；有逐核数据却个别核缺值时，最大值由已有核决定。
        if (maxClock is null)
        {
            maxClock = snapshot.Value(SensorIds.CpuClockAverage);
        }

        if (maxClock is { } clock)
        {
            _lastMaxCoreClock = clock;
        }

        MaxClockText = _lastMaxCoreClock is { } top
            ? SensorValueText.Gigahertz(top)
            : UiValueText.Pending;

        _coreCount = Math.Max(_coreCount, maxIndex);
        if (_coreCount == 0)
        {
            CoreRows = [];
            return;
        }

        var rows = new CpuCoreRow[_coreCount];
        for (var i = 1; i <= _coreCount; i++)
        {
            // 频率文本与「保留」小标来自同一次四态观察（ObserveSample 的注释讲了为什么不能分开调用）。
            // 单位是 GHz 2 位（D2 全 GHz 裁决，类注释有 why）。
            var coreClock = ObserveSample(snapshot, SensorIds.CpuCoreClock(i));
            rows[i - 1] = new CpuCoreRow(
                i,
                TextOf(coreClock, value => SensorValueText.Gigahertz(value, 2)),
                ObserveText(snapshot, SensorIds.CpuCorePower(i), value => SensorValueText.Number(value, Units.Watt, 1)),
                coreClock.State == UiValueState.Retained);
        }

        CoreRows = rows;
    }

    /// <summary>把"没有数值"统一折成 <see cref="double.NaN"/>（趋势图据此断线）。</summary>
    private static double FiniteOrGap(double? value) =>
        value is { } number && double.IsFinite(number) ? number : double.NaN;

    /// <summary>一条读数的可用数值：状态必须 Supported，且值有限（NaN/±Infinity 当无值）。</summary>
    private static double? UsableValue(ReadingDto reading) =>
        reading.State == CapabilityState.Supported
        && reading.Value is { } value
        && double.IsFinite(value)
            ? value
            : null;
}

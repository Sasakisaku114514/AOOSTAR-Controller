using System.Globalization;
using AOOSTAR.Application.Protocol;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.Infrastructure.Storage;
using AOOSTAR.UI.Services.Ipc;
using AOOSTAR.UI.Services.Localization;
using AOOSTAR.UI.Views.Controls;

namespace AOOSTAR.UI.ViewModels;

/// <summary>一块盘的"协议没有该字段"的入口（B4-2，D4 裁决：入口灰 + 「暂不支持」）。</summary>
/// <param name="Label">入口名（SMART 健康 / 接口 / 固件）。</param>
/// <param name="StateText">状态标注（当前恒为「暂不支持」）。</param>
/// <param name="IsEnabled">是否可点（当前恒 <c>false</c>：点了也没有数据可给）。</param>
/// <remarks>
/// <b>为什么要建成数据而不是三行写死的 XAML</b>：协议里确实没有这三个字段（<c>StorageDto</c> 无 SMART），
/// 但"将来补上数据源就显示"这件事必须只有一个落点。做成一条记录 + 一个列表，
/// 补数据源时改的是构造这三项的地方，页面一个字都不用动。
/// </remarks>
public sealed record StorageCapabilityEntry(string Label, string StateText, bool IsEnabled)
{
    /// <summary>列表行不该把整条记录喂给 UI Automation（同 <see cref="GpuAdapterItemView"/>）。</summary>
    public override string ToString() => Label;
}

/// <summary>一个存储分区的展示行。</summary>
/// <param name="Index">服务端通道号（<c>storage.*.N</c> 的 N）。</param>
/// <param name="Name">显示名（服务端不提供卷标，因此只用序号，不编造盘符）。</param>
/// <param name="ModelText">硬盘型号（读数自带的硬件名）；缺失时为「—」。</param>
/// <param name="TotalText">总容量（GB，1 位小数）。</param>
/// <param name="FreeText">剩余容量（GB，1 位小数）。</param>
/// <param name="UsedText">已用容量（GB，1 位小数；由总容量 − 剩余推出，见 <see cref="StorageViewModel"/>）。</param>
/// <param name="CapacityDetailText">一行读完的容量语义（已用 / 总 / 剩，各带单位）。</param>
/// <param name="HasUsage">两侧容量是否都在（false 时不出进度条，也不编造百分比）。</param>
/// <param name="UsedPercent">已用百分比（0–100；供进度条，<b>不解析文本</b>）。</param>
/// <param name="ReadText">读速率（MB/s）。</param>
/// <param name="WriteText">写速率（MB/s）。</param>
/// <param name="TemperatureText">温度（°C）。</param>
/// <param name="TemperatureCelsius">温度原始值（无读数时 <c>null</c>；与 <paramref name="TemperatureText"/> 同源）。</param>
/// <param name="TemperatureSeverity">温度严重度（&gt;75 Warn、&gt;85 Danger，复用总览口径）。</param>
/// <param name="Key">选中用的稳定键（= 通道序号）。</param>
/// <param name="HasSmart">
/// 这块盘是否"有 SMART"（描述符层事实）；<b>不代表</b>扩展字段读到了——后者由
/// <see cref="StorageViewModel.DetailErrorKey"/> 独立表达（SDS §4 N1 的正交两态）。
/// </param>
/// <param name="SmartText">
/// SMART 健康的一句话结论（未读到时按探测结局给"未读取到/需要管理员权限"；
/// 详情读取期间为「…」，读到后以 CDI 结论为准）。
/// </param>
    /// <param name="InterfaceText">接口（NVMe/SATA/USB/其它；读不到显「—」）。</param>
    /// <param name="FirmwareText">固件版本；取不到显「—」。</param>
    /// <param name="SerialText">序列号；取不到显「—」。</param>
    /// <param name="PowerCyclesText">通电次数（带单位）。</param>
    /// <param name="PowerHoursText">通电时间（带单位）。</param>
    /// <param name="HostReadText">主机累计读取（GB/TB）。</param>
    /// <param name="HealthSeverity">健康灯颜色：SMART/厂商结论映射（警告→黄、损坏→红、其余中性）。</param>
/// <param name="ReadLabelText">「读」行标签（VM 本地化器渲染；见 2026-11-26 DataTemplate 标签改版说明）。</param>
/// <param name="WriteLabelText">「写」行标签。</param>
/// <param name="TemperatureLabelText">「温度」行标签。</param>
/// <param name="HealthLabelText">「健康」行标签。</param>
/// <param name="DetailLabelText">详情按钮文案。</param>
/// <param name="HostWrittenText">主机累计写入（GB/TB）。</param>
public sealed record StoragePartitionView(
    int Index,
    string Name,
    string ModelText,
    string TotalText,
    string FreeText,
    string UsedText,
    string CapacityDetailText,
    bool HasUsage,
    double UsedPercent,
    string ReadText,
    string WriteText,
    string TemperatureText,
    double? TemperatureCelsius,
    StatusSeverity TemperatureSeverity,
    string Key,
    bool HasSmart,
    string? SmartText,
    string InterfaceText,
    string FirmwareText,
    string SerialText,
    string PowerCyclesText,
    string UnsafeShutdownsText,
    string MediaErrorsText,
    string PowerHoursText,
    string HostReadText,
    string HostWrittenText,
    StatusSeverity HealthSeverity,
    string ReadLabelText,
    string WriteLabelText,
    string TemperatureLabelText,
    string HealthLabelText,
    string DetailLabelText,
    string? LifeText = null,
    string? LifeLabelText = null)
{
    /// <summary>同 <see cref="GpuAdapterItemView.ToString"/>：只把盘名给 UI Automation。</summary>
    public override string ToString() => Name;

    /// <summary>
    /// 健康列的值：有寿命百分比就显示它，否则退回 SMART 结论（健康 / 警告 / 未读取到）。
    /// </summary>
    /// <remarks>
    /// 2026-11-27 用户裁决："健康 / 什么健康"两行同词等于没信息；能算就写成"寿命 99 %"。
    /// 拿不到寿命（非 NVMe、健康日志读失败）时才退回结论文案——那条红线的语义不能丢：
    /// 健康度只认 SMART/厂商结论，不用温度推算。
    /// </remarks>
    /// <summary>当前链路速率（CDI「传输模式」原文；读不到显「—」）。</summary>
    /// <remarks>
    /// 2026-12-01 用户要求：详情卡显示"接口速率"。数据来自 CDI 的「传输模式」
    /// （如 <c>PCIe 4.0 x4 | PCIe 4.0 x4</c>），不是从 <see cref="InterfaceText"/> 猜的。
    /// 做成 init 属性而不是位置参数：这条记录已有 30+ 个位置参数，再插一个会波及全部夹具。
    /// 2026-12-03：USB 桥接盘上 CDI 报的是 NVMe 协议链路，不是 USB 物理速率——
    /// 为避免把 PCIe 链路冒充接口速率，USB 盘由 ShowTransferMode=false 整行隐藏。
    /// </remarks>
    public string TransferModeText { get; init; } = "—";

    /// <summary>是否显示「接口速率」行：USB 盘隐藏（CDI 的 PCIe 链路 ≠ USB 物理速率）。</summary>
    public bool ShowTransferMode { get; init; } = true;

    public string HealthCardText => LifeText ?? SmartText ?? string.Empty;

    /// <summary>健康列的标签：能给出寿命时标签跟着变「寿命」，否则仍是「健康」。</summary>
    public string HealthCardLabelText => LifeLabelText ?? HealthLabelText;
}

/// <summary>
/// 存储页：各分区容量（已用/总/剩 + 占用条）+ 读/写两列 + 温度 + 三个灰掉的入口。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么按容量通道分组而不是按 id 排序</b>：服务端按 <c>storage.*.N</c> 的 N 对齐同一块盘的
/// 容量/剩余/速率/温度。分开遍历会出现"容量来自 0 号盘、温度来自 1 号盘"的错位行，
/// 而那种错在界面上完全看不出来。
/// </para>
/// <para>
/// <b>为什么不显示盘符</b>：服务端只给序号，没有卷标。用 <c>C:</c> 之类的猜测会在多分区
/// 机器上把两块盘的名字对调——宁可用"存储 0"，也不编。
/// </para>
/// <para>
/// <b>V0.07 四态</b>：每个单元格走 <see cref="SensorPageViewModel.ObserveText"/>，
/// 于是"这一拍没读到"显示上一值、"本机没有这个传感器"显示「本机型不支持」、
/// 首帧之前显示「读取中…」——<c>--</c> 在这张表里彻底消失（它既不像读数也不像结论）。
/// </para>
/// <para>
/// <b>已用容量是算出来的（B4-2，U-31）</b>：协议只发总容量与剩余，已用 = 总 − 剩。
/// 两侧各走一次四态观察：<b>任一侧本拍缺值就用它的保留值</b>，因此单拍缺数据不会让
/// 「已用」跳成 <c>--</c>（那是这一秒的抖动，不是盘变了）。只有真的没有值（Pending /
/// Unsupported）才算不出来——这时不出进度条、不写 0 GB，改说"总 …（剩 …）"。
/// </para>
/// <para>
/// <b>温度严重度复用总览口径</b>（U-32，P3-1 裁决）：&gt;75 Warn、&gt;85 Danger，85 与
/// <c>PowerPreset.UpshiftTemperatureLimitC</c> 同源。存一份本页自己的阈值表，界面与功率闸
/// 迟早会在某次调参后各说一套，而那种不一致没有任何运行期信号。
/// </para>
/// <para>
/// <b>详情卡的两层 SMART</b>（SDS 2026-11-23-cdi-embed-sds_v0.3 §4）：描述符层来自本机 IOCTL
/// （无权限也能给接口/固件），扩展层来自服务端 <c>smart.detail</c>（内置 CrystalDiskInfo）。
/// 点开详情时卡壳<b>立即打开</b>、卡内字段区先显示「…」，扩展结果到达后<b>一次性覆盖</b>并写入
/// 按盘缓存——<b>必须缓存</b>：<see cref="ShowSnapshot"/> 每秒重建行，只改行对象的值一秒后就没了。
/// 失败与"有 SMART"是两个正交状态：<see cref="HasSmart"/> 不受扩展读取影响。
/// </para>
/// </remarks>
public sealed class StorageViewModel : SensorPageViewModel
{
    private readonly ILocalizer? _localizer;

    // 可注入的 SMART 数据源：生产用真实 IOCTL（StorageSmartProbeSource），
    // 用例注入假源——否则每次跑用例都会去开物理盘句柄（慢、依赖机器、可能无权限）。
    private readonly IStorageSmartSource _smartSource;

    // 详情卡的完整 SMART（内置 CDI，经服务端 smart.detail）。null = 本版本未接线：
    // 详情卡只显示描述符层字段，行为与本次改造之前完全一致（既有用例因此零改动）。
    private readonly ISmartDetailClient? _smartDetail;

    // 落盘的 SMART 详情（2026-11-30 用户要求）：冷启动先用上次读到的值渲染，
    // 用户点开时再后台静默刷新一次。null = 不启用（纯逻辑用例默认走这条，行为与改造前一致）。
    private readonly ISmartDetailCacheStore? _smartCacheStore;
    private IReadOnlyDictionary<string, SmartDetailData> _persisted =
        new Dictionary<string, SmartDetailData>(StringComparer.Ordinal);

    // 哪些行是"从磁盘恢复"的（这些行的详情在选中时值得后台刷一次），以及本会话已刷过的。
    private readonly HashSet<string> _persistedSeeded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _silentRefreshed = new(StringComparer.Ordinal);
    // 刷新成功前一直算"上次读数"——发请求不等于拿到新值。
    private readonly HashSet<string> _refreshedKeys = new(StringComparer.Ordinal);

    // 按盘缓存 CDI 结果（key = 分区 Key）。**必须缓存**：ShowSnapshot 每秒重建行，
    // 只把值写进某一行对象的话，下一秒就被新的（无 CDI 值的）行替换——SDS §4 明确要求。
    private readonly Dictionary<string, SmartDetailData> _detailCache = new(StringComparer.Ordinal);

    // 当前详情请求的落点（用例可 await；生产不读）。
    private Task _detailTask = Task.CompletedTask;

    // 每次选择 / 清空 / 重试都递增。A→B→A 时仅第三代可以写缓存和 UI，避免第一代迟到响应
    // 覆盖已经重新打开的 A 盘（只比较 SelectedKey 会漏掉这种回切）。
    private long _detailGeneration;
    private long _topologyGeneration;
    private string? _layout;
    private bool _probing;
    private readonly HashSet<string> _ambiguous = new(StringComparer.OrdinalIgnoreCase);

    private void RefreshTopology(SensorSnapshot snapshot)
    {
        var current = snapshot.Indexed(SensorIds.StorageCapacityTotalPrefix)
            .Select(x => (x.Index, Model: snapshot.HardwareOf(x.Id)))
            .OrderBy(x => x.Index).ToArray();
        var layout = string.Join("|", current.Select(x => $"{x.Index}:{x.Model}"));
        if (_layout == layout) return;
        _layout = layout;
        _ambiguous.Clear();
        foreach (var group in current.GroupBy(x => SmartDetailCacheKeys.Normalize(x.Model)))
            if (group.Key is { } model && group.Count() > 1) _ambiguous.Add(model);
        _smartCacheAt = DateTimeOffset.MinValue;
        _smartCache = [];
        InvalidateDetails();
    }

    private void InvalidateDetails()
    {
        ++_topologyGeneration;
        Interlocked.Increment(ref _detailGeneration);
        _detailCache.Clear();
        _warmupTried.Clear();
        _silentRefreshed.Clear();
        _refreshedKeys.Clear();
        _persistedSeeded.Clear();
        _selectedKey = null;
        DetailLoading = false;
        DetailErrorKey = null;
        ResetSmartAttr();
        ResetSamples();
        RaiseSelectionChanged();
    }

    private async Task ProbeAsync(long generation)
    {
        _probing = true;
        try
        {
            var next = await Task.Run(_smartSource.ReadAll).ConfigureAwait(true);
            if (generation != _topologyGeneration) return;
            if (_smartCacheAt != DateTimeOffset.MinValue &&
                !_smartCache.Select(x => (x.Info?.Index, x.Info?.Model, x.Info?.SerialNumber))
                    .SequenceEqual(next.Select(x => (x.Info?.Index, x.Info?.Model, x.Info?.SerialNumber))))
                InvalidateDetails();
            _smartCache = next;
            _nativeMerged.Clear();
            _smartCacheAt = DateTimeOffset.UtcNow;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _smartCacheAt = DateTimeOffset.UtcNow;
            UiLog.Write("storage.probe", ex.GetType().Name);
        }
        finally { _probing = false; }
        ReapplySnapshot();
    }

    // 最近一帧快照：详情状态（加载 / 失败 / 成功）变化时要立刻重画字段区，
    // 不能等下一次 1 s 采样（否则加载态与最终态最多差一拍，截图口径也会飘）。
    private SensorSnapshot? _lastSnapshot;

    private IReadOnlyList<StoragePartitionView> _partitions = [];

    // SMART 是本地只读查询，但每块盘要开句柄 + 两三次 IOCTL；页面 1 s 刷一次，
    // 不节流等于每秒对每块盘做一次设备查询。缓存 10 s：SMART 的变化粒度本来就是小时级。
    private static readonly TimeSpan SmartCacheTtl = TimeSpan.FromSeconds(10);
    private IReadOnlyList<StorageSmartReport> _smartCache = [];
    private readonly HashSet<string> _nativeMerged = new(StringComparer.Ordinal);
    private DateTimeOffset _smartCacheAt = DateTimeOffset.MinValue;

    /// <summary>构造。</summary>
    /// <param name="source">传感器快照数据源（1 s 节拍）。</param>
    /// <param name="localizer">
    /// 文案来源；<c>null</c> = 有 WPF 宿主时取字典，没有（纯逻辑用例）时回落到键名
    /// （与 <see cref="GpuViewModel"/> 同一口径：注入优先，避免用例之间串台）。
    /// </param>
    /// <param name="smartSource">描述符层 SMART 探测源（本地只读）。</param>
    /// <param name="smartDetail">
    /// 详情卡的完整 SMART 数据源（<c>smart.detail</c>）。<c>null</c> = 本版本未接线：
    /// 点开详情时只显示描述符层字段，不发任何扩展请求（与改造前行为一致）。
    /// </param>
    public StorageViewModel(
        ISensorSnapshotSource source,
        ILocalizer? localizer = null,
        IStorageSmartSource? smartSource = null,
        ISmartDetailClient? smartDetail = null,
        ISmartDetailCacheStore? smartCacheStore = null)
        : base(source)
    {
        _localizer = localizer;
        _smartSource = smartSource ?? new StorageSmartProbeSource();
        _smartDetail = smartDetail;
        _smartCacheStore = smartCacheStore;
        if (smartCacheStore is not null)
        {
            _persisted = smartCacheStore.Load();
        }

        SelectPartitionCommand = new ParameterDelegateCommand(SelectPartition, _ => Partitions.Count > 0);
        ClearSelectionCommand = new DelegateCommand(() =>
        {
            ClearSelection();
            return Task.CompletedTask;
        });
        RetrySmartDetailCommand = new DelegateCommand(
            RetryDetailAsync,
            canExecute: () => _selectedKey is not null && !_detailLoading &&
                (_detailErrorKey is not null || (_smartDetail != null && _smartSource is StorageSmartProbeSource)));
        ToggleSmartAttrCommand = new DelegateCommand(() =>
        {
            // 纯状态翻转（无 IO，同步完成）：折叠头整行绑定本命令（SDS 2026-11-24-smart-attr-table §4）。
            SmartAttrOpen = !SmartAttrOpen;
            return Task.CompletedTask;
        });
        ToggleSmartInfoCommand = new DelegateCommand(() =>
        {
            // 同属性表：纯状态翻转，无 IO。默认折叠 = 详情卡先露出容量/读写/温度/健康四件事，
            // 接口/固件/序列号/寿命这些排障信息想看再展开（2026-11-27 用户裁决）。
            SmartInfoOpen = !SmartInfoOpen;
            return Task.CompletedTask;
        });
    }

    /// <summary>分区列表（没有数据时为空集合，页面显示空态而非空行）。</summary>
    public IReadOnlyList<StoragePartitionView> Partitions
    {
        get => _partitions;
        private set
        {
            if (SetProperty(ref _partitions, value))
            {
                OnPropertyChanged(nameof(HasPartitions));

                // SelectedPartition 由 _partitions 现查：每秒重建行之后必须重新通知，
                // 否则详情卡会一直显示"打开详情那一刻"的旧行（CDI 值永远刷不上去）。
                OnPropertyChanged(nameof(SelectedPartition));
                OnPropertyChanged(nameof(DetailTemperatureText));
                OnPropertyChanged(nameof(DetailTemperatureSeverity));
                RaiseDetailIdentityChanged();
            }
        }
    }

    /// <summary>是否有可显示的分区（无分区时页面给一句空态，而不是一片空白）。</summary>
    public bool HasPartitions => _partitions.Count > 0;

    /// <inheritdoc />
    protected override void ShowSnapshot(SensorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _lastSnapshot = snapshot;
        RefreshTopology(snapshot);

        var partitions = new List<StoragePartitionView>();
        foreach (var (index, id) in snapshot.Indexed(SensorIds.StorageCapacityTotalPrefix))
        {
            var suffix = "." + index.ToString(CultureInfo.InvariantCulture);
            var key = index.ToString(CultureInfo.InvariantCulture);

            // 型号取容量通道读数自带的 Hardware 名：同一条读数既是容量值的来源、也是这块盘的
            // 身份，按 id 取不会与其它列错盘。旧服务端/虚拟设备可能不带 → 显示「—」占位，
            // 与总览页的空串回退同理：型号是"没有"，不是"零"。
            var model = snapshot.HardwareOf(id) ?? "—";
            var smartReport = SmartFor(model);
            var detail = _detailCache.GetValueOrDefault(key);
            // A live, unambiguous native page supersedes a saved or stale detail report.
            if (_smartSource is StorageSmartProbeSource && smartReport is { Info: { } native, Attributes.Length: > 0 }
                && !_probing && !(_selectedKey == key && _detailLoading)
                && _nativeMerged.Add(key) && NativeSmartDetail.Match(_smartCache, native.SerialNumber, native.Model).Data is { } fresh)
            {
                if (detail?.Attributes != fresh.Attributes)
                {
                    _detailCache[key] = detail = fresh;
                    _persistedSeeded.Remove(key);
                    if (_selectedKey == key)
                    {
                        DetailAttributes = fresh.Attributes;
                        DetailErrorKey = null;
                    }
                }
            }
            if (detail is null && _smartCacheStore is not null && !_probing && !_ambiguous.Contains(SmartDetailCacheKeys.Normalize(model) ?? ""))
            {
                // 落盘缓存命中：直接当已有值渲染。用户看到的是上次的读数（健康/寿命/属性表），
                // 而不是转圈；真正的新鲜度由选中时的静默刷新补上。
                var cached = FindPersisted(smartReport?.Info?.SerialNumber, model, index);
                if (cached is not null)
                {
                    _detailCache[key] = cached;
                    _persistedSeeded.Add(key);
                    detail = cached;
                }
            }

            var smart = MergeSmart(smartReport?.Info, detail);

            // CDI 成功时它是结论层事实（N1：HasSmart 只表示"有 SMART"，与扩展可读性正交）。
            var hasSmart = detail is not null || smart is { Health: not SmartHealthKind.Unknown };

            // 详情卡打开期间（加载中 / 失败）扩展字段区不显示任何中间数据：
            // 加载中逐字段「…」，失败后逐字段「—」（失败本身由错误行 + 重试按钮承担）。
            var isSelected = string.Equals(key, _selectedKey, StringComparison.Ordinal);
            var masked = isSelected && (_detailLoading || _detailErrorKey is not null);
            var loading = isSelected && _detailLoading;

            // 容量两侧各观察一次：四态结论（含保留值）是"已用"的唯一来源，
            // 不能一处用 ObserveText、另一处直接 snapshot.Value（那会让文本与条不同源）。
            var totalSample = ObserveSample(snapshot, id);
            var freeSample = ObserveSample(snapshot, SensorIds.StorageCapacityFreePrefix + suffix);
            var temperatureSample = ObserveSample(snapshot, SensorIds.StorageTemperaturePrefix + suffix);

            var total = totalSample.Value;
            var free = freeSample.Value;
            var used = UsedMegabytes(total, free);
            var percent = used is { } usedMb && total is { } totalMb && totalMb > 0
                ? Math.Clamp(usedMb / totalMb * 100d, 0d, 100d)
                : 0d;

            var totalText = TextOf(totalSample, value => SensorValueText.Gigabytes(value));
            var freeText = TextOf(freeSample, value => SensorValueText.Gigabytes(value));
            var usedText = UsedText(used, totalSample.State, freeSample.State);

            // SMART 结论行：加载中同样让位给「…」（解释由卡内的加载行承担），失败时保留
            // 描述符层结论（"有 SMART"与"扩展读取不可用"是两个正交状态，不得互相覆盖）。
            var smartText = loading
                ? "…"
                : SmartTextFor(smartReport, smart, fromDetail: detail is not null);

            // 健康灯的严重度：严格按 SMART/厂商结论映射（方案 §06：禁止用温度推算健康）。
            // Unknown/未读到 → Normal（中性灰点，文案自己会说"未读取到"）。
            var healthSeverity = smart?.Health switch
            {
                SmartHealthKind.Warning => StatusSeverity.Warn,
                SmartHealthKind.Bad => StatusSeverity.Danger,
                _ => StatusSeverity.Normal,
            };

            // 健康列优先给"剩余寿命百分比"（2026-11-27 用户裁决）：原来标签「健康」+ 值「健康」
            // 是同词重复、零信息量。拿不到寿命（非 NVMe / 健康日志读失败 / 加载中）才退回结论文案。
            string? lifeText = null;
            string? lifeLabelText = null;
            if (!loading && smart?.PercentageUsed is { } usedPercent and >= 0)
            {
                lifeText = SensorValueText.Number(Math.Max(0, 100 - usedPercent), Units.Percent, 0);
                lifeLabelText = Text("S.Storage.Smart.LifeLabel");
            }

            var partition = new StoragePartitionView(
                index,
                // 分区名不是常量：en 界面上"存储 0"是中文残留（审核 F 顺带发现，M11 收尾键化）。
                Text("S.Storage.Partition.Name", ("index", index)),
                model,
                totalText,
                freeText,
                usedText,
                DescribeCapacity(used, total, free, totalText, freeText),
                used is not null,
                percent,
                ObserveText(
                    snapshot,
                    SensorIds.StorageThroughputReadPrefix + suffix,
                    value => SensorValueText.Number(value, Units.MegabytesPerSecond, 1)),
                ObserveText(
                    snapshot,
                    SensorIds.StorageThroughputWritePrefix + suffix,
                    value => SensorValueText.Number(value, Units.MegabytesPerSecond, 1)),
                TextOf(temperatureSample, value => SensorValueText.Number(value, Units.Celsius, 0)),
                temperatureSample.Value,
                OverviewViewModel.SeverityForTemperature(temperatureSample.Value),
                key,
                hasSmart,
                smartText,
                SlotDescriptor(InterfaceText(smart), loading),
                SlotDescriptor(smart?.Firmware ?? "—", loading),
                SlotDescriptor(smart?.SerialNumber ?? "—", loading),
                Slot(CountText(smart?.PowerCycles, "S.Storage.Smart.CyclesValue"), masked, loading),
                Slot(CountText(smart?.UnsafeShutdowns, "S.Storage.Smart.CyclesValue"), masked, loading),
                // 介质/数据完整性错误是"错误次数"，用"次"（CyclesValue）——借用通电时间的
                // "小时"单位会出现"0 小时"这种错误语义（2026-11-23 真机实拍发现）。
                Slot(CountText(smart?.MediaErrors, "S.Storage.Smart.CyclesValue"), masked, loading),
                Slot(CountText(smart?.PowerOnHours, "S.Storage.Smart.HoursValue"), masked, loading),
                Slot(BytesText(smart?.HostReadBytes), masked, loading),
                Slot(BytesText(smart?.HostWrittenBytes), masked, loading),
                healthSeverity,
                // 行标签由 VM 出（2026-11-26）：ui:LocalizedText 在本页 DataTemplate 中
                // 绑定挂载失败渲染为空，改走 VM 自身的本地化器（语言启动前已定，B0-3）。
                Text("S.Storage.Read"),
                Text("S.Storage.Write"),
                Text("S.Storage.Temperature"),
                Text("S.Storage.Health"),
                Text("S.Gpu.Detail"),
                lifeText,
                lifeLabelText);
            // 2026-12-03：USB 桥接盘的 CDI「传输模式」是 NVMe 协议链路（如 PCIe 4.0 x4），
            // 不是 USB 物理速率；照搬会误导，故 USB 盘整行隐藏。内置 NVMe/SATA 保持原样。
            var showTransferMode = smart?.Bus != StorageBusKind.Usb;
            partitions.Add(partition with
            {
                TransferModeText = showTransferMode
                    ? SlotDescriptor(detail?.TransferMode ?? "—", loading)
                    : string.Empty,
                ShowTransferMode = showTransferMode,
            });
        }

        Partitions = partitions;

        // 生产环境由壳层打开预热（见 DetailWarmupEnabled）；用例不打开，于是调用次数断言不受影响。
        if (DetailWarmupEnabled && !_probing)
        {
            WarmupDetails();
        }
    }

    /// <summary>
    /// 是否在每次刷新后按盘预热 SMART 详情（生产 = <c>true</c>；用例默认 <c>false</c>）。
    /// </summary>
    /// <remarks>
    /// 卡片健康列的「剩余寿命百分比」只有 CDI 扩展读取才给得出；不预热就要等用户手动点开详情。
    /// 用例直接调 <c>Apply</c> 并按客户端调用次数断言，所以这里必须是一个显式开关而不是无条件行为。
    /// </remarks>
    public bool DetailWarmupEnabled { get; set; }

    /// <summary>
    /// 每块盘是否都拿到了寿命数据（无盘视为已就绪）。
    /// </summary>
    /// <remarks>
    /// 只给 uicap 取证用：卡片健康列改成「寿命 99 %」之后，第一帧拍到的是 CDI 还没回来的
    /// 回退文案，看不出改版效果。取证流程据此等一小会儿（有超时上限），而不是睡固定秒数。
    /// </remarks>
    public bool DetailsWarmed => Partitions.Count == 0 || Partitions.All(row => row.LifeText is not null);

    /// <summary>字段占位：掩蔽期加载中给「…」、失败后给「—」，其余情况原样。</summary>
    /// <remarks>
    /// <b>为什么不是留空</b>：空白既像"这块盘没有这个字段"也像"界面坏了"；「…」与「—」
    /// 分别是"正在读"与"读不到"的既有约定（列表页四态同款）。
    /// </remarks>
    private static string Slot(string value, bool masked, bool loading) =>
        !masked ? value : loading ? "…" : "—";

    /// <summary>
    /// 描述符层字段的三态占位：加载期「…」（不显示中间态），扩展读取失败后**显示描述符原值**
    /// （那是盘的真实信息，不得被 CDI 失败掩掉——评审意见 5「失败掩蔽越界」）。
    /// </summary>
    private static string SlotDescriptor(string value, bool loading) =>
        loading ? "…" : value;

    /// <summary>
    /// 已用容量（MB）= 总 − 剩余；两侧任一缺值（或总量非正）时返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么用四态结论而不是本拍原始值</b>：本拍缺键时四态给的是上一拍的保留值，
    /// "已用"因此在一秒节拍的单传感器抖动里保持稳定；用原始值会让它每缺一次就跳成 <c>--</c>，
    /// 而盘容量一秒内根本不会变。
    /// </para>
    /// <para>
    /// <b>为什么夹到 [0, total]</b>：剩余 > 总容量是服务端读数错误的可能形态（跨文件系统统计、
    /// 保留块口径不同）。夹紧后进度条不会画出负宽度，而"已用 0"至少是这句话里唯一不荒谬的结论；
    /// 不夹的话要么抛（宽度<0 不会抛，只会画错），要么让数字与条不一致。
    /// </para>
    /// </remarks>
    private static double? UsedMegabytes(double? total, double? free)
    {
        if (total is not { } totalMb || !double.IsFinite(totalMb) || totalMb <= 0
            || free is not { } freeMb || !double.IsFinite(freeMb))
        {
            return null;
        }

        return Math.Clamp(totalMb - freeMb, 0d, totalMb);
    }

    /// <summary>已用容量的文本；算不出来时按两侧的四态说"还没读到"或"本机型没有"。</summary>
    /// <remarks>
    /// <b>为什么不是 <c>--</c></b>：整页约定 <c>--</c> 不出现（它既不像读数也不像结论）。
    /// 已用由两侧容量推出，任一侧从未给过值就该说"读取中…"；连续多帧都没有这个传感器才说
    /// 「本机型不支持」——两者都是结论，只是下一步动作不同（等 / 换台机器）。
    /// </remarks>
    private static string UsedText(double? used, UiValueState totalState, UiValueState freeState)
    {
        if (used is { } value)
        {
            return SensorValueText.Gigabytes(value);
        }

        return totalState == UiValueState.Unsupported || freeState == UiValueState.Unsupported
            ? SensorValueText.Unsupported
            : UiValueText.Pending;
    }

    /// <summary>一行读完的容量语义（U-31：只写「剩余 X / Y」时读不出哪边是总量）。</summary>
    private string DescribeCapacity(
        double? usedMb,
        double? totalMb,
        double? freeMb,
        string totalText,
        string freeText)
    {
        if (usedMb is { } used && totalMb is { } total && freeMb is { } free)
        {
            return Text(
                "S.Storage.Capacity",
                ("used", SensorValueText.Gigabytes(used)),
                ("total", SensorValueText.Gigabytes(total)),
                ("free", SensorValueText.Gigabytes(free)));
        }

        // 算不出已用时不编 0：只报两侧各自的状态（可能是「读取中…」/「本机型不支持」）。
        return Text("S.Storage.Capacity.Partial", ("total", totalText), ("free", freeText));
    }

    /// <summary>SMART 健康的一句话结论；读不到返回 <c>null</c>（详情页显示"未读取到"）。</summary>
    private string? HealthText(StorageSmartInfo? smart) => smart?.Health switch
    {
        SmartHealthKind.Ok => smart.PercentageUsed is { } used
            ? Text("S.Storage.Smart.OkWithUsage", ("used", used.ToString(CultureInfo.InvariantCulture)))
            : Text("S.Storage.Smart.Ok"),
        SmartHealthKind.Warning => smart.PercentageUsed is { } warned
            ? Text("S.Storage.Smart.WarningWithUsage", ("used", warned.ToString(CultureInfo.InvariantCulture)))
            : Text("S.Storage.Smart.Warning"),
        SmartHealthKind.Bad => Text("S.Storage.Smart.Bad"),
        _ => null,
    };

    /// <summary>SMART 行的一句话结论：按探测结局分档（G2 审核 S2 同款思路——把"为什么"说清楚）。</summary>
    /// <param name="report">描述符层探测报告（<c>null</c> = 未探测到）。</param>
    /// <param name="smart">合并后的 SMART 摘要（CDI 优先，见 <see cref="MergeSmart"/>）。</param>
    /// <param name="fromDetail">本次结论是否来自 CDI（<c>smart.detail</c> 成功）。</param>
    private string SmartTextFor(StorageSmartReport? report, StorageSmartInfo? smart, bool fromDetail)
    {
        if (fromDetail)
        {
            // CDI 成功就不再走"需要管理员权限"：那是描述符层 IOCTL 的失败原因，
            // 与服务端进程读到的数据不是一回事（SDS §4：CDI 成功时 SmartText 不再走 NeedAdmin）。
            return smart is { Health: not SmartHealthKind.Unknown }
                ? HealthText(smart) ?? Text("S.Storage.Smart.Missing")
                : Text("S.Storage.Smart.HealthUnavailable");
        }

        if (smart is not { } info)
        {
            return report?.Outcome == SmartProbeOutcome.AccessDenied
                ? Text("S.Storage.Smart.NeedAdmin")
                : Text("S.Storage.Smart.Missing");
        }

        if (info.Health == SmartHealthKind.Unknown)
        {
            // 描述符成功（接口/固件/序列号有值）但健康结论没拿到——与"整盘读不到"分开说。
            // 2026-11-20 370 取证实拍此形态：接口 NVMe/固件正常、健康「未读取到」（evidence §新发现）。
            return Text("S.Storage.Smart.HealthUnavailable");
        }

        return HealthText(info) ?? Text("S.Storage.Smart.Missing");
    }

    /// <summary>接口枚举 → 文案；Unknown 显「—」（不编造、也不写"暂不支持"）。</summary>
    private string InterfaceText(StorageSmartInfo? smart) => smart?.Bus switch
    {
        StorageBusKind.Nvme => Text("S.Storage.Bus.Nvme"),
        StorageBusKind.Sata => Text("S.Storage.Bus.Sata"),
        StorageBusKind.Usb => Text("S.Storage.Bus.Usb"),
        StorageBusKind.Other => Text("S.Storage.Bus.Other"),
        _ => "—",
    };

    /// <summary>
    /// 描述符层 SMART 与 CDI 明细的合并（SDS §4 覆盖语义：<b>两源冲突以 CDI 为准</b>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么逐字段取"CDI 有值才覆盖"而不是整条替换</b>：CDI 的某些行可能缺（SATA 的
    /// 主机读写量、桥接盘的序列号），整条替换会把本地描述符已经读到的接口/固件一起丢成「—」。
    /// </para>
    /// <para>
    /// <b>寿命方向</b>：CDI 的 <c>lifeRemainingPercent</c> 是"剩余"，而 <c>PercentageUsed</c>
    /// 是"已用"，因此写 <c>100 − 剩余</c>；只有解析出百分比时才写（纯文本健康态保持描述符值）。
    /// </para>
    /// </remarks>
    private static StorageSmartInfo? MergeSmart(StorageSmartInfo? info, SmartDetailData? detail)
    {
        if (detail is null)
        {
            return info;
        }

        var health = HealthOf(detail) ?? info?.Health ?? SmartHealthKind.Unknown;
        var bus = BusOf(detail.Interface) ?? info?.Bus ?? StorageBusKind.Unknown;
        int? percentageUsed = detail.LifeRemainingPercent is { } remaining
            ? Math.Clamp(100 - remaining, 0, 100)
            : info?.PercentageUsed;

        return new StorageSmartInfo(
            info?.Index ?? -1,
            Clean(detail.Model) ?? info?.Model,
            Clean(detail.Firmware) ?? info?.Firmware,
            bus,
            health,
            percentageUsed,
            detail.TemperatureCelsius ?? info?.TemperatureCelsius,
            detail.PowerOnHours ?? info?.PowerOnHours,
            detail.HostWrittenBytes ?? info?.HostWrittenBytes,
            Clean(detail.Serial) ?? info?.SerialNumber,
            detail.HostReadBytes ?? info?.HostReadBytes,
            detail.PowerCycles ?? info?.PowerCycles,
            // 0D/0E 只存在于 CDI 的 SMART 属性表（描述符层没有这两项）：
            // `?? info?.` 保留旧值只为兼容将来的多源，语义上 CDI 是唯一来源。
            detail.UnsafeShutdowns ?? info?.UnsafeShutdowns,
            detail.MediaErrors ?? info?.MediaErrors);
    }

    /// <summary>CDI 健康状态文本 → 枚举；认不出时 <c>null</c>（保留描述符层结论，不猜）。</summary>
    /// <remarks>
    /// <b>为什么中文别名也要认</b>：内置 CDI 的 <c>DiskInfo.ini</c> 预设 en，但用户机器上
    /// 语言资源落地不全时会退到中文输出，而"健康状态"恰是最不能解析失败的一行。
    /// <b>这些中文是 CDI 原文（数据），不是界面文案</b>，因此逐行标 <c>i18n:ignore</c>——
    /// 它们不翻译、也不该被"只减不增"的界面串门禁记成待办。
    /// </remarks>
    private static SmartHealthKind? HealthOf(SmartDetailData detail)
    {
        var label = Clean(detail.HealthLabel);
        if (label is null)
        {
            return null;
        }

        var value = label.ToLowerInvariant();
        if (value.StartsWith("good", StringComparison.Ordinal)
            || label.Contains("良好", StringComparison.Ordinal)) // i18n:ignore CDI 输出别名（数据）
        {
            return SmartHealthKind.Ok;
        }

        if (value.StartsWith("caution", StringComparison.Ordinal)
            || value.StartsWith("warning", StringComparison.Ordinal)
            || label.Contains("注意", StringComparison.Ordinal) // i18n:ignore CDI 输出别名（数据）
            || label.Contains("警告", StringComparison.Ordinal)) // i18n:ignore CDI 输出别名（数据）
        {
            return SmartHealthKind.Warning;
        }

        if (value.StartsWith("bad", StringComparison.Ordinal)
            || label.Contains("不良", StringComparison.Ordinal) // i18n:ignore CDI 输出别名（数据）
            || label.Contains("危险", StringComparison.Ordinal)) // i18n:ignore CDI 输出别名（数据）
        {
            return SmartHealthKind.Bad;
        }

        return null;
    }

    /// <summary>CDI 接口串 → 枚举（"NVM Express" / "Serial ATA" / "USB"）；认不出算其它。</summary>
    private static StorageBusKind? BusOf(string? value)
    {
        var text = Clean(value);
        if (text is null)
        {
            return null;
        }

        if (text.Contains("NVMe", StringComparison.OrdinalIgnoreCase)
            || text.Contains("NVM Express", StringComparison.OrdinalIgnoreCase))
        {
            return StorageBusKind.Nvme;
        }

        if (text.Contains("SATA", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Serial ATA", StringComparison.OrdinalIgnoreCase))
        {
            return StorageBusKind.Sata;
        }

        return text.Contains("USB", StringComparison.OrdinalIgnoreCase)
            ? StorageBusKind.Usb
            : StorageBusKind.Other;
    }

    /// <summary>空/空白 → <c>null</c>（CDI 的 "100 %" 行可能解析成空串，不能当值用）。</summary>
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // 去掉 NUL：WMI 的型号/序列号是固定长度缓冲区，尾部常带 '\0'；Trim() 只去空白。
        // 不清掉会把 "BIWIN …\0\0\0" 一路带到服务端匹配，导致永远 CdiNoMatch（2026-11-25 204 实测）。
        var cleaned = value.Replace("\0", string.Empty).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>计数值（通电次数/通电时间）：null 显「—」，0 是合法值（新盘）。</summary>
    private string CountText(long? value, string unitKey) =>
        value is { } v ? Text(unitKey, ("n", v)) : "—";

    /// <summary>累计读写字节量 → GB/TB；缺数据显「—」。SI 口径（1 TB = 1000 GB）。</summary>
    private static string BytesText(long? bytes)
    {
        if (bytes is not { } b || b <= 0)
        {
            return "—";
        }

        double gb = b / 1e9;
        // ≥1000 GB 显 TB（CrystalDiskInfo 口径：8354 GB 读者自己换算太累）；其余一位小数。
        return gb >= 1000
            ? $"{gb / 1000.0:0.#} TB"
            : $"{gb:0.#} GB";
    }

    /// <summary>详情态选中的键（<c>null</c> = 列表态）。</summary>
    // 预热：按盘只试一次（失败也记，避免每次切页重跑 CDI 子进程）。
    private readonly HashSet<string> _warmupTried = new(StringComparer.Ordinal);

    private string? _selectedKey;

    /// <summary>点开详情的那块盘；没有选中时 <c>null</c>。</summary>
    public StoragePartitionView? SelectedPartition
    {
        get
        {
            if (_selectedKey is not { Length: > 0 } key)
            {
                return null;
            }

            foreach (var row in _partitions)
            {
                if (string.Equals(row.Key, key, StringComparison.Ordinal))
                {
                    return row;
                }
            }

            return null;
        }
    }

    /// <summary>是否处于详情态（XAML 据此隐藏列表、显示详情卡）。</summary>
    public bool HasSelection => SelectedPartition is not null;

    /// <summary>是否显示盘列表（详情态隐藏，避免两份内容叠在一起）。</summary>
    public bool IsListVisible => !HasSelection;

    /// <summary>点开某块盘的详情（<c>CommandParameter</c> 是该盘的 <see cref="StoragePartitionView.Key"/>）。</summary>
    public ParameterDelegateCommand SelectPartitionCommand { get; }

    /// <summary>从详情返回列表。</summary>
    public DelegateCommand ClearSelectionCommand { get; }

    /// <summary>扩展 SMART（<c>smart.detail</c>）正在读取。</summary>
    /// <remarks>
    /// <b>为什么是公开属性而不是内部字段</b>：XAML 用它显示加载行，uicap 取证用它显式等待
    /// 最终态（SDS §4：固定 4 s 会拍到加载态）。
    /// </remarks>
    public bool DetailLoading
    {
        get => _detailLoading;
        private set
        {
            if (SetProperty(ref _detailLoading, value))
            {
                OnPropertyChanged(nameof(DetailTemperatureText));
                RaiseDetailIdentityChanged();
                ReapplySnapshot();
            }
        }
    }

    /// <summary>
    /// 扩展 SMART 读取失败的一句话<b>字典键</b>（<see cref="IpcErrorText.KeyFor"/> 的结果）；
    /// <c>null</c> = 没有失败。
    /// </summary>
    /// <remarks>
    /// <b>为什么存键不存渲染结果</b>：切语言后这一格必须跟着变（M11-A2 的口径）。
    /// 渲染在 <see cref="DetailErrorText"/>，XAML 绑那一个。
    /// </remarks>
    public string? DetailErrorKey
    {
        get => _detailErrorKey;
        private set
        {
            if (SetProperty(ref _detailErrorKey, value))
            {
                OnPropertyChanged(nameof(HasDetailError));
                OnPropertyChanged(nameof(DetailErrorText));
                OnPropertyChanged(nameof(DetailTemperatureText));
                RetrySmartDetailCommand.RaiseCanExecuteChanged();
                RaiseDetailIdentityChanged();
                ReapplySnapshot();
            }
        }
    }

    /// <summary>是否有扩展 SMART 读取失败（XAML 据此显隐错误行）。</summary>
    public bool HasDetailError => _detailErrorKey is not null;

    /// <summary>失败文案（按当前语言渲染 <see cref="DetailErrorKey"/>）。</summary>
    public string? DetailErrorText =>
        _detailErrorKey is { Length: > 0 } key ? Text(key) : null;

    private const string DetailIdentityWarningKey = "S.Storage.SmartIdentityWarning";

    /// <summary>
    /// CDI 只按型号回退（<see cref="SmartDetailData.SerialMatched"/> 为 <c>false</c>）时显示身份提示。
    /// 数据仍保留并展示，但不得把型号命中伪装成序列号精确命中。
    /// </summary>
    public bool HasDetailIdentityWarning =>
        !_detailLoading && _detailErrorKey is null && SelectedDetail is { SerialMatched: false };

    /// <summary>身份降级提示的本地化文本。</summary>
    public string? DetailIdentityWarningText =>
        HasDetailIdentityWarning ? Text(DetailIdentityWarningKey) : null;

    private void RaiseDetailIdentityChanged()
    {
        OnPropertyChanged(nameof(HasDetailIdentityWarning));
        OnPropertyChanged(nameof(DetailIdentityWarningText));
    }

    /// <summary>重试扩展 SMART 读取（失败行上的按钮）。</summary>
    public DelegateCommand RetrySmartDetailCommand { get; }

    /// <summary>展开 / 收起详情卡的 SMART 属性表（折叠头整行绑定它）。</summary>
    public DelegateCommand ToggleSmartAttrCommand { get; }

    /// <summary>展开 / 收起详情卡的 SMART 信息区（身份 + 寿命）。</summary>
    public DelegateCommand ToggleSmartInfoCommand { get; }

    private bool _smartInfoOpen;

    /// <summary>
    /// SMART 信息区（接口 / 固件 / 序列号 / 通电小时 / 读写量 …）是否展开，默认 <c>false</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 默认折叠：详情卡首屏只留"容量 / 读写 / 温度 / 健康"四件决定要不要管这块盘的事；
    /// 十行身份与寿命是排障信息，常驻会把属性表的折叠头挤到屏幕外（2026-11-27 用户裁决）。
    /// </para>
    /// <para>
    /// 与 <see cref="SmartAttrOpen"/> 不同，本状态<b>不随请求复位</b>：属性表的展开位是"上一块盘的
    /// 展开位置"，跨盘残留会凭空展开；而这一块是"这个用户想看细节"的偏好，切盘后忽然收起反而像丢了东西。
    /// </para>
    /// </remarks>
    public bool SmartInfoOpen
    {
        get => _smartInfoOpen;
        private set => SetProperty(ref _smartInfoOpen, value);
    }

    private bool _smartAttrOpen;

    /// <summary>
    /// SMART 属性表是否展开（默认 <c>false</c>：折叠态即默认态，uicap 的折叠态拍摄零改动）。
    /// </summary>
    /// <remarks>
    /// 展开态<b>不跨请求残留</b>：每次新请求 / 失败 / 切盘都会复位为 false（见 <see cref="ResetSmartAttr"/>），
    /// 否则上一块盘的展开位置会在下一块盘上"凭空展开"。
    /// </remarks>
    public bool SmartAttrOpen
    {
        get => _smartAttrOpen;
        private set => SetProperty(ref _smartAttrOpen, value);
    }

    private IReadOnlyList<SmartAttributeDto>? _detailAttributes;

    /// <summary>
    /// 当前选中盘的完整 SMART 属性表（十进制值，CDI 成功时从 <see cref="SmartDetailData.Attributes"/> 取）。
    /// </summary>
    /// <remarks>
    /// 与按盘缓存一起走：切回已读过的盘时从缓存恢复，与新请求的复位规则互不影响。
    /// <c>null</c> = 没有属性表（CDI 未成功 / 报告里没有 S.M.A.R.T. 段），展开区不渲染。
    /// </remarks>
    public IReadOnlyList<SmartAttributeDto>? DetailAttributes
    {
        get => _detailAttributes;
        private set
        {
            if (SetProperty(ref _detailAttributes, value))
            {
                OnPropertyChanged(nameof(HasDetailAttributes));
            }
        }
    }

    /// <summary>是否有可展开的属性表（XAML 折叠头据此显隐：没数据时整个区块不出现）。</summary>
    public bool HasDetailAttributes => _detailAttributes is not null;

    /// <summary>
    /// 详情卡温度行的文本：CDI 有值就用 CDI（SDS §4「SMART 卡内温度行用 CDI 值」），
    /// 否则回落到服务端传感器（列表行仍只走传感器，不动）。
    /// </summary>
    public string DetailTemperatureText
    {
        get
        {
            if (_detailLoading)
            {
                // 加载中不显示任何中间数据（含上一拍的传感器温度）。
                return "…";
            }

            if (SelectedPartition?.TemperatureCelsius is not null) return SelectedPartition.TemperatureText;
            if (SelectedDetail?.TemperatureCelsius is { } cdi)
            {
                return SensorValueText.Number(cdi, Units.Celsius, 0);
            }

            return SelectedPartition?.TemperatureText ?? "—";
        }
    }

    /// <summary>详情卡温度行的严重度（与文本同源，避免"46 °C 却标红"）。</summary>
    public StatusSeverity DetailTemperatureSeverity
    {
        get
        {
            if (_detailLoading)
            {
                return StatusSeverity.Normal;
            }

            var celsius = SelectedPartition?.TemperatureCelsius ?? SelectedDetail?.TemperatureCelsius;
            return OverviewViewModel.SeverityForTemperature(celsius);
        }
    }

    /// <summary>当前选中盘已有的 CDI 结果（未读到 / 未接线为 <c>null</c>）。</summary>
    private SmartDetailData? SelectedDetail =>
        _selectedKey is { Length: > 0 } key ? _detailCache.GetValueOrDefault(key) : null;

    /// <summary>
    /// 当前详情是否来自上次落盘的读数（尚未被本次静默刷新覆盖）。
    /// 诚实口径：缓存值先渲染是为了不闪转圈，但它不是"这一刻的 SMART"——
    /// 界面必须明说"上次读数"，否则就是拿旧事实冒充新事实（审核 M2）。
    /// </summary>
    public bool IsCachedDetail =>
        _selectedKey is { Length: > 0 } key
        && _persistedSeeded.Contains(key)
        && !_refreshedKeys.Contains(key);

    private bool _detailLoading;
    private string? _detailErrorKey;

    /// <summary>当前详情请求（用例 await 它拿最终态；生产不读）。</summary>
    internal Task DetailTask => _detailTask;

    private void SelectPartition(object? parameter)
    {
        if (parameter is not string key || key.Length == 0)
        {
            return;
        }

        if (FindRow(key) is not { } row)
        {
            return;
        }

        // 先使旧请求失效，再切选中键；缓存命中的切换也必须阻止仍在途的上一块盘回写。
        var generation = Interlocked.Increment(ref _detailGeneration);
        _selectedKey = key;

        // 缓存命中的盘不重复发请求（SDS §3.2：服务端不做 TTL 缓存，重复调用由 UI 侧保证）。
        // 缓存是按盘的：来回切两块盘不会把已经读到的数据丢掉。
        if (_smartDetail is null || _detailCache.ContainsKey(key))
        {
            _detailTask = Task.CompletedTask;
            DetailLoading = false;
            DetailErrorKey = null;

            // 落盘恢复的旧值：先照着显示，同时后台刷新一次（不显示加载态——用户看的是
            // 已有数据，转圈反而像"点了才加载"）。每块盘每会话只刷一次。
            if (_persistedSeeded.Contains(key) && !_refreshedKeys.Contains(key) && _silentRefreshed.Add(key) && FindRow(key) is { } seeded)
            {
                _ = SilentRefreshAsync(seeded, generation);
            }
            // 属性表随缓存恢复（切回已读过的盘还能展开）；展开态复位，不把上一块盘的
            // 展开位置带过来（SDS：展开态不跨请求残留）。
            DetailAttributes = _detailCache.GetValueOrDefault(key)?.Attributes;
            SmartAttrOpen = false;
            RaiseSelectionChanged();
            OnPropertyChanged(nameof(IsCachedDetail));
            ReapplySnapshot();
            return;
        }

        RaiseSelectionChanged();
        OnPropertyChanged(nameof(IsCachedDetail));
        _ = StartDetailLoad(row, generation);
    }

    /// <summary>
    /// 后台预热每块盘的 SMART 详情（存储页可见时由壳层调用）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么需要预热</b>：卡片的健康列在 2026-11-27 改成显示「剩余寿命百分比」，
    /// 而这个百分比只有 CDI 扩展读取（<c>smart.detail</c>）拿得到——描述符层在真机上
    /// 只给"健康 / 警告"结论、不给磨损值。不预热的话，用户必须先点开一次「详情」才看得到数字。
    /// </para>
    /// <para>
    /// <b>为什么不放进 <see cref="ShowSnapshot"/></b>：那是每秒一次的刷新路径，
    /// 用例也在直接调它并按客户端调用次数断言；预热必须是一次显式动作，且按盘只试一次。
    /// 失败的盘不再重试（CDI 子进程要几秒，反复起只会拖慢整页刷新）。
    /// </para>
    /// </remarks>
    public void WarmupDetails()
    {
        if (_smartDetail is null)
        {
            return;
        }

        foreach (var row in Partitions)
        {
            if (_detailCache.ContainsKey(row.Key) || !_warmupTried.Add(row.Key))
            {
                continue;
            }

            _ = WarmupOneAsync(row);
        }
    }

    /// <summary>后台静默刷新（不显示加载态、不动错误行）：只更新缓存与画面。</summary>
    /// <remarks>
    /// 与 <see cref="LoadDetailAsync"/> 的区别是"不劫持选中态"：用户看到的是旧值，
    /// 刷新成功后原地换成新值；失败什么都不做（旧值仍可读，比弹一行错更能解释"这是缓存"）。
    /// </remarks>
    private async Task SilentRefreshAsync(StoragePartitionView row, long generation)
    {
        var epoch = _topologyGeneration;
        try
        {
        var (serial, model, hasUnambiguousIdentity) = IdentityOf(row);
        if (!hasUnambiguousIdentity || (string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(model)))
        {
            return;
        }

        try
        {
            var result = await _smartDetail!
                .ReadAsync(serial, model, CancellationToken.None)
                .ConfigureAwait(true);
            if (result.Status != UiReadStatus.Ok || result.Value is not { SerialMatched: true } data || !Matches(data, serial, model))
            {
                return;
            }

            // 代次仍有效且用户还停在这块盘上才落缓存：A→B 之后迟到结果不该覆盖 B。
            if (Volatile.Read(ref _detailGeneration) != generation
                || !string.Equals(_selectedKey, row.Key, StringComparison.Ordinal))
            {
                return;
            }

            _detailCache[row.Key] = data;
            Persist(row.Key, data, serial, model);
            DetailAttributes = data.Attributes;
            _refreshedKeys.Add(row.Key);
            OnPropertyChanged(nameof(IsCachedDetail));
            ReapplySnapshot();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 静默刷新的全部意义是"不打扰"：失败只记诊断日志。
            UiLog.Write("storage.smart.silent-refresh-failed", ex.GetType().Name + ": " + ex.Message);
        }
        }
        finally
        {
            if (epoch == _topologyGeneration) _silentRefreshed.Remove(row.Key);
        }
    }

    /// <summary>
    /// 在落盘缓存里找这块盘：描述符 SN / CDI SN / 型号三条别名任一命中即可。
    /// 播种时只有描述符层 SN，而落盘时 CDI 可能给出不同写法的 SN——用别名把两者对上。
    /// </summary>
    private SmartDetailData? FindPersisted(string? descriptorSerial, string? model, int index)
    {
        var key = SmartDetailCacheKeys.For(descriptorSerial, model, index);
        if (key.StartsWith("index:", StringComparison.Ordinal)) return null;
        return _persisted.TryGetValue(key, out var data) && Matches(data, descriptorSerial, model)
            && (Clean(descriptorSerial) is not null || Clean(data.Serial) is null) ? data : null;
    }

    private static bool Matches(SmartDetailData data, string? serial, string? model)
    {
        if (SmartDetailCacheKeys.Normalize(serial) is { } expected)
            return expected == SmartDetailCacheKeys.Normalize(data.Serial);
        return SameModel(data.Model, model);
    }

    private void Persist(string rowKey, SmartDetailData data, string? serial, string? model)
    {
        if (_smartCacheStore is null)
        {
            return;
        }

        var index = int.TryParse(rowKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
        var merged = new Dictionary<string, SmartDetailData>(_persisted, StringComparer.Ordinal);
        if (!data.SerialMatched || !Matches(data, serial, model)) return;
        var key = SmartDetailCacheKeys.For(data.Serial ?? serial, model, index);
        if (key.StartsWith("index:", StringComparison.Ordinal)) return;
        merged[key] = data;
        _persisted = merged;
        _smartCacheStore.Save(merged);
    }

    private async Task WarmupOneAsync(StoragePartitionView row)
    {
        try
        {
            var generation = _topologyGeneration;
            var (serial, model, unique) = IdentityOf(row);
            if (!unique || _ambiguous.Contains(SmartDetailCacheKeys.Normalize(model) ?? "")) return;
            var result = await _smartDetail!
                .ReadAsync(serial, row.ModelText, CancellationToken.None)
                .ConfigureAwait(true);
            if (generation == _topologyGeneration && result.Status == UiReadStatus.Ok && result.Value is { } data && Matches(data, serial, model) && !_detailCache.ContainsKey(row.Key))
            {
                _detailCache[row.Key] = data;
                Persist(row.Key, data, serial, row.ModelText);
                ReapplySnapshot();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 预热失败不打扰用户：卡片列退回结论文案，与没有 CDI 时完全一致。
        }
    }

    private void ClearSelection()
    {
        if (_selectedKey is null)
        {
            return;
        }

        Interlocked.Increment(ref _detailGeneration);
        _detailTask = Task.CompletedTask;
        _selectedKey = null;

        // 清掉瞬态；按盘缓存保留（下次点开同一块盘直接用，不再跑一次 8 s 的子进程）。
        DetailLoading = false;
        DetailErrorKey = null;
        ResetSmartAttr();
        RaiseSelectionChanged();
        ReapplySnapshot();
    }

    /// <summary>重试按钮：清掉失败态再跑一次（缓存里没有才需要重试，所以直接重发）。</summary>
    private Task RetryDetailAsync()
    {
        if (_selectedKey is not { } key || FindRow(key) is not { } row)
        {
            return Task.CompletedTask;
        }

        return StartDetailLoad(row, Interlocked.Increment(ref _detailGeneration));
    }

    /// <summary>起一次扩展 SMART 读取（同步入口：先把加载态画出来，再后台跑）。</summary>
    /// <remarks>
    /// <b>为什么把加载态放在发请求之前</b>：卡壳立即打开（保住 <c>HasSelection</c> 的即时断言与
    /// uicap 4 s 截图口径），卡内字段区立刻进入「…」，不会先闪一下旧的描述符值。
    /// 异常在 <see cref="LoadDetailAsync"/> 内收敛：这里被同步命令 fire-and-forget 调用，
    /// 漏出去就是"点一下程序崩"。
    /// </remarks>
    private Task StartDetailLoad(StoragePartitionView row, long generation)
    {
        var (serial, model, hasUnambiguousIdentity) = IdentityOf(row);

        // 两侧身份都没有、或型号在同一快照/本地 SMART 列表中不唯一时，服务端只能猜：
        // 与其发一条可能挂错盘的请求，不如如实显示"扩展读取不可用"。
        if (!hasUnambiguousIdentity || (string.IsNullOrWhiteSpace(serial) && string.IsNullOrWhiteSpace(model)))
        {
            _detailTask = Task.CompletedTask;
            DetailLoading = false;
            DetailErrorKey = "S.Storage.SmartUnavailable";
            ResetSmartAttr();
            return _detailTask;
        }

        // 新请求开始即复位：展开态不跨请求残留、属性表在成功前不显示旧值（SDS §4）。
        ResetSmartAttr();
        DetailLoading = true;
        DetailErrorKey = null;
        _detailTask = LoadDetailAsync(row.Key, serial, model, generation);
        return _detailTask;
    }

    /// <summary>真正的取数：仅当前代次可写缓存/UI，失败落字典键，然后立刻重画字段区。</summary>
    private async Task LoadDetailAsync(string key, string? serial, string? model, long generation)
    {
        UiReadResult<SmartDetailData> result;
        try
        {
            result = await _smartDetail!
                .ReadAsync(serial, model, CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 数据源契约是"失败用结论表达、不抛"；真抛了只能说"这次读不到"，
            // 绝不能让一个异常把详情卡卡死在加载态。
            result = UiReadResult<SmartDetailData>.Unavailable(UiFailure.Key("S.Storage.SmartUnavailable"));
        }

        // 必须在写缓存之前拦截：A→B→A 后，第一代 A 虽然 SelectedKey 又相同，仍不是当前请求。
        // 旧成功结果不再"顺便缓存"，否则下一次点开 A 会把迟到数据当成新鲜结果。
        if (!IsCurrentDetailRequest(key, generation))
        {
            return;
        }

        SmartAttributeDto[]? loadedAttributes = null;
        if (result.IsOk && result.Value is { } response && !Matches(response, serial, model))
                result = UiReadResult<SmartDetailData>.Unavailable(UiFailure.Key("S.Storage.SmartUnavailable"));
            if (result.IsOk && result.Value is { } data)
        {
            _detailCache[key] = data;
            Persist(key, data, serial, model);
            // 属性表随缓存同拍记下（CDI 没带属性表时为 null），成功分支里直接上屏。
            loadedAttributes = data.Attributes;
        }

        if (result.IsOk)
        {
            // SerialMatched=false 仍展示 CDI 数据；HasDetailIdentityWarning 单独消费该事实。
            DetailLoading = false;
            DetailErrorKey = null;
            DetailAttributes = loadedAttributes;
            return;
        }

        DetailLoading = false;
        DetailErrorKey = FailureKeyOf(result.Failure);
        ResetSmartAttr();
    }

    private bool IsCurrentDetailRequest(string key, long generation) =>
        Volatile.Read(ref _detailGeneration) == generation
        && string.Equals(_selectedKey, key, StringComparison.Ordinal);

    /// <summary>属性表的瞬态复位：折叠 + 无数据（SDS：失败/加载态复位 null/false，展开态不跨请求残留）。</summary>
    private void ResetSmartAttr()
    {
        SmartAttrOpen = false;
        DetailAttributes = null;
    }

    /// <summary>失败事实 → 字典键（Raw 没有键，统一落到「扩展读取不可用」）。</summary>
    private static string FailureKeyOf(UiFailure failure) =>
        failure.Kind == UiFailureKind.Key && failure.Value.Length > 0
            ? failure.Value
            : "S.Storage.SmartUnavailable";

    /// <summary>
    /// 取一块盘的匹配身份：SN 优先，型号只在型号对当前盘唯一时兜底。
    /// PhysicalDrive 序号与 storage.N 来自两套枚举，不能当作跨来源身份。
    /// </summary>
    private (string? Serial, string? Model, bool HasUnambiguousIdentity) IdentityOf(StoragePartitionView row)
    {
        var info = SmartFor(row.ModelText)?.Info;
        var serial = Clean(info?.SerialNumber);
        var model = Clean(info?.Model) ?? (string.Equals(row.ModelText, "—", StringComparison.Ordinal)
            ? null
            : Clean(row.ModelText));
        var canUseModel = model is not null && CanUseModelIdentity(row, model);
        return (serial, model, serial is not null || canUseModel);
    }

    private bool CanUseModelIdentity(StoragePartitionView row, string model)
    {
        // 同名多块盘没有 SN 时，型号请求无法区分目标；本地列表出现多个同型号报告也同样不能猜。
        if (_smartCache.Count(report => SameModel(report.Info?.Model, model)) > 1)
        {
            return false;
        }

        if (SameModel(row.ModelText, model))
        {
            return _lastSnapshot is not { } snapshot
                   || snapshot.Indexed(SensorIds.StorageCapacityTotalPrefix)
                       .Count(item => SameModel(snapshot.HardwareOf(item.Id), model)) <= 1;
        }

        // 服务端没有型号、只能按序号找到一份描述符时，仅单盘机器允许型号兜底。
        return _partitions.Count <= 1;
    }

    private StoragePartitionView? FindRow(string key)
    {
        foreach (var row in _partitions)
        {
            if (string.Equals(row.Key, key, StringComparison.Ordinal))
            {
                return row;
            }
        }

        return null;
    }

    /// <summary>详情状态变了立刻重画字段区（不等下一次 1 s 采样）。</summary>
    private void ReapplySnapshot()
    {
        if (_lastSnapshot is not { } snapshot)
        {
            return;
        }

        ShowSnapshot(snapshot);
        OnPropertyChanged(nameof(SelectedPartition));
        OnPropertyChanged(nameof(DetailTemperatureText));
        OnPropertyChanged(nameof(DetailTemperatureSeverity));
    }

    /// <summary>选中态变了要整树刷新：列表/详情两个区块的显隐与绑定都挂在它上面。</summary>
    private void RaiseSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedPartition));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(IsListVisible));
        RaiseDetailIdentityChanged();
    }

    /// <summary>
    /// 取某块盘的 SMART 摘要：只有型号精确且唯一，或整机只有一盘且只有一份报告时才确认归属。
    /// LHM 的 storage.N 与 CDI 的 PhysicalDriveN 不是同一编号空间，不能跨来源按序号回退。
    /// </summary>
    private StorageSmartReport? SmartFor(string model)
    {
        var now = DateTimeOffset.UtcNow;
        if (!_probing && now - _smartCacheAt > SmartCacheTtl && _smartSource is StorageSmartProbeSource)
        {
            _ = ProbeAsync(_topologyGeneration);
        }
        else if (!_probing && now - _smartCacheAt > SmartCacheTtl)
        {
            _smartCache = _smartSource.ReadAll();
            _smartCacheAt = now;
        }

        if (_smartCache.Count == 0)
        {
            return null;
        }

        var hasModel = !string.Equals(model, "—", StringComparison.Ordinal)
                       && !string.IsNullOrWhiteSpace(model);
        if (hasModel)
        {
            // 同一快照有两行同型号，或本地枚举有两份同型号报告：没有稳定 SN 就不能确定归属。
            if (_lastSnapshot is { } snapshot
                && snapshot.Indexed(SensorIds.StorageCapacityTotalPrefix)
                    .Count(item => SameModel(snapshot.HardwareOf(item.Id), model)) > 1)
            {
                return null;
            }

            var matches = _smartCache
                .Where(report => SameModel(report.Info?.Model, model))
                .ToList();
            if (matches.Count == 1)
            {
                return matches[0];
            }

            // 单盘机器只有一份无描述符报告时，只能给出全局权限/协议失败，不能按两套序号猜盘。
            if (matches.Count == 0
                && _smartCache.Count == 1
                && _smartCache[0].Info is null
                && _lastSnapshot is { } singleSnapshot
                && singleSnapshot.Indexed(SensorIds.StorageCapacityTotalPrefix).Count <= 1)
            {
                return _smartCache[0];
            }

            return null;
        }

        return _lastSnapshot is { } currentSnapshot
               && currentSnapshot.Indexed(SensorIds.StorageCapacityTotalPrefix).Count <= 1
               && _smartCache.Count == 1
            ? _smartCache[0]
            : null;
    }

    private static bool SameModel(string? left, string? right)
    {
        var a = Clean(left);
        var b = Clean(right);
        return a is not null
               && b is not null
               && !string.Equals(a, "—", StringComparison.Ordinal)
               && !string.Equals(b, "—", StringComparison.Ordinal)
               && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>取一条文案（可带命名占位）；注入的 <see cref="ILocalizer"/> 优先。</summary>
    private string Text(string key, params (string Name, object? Value)[] arguments) =>
        _localizer is { } localizer
            ? LocalizedText.Format(localizer, key, arguments)
            : LocalizedText.Format(key, arguments);
}

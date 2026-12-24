using System.Text.Json;
using AOOSTAR.AgentService.Host;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Capability;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// <c>IProtocolFacts</c> 的宿主实现：把「最新一帧读数 + 能力目录 + 机器级设置」聚成只读事实。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么每个成员都必须无阻塞</b>：它们在 IPC 线程上被同步读取。若这里去做磁盘/设备 IO，
/// 一次 <c>sense.read</c> 就会把管道线程钉住，4 条连接一起排队（M4-B 的 4 实例模型经不起这个）。
/// 采样泵已经把最新帧放在内存里，能力目录在启动时加载一次，设置文件在构造时读一次 —— 三者都满足。
/// </para>
/// <para>
/// <b>为什么用 <c>Volatile.Read/Write</c> 而不是 <see langword="lock"/></b>：这里只有「整体替换一个
/// 不可变对象」这一种写操作，读者永远看到某一版的完整对象（不会出现「读数新、时间戳旧」）。
/// 用锁反而会让 IPC 线程与采样线程互相等。
/// </para>
/// </remarks>
public sealed class LiveFacts : IProtocolFacts, ILiveFactsSink, IDisposable
{
    /// <summary>GPU 适配器枚举的刷新间隔：适配器是准静态事实，秒级去抖足以覆盖 eGPU 插拔（U6）。</summary>
    private static readonly TimeSpan GpuAdapterRefreshInterval = TimeSpan.FromSeconds(10);

    /// <summary>连续多少帧缺席后把适配器从列表移除（SDS §3.3：3 帧）。</summary>
    private const int GpuAbsenceFramesToRemove = 3;

    /// <summary>
    /// GPU 新 id 的指标后缀（SDS §3.2）。<b>解析 key 必须按后缀剥离，不能 split 取第二段</b>：
    /// 旧 id <c>gpu.load.d3d</c> 的第二段是 <c>load</c>，会凭空造出一张名叫 load 的幽灵卡。
    /// </summary>
    private static readonly string[] GpuMetricSuffixes =
    [
        ".memory.total",
        ".memory.used",
        ".temperature",
        ".power",
        ".load",
    ];

    private readonly JsonDocument _settings;
    private readonly Func<IReadOnlyList<GpuAdapterInfo>?>? _gpuAdapterSource;
    private readonly object _gpuAdapterGate = new();
    private readonly object _gpuSlotGate = new();

    /// <summary>逐帧派生的适配器快照（<see cref="GpuAdapters"/> 的主来源）。</summary>
    private IReadOnlyList<GpuAdapterInfo>? _gpuAdapters;

    /// <summary>DXGI/D3DKMT 枚举结果：只作「首帧之前的兜底 + 主显口径」的可选增强，不参与列表来源。</summary>
    private IReadOnlyList<GpuAdapterInfo>? _enumeratedAdapters;

    private long? _gpuAdaptersRefreshedAt;

    /// <summary>key → 槽位（静态事实 + 连续缺席帧数）。</summary>
    private readonly Dictionary<string, GpuSlot> _gpuSlots = new(StringComparer.Ordinal);

    private CapabilityCatalog _catalog = CapabilityCatalog.AllUnsupported("未加载");
    private IReadOnlyList<SensorReading> _readings = Array.Empty<SensorReading>();
    private int _guardianPresent;
    private bool _disposed;

    /// <summary>按机器级设置的 JSON 文本创建（<c>null</c> 或空串 → <c>{}</c>）。</summary>
    /// <param name="machineSettingsJson">设置文件内容。</param>
    /// <param name="gpuAdapterSource">
    /// GPU 适配器枚举源（组合根接 <see cref="Gpu.Infrastructure.GpuAdapterEnumerator.Enumerate"/>）。
    /// <b>降级为可选增强</b>（SDS §2.3c）：列表主来源是逐帧读数（<see cref="UpdateGpuAdapters"/>），
    /// 它只在首帧到达前兜底、并为「主显」提供口径；<c>null</c> = 未装配（测试场景）。
    /// </param>
    /// <exception cref="JsonException">设置文件不是合法 JSON（由组合根翻译成配置错误）。</exception>
    public LiveFacts(string? machineSettingsJson, Func<IReadOnlyList<GpuAdapterInfo>?>? gpuAdapterSource = null)
    {
        _settings = JsonDocument.Parse(string.IsNullOrWhiteSpace(machineSettingsJson) ? "{}" : machineSettingsJson);
        _gpuAdapterSource = gpuAdapterSource;
    }

    /// <inheritdoc />
    public IReadOnlyList<SensorReading> LatestReadings => Volatile.Read(ref _readings);

    /// <inheritdoc />
    public int CapabilitySchemaVersion => Volatile.Read(ref _catalog).SchemaVersion;

    /// <inheritdoc />
    public IReadOnlyList<CapabilityEntry> Capabilities => Volatile.Read(ref _catalog).Entries;

    /// <inheritdoc />
    public JsonElement MachineSettings => _settings.RootElement;

    /// <inheritdoc />
    public bool GuardianPresent => Volatile.Read(ref _guardianPresent) != 0;

    /// <inheritdoc />
    public IReadOnlyList<GpuAdapterInfo>? GpuAdapters
    {
        get
        {
            // 列表的主来源是逐帧读数（SDS §3.3）：UI 的 1 s 节拍就是数据源，插拔在两三帧内可见。
            // 枚举只在「首帧还没到」时兜底——它答的是「D3D 看到了哪些适配器」，与 LHM 的硬件名
            // 不一定同名，长期用它会让列表与 GPU 页的其他数据（占用/显存）分成两套身份。
            var fromFrames = Volatile.Read(ref _gpuAdapters);
            if (fromFrames is not null)
            {
                // 2026-12-03：逐帧路径读不到显存总量（LHM 对部分 N 卡不产 Dedicated Memory），
                // 用注册表驱动键按名字补；只补 null，已有值不覆盖。
                // 不用枚举：服务在 session 0，D3DKMT/DXGI 拿不到真实适配器（实测 34 个空名）。
                return MergeStaticFacts(fromFrames);
            }

            return ReadEnumeratedAdapters();
        }
    }

    /// <summary>
    /// 按帧推进 GPU 适配器列表（SDS §3.3，由 <see cref="SamplingBridge"/> 每帧调用一次）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么状态在 LiveFacts 而不是 RequestDispatcher</b>：分派器每个连接新建、且由请求驱动——
    /// 同一帧被两个客户端各读一次就会算两个「缺席」，拔卡判定与客户端数量挂上钩。单例 + 每帧一次
    /// 才能让「连续 3 帧缺席」等价于「连续 3 秒真的不在」。
    /// </para>
    /// <para>
    /// <b>为什么空帧直接返回</b>：整帧失败（驱动重建、休眠唤醒）不等于卡被拔；此时推进缺席计数
    /// 会在一次 10 拍重建里把两张卡全部删掉，UI 上表现为「显卡消失又出现」。
    /// </para>
    /// <para>
    /// <b>为什么按 key 而不是按名字分组</b>：同名双卡（两块同型号 eGPU）按名字会被合成一张；
    /// key 由硬件名摘要 + <c>-2</c>/<c>-3</c> 后缀构成，天然区分（SDS 审核 P0-3）。
    /// </para>
    /// </remarks>
    public void UpdateGpuAdapters(IReadOnlyList<SensorReading> frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (frame.Count == 0)
        {
            // 空帧不推进缺席计数（SDS §3.3）。
            return;
        }

        var groups = GroupGpuReadings(frame);

        lock (_gpuSlotGate)
        {
            foreach (var (key, group) in groups)
            {
                if (!_gpuSlots.TryGetValue(key, out var slot))
                {
                    slot = new GpuSlot();
                    _gpuSlots[key] = slot;
                }

                slot.Misses = 0;

                // 静态事实按 key 缓存：显存总量在某一拍读不到时保留上次的已知值（显存不会随负载变化）。
                slot.Info = BuildInfo(key, group, slot.Info);
            }

            List<string>? vanished = null;
            foreach (var (key, slot) in _gpuSlots)
            {
                if (groups.ContainsKey(key))
                {
                    continue;
                }

                slot.Misses++;
                if (slot.Misses >= GpuAbsenceFramesToRemove)
                {
                    (vanished ??= []).Add(key);
                }
            }

            if (vanished is not null)
            {
                foreach (var key in vanished)
                {
                    _gpuSlots.Remove(key);
                }
            }

            var primaryKey = ResolvePrimaryKey(groups);
            var snapshot = new List<GpuAdapterInfo>(_gpuSlots.Count);
            foreach (var key in _gpuSlots.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                snapshot.Add(_gpuSlots[key].Info! with { IsPrimary = string.Equals(key, primaryKey, StringComparison.Ordinal) });
            }

            Volatile.Write(ref _gpuAdapters, snapshot);
        }
    }

    /// <summary>
    /// 首帧到达之前的枚举兜底（10 s 去抖，惰性触发）。
    /// </summary>
    /// <remarks>
    /// 为什么仍然保留这条路径：服务刚起、LHM 还没出第一帧时，UI 的 GPU 页需要一个非空的列表起点；
    /// 但它的身份（D3D 适配器名）与 LHM 硬件名不同源，因此只做兜底，插拔判定完全交给逐帧路径。
    /// </remarks>
    private IReadOnlyList<GpuAdapterInfo>? ReadEnumeratedAdapters()
    {
        var source = _gpuAdapterSource;
        if (source is null)
        {
            // 未装配（测试）：只回缓存，绝不触发枚举。
            return Volatile.Read(ref _enumeratedAdapters);
        }

        // 惰性去抖刷新。为什么不挂到采样 tick：那要在 HostTick/HostParts 上多开一条
        // 探针/汇入接线，而枚举本身是内核查询（D3DKMT 枚举 + DXGI 枚举，微秒到亚毫秒），
        // 与 Guardian 在场探测的 OpenExisting 同一开销量级——IProtocolFacts 的"非阻塞"预算装得下。
        // 锁内刷新把并发 IPC 读收敛成"同一时刻只有一次枚举"，读者要么拿到旧版、要么拿到新版，
        // 不会看到半份列表。
        lock (_gpuAdapterGate)
        {
            var now = Environment.TickCount64;

            // 首次必须无条件枚举：用 long.MinValue 当"从未刷新"的哨兵会让 TickCount64 - long.MinValue
            // 溢出成负数，条件恒假、枚举永不发生（表现就是 sense.read 永远没有 gpuAdapters）。
            // 可空 long 把"从未"与"很久以前"分开，溢出问题不存在。
            if (_gpuAdaptersRefreshedAt is not { } refreshedAt ||
                now - refreshedAt >= GpuAdapterRefreshInterval.TotalMilliseconds)
            {
                var next = source();
                if (next is { Count: > 0 })
                {
                    Volatile.Write(ref _enumeratedAdapters, next);
                }

                // 无论成败都推进节拍：枚举失败不重试到 1 Hz（那会让失败路径烧 IPC 预算），
                // 下一个间隔再试。已有旧值时本次失败保留旧值——适配器消失是缓变事件，
                // 一次失败就清空会让 UI 闪烁"设备消失"。
                _gpuAdaptersRefreshedAt = now;
            }

            return Volatile.Read(ref _enumeratedAdapters);
        }
    }

    /// <summary>
    /// 当前生效配置里的信任锚（SDS §4.4.6：证书指纹来自注册表，镜像白名单来自配置的 <c>trust</c> 段）。
    /// </summary>
    public CapabilityTrustAnchors CapabilityTrust => Volatile.Read(ref _catalog).Trust;

    /// <summary>某个能力项的状态（供 <c>ControlWorker</c> 的 <c>capabilitySupported</c> 委托读取）。</summary>
    public CapabilityState CapabilityState(string featureId) => Volatile.Read(ref _catalog).GetState(featureId);

    /// <inheritdoc />
    public void UpdateReadings(IReadOnlyList<SensorReading> readings)
    {
        ArgumentNullException.ThrowIfNull(readings);
        Volatile.Write(ref _readings, readings);
    }

    /// <inheritdoc />
    public void UpdateCapability(CapabilityCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        Volatile.Write(ref _catalog, catalog);
    }

    /// <inheritdoc />
    public void UpdateGuardianPresence(bool present)
    {
        // 用 Volatile.Write 而不是 bool 直接写：int 的 volatile 语义是这份事实唯一的同步保证
        // （tick 线程写、IPC 线程读），与上面 readings/catalog 的发布方式一致。
        Volatile.Write(ref _guardianPresent, present ? 1 : 0);
    }

    /// <summary>把一帧里的 <c>gpu.{key}.{metric}</c> 读数按 key 分组（无硬件名的分组丢弃）。</summary>
    private static Dictionary<string, GpuFrameGroup> GroupGpuReadings(IReadOnlyList<SensorReading> frame)
    {
        var groups = new Dictionary<string, GpuFrameGroup>(StringComparer.Ordinal);

        foreach (var reading in frame)
        {
            if (!TryParseGpuId(reading.Id.Canonical, out var key, out var metric))
            {
                continue;
            }

            if (!groups.TryGetValue(key, out var group))
            {
                group = new GpuFrameGroup();
                groups[key] = group;
            }

            group.Observe(metric, reading);
        }

        if (groups.Count == 0)
        {
            return groups;
        }

        // 没有硬件名的分组无法生成可展示的适配器（Name 是卡片标题），也无法参与保留层规则 5；
        // 直接丢弃，避免往列表里塞一张无名卡。
        List<string>? nameless = null;
        foreach (var (key, group) in groups)
        {
            if (string.IsNullOrEmpty(group.Name))
            {
                (nameless ??= []).Add(key);
            }
        }

        if (nameless is not null)
        {
            foreach (var key in nameless)
            {
                groups.Remove(key);
            }
        }

        return groups;
    }

    /// <summary>
    /// 从规范 id 解析 GPU key 与指标名。<b>按已知后缀剥离</b>，因此旧 id（<c>gpu.load.d3d</c>）
    /// 与任何其它 <c>gpu.*</c> 读数都不会被误认成一张卡。
    /// </summary>
    private static bool TryParseGpuId(string canonical, out string key, out string metric)
    {
        key = string.Empty;
        metric = string.Empty;

        const string Prefix = "gpu.";
        if (!canonical.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = canonical[Prefix.Length..];
        foreach (var suffix in GpuMetricSuffixes)
        {
            if (!rest.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var candidate = rest[..^suffix.Length];
            if (candidate.Length == 0)
            {
                return false;
            }

            key = candidate;
            metric = suffix[1..];
            return true;
        }

        return false;
    }

    /// <summary>用注册表驱动键补逐帧缺失的显存总量（只补 null，不覆盖已有值）。</summary>
    private static IReadOnlyList<GpuAdapterInfo> MergeStaticFacts(IReadOnlyList<GpuAdapterInfo> frames)
    {
        var merged = new List<GpuAdapterInfo>(frames.Count);
        foreach (var item in frames)
        {
            if (item.MemoryTotalMb is null && GpuMemorySizeLookup.Shared.For(item.Name) is { } mb)
            {
                merged.Add(item with { MemoryTotalMb = mb });
            }
            else
            {
                merged.Add(item);
            }
        }

        return merged;
    }

    /// <summary>用本帧读数刷新一张卡的静态事实；帧里读不到的字段沿用上一次的已知值。</summary>
    private static GpuAdapterInfo BuildInfo(string key, GpuFrameGroup group, GpuAdapterInfo? previous)
    {
        var name = group.Name!;

        return new GpuAdapterInfo(
            name,

            // 新路径没有驱动模型版本来源（SDS §2.3）：0 = 未知。旧消费方仍能读到该字段。
            DriverVersion: 0,
            IsPrimary: false, // 快照阶段统一按主显口径赋值（见 ResolvePrimaryKey）。
            IsVirtual: name.Contains("virtual", StringComparison.OrdinalIgnoreCase),
            IsIntegrated: KnownGpuModels.IsIntegratedGpu(name),
            MemoryTotalMb: group.MemoryTotalMb ?? previous?.MemoryTotalMb,
            Id: key,
            // 2026-12-02：链路速率按卡名查一次（内部 60 s 缓存，热插外接卡也能跟上）。
            PcieLinkText: GpuPcieLinkLookup.Shared.For(name));
    }

    /// <summary>
    /// 选出「主适配器」的 key：优先用枚举快照里的 <c>IsPrimary</c>（真主显口径），
    /// 拿不到时退化为按 key 排序的第一组（SDS §3.3）。
    /// </summary>
    /// <remarks>
    /// 退化策略的意义：<c>IsPrimary</c> 只影响 UI 的排序/角标，拿不到真主显时给一个<b>稳定</b>的
    /// 第一张卡，比让所有卡都没有主显标记（UI 无从排序）更好。绝不为了这个字段去现枚举内核——
    /// 那会在采样线程上做设备查询。
    /// </remarks>
    private string? ResolvePrimaryKey(Dictionary<string, GpuFrameGroup> groups)
    {
        if (groups.Count == 0)
        {
            return null;
        }

        var enumerated = Volatile.Read(ref _enumeratedAdapters);
        if (enumerated is { Count: > 0 })
        {
            foreach (var adapter in enumerated)
            {
                if (!adapter.IsPrimary)
                {
                    continue;
                }

                foreach (var (key, group) in groups)
                {
                    if (string.Equals(group.Name, adapter.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return key;
                    }
                }
            }
        }

        return groups.Keys.OrderBy(k => k, StringComparer.Ordinal).First();
    }

    /// <summary>一张卡的槽位：静态事实 + 连续缺席帧数。</summary>
    private sealed class GpuSlot
    {
        /// <summary>累计的静态事实（每帧刷新可变字段）。</summary>
        public GpuAdapterInfo? Info { get; set; }

        /// <summary>连续多少帧没出现在读数里（出现即清零）。</summary>
        public int Misses { get; set; }
    }

    /// <summary>一帧内某张卡的分组聚合。</summary>
    private sealed class GpuFrameGroup
    {
        public string? Name { get; private set; }

        public double? MemoryTotalMb { get; private set; }

        public void Observe(string metric, SensorReading reading)
        {
            if (Name is null && reading.Hardware is { Length: > 0 } hardware)
            {
                Name = hardware;
            }

            if (metric == "memory.total" && reading.Value is { } value && double.IsFinite(value))
            {
                MemoryTotalMb = value;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // JsonElement 的生命周期绑在文档上：宿主退出时必须释放，否则 250 MB 预算里会多一份设置文件。
        _settings.Dispose();
    }
}

/// <summary>
/// 核显型号白名单（SDS §3.4，用户裁决）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是名字子串而不是 PCI ID</b>：LHM 给出的硬件名已含营销型号（<c>AMD Radeon(TM) 780M Graphics</c>），
/// 而 PCI ID 在多代 APU 上重叠且需要额外的设备枚举。白名单只回答「这张卡要不要贴核显标签」，
/// 判错的代价是标签错一个字，用不着更重的身份体系。
/// </para>
/// <para>
/// <b>为什么只有这两个标记</b>：本产品线只卖 8745/8845/8945（780M）与 HX 370（890M）四种核显。
/// 未命中的一律只显示型号、不贴类型标签——把独显误标成核显比不标更糟。
/// </para>
/// <para>
/// 消费方只有服务端的 GPU 列表装配；UI 读的是 <c>isIntegrated</c> 字段，不重复维护白名单。
/// </para>
/// </remarks>
public static class KnownGpuModels
{
    /// <summary>核显型号标记（<c>OrdinalIgnoreCase</c> 子串匹配）。</summary>
    public static readonly string[] IntegratedMarkers = ["780M", "890M"];

    /// <summary>该硬件名是否命中核显白名单。</summary>
    public static bool IsIntegratedGpu(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        foreach (var marker in IntegratedMarkers)
        {
            if (name.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

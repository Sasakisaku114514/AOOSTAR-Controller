using System.Globalization;
using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>一帧传感器读数（<c>sense.read</c> 的 <c>readings[]</c> 与 <c>gpuAdapters[]</c> 的只读视图）。</summary>
/// <param name="Readings">读数列表。</param>
/// <param name="Adapters">GPU 适配器列表（旧服务端没有该字段时为空集合）。</param>
/// <remarks>
/// <para>
/// <b>为什么包一层而不是把 <see cref="ReadingsDto"/> 直接给页面</b>：页面要的是"按 id 取值"，
/// 而不是"遍历列表自己比对字符串"。把匹配放在这里，四个监控页用的是同一套判据
/// （特别是"<c>state</c> 不是 Supported 的值<b>不算值</b>"这一条，散写一定会漏）。
/// </para>
/// <para>
/// <b>没有值就是没有值</b>：<see cref="Value"/> 对"读数缺失""<c>value</c> 为 null""状态不支持"
/// 一律返回 <c>null</c>，由视图模型格式化成 <c>--</c>。<b>绝不返回 0</b>——
/// 0 °C / 0 W / 0 RPM 都是"看起来像真的"的假读数。
/// </para>
/// </remarks>
public sealed record SensorSnapshot(
    IReadOnlyList<ReadingDto> Readings,
    IReadOnlyList<GpuAdapterView>? Adapters = null)
{
    /// <summary>空帧（采样从未成功时服务端返回的就是空数组）。</summary>
    public static SensorSnapshot Empty { get; } = new([]);

    /// <summary>GPU 适配器列表（永不为 null，便于页面直接遍历）。</summary>
    public IReadOnlyList<GpuAdapterView> AdapterList => Adapters ?? [];

    /// <summary>这一拍里是否出现了该 id（用于区分"本机型没有这个传感器"与"这一拍没读到"）。</summary>
    /// <param name="id">规范传感器 id。</param>
    public bool Contains(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        foreach (var reading in Readings)
        {
            if (string.Equals(reading.Id, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>取数值；缺失 / <c>null</c> / 状态不支持都返回 <c>null</c>。</summary>
    /// <param name="id">规范传感器 id。</param>
    public double? Value(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        foreach (var reading in Readings)
        {
            if (!string.Equals(reading.Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            if (reading.State != CapabilityState.Supported || reading.Code != ErrorCode.Ok)
            {
                return null;
            }

            return reading.Value is { } value && double.IsFinite(value) ? value : null;
        }

        return null;
    }

    /// <summary>
    /// 这一帧里采样时刻早于阈值的读数 id（D3：数据时效）。
    /// </summary>
    /// <param name="now">判据时刻（通常取当前 UTC 时间）。</param>
    /// <param name="threshold">允许的最大年龄（超过即算过期）。</param>
    /// <returns>按读数出现顺序排列的 id（同 id 重复出现只记一次；空帧返回空集合）。</returns>
    /// <remarks>
    /// <para>
    /// <b>为什么以 Ts 而不是"最近一次成功读取"为准</b>：保留层会在读设备失败时补回上一帧读数，
    /// 帧本身是"新"的，里面的数值却是旧的。<see cref="ReadingDto.Ts"/> 是唯一能区分两者的字段。
    /// </para>
    /// <para>
    /// <b>为什么缺失 Ts（<c>default</c>）也算过期</b>：没有时间戳的读数无法证明新鲜。
    /// 把"证明不了"当成"新鲜"会让黄色提示在最该亮的时候沉默；当成"过期"最多多亮一个点——
    /// 两种误判里后者可纠正，前者不可见。
    /// </para>
    /// <para>
    /// 严格大于才是过期（恰等于阈值不算）：阈值是"允许的年龄上限"，卡在边界上不该翻脸。
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="threshold"/> 为负数。</exception>
    public IReadOnlyList<string> StaleIds(DateTimeOffset now, TimeSpan threshold)
    {
        if (threshold < TimeSpan.Zero)
        {
            // 负阈值等于"所有读数都过期"，那是调用点算错了（例如把时钟差取反），不是本意。
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "阈值不能为负。");
        }

        var stale = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reading in Readings)
        {
            if (now - reading.Ts <= threshold)
            {
                continue;
            }

            if (seen.Add(reading.Id))
            {
                stale.Add(reading.Id);
            }
        }

        return stale;
    }

    /// <summary>取某条读数自带的硬件名（服务端 <c>ReadingDto.Hardware</c>）；没有时返回 <c>null</c>。</summary>
    /// <param name="id">规范传感器 id。</param>
    /// <remarks>
    /// 存储型号是这里的唯一来源：协议没有单独的"磁盘型号"字段，而每条
    /// <c>storage.*.N</c> 读数都带着产出它的硬件名（LHM 的磁盘名，如 <c>Ti600 1TB</c>）。
    /// 不另开一次硬件枚举，就不会出现"列表里的型号与读数来源不是同一块盘"的错配。
    /// </remarks>
    public string? HardwareOf(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        foreach (var reading in Readings)
        {
            if (string.Equals(reading.Id, id, StringComparison.Ordinal))
            {
                return reading.Hardware is { Length: > 0 } hardware ? hardware : null;
            }
        }

        return null;
    }

    /// <summary>取以 <paramref name="prefix"/> 开头（后接序号）的全部读数，按序号数值升序。</summary>
    /// <param name="prefix">例如 <c>fan.rpm</c>。</param>
    public IReadOnlyList<(int Index, string Id)> Indexed(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        var matches = new List<(int Index, string Id)>();
        foreach (var reading in Readings)
        {
            var id = reading.Id;
            if (!id.StartsWith(prefix + ".", StringComparison.Ordinal))
            {
                continue;
            }

            if (int.TryParse(id.AsSpan(prefix.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            {
                matches.Add((index, id));
            }
        }

        matches.Sort((left, right) => left.Index.CompareTo(right.Index));
        return matches;
    }
}

/// <summary>
/// 传感器快照数据源（<c>sense.read</c> 的 1 s 节拍）。
/// </summary>
public interface ISensorSnapshotSource
{
    /// <summary>取一帧读数（三态；不抛业务异常）。</summary>
    Task<UiReadResult<SensorSnapshot>> ReadAsync(CancellationToken ct);
}

/// <summary>一次 <c>gpu.rescan</c> 的结论（服务端给的两个计数）。</summary>
/// <param name="AdapterCount">
/// 重扫后服务端事实汇集里的适配器数。<b>它是"刷新后有几张卡"的唯一答案</b>：
/// 客户端不用一次 <c>sense.read</c> 的条数去反推（那份列表属于采样节拍，可能比这次重扫更旧）。
/// </param>
/// <param name="HardwareCount">
/// 重开后 LHM 顶层硬件对象数。只用于说明"适配器 0 张"到底是"树里没有 GPU"还是"树没建起来"。
/// </param>
public sealed record GpuRescanOutcome(int AdapterCount, int HardwareCount);

/// <summary>
/// GPU 适配器主动重扫（<c>gpu.rescan</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独一个接口而不是塞进 <see cref="ISensorSnapshotSource"/></b>：那条接口是"每秒取一帧"，
/// 每个测试替身都要实现它；把"重开驱动枚举"这种有副作用的动作挂上去，等于强迫所有只读替身
/// 也声明一个它们永远不会实现的能力。本仓的先例是 <c>ICurveManualBypass</c>：
/// <b>可选能力用可选接口声明</b>，调用方 <c>as</c> 探测，拿不到就退回"本版本未接入"。
/// </para>
/// <para>
/// <b>为什么用 <see cref="UiReadResult{T}"/> 而不是裸 <c>int</c></b>：刷新失败必须能说出原因
/// （"驱动打不开" / "服务没连上" / "报文坏了"），界面上是"重新枚举失败：&lt;原因&gt;"。
/// 一个裸 <c>int</c> 只能把失败折成 0 或 -1，而 0 会被显示成"共 0 张显卡"——
/// 与"刷新失败"是两句完全不同的话。
/// </para>
/// </remarks>
public interface IGpuRescanSource
{
    /// <summary>请服务端重开一次驱动枚举；返回重扫后的适配器数（三态，不抛业务异常）。</summary>
    Task<UiReadResult<GpuRescanOutcome>> RescanAdaptersAsync(CancellationToken ct);
}

/// <summary>真实实现：<c>sense.read</c> → <see cref="ReadingsDto"/> → <see cref="SensorSnapshot"/>。</summary>
public sealed class AgentSensorSnapshotSource(IAgentChannel channel, IAgentChannel? telemetry = null) : ISensorSnapshotSource, IGpuRescanSource
{
    private readonly IAgentChannel _channel = channel ?? throw new ArgumentNullException(nameof(channel));

    /// <inheritdoc />
    public async Task<UiReadResult<SensorSnapshot>> ReadAsync(CancellationToken ct)
    {
        // Never move the lease, GPU rescan, SMART or any writes onto the sampler.
        var source = telemetry is { IsConnected: true } ? telemetry : _channel;
        var response = await source.SendAsync(ProtocolOps.SenseRead, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<SensorSnapshot>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<SensorSnapshot>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<SensorSnapshot>.Unavailable(UiFailure.Key("S.Ipc.MissingData"));
        }

        ReadingsDto? dto;
        try
        {
            dto = data.Deserialize<ReadingsDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return UiReadResult<SensorSnapshot>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }

        if (dto is null)
        {
            return UiReadResult<SensorSnapshot>.Unavailable(UiFailure.Key("S.Ipc.EmptyPayload"));
        }

        // GPU 适配器：旧服务端没有该字段时保持空集合（页面显示"读取中…"，不编造型号）。
        var adapters = TryReadAdapters(data);

        if (dto.Readings is { } readings)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (readings.Any(r => r is null || string.IsNullOrWhiteSpace(r.Id) || !ids.Add(r.Id)))
                return UiReadResult<SensorSnapshot>.Unavailable(UiFailure.Key("S.Ipc.ParseFailed"));
        }
        return UiReadResult<SensorSnapshot>.Ok(new SensorSnapshot(dto.Readings ?? [], adapters));
    }

    /// <inheritdoc />
    /// <remarks>
    /// 失败原因分三类，界面上一律显示成"重新枚举失败：&lt;原因&gt;"：
    /// 传输层（通道给出的人话，例如连接断开）、服务端业务码（<see cref="IpcErrorText.Describe"/>，
    /// 例如 <c>DriverUnavailable</c>）、报文形态坏（缺 <c>data</c> / 解析不了）。
    /// 最后两类里"报文形态坏"的两句话走资源键——它们要上屏，不能在客户端写死中文。
    /// </remarks>
    public async Task<UiReadResult<GpuRescanOutcome>> RescanAdaptersAsync(CancellationToken ct)
    {
        var response = await _channel.SendAsync(ProtocolOps.GpuRescan, args: null, ct).ConfigureAwait(false);
        if (!response.IsOk)
        {
            return UiReadResult<GpuRescanOutcome>.Unavailable(response.Failure);
        }

        var frame = response.Value!;
        if (!frame.Ok)
        {
            return UiReadResult<GpuRescanOutcome>.Unavailable(UiFailure.Key(IpcErrorText.KeyFor(frame.Code)));
        }

        if (frame.Data is not { } data)
        {
            return UiReadResult<GpuRescanOutcome>.Unavailable(UiFailure.Key("S.Gpu.Rescan.NoData"));
        }

        GpuRescanDto? dto;
        try
        {
            dto = data.Deserialize<GpuRescanDto>(ProtocolJson.Options);
        }
        catch (JsonException)
        {
            return UiReadResult<GpuRescanOutcome>.Unavailable(UiFailure.Key("S.Gpu.Rescan.BadPayload"));
        }

        if (dto is null)
        {
            return UiReadResult<GpuRescanOutcome>.Unavailable(UiFailure.Key("S.Gpu.Rescan.NoData"));
        }

        return UiReadResult<GpuRescanOutcome>.Ok(new GpuRescanOutcome(dto.Adapters, dto.Hardware));
    }

    /// <summary>读取 <c>data.gpuAdapters</c>（V0.07 契约），兼容旧版 <c>data.gpu.adapters</c>。</summary>
    /// <remarks>
    /// <b>必须先读顶层 <c>gpuAdapters</c></b>：线上字段是 camelCase 的平级数组，
    /// 而这里曾按 <c>gpu.adapters</c> 找，永远找不到 → 列表恒空 → GPU 页退回"主适配器"文案。
    /// 旧键保留只为了不让旧服务端彻底失去列表；两者都无 → 空集合（页面显示"读取中…"）。
    /// </remarks>
    private static IReadOnlyList<GpuAdapterView> TryReadAdapters(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (data.TryGetProperty("gpuAdapters", out var current))
        {
            return GpuAdapterView.Parse(current);
        }

        return data.TryGetProperty("gpu", out var gpu)
            && gpu.ValueKind == JsonValueKind.Object
            && gpu.TryGetProperty("adapters", out var legacy)
                ? GpuAdapterView.Parse(legacy)
                : [];
    }
}

/// <summary>"本版本未接入"实现：恒 <see cref="UiReadStatus.NotConnected"/>。</summary>
/// <remarks>
/// 保留它有两个用途：单测需要一个不碰管道的稳定实现；<c>MainWindow.CreatePages</c> 在
/// 没有任何数据源时退回占位页，而不是画一张全 <c>--</c> 的真页面（后者会被读成硬件故障）。
/// </remarks>
public sealed class NotConnectedSensorSnapshotSource : ISensorSnapshotSource, IGpuRescanSource
{
    /// <summary>唯一实例（无状态）。</summary>
    public static NotConnectedSensorSnapshotSource Instance { get; } = new();

    /// <inheritdoc />
    public Task<UiReadResult<SensorSnapshot>> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<SensorSnapshot>.NotConnected);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 明确声明"本版本没有客户端"，而不是回一个 0 张卡的成功——那会让 GPU 页的刷新按钮
    /// 在未接线时显示"共 0 张显卡"，用户会以为机器里的卡全掉了。
    /// </remarks>
    public Task<UiReadResult<GpuRescanOutcome>> RescanAdaptersAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(UiReadResult<GpuRescanOutcome>.NotConnected);
    }
}

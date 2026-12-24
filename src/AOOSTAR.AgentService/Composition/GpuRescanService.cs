using AOOSTAR.AgentService.Host;
using AOOSTAR.Adapters.Lhm;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

namespace AOOSTAR.AgentService.Composition;

/// <summary>
/// <c>gpu.rescan</c> 的生产实现：重开 LHM 硬件树 + 立刻取一帧刷新适配器事实。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么"重开"和"取帧"必须在同一处完成</b>：重开之后事实汇集里的 <see cref="LiveFacts.GpuAdapters"/>
/// 仍然是<b>上一帧</b>推导出来的列表。若只重开不取帧，UI 点完刷新仍看到旧列表（要等下一个采样节拍，
/// 而在采样被回退抢占时更久）——"点了刷新却什么都没变"正是这么来的。
/// </para>
/// <para>
/// <b>为什么取帧走 <see cref="IDeviceStack.SampleOnceAsync"/></b>：那是宿主既有的采样入口
/// （provider → 保留层 → 映射 → 跳过留痕全在它后面），在这里另开一条"直接读 LHM"的路径会让
/// 同一秒出现两个采样者，且第二个绕过了跳过留痕与保留层。1 s 泵与本次取帧靠设备门串行，
/// 因此代价只是"这一秒可能多一轮设备读"，不是并发读写。
/// </para>
/// <para>
/// <b>为什么空帧不推进缺席计数</b>：<see cref="LiveFacts.UpdateGpuAdapters"/> 内部对空帧直接返回
/// （SDS §3.3：整帧失败 ≠ 卡被拔）。所以这里只判"有没有读到"，读到就同时更新读数与适配器，
/// 读不到就保持原样——<b>绝不能</b>把空列表喂进去，否则一次重扫失败会让所有卡在 3 帧后消失。
/// </para>
/// <para>
/// <b>重扫只喂 1 帧，拔卡不会"点一下即消失"</b>：移除门限是<b>连续 3 帧缺席</b>（SDS §3.3，
/// 防一帧抖动误删）。因此"拔卡 → 点刷新"之后，列表里那张卡最长还会留约 2 s（等采样泵补两帧）。
/// 这是刻意的：让重扫去伪造 2 帧缺席等于绕过那条防抖规则，而它保护的正是"驱动偶尔少报一张卡"。
/// </para>
/// </remarks>
public sealed class GpuRescanService : IGpuRescanPort
{
    private readonly ILhmDeviceSession _session;
    private readonly IDeviceStack _devices;
    private readonly LiveFacts _facts;

    /// <summary>按会话、设备栈与事实汇集创建。</summary>
    /// <param name="session">LHM 会话（重开硬件树的唯一入口）。</param>
    /// <param name="devices">设备栈（提供既有采样入口）。</param>
    /// <param name="facts">事实汇集（读数与适配器列表的唯一写入点）。</param>
    public GpuRescanService(ILhmDeviceSession session, IDeviceStack devices, LiveFacts facts)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(facts);

        _session = session;
        _devices = devices;
        _facts = facts;
    }

    /// <inheritdoc />
    public async Task<GpuRescanResult> RescanAsync(CancellationToken ct)
    {
        bool reopened;
        try
        {
            reopened = await _session.RescanAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            // 会话已释放（服务正在停机）：不是"驱动不可用"，但也没有可重扫的对象。
            return GpuRescanResult.Failed("session-disposed");
        }

        if (!reopened)
        {
            return GpuRescanResult.Failed(_session.LastError ?? "rescan-failed");
        }

        IReadOnlyList<SensorReading> frame;
        try
        {
            frame = await _devices.SampleOnceAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：重开已经成功，取帧失败只意味着"列表要等下一个采样节拍"。
            // 此时回失败会把一次成功的重扫说成失败（用户会去查驱动），而读数照样会在 1 s 后到达。
            // 空帧与异常走同一条路径：适配器列表保持上一版，计数回 0 张会让 UI 显示"共 0 张显卡"。
            return GpuRescanResult.Ok(_facts.GpuAdapters?.Count ?? 0, _session.HardwareCount);
        }

        if (frame.Count > 0)
        {
            // 与采样泵同一顺序：先读数、再适配器。两条都取自<b>同一帧</b>，
            // 不会出现"读数里有新卡、列表里没有"的拼盘（那正是本 op 要修的状态）。
            _facts.UpdateReadings(frame);
            _facts.UpdateGpuAdapters(frame);
        }

        return GpuRescanResult.Ok(_facts.GpuAdapters?.Count ?? 0, _session.HardwareCount);
    }
}

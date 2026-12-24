using AOOSTAR.UI.Services.Diagnostics;
using AOOSTAR.UI.Services.Ipc;

namespace AOOSTAR.UI.ViewModels;

/// <summary>
/// 传感器页视图模型的公共部分：取数 → 四态文案。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么四态处理放在基类</b>：四个页面对"没读到 / 读到 / 本机没有"的处置必须一致，
/// 各写一遍就一定会有一页把三者合并（那是本批明令禁止的语义折叠）。判决只有一处，
/// 变异一次全红。
/// </para>
/// <para>
/// <b>V0.07：连接级静默（Q12）</b>：断开不再画横幅，卡片也不再冻结清屏——上一拍的值继续显示，
/// 页面状态由四态承担。断开与恢复只写 <see cref="UiLog"/>（成对记录，恢复那条带中断秒数），
/// 诊断报告因此仍能还原"这半小时里断过几次、每次多久"，而用户界面上一个字都不闪。
/// </para>
/// </remarks>
public abstract partial class SensorPageViewModel : ObservableObject
{
    private const string LogModule = "sense.read";

    private readonly ISensorSnapshotSource _source;
    private bool _inFlight;

    // 静默补偿的记账：一段中断只在开始时记一条，恢复时记一条。
    private bool _interrupted;
    private bool _everSucceeded;
    private DateTimeOffset _interruptedAt;

    /// <summary>构造。</summary>
    /// <param name="source">传感器快照数据源。</param>
    protected void ResetSamples()
    {
        _grace.Reset();
        _grace.BeginFrame(false);
    }

    protected SensorPageViewModel(ISensorSnapshotSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
    }

    /// <summary>语言切换：让所有绑定重算（M11-Z）。</summary>
    /// <remarks>
    /// 本类（含 CPU/GPU/总览）有若干"渲染期解析"的文案（读取中…、本机型不支持、总量 …），
    /// 它们不在 push 字段里、不会自己被翻译。绑定路径以 <c>Item[]</c> 方式全失效后，
    /// getter 会重新取词；卡片类文案由每秒的采样节拍在下一次 <c>Apply</c> 时刷新。
    /// </remarks>
    public void OnLanguageChanged() => OnPropertyChanged(string.Empty);

    /// <summary>拉取一帧并刷新页面。</summary>
    /// <param name="ct">取消（切页 / 关窗）。</param>
    /// <remarks>
    /// 上一拍还在飞时直接返回：1 s 节拍下叠加请求只会让显示更旧（背压，与功耗页同一套理由）。
    /// </remarks>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_inFlight)
        {
            return;
        }

        _inFlight = true;
        try
        {
            var read = await _source.ReadAsync(ct).ConfigureAwait(true);
            if (!ct.IsCancellationRequested) Apply(read);
        }
        catch (OperationCanceledException)
        {
            // 切页 / 关窗的正常路径：保留上一帧。
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 异常发生在"已经接入"的实现里 → 只能是"这一拍没读到"，不能折成"未接入"。
            Apply(UiReadResult<SensorSnapshot>.Unavailable(UiFailure.Raw(ex.Message)));
        }
        finally
        {
            _inFlight = false;
        }
    }

    /// <summary>把一次取数结论画到界面上（用例直接调用它，不必起定时器）。</summary>
    /// <param name="result">三态结论。</param>
    public void Apply(UiReadResult<SensorSnapshot> result)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Status != UiReadStatus.Ok || result.Value is not { } snapshot)
        {
            OnMissingFrame();
            MarkInterrupted(result);
            return;
        }



        // 帧级入口每帧一次：空帧只影响四态的计数，不清屏、不自增"不支持"阈值。
        _grace.BeginFrame(snapshot.Readings.Count == 0);

        if (snapshot.Readings.Count == 0)
        {
            // 空帧不改显示（SDS §2.1b）：整帧失败是服务重启/管道重建，不是"读数都没了"。
            // 继续画上一帧的卡片、汇总、逐核表与适配器列表；计数已由 BeginFrame 决定不推进。
            OnMissingFrame();
            return;
        }

        MarkRecovered();
        ShowSnapshot(snapshot);
    }

    /// <summary>画一帧有效读数。</summary>
    /// <param name="snapshot">本拍快照。</param>
    protected abstract void ShowSnapshot(SensorSnapshot snapshot);

    /// <summary>一次读取失败或返回空帧。趋势图需要断线，已有数值卡仍按宽限规则显示。</summary>
    protected virtual void OnMissingFrame() { }

    /// <summary>记下"这一拍没读到"（首次才写日志，之后逐拍沉默）。</summary>
    private void MarkInterrupted(UiReadResult<SensorSnapshot> result)
    {
        if (_interrupted)
        {
            return;
        }

        _interrupted = true;
        _interruptedAt = DateTimeOffset.Now;

        var reason = UiText.Sanitize(result.Failure.LogText);
        if (reason.Length == 0)
        {
            reason = "未提供原因";
        }

        // "尚未接入"与"中途断开"分开写：前者是装配期事实，后者才是服务/管道故障。
        UiLog.Write(LogModule, (_everSucceeded ? "读数中断：" : "读数尚未接入：") + reason);
    }

    /// <summary>记下"恢复了"（只在中断之后写一条，带中断秒数）。</summary>
    private void MarkRecovered()
    {
        if (_interrupted)
        {
            _interrupted = false;
            var seconds = Math.Max(0d, (DateTimeOffset.Now - _interruptedAt).TotalSeconds);
            var head = _everSucceeded ? "读数恢复：中断 " : "读数接入：等待 ";
            UiLog.Write(LogModule, $"{head}{seconds:F1} s");
        }

        _everSucceeded = true;
    }
}

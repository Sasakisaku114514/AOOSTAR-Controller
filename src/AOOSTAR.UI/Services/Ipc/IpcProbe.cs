using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AOOSTAR.Application.Protocol;
using AOOSTAR.Domain;

using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services.Ipc;

/// <summary>一步探测的结论。</summary>
/// <param name="Op">op 名（连接步骤为 <c>connect</c>，租约收尾为 <c>lease.release</c>）。</param>
/// <param name="ElapsedMs">该步耗时（毫秒）。</param>
/// <param name="Status">
/// <see cref="IpcProbe.StatusOk"/> / <see cref="IpcProbe.StatusUnavailable"/> /
/// <see cref="IpcProbe.StatusNotConnected"/> / <see cref="IpcProbe.StatusException"/>。
/// </param>
/// <param name="Code">服务端错误码数值；拿不到数值（传输层失败、前置未执行）为 <c>null</c>——
/// 探测报告只记录事实，不把"没测到"折成"成功"或"失败"中的任何一个。</param>
/// <param name="Summary">摘要：读数统计、通道号、人能读的错误文案等。</param>
public sealed record IpcProbeStep(string Op, int ElapsedMs, string Status, int? Code, string? Summary);

/// <summary>顶层汇总。</summary>
/// <param name="Total">总步数。</param>
/// <param name="Failed">非 Ok 的步数。</param>
/// <param name="Ok">是否全绿（决定进程退出码 0/1）。</param>
public sealed record IpcProbeSummary(int Total, int Failed, bool Ok);

/// <summary>落盘 JSON 的顶层结构。</summary>
/// <param name="Ts">报告生成时刻（UTC，ISO 8601）。</param>
/// <param name="Steps">全部步骤结论（按执行顺序）。</param>
/// <param name="Summary">汇总。</param>
/// <param name="TotalMs">探测总耗时（毫秒）。</param>
public sealed record IpcProbeReport(string Ts, IReadOnlyList<IpcProbeStep> Steps, IpcProbeSummary Summary, long TotalMs);

/// <summary>
/// <c>ipcprobe=&lt;json 路径&gt;</c>：启动后把 IPC 全链路（连接 → 读 → 探测 → 接管 → 下发 → 交还）
/// 完整跑一遍，每一步的结论写进 JSON 后退出（370 真机联调用）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么走数据源而不是裸发 op</b>：要验证的是"UI 的真实路径能不能走通"，而租约申请、
/// 写前必取版本、Stale 重取这些环节都封装在 <see cref="AgentFanControlSource"/> 里——
/// 裸发 op 等于绕开被测对象自测。失败也照走完：接管被租约/能力闸挡住时，
/// 后续步骤如实记"未执行"，这份 JSON 仍然完整——<b>被服务端拒绝本身就是有价值的诊断结果</b>。
/// </para>
/// <para>
/// <b>为什么 fan.set 不复用第 2 步的 stateVersion</b>：接管会使控制状态 Auto→Manual 且租约
/// 持有者变化，服务端的 StateStore 对这两件事都会 +1（SDS §3.6 I5）——拿接管前的版本
/// 硬写必被判 Stale。产品路径（<see cref="AgentFanControlSource.SetDutyAsync"/>）写前现取，
/// 探测要验证的正是这条路径。
/// </para>
/// <para>
/// <b>为什么任何异常都折成一步而不是让进程崩</b>：这份 JSON 是探测存在的全部意义——
/// 崩了就没有 JSON，370 现场只能重跑一遍。
/// </para>
/// </remarks>
public static class IpcProbe
{
    /// <summary>该步成功。</summary>
    public const string StatusOk = "Ok";

    /// <summary>该步被拒/传输失败/前置失败未执行（摘要里有人能读的原因）。</summary>
    public const string StatusUnavailable = "Unavailable";

    /// <summary>连接就绪等待超时（只用于 connect 步骤）。</summary>
    public const string StatusNotConnected = "NotConnected";

    /// <summary>该步抛出了协议/IO 之外的意外异常。</summary>
    public const string StatusException = "Exception";

    /// <summary>探测用固定下发值：30 % 够低（多数机型噪声下），也足以证明写入链路通。</summary>
    internal const double ProbePercent = 30;

    /// <summary>写后等转速响应再读 <c>fan.rpm.N</c> 的间隔。</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2);

    /// <summary>报告的序列化配置：小驼峰、缩进、中文原样输出（报告是给人贴工单的）。</summary>
    private static readonly JsonSerializerOptions ReportOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>生产入口：启动真实客户端、等握手（≤10 s）、跑全链路、落盘。</summary>
    /// <returns>全链路是否成功（退出码 0/1 的依据；报告写不出来也算失败）。</returns>
    public static async Task<bool> RunAsync(
        AgentIpcClient client,
        string outputPath,
        bool allowHardwareWrites = false)
    {
        return await RunCoreAsync(
            client,
            outputPath,
            [await ConnectStepAsync(client).ConfigureAwait(false)],
            SettleDelay,
            allowHardwareWrites).ConfigureAwait(false);
    }

    /// <summary>
    /// 可测核心：连接结论由 <paramref name="prefix"/>（<c>connect</c> 步骤）表达，
    /// 其余九步无论如何都跑——探测的价值是"整条链路每一环都有结论"，不是在第一环就放弃。
    /// </summary>
    internal static async Task<bool> RunCoreAsync(
        IAgentChannel channel,
        string outputPath,
        IReadOnlyList<IpcProbeStep> prefix,
        TimeSpan settleDelay,
        bool allowHardwareWrites = false)
    {
        var steps = new List<IpcProbeStep>(prefix);
        var total = Stopwatch.StartNew();
        try
        {
            await RunStepsAsync(channel, steps, settleDelay, allowHardwareWrites).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 各步内部已经折过一次；到这里的异常发生在步骤骨架本身（理论上到不了），
            // 但兜底原则不变：宁可 JSON 里多一条 Exception，也不让进程带着空手崩掉。
            steps.Add(new IpcProbeStep("probe", 0, StatusException, null, ex.GetType().Name + ": " + ex.Message));
        }
        finally
        {
            total.Stop();
        }

        var report = new IpcProbeReport(
            DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            steps,
            new IpcProbeSummary(
                steps.Count,
                steps.Count(step => step.Status != StatusOk),
                steps.All(step => step.Status == StatusOk)),
            total.ElapsedMilliseconds);

        // 退出码要看两件事：步骤全绿（Summary.Ok）且 JSON 真的落了盘。
        // JSON 写不出来时报告的 Ok 是不可信的——现场拿不到文件，进程仍按失败退出。
        return WriteReport(outputPath, report) && report.Summary.Ok;
    }

    /// <summary>第 1 步：启动客户端并等连接就绪（≤10 s，与预认证窗口一致）。</summary>
    private static async Task<IpcProbeStep> ConnectStepAsync(AgentIpcClient client)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            client.Start();
            using var deadline = new CancellationTokenSource(AgentIpcClient.PreAuthTimeout);
            while (!client.IsConnected)
            {
                await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            }

            clock.Stop();
            return new IpcProbeStep("connect", (int)clock.ElapsedMilliseconds, StatusOk, 0, "已连接");
        }
        catch (OperationCanceledException)
        {
            clock.Stop();
            return new IpcProbeStep(
                "connect",
                (int)clock.ElapsedMilliseconds,
                StatusNotConnected,
                null,
                "等待连接超时（10 s）" + (client.LastFailure is { } failure ? "：" + failure : string.Empty));
        }
    }

    /// <summary>第 2–10 步（连接之外的整条链路）。</summary>
    private static async Task RunStepsAsync(
        IAgentChannel channel,
        List<IpcProbeStep> steps,
        TimeSpan settleDelay,
        bool allowHardwareWrites)
    {
        var states = new AgentControlStateSource(channel);
        var sensors = new AgentSensorSnapshotSource(channel);
        var caps = new AgentCapabilitySource(channel);
        await using var fan = new AgentFanControlSource(channel, states);
        // 功耗走**独立租约**：power.apply 的门禁链是值域/温度闸/确认闸，不依赖风扇租约；
        // 复用同一个 ControlLease 会在两次 DisposeAsync 时重复释放（两个源都 dispose 租约）。
        await using var power = new AgentPowerControlSource(channel, new ControlLease(channel), states);

        // 2. state.get：拿 stateVersion 基准与控制状态（fan.set 的版本由写路径现取，见类注释）。
        await StepAsync(steps, ProtocolOps.StateGet, async () =>
        {
            var result = await states.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (!result.IsOk)
            {
                return Fail(result);
            }

            return OutcomeOk(
                "stateVersion=" + result.Value!.StateVersion.ToString(CultureInfo.InvariantCulture)
                + " control=" + result.Value.ControlState);
        });

        // 3. sense.read：统计数量 + 前 8 条；value 为 null 原样记 null，绝不折成 0。
        await StepAsync(steps, ProtocolOps.SenseRead, async () =>
        {
            var result = await sensors.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (!result.IsOk)
            {
                return Fail(result);
            }

            return OutcomeOk(SummarizeReadings(result.Value!.Readings, sampleLimit: 8));
        });

        // 4. cap.get：Supported 清单 + 总数。
        await StepAsync(steps, ProtocolOps.CapGet, async () =>
        {
            var result = await caps.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            if (!result.IsOk)
            {
                return Fail(result);
            }

            var supported = result.Value!.Entries
                .Where(entry => entry.State == CapabilityState.Supported)
                .Select(entry => entry.FeatureId)
                .ToList();
            return OutcomeOk(
                "total=" + result.Value.Entries.Count.ToString(CultureInfo.InvariantCulture)
                + " supported=" + supported.Count.ToString(CultureInfo.InvariantCulture)
                + " [" + string.Join(", ", supported) + "]");
        });

        // 5. fan.probe：可写性 / 范围 / 通道数。
        await StepAsync(steps, ProtocolOps.FanProbe, async () =>
        {
            var result = await fan.ProbeAsync(CancellationToken.None).ConfigureAwait(false);
            if (!result.IsOk)
            {
                return Fail(result);
            }

            var info = result.Value!;
            return OutcomeOk(
                "isWritable=" + (info.IsWritable ? "true" : "false")
                + " min=" + Format(info.MinPercent)
                + " max=" + Format(info.MaxPercent)
                + " channels=" + info.Channels.Count.ToString(CultureInfo.InvariantCulture));
        });

        if (!allowHardwareWrites)
        {
            steps.Add(new IpcProbeStep(
                "hardware-write",
                0,
                StatusOk,
                0,
                "只读探测完成：未申请控制租约，未执行风扇或功耗写入。")); // i18n:ignore 诊断报告输出
            return;
        }

        // 6. fan.takeover：不传 channel，让服务端选（与"服务端此刻受控通道"保持一致）。
        var probeChannel = (int?)null;
        await StepAsync(steps, ProtocolOps.FanTakeover, async () =>
        {
            var result = await fan.TakeoverAsync(channel: null, CancellationToken.None).ConfigureAwait(false);
            if (!result.IsOk)
            {
                return Fail(result);
            }

            probeChannel = result.Value!.Channel;
            return OutcomeOk(
                "channel=" + probeChannel.Value.ToString(CultureInfo.InvariantCulture)
                + " mode=" + result.Value.ControlMode
                + " isWritable=" + (result.Value.IsWritable ? "true" : "false"));
        });

        if (probeChannel is { } channelIndex)
        {
            // 7. fan.set 30 %：applied/readback/新 stateVersion；被拒时记录错误码（这是诊断结果）。
            await StepAsync(steps, ProtocolOps.FanSet, async () =>
            {
                var result = await fan.SetDutyAsync(channelIndex, ProbePercent, CancellationToken.None).ConfigureAwait(false);
                if (!result.IsOk)
                {
                    return Fail(result);
                }

                var write = result.Value!;
                return write.Succeeded
                    ? OutcomeOk(
                        "applied=" + Format(write.Applied)
                        + " readback=" + Format(write.Readback)
                        + " stateVersion=" + write.StateVersion.ToString(CultureInfo.InvariantCulture),
                        (int)write.Code)
                    : Fail(write.Code);
            });

            // 7.5 fan.curve：自定义曲线（M9.1 新 op）。放在 fan.set 之后、交还固件之前，
            // 这样"接管成功 → 定点 → 曲线 → 读数 → 交还"整条产品链路都被自动覆盖；
            // 曲线本身用最小合法点集（3 点、满足 15%/斜率/单调约束），失败即暴露契约问题。
            await StepAsync(steps, ProtocolOps.FanCurve, async () =>
            {
                var points = new[]
                {
                    new FanCurvePoint(30, 25),
                    new FanCurvePoint(60, 50),
                    new FanCurvePoint(100, 100),
                };
                var result = await fan.SetCurveAsync(points, CancellationToken.None).ConfigureAwait(false);
                if (!result.IsOk)
                {
                    return Fail(result);
                }

                var curve = result.Value!;
                return OutcomeOk(
                    "points=" + points.Length.ToString(CultureInfo.InvariantCulture)
                    + " applied=" + Format(curve.Applied)
                    + " effective=" + Format(curve.Effective));
            });

            // 8. 等 2 s 再 sense.read，记录接管后的 fan.rpm.N（转速响应需要一两拍）。
            await StepAsync(steps, ProtocolOps.SenseRead, async () =>
            {
                await Task.Delay(settleDelay, CancellationToken.None).ConfigureAwait(false);
                var result = await sensors.ReadAsync(CancellationToken.None).ConfigureAwait(false);
                if (!result.IsOk)
                {
                    return Fail(result);
                }

                var rpm = result.Value!.Readings
                    .Where(reading => reading.Id.StartsWith(SensorIds.FanRpmPrefix + ".", StringComparison.Ordinal))
                    .Select(reading => reading.Id + "=" + Format(reading.Value) + reading.Unit)
                    .ToList();
                return OutcomeOk(rpm.Count > 0 ? string.Join("; ", rpm) : "无 fan.rpm 读数");
            });

            // 9. fan.default 交还固件（成功时内部会顺带释放租约）。
            await StepAsync(steps, ProtocolOps.FanDefault, async () =>
            {
                var result = await fan.ReturnToFirmwareAsync(channelIndex, CancellationToken.None).ConfigureAwait(false);
                if (!result.IsOk)
                {
                    return Fail(result);
                }

                var write = result.Value!;
                return write.Succeeded ? OutcomeOk("ok", (int)write.Code) : Fail(write.Code);
            });
        }
        else
        {
            // 接管没成，第 7–9 步（含 7.5 fan.curve）没有可用的通道号。照实记"未执行"而不是留空：
            // 报告的步数必须恒定，370 现场才知道该看哪几行。
            // fan.curve 的占位漏过一次：成功路径 11 步、失败路径 10 步，两边对不上，
            // 现场按行号看报告会错位一格——加步骤时两个分支必须同时改。
            steps.Add(new IpcProbeStep(ProtocolOps.FanSet, 0, StatusUnavailable, null, "前置 fan.takeover 未成功，未执行"));
            steps.Add(new IpcProbeStep(ProtocolOps.FanCurve, 0, StatusUnavailable, null, "前置 fan.takeover 未成功，未执行"));
            steps.Add(new IpcProbeStep(ProtocolOps.SenseRead, 0, StatusUnavailable, null, "前置 fan.takeover 未成功，未执行"));
            steps.Add(new IpcProbeStep(ProtocolOps.FanDefault, 0, StatusUnavailable, null, "前置 fan.takeover 未成功，未执行"));
        }

        // 10. 释放租约（若持有）。交还成功时上面已内部释放，这一步是失败路径与"只接管未下发"的兜底。
        await StepAsync(steps, ProtocolOps.LeaseRelease, async () =>
        {
            if (!fan.IsLeaseHeld)
            {
                return OutcomeOk("未持有租约，跳过");
            }

            await fan.ReleaseLeaseAsync(CancellationToken.None).ConfigureAwait(false);
            return OutcomeOk("已释放");
        });

        // 11. power.apply：验证"能力闸放开 + 写入真的到达 provider"。
        // 为什么是 balanced(40/45/54)：它是**降档**（低于出厂 BIOS 54/65/54），不需要确认闸，
        // 也不会把硬件推到更高功耗。探测结束后用 AOOSTAR.PowerGate restore 复位。
        // 为什么放在风扇租约释放之后：功耗写入走自己的门禁链（值域/温度闸/确认闸），不依赖风扇租约。
        // **超时必须 ≥ 90 s**：这条链路包含温度采样 + 写入 + 60 s 稳定性读回窗口，
        // 实测 370 上从 attempt 到 done 用了 61 s；用默认的 10 s 会永远报"等待服务端响应超时"，
        // 看起来像失败，其实服务端随后会正常提交。
        await StepAsync(steps, ProtocolOps.PowerApply, async () =>
        {
            using var powerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var result = await power
                .ApplyPresetAsync("balanced", userConfirmed: true, autoApplyOnBoot: null, powerTimeout.Token)
                .ConfigureAwait(false);
            if (!result.IsOk)
            {
                return Fail(result);
            }

            var write = result.Value!;
            if (!write.Succeeded)
            {
                // 被门禁拒绝时 reason 才是关键信息（例如 denied:capability-unsupported）
                return Fail(write.Code);
            }

            return OutcomeOk(
                "preset=balanced readback1s="
                + (write.Readback1s?.ToString(CultureInfo.InvariantCulture) ?? "null")
                + " reason=" + write.Reason);
        });
    }

    /// <summary>把一步包起来：计时 + 任何意外异常都折成一步结论，绝不让探测进程崩。</summary>
    private static async Task StepAsync(List<IpcProbeStep> steps, string op, Func<Task<Outcome>> action)
    {
        var clock = Stopwatch.StartNew();
        Outcome outcome;
        try
        {
            outcome = await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            outcome = new Outcome(StatusException, null, ex.GetType().Name + ": " + ex.Message);
        }

        clock.Stop();
        steps.Add(new IpcProbeStep(op, (int)clock.ElapsedMilliseconds, outcome.Status, outcome.Code, outcome.Summary));
    }

    /// <summary>把读数列表折成一行摘要（前 <paramref name="sampleLimit"/> 条样本）。</summary>
    private static string SummarizeReadings(IReadOnlyList<ReadingDto> readings, int sampleLimit)
    {
        static string Format(ReadingDto reading) =>
            reading.Id + "=" + (reading.Value is { } value
                ? value.ToString("0.###", CultureInfo.InvariantCulture)
                : "null") + reading.Unit;

        var samples = readings.Take(sampleLimit).Select(Format).ToList();

        // GPU 温度单独补进摘要：它可能排在前 8 条之外，而"核显/外接卡到底有没有温度"
        // 恰好是验收与工单里最常被问到的一项（V0.1.0 新增 WDDM 通道后更是如此）。
        samples.AddRange(readings
            .Where(reading => reading.Id.Contains("gpu.", StringComparison.Ordinal)
                              && reading.Id.EndsWith(".temperature", StringComparison.Ordinal))
            .Select(Format));

        return "count=" + readings.Count.ToString(CultureInfo.InvariantCulture) + " " + string.Join("; ", samples.Distinct());
    }

    private static string Format(double? value) =>
        value is { } v ? v.ToString("0.###", CultureInfo.InvariantCulture) : "null";

    private static Outcome OutcomeOk(string summary, int code = 0) => new(StatusOk, code, summary);

    /// <summary>数据源失败：状态照抄三态，原因（人能读）进摘要。</summary>
    private static Outcome Fail<T>(UiReadResult<T> result)
        where T : class =>
        new(
            result.Status == UiReadStatus.NotConnected ? StatusNotConnected : StatusUnavailable,
            null,
            result.Failure.Value);

    /// <summary>写类操作的业务失败：数值错误码 + 人能读的文案都保留。</summary>
    private static Outcome Fail(ErrorCode code) =>
        new(
            StatusUnavailable,
            (int)code,
            LocalizedText.Format("S.Ipc.WithCode",
                ("reason", IpcErrorText.Describe(code)),
                ("code", ((int)code).ToString(CultureInfo.InvariantCulture))));

    private sealed record Outcome(string Status, int? Code, string Summary);

    private static bool WriteReport(string outputPath, IpcProbeReport report)
    {
        try
        {
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // UTF-8 无 BOM：这份文件给脚本与人工 diff 用，BOM 只会添乱。
            File.WriteAllText(
                outputPath,
                JsonSerializer.Serialize(report, ReportOptions),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 写不出来（路径不可写是诊断现场最常见的环境问题）：进程仍按失败退出，
            // 细节进调试输出——没有文件可写时，往"要写的文件"里记错误是循环依赖。
            Debug.WriteLine("ipcprobe 写报告失败：" + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }
}

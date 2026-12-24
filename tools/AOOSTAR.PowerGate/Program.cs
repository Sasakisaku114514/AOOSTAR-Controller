using System.Globalization;
using System.Text.Json;
using AOOSTAR.Adapters.Smu;
using AOOSTAR.Adapters.Smu.PawnIo;
using AOOSTAR.Application.Power;
using AOOSTAR.Domain;
using AOOSTAR.Domain.Ports;
using AOOSTAR.Domain.Power;
using AOOSTAR.Infrastructure.Power;
using AOOSTAR.Infrastructure.Devices;

namespace AOOSTAR.PowerGate;

/// <summary>
/// 功耗门禁运行器（P0-R3 批 3 / G4-G5 取证工具）：把 <see cref="PowerLimitService"/> 的
/// 四道门（厂商锁 → AC → 基线 → 区间）直接装进一个控制台，供 370 在服务进程之外执行
/// 真实 SMU 写与取证。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这个工具存在</b>：G4/G5 需要真实写，但 IPC 的 capability 闸要求 FR-05=Supported，
/// 而 Supported 又要 G4 的实测证据——同一进程内互为前提，构成死循环。解法是在服务之外
/// 直构生产写通路：<b>复用生产类、不复制任何门禁逻辑</b>，因此 395 的三层硬闸
/// （<c>AOOSTAR_ALLOW_SMU_WRITE=1</c> / 型号白名单 / 编译期通道）在 provider 里原样生效——
/// 395 上缺解锁变量时 apply 恒 NotSupported 且零写，这是结构保证，不是操作纪律。
/// </para>
/// <para>
/// <b>为什么不经过 RequestDispatcher</b>：分派器承载的是租约/凭证/能力等会话语义；
/// 门禁运行器的调用方就是持锁的运维会话本身。绕过的是 capability，<b>绕不过</b>四道门与
/// provider 内部的事务语义（写前快照、方向化写入、读回、封印）——它们在 <see cref="SmuPowerLimitProvider"/>
/// 内部，本工具与主服务共用同一份实现。
/// </para>
/// <para>
/// <b>输出约定</b>：全部结果以 JSON 打到 stdout（370 取证脚本消费）；审计串与诊断打到 stderr，
/// 不污染 stdout 的 JSON 流。退出码：0 成功、1 操作失败（JSON 照打，失败细节在 JSON 里）、2 用法错误。
/// 注意（370 取证脚本）：`diff` 的退出码 1 表示"判据命中差异"（取证发现，正常路径），
/// 不是工具故障；"门禁拒绝"（如白名单未解析）与"通道失败"都以 JSON 字段区分，别只看退出码。
/// </para>
/// <para>
/// <b>发布</b>：framework-dependent；<c>dotnet publish -c Release -p:AOOSTAR_SMU_CHANNEL=1</c>
/// （RID 不流经 ProjectReference 的既知问题，必须显式传编译期开关，否则通道被剔除）。
/// </para>
/// </remarks>
internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        try
        {
            return args[0] switch
            {
                "snapshot" => RunSnapshot(RestAt(args)),
                "read" => RunRead(),
                "apply" => await RunApplyCoreAsync(RestAt(args)).ConfigureAwait(false),
                "preset" => await RunPresetCoreAsync(RestAt(args)).ConfigureAwait(false),
                "restore" => await RunRestoreCoreAsync().ConfigureAwait(false),
                "diff" => RunDiff(RestAt(args)),
                "sample" => await RunSampleAsync(RestAt(args)).ConfigureAwait(false),
                "raw-send" => RunRawSend(RestAt(args)),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine("用法错误：" + ex.Message);
            PrintUsage();
            return 2;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 收敛理由：取证工具不能带着未处理异常崩掉——哪怕失败也要留一份 JSON，
            // 否则 370 的取证脚本只拿到退出码，拿不到"失败发生在哪一步"。
            Emit(new { command = "error", fault = ex.GetType().Name, detail = ex.Message });
            return 1;
        }
    }

    // ─────────────────────────────────────── raw-send：M10-0 通道实验（直连邮箱，绕过 provider）

    /// <summary>
    /// M10-0 通道实验：直接向 SMU 发限额写命令，逐条打印 <c>status</c> 与 <b>6 个响应字</b>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么绕过 provider</b>：本实验要回答的是"模块与固件认不认这条写"，
    /// 而不是"四道门放不放行"。provider 在读回不符时会立刻封印（这是它的正确行为），
    /// 而实验恰恰要观察"写了但没生效"这个中间态——所以必须直连 <see cref="ISmuMailbox"/>。
    /// </para>
    /// <para>
    /// <b>为什么打印 6 个响应字</b>：只写"通过/失败"无法区分
    /// "命令被接受但值被忽略" 与 "命令本身被拒"；响应字是唯一能证伪的原始证据。
    /// </para>
    /// <para>
    /// <b>用法</b>：
    /// <c>raw-send --channel mp1|rsmu|both --stapm 15000 --fast 20000 --slow 18000 [--verify]</c>；
    /// 单条模式 <c>raw-send --channel mp1 --opcode 0x14 --mw 15000</c>。
    /// 只给部分分量时，未给的分量不动。
    /// </para>
    /// </remarks>
    private static int RunRawSend(string[] args)
    {
        var channel = RequireOption(args, "--channel").ToLowerInvariant();
        if (channel is not ("mp1" or "rsmu" or "both"))
        {
            throw new UsageException("--channel 只能是 mp1 / rsmu / both");
        }

        var verify = args.Contains("--verify", StringComparer.Ordinal);

        // 分量 → (MP1 opcode, RSMU opcode)。两套编号是同一语义在不同邮箱上的编号，
        // 这正是本次实验要验证的差异点。
        var specs = new List<(string Label, uint Mp1, uint Rsmu, int Milliwatts)>();
        if (HasOption(args, "--opcode"))
        {
            var opcode = ParseHexOption(args, "--opcode");
            specs.Add(("single", opcode, opcode, ParseIntOption(args, "--mw", 0)));
        }
        else
        {
            if (HasOption(args, "--stapm"))
            {
                specs.Add(("stapm-limit", SmuCommandIds.Stapm, SmuCommandIds.StapmRsmu, ParseIntOption(args, "--stapm", 0)));
            }

            if (HasOption(args, "--fast"))
            {
                specs.Add(("fast-limit", SmuCommandIds.PptFast, SmuCommandIds.PptFastRsmu, ParseIntOption(args, "--fast", 0)));
            }

            if (HasOption(args, "--slow"))
            {
                specs.Add(("slow-limit", SmuCommandIds.PptSlow, SmuCommandIds.PptSlowRsmu, ParseIntOption(args, "--slow", 0)));
            }
        }

        if (specs.Count == 0)
        {
            throw new UsageException("至少给一个 --stapm/--fast/--slow，或 --opcode + --mw");
        }

        // 准入判定：写闸 + 值域 + 通道与 opcode 匹配（判定逻辑在 RawSendPolicy，可被用例钉死）。
        //
        // 为什么放在发送之前、并且"任一条不过就整体拒绝"：
        // ① 闸是结构性的——PowerGate 随交付包发布，任何解压 zip 的人都能在任意机器上跑它，
        //    只靠"我记得设环境变量"不是保证；
        // ② 值域与通道匹配防的是"手滑发出的荒谬写"（0 mW / 负数转 uint / 把 MP1 命令发到 RSMU），
        //    这些在 395 上完全测不出后果、在 370 上是真实硬件写入；
        // ③ 部分发送会让"这次实验到底有没有写"变得无法回答，而实验结论就是本工具的全部价值。
        // Standalone channel experiments use a legacy range and cannot enforce
        // the separate sustained and burst limits on Strix Halo.
        if (SmuFamilyGate.ReadCpuIdentity() is { Family: 0x1A, Model: 0x70 })
        {
            Emit(new { command = "raw-send", ok = false, detail = "requires-power-limit-service" });
            return 1;
        }
        var gate = new SmuWriteGate(new SmuFamilyGate()).Evaluate();
        foreach (var (label, mp1, rsmu, milliwatts) in specs)
        {
            var decision = RawSendPolicy.Check(gate.Allowed, gate.Detail, channel, mp1, rsmu, milliwatts);
            if (!decision.Allowed)
            {
                Emit(new { command = "raw-send", ok = false, step = label, detail = decision.Detail });
                return 1;
            }
        }

        var mailbox = CreateMailbox(out _);
        if (!mailbox.IsChannelReady)
        {
            Emit(new { command = "raw-send", ok = false, detail = "channel-not-ready:" + mailbox.ChannelDetail });
            return 1;
        }

        var writes = new List<object>();
        foreach (var (label, mp1, rsmu, milliwatts) in specs)
        {
            if (channel is "mp1" or "both")
            {
                writes.Add(SendOne(mailbox, label, "mp1", mp1, milliwatts));
            }

            if (channel is "rsmu" or "both")
            {
                writes.Add(SendOne(mailbox, label, "rsmu", rsmu, milliwatts));
            }
        }

        object? verifyResult = null;
        if (verify)
        {
            var table = mailbox.ReadPowerTable();
            verifyResult = new
            {
                ok = table.Ok,
                version = "0x" + table.Version.ToString("X8", CultureInfo.InvariantCulture),
                stapm = table.StapmW,
                fast = table.FastW,
                slow = table.SlowW,
                detail = table.Detail,
            };
        }

        Emit(new { command = "raw-send", ok = true, channel, writes, verify = verifyResult });
        return 0;
    }

    /// <summary>发一条命令并把它的一切可观测事实原样回传（不判定、不重试、不封印）。</summary>
    private static object SendOne(ISmuMailbox mailbox, string label, string channel, uint opcode, int milliwatts)
    {
        var execution = mailbox.Send(opcode, unchecked((uint)milliwatts));
        return new
        {
            label,
            channel,
            opcode = "0x" + opcode.ToString("X2", CultureInfo.InvariantCulture),
            milliwatts,
            status = execution.Status.ToString(),
            detail = execution.Detail,
            // 6 个响应字逐字打印：区分"被接受"与"被吞"的唯一原始证据。
            rsp = execution.Output.Select(v => "0x" + v.ToString("X16", CultureInfo.InvariantCulture)).ToArray(),
        };
    }

    private static bool HasOption(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.Ordinal));

    private static uint ParseHexOption(string[] args, string name)
    {
        var raw = RequireOption(args, name).Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
        if (!uint.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            throw new UsageException("参数 " + name + " 不是合法的十六进制：" + raw);
        }

        return value;
    }

    // ─────────────────────────────────────────────── snapshot：读三元组 + 全量 dump（零写）

    private static int RunSnapshot(string[] args)
    {
        var outPath = RequireOption(args, "--out");

        var mailbox = CreateMailbox(out var executor);
        var table = mailbox.ReadPowerTable();
        if (!table.Ok)
        {
            Emit(new { command = "snapshot", ok = false, detail = table.Detail });
            return 1;
        }

        // 与 SmuProbe --dump 等价的取数路径：全表 read（update 已在 ReadPowerTable 内做过），
        // 没有 send 路径——snapshot 的零写是结构事实。
        var dump = executor.Execute("ioctl_read_pm_table", Array.Empty<ulong>(), SmuMailbox.PmTableCellCount);
        if (dump.Status != SmuChannelStatus.Ok)
        {
            Emit(new { command = "snapshot", ok = false, detail = "full-read:" + dump.Detail });
            return 1;
        }

        // out 单元数是 8 字节倍数（427×8=3416 ≥ 0xD54=3412），取前 0xD54 字节；
        // 小端拆分与 SmuProbe --dump 的手写循环同型（PawnIoModuleSource 的同名助手是 internal，工具不重排生产代码可见性）。
        var bytes = new byte[SmuMailbox.PmTableSizeBytes];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(dump.Output[i / 8] >> ((i % 8) * 8));
        }

        File.WriteAllBytes(outPath, bytes);

        Emit(new
        {
            command = "snapshot",
            ok = true,
            wroteAnything = false,
            outFile = outPath,
            lengthBytes = bytes.Length,
            sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),
            version = "0x" + table.Version.ToString("X", CultureInfo.InvariantCulture),
            tableBase = "0x" + table.TableBase.ToString("X", CultureInfo.InvariantCulture),
            stapmW = table.StapmW,
            pptFastW = table.FastW,
            pptSlowW = table.SlowW,
        });
        return 0;
    }

    // ─────────────────────────────────────────────── read：只读三元组

    private static int RunRead()
    {
        var mailbox = CreateMailbox(out _);
        var table = mailbox.ReadPowerTable();

        Emit(new
        {
            command = "read",
            ok = table.Ok,
            version = "0x" + table.Version.ToString("X", CultureInfo.InvariantCulture),
            stapmW = table.StapmW,
            pptFastW = table.FastW,
            pptSlowW = table.SlowW,
            invariant = table.StapmW is { } s && table.SlowW is { } sl && table.FastW is { } f && s <= sl && sl <= f,
            detail = table.Detail,
        });
        return table.Ok ? 0 : 1;
    }

    // ─────────────────────────────────────────────── apply：经 PowerLimitService 四道门写

    private static async Task<int> RunApplyCoreAsync(string[] args)
    {
        var stapm = RequireDouble(args, "--stapm");
        var fast = RequireDouble(args, "--ppt-fast");
        var slow = RequireDouble(args, "--ppt-slow");
        var userConfirmed = args.Contains("--user-confirmed", StringComparer.Ordinal);

        var provider = CreateProvider(out _, out var executor);
        var service = CreateService(provider, executor);

        // 目标三元组按 IPC power.apply 的语义整值下发；null = 不改动的可选项在本工具里不暴露
        // （G4 用同值写入建立"显式设定"读回判据，_partial 下发没有取证价值）。
        // --user-confirmed 与 IPC 的 userConfirmed 同语义（M10-2 双闸下沉后上浮必须可表达确认）。
        var target = new PowerLimitTarget(stapm, fast, slow);
        var outcome = await service.ApplyAsync(target, userConfirmed, CancellationToken.None).ConfigureAwait(false);

        // 写后只读回读一次：PowerApplyResult 的三次读回只有 STAPM；逐分量现状用它补齐。
        var current = await provider.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        Emit(PowerGatePayloads.Apply(target, outcome, current, provider.IsSealed));

        return outcome.IsApplied ? 0 : 1;
    }

    // ─────────────────────────────────────────────── preset：经 PowerLimitService 档位语义写

    /// <summary>
    /// 档位写入（M10-2 验收用）：与 IPC <c>power.preset</c> 同语义——档位名在服务端映射、
    /// 双闸（温度 + 确认）在门内、硬件成功后才落偏好。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>温度来源与 IPC 不同但判据同源</b>：IPC 用 LiveFacts 最新帧，本工具没有采样链路，
    /// 每次判定实时读 PM table 0x44（Zen5 集群温度，G5 实测可用）——实时读天然"新鲜"，
    /// 读不到同样按 <c>temperature-gate:unavailable</c> 拒绝上浮。
    /// </para>
    /// <para>
    /// <b>偏好落在真实机器级文件</b>（<c>%ProgramData%\AOOSTARController\power-preset.json</c>）：
    /// 这是有意为之——370 验收"持久化 → 重启服务 → 自动恢复"依赖同一份文件。
    /// </para>
    /// </remarks>
    private static async Task<int> RunPresetCoreAsync(string[] args)
    {
        var kind = RequireOption(args, "--kind").ToLowerInvariant();
        if (!PowerLimitService.TryResolvePreset(kind, out _))
        {
            throw new UsageException("--kind 只能是 quiet / balanced / performance：" + kind);
        }

        var userConfirmed = args.Contains("--user-confirmed", StringComparer.Ordinal);

        bool? autoApply = null;
        if (HasOption(args, "--auto-apply"))
        {
            autoApply = RequireOption(args, "--auto-apply") switch
            {
                "true" => true,
                "false" => false,
                var raw => throw new UsageException("--auto-apply 只能是 true / false：" + raw),
            };
        }

        var provider = CreateProvider(out _, out var executor);
        var service = CreateService(provider, executor);

        // 与 IPC 完全同一条服务入口：档位名校验、双闸、偏好写时机全部由 PowerLimitService 负责。
        var outcome = await service
            .ApplyAsync(kind, userConfirmed, autoApply, CancellationToken.None)
            .ConfigureAwait(false);

        // 写后只读回读一次：与 apply 同一取证口径（逐分量现状靠这次读补齐）。
        var current = await provider.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        Emit(PowerGatePayloads.Preset(kind, userConfirmed, autoApply, outcome, current, provider.IsSealed));

        return outcome.Code == ErrorCode.Ok ? 0 : 1;
    }

    // ─────────────────────────────────────────────── restore：启动基线恢复

    private static async Task<int> RunRestoreCoreAsync()
    {
        var provider = CreateProvider(out _, out _);
        var service = CreateService(provider, null);

        // 经 service 而不是直调 provider：恢复同样是写硬件，必须过厂商工具互斥锁——
        // 厂商工具在跑时硬写恢复，会把两次写互相判成对方的"固件接管"。
        var code = await service.RestoreAsync(CancellationToken.None).ConfigureAwait(false);

        Emit(PowerGatePayloads.Restore(code, provider.IsSealed));
        return code == ErrorCode.Ok ? 0 : 1;
    }

    // ─────────────────────────────────────────────── diff：两份 dump 的逐字节比较

    private static int RunDiff(string[] args)
    {
        var beforePath = RequireOption(args, "--before");
        var afterPath = RequireOption(args, "--after");

        var result = PowerTableDiff.CompareFiles(beforePath, afterPath);
        Emit(PowerTableDiff.ToJsonPayload(result));
        return result.Identical ? 0 : 1;
    }

    // ─────────────────────────────────────────────── sample：满载窗口功率/温度采样（零写）

    /// <summary>
    /// G5 满载均值判据的采样器：按间隔读 PM table 的实时 Package 功率（0xD0，RyzenAdj
    /// 实测注释「= RAPL pkg power」）与 Tctl（0x40，注：RyzenAdj 标注 untested），
    /// 输出 CSV 到 stdout。只读，零 send。
    /// </summary>
    private static async Task<int> RunSampleAsync(string[] args)
    {
        var seconds = ParseIntOption(args, "--seconds", 300);
        var intervalMs = ParseIntOption(args, "--interval-ms", 1000);
        var loadThreads = ParseIntOption(args, "--load-threads", 0);
        if (seconds is < 1 or > 3600 || intervalMs is < 100 or > 60000 || loadThreads is < 0 or > 128)
        {
            Console.Error.WriteLine("--seconds 1-3600、--interval-ms 100-60000、--load-threads 0-128。");
            return 2;
        }

        CreateMailbox(out var executor);

        // 满载负载与采样同进程（SSH 会话会杀 detached 进程；PowerShell ScriptBlock
        // 转 Action 在外部线程无 runspace 会静默不执行——G5 base 段实测教训）。
        using var cts = new CancellationTokenSource();
        var loadTask = loadThreads > 0
            ? Task.Run(() => RunCpuLoad(loadThreads, DateTime.UtcNow.AddSeconds(seconds + 30), cts.Token))
            : Task.CompletedTask;

        Console.Out.WriteLine("utc_iso,temp_zen5_c,pkg_power_w");

        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var samples = 0;
        var tempSum = 0.0;
        var pkgSum = 0.0;
        while (DateTime.UtcNow < deadline)
        {
            var (temp, pkg) = ReadSensors(executor);
            Console.Out.WriteLine(
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
                + "," + (temp?.ToString("F1", CultureInfo.InvariantCulture) ?? "NaN")
                + "," + (pkg?.ToString("F2", CultureInfo.InvariantCulture) ?? "NaN"));
            if (temp is { } t && pkg is { } p)
            {
                tempSum += t;
                pkgSum += p;
                samples++;
            }

            Thread.Sleep(intervalMs);
        }

        cts.Cancel();
        try { await loadTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

        if (samples > 0)
        {
            Emit(new { command = "sample-summary", samples, loadThreads, meanTempC = Math.Round(tempSum / samples, 2), meanPkgPowerW = Math.Round(pkgSum / samples, 2) });
        }

        return samples > 0 ? 0 : 1;
    }

    /// <summary>CPU 满载（浮点循环），跑在调用方进程内；取消令牌或时限到达即退。</summary>
    private static void RunCpuLoad(int threads, DateTime until, CancellationToken ct)
    {
        Parallel.For(0, threads, i =>
        {
            double x = 1.0001 + i;
            while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
            {
                for (var k = 0; k < 20000; k++)
                {
                    x = Math.Sqrt(x * 1.0000001 + 0.5);
                }
            }
            GC.KeepAlive(x);
        });
    }

    /// <summary>读 0x40 Tctl 与 0xD0 pkg power；任一读失败返回对应 null（采样继续）。</summary>
    private static (double? TctlC, double? PkgW) ReadSensors(IPawnIoExecutor executor)
    {
        // 批 2 教训（370 实测）：read 前必须先 resolve（g_table_base 是模块全局，
        // 新句柄不 resolve 则 read 恒 NOT_READY）；update 只刷遥测，不是配置写。
        executor.Execute("ioctl_get_code_name", Array.Empty<ulong>(), 1);
        var resolved = executor.Execute("ioctl_resolve_pm_table", Array.Empty<ulong>(), 2);
        if (resolved.Status != SmuChannelStatus.Ok || resolved.Output.Length < 2) return (null, null);
        var upd = executor.Execute("ioctl_update_pm_table", Array.Empty<ulong>(), 0);
        var read = executor.Execute("ioctl_read_pm_table", Array.Empty<ulong>(), SmuMailbox.PmTableCellCount);
        if (upd.Status != SmuChannelStatus.Ok || read.Status != SmuChannelStatus.Ok)
        {
            return (null, null);
        }

        double? ReadFloat(int byteOffset)
        {
            if (read.Output.Length * 8 < byteOffset + 4)
            {
                return null;
            }

            var cell = byteOffset / 8;
            var shift = (byteOffset % 8) * 8;
            var raw = 0u;
            for (var i = 0; i < 4; i++)
            {
                raw |= (uint)(((read.Output[cell] >> (shift + i * 8)) & 0xFF) << (i * 8));
            }

            return BitConverter.UInt32BitsToSingle(raw);
        }

        // 0x44 = Zen5 集群温度（RyzenAdj 摘录标注 tested：taskset+stress-ng 实测；
        // 0x40 在 0x5D0009 上实测恒 89.0 无变化，不可用）。
        // Strix Halo PM v0x64020C uses Tctl at 0x5C. Do not report an unverified package-power field.
        if (resolved.Output[0] == 0x64020C) return (ReadFloat(0x5C), null);
        var temp = ReadFloat(0x44);
        var pkg = ReadFloat(0xD0);
        return (temp, pkg);
    }

    private static int ParseIntOption(string[] args, string name, int fallback)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal)
                && int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }
        }

        return fallback;
    }

    // ─────────────────────────────────────────────── 装配（全部生产类，无复制逻辑）

    /// <summary>真实通道：PawnIO 模块 → 执行器 → 邮箱。395 上未装 PawnIO 时 read/snapshot 报通道不可用。</summary>
    private static SmuMailbox CreateMailbox(out IPawnIoExecutor executor)
    {
        executor = PawnIoChannel.Create(new PawnIoModuleSource());
        return new SmuMailbox(executor);
    }

    /// <summary>真实 provider：三层硬闸 + 封印 + 固件基线全部在它内部，本工具不做任何旁路。</summary>
    private static SmuPowerLimitProvider CreateProvider(out SmuMailbox mailbox, out IPawnIoExecutor executor)
    {
        mailbox = CreateMailbox(out executor);
        var writeGate = new SmuWriteGate(new SmuFamilyGate());

        // 2026-12-03：7735U 专属硬夹 10–35 必须注入 provider，否则工具仍用全局 30–70，
        // 安静档 15 W 会被误判 OutOfRange（与生产路径 ServiceComposition 同口径）。
        PowerDefaults? defaults = null;
        try
        {
            var sku = SmuFamilyGate.ReadSystemProductName();
            var bios = SmuFamilyGate.ReadBiosVersion();
            var cpuName = SmuFamilyGate.ReadProcessorName();
            var cpu = SmuFamilyGate.ReadCpuIdentity();
            if (PowerDefaults.TryResolve(sku, bios, cpu.Family, cpu.Model, cpuName, out var resolved))
            {
                defaults = resolved;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                       or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            Console.Error.WriteLine("audit: power-defaults-read-failed:" + ex.GetType().Name);
        }

        return new SmuPowerLimitProvider(
            mailbox,
            writeGate,
            audit: message => Console.Error.WriteLine("audit: " + message),
            baselineStore: CreateBaselineStore(),
            defaults: defaults);
    }

    private static IPowerBaselineStore CreateBaselineStore()
    {
        try
        {
            var sku = SmuFamilyGate.ReadSystemProductName();
            var bios = SmuFamilyGate.ReadBiosVersion();
            var cpu = SmuFamilyGate.ReadCpuIdentity();
            if (!string.IsNullOrWhiteSpace(sku)
                && !string.IsNullOrWhiteSpace(bios)
                && string.Equals(cpu.Vendor, "AuthenticAMD", StringComparison.Ordinal))
            {
                return PowerBaselineStore.ForMachine(sku, bios, cpu.Family, cpu.Model);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                   or UnauthorizedAccessException
                                   or PlatformNotSupportedException
                                   or InvalidOperationException)
        {
            return PowerBaselineStore.Unavailable;
        }

        return PowerBaselineStore.Unavailable;
    }

    /// <summary>
    /// 真实四道门编排：厂商工具锁与 AC 状态用生产实现，白名单按本机 SKU/BIOS 解析——
    /// 解析失败（未实测机型）时 apply/restore 不可用：这个工具的存在不是为了绕过白名单。
    /// </summary>
    /// <param name="provider">provider（温度源与它共用同一个执行器，避免两条 SMU 通道）。</param>
    /// <param name="executor">
    /// 温度源取数口；<c>null</c>（restore 路径）= 不装配温度源——上浮在 restore 里不存在。
    /// </param>
    private static PowerLimitService CreateService(SmuPowerLimitProvider provider, IPawnIoExecutor? executor)
    {
        string? sku;
        string? bios;
        string? cpuName;
        SmuCpuIdentity cpu;
        try
        {
            sku = SmuFamilyGate.ReadSystemProductName();
            bios = SmuFamilyGate.ReadBiosVersion();
            // 2026-12-03：与生产路径同口径——7735U/6850H 同 CPUID，必须带型号串才能区分。
            cpuName = SmuFamilyGate.ReadProcessorName();
            cpu = SmuFamilyGate.ReadCpuIdentity();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                   or UnauthorizedAccessException
                                   or PlatformNotSupportedException
                                   or InvalidOperationException)
        {
            throw new InvalidOperationException("registry-unavailable:" + ex.GetType().Name);
        }

        if (!PowerDefaults.TryResolve(sku, bios, cpu.Family, cpu.Model, cpuName, out var defaults))
        {
            throw new InvalidOperationException(
                "whitelist-unresolved:sku=" + (sku ?? "null") + ";bios=" + (bios ?? "null")
                + ";cpu=0x" + cpu.Family.ToString("X", CultureInfo.InvariantCulture)
                + "/0x" + cpu.Model.ToString("X", CultureInfo.InvariantCulture));
        }

        return new PowerLimitService(
            provider,
            new VendorToolLock(),
            new WindowsSystemPowerStatus(),
            defaults,
            TimeProvider.System,
            vendorLockWait: TimeSpan.FromSeconds(1),
            audit: message => Console.Error.WriteLine("audit: " + message),

            // M10-2 双闸：温度源实时读 PM table（见 RunPresetCoreAsync 的注释）；
            // 基线与偏好用真实机器级文件——370 验收依赖它们与主服务看到同一份数据。
            temperatureSource: executor is null ? null : new PowerGateTemperatureSource(executor),
            baselineStore: PowerBaselineStore.ForMachine(sku!, bios!, cpu.Family, cpu.Model),
            presetStore: AOOSTAR.Infrastructure.Power.PowerPresetStore.Default);
    }

    /// <summary>
    /// 温度闸取数源（M10-2 验收用）：每次调用按机型实时读 PM table。
    /// </summary>
    /// <remarks>
    /// 实时读天然满足"新鲜"——不存在 retention 旧帧问题；读失败（通道未就绪等）返回
    /// <c>null</c>，温度闸按 <c>temperature-gate:unavailable</c> fail-closed，与服务端语义一致。
    /// </remarks>
    private sealed class PowerGateTemperatureSource(IPawnIoExecutor executor) : IPowerTemperatureSource
    {
        public double? TryReadFreshPackageC() => ReadSensors(executor).TctlC;
    }

    // ─────────────────────────────────────────────── 参数与输出

    private static string[] RestAt(string[] args) => args.Length < 2 ? [] : args[1..];

    private static int UnknownCommand(string name)
    {
        Console.Error.WriteLine("未知子命令：" + name);
        PrintUsage();
        return 2;
    }

    private static string RequireOption(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0 || index + 1 >= args.Length)
        {
            throw new UsageException("缺少参数 " + name + " <值>");
        }

        return args[index + 1];
    }

    private static double RequireDouble(string[] args, string name)
    {
        var raw = RequireOption(args, name);
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value))
        {
            throw new UsageException("参数 " + name + " 不是有效的瓦特数：" + raw);
        }

        return value;
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine(
            "AOOSTAR.PowerGate（功耗门禁运行器，全部输出 JSON 到 stdout）" + Environment.NewLine +
            "  snapshot --out <file>                 读三元组 + PM table 全量 dump（零写）" + Environment.NewLine +
            "  read                                  只读三元组" + Environment.NewLine +
            "  apply --stapm <W> --ppt-fast <W> --ppt-slow <W> [--user-confirmed]" + Environment.NewLine +
            "                                        经 PowerLimitService 四道门 + 双闸写入" + Environment.NewLine +
            "  preset --kind <quiet|balanced|performance> [--user-confirmed] [--auto-apply <true|false>]" + Environment.NewLine +
            "                                        档位写入（与 IPC power.preset 同语义，M10-2）" + Environment.NewLine +
            "  restore                               恢复固件基线" + Environment.NewLine +
            "  diff --before <file> --after <file>   两份 dump 逐字节 diff（G4 判据工具）");
    }

    private static void Emit(object payload) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));

    /// <summary>参数缺失/非法（转成退出码 2 的用法错误）。</summary>
    private sealed class UsageException(string message) : Exception(message);
}

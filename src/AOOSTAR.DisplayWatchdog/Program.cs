using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Devices;
using AOOSTAR.Infrastructure.Display;
using AOOSTAR.Infrastructure.Heartbeat;

namespace AOOSTAR.DisplayWatchdog;

/// <summary>
/// <c>AOOSTARController.DisplayWatchdog.exe</c> 入口（SDS §5.7 #80.2 / #80.10 / #80.12；进程清单 §2.1 第 4 项）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么这个进程必须存在</b>：拓扑切换链（#80.0）的第 ① 项事前拒绝是「看门狗未存活 →
/// <c>WatchdogNotAlive</c>，禁止切换」。没有它，F3「一键开关自带显示器」在 UI 里恒返回
/// <c>WatchdogNotAlive</c>——功能不是"降级"，而是完全不可用。它的另一半职责是兜底：
/// UI 在 <c>SetDisplayConfig</c> 之后崩溃/被关掉时，<c>pending-topology.json</c> 里的
/// 快照是唯一能把屏幕恢复回来的东西，而用户此刻可能连 UI 都看不见了。
/// </para>
/// <para>
/// <b>为什么是"同用户同会话的普通进程"而不是 SYSTEM 计划任务</b>（SDS #80.2 明令）：
/// 显示配置是<b>按会话</b>的状态，<c>SetDisplayConfig</c> 只对本进程所在会话生效。
/// SYSTEM 计划任务要以 <c>WTSQueryUserToken</c> 取完整令牌才能进会话 1，那条路径在
/// <c>UiHarness</c> 里已被记录为"不是交付态"（令牌提升形态下 DPI/完整性级别都与 UI 不同，
/// 属于未验证假设）。而 M6x 计划 §0.4 已把"看门狗身份"改为与 UI 完全一致：
/// 权限前提与 F3 相同，不引入任何未经验证的特权路径。
/// </para>
/// <para>
/// <b>为什么不重启 UI</b>（SDS #80.2 末条）：UI 由登录自启/用户手动启动，它的生命周期属于用户，
/// 不属于看门狗。看门狗若会拉起 UI，就会出现"用户故意关掉的窗口自己回来了"这种反直觉行为，
/// 而且"重启"并不能解决问题——真正要兜底的是屏幕状态，不是窗口。
/// </para>
/// <para>
/// <b>退出码</b>：0 正常停止；1 装配失败；2 已有实例（单实例互斥体已存在）。
/// </para>
/// </remarks>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitFatal = 1;
    private const int ExitAlreadyRunning = 2;

    private static int Main()
    {
        UseUtf8Console();

        // ── 单实例（SDS #80.2：Local\AOOSTARController.DisplayWatchdog.Alive，会话私有）──
        //
        // 用 out createdNew 判所有权，而不是构造后 WaitOne(0)：同名互斥体已存在时
        // initiallyOwned 会被静默忽略（ServiceAliveMutex 里记过同一条坑），
        // 双实例会以"无所有权"继续跑并双写心跳，而两个写者的 seq 会互相打回，
        // 让 UI 侧的「seq 单调」判据把活着的看门狗判成伪造。
        Mutex alive;
        bool createdNew;
        try
        {
            alive = new Mutex(initiallyOwned: true, DisplayWatchdogClient.MutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // 对象存在但 ACL 拒绝打开 —— 只可能是「已有实例」（Local\ 名字按会话隔离，
            // 同 ACL 组内不会出现"别人的对象"）。
            Console.Error.WriteLine(
                "AOOSTAR.DisplayWatchdog: 已有实例在运行（" + DisplayWatchdogClient.MutexName + " 已存在但无权打开），本实例退出。");
            return ExitAlreadyRunning;
        }

        if (!createdNew)
        {
            alive.Dispose();
            Console.Error.WriteLine(
                "AOOSTAR.DisplayWatchdog: 已有实例在运行（互斥体 " + DisplayWatchdogClient.MutexName + " 已存在），本实例退出。");
            return ExitAlreadyRunning;
        }

        try
        {
            using var host = new WatchdogHost(TimeProvider.System);
            host.Start();
            RunUntilStopped(host);
            return ExitOk;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 装配失败（%LocalAppData% 不可写 / 平台实现初始化失败）：
            // 以普通进程身份报错退出，让 UI 侧"连续 2 次失败才报 WatchdogNotAlive"的退避生效。
            Console.Error.WriteLine(
                "AOOSTAR.DisplayWatchdog: 启动失败：" + exception.GetType().Name + ": " + exception.Message);
            return ExitFatal;
        }
        finally
        {
            try
            {
                alive.ReleaseMutex();
            }
            catch (ApplicationException exception)
            {
                // 非属主线程（例如退出钩子在别的线程上跑完了清理）：内核拒绝释放，
                // 句柄关闭后锁由内核回收，不会泄漏——但不能静默，留一行给诊断。
                Console.Error.WriteLine("AOOSTAR.DisplayWatchdog: 互斥体释放被拒（非属主线程）：" + exception.Message);
            }

            alive.Dispose();
        }
    }

    /// <summary>等停止信号（Ctrl+C 或控制台窗口关闭），返回后由 <c>using</c> 收尾。</summary>
    private static void RunUntilStopped(WatchdogHost host)
    {
        using var cts = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            // 取消默认的"立即终止"：要走优雅路径才能删心跳、释放互斥体。
            e.Cancel = true;
            Console.Out.WriteLine("AOOSTAR.DisplayWatchdog: 收到 Ctrl+C，开始停止…");
            cts.Cancel();
        };

        // 点控制台窗口的 × （WM_CLOSE）在托管层<b>没有</b>对应事件：系统发 CTRL_CLOSE_EVENT，
        // 然后（最多 5 s 后）直接销毁进程。不接这个事件，心跳文件就会留在盘上。
        using var closeHook = ConsoleCloseHook.Register(host.RemoveHeartbeat);

        host.Run(cts.Token);
    }

    /// <summary>把控制台输出固定成 UTF-8（现场按 UTF-8 抓日志，与 AOOSTAR.Guardian 同款）。</summary>
    private static void UseUtf8Console()
    {
        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or PlatformNotSupportedException)
        {
            // 收敛理由：被 UI 以 CreateNoWindow 拉起时没有真实控制台，设编码无意义也不该失败退出。
            _ = exception;
        }
    }
}

/// <summary>
/// 看门狗主体：一拍心跳 + 一拍兜底巡检（SDS #80.2 / #80.10 / #80.12）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么心跳与巡检在同一个 1 s 循环里</b>：两者都是"看一眼状态、必要时动一下"的廉价操作
/// （一次 16 B 写 + 一次文件存在性判断），拆成两个线程只会引入"心跳写着、巡检正在恢复"
/// 的竞态叙述，却换不来任何收益。心跳周期是 1 s 而不是服务的 2 s：SDS #80.2 明确要求看门狗的
/// 阈值<b>独立于</b>服务的 2 s/10 s 预算，UI 侧判据是 <c>Age &lt;= 3 s</c>，1 s 的周期留了 3 拍余量。
/// </para>
/// <para>
/// <b>为什么"UI 还活着就不抢"</b>（#80.12）：<c>pending-topology.json</c> 的恢复会调用
/// <c>SetDisplayConfig</c>，而 UI 此刻可能正在倒计时面板里等用户点"保持"。两边都动手的结果是
/// 用户点了"保持"之后屏幕又被拉回去，或者反过来——用户明确选择的新配置被一个看不见的进程否决。
/// 顺序上 UI 是<b>先读先持锁</b>的一方（它写的文件、它持的拓扑互斥体），所以看门狗只在
/// "UI 不在场"时才接手；这也是"看门狗不重启 UI"的同一个前提：UI 的存在由用户决定。
/// </para>
/// <para>
/// <b>为什么失败要退避 30 s</b>：恢复失败的常见原因是拓扑互斥体被另一个变更占着
/// （<c>PendingUnresolved</c>），而 pending 文件在失败时会保留（可重试，SDS #80.10）。
/// 不退避就是每秒一次 <c>SetDisplayConfig</c> + 每秒一行操作日志，还会和 UI 的恢复互相踩。
/// </para>
/// </remarks>
internal sealed class WatchdogHost : IDisposable
{
    /// <summary>操作日志里的 actor（SDS #80.12：UI 写 <c>ui</c>，看门狗写 <c>watchdog</c>）。</summary>
    internal const string ActorWatchdog = "watchdog";

    /// <summary>心跳周期（#80.2：UI 侧 <c>Age &lt;= 3 s</c>，1 s 一拍留 3 拍余量）。</summary>
    internal static readonly TimeSpan HeartbeatPeriod = TimeSpan.FromSeconds(1);

    /// <summary>恢复失败后的退避（避免每秒重试刷日志、并与 UI 的恢复互相踩）。</summary>
    internal static readonly TimeSpan RecoverRetryInterval = TimeSpan.FromSeconds(30);

    /// <summary>心跳写失败的告警节流（心跳是 1 s 一拍，不节流会淹掉控制台）。</summary>
    internal static readonly TimeSpan FailureNoticeInterval = TimeSpan.FromSeconds(10);

    private readonly DisplayStateFiles _files;
    private readonly TimeProvider _time;
    private readonly HeartbeatWriter _heartbeat;
    private readonly IDisplayPlatform _platform;
    private readonly DisplayActionLog _log;

    /// <summary>已经提示过的 pending 标识（同一条残留只提示一次，不刷屏）。</summary>
    private string? _notifiedKey;

    /// <summary>上一次恢复失败所对应的 pending 标识（配合 <see cref="_retryNotBefore"/> 做退避）。</summary>
    private string? _retryKey;

    private DateTimeOffset _retryNotBefore;
    private DateTimeOffset _lastFailureNotice = DateTimeOffset.MinValue;

    /// <summary>按生产形态装配：<c>%LocalAppData%\AOOSTARController</c> + 系统时钟。</summary>
    internal WatchdogHost(TimeProvider time)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));

        _files = new DisplayStateFiles(DisplayStateFiles.DefaultDirectory, time);

        // 心跳<b>复用</b>既有实现，不再写第二套格式：
        // · 格式：HeartbeatFile（ts 8 B + seq 4 B + crc32 4 B = 16 B，小端），与
        //   DisplayStateFiles.ReadWatchdogHeartbeat / DisplayWatchdogClient 完全同源；
        // · 写入：HeartbeatWriter —— 它是产物里唯一带"重启后 seq 接着编号 + 原子替换 +
        //   有界重试 + 原地兜底"的实现。不用 DisplayStateFiles.TryWriteWatchdogHeartbeat
        //   是因为它要求调用方自己维护 seq（重启会从 1 重来，UI 侧「seq 单调」判据会把它
        //   当成文件被伪造）；也不用裸 Move(overwrite)，370 实测它在目标存在任何打开读者时
        //   都返回 0x80070005（见 HeartbeatWriter 的类注释）。
        _heartbeat = new HeartbeatWriter(_files.WatchdogHeartbeatPath);

        // 兜底恢复必须走平台实现：它内部持 Local\AOOSTARController.DisplayTopology 锁并校验
        // crc32 / targetAvailable / 会话号（#80.10）——这里<b>不重复</b>实现任何一项。
        _platform = Win32DisplayPlatform.CreateDefault(time);

        // 与 UI 写同一个文件（#80.12：两边各写一行），并发形态由 DisplayActionLog 内部的
        // Local\AOOSTARController.UiActionsLog 互斥体 + FileShare.ReadWrite 处理。
        _log = new DisplayActionLog(
            Path.Combine(DisplayStateFiles.DefaultDirectory, "ui-actions.log"),
            time);
    }

    /// <summary>打印就绪并立刻写第一拍心跳。</summary>
    /// <remarks>
    /// <b>首拍不能等一个周期</b>：UI 在拉起看门狗之后马上就可能判断 F3 的前置条件；
    /// 若第一拍要等 1 s，UI 的"连续 2 次读不到"退避就有机会在启动瞬间被触发。
    /// </remarks>
    internal void Start()
    {
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"AOOSTAR.DisplayWatchdog: 就绪（pid {Environment.ProcessId}，会话 {NativeMethods.CurrentSessionId()}，周期 {HeartbeatPeriod.TotalSeconds:0} s，心跳 {_files.WatchdogHeartbeatPath}）"));

        Tick();
    }

    /// <summary>主循环：每 <see cref="HeartbeatPeriod"/> 一拍，直到取消。</summary>
    internal void Run(CancellationToken token)
    {
        // WaitHandle.WaitOne 而不是 Task.Delay：拿到的是精确到拍的唤醒 + 立即响应取消，
        // 且不需要 async（本进程没有需要并发的东西，多一个调度器只是多一个失败面）。
        while (!token.WaitHandle.WaitOne(HeartbeatPeriod))
        {
            Tick();
        }

        Console.Out.WriteLine("AOOSTAR.DisplayWatchdog: 已停止。");
    }

    /// <summary>删掉心跳文件（正常退出与 CTRL_CLOSE_EVENT 共用，幂等）。</summary>
    /// <remarks>
    /// <b>删掉比留着准确</b>：存活判定的三合取里有互斥体这一条，进程没了它也没了，
    /// 所以残留心跳本身不会让 UI 误判"活着"；但一份 ts 永远停在死前时刻的文件会被
    /// 诊断工具当成"最后心跳"，反而掩盖"这个进程已经不在了"这个事实。
    /// 副作用只有一处：下次启动 seq 从 1 重来，UI 侧的 DisplayWatchdogClient 会把这一拍
    /// 判成"seq 回归"（一次探测），下一拍即恢复——比留一份撒谎的文件划算。
    /// </remarks>
    internal void RemoveHeartbeat()
    {
        try
        {
            if (File.Exists(_files.WatchdogHeartbeatPath))
            {
                File.Delete(_files.WatchdogHeartbeatPath);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // 删不掉不影响正确性：互斥体缺席已经足以让 UI 判死（fail-safe 方向不变）。
            Console.Error.WriteLine("AOOSTAR.DisplayWatchdog: 心跳文件删除失败：" + exception.GetType().Name);
        }
    }

    /// <inheritdoc />
    public void Dispose() => RemoveHeartbeat();

    private void Tick()
    {
        Beat();
        SupervisePending();
    }

    /// <summary>写一拍心跳。</summary>
    private void Beat()
    {
        var written = _heartbeat.Write(_time.GetUtcNow());
        if (written.Success)
        {
            return;
        }

        var now = _time.GetUtcNow();
        if (now - _lastFailureNotice < FailureNoticeInterval)
        {
            return;
        }

        _lastFailureNotice = now;
        Console.Error.WriteLine(
            "AOOSTAR.DisplayWatchdog: 心跳写入失败 seq=" + written.Sequence.ToString(CultureInfo.InvariantCulture) +
            "：" + written.FailureReason);
    }

    /// <summary>
    /// 巡检 <c>pending-topology.json</c>：只有「过期 + 非 committed + 本会话 + UI 不在」才动手。
    /// </summary>
    private void SupervisePending()
    {
        if (!File.Exists(_files.PendingPath))
        {
            // 常态：没有残留。清掉提示去重状态，下次真出现残留时能再提示一行。
            _notifiedKey = null;
            return;
        }

        var now = _time.GetUtcNow();

        // 判定全部来自 DisplayStateFiles.ReadPending（#80.3 的唯一定义）：
        // · Missing   → 不存在
        // · Live      → 未过期，或 phase=committed（已提交的变更不许回滚）
        // · Expired   → phase != committed 且 deadlineUtc 已过 ← 唯一需要动手的状态
        // · Corrupted → 只告警不动手（#80.10），归档是 UI 的职责
        var read = _files.ReadPending(now);
        if (read.State != PendingState.Expired || read.Pending is null)
        {
            return;
        }

        var pending = read.Pending;
        var key = Describe(pending);

        // 会话不符：显示配置按会话，跨会话 SetDisplayConfig 会 AccessDenied（#81.4）。
        // 这不是"我们晚了一步"，而是"这条残留根本不属于当前用户，不许碰"。
        var activeSession = NativeMethods.ActiveConsoleSessionId();
        if (pending.UiSessionId != activeSession)
        {
            NotifyOnce(
                key,
                "pending 属于其它会话（uiSessionId=" + pending.UiSessionId.ToString(CultureInfo.InvariantCulture) +
                "，活动控制台会话=" + activeSession.ToString(CultureInfo.InvariantCulture) + "），本进程不动手");
            return;
        }

        // #80.12：UI 先读先持锁。UI 还在，就让它自己处置（它可能正在倒计时面板等用户点"保持"）。
        if (UiPresence.IsAlive(pending.UiSessionId, pending.UiPid))
        {
            NotifyOnce(
                key,
                "UI 仍在运行（pid=" + pending.UiPid.ToString(CultureInfo.InvariantCulture) + "），先由 UI 处置（#80.12）");
            return;
        }

        if (string.Equals(key, _retryKey, StringComparison.Ordinal) && now < _retryNotBefore)
        {
            return;
        }

        var started = _time.GetTimestamp();

        // 处置计划由 PendingSupervision 给出（纯函数，395 可断言）：拓扑 pending 走整套快照回滚，
        // 模式 pending 只退那一个分辨率。两者拿错依据都会"成功返回"，所以在 Application 层钉死，
        // 而不是在本进程里写一个 if —— 这里的循环没法在无显示器环境里跑。
        var plan = PendingSupervision.Plan(pending);
        var result = plan.RestoreMode ? _platform.RestorePendingMode() : _platform.ResolvePending();
        var durMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;

        // rc 传 null：原生返回码只对"我们自己直接调 Win32"的动作有意义，这里的调用跨了两层，
        // 从证据里再猜一个 rc 反而会误导（#79.9：rc 不参与成功判定）。
        _log.Write(
            ActorWatchdog,
            plan.Action,
            result.Code,
            rc: null,
            Array.Empty<string>(),
            mode: null,
            Array.Empty<string>(),
            rollback: result.Ok,
            durMs);

        if (result.Ok || result.Code == DisplayCode.PartialRestore)
        {
            // B1.5-d §3.2 P2-7：回滚恢复成功后，若内置屏活动 → 触控重绑一次。
            // PartialRestore（位置未全回）也算"恢复发生了"——拓扑已按快照还原，内置屏若在活动
            // 拓扑里，映射同样被 Windows 重置过，能恢复多少算多少。
            // 模式回滚不重绑：改分辨率不碰映射，多写一次裸 syscall 只会污染"是否被重绑"的统计。
            if (plan.RebindTouchAfterSuccess)
            {
                RebindTouchIfBuiltInActive();
            }

            Console.Out.WriteLine("AOOSTAR.DisplayWatchdog: 已按残留 pending 处理（" + result.Message + "）");
            _retryKey = null;
            _notifiedKey = null;
            return;
        }

        _retryKey = key;
        _retryNotBefore = now + RecoverRetryInterval;
        Console.Error.WriteLine(
            "AOOSTAR.DisplayWatchdog: 残留 pending 未处理成功（" + result.Code + "：" + result.Message +
            "），" + RecoverRetryInterval.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s 后重试");
    }

    /// <summary>
    /// 回滚恢复后的触控重绑（B1.5-d §3.2 P2-7）：仅当内置屏<b>活动</b>才绑；
    /// 失败<b>单次不重试</b>——不进 <see cref="_retryNotBefore"/> 的退避状态，
    /// 下一次残留 pending 的 resolve 自然会再评估（跟随既有 30 s 循环，不无限退避）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么读回已绑也走过一遍流程</b>：绑定判定由 <see cref="TouchBindingMatcher.Match"/>
    /// 现算（P1-10），映射完好时这里会算出"已绑"并跳过裸 syscall——既不重复写映射，
    /// 也不靠"刚恢复过所以应该没绑"的猜测。
    /// </para>
    /// <para>
    /// <b>为什么动作日志只在真的写了映射时才有</b>：actor=watchdog 的 <c>bind-touch</c> 行
    /// 记录的是"看门狗动过触控映射"这件事；no-op（内置不活动 / 无物理设备 / 已绑定）没有动作，
    /// 写日志会让"恢复后触控是否被重绑"的统计失真（与 <see cref="NotifyOnce"/> 的同一口径）。
    /// </para>
    /// </remarks>
    private void RebindTouchIfBuiltInActive()
    {
        try
        {
            if (!_platform.IsGFlip || !_platform.AutoMapTouch) return;
            var state = _platform.ReadState();
            var builtIn = GFlipTouch.Target(state);
            if (builtIn is null || !builtIn.IsActive)
            {
                return;
            }

            var devices = new List<TouchDeviceView>();
            foreach (var binding in _platform.ReadTouchBindings())
            {
                devices.Add(binding.Device);
            }

            var matched = TouchBindingMatcher.Match(devices, state.AllTargets);
            var selection = new List<TouchDeviceView>();
            foreach (var device in devices)
            {
                if (device.IsPhysicalHid)
                {
                    selection.Add(device);
                }
            }

            if (selection.Count != 1 || TouchBindingMatcher.AllBound(matched, builtIn, selection))
            {
                return;
            }

            var started = _time.GetTimestamp();
            var applied = _platform.BindTouchTo(builtIn, selection);
            var durMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;

            // rc 传 null：原生返回码在证据串里已有，这里不再从证据里猜（#79.9）。
            _log.Write(
                ActorWatchdog,
                DisplaySessionService.ActionBindTouch,
                applied.Code,
                rc: null,
                new[] { builtIn.GdiDeviceName },
                mode: null,
                Array.Empty<string>(),
                rollback: false,
                durMs);

            Console.Out.WriteLine(
                "AOOSTAR.DisplayWatchdog: 回滚后触控重绑（" + applied.Code + " → " + builtIn.GdiDeviceName + "）");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 重绑失败不升级、不重试（§3.2 P2-7）：屏幕已经回到快照状态，触控映射是次级问题；
            // 但不能静默——类型名进控制台供排障，异常绝不能穿透巡检循环（否则心跳线程死掉，
            // UI 会误判"看门狗不在"并禁用一切拓扑操作）。
            Console.Error.WriteLine("AOOSTAR.DisplayWatchdog: 回滚后触控重绑异常：" + exception.GetType().Name);
        }
    }

    /// <summary>同一条残留只提示一次（1 s 一拍的循环里，重复提示等于刷屏）。</summary>
    private void NotifyOnce(string key, string message)
    {
        if (string.Equals(key, _notifiedKey, StringComparison.Ordinal))
        {
            return;
        }

        _notifiedKey = key;

        // 只进控制台，<b>不</b>写 ui-actions.log：这里没有发生任何动作，写进操作日志会让
        // "看门狗做过恢复"的统计失真。真正的恢复尝试在上面用 actor=watchdog 落一行。
        Console.Out.WriteLine("AOOSTAR.DisplayWatchdog: " + message);
    }

    /// <summary>pending 的稳定标识（kind + deadline + phase + crc 唯一确定一份残留）。</summary>
    /// <remarks>
    /// kind 必须进 key：模式 pending 的 paths/modes 是空的，若两份 pending 的 deadline/phase/crc
    /// 恰好相同（同一毫秒写入、同一份空内容），去重与 30 s 退避会把它们当成同一条残留。
    /// </remarks>
    private static string Describe(PendingTopology pending) =>
        pending.Kind +
        "|" + pending.DeadlineUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) +
        "|" + pending.Phase +
        "|" + pending.Crc32.ToString("x8", CultureInfo.InvariantCulture);
}

/// <summary>
/// UI 是否还在跑（#80.12 的"看门狗不许抢"判据）。
/// </summary>
/// <remarks>
/// <para>
/// <b>主判据是 UI 的单实例互斥体</b>：内核对象随进程消失，不会像 pid 那样被回收后复用。
/// 名字必须与 <c>AOOSTAR.UI/App.xaml.cs</c> 的 <c>OnStartup</c> 完全一致
/// （<c>Local\AOOSTARController.UI.Single.&lt;会话号&gt;</c>）——那是 UI 自己钉下的"我在这个会话里存在"的事实来源，
/// 这里只是读它，不新建第二个约定。
/// </para>
/// <para>
/// <b>兜底判 pid</b>：pending 可能是旧版 UI 写下的（互斥体名改过），或者是"UI 刚退出、
/// 互斥体已释放"的瞬间。判 pid 时要求进程名仍是 <c>AOOSTAR.UI</c>：pid 会被系统回收，
/// 只判"这个号有没有进程"会把一个无关进程当成 UI，从而<b>永远</b>不恢复（最坏的漏检）。
/// </para>
/// </remarks>
internal static class UiPresence
{
    /// <summary>UI 单实例互斥体前缀（与 <c>AOOSTAR.UI/App.xaml.cs</c> 一致）。</summary>
    internal const string UiMutexPrefix = @"Local\AOOSTARController.UI.Single.";

    /// <summary>UI 进程映像名（不带扩展名，<see cref="Process.ProcessName"/> 的形态）。</summary>
    internal const string UiProcessName = "AOOSTAR.UI";

    /// <summary>UI 是否在场。</summary>
    /// <param name="uiSessionId">pending 里记录的 UI 会话号。</param>
    /// <param name="uiPid">pending 里记录的 UI 进程号。</param>
    internal static bool IsAlive(int uiSessionId, int uiPid)
    {
        if (uiSessionId > 0
            && GuardianAliveMutex.Exists(UiMutexPrefix + uiSessionId.ToString(CultureInfo.InvariantCulture)))
        {
            return true;
        }

        return IsProcessAlive(uiPid);
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return string.Equals(process.ProcessName, UiProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            // 进程不存在（GetProcessById 对不存在的 pid 抛 ArgumentException）。
            return false;
        }
        catch (InvalidOperationException)
        {
            // 进程刚好在这一刻退出。
            return false;
        }
        catch (Win32Exception)
        {
            // 打不开进程信息（权限/竞态）：按"在跑"处理——宁可少动手，也不和活着的 UI 抢锁。
            return true;
        }
    }
}

/// <summary>
/// 控制台关闭事件（WM_CLOSE / 注销 / 关机）的托管钩子。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不能只用 <c>Console.CancelKeyPress</c></b>：它只覆盖 Ctrl+C / Ctrl+Break。
/// 点控制台窗口的 × 由系统投递 <c>CTRL_CLOSE_EVENT</c>，托管层没有对应事件，进程随后被直接销毁——
/// 心跳文件会留在盘上，看起来像"刚刚还有心跳"。
/// </para>
/// <para>
/// <b>钩子里只做一件事（删心跳）</b>：系统给关闭处理器的预算很短（默认 5 s），
/// 在这里等锁、等 IO 都可能被强杀在半路。互斥体不需要手动释放：进程销毁时内核回收句柄、
/// 对象随之消失，这正是"存活判定用互斥体"的原因。
/// </para>
/// </remarks>
internal sealed class ConsoleCloseHook : IDisposable
{
    private const uint CtrlCloseEvent = 2;
    private const uint CtrlLogoffEvent = 5;
    private const uint CtrlShutdownEvent = 6;

    private readonly Action _onClosing;
    private readonly NativeMethods.HandlerRoutine _routine;
    private bool _registered;
    private bool _disposed;

    private ConsoleCloseHook(Action onClosing)
    {
        _onClosing = onClosing;

        // 委托必须由字段持有：只传一个临时 lambda 给 P/Invoke，GC 会在注册之后把它回收，
        // 内核回调到已释放的 thunk 上就是进程崩溃（这类崩溃表现为"关窗口时偶发 <0xC0000005>"）。
        _routine = OnConsoleEvent;
    }

    /// <summary>注册钩子；注册失败只提示（没有控制台时无意义，但不该阻断启动）。</summary>
    internal static ConsoleCloseHook Register(Action onClosing)
    {
        ArgumentNullException.ThrowIfNull(onClosing);

        var hook = new ConsoleCloseHook(onClosing);
        hook._registered = NativeMethods.SetConsoleCtrlHandler(hook._routine, add: true);

        if (!hook._registered)
        {
            Console.Error.WriteLine(
                "AOOSTAR.DisplayWatchdog: 控制台关闭钩子未注册（err=" +
                Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture) +
                "），Ctrl+C 退出路径仍可用。");
        }

        return hook;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_registered)
        {
            // 注销失败没有补救手段（进程正在退出），但保留返回值避免"看起来没调用"。
            _ = NativeMethods.SetConsoleCtrlHandler(_routine, add: false);
        }

        GC.KeepAlive(_routine);
    }

    private bool OnConsoleEvent(uint controlType)
    {
        if (controlType != CtrlCloseEvent && controlType != CtrlLogoffEvent && controlType != CtrlShutdownEvent)
        {
            // Ctrl+C / Ctrl+Break：交回默认处理器，走 RunUntilStopped 里的优雅路径
            // （那里能先停循环、再删心跳、再释放互斥体）。
            return false;
        }

        _onClosing();

        // 返回 true = 已处理：系统会等本次清理返回后再销毁进程。
        return true;
    }
}

/// <summary>本进程用到的全部 P/Invoke（只申明有调用点的）。</summary>
internal static class NativeMethods
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal delegate bool HandlerRoutine(uint controlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetConsoleCtrlHandler(
        HandlerRoutine? handlerRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WTSGetActiveConsoleSessionId();

    /// <summary>活动控制台会话号；没有活动会话返回 -1。</summary>
    /// <remarks>
    /// 用 <c>WTSGetActiveConsoleSessionId</c> 而不是 <c>Process.SessionId</c>：
    /// #80.10 的判据原文就是前者。两者在"同会话、单用户登录"时相等，但在快速用户切换/
    /// 远程连接下不同——那时"活动控制台"才是显示配置真正归属的会话。
    /// </remarks>
    internal static int ActiveConsoleSessionId()
    {
        var sessionId = WTSGetActiveConsoleSessionId();

        // 0xFFFFFFFF = 当前没有活动会话（无用户登录到控制台）。
        return sessionId == uint.MaxValue ? -1 : unchecked((int)sessionId);
    }

    /// <summary>本进程所在会话号（只用于就绪日志）。</summary>
    internal static int CurrentSessionId() => Process.GetCurrentProcess().SessionId;
}

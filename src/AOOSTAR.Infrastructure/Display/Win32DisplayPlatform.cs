using System.Globalization;
using System.Runtime.InteropServices;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using Microsoft.Win32;

namespace AOOSTAR.Infrastructure.Display;

/// <summary>
/// <see cref="IDisplayPlatform"/> 的 Win32 实现（SDS §5.7 #74–#80）。
/// </summary>
/// <remarks>
/// <para>
/// <b>实现层只做三件事</b>：读快照（<c>QueryDisplayConfig</c> + <c>DisplayConfigGetDeviceInfo</c> +
/// <c>EnumDisplaySettings</c> + <c>GetMonitorInfo</c>）、按 <see cref="TopologyPlanner"/> 的结果调
/// <c>SetDisplayConfig</c>、写状态文件。所有"该选哪块屏/该取哪个 source"的规则都在纯函数里，
/// 因为那些规则错了会<b>静默成功</b>（VALIDATE 返回 0 但配置是垃圾，#79.8），只能在单测里钉死。
/// </para>
/// <para>
/// <b>除参数校验外不抛异常</b>（#81.2）：所有失败折成 <see cref="DisplayOperationResult"/>，
/// 异常在 catch 里转成 <see cref="DisplayCode"/> 并写进证据。这些方法跑在 UI 线程的按钮回调里，
/// 抛出去等于"点一下就崩"；而这里的失败绝大多数是可预期的环境事实（没这块屏、没这个模式）。
/// </para>
/// <para>
/// <b>成功判定只认读回</b>（#74.3 / #77.7 / #79.7 / #81.4）：<c>SetDisplayConfig</c> 返回 0
/// 只证明"参数被接受"，它甚至接受过 <c>targetAvailable=0</c> 与 5 条同 target 的配置（#79.8）。
/// </para>
/// </remarks>
public sealed class Win32DisplayPlatform : IDisplayPlatform
{
    private const string TouchKey = @"Software\AOOSTARController\Desktop";
    private static readonly Lazy<bool> DetectedGFlip = new(() =>
    {
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            foreach (string key in new[] { "SystemProductName", "BaseBoardProduct", "SystemFamily" })
                if (bios?.GetValue(key) is string name && MachineCatalog.Devices.Detect(name) != MachineCatalog.TokenAuto)
                    return GFlipTouch.Detected(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return false;
    });

    public bool IsGFlip => DetectedGFlip.Value;
    private static bool LocalConsole
    {
        get
        {
            int id = CurrentSessionId();
            return id >= 0 && (uint)id == NativeDisplayMethods.WTSGetActiveConsoleSessionId();
        }
    }

    public bool AutoMapTouch
    {
        get
        {
            if (!IsGFlip || !LocalConsole) return false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(TouchKey);
                return key?.GetValue("AutoMapTouch") is null or "1";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    public bool SetAutoMapTouch(bool enabled)
    {
        if (!IsGFlip || !LocalConsole) return false;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(TouchKey);
            key.SetValue("AutoMapTouch", enabled ? "1" : "0");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// <c>pending-topology.json</c> 的截止余量：15 s 倒计时 + 5 s（SDS #80.3）。
    /// </summary>
    /// <remarks>
    /// 值定义在应用层（<see cref="DisplaySessionService.PendingDeadlineSeconds"/>）：拓扑 pending 由本类写、
    /// 模式 pending 由服务发起、看门狗读同一个 <c>deadlineUtc</c>，三处各写一个 20 就会给
    /// "什么时候该回滚"留下三个可漂移的答案。这里只转发，不重复定义。
    /// </remarks>
    public const int PendingDeadlineSeconds = DisplaySessionService.PendingDeadlineSeconds;

    /// <summary>拓扑互斥体（SDS #80.3：只有持锁方能恢复，防 UI 与看门狗双回滚）。</summary>
    public const string TopologyMutexName = @"Local\AOOSTARController.DisplayTopology";

    /// <summary>抢互斥体的上限。超过即认为"另一个变更正在进行"，不排队（排队会让 UI 卡住）。</summary>
    public const int TopologyMutexTimeoutMs = 2000;

    /// <summary>模式枚举的兜底上限（驱动异常时 <c>EnumDisplaySettingsEx</c> 可能不返回 false）。</summary>
    private const int MaxEnumeratedModes = 512;

    private readonly DisplayStateFiles _files;
    private readonly DisplayWatchdogClient _watchdog;
    private readonly Win32TouchBinding _touch;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    /// <summary>构造。</summary>
    /// <param name="files">状态文件（pending/backup/心跳）。</param>
    /// <param name="watchdog">看门狗存活客户端。</param>
    /// <param name="touch">触控绑定实现（默认真实实现，测试可注入假件）。</param>
    /// <param name="time">时钟（测试注入；生产为系统时钟）。</param>
    public Win32DisplayPlatform(
        DisplayStateFiles files,
        DisplayWatchdogClient watchdog,
        Win32TouchBinding? touch = null,
        TimeProvider? time = null)
    {
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _touch = touch ?? new Win32TouchBinding();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>生产形态：<c>%LocalAppData%\AOOSTARController</c> + 系统时钟。</summary>
    /// <summary>
    /// 最近一次 <see cref="ReadState"/> 的读路径诊断（每行一条，上限 40 行）。
    /// </summary>
    /// <remarks>
    /// <para><b>为什么必须有</b>：读失败会按契约收敛成"空状态 + 不猜"（NoActiveDisplay/NoBuiltIn），
    /// 调用方看到的是"没有屏"，而真实原因可能是某次 <c>DisplayConfigGetDeviceInfo</c> 的 rc——
    /// 不把 rc 暴露出来，"读不到"和"真的没有屏"就无法区分，370 实机验收时正是靠它定位的。
    /// 只追加不改写，供诊断读取，不进任何判定路径。</para>
    /// </remarks>
    internal static readonly System.Collections.Generic.List<string> LastReadDiagnostics = new();

    private static void NoteRead(string message)
    {
        // 保最新：40 条满后丢最旧的。此前"满后丢弃新条目"的实现把真正的异常证据
        // 挤出了列表（370 实机验收教训：platDiag 看着是空的，其实证据早被刷掉了）。
        var list = LastReadDiagnostics;
        if (list.Count >= 40)
        {
            list.RemoveAt(0);
        }

        list.Add(message);
    }

    /// <summary>诊断快照（<c>internal</c> 字段跨程序集不可见——UI 侧自检走这个公开只读口）。</summary>
    public static string[] SnapshotReadDiagnostics() => LastReadDiagnostics.ToArray();

    public static Win32DisplayPlatform CreateDefault(TimeProvider? time = null)
    {
        var files = new DisplayStateFiles(DisplayStateFiles.DefaultDirectory, time);
        return new Win32DisplayPlatform(files, new DisplayWatchdogClient(files, time), touch: null, time);
    }

    // ── 读 ───────────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public DisplayState ReadState()
    {
        try
        {
            if (!TryQueryAllPaths(out var paths, out var modes, out _))
            {
                // 读不出来不等于"没有屏"：但契约里没有 Uncertain 态，只能给空状态 +
                // Topology=Unknown（BuiltInDisplayResolver 会因此返回 null → 不全屏，不猜）。
                return EmptyState();
            }

            var state = BuildState(paths, modes);
            NoteRead($"read paths={paths.Length} modes={modes.Length} monitors={_monitorCacheCount} "
                + $"targets={state.AllTargets.Count} active={state.ActiveTargets.Count} topology={state.Topology}");
            return state;
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            // 原生封送/内存异常：折成空状态（不猜），调用方按 NoActiveDisplay 处理。
            // 例外本身必须留痕，否则"读不到"与"真的没有屏"不可区分（370 实机验收教训）。
            NoteRead("read exception " + exception.GetType().Name + ": " + exception.Message);
            return EmptyState();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TouchBindingView> ReadTouchBindings()
    {
        try
        {
            return _touch.ReadBindings(ReadState().AllTargets);
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            // 触控读失败同样必须留痕：370 实机验收时"绑定基线为空"若没有这条，
            // 无法区分"没有触控设备"与"匹配阶段抛异常"。
            NoteRead("touch-bindings exception " + exception.GetType().Name + ": " + exception.Message);
            return Array.Empty<TouchBindingView>();
        }
    }

    // ── 分辨率 ───────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public DisplayOperationResult SetMode(DisplayTarget display, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(display);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var evidence = new List<string>
        {
            "target=" + display.GdiDeviceName,
            "requested=" + width.ToString(CultureInfo.InvariantCulture) + "x" + height.ToString(CultureInfo.InvariantCulture),
        };

        if (string.IsNullOrEmpty(display.GdiDeviceName))
        {
            return new DisplayOperationResult(false, DisplayCode.NoActiveDisplay, "目标屏没有 GDI 名称，无法设置分辨率", evidence);
        }

        try
        {
            var current = NewDevMode();
            if (!NativeDisplayMethods.EnumDisplaySettingsEx(display.GdiDeviceName, DisplayConfigNative.EnumCurrentSettings, ref current, 0))
            {
                evidence.Add("rc=" + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture));
                return new DisplayOperationResult(false, DisplayCode.PlatformUnavailable, "读不到该显示器当前模式", evidence);
            }

            // 幂等（#74.1）：应用层已判过一次，这里再兜一次是因为"零调用"是硬要求——
            // 每拍一次 ChangeDisplaySettings 都会让屏幕闪黑，而 WM_DISPLAYCHANGE 会把它重新带进来。
            if (current.dmPelsWidth == width && current.dmPelsHeight == height)
            {
                evidence.Add("decision=no-op（已是目标分辨率）");
                return new DisplayOperationResult(true, DisplayCode.Ok, "已在目标分辨率", evidence);
            }

            evidence.Add("before=" + current.dmPelsWidth.ToString(CultureInfo.InvariantCulture) + "x"
                + current.dmPelsHeight.ToString(CultureInfo.InvariantCulture) + "@" + current.dmDisplayFrequency.ToString(CultureInfo.InvariantCulture));

            var supported = EnumerateModes(display.GdiDeviceName);
            if (!TryPickMode(supported, width, height, current.dmDisplayFrequency, out var picked))
            {
                evidence.Add("supported=" + DescribeModes(supported));
                return new DisplayOperationResult(false, DisplayCode.ModeUnsupported, "该显示器不支持目标分辨率（不近似降级）", evidence);
            }

            var requested = current;
            requested.dmPelsWidth = picked.Width;
            requested.dmPelsHeight = picked.Height;
            requested.dmDisplayFrequency = picked.RefreshHz;
            requested.dmBitsPerPel = picked.BitsPerPel;
            requested.dmFields = DisplayConfigNative.DmPelsWidth
                | DisplayConfigNative.DmPelsHeight
                | DisplayConfigNative.DmDisplayFrequency
                | DisplayConfigNative.DmBitsPerPel;

            var rc = NativeDisplayMethods.ChangeDisplaySettingsEx(
                display.GdiDeviceName,
                ref requested,
                IntPtr.Zero,
                DisplayConfigNative.CdsUpdateRegistry,
                IntPtr.Zero);

            evidence.Add("rc=" + rc.ToString(CultureInfo.InvariantCulture));
            if (rc != DisplayConfigNative.DispChangeSuccessful)
            {
                return new DisplayOperationResult(false, MapDisplayChangeRc(rc), "设置分辨率被系统拒绝", evidence);
            }

            // 读回只比宽高（#74.3）：驱动可能把刷新率归一化，拿刷新率判定会造出假失败。
            var after = NewDevMode();
            if (!NativeDisplayMethods.EnumDisplaySettingsEx(display.GdiDeviceName, DisplayConfigNative.EnumCurrentSettings, ref after, 0))
            {
                evidence.Add("readback=unreadable");
                RollbackDisplayMode(display.GdiDeviceName, current, evidence);
                return new DisplayOperationResult(false, DisplayCode.ReadbackMismatch, "设置后读不回模式，已回滚", evidence);
            }

            evidence.Add("after=" + after.dmPelsWidth.ToString(CultureInfo.InvariantCulture) + "x"
                + after.dmPelsHeight.ToString(CultureInfo.InvariantCulture) + "@" + after.dmDisplayFrequency.ToString(CultureInfo.InvariantCulture));

            if (after.dmPelsWidth != width || after.dmPelsHeight != height)
            {
                // 不符立刻回滚（#74.3）：把屏幕留在"用户没要求的模式"上比失败更糟。
                RollbackDisplayMode(display.GdiDeviceName, current, evidence);
                return new DisplayOperationResult(false, DisplayCode.ReadbackMismatch, "分辨率读回与请求不符，已回滚", evidence);
            }

            return new DisplayOperationResult(true, DisplayCode.Ok, "已切换到目标分辨率", evidence);
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            evidence.Add("exception=" + exception.GetType().Name);
            return new DisplayOperationResult(false, DisplayCode.PlatformUnavailable, "设置分辨率时发生平台异常", evidence);
        }
    }

    /// <summary>
    /// 带模式 pending 的 <see cref="SetMode"/>（B3b-1）：先落盘"改之前是什么模式"，再动硬件。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么"读改之前的模式"与"写 pending"必须在持锁状态下相邻</b>：两者之间只要插进另一个
    /// 显示变更，pending 里记的就不是这次改写前的那一个模式，超时回滚会把屏幕退到一份更早的状态。
    /// 服务层没有这把锁，所以整段下沉到实现层（与 <see cref="SetExtendedTopology"/> 同一分工）。
    /// </para>
    /// <para>
    /// <b>为什么不复用 <see cref="SetMode"/> 的幂等短路来跳过 pending</b>：幂等判定服务层已经做过一遍，
    /// 这里再判一次只是为了"锁内看到的事实"——两次判定之间屏幕可能被别人改回 1080p，
    /// 那时写 pending 再走一遍 <c>ChangeDisplaySettings</c> 等于让屏幕白闪一次。
    /// </para>
    /// </remarks>
    public DisplayOperationResult SetModeWithPending(DisplayTarget display, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(display);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        lock (_gate)
        {
            var evidence = new List<string>();

            try
            {
                using var lease = TryAcquireTopologyMutex(out var mutexError);
                if (lease is null)
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PendingUnresolved,
                        "另一个显示变更正在进行（拓扑互斥体被占用），本次不改分辨率",
                        new[] { mutexError });
                }

                if (string.IsNullOrEmpty(display.GdiDeviceName))
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.NoActiveDisplay,
                        "目标屏没有 GDI 名称，无法记录回滚依据",
                        evidence);
                }

                if (!TryReadCurrentDevMode(display.GdiDeviceName, out var before))
                {
                    evidence.Add("rc=" + Marshal.GetLastPInvokeError().ToString(CultureInfo.InvariantCulture));
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "读不到该显示器当前模式，无法记录回滚依据（分辨率未改动）",
                        evidence);
                }

                if (before.dmPelsWidth == width && before.dmPelsHeight == height)
                {
                    evidence.Add("decision=no-op（已是目标分辨率）");
                    return new DisplayOperationResult(true, DisplayCode.Ok, "已在目标分辨率", evidence);
                }

                var now = _time.GetUtcNow();
                var deadline = now.AddSeconds(PendingDeadlineSeconds);
                var pending = DisplayStateFiles.CreateModePending(
                    new PendingModeTarget(display.GdiDeviceName, before.dmPelsWidth, before.dmPelsHeight),
                    ReadState().Topology,
                    PendingPhase.AboutToApply,
                    now,
                    deadline,
                    Environment.ProcessId,
                    CurrentSessionId());

                if (!_files.TryWritePending(pending, out var pendingError))
                {
                    // 没有回滚依据就不许改分辨率：这一条与拓扑切换的 S4 同一条纪律。
                    evidence.Add("pending=" + pendingError);
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "pending-topology 写入失败，已中止（看门狗无法兜底）",
                        evidence);
                }

                evidence.Add("pending=mode");
                evidence.Add("before=" + before.dmPelsWidth.ToString(CultureInfo.InvariantCulture)
                    + "x" + before.dmPelsHeight.ToString(CultureInfo.InvariantCulture));
                evidence.Add("deadlineUtc=" + deadline.ToString("O", CultureInfo.InvariantCulture));

                var applied = SetMode(display, width, height);
                evidence.AddRange(applied.Evidence);

                if (!applied.Ok)
                {
                    // pending 有意保留：服务会立刻按它回滚；服务也没成功时，看门狗到点再试。
                    // 删掉它等于把"屏幕可能已被改了一半"这个事实从唯一的凭证里抹掉。
                    evidence.Add("pending=retained（失败路径，等待回滚）");
                    return applied with { Evidence = evidence };
                }

                var appliedPending = pending with
                {
                    Phase = PendingPhase.Applied,
                    TimestampUtc = _time.GetUtcNow(),
                };

                // 阶段更新失败不中止：硬件已经改好了，此时中止只会留下一份"看起来没应用"的 pending。
                if (!_files.TryWritePending(appliedPending, out var phaseError))
                {
                    evidence.Add("pending-phase=" + phaseError);
                }

                return new DisplayOperationResult(true, applied.Code, applied.Message, evidence);
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "设置分辨率时发生平台异常（结果未确认，pending/快照可能已落盘）",
                    evidence);
            }
        }
    }

    // ── 拓扑 ─────────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public DisplayOperationResult ShowOnlyExternal(uint? expectedTargetId = null) =>
        ApplyTopology(TopologyGroup.PhysicalExternal, expectedTargetId);

    /// <inheritdoc />
    public DisplayOperationResult ShowOnlyInternal() =>
        ApplyTopology(TopologyGroup.Internal, preferredTargetId: null);

    // ── 扩展拓扑 + 摆位（SDS §5.1 / §5.2 阶段 A、B） ─────────────────────────

    /// <inheritdoc />
    public DisplayOperationResult SetExtendedTopology()
    {
        lock (_gate)
        {
            var evidence = new List<string>();

            try
            {
                using var lease = TryAcquireTopologyMutex(out var mutexError);
                if (lease is null)
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PendingUnresolved,
                        "另一个显示变更正在进行（拓扑互斥体被占用），本次不点亮扩展",
                        new[] { mutexError });
                }

                if (!TryQueryAllPaths(out var paths, out var modes, out var queryRc))
                {
                    return new DisplayOperationResult(
                        false,
                        MapRc(queryRc),
                        "读不到当前显示配置，无法点亮扩展拓扑",
                        new[] { "rc=" + queryRc.ToString(CultureInfo.InvariantCulture) });
                }

                // S4a + S4：本次事务的"变更前"就是此刻。快照与 pending 都必须在写硬件**之前**落盘
                // （与 ApplyTopology 同构）——晚一步写下来的就是扩展态，回滚会回到一个用户从没见过的配置。
                var snapshot = CaptureSnapshot(paths, modes, BuildCandidates(paths, modes, EnumerateMonitors()));
                if (!_files.TryWriteBackup(snapshot, out var backupError))
                {
                    evidence.Add("backup=" + backupError);
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "显示配置快照写入失败，已中止（没有回滚依据就不许动屏幕）",
                        evidence);
                }

                var now = _time.GetUtcNow();
                var pending = DisplayStateFiles.CreatePending(
                    snapshot,
                    PendingPhase.AboutToApply,
                    now,
                    now.AddSeconds(PendingDeadlineSeconds),
                    Environment.ProcessId,
                    CurrentSessionId());

                if (!_files.TryWritePending(pending, out var pendingError))
                {
                    evidence.Add("pending=" + pendingError);
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "pending-topology 写入失败，已中止（看门狗无法兜底）",
                        evidence);
                }

                // 阶段 A：TOPOLOGY_* 自带语义，不需要 path/mode 数组。**不带** SAVE_TO_DATABASE，
                // 落库只发生在六条校验全过之后的 Persist（SDS §5.2 / §7.2）。
                var rc = NativeDisplayMethods.SetDisplayConfig(0, null, 0, null, TopologyPlanner.ExtendedTopologyFlags);
                evidence.Add("rc=" + rc.ToString(CultureInfo.InvariantCulture));
                evidence.Add("flags=topology-extend|apply|path-persist-if-required");

                if (rc != 0)
                {
                    return new DisplayOperationResult(false, MapRc(rc), "系统拒绝点亮扩展拓扑", evidence);
                }

                var applied = pending with
                {
                    Phase = PendingPhase.Applied,
                    TimestampUtc = _time.GetUtcNow(),
                };

                // 阶段更新失败不中止：硬件已经动了，此时中止只会留下一份"看起来没应用"的 pending。
                if (!_files.TryWritePending(applied, out var phaseError))
                {
                    evidence.Add("pending-phase=" + phaseError);
                }

                // 读回是唯一成功判据（#79.7）：TOPOLOGY_EXTEND 在 VALIDATE 语义下也接受不可行配置
                // （#79.8），"调用返回 0"不能证明两块屏真的同时在桌面里。
                var state = ReadState();
                evidence.Add("readback=" + DescribeActive(state.ActiveTargets));

                CountActiveGroups(state, out var internalCount, out var externalCount);
                evidence.Add(
                    "internal=" + internalCount.ToString(CultureInfo.InvariantCulture)
                    + " external=" + externalCount.ToString(CultureInfo.InvariantCulture));

                if (internalCount == 0 || externalCount == 0)
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.ReadbackMismatch,
                        "扩展拓扑读回不成立（内置与外接没有同时活动）",
                        evidence);
                }

                return new DisplayOperationResult(true, DisplayCode.Ok, "已点亮扩展拓扑（未落库）", evidence);
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "点亮扩展拓扑时发生平台异常（结果未确认，pending/快照可能已落盘）",
                    evidence);
            }
        }
    }

    /// <inheritdoc />
    public DisplayOperationResult ApplyPositions(
        IReadOnlyList<DisplayPositionTarget> positions,
        PositionApplyMode mode)
    {
        ArgumentNullException.ThrowIfNull(positions);
        if (positions.Count == 0)
        {
            // 参数校验（不是"平台失败"）：空列表等于没说要摆哪块屏，静默返回 Ok 会让调用方
            // 以为位置已经对上了。
            throw new ArgumentException("至少要给出一块屏的位置。", nameof(positions));
        }

        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var position in positions)
        {
            if (string.IsNullOrEmpty(position.GdiDeviceName))
            {
                throw new ArgumentException("位置目标缺少 GDI 名称。", nameof(positions));
            }

            if (!seenTargets.Add(position.GdiDeviceName))
            {
                // 同一块屏两个位置：后者会静默覆盖前者，读回只看到其中一个，"成功"是假的。
                throw new ArgumentException("同一块屏出现了两个位置：" + position.GdiDeviceName, nameof(positions));
            }
        }

        lock (_gate)
        {
            var evidence = new List<string>
            {
                "mode=" + mode,
                "positions=" + positions.Count.ToString(CultureInfo.InvariantCulture),
            };

            try
            {
                using var lease = TryAcquireTopologyMutex(out var mutexError);
                if (lease is null)
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PendingUnresolved,
                        "另一个显示变更正在进行（拓扑互斥体被占用），本次不摆位",
                        new[] { mutexError });
                }

                if (!TryQueryAllPaths(out var paths, out var modes, out var queryRc))
                {
                    return Failed(DisplayCode.PlatformUnavailable, "读不到当前显示配置，无法摆位", "rc=" + queryRc.ToString(CultureInfo.InvariantCulture));
                }

                if (modes.Length == 0)
                {
                    // 没有 mode 数组就只能自己拼一份，而自拼的像素时钟/消隐与显示器能力脱钩（#79.5 的教训）。
                    return Failed(DisplayCode.InvalidConfig, "系统没有返回 mode 记录，无法原样回灌（不自己拼 mode）", "modes=0");
                }

                if (!TryBuildPositionRequest(paths, modes, positions, evidence, out var submitPaths, out var submitModes, out var buildCode, out var buildMessage))
                {
                    return Failed(buildCode, buildMessage);
                }

                evidence.Add(
                    "submit=paths " + submitPaths.Length.ToString(CultureInfo.InvariantCulture)
                    + " modes " + submitModes.Length.ToString(CultureInfo.InvariantCulture));

                int Submit(uint flags) => NativeDisplayMethods.SetDisplayConfig(
                    (uint)submitPaths.Length,
                    submitPaths,
                    (uint)submitModes.Length,
                    submitModes,
                    flags);

                var rc = Submit(mode == PositionApplyMode.AllowChanges
                    ? TopologyPlanner.ApplyPositionsAllowChangesFlags
                    : TopologyPlanner.ApplyPositionsExactFlags);

                // AllowChanges 是"允许系统微调"的许可位：即便 rc==0，微调后的坐标也只能由读回给出，
                // 因此这里如实记下这一次到底用了哪一档（调用方据此缓存 displayUsesAllowChanges）。
                var usedAllowChanges = mode == PositionApplyMode.AllowChanges;
                var persistFailed = false;
                evidence.Add("exact-rc=" + rc.ToString(CultureInfo.InvariantCulture));

                if (mode == PositionApplyMode.Persist)
                {
                    // 落库档：先 Exact 再 AllowChanges，**成功之后**才 | SAVE_TO_DATABASE。
                    // 反过来（先落库再确认）会把一份系统还没接受的位置写进机器级显示库。
                    if (rc != 0)
                    {
                        rc = Submit(TopologyPlanner.ApplyPositionsAllowChangesFlags);
                        usedAllowChanges = true;
                        evidence.Add("retry=allow-changes rc=" + rc.ToString(CultureInfo.InvariantCulture));
                    }

                    if (rc == 0)
                    {
                        // 落库必须用**刚成功的那一档**：本机若靠 ALLOW_CHANGES 才摆好，
                        // 换成不带它的 flag 会以同一个限制再失败一次，于是"摆好→校验过→落库失败→回滚"，
                        // 用户每次点扩展都白折腾两三轮，功能等于永远不可用。
                        var saveFlags = usedAllowChanges
                            ? TopologyPlanner.ApplyPositionsAllowChangesPersistFlags
                            : TopologyPlanner.ApplyPositionsPersistFlags;
                        var saveRc = Submit(saveFlags);
                        evidence.Add("persist=save-to-database rc=" + saveRc.ToString(CultureInfo.InvariantCulture));

                        // 落库失败时把 rc 记成落库那一次的：日志里的 rc 是"决定性那一步的返回码"，
                        // 记成"摆位成功"的 0 会让 370 现场以为落库也成功了。
                        if (saveRc != 0)
                        {
                            rc = saveRc;
                            persistFailed = true;
                        }
                    }
                }

                // 全方法只有这一行以 rc= 开头：服务层会把**第一条** rc= 解析进日志的 rc 字段，
                // 多写几条就会让"最终决定成败的那次调用"被前面的重试码盖掉。
                evidence.Add("rc=" + rc.ToString(CultureInfo.InvariantCulture));
                evidence.Add("allow-changes=" + (usedAllowChanges ? "true" : "false"));

                if (rc != 0)
                {
                    var message = persistFailed
                        ? "位置已摆好，但落库被系统拒绝（重启后会回到旧位置）"
                        : usedAllowChanges ? "带 ALLOW_CHANGES 摆位仍被系统拒绝" : "系统拒绝精确摆位";

                    return Failed(MapRc(rc), message);
                }

                // 读回：逐块确认"还在活动拓扑里"。坐标本身由 Application 层六条校验判定
                // （AllowChanges 允许系统微调，这里按精确相等判会把它判成假失败）。
                var state = ReadState();
                evidence.Add("readback=" + DescribeActive(state.ActiveTargets));

                foreach (var position in positions)
                {
                    if (!TryFindActiveTarget(state, position.GdiDeviceName, out var actual))
                    {
                        evidence.Add("missing=" + position.GdiDeviceName);
                        return Failed(DisplayCode.ReadbackMismatch, "摆位后目标屏不在活动拓扑里");
                    }

                    evidence.Add(
                        "position=" + position.GdiDeviceName
                        + "@(" + actual.Bounds.Left.ToString(CultureInfo.InvariantCulture)
                        + "," + actual.Bounds.Top.ToString(CultureInfo.InvariantCulture) + ")");
                }

                return new DisplayOperationResult(
                    true,
                    DisplayCode.Ok,
                    mode == PositionApplyMode.Persist ? "已摆位并落库" : "已摆位（未落库）",
                    evidence);

                DisplayOperationResult Failed(DisplayCode code, string message, params string[] extra)
                {
                    if (extra.Length > 0)
                    {
                        evidence.AddRange(extra);
                    }

                    return new DisplayOperationResult(false, code, message, evidence);
                }
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "摆位时发生平台异常（结果未确认）",
                    evidence);
            }
        }
    }

    /// <summary>
    /// 构造摆位请求：<b>原样回灌</b>读回的 mode 数组，只改被点名屏的 <c>sourceMode.position</c>。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么整份 mode 数组原样回灌</b>：<c>SetDisplayConfig</c> 要求供给的 path 里的
    /// <c>modeInfoIdx</c> 指向供给的 mode 数组。裁掉"用不到的 mode"会让下标整体错位，
    /// 轻则 87，重则每条 path 静默指向另一条模式（分辨率变了但不报错）。
    /// </para>
    /// <para>
    /// <b>为什么只提交活动 path</b>：把 inactive path 一并提交等于把它们重新打开，
    /// "仅内置"之类的状态会被悄悄改回扩展。非活动 path 的位置本来也不进桌面，摆它没有意义。
    /// </para>
    /// <para>
    /// <b>同一 source 两个 target</b>（复制态）：复制态下两条 path 共用一条 source，
    /// 给它写两个位置只能生效一个。这里直接拒绝并说明原因，而不是让后一个静默覆盖前一个。
    /// </para>
    /// </remarks>
    private static bool TryBuildPositionRequest(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes,
        IReadOnlyList<DisplayPositionTarget> positions,
        List<string> evidence,
        out NativeDisplayMethods.DisplayConfigPathInfo[] submitPaths,
        out NativeDisplayMethods.DisplayConfigModeInfo[] submitModes,
        out DisplayCode code,
        out string message)
    {
        submitPaths = Array.Empty<NativeDisplayMethods.DisplayConfigPathInfo>();
        submitModes = Array.Empty<NativeDisplayMethods.DisplayConfigModeInfo>();
        code = DisplayCode.Ok;
        message = string.Empty;

        var activeIndices = new List<int>(paths.Length);
        var gdiToPathIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < paths.Length; i++)
        {
            if ((paths[i].flags & DisplayConfigNative.PathActive) == 0)
            {
                continue;
            }

            activeIndices.Add(i);

            var gdi = ReadGdiName(paths[i].sourceInfo.adapterId, paths[i].sourceInfo.id);
            if (gdi.Length > 0)
            {
                gdiToPathIndex[gdi] = i;
            }
        }

        if (activeIndices.Count == 0)
        {
            code = DisplayCode.ReadbackMismatch;
            message = "当前没有任何活动 path，无法摆位";
            return false;
        }

        // 整份复制：mode 数组是"读回来的事实"，不是可以随手重构的中间结构。
        submitModes = (NativeDisplayMethods.DisplayConfigModeInfo[])modes.Clone();

        submitPaths = new NativeDisplayMethods.DisplayConfigPathInfo[activeIndices.Count];
        for (var i = 0; i < activeIndices.Count; i++)
        {
            var path = paths[activeIndices[i]];

            // 只留活动位：其余 flag 位（例如"已强制"）会让系统认为我们在覆盖一个它不接受的状态。
            path.flags &= DisplayConfigNative.PathActive;
            submitPaths[i] = path;
        }

        var usedSources = new HashSet<string>(StringComparer.Ordinal);

        foreach (var position in positions)
        {
            if (!gdiToPathIndex.TryGetValue(position.GdiDeviceName, out var pathIndex))
            {
                evidence.Add("missing=" + position.GdiDeviceName);
                code = DisplayCode.NoPathForTarget;
                message = "要摆位的屏不在活动拓扑里：" + position.GdiDeviceName;
                return false;
            }

            var path = paths[pathIndex];
            var sourceModeIndex = path.sourceInfo.modeInfoIdx;

            if (sourceModeIndex >= submitModes.Length
                || submitModes[sourceModeIndex].infoType != DisplayConfigNative.ModeInfoTypeSource)
            {
                // 源模式读不到就无法只改 position（改的是源模式里的字段）。自己拼一条源模式
                // 会把宽高/像素格式一起换成猜的值，那已经不是"摆位"了。
                evidence.Add(
                    "source-mode=unresolved gdi=" + position.GdiDeviceName
                    + " idx=" + sourceModeIndex.ToString(CultureInfo.InvariantCulture));
                code = DisplayCode.InvalidConfig;
                message = "读不到该屏的源模式，无法只改位置（不自己拼模式）";
                return false;
            }

            var sourceKey = path.sourceInfo.adapterId.HighPart.ToString("X8", CultureInfo.InvariantCulture)
                + ":"
                + path.sourceInfo.adapterId.LowPart.ToString("X8", CultureInfo.InvariantCulture)
                + ":"
                + path.sourceInfo.id.ToString(CultureInfo.InvariantCulture);

            if (!usedSources.Add(sourceKey))
            {
                code = DisplayCode.InvalidConfig;
                message = "两条 path 共用同一条 source（复制态），无法给它们分别摆位";
                return false;
            }

            submitModes[sourceModeIndex].modeInfo.sourceMode.positionX = position.X;
            submitModes[sourceModeIndex].modeInfo.sourceMode.positionY = position.Y;

            evidence.Add(
                "set=" + position.GdiDeviceName
                + "@(" + position.X.ToString(CultureInfo.InvariantCulture)
                + "," + position.Y.ToString(CultureInfo.InvariantCulture) + ")");
        }

        return true;
    }

    /// <summary>按 GDI 名在活动集合里找同一块屏（大小写不敏感，与全仓的身份比较口径一致）。</summary>
    private static bool TryFindActiveTarget(DisplayState state, string gdiDeviceName, out DisplayTarget target)
    {
        foreach (var candidate in state.ActiveTargets)
        {
            if (string.Equals(candidate.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                target = candidate;
                return true;
            }
        }

        target = null!;
        return false;
    }

    /// <summary>活动集合里内置组与外接组各有几块（阶段 A 的读回判据）。</summary>
    private static void CountActiveGroups(DisplayState state, out int internalCount, out int externalCount)
    {
        internalCount = 0;
        externalCount = 0;

        foreach (var target in state.ActiveTargets)
        {
            if (target.IsInternal)
            {
                internalCount++;
            }
            else
            {
                externalCount++;
            }
        }
    }

    // ── 触控 ─────────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public DisplayOperationResult BindTouchTo(DisplayTarget display, IReadOnlyList<TouchDeviceView> devices)
    {
        ArgumentNullException.ThrowIfNull(display);
        ArgumentNullException.ThrowIfNull(devices);

        if (!IsGFlip || !LocalConsole)
            return DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "仅支持本机 G-FLIP 触控映射");

        try
        {
            var evidence = new List<string> { "target=" + display.GdiDeviceName };

            if (devices.Count == 0)
            {
                return new DisplayOperationResult(false, DisplayCode.NoTouchDevice, "没有需要绑定的触控设备", evidence);
            }

            // 目标屏句柄必须现取（#77.4）：拓扑变化后旧句柄可能已被回收。
            var monitor = FindMonitorHandle(display.GdiDeviceName);
            if (monitor == IntPtr.Zero)
            {
                evidence.Add("monitor=not-found");
                return new DisplayOperationResult(
                    false,
                    DisplayCode.NoActiveDisplay,
                    "目标显示器当前不在活动拓扑里（关屏后无法绑定触控）",
                    evidence);
            }

            evidence.Add("monitor=resolved");

            // 读回要按 path 比身份，而设备只回 GDI 名——把同一份 AllTargets 交给端口做 gdi→path 映射。
            // 这里再读一次状态是有意的：绑定期间拓扑可能刚被 S5 改过，用调用前的快照会把
            // "刚被关掉的那块屏"当成还在，读回于是永远对不上。
            var current = ReadState();
            if (!GFlipTouch.SameTarget(GFlipTouch.Target(current), display) || monitor != FindMonitorHandle(display.GdiDeviceName))
                return DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "GEM12 屏幕连接已变化，请重新选择");
            var result = _touch.Bind(devices, monitor, display, current.AllTargets);
            evidence.AddRange(result.Evidence);
            return result with { Evidence = evidence };
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            return new DisplayOperationResult(
                false,
                DisplayCode.PlatformUnavailable,
                "绑定触控时发生平台异常",
                new[] { "exception=" + exception.GetType().Name });
        }
    }

    // ── 快照 ─────────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public DisplayOperationResult CaptureBackup()
    {
        lock (_gate)
        {
            try
            {
                if (!TryCaptureSnapshot(out var snapshot, out var error))
                {
                    return new DisplayOperationResult(false, DisplayCode.PlatformUnavailable, "读取当前显示配置失败，无法快照", new[] { error });
                }

                if (!_files.TryWriteBackup(snapshot!, out var writeError))
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "显示配置快照写入失败（S5 之前必须有快照，否则切坏了无法恢复）",
                        new[] { writeError ?? string.Empty });
                }

                return new DisplayOperationResult(
                    true,
                    DisplayCode.Ok,
                    "已保存显示配置快照",
                    new[]
                    {
                        "paths=" + snapshot!.Paths.Count.ToString(CultureInfo.InvariantCulture),
                        "modes=" + snapshot.Modes.Count.ToString(CultureInfo.InvariantCulture),
                        "topology=" + snapshot.Topology,
                        "file=" + DisplayStateFiles.BackupFileName,
                    });
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                // 与 SetMode 同一收敛口径（#81.2）：快照是 S5 的前置条件，它的失败必须是可读的 Code，
                // 不能让异常穿透到按钮回调——那会把"没有回滚依据"变成一次崩溃。
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "写显示配置快照时发生平台异常（S5 不得发起）",
                    new[] { "exception=" + exception.GetType().Name });
            }
        }
    }

    /// <inheritdoc />
    public DisplayConfigBackup? ReadBackup()
    {
        try
        {
            return _files.ReadBackup();
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            _ = exception;
            return null;
        }
    }

    /// <inheritdoc />
    public DisplayOperationResult RestoreFromBackup()
    {
        lock (_gate)
        {
            var backup = _files.ReadBackup();
            if (backup is null)
            {
                return new DisplayOperationResult(false, DisplayCode.NoBackup, "没有可恢复的显示配置快照", Array.Empty<string>());
            }

            return RestoreSnapshot(backup);
        }
    }

    // ── pending ──────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public PendingTopology? ReadPending()
    {
        var read = _files.ReadPending();
        return read.State is PendingState.Live or PendingState.Expired ? read.Pending : null;
    }

    /// <inheritdoc />
    public DisplayOperationResult ResolvePending()
    {
        lock (_gate)
        {
            var evidence = new List<string>();
            try
            {
                return ResolvePendingCore(evidence);
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                // S2 跑在启动路径上：这里抛异常等于应用起不来，而残留 pending 本身只是"可能要回滚"。
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "处理残留 pending 时发生平台异常（pending 保留，可重试）",
                    evidence);
            }
        }
    }

    private DisplayOperationResult ResolvePendingCore(List<string> evidence)
    {
        using var lease = TryAcquireTopologyMutex(out var mutexError);
        if (lease is null)
        {
            return new DisplayOperationResult(
                false,
                DisplayCode.PendingUnresolved,
                "另一个显示变更正在进行（拓扑互斥体被占用），本进程不参与恢复",
                new[] { mutexError });
        }

        var read = _files.ReadPending();
        evidence.Add(read.Diagnostic);

        switch (read.State)
        {
            case PendingState.Missing:
                return new DisplayOperationResult(true, DisplayCode.Ok, "没有残留的 pending", evidence);

            case PendingState.Corrupted:
                // 损坏的 pending 不能拿来恢复（#80.10 只告警不动手），但也不能永远挡着启动路径：
                // 归档改名而不是删除，现场证据留在旁边。
                var archive = ArchiveCorruptPending();
                evidence.Add("archive=" + archive);
                return new DisplayOperationResult(true, DisplayCode.Ok, "残留 pending 损坏，已归档（未改动显示配置）", evidence);

            default:
                break;
        }

        var pending = read.Pending!;
        if (pending.UiSessionId != CurrentSessionId())
        {
            evidence.Add(
                "session=mismatch pending=" + pending.UiSessionId.ToString(CultureInfo.InvariantCulture)
                + " current=" + CurrentSessionId().ToString(CultureInfo.InvariantCulture));
            return new DisplayOperationResult(false, DisplayCode.WrongSession, "残留 pending 属于其它会话，本会话不动手", evidence);
        }

        if (pending.Phase == PendingPhase.Committed)
        {
            // 已经提交过：只清文件，不回滚。
            _files.TryDeletePending(out _);
            evidence.Add("phase=committed");
            return new DisplayOperationResult(true, DisplayCode.Ok, "残留 pending 已提交，已清理", evidence);
        }

        if (pending.UiPid == Environment.ProcessId && read.State == PendingState.Live)
        {
            // 本进程自己刚写下的、还没到期的变更：倒计时由 UI 负责，S2 不插手。
            evidence.Add("phase=" + pending.Phase + " owner=self");
            return new DisplayOperationResult(true, DisplayCode.Ok, "本进程的显示变更仍在倒计时中，S2 不处理", evidence);
        }

        if (pending.Kind == PendingKind.Mode)
        {
            // 模式 pending 的回滚依据是"那块屏的旧宽高"，不是 paths/modes。这里只做转交：
            // 若误走下面的 RestoreSnapshot，会用一份空快照去 SetDisplayConfig —— 用户的拓扑被"恢复"
            // 成空配置，而真正要退的分辨率一点没变。
            evidence.Add("kind=mode（转交模式回滚，不用拓扑快照）");
            return RestorePendingModeCore(evidence, pending);
        }

        // 按快照恢复：pending 里的 paths/modes 就是变更前的那份配置。
        var snapshot = new DisplayConfigBackup(pending.Paths, pending.Modes, pending.Topology, pending.TimestampUtc);
        var restore = RestoreSnapshot(snapshot);
        evidence.Add("restore=" + restore.Code);
        evidence.AddRange(restore.Evidence);

        // 只有"拓扑已经回去了"才允许丢 pending（SDS §5.4）：Ok 与 PartialRestore 都算。
        // 部分回滚里位置没恢复，但 pending 盯的是拓扑——以及它没被清掉时，下一次切换会被
        // "另一个变更尚未结算"永久挡住，用户唯一的出路变成重启应用。
        if (!ShouldClearPendingAfterRestore(restore.Code))
        {
            if (ShouldArchiveUnrestorablePending(pending, _time.GetUtcNow(), restore.Code))
            {
                // 过期 + 回不动 = 回滚依据已失效，永久重试只会把启动路径挡死（370 实测）。
                // 归档留证而不是删除：现场还在旁边，人工可查。
                evidence.Add("archive=" + ArchiveCorruptPending());
                return new DisplayOperationResult(
                    true,
                    DisplayCode.Ok,
                    "残留 pending 已过期且回滚未成功（快照多半已因重启失效），已归档（未再改动显示配置）",
                    evidence);
            }

            return new DisplayOperationResult(
                false,
                DisplayCode.PendingUnresolved,
                "残留 pending 的回滚未成功，pending 保留（可重试）",
                evidence);
        }

        _files.TryDeletePending(out var deleteError);
        if (deleteError is not null)
        {
            evidence.Add("delete=" + deleteError);
        }

        if (restore.Code == DisplayCode.PartialRestore)
        {
            evidence.Add("rollback-state=partial");
            return new DisplayOperationResult(
                false,
                DisplayCode.PartialRestore,
                "已按残留 pending 回滚（主屏位置未恢复），pending 已清理",
                evidence);
        }

        return new DisplayOperationResult(true, DisplayCode.Ok, "已按残留 pending 回滚并清理", evidence);
    }

    /// <summary>
    /// 回滚之后是否必须丢弃 pending（SDS §5.4）。
    /// </summary>
    /// <remarks>
    /// <b><see cref="DisplayCode.PartialRestore"/> 也必须清</b>：它表示"拓扑回去了、位置没回去"，
    /// pending 里已经没有任何"可回滚的拓扑"。留着它不会换来一次更好的恢复（S2 这一层不能替用户摆位置），
    /// 只会让下一次拓扑切换被"另一个变更尚未结算"挡死。判据抽成纯函数，是因为它跑在
    /// 启动路径 + 真机读回上，395 无法构造那种读回。
    /// </remarks>
    internal static bool ShouldClearPendingAfterRestore(DisplayCode restoreCode) =>
        restoreCode is DisplayCode.Ok or DisplayCode.PartialRestore;

    /// <summary>
    /// 过期 pending 的回滚失败是否应当<b>归档收敛</b>（2026-11-12，370 真机事故的治本）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须有这条</b>：pending 里嵌的快照携带会话相关的 TargetId/SourceId，跨重启后
    /// 大概率失效——回滚会永远失败，而看门狗每 30 s 重试、每次启动都报红条，永不收敛
    /// （370 实测：B1.5 测试遗留的过期拓扑 pending 正是这种死循环）。
    /// 判据 = <b>回滚失败 ∧ deadline 已过</b>：deadline 没过的（Live）仍保留重试——确认窗口还没关，
    /// 也许下一拍就能回滚；过了窗口还回不去的，只能承认"这份回滚依据已经失效"，
    /// 归档留证（与损坏 pending 同机制）而不是永久挡路。用 deadline 判而不是 PendingState 判，
    /// 是因为转交路径（knownPending）手上没有 state，两条路径只能用同一把尺子。
    /// </remarks>
    internal static bool ShouldArchiveUnrestorablePending(PendingTopology? pending, DateTimeOffset now, DisplayCode restoreCode) =>
        pending is not null
        && pending.DeadlineUtc <= now
        && !ShouldClearPendingAfterRestore(restoreCode);

    /// <inheritdoc />
    public DisplayOperationResult RestorePendingMode()
    {
        lock (_gate)
        {
            var evidence = new List<string>();
            try
            {
                using var lease = TryAcquireTopologyMutex(out var mutexError);
                if (lease is null)
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PendingUnresolved,
                        "另一个显示变更正在进行（拓扑互斥体被占用），本进程不参与恢复",
                        new[] { mutexError });
                }

                return RestorePendingModeCore(evidence, knownPending: null);
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                // 与 ResolvePending 同一收敛口径：恢复跑在超时路径上，抛异常会让看门狗的巡检循环死掉。
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "恢复旧分辨率时发生平台异常（pending 保留，可重试）",
                    evidence);
            }
        }
    }

    /// <summary>
    /// 模式 pending 的回滚主体。<paramref name="knownPending"/> 非空时表示调用方（S2）已经持锁读过，
    /// 不再重复读盘——重复读会拿到"另一个进程刚改过"的另一个版本。
    /// </summary>
    private DisplayOperationResult RestorePendingModeCore(List<string> evidence, PendingTopology? knownPending)
    {
        var pending = knownPending;

        if (pending is null)
        {
            var read = _files.ReadPending();
            evidence.Add(read.Diagnostic);

            if (read.State == PendingState.Missing)
            {
                return new DisplayOperationResult(true, DisplayCode.Ok, "没有残留的 pending（无需恢复）", evidence);
            }

            if (read.State == PendingState.Corrupted)
            {
                // 损坏的 pending 不能拿来恢复（#80.10），但也不能永远挡着启动路径：归档而不是删除。
                evidence.Add("archive=" + ArchiveCorruptPending());
                return new DisplayOperationResult(true, DisplayCode.Ok, "残留 pending 损坏，已归档（未改动显示配置）", evidence);
            }

            pending = read.Pending;
        }

        if (pending is null)
        {
            return new DisplayOperationResult(true, DisplayCode.Ok, "没有待恢复的模式 pending", evidence);
        }

        if (pending.Kind != PendingKind.Mode)
        {
            // 拓扑 pending：一律不动。两种回滚依据不能互换（文件保留，交给 ResolvePending）。
            evidence.Add("pending=topology（模式恢复路径不动拓扑 pending）");
            return new DisplayOperationResult(
                false,
                DisplayCode.PendingUnresolved,
                "残留 pending 属于拓扑变更，本路径不处理",
                evidence);
        }

        if (pending.UiSessionId != CurrentSessionId())
        {
            evidence.Add(
                "session=mismatch pending=" + pending.UiSessionId.ToString(CultureInfo.InvariantCulture)
                + " current=" + CurrentSessionId().ToString(CultureInfo.InvariantCulture));
            return new DisplayOperationResult(false, DisplayCode.WrongSession, "残留 pending 属于其它会话，本会话不动手", evidence);
        }

        if (pending.Phase == PendingPhase.Committed)
        {
            // 用户已经点过「保持」：只清文件，不把分辨率退回去。
            _files.TryDeletePending(out _);
            evidence.Add("phase=committed");
            return new DisplayOperationResult(true, DisplayCode.Ok, "残留模式 pending 已提交，已清理", evidence);
        }

        if (pending.ModeTarget is not { } modeTarget)
        {
            // 走到这里说明文件在写入之后被改坏过（写入侧与读取侧都做过非空校验）。
            // 不清文件：删掉它就等于替用户接受了"不知道原来是多少"这个结论。
            return new DisplayOperationResult(false, DisplayCode.PendingUnresolved, "模式 pending 缺少旧模式，无法恢复", evidence);
        }

        evidence.Add("modeTarget=" + modeTarget);

        var state = ReadState();
        DisplayTarget? target = null;
        foreach (var candidate in state.AllTargets)
        {
            if (string.Equals(candidate.GdiDeviceName, modeTarget.GdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                target = candidate;
                break;
            }
        }

        if (target is null)
        {
            // 那块屏已经不在了：没有"恢复分辨率"这件事。留着 pending 会把后续所有显示操作
            // 永久挡在 PendingUnresolved 上，而它已经没有任何可执行的回滚动作。
            _files.TryDeletePending(out var removeError);
            if (removeError is not null)
            {
                evidence.Add("delete=" + removeError);
            }

            evidence.Add("target=missing");
            return new DisplayOperationResult(
                false,
                DisplayCode.NoActiveDisplay,
                "待恢复的显示器已不在当前配置里，模式回滚无从执行（pending 已清理）",
                evidence);
        }

        var applied = SetMode(target, modeTarget.Width, modeTarget.Height);
        evidence.Add("restore=" + applied.Code);
        evidence.AddRange(applied.Evidence);

        if (!applied.Ok)
        {
            if (ShouldArchiveUnrestorablePending(pending, _time.GetUtcNow(), applied.Code))
            {
                // 与拓扑路径同一收敛：过期 + 回不动 = 回滚依据失效，归档留证，不永久挡路。
                evidence.Add("archive=" + ArchiveCorruptPending());
                return new DisplayOperationResult(
                    true,
                    DisplayCode.Ok,
                    "模式 pending 已过期且回滚未成功，已归档（未再改动显示配置）",
                    evidence);
            }

            // pending 保留：分辨率可能还停在 1080p，下一次重试（或看门狗下一拍）还有依据。
            return applied with { Evidence = evidence };
        }

        _files.TryDeletePending(out var deleteError);
        if (deleteError is not null)
        {
            evidence.Add("delete=" + deleteError);
        }

        return new DisplayOperationResult(
            true,
            DisplayCode.Ok,
            $"已恢复 {modeTarget.Width}×{modeTarget.Height}",
            evidence);
    }

    /// <inheritdoc />
    public DisplayOperationResult CommitPending()
    {
        lock (_gate)
        {
            var evidence = new List<string>();
            try
            {
                return CommitPendingCore(evidence);
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                // 提交失败的唯一安全方向是"留下 pending"：看门狗看到未提交的残留会按快照回滚，
                // 比"报个 Ok 但文件状态不明"安全。
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "提交拓扑变更时发生平台异常（pending 保留，超时由看门狗回滚）",
                    evidence);
            }
        }
    }

    private DisplayOperationResult CommitPendingCore(List<string> evidence)
    {
        using var lease = TryAcquireTopologyMutex(out var mutexError);
        if (lease is null)
        {
            return new DisplayOperationResult(
                false,
                DisplayCode.PendingUnresolved,
                "另一个显示变更正在进行（拓扑互斥体被占用），无法提交",
                new[] { mutexError });
        }

        var read = _files.ReadPending();
        evidence.Add(read.Diagnostic);

        if (read.State == PendingState.Corrupted)
        {
            evidence.Add("archive=" + ArchiveCorruptPending());
            return new DisplayOperationResult(true, DisplayCode.Ok, "残留 pending 损坏，已归档（无需提交）", evidence);
        }

        var pending = read.Pending;
        if (pending is null)
        {
            return new DisplayOperationResult(true, DisplayCode.Ok, "没有待提交的 pending", evidence);
        }

        // 先把阶段落成 committed，再删文件：两步之间崩溃时，看门狗看到的是"已提交"（不回滚），
        // 而不是"已应用"（20 s 后把用户刚点过"保持"的配置回滚掉）。
        var committed = pending with
        {
            Phase = PendingPhase.Committed,
            TimestampUtc = _time.GetUtcNow(),
        };

        if (!_files.TryWritePending(committed, out var writeError))
        {
            evidence.Add("write=" + writeError);
            return new DisplayOperationResult(false, DisplayCode.PlatformUnavailable, "提交 pending 失败", evidence);
        }

        _files.TryDeletePending(out var deleteError);
        if (deleteError is not null)
        {
            evidence.Add("delete=" + deleteError);
        }

        if (pending.Kind == PendingKind.Mode)
        {
            // 模式 pending 的"提交"只是承认这次分辨率变更：SetMode 已经带了 CDS_UPDATEREGISTRY，
            // 机器级显示库在改的时候就已经写过了，这里再写一次快照只会把"变更前"的凭证覆盖掉。
            evidence.Add("kind=mode");
            evidence.Add("persist=registry（SetMode 已带 CDS_UPDATEREGISTRY，无需写显示库）");
            return new DisplayOperationResult(true, DisplayCode.Ok, "已提交分辨率变更，保留新分辨率", evidence);
        }

        evidence.Add("persist=save-to-database（已在 S5 第二步完成，未改写 display-backup.json）");
        return new DisplayOperationResult(true, DisplayCode.Ok, "已提交拓扑变更", evidence);
    }

    /// <summary>
    /// 看门狗是否存活（三合取，SDS #80.2）。每次现探：缓存会让"刚死的看门狗"继续放行拓扑切换。
    /// </summary>
    public bool IsWatchdogAlive()
    {
        try
        {
            return _watchdog.Probe().Alive;
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            _ = exception;
            return false;
        }
    }

    // ── 拓扑执行（S5） ───────────────────────────────────────────────────────

    private DisplayOperationResult ApplyTopology(TopologyGroup group, uint? preferredTargetId)
    {
        lock (_gate)
        {
            var evidence = new List<string>();

            try
            {
                using var lease = TryAcquireTopologyMutex(out var mutexError);
                if (lease is null)
                {
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PendingUnresolved,
                        "另一个显示变更正在进行（拓扑互斥体被占用）",
                        new[] { mutexError });
                }

                if (!TryQueryAllPaths(out var paths, out var modes, out var queryRc))
                {
                    return new DisplayOperationResult(
                        false,
                        MapRc(queryRc),
                        "读不到当前显示配置，无法规划拓扑",
                        new[] { "rc=" + queryRc.ToString(CultureInfo.InvariantCulture) });
                }

                var monitors = EnumerateMonitors();
                var candidates = BuildCandidates(paths, modes, monitors);
                var plan = group == TopologyGroup.PhysicalExternal
                    ? TopologyPlanner.PlanOnlyExternal(candidates, preferredTargetId)
                    : TopologyPlanner.PlanOnlyInternal(candidates, preferredTargetId);

                evidence.AddRange(plan.Diagnostics);
                if (!plan.Ok)
                {
                    return new DisplayOperationResult(false, plan.Code, DescribePlanFailure(plan), evidence);
                }

                // S4a：快照必须落地，否则 S5 一旦"切黑"就没有回滚依据。
                var snapshot = CaptureSnapshot(paths, modes, candidates);
                if (!_files.TryWriteBackup(snapshot, out var backupError))
                {
                    evidence.Add("backup=" + backupError);
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "显示配置快照写入失败，已中止（没有回滚依据就不许动屏幕）",
                        evidence);
                }

                // S4：pending(aboutToApply)。看门狗只认这份文件，写不成就等于没有兜底。
                var now = _time.GetUtcNow();
                var pending = DisplayStateFiles.CreatePending(
                    snapshot,
                    PendingPhase.AboutToApply,
                    now,
                    now.AddSeconds(PendingDeadlineSeconds),
                    Environment.ProcessId,
                    CurrentSessionId());

                if (!_files.TryWritePending(pending, out var pendingError))
                {
                    evidence.Add("pending=" + pendingError);
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.PlatformUnavailable,
                        "pending-topology 写入失败，已中止（看门狗无法兜底）",
                        evidence);
                }

                // S5：主调用（两个 idx 都 INVALID + 0 条 mode，395 实测该组合返回 0）。
                var newPaths = BuildSubmitPaths(paths, plan);
                var applyRc = NativeDisplayMethods.SetDisplayConfig(
                    (uint)newPaths.Length,
                    newPaths,
                    0,
                    null,
                    TopologyPlanner.PrimaryApplyFlags);

                evidence.Add("rc=" + applyRc.ToString(CultureInfo.InvariantCulture));
                evidence.Add("paths=" + newPaths.Length.ToString(CultureInfo.InvariantCulture) + " modes=0");

                if (applyRc == 0)
                {
                    var persistRc = NativeDisplayMethods.SetDisplayConfig(
                        (uint)newPaths.Length,
                        newPaths,
                        0,
                        null,
                        TopologyPlanner.PrimaryPersistFlags);

                    evidence.Add("persist=save-to-database rc=" + persistRc.ToString(CultureInfo.InvariantCulture));

                    var applied = pending with
                    {
                        Phase = PendingPhase.Applied,
                        TimestampUtc = _time.GetUtcNow(),
                    };

                    // 阶段更新失败不中止：已经下发成功了，此时中止只会留下一份"看起来没应用"的 pending。
                    if (!_files.TryWritePending(applied, out var phaseError))
                    {
                        evidence.Add("pending-phase=" + phaseError);
                    }
                }
                else
                {
                    // 降级（#79.6）：TOPOLOGY_* 不承诺关掉内置屏，所以后面**必须**读回。
                    var fallbackFlags = group == TopologyGroup.PhysicalExternal
                        ? TopologyPlanner.ExternalFallbackFlags
                        : TopologyPlanner.InternalFallbackFlags;

                    var fallbackRc = NativeDisplayMethods.SetDisplayConfig(0, null, 0, null, fallbackFlags);
                    evidence.Add("fallback=topology rc=" + fallbackRc.ToString(CultureInfo.InvariantCulture));
                }

                // S6：读回（唯一成功判据）。
                var state = ReadState();
                evidence.Add("readback=" + DescribeActive(state.ActiveTargets));

                if (!ReadbackMatches(state, group, plan.SelectedTargetId, out var detail))
                {
                    evidence.Add("mismatch=" + detail);
                    return new DisplayOperationResult(
                        false,
                        DisplayCode.ReadbackMismatch,
                        "拓扑读回与预期不符（pending 保留，超过截止时刻由看门狗兜底）",
                        evidence);
                }

                return new DisplayOperationResult(
                    true,
                    DisplayCode.Ok,
                    group == TopologyGroup.PhysicalExternal ? "已切换为仅外接" : "已切换为仅内置",
                    evidence);
            }
            catch (Exception exception) when (IsExpectedFailure(exception))
            {
                // 与 SetMode 同一收敛口径（#81.2）：平台异常折成 Code + 证据，不穿透到 UI 按钮回调。
                // pending 是否留下由异常发生的时刻决定（写进去了就留着），所以文案只说"未确认"。
                evidence.Add("exception=" + exception.GetType().Name);
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "切换拓扑时发生平台异常（结果未确认，pending/快照可能已落盘）",
                    evidence);
            }
        }
    }

    /// <summary>
    /// 构造 <c>newPaths</c>（#79.3 / #79.5）：只留被规划的 path、双 idx 置 INVALID、flags 只留 ACTIVE。
    /// </summary>
    /// <remarks><c>internal</c> 供单测直接钉死"双 idx 都 INVALID"这条实测结论（87 的根因就在这一个字段上）。</remarks>
    internal static NativeDisplayMethods.DisplayConfigPathInfo[] BuildSubmitPaths(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        TopologyPlan plan)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(plan);

        var result = new NativeDisplayMethods.DisplayConfigPathInfo[plan.PathIndices.Count];
        for (var i = 0; i < plan.PathIndices.Count; i++)
        {
            var path = paths[plan.PathIndices[i]];
            var assignment = plan.Sources[i];

            path.sourceInfo.id = assignment.SourceId;

            // 双 idx INVALID + 0 条 mode（#79.5 配方 a）：395 实测这是唯一"关屏/开屏"都返回 0 的组合。
            // 只置 target 一个 INVALID 会返回 87——因为 source 侧还指着一份不存在的 mode。
            path = WithInvalidModeIndices(path);

            // 其余 flag 位（例如 path 的"已强制"标记）会让系统认为我们在覆盖一个它不接受的状态。
            path.flags &= DisplayConfigNative.PathActive;
            result[i] = path;
        }

        return result;
    }

    /// <summary>
    /// 把 source/target 两侧的 <c>modeInfoIdx</c> <b>同时</b>置 <c>0xFFFFFFFF</c>（#79.5 配方 a）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须成对置</b>：只置 target 一侧时，source 侧仍指向一份<b>不在数组里</b>的 mode（因为
    /// mode 数传 0），<c>SetDisplayConfig</c> 直接返回 87。这个失败在 P1 审核前被写成了
    /// "最后一档降级只传拓扑"——注释这么写、代码却没改 idx，于是那一档恒失败、成了死代码。
    /// 两处（<see cref="BuildSubmitPaths"/> 与 <see cref="BuildTopologyOnlyPaths"/>）共用本函数，
    /// 保证"配方 a"在代码里只有一份实现。
    /// </remarks>
    private static NativeDisplayMethods.DisplayConfigPathInfo WithInvalidModeIndices(
        NativeDisplayMethods.DisplayConfigPathInfo path)
    {
        path.sourceInfo.modeInfoIdx = DisplayConfigNative.ModeIdxInvalid;
        path.targetInfo.modeInfoIdx = DisplayConfigNative.ModeIdxInvalid;
        return path;
    }

    /// <summary>
    /// 由已还原的 path 数组构造"只还原拓扑"的提交数组（第三档降级，M6x 审核 P1-1）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="BuildSubmitPaths"/> 的区别只在于 sourceId/flag 沿用快照原值：
    /// 这一档要保留用户原来的接线关系，只是不指定 mode。
    /// </remarks>
    internal static NativeDisplayMethods.DisplayConfigPathInfo[] BuildTopologyOnlyPaths(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var result = new NativeDisplayMethods.DisplayConfigPathInfo[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = WithInvalidModeIndices(paths[i]);
            path.flags &= DisplayConfigNative.PathActive;
            result[i] = path;
        }

        return result;
    }

    /// <summary>
    /// 第三档降级（只还原拓扑）的完整请求：path 数组 + <b>恒为 0</b> 的 mode 数。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么把"mode 数 0"和"idx INVALID"绑在一个返回值里</b>（M6x 审核 P1-1）：这两个是同一个配方
    /// （#79.5 配方 a）的两半，分开传参就有机会只做一半——历史实现正是"传了 0 条 mode、idx 没改"，
    /// 于是这一档恒返回 87，成了永远走不到的死代码。绑在一起之后，"只做一半"在类型上就写不出来。
    /// </para>
    /// <para>
    /// 输入是快照（<see cref="PathSnapshot"/>）而不是已经转好的原生 path：这样单测可以直接喂快照，
    /// 断言的就是生产实际会提交的那份内容。
    /// </para>
    /// </remarks>
    internal static (NativeDisplayMethods.DisplayConfigPathInfo[] Paths, uint ModeCount) BuildTopologyOnlyRequest(
        IReadOnlyList<PathSnapshot> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var native = new NativeDisplayMethods.DisplayConfigPathInfo[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            native[i] = ToNativePath(paths[i]);
        }

        return (BuildTopologyOnlyPaths(native), 0);
    }

    /// <inheritdoc />
    private static bool ReadbackMatches(DisplayState state, TopologyGroup group, uint selectedTargetId, out string detail)
    {
        var internalCount = 0;
        var externalCount = 0;
        var hit = false;

        foreach (var target in state.ActiveTargets)
        {
            if (target.IsInternal)
            {
                internalCount++;
            }
            else
            {
                externalCount++;
            }

            if (target.TargetId == selectedTargetId)
            {
                hit = true;
            }
        }

        detail = "expected=" + (group == TopologyGroup.PhysicalExternal ? "only-external" : "only-internal")
            + " internal=" + internalCount.ToString(CultureInfo.InvariantCulture)
            + " external=" + externalCount.ToString(CultureInfo.InvariantCulture)
            + " selectedTarget=" + selectedTargetId.ToString(CultureInfo.InvariantCulture)
            + " hit=" + (hit ? "true" : "false");

        return group == TopologyGroup.PhysicalExternal
            ? internalCount == 0 && externalCount >= 1 && hit
            : internalCount == 1 && externalCount == 0;
    }

    private static string DescribePlanFailure(TopologyPlan plan) =>
        plan.Code switch
        {
            DisplayCode.NoExternalDisplay => "没有物理外接显示器（虚拟/远程屏不算）",
            DisplayCode.NoBuiltIn => "没有可用的内置显示器",
            DisplayCode.NoPathForTarget => "选中的 target 取不到 sourceInfo（不猜）",
            _ => "拓扑规划被拒绝：" + plan.Code,
        };

    // ── 还原（#80.11） ───────────────────────────────────────────────────────

    /// <summary>
    /// 按快照还原，并把一切平台异常收敛成 <see cref="DisplayCode.PlatformUnavailable"/>。
    /// </summary>
    /// <remarks>
    /// 还原是"用户已经切坏屏之后的救命路径"，它抛异常等于逃生口不可用。因此这里与 <see cref="SetMode"/>
    /// 同一口径：异常折成 Code + 证据，绝不穿透到 UI 回调（#81.2）。
    /// </remarks>
    private DisplayOperationResult RestoreSnapshot(DisplayConfigBackup backup)
    {
        var evidence = new List<string>
        {
            "paths=" + backup.Paths.Count.ToString(CultureInfo.InvariantCulture),
            "modes=" + backup.Modes.Count.ToString(CultureInfo.InvariantCulture),
        };

        try
        {
            return RestoreSnapshotCore(backup, evidence);
        }
        catch (Exception exception) when (IsExpectedFailure(exception))
        {
            evidence.Add("exception=" + exception.GetType().Name);
            return new DisplayOperationResult(false, DisplayCode.PlatformUnavailable, "还原显示配置时发生平台异常", evidence);
        }
    }

    private DisplayOperationResult RestoreSnapshotCore(DisplayConfigBackup backup, List<string> evidence)
    {
        if (!TryQueryAllPaths(out var current, out _, out var queryRc))
        {
            evidence.Add("rc=" + queryRc.ToString(CultureInfo.InvariantCulture));
            return new DisplayOperationResult(false, MapRc(queryRc), "读不到当前显示配置，无法校验快照", evidence);
        }

        foreach (var path in backup.Paths)
        {
            if (!TryFindAvailableTarget(current, path, out var available))
            {
                evidence.Add("missing=" + path.TargetId.ToString(CultureInfo.InvariantCulture));
                return new DisplayOperationResult(
                    false,
                    DisplayCode.NoPathForTarget,
                    "快照里的 target 已不存在（显示器被拔掉/换了口）",
                    evidence);
            }

            if (!available)
            {
                evidence.Add("unavailable=" + path.TargetId.ToString(CultureInfo.InvariantCulture));
                return new DisplayOperationResult(
                    false,
                    DisplayCode.NoPathForTarget,
                    "快照里的 target 当前不可用（不猜、不替换）",
                    evidence);
            }
        }

        var paths = new NativeDisplayMethods.DisplayConfigPathInfo[backup.Paths.Count];
        for (var i = 0; i < backup.Paths.Count; i++)
        {
            paths[i] = ToNativePath(backup.Paths[i]);
        }

        var modes = new NativeDisplayMethods.DisplayConfigModeInfo[backup.Modes.Count];
        for (var i = 0; i < backup.Modes.Count; i++)
        {
            modes[i] = ToNativeMode(backup.Modes[i]);
        }

        var rc = NativeDisplayMethods.SetDisplayConfig(
            (uint)paths.Length,
            paths,
            (uint)modes.Length,
            modes,
            TopologyPlanner.RestoreExactFlags);

        evidence.Add("rc=" + rc.ToString(CultureInfo.InvariantCulture));

        // 第三档降级是否真的下发成功：只有它成功，读回里的位置差异才是"系统按首选模式排的"，
        // 而不是"我们什么都没写进去"。这一位决定位置不符算 PartialRestore 还是 ReadbackMismatch。
        var usedTopologyOnly = false;

        if (rc != 0)
        {
            // 降级（#80.11）：允许系统在我们的配置上做调整，并逐条把原生行为记进证据。
            var degradedRc = NativeDisplayMethods.SetDisplayConfig(
                (uint)paths.Length,
                paths,
                (uint)modes.Length,
                modes,
                TopologyPlanner.RestoreDegradedFlags);

            evidence.Add("restore=degraded rc=" + degradedRc.ToString(CultureInfo.InvariantCulture));

            if (degradedRc != 0)
            {
                // 最后一档：只还原拓扑。**必须**同时把两个 modeInfoIdx 置 INVALID 且 mode 数传 0
                // （#79.5 配方 a）——只传 0 条 mode、idx 却还指着 mode 数组时，source 侧指向一份
                // 不存在的 mode，实测返回 87，这一档就变成永远失败的死代码（M6x 审核 P1-1）。
                // 分辨率由系统按首选模式决定，读回会如实报出差异——好过把屏幕留在"半套配置"上。
                var topologyOnly = BuildTopologyOnlyRequest(backup.Paths);
                var topologyOnlyRc = NativeDisplayMethods.SetDisplayConfig(
                    (uint)topologyOnly.Paths.Length,
                    topologyOnly.Paths,
                    topologyOnly.ModeCount,
                    null,
                    TopologyPlanner.RestoreDegradedFlags);

                usedTopologyOnly = topologyOnlyRc == 0;
                evidence.Add("restore=topology-only rc=" + topologyOnlyRc.ToString(CultureInfo.InvariantCulture));
            }
        }

        // 读回：逐 path 比对（M6x 审核 P1-2）。只比 targetId 集合时，"targetId 一样但 rotation 被
        // 系统改回默认"这种半还原会被判成功——用户看到的是屏幕方向/缩放变了，UI 说已经恢复。
        if (!TryQueryAllPaths(out var restoredPaths, out var restoredModes, out var readbackRc))
        {
            evidence.Add("readback=query-failed rc=" + readbackRc.ToString(CultureInfo.InvariantCulture));
            return new DisplayOperationResult(false, DisplayCode.ReadbackMismatch, "还原后读不到显示配置", evidence);
        }

        var actual = ProjectReadback(restoredPaths, restoredModes);
        evidence.Add("readback=" + DescribeActive(ReadState().ActiveTargets));

        var matched = RestoreReadbackMatches(backup, actual, out var detail, out var kind);
        if (!matched)
        {
            evidence.Add("mismatch=" + detail);
        }

        var outcome = ClassifyRestoreOutcome(usedTopologyOnly, kind);
        evidence.AddRange(outcome.Evidence);

        return new DisplayOperationResult(outcome.Code == DisplayCode.Ok, outcome.Code, outcome.Message, evidence);
    }

    /// <summary>
    /// 还原读回的差异类别（SDS §5.4）。
    /// </summary>
    /// <remarks>
    /// <b>只有 <see cref="PositionOnly"/> 能升格成 <see cref="DisplayCode.PartialRestore"/></b>：
    /// 拓扑/旋转/缩放/分辨率任一不符都还是"读回不符"，因为那些差异说明屏幕本身没回到用户要的状态；
    /// 而位置不符在"只还原拓扑"这一档里是<b>必然</b>的（系统按首选模式建模式），
    /// 屏幕已经能用，只是相对位置不对——两件事对用户的处置完全不同。
    /// </remarks>
    internal enum RestoreMismatchKind
    {
        /// <summary>读回与快照一致。</summary>
        None = 0,

        /// <summary>只有桌面坐标不符（拓扑与模式都对）。</summary>
        PositionOnly = 1,

        /// <summary>其他任何差异（target/source/rotation/scaling/scanLineOrdering/分辨率/集合）。</summary>
        Other = 2,
    }

    /// <summary>
    /// 还原读回时逐 path 比对的投影（纯数据，<b>不含 Win32 类型</b>，可单测）。
    /// </summary>
    /// <param name="AdapterHighPart">适配器标识高位（按位投影）。</param>
    /// <param name="AdapterLowPart">适配器标识低位。</param>
    /// <param name="TargetId">target 编号（活动集合的关联键）。</param>
    /// <param name="SourceId">source 编号。</param>
    /// <param name="Rotation">旋转原值。</param>
    /// <param name="Scaling">缩放方式原值。</param>
    /// <param name="ScanLineOrdering">扫描线顺序原值。</param>
    /// <param name="Active">是否活动 path。</param>
    /// <param name="Width">该 path 的 target 模式可见宽（0 = 读不到）。</param>
    /// <param name="Height">该 path 的 target 模式可见高（0 = 读不到）。</param>
    /// <param name="PositionX">该 path 的 source 模式桌面坐标 X（<c>PositionKnown==false</c> 时无意义）。</param>
    /// <param name="PositionY">该 path 的 source 模式桌面坐标 Y（同上）。</param>
    /// <param name="PositionKnown">
    /// 是否真的读到了 source 模式（<c>path.sourceInfo.modeInfoIdx</c> 有效且 <c>infoType==1</c>）。
    /// </param>
    /// <remarks>
    /// <b>为什么要 <paramref name="PositionKnown"/> 而不是拿 0 当"读不到"</b>（SDS §5.4）：
    /// 第三档降级（只还原拓扑、mode 数 0）的读回里<b>没有</b>任何 source 模式，位置恒读不到；
    /// 而"内置屏本来就在 (0,0)"的机器上，0 与"读不到"是同一个值。少了这一位，
    /// 第三档降级在这类机器上会被判成"完全还原"，<c>PartialRestore</c> 永远不亮——
    /// 正是 §5.4 要修的 BL-2 形态。
    /// </remarks>
    internal readonly record struct RestorePathReadback(
        uint AdapterHighPart,
        uint AdapterLowPart,
        uint TargetId,
        uint SourceId,
        uint Rotation,
        uint Scaling,
        uint ScanLineOrdering,
        bool Active,
        int Width,
        int Height,
        int PositionX,
        int PositionY,
        bool PositionKnown);

    /// <summary>把 <c>QueryDisplayConfig</c> 的结果投影成可比的形态（解析 target 模式的可见尺寸与 source 模式的位置）。</summary>
    /// <remarks>
    /// <b>位置取的是 <c>path.sourceInfo.modeInfoIdx</c> 指向的 source 模式</b>（SDS §5.4）：
    /// 桌面坐标只存在于 source 模式里（<c>modeInfo.sourceMode.position</c>），target 模式没有它。
    /// <b>不从快照取</b>——快照里那份是"期望值"，读回要的是"现状"，拿期望值比对等于自证自话。
    /// </remarks>
    internal static RestorePathReadback[] ProjectReadback(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(modes);

        var result = new RestorePathReadback[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            var width = 0;
            var height = 0;
            var positionX = 0;
            var positionY = 0;
            var positionKnown = false;

            if (path.targetInfo.modeInfoIdx < modes.Length
                && modes[path.targetInfo.modeInfoIdx].infoType == 2)
            {
                var signal = modes[path.targetInfo.modeInfoIdx].modeInfo.targetMode.targetVideoSignalInfo;
                width = (int)signal.activeSize.cx;
                height = (int)signal.activeSize.cy;
            }

            // infoType==1 是 source 模式记录（0 = path，1 = source，2 = target）。
            if (path.sourceInfo.modeInfoIdx < modes.Length
                && modes[path.sourceInfo.modeInfoIdx].infoType == 1)
            {
                var source = modes[path.sourceInfo.modeInfoIdx].modeInfo.sourceMode;
                positionX = source.positionX;
                positionY = source.positionY;
                positionKnown = true;
            }

            result[i] = new RestorePathReadback(
                unchecked((uint)path.targetInfo.adapterId.HighPart),
                path.targetInfo.adapterId.LowPart,
                path.targetInfo.id,
                path.sourceInfo.id,
                path.targetInfo.rotation,
                path.targetInfo.scaling,
                path.targetInfo.scanLineOrdering,
                (path.flags & DisplayConfigNative.PathActive) != 0,
                width,
                height,
                positionX,
                positionY,
                positionKnown);
        }

        return result;
    }

    /// <summary>
    /// 还原后的读回是否与快照逐 path 相同（#80.11 / MX-C7）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不能只比活动 targetId 集合</b>（M6x 审核 P1-2）：<c>SetDisplayConfig</c> 可以接受
    /// 一份"target 对了、rotation/scaling 被系统改回默认"的配置并返回 0。只比 id 时这种半还原
    /// 会被判成功——用户看到屏幕转了 90°、缩放变成居中，UI 却写"已恢复"。四项（rotation /
    /// scaling / scanLineOrdering / refreshRate 的有理数）在 <c>PATH_TARGET_INFO</c> 里，
    /// <b>不在</b> modeInfo 里，只比 mode 也拿不到。
    /// </para>
    /// <para>
    /// <b>只比快照里活动的 path</b>：系统对 inactive path 的 rotation/scaling 有自由（它们不进
    /// 桌面），拿它们判定会把成功还原判成失败。
    /// </para>
    /// <para>
    /// <b>分辨率按 path 比</b>：快照侧的期望值取自 <see cref="PathSnapshot.RefreshRate"/> 的宽高
    /// （采集时就是该 path 的 <c>activeSize</c>）；读到 0 表示拿不到，跳过该项而不是判失败——
    /// 但一旦期望已知而实际为 0，就是"读不回"，必须报出。
    /// </para>
    /// <para>
    /// <b>位置也在这里比</b>（SDS §5.4 / U-70）：桌面坐标在 source 模式里，读回侧只有
    /// <c>sourceInfo.modeInfoIdx</c> 有效时才有值。期望侧拿不到就跳过（旧快照），
    /// 实际侧拿不到却期望已知就是差异——第三档降级正是这个形态，由
    /// <see cref="ClassifyRestoreOutcome"/> 判成部分回滚而不是失败。
    /// </para>
    /// </remarks>
    internal static bool RestoreReadbackMatches(
        DisplayConfigBackup backup,
        IReadOnlyList<RestorePathReadback> actual,
        out string detail,
        out RestoreMismatchKind kind)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(actual);

        var expectedActive = new HashSet<uint>();
        var expectedPaths = new List<PathSnapshot>();
        foreach (var path in backup.Paths)
        {
            if (path.Active)
            {
                expectedActive.Add(path.TargetId);
                expectedPaths.Add(path);
            }
        }

        var actualActive = new HashSet<uint>();
        foreach (var path in actual)
        {
            if (path.Active)
            {
                actualActive.Add(path.TargetId);
            }
        }

        var missing = new List<uint>();
        foreach (var id in expectedActive)
        {
            if (!actualActive.Contains(id))
            {
                missing.Add(id);
            }
        }

        var extra = new List<uint>();
        foreach (var id in actualActive)
        {
            if (!expectedActive.Contains(id))
            {
                extra.Add(id);
            }
        }

        var diffs = new List<string>();

        // 位置差异单独收集（SDS §5.4）：它们是唯一能被"拓扑回去了、位置没回去"解释的差异，
        // 混进 diffs 里就没法区分 PartialRestore 与真正的读回不符。
        var positionDiffs = new List<string>();

        foreach (var expected in expectedPaths)
        {
            if (!TryFindReadback(actual, expected, out var found))
            {
                // 集合层面已经记过 missing 的就不重复记，避免证据里同一条出现两次。
                if (actualActive.Contains(expected.TargetId))
                {
                    diffs.Add("path-missing adapter+target=" + DescribePathKey(expected));
                }

                continue;
            }

            if (expected.SourceId != found.SourceId)
            {
                diffs.Add(DiffLine("sourceId", expected.TargetId, expected.SourceId, found.SourceId));
            }

            if (expected.Rotation != found.Rotation)
            {
                diffs.Add(DiffLine("rotation", expected.TargetId, expected.Rotation, found.Rotation));
            }

            if (expected.Scaling != found.Scaling)
            {
                diffs.Add(DiffLine("scaling", expected.TargetId, expected.Scaling, found.Scaling));
            }

            if (expected.ScanLineOrdering != found.ScanLineOrdering)
            {
                diffs.Add(DiffLine("scanLineOrdering", expected.TargetId, expected.ScanLineOrdering, found.ScanLineOrdering));
            }

            if (expected.RefreshRate.Width > 0 && expected.RefreshRate.Height > 0
                && (expected.RefreshRate.Width != found.Width || expected.RefreshRate.Height != found.Height))
            {
                diffs.Add(
                    "resolution target=" + expected.TargetId.ToString(CultureInfo.InvariantCulture)
                    + " expected=" + expected.RefreshRate.Width.ToString(CultureInfo.InvariantCulture)
                    + "x" + expected.RefreshRate.Height.ToString(CultureInfo.InvariantCulture)
                    + " actual=" + found.Width.ToString(CultureInfo.InvariantCulture)
                    + "x" + found.Height.ToString(CultureInfo.InvariantCulture));
            }

            // 位置比对（U-70 / BL-2）：期望值来自快照里该 path 的 source 模式，实际值来自读回。
            // 期望侧拿不到（旧快照 / idx 无效 / 不是 source 模式）就跳过，不猜；实际侧拿不到却是"读不回"，
            // 必须报出来——第三档降级的读回正是这个形态。
            if (TryExpectedPosition(backup, expected, out var expectedX, out var expectedY))
            {
                if (!found.PositionKnown)
                {
                    positionDiffs.Add(
                        "position target=" + expected.TargetId.ToString(CultureInfo.InvariantCulture)
                        + " expected=" + expectedX.ToString(CultureInfo.InvariantCulture)
                        + "," + expectedY.ToString(CultureInfo.InvariantCulture)
                        + " actual=unknown");
                }
                else if (found.PositionX != expectedX || found.PositionY != expectedY)
                {
                    positionDiffs.Add(
                        "position target=" + expected.TargetId.ToString(CultureInfo.InvariantCulture)
                        + " expected=" + expectedX.ToString(CultureInfo.InvariantCulture)
                        + "," + expectedY.ToString(CultureInfo.InvariantCulture)
                        + " actual=" + found.PositionX.ToString(CultureInfo.InvariantCulture)
                        + "," + found.PositionY.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        var otherProblem = missing.Count > 0 || extra.Count > 0 || diffs.Count > 0;

        // 三档而不是两档：Other 优先——同时有位置与其他差异时，那已经不是"部分回滚"能解释的了。
        kind = otherProblem
            ? RestoreMismatchKind.Other
            : positionDiffs.Count > 0
                ? RestoreMismatchKind.PositionOnly
                : RestoreMismatchKind.None;

        var allDiffs = new List<string>(diffs);
        allDiffs.AddRange(positionDiffs);

        detail = "expected=" + JoinIds(expectedActive)
            + " actual=" + JoinIds(actualActive)
            + " missing=" + JoinIds(missing)
            + " extra=" + JoinIds(extra)
            + " diff=" + DescribeDiffs(allDiffs);

        return kind == RestoreMismatchKind.None;
    }

    /// <summary>
    /// 快照里该 path 的期望桌面坐标（source 模式）。
    /// </summary>
    /// <returns>拿不到（idx 无效 / 不是 source 模式）返回 <c>false</c>，调用方跳过位置比对。</returns>
    private static bool TryExpectedPosition(
        DisplayConfigBackup backup,
        PathSnapshot path,
        out int x,
        out int y)
    {
        x = 0;
        y = 0;

        if (path.SourceModeInfoIdx >= backup.Modes.Count)
        {
            return false;
        }

        var mode = backup.Modes[(int)path.SourceModeInfoIdx];
        if (mode.InfoType != 1)
        {
            return false;
        }

        x = mode.PositionX;
        y = mode.PositionY;
        return true;
    }

    /// <summary>
    /// 还原结果的分类（SDS §5.4）：只有"第三档降级 ∧ 位置是唯一差异"才算部分回滚。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须区分 <see cref="RestoreMismatchKind.PositionOnly"/></b>：给读回加上位置比对之后，
    /// 第三档（mode 数 0）的读回<b>必然</b>位置不符；不区分的话它会先命中"读回不符"分支，
    /// <c>PartialRestore</c> 永远走不到（SDS §5.4 的原话）。
    /// </para>
    /// <para>
    /// <b>为什么抽成纯函数</b>：这一段是"哪种差异算部分回滚"的全部规则，而它跑在真机路径上
    /// （<c>SetDisplayConfig</c>），395 无法构造第三档的读回。抽出来之后决策表可以在无硬件处逐个钉死。
    /// </para>
    /// </remarks>
    /// <param name="usedTopologyOnly">第三档降级（只还原拓扑）是否真的下发成功。</param>
    /// <param name="kind">读回差异的类别。</param>
    internal static (DisplayCode Code, string Message, string[] Evidence) ClassifyRestoreOutcome(
        bool usedTopologyOnly,
        RestoreMismatchKind kind) => kind switch
        {
            RestoreMismatchKind.None => (DisplayCode.Ok, "已按快照还原显示配置", Array.Empty<string>()),

            // 只还原拓扑时系统按首选模式建模式，位置由它自己排：屏幕能看，但主屏位置不是用户的。
            RestoreMismatchKind.PositionOnly when usedTopologyOnly => (
                DisplayCode.PartialRestore,
                "已恢复显示模式，但主屏位置未恢复",
                new[] { "position-not-restored", "rollback-state=partial" }),

            _ => (DisplayCode.ReadbackMismatch, "还原后读回与快照不符", Array.Empty<string>()),
        };

    /// <summary>按 <b>LUID + targetId</b> 找读回里对应的那条 path（活动优先）。</summary>
    private static bool TryFindReadback(
        IReadOnlyList<RestorePathReadback> actual,
        PathSnapshot expected,
        out RestorePathReadback found)
    {
        found = default;
        var hit = false;

        foreach (var path in actual)
        {
            if (path.TargetId != expected.TargetId
                || path.AdapterHighPart != expected.AdapterId.HighPart
                || path.AdapterLowPart != expected.AdapterId.LowPart)
            {
                continue;
            }

            if (!hit || (path.Active && !found.Active))
            {
                found = path;
                hit = true;
            }
        }

        return hit;
    }

    private static string DiffLine(string field, uint targetId, uint expected, uint actual) =>
        field + " target=" + targetId.ToString(CultureInfo.InvariantCulture)
        + " expected=" + expected.ToString(CultureInfo.InvariantCulture)
        + " actual=" + actual.ToString(CultureInfo.InvariantCulture);

    private static string DescribePathKey(PathSnapshot path) =>
        path.AdapterId.LowPart.ToString(CultureInfo.InvariantCulture)
        + ":" + path.TargetId.ToString(CultureInfo.InvariantCulture);

    private static string DescribeDiffs(IReadOnlyList<string> diffs) =>
        diffs.Count == 0 ? "none" : string.Join(";", diffs);

    // ── 快照构造 ─────────────────────────────────────────────────────────────

    private bool TryCaptureSnapshot(out DisplayConfigBackup? snapshot, out string error)
    {
        if (!TryQueryAllPaths(out var paths, out var modes, out var rc))
        {
            snapshot = null;
            error = "rc=" + rc.ToString(CultureInfo.InvariantCulture);
            return false;
        }

        snapshot = CaptureSnapshot(paths, modes, BuildCandidates(paths, modes, EnumerateMonitors()));
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// 从<b>同一次</b> <c>QueryDisplayConfig</c> 的结果构造快照（paths/modes 原序、不裁剪，#4.7 第 5 条）。
    /// </summary>
    /// <remarks>
    /// <b>为什么必须同一次</b>：分两次查会得到"paths 来自拓扑 A、modes 来自拓扑 B"的混合体，
    /// 而 <c>modeInfoIdx</c> 是数组下标——混一次就等于所有 path 指向另一套 mode，
    /// 回灌时静默换掉分辨率（不报错，只是显示变了）。
    /// </remarks>
    private DisplayConfigBackup CaptureSnapshot(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes,
        IReadOnlyList<DisplayPathCandidate> candidates)
    {
        var pathSnapshots = new PathSnapshot[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            var adapter = ResolveAdapterId(path.targetInfo.adapterId);
            DisplayMode refreshRate;
            uint refreshNum = 0;
            uint refreshDen = 0;

            if (path.targetInfo.modeInfoIdx < modes.Length
                && modes[path.targetInfo.modeInfoIdx].infoType == 2)
            {
                var signal = modes[path.targetInfo.modeInfoIdx].modeInfo.targetMode.targetVideoSignalInfo;
                refreshRate = new DisplayMode(
                    (int)signal.activeSize.cx,
                    (int)signal.activeSize.cy,
                    ToRefreshHz(signal.vSyncFreq),
                    0);

                // 原始有理数一并存（M6x 审核 P1-2）：取整后的 60 回灌不了 59.94 Hz 的屏。
                refreshNum = signal.vSyncFreq.Numerator;
                refreshDen = signal.vSyncFreq.Denominator;
            }
            else
            {
                refreshRate = default;
            }

            pathSnapshots[i] = new PathSnapshot(
                adapter,
                path.targetInfo.id,
                path.sourceInfo.id,
                path.targetInfo.modeInfoIdx,
                path.sourceInfo.modeInfoIdx,
                path.targetInfo.rotation,
                path.targetInfo.scaling,
                path.targetInfo.scanLineOrdering,
                refreshRate,
                (path.flags & DisplayConfigNative.PathActive) != 0,
                path.flags)
            {
                RefreshNum = refreshNum,
                RefreshDen = refreshDen,
            };
        }

        var modeSnapshots = new ModeSnapshot[modes.Length];
        for (var i = 0; i < modes.Length; i++)
        {
            modeSnapshots[i] = ToModeSnapshot(modes[i]);
        }

        return new DisplayConfigBackup(pathSnapshots, modeSnapshots, ComputeTopology(candidates), _time.GetUtcNow());
    }

    private ModeSnapshot ToModeSnapshot(in NativeDisplayMethods.DisplayConfigModeInfo mode)
    {
        var adapter = ResolveAdapterId(mode.adapterId);

        if (mode.infoType == 2)
        {
            var signal = mode.modeInfo.targetMode.targetVideoSignalInfo;

            // 计时参数逐字段原样存（M6x 审核 P1-2）：pixelRate / hSync / totalSize / videoStandard /
            // scanLineOrdering 都不能由"宽 × 高 × 刷新"反推，反推出来的是另一条不存在的模式。
            return new ModeSnapshot(
                mode.infoType,
                mode.id,
                adapter,
                signal.activeSize.cx,
                signal.activeSize.cy,
                0,
                0,
                0,
                signal.totalSize.cx,
                signal.totalSize.cy,
                signal.vSyncFreq.Numerator,
                signal.vSyncFreq.Denominator)
            {
                PixelRate = signal.pixelRate,
                HSyncNum = signal.hSyncFreq.Numerator,
                HSyncDen = signal.hSyncFreq.Denominator,
                VideoStandard = signal.videoStandard,
                ScanLineOrdering = signal.scanLineOrdering,
                TotalWidth = signal.totalSize.cx,
                TotalHeight = signal.totalSize.cy,
            };
        }

        var source = mode.modeInfo.sourceMode;
        return new ModeSnapshot(
            mode.infoType,
            mode.id,
            adapter,
            source.width,
            source.height,
            source.pixelFormat,
            source.positionX,
            source.positionY,
            0,
            0,
            0,
            0);
    }

    /// <summary>
    /// 快照里的 target 是否仍在当前 path 集合里（#80.11 的第一道校验），以及它是否可用。
    /// </summary>
    /// <returns>target 是否仍然存在（存在但 <c>targetAvailable==0</c> 时 <paramref name="available"/> 为 false）。</returns>
    /// <remarks>
    /// 按 <b>LUID + targetId</b> 匹配，不按 GDI 名：显示器被拔下再插回同一个口时 GDI 名可能换人
    /// （<c>\.\DISPLAY2</c> 变成 <c>\.\DISPLAY1</c>），而 LUID+targetId 指向的是同一个物理输出。
    /// </remarks>
    private static bool TryFindAvailableTarget(
        NativeDisplayMethods.DisplayConfigPathInfo[] current,
        PathSnapshot path,
        out bool available)
    {
        available = false;
        var found = false;

        foreach (var item in current)
        {
            if (item.targetInfo.id != path.TargetId)
            {
                continue;
            }

            if (unchecked((uint)item.targetInfo.adapterId.HighPart) != path.AdapterId.HighPart
                || item.targetInfo.adapterId.LowPart != path.AdapterId.LowPart)
            {
                continue;
            }

            found = true;
            if (item.targetInfo.targetAvailable == 1)
            {
                available = true;
                break;
            }
        }

        return found;
    }

    private static NativeDisplayMethods.DisplayConfigPathInfo ToNativePath(PathSnapshot path) =>
        new()
        {
            sourceInfo = new NativeDisplayMethods.DisplayConfigPathSourceInfo
            {
                adapterId = ToLuid(path.AdapterId),
                id = path.SourceId,
                modeInfoIdx = path.SourceModeInfoIdx,
                statusFlags = 0,
            },
            targetInfo = new NativeDisplayMethods.DisplayConfigPathTargetInfo
            {
                adapterId = ToLuid(path.AdapterId),
                id = path.TargetId,
                modeInfoIdx = path.TargetModeInfoIdx,
                outputTechnology = 0,
                rotation = path.Rotation,
                scaling = path.Scaling,

                // 刷新率用快照里的**原始有理数**（M6x 审核 P1-2）：取整成 60/1 会把 59.94 Hz 的屏
                // 写成 60.00 Hz。RefreshDen 为 0 才是旧快照，此时退回取整值（分母 1）。
                refreshRate = path.RefreshDen != 0
                    ? new NativeDisplayMethods.DisplayConfigRational
                    {
                        Numerator = path.RefreshNum,
                        Denominator = path.RefreshDen,
                    }
                    : new NativeDisplayMethods.DisplayConfigRational
                    {
                        Numerator = (uint)Math.Max(path.RefreshRate.RefreshHz, 0),
                        Denominator = 1,
                    },
                scanLineOrdering = path.ScanLineOrdering,
                targetAvailable = 1,

                // 只保留 ACTIVE 位（#79.5）：其余位（例如"强制"标记）会让系统认为我们在覆盖
                // 一个它不接受的状态，直接 87。
                statusFlags = 0,
            },
            flags = path.PathFlags & DisplayConfigNative.PathActive,
        };

    /// <summary>
    /// 把 <see cref="ModeSnapshot"/> 还原成 <c>DISPLAYCONFIG_MODE_INFO</c>（<b>逐字段原样回灌</b>）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不再"按宽×高×刷新重建"</b>（M6x 审核 P1-2）：重建出来的 pixelRate 只是可见像素率
    /// （缺消隐），totalSize 被写成 activeSize，videoStandard / scanLineOrdering 一律归零。
    /// 那是一条"自洽但不属于该显示器"的模式：轻则被系统拒绝（87），重则被换成另一条模式，
    /// 而读回只看分辨率根本看不出差别。
    /// </para>
    /// <para>
    /// 只有 <see cref="ModeSnapshot.PixelRate"/>/<see cref="ModeSnapshot.HSyncDen"/>/
    /// <see cref="ModeSnapshot.TotalWidth"/> 为 0（旧快照或 source 模式）时才退回旧的重建公式，
    /// 保证旧文件仍能回灌。
    /// </para>
    /// </remarks>
    internal static NativeDisplayMethods.DisplayConfigModeInfo ToNativeMode(ModeSnapshot mode)
    {
        var result = new NativeDisplayMethods.DisplayConfigModeInfo
        {
            infoType = mode.InfoType,
            id = mode.Id,
            adapterId = ToLuid(mode.AdapterId),
        };

        if (mode.InfoType == 2)
        {
            var width = mode.Width != 0 ? mode.Width : Math.Max(mode.TargetWidth, 1u);
            var height = mode.Height != 0 ? mode.Height : Math.Max(mode.TargetHeight, 1u);
            var totalWidth = mode.TotalWidth != 0 ? mode.TotalWidth : Math.Max(mode.TargetWidth, width);
            var totalHeight = mode.TotalHeight != 0 ? mode.TotalHeight : Math.Max(mode.TargetHeight, height);
            var denominator = Math.Max(mode.VsyncDen, 1u);

            var pixelRate = mode.PixelRate != 0
                ? mode.PixelRate
                : (ulong)totalWidth * totalHeight * mode.VsyncNum / denominator;

            var hSyncFreq = mode.HSyncDen != 0
                ? new NativeDisplayMethods.DisplayConfigRational
                {
                    Numerator = mode.HSyncNum,
                    Denominator = mode.HSyncDen,
                }
                : new NativeDisplayMethods.DisplayConfigRational
                {
                    Numerator = mode.VsyncNum * totalHeight,
                    Denominator = denominator,
                };

            result.modeInfo.targetMode.targetVideoSignalInfo = new NativeDisplayMethods.DisplayConfigVideoSignalInfo
            {
                pixelRate = pixelRate,
                hSyncFreq = hSyncFreq,
                vSyncFreq = new NativeDisplayMethods.DisplayConfigRational
                {
                    Numerator = mode.VsyncNum,
                    Denominator = denominator,
                },
                activeSize = new NativeDisplayMethods.DisplayConfig2DRegion { cx = width, cy = height },
                totalSize = new NativeDisplayMethods.DisplayConfig2DRegion { cx = totalWidth, cy = totalHeight },
                videoStandard = mode.VideoStandard,
                scanLineOrdering = mode.ScanLineOrdering,
            };
        }
        else
        {
            result.modeInfo.sourceMode = new NativeDisplayMethods.DisplayConfigSourceMode
            {
                width = mode.Width,
                height = mode.Height,
                pixelFormat = mode.PixelFormat,
                positionX = mode.PositionX,
                positionY = mode.PositionY,
            };
        }

        return result;
    }

    private static NativeDisplayMethods.Luid ToLuid(DisplayAdapterId adapterId) =>
        new() { LowPart = adapterId.LowPart, HighPart = unchecked((int)adapterId.HighPart) };

    // ── 状态构造 ─────────────────────────────────────────────────────────────

    private static int _monitorCacheCount;

    private DisplayState BuildState(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes)
    {
        var monitors = EnumerateMonitors();
        System.Threading.Volatile.Write(ref _monitorCacheCount, monitors.Count);

        // 先按 targetId 去重、再解析设备名（M6x 审核 P2）：395 实测 QDC_ALL_PATHS 有 324 条 path，
        // 但去重后只有 1–2 个 target。按 path 逐条解析要发 ≈650 次 DisplayConfigGetDeviceInfo，
        // 而 ReadState 会被每次刷新/每次按钮回调调用——这是纯粹被浪费的内核往返。
        var resolved = ResolveTargets(paths, modes, monitors);

        var all = new List<DisplayTarget>(resolved.Count);
        var active = new List<DisplayTarget>(resolved.Count);
        var candidates = new List<DisplayPathCandidate>(resolved.Count);

        foreach (var item in resolved)
        {
            candidates.Add(item.Candidate);

            if (item.GdiName.Length == 0)
            {
                // 连 GDI 名都读不到就没有可比较的身份（#76.1），宁可少列一块也不编一个名字。
                continue;
            }

            all.Add(item.Target);
            if (item.Target.IsActive)
            {
                active.Add(item.Target);
            }
        }

        // 物理外接组由<b>同一个</b>过滤器选出（审核 P1-3）：应用层的"预期屏"与实现层的 newPaths
        // 必须同源，否则"活动虚拟屏 + 物理外接"时两边的答案会不一致。
        var physicalExternal = TopologyPlanner.SelectPhysicalExternalTargets(candidates, all);

        var hasVirtualExternal = false;
        foreach (var candidate in candidates)
        {
            if (candidate.TargetAvailable && TopologyPlanner.IsVirtualExternalTechnology(candidate.OutputTechnology))
            {
                hasVirtualExternal = true;
                break;
            }
        }

        DisplayTarget? builtIn = null;
        foreach (var target in all)
        {
            if (target.IsInternal && target.IsActive)
            {
                builtIn = target;
                break;
            }
        }

        if (builtIn is null)
        {
            foreach (var target in all)
            {
                if (target.IsInternal)
                {
                    builtIn = target;
                    break;
                }
            }
        }

        // 宽松口径（2026-11-23 370 外接屏实证）：连接器可用 + 技术在物理白名单即算
        // "物理外接已连接"——**不要求** HasMonitorDevicePath。TCL 屏"插着未点亮"形态下
        // monitor path 为空，严格过滤器漏判 → 扩展按钮互锁禁用，而点亮它正是拓扑功能
        // 的职责。严格口径（含 monPath）仍供 newPaths 选取与读回校验，互不混用。
        var hasPhysicalExternalConnection = physicalExternal.Count > 0;
        if (!hasPhysicalExternalConnection)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.TargetAvailable
                    && TopologyPlanner.IsPhysicalExternalTechnology(candidate.OutputTechnology))
                {
                    hasPhysicalExternalConnection = true;
                    break;
                }
            }
        }

        return new DisplayState(
            all,
            active,
            builtIn,
            HasPhysicalExternal: hasPhysicalExternalConnection,
            hasVirtualExternal,
            ComputeTopology(candidates),
            physicalExternal);
    }

    private static DisplayState EmptyState() =>
        new(
            Array.Empty<DisplayTarget>(),
            Array.Empty<DisplayTarget>(),
            null,
            HasPhysicalExternal: false,
            HasVirtualExternal: false,
            TopologyKind.Unknown,
            Array.Empty<DisplayTarget>());

    /// <summary>
    /// 按 <c>targetId</c> 去重后，为每个 target 解析一次设备信息（GDI 名 / 显示器矩形 / 设备路径）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须先去重</b>（M6x 审核 P2 的性能项）：<c>QDC_ALL_PATHS</c> 是 source×target 的
    /// 笛卡尔积，395 实测 324 条 path 只对应 5 个 target。逐 path 解析设备名等于把同一块屏的同一个
    /// 查询重做几十次，且每次都是用户态→内核往返。
    /// </para>
    /// <para>
    /// <b>为什么这件事不影响规划结果</b>：去重只看 path 自身的字段（可用 / 活动 / sourceId / 下标），
    /// 不看设备名（<see cref="TopologyPlanner.DeduplicateByTarget"/> 的选择顺序里没有设备信息）。
    /// 所以"先去重再解析"与"先解析再去重"得到的代表 path 是同一批。
    /// </para>
    /// </remarks>
    private IReadOnlyList<ResolvedTarget> ResolveTargets(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes,
        IReadOnlyList<MonitorSnapshot> monitors)
    {
        var representatives = TopologyPlanner.DeduplicateByTarget(BuildPathShapes(paths));
        var resolved = new List<ResolvedTarget>(representatives.Count);

        foreach (var representative in representatives)
        {
            var path = paths[representative.Index];
            var gdiName = ReadGdiName(path.sourceInfo.adapterId, path.sourceInfo.id);
            var monitor = FindMonitor(monitors, gdiName);
            var targetName = ReadTargetName(path.targetInfo.adapterId, path.targetInfo.id);

            // 设备名解析完之后才补齐"物理外接"判据需要的三个字段。
            var candidate = representative with
            {
                HasMonitorDevicePath = !string.IsNullOrEmpty(targetName.monitorDevicePath),
                TargetIsPrimary = monitor?.IsPrimary ?? false,
                TargetArea = monitor is { } m ? (long)m.Bounds.Width * m.Bounds.Height : 0,
            };

            var target = new DisplayTarget(
                gdiName,
                targetName.monitorDevicePath,
                targetName.monitorFriendlyDeviceName,
                monitor?.Bounds ?? default,
                path.targetInfo.outputTechnology,
                TopologyPlanner.IsInternalTechnology(path.targetInfo.outputTechnology),
                (path.flags & DisplayConfigNative.PathActive) != 0 && representative.TargetAvailable,
                representative.TargetAvailable,
                ResolveCurrentMode(path, modes, gdiName))
            {
                TargetId = path.targetInfo.id,

                // MONITORINFOF_PRIMARY 的唯一投影点（B1.5-d §3.1）：克隆态下"源位置==(0,0)"
                // 必然双标，主屏标志仍唯一；读不到（monitor 为 null，理论不可达）时 false。
                IsPrimary = monitor?.IsPrimary ?? false,
            };

            NoteRead($"rep target={path.targetInfo.id} src={path.sourceInfo.id} gdiLen={gdiName.Length} "
                + $"tech=0x{path.targetInfo.outputTechnology:X} avail={path.targetInfo.targetAvailable} "
                + $"active={(path.flags & DisplayConfigNative.PathActive) != 0} "
                + $"friendlyLen={targetName.monitorFriendlyDeviceName?.Length ?? 0}");
            resolved.Add(new ResolvedTarget(candidate, gdiName, target));
        }

        return resolved;
    }

    /// <summary>
    /// 只投影 path 自身字段的候选（<b>不碰任何 DisplayConfigGetDeviceInfo</b>），供去重使用。
    /// </summary>
    private static DisplayPathCandidate[] BuildPathShapes(NativeDisplayMethods.DisplayConfigPathInfo[] paths)
    {
        var shapes = new DisplayPathCandidate[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            shapes[i] = new DisplayPathCandidate(
                i,
                path.targetInfo.id,
                path.sourceInfo.id == DisplayConfigNative.SourceIdInvalid ? null : path.sourceInfo.id,
                path.targetInfo.outputTechnology,
                path.targetInfo.targetAvailable == 1,
                HasMonitorDevicePath: false,
                (path.flags & DisplayConfigNative.PathActive) != 0,
                TargetIsPrimary: false,
                TargetArea: 0);
        }

        return shapes;
    }

    private IReadOnlyList<DisplayPathCandidate> BuildCandidates(
        NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes,
        IReadOnlyList<MonitorSnapshot> monitors)
    {
        var resolved = ResolveTargets(paths, modes, monitors);
        var candidates = new DisplayPathCandidate[resolved.Count];
        for (var i = 0; i < resolved.Count; i++)
        {
            candidates[i] = resolved[i].Candidate;
        }

        return candidates;
    }

    private static TopologyKind ComputeTopology(IReadOnlyList<DisplayPathCandidate> representatives)
    {
        var internalCount = 0;
        var externalCount = 0;
        var sourceIds = new HashSet<uint>();
        var clone = false;

        foreach (var candidate in representatives)
        {
            if (!candidate.Active || !candidate.TargetAvailable)
            {
                continue;
            }

            if (TopologyPlanner.IsInternalTechnology(candidate.OutputTechnology))
            {
                internalCount++;
            }
            else
            {
                externalCount++;
            }

            if (candidate.SourceId is { } sourceId && !sourceIds.Add(sourceId))
            {
                // 两个活动 target 共用同一 source = clone（同一画面送到两块屏）。
                clone = true;
            }
        }

        if (internalCount + externalCount == 0)
        {
            return TopologyKind.Unknown;
        }

        if (externalCount == 0)
        {
            return TopologyKind.InternalOnly;
        }

        if (internalCount == 0)
        {
            return TopologyKind.ExternalOnly;
        }

        return clone ? TopologyKind.Cloned : TopologyKind.Extended;
    }

    // ── 原生读取辅助 ─────────────────────────────────────────────────────────

    private static bool TryQueryAllPaths(
        out NativeDisplayMethods.DisplayConfigPathInfo[] paths,
        out NativeDisplayMethods.DisplayConfigModeInfo[] modes,
        out int rc)
    {
        paths = Array.Empty<NativeDisplayMethods.DisplayConfigPathInfo>();
        modes = Array.Empty<NativeDisplayMethods.DisplayConfigModeInfo>();

        rc = NativeDisplayMethods.GetDisplayConfigBufferSizes(DisplayConfigNative.QdcAllPaths, out var pathCount, out var modeCount);
        if (rc != 0 || pathCount == 0)
        {
            return false;
        }

        var pathBuffer = new NativeDisplayMethods.DisplayConfigPathInfo[pathCount];
        var modeBuffer = new NativeDisplayMethods.DisplayConfigModeInfo[modeCount];

        rc = NativeDisplayMethods.QueryDisplayConfig(
            DisplayConfigNative.QdcAllPaths,
            ref pathCount,
            pathBuffer,
            ref modeCount,
            modeBuffer,
            IntPtr.Zero);

        if (rc != 0)
        {
            return false;
        }

        if (pathCount != pathBuffer.Length)
        {
            Array.Resize(ref pathBuffer, (int)pathCount);
        }

        if (modeCount != modeBuffer.Length)
        {
            Array.Resize(ref modeBuffer, (int)modeCount);
        }

        paths = pathBuffer;
        modes = modeBuffer;
        return true;
    }

    private static string ReadGdiName(NativeDisplayMethods.Luid adapterId, uint sourceId)
    {
        var info = new NativeDisplayMethods.DisplayConfigSourceDeviceName
        {
            header = new NativeDisplayMethods.DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigNative.GetSourceName,
                size = (uint)Marshal.SizeOf<NativeDisplayMethods.DisplayConfigSourceDeviceName>(),
                adapterId = adapterId,
                id = sourceId,
            },
            viewGdiDeviceName = string.Empty,
        };

        var sourceRc = NativeDisplayMethods.DisplayConfigGetSourceName(ref info);
        if (sourceRc != 0)
        {
            NoteRead($"source-name rc={sourceRc} adapterLow={adapterId.LowPart} sourceId={sourceId} "
                + $"size={info.header.size} nameLen={info.viewGdiDeviceName?.Length ?? 0}");
            return string.Empty;
        }

        return info.viewGdiDeviceName;
    }

    private static NativeDisplayMethods.DisplayConfigTargetDeviceName ReadTargetName(
        NativeDisplayMethods.Luid adapterId,
        uint targetId)
    {
        var info = new NativeDisplayMethods.DisplayConfigTargetDeviceName
        {
            header = new NativeDisplayMethods.DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigNative.GetTargetName,
                size = (uint)Marshal.SizeOf<NativeDisplayMethods.DisplayConfigTargetDeviceName>(),
                adapterId = adapterId,
                id = targetId,
            },
            monitorFriendlyDeviceName = string.Empty,
            monitorDevicePath = string.Empty,
        };

        var targetRc = NativeDisplayMethods.DisplayConfigGetTargetName(ref info);
        if (targetRc != 0)
        {
            NoteRead($"target-name rc={targetRc} adapterLow={adapterId.LowPart} targetId={targetId} "
                + $"size={info.header.size}");
            return new NativeDisplayMethods.DisplayConfigTargetDeviceName
            {
                header = info.header,
                monitorFriendlyDeviceName = string.Empty,
                monitorDevicePath = string.Empty,
            };
        }

        return info;
    }

    private DisplayAdapterId ResolveAdapterId(NativeDisplayMethods.Luid luid)
    {
        var info = new NativeDisplayMethods.DisplayConfigAdapterName
        {
            header = new NativeDisplayMethods.DisplayConfigDeviceInfoHeader
            {
                type = DisplayConfigNative.GetAdapterName,
                size = (uint)Marshal.SizeOf<NativeDisplayMethods.DisplayConfigAdapterName>(),
                adapterId = luid,
                id = 0,
            },
            adapterDevicePath = string.Empty,
        };

        var name = NativeDisplayMethods.DisplayConfigGetAdapterName(ref info) == 0 ? info.adapterDevicePath : string.Empty;

        // LUID 的 HighPart 在 Win32 里是有符号 LONG；这里按位投影成 uint，比较时只用位模式。
        return new DisplayAdapterId(name, unchecked((uint)luid.HighPart), luid.LowPart);
    }

    private static DisplayMode? ResolveCurrentMode(
        in NativeDisplayMethods.DisplayConfigPathInfo path,
        NativeDisplayMethods.DisplayConfigModeInfo[] modes,
        string gdiName)
    {
        var bitsPerPel = 0;
        if (path.sourceInfo.modeInfoIdx < modes.Length
            && modes[path.sourceInfo.modeInfoIdx].infoType == 1)
        {
            bitsPerPel = PixelFormatToBits(modes[path.sourceInfo.modeInfoIdx].modeInfo.sourceMode.pixelFormat);
        }

        if (path.targetInfo.modeInfoIdx < modes.Length
            && modes[path.targetInfo.modeInfoIdx].infoType == 2)
        {
            var signal = modes[path.targetInfo.modeInfoIdx].modeInfo.targetMode.targetVideoSignalInfo;
            return new DisplayMode(
                (int)signal.activeSize.cx,
                (int)signal.activeSize.cy,
                ToRefreshHz(signal.vSyncFreq),
                bitsPerPel);
        }

        // modes 数组里没有（inactive path 常见）：退到 EnumDisplaySettings 的"当前设置"。
        var devMode = NewDevMode();
        return NativeDisplayMethods.EnumDisplaySettingsEx(gdiName, DisplayConfigNative.EnumCurrentSettings, ref devMode, 0)
            ? new DisplayMode(devMode.dmPelsWidth, devMode.dmPelsHeight, devMode.dmDisplayFrequency, devMode.dmBitsPerPel)
            : null;
    }

    private static int ToRefreshHz(in NativeDisplayMethods.DisplayConfigRational rational) =>
        rational.Denominator == 0 ? 0 : (int)Math.Round((double)rational.Numerator / rational.Denominator);

    private static int PixelFormatToBits(uint pixelFormat) => pixelFormat switch
    {
        DisplayConfigNative.PixelFormat8Bpp => 8,
        DisplayConfigNative.PixelFormat16Bpp => 16,
        DisplayConfigNative.PixelFormat24Bpp => 24,
        DisplayConfigNative.PixelFormat32Bpp => 32,
        _ => 0,
    };

    private static DevModeList EnumerateModes(string gdiName)
    {
        var modes = new List<DisplayMode>();
        for (var index = 0; index < MaxEnumeratedModes; index++)
        {
            var devMode = NewDevMode();
            if (!NativeDisplayMethods.EnumDisplaySettingsEx(gdiName, index, ref devMode, 0))
            {
                break;
            }

            modes.Add(new DisplayMode(devMode.dmPelsWidth, devMode.dmPelsHeight, devMode.dmDisplayFrequency, devMode.dmBitsPerPel));
        }

        return new DevModeList(modes);
    }

    private static bool TryPickMode(DevModeList supported, int width, int height, int currentRefresh, out DisplayMode picked)
    {
        DisplayMode? sameRefresh = null;
        DisplayMode? sixtyHz = null;
        DisplayMode? any = null;

        foreach (var mode in supported.Modes)
        {
            if (mode.Width != width || mode.Height != height)
            {
                continue;
            }

            any ??= mode;

            if (mode.RefreshHz == currentRefresh)
            {
                sameRefresh ??= mode;
            }

            if (mode.RefreshHz == 60)
            {
                sixtyHz ??= mode;
            }
        }

        // 优先同刷新率、其次 60 Hz、最后第一个：只换分辨率不换刷新率，用户最不容易察觉闪一下。
        var chosen = sameRefresh ?? sixtyHz ?? any;
        picked = chosen ?? default;
        return chosen is not null;
    }

    private static string DescribeModes(DevModeList supported)
    {
        if (supported.Modes.Count == 0)
        {
            return "none";
        }

        var parts = new List<string>(supported.Modes.Count);
        foreach (var mode in supported.Modes)
        {
            parts.Add(mode.ToString());
        }

        return string.Join(",", parts);
    }

    private static void RollbackDisplayMode(string gdiName, in NativeDisplayMethods.DevModeW original, List<string> evidence)
    {
        var rollback = original;
        var rc = NativeDisplayMethods.ChangeDisplaySettingsEx(
            gdiName,
            ref rollback,
            IntPtr.Zero,
            DisplayConfigNative.CdsUpdateRegistry,
            IntPtr.Zero);

        evidence.Add("rollback rc=" + rc.ToString(CultureInfo.InvariantCulture));
    }

    // ── 显示器枚举 ───────────────────────────────────────────────────────────

    private static IReadOnlyList<MonitorSnapshot> EnumerateMonitors()
    {
        var monitors = new List<MonitorSnapshot>();

        // 委托必须活到调用结束：把 lambda 直接传给 P/Invoke 时，某些封送路径会在调用期间回收它。
        NativeDisplayMethods.MonitorEnumProc callback = (IntPtr hMonitor, IntPtr hdc, ref NativeDisplayMethods.Rect rect, IntPtr data) =>
        {
            var info = new NativeDisplayMethods.MonitorInfoEx
            {
                cbSize = Marshal.SizeOf<NativeDisplayMethods.MonitorInfoEx>(),
                szDevice = string.Empty,
            };

            if (NativeDisplayMethods.GetMonitorInfo(hMonitor, ref info))
            {
                monitors.Add(new MonitorSnapshot(
                    hMonitor,
                    info.szDevice,
                    new DisplayRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
                    (info.dwFlags & 1) != 0));
            }

            return true;
        };

        _ = NativeDisplayMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        return monitors;
    }

    private static MonitorSnapshot? FindMonitor(IReadOnlyList<MonitorSnapshot> monitors, string gdiName)
    {
        if (gdiName.Length == 0)
        {
            return null;
        }

        foreach (var monitor in monitors)
        {
            if (string.Equals(monitor.GdiDeviceName, gdiName, StringComparison.OrdinalIgnoreCase))
            {
                return monitor;
            }
        }

        return null;
    }

    private static IntPtr FindMonitorHandle(string gdiName)
    {
        foreach (var monitor in EnumerateMonitors())
        {
            if (string.Equals(monitor.GdiDeviceName, gdiName, StringComparison.OrdinalIgnoreCase))
            {
                return monitor.Handle;
            }
        }

        return IntPtr.Zero;
    }

    // ── 其它 ─────────────────────────────────────────────────────────────────

    private static NativeDisplayMethods.DevModeW NewDevMode() =>
        new()
        {
            dmDeviceName = string.Empty,
            dmFormName = string.Empty,
            dmSize = (short)Marshal.SizeOf<NativeDisplayMethods.DevModeW>(),
        };

    /// <summary>读该显示器当前生效的模式；读不到返回 <c>false</c>（<c>GetLastPInvokeError</c> 由调用方取）。</summary>
    /// <remarks>
    /// 单独抽成方法而不是在 <see cref="SetModeWithPending"/> 里内联：这段"填 dmSize 再查"的样板
    /// 与 <see cref="SetMode"/> 完全一致，抄第二份时最容易漏掉的是 <c>NewDevMode</c> 里的
    /// <c>dmSize</c>——漏了会得到一次"查不到当前模式"的假失败。
    /// </remarks>
    private static bool TryReadCurrentDevMode(string gdiName, out NativeDisplayMethods.DevModeW mode)
    {
        mode = NewDevMode();
        return NativeDisplayMethods.EnumDisplaySettingsEx(
            gdiName,
            DisplayConfigNative.EnumCurrentSettings,
            ref mode,
            0);
    }

    private string ArchiveCorruptPending()
    {
        try
        {
            var archive = _files.PendingPath + ".corrupt";
            File.Copy(_files.PendingPath, archive, overwrite: true);
            _files.TryDeletePending(out _);
            return System.IO.Path.GetFileName(archive);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "failed:" + exception.GetType().Name;
        }
    }

    private static int CurrentSessionId()
    {
        var processId = NativeDisplayMethods.GetCurrentProcessId();
        return NativeDisplayMethods.ProcessIdToSessionId(processId, out var sessionId)
            ? (int)sessionId
            : -1;
    }

    /// <summary>抢拓扑互斥体；失败返回 <c>null</c>（调用方折成 <see cref="DisplayCode.PendingUnresolved"/>）。</summary>
    private static Mutex? TryAcquireTopologyMutex(out string error)
    {
        try
        {
            var mutex = new Mutex(initiallyOwned: false, TopologyMutexName);
            var acquired = false;
            try
            {
                acquired = mutex.WaitOne(TopologyMutexTimeoutMs);
            }
            catch (AbandonedMutexException)
            {
                // 上一个持有者（UI 或看门狗）在持锁期间死掉了：此时锁归我们，而且这正是
                // "残留 pending 要由活下来的人收拾"的典型场景——不能把它当成失败。
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                error = "mutex=timeout";
                return null;
            }

            error = string.Empty;
            return mutex;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            error = "mutex=" + exception.GetType().Name;
            return null;
        }
    }

    /// <summary>
    /// 原生返回码 → <see cref="DisplayCode"/>（SDS #79.9 的映射表；<c>internal</c> 供单测直接钉死）。
    /// </summary>
    internal static DisplayCode MapRc(int rc) => rc switch
    {
        0 => DisplayCode.Ok,

        // #79.9 的映射表（数值来自 Win32 错误码，不是自造）
        31 => DisplayCode.TopologyFailed,
        87 => DisplayCode.InvalidConfig,
        5 => DisplayCode.AccessDenied,
        _ => DisplayCode.PlatformUnavailable,
    };

    private static DisplayCode MapDisplayChangeRc(int rc) => rc switch
    {
        DisplayConfigNative.DispChangeSuccessful => DisplayCode.Ok,
        DisplayConfigNative.DispChangeBadMode => DisplayCode.ModeUnsupported,
        -4 => DisplayCode.InvalidConfig,
        -5 => DisplayCode.InvalidConfig,
        -3 => DisplayCode.ReadbackMismatch,
        _ => DisplayCode.PlatformUnavailable,
    };

    private static string DescribeActive(IReadOnlyList<DisplayTarget> targets)
    {
        if (targets.Count == 0)
        {
            return "none";
        }

        var parts = new List<string>(targets.Count);
        foreach (var target in targets)
        {
            parts.Add(target.GdiDeviceName + "#" + target.TargetId.ToString(CultureInfo.InvariantCulture));
        }

        return string.Join(",", parts);
    }

    private static string JoinIds(IEnumerable<uint> ids)
    {
        var parts = new List<string>();
        foreach (var id in ids)
        {
            parts.Add(id.ToString(CultureInfo.InvariantCulture));
        }

        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }

    /// <summary>
    /// 该异常是否属于"平台失败"（折成 <see cref="DisplayCode"/>）。
    /// </summary>
    /// <remarks>
    /// 只列可预期的几类：<c>ArgumentOutOfRangeException</c> 之类属于编程错误，继续上抛（参数校验已在入口做过）。
    /// </remarks>
    private static bool IsExpectedFailure(Exception exception) =>
        exception is InvalidOperationException
            or IOException
            or UnauthorizedAccessException
            or ExternalException
            or TimeoutException
            or NotSupportedException;

    private readonly record struct MonitorSnapshot(IntPtr Handle, string GdiDeviceName, DisplayRect Bounds, bool IsPrimary);

    /// <summary>
    /// 一个 target 的解析结果：规划用的候选（去重后）+ 跨层视图。
    /// </summary>
    /// <remarks>
    /// <b>为什么两者放一起</b>：它们必须来自<b>同一条</b>代表 path。分两次构造（一次给规划、一次给状态）
    /// 会让"规划选中了物理外接"与"状态里那条不是物理外接"有机会同时成立。
    /// </remarks>
    /// <param name="Candidate">去重后的候选（已补齐显示器路径/主屏/面积）。</param>
    /// <param name="GdiName">解析出的 GDI 设备名（空 = 无身份，不进状态）。</param>
    /// <param name="Target">跨层视图。</param>
    private readonly record struct ResolvedTarget(DisplayPathCandidate Candidate, string GdiName, DisplayTarget Target);

    /// <summary>模式枚举的只读包装（避免把 <c>List&lt;T&gt;</c> 暴露成可变集合）。</summary>
    private readonly record struct DevModeList(IReadOnlyList<DisplayMode> Modes);
}

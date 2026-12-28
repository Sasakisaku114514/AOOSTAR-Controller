using AOOSTAR.Domain;

namespace AOOSTAR.Application.Display;

/// <summary>显示/触控的<b>编排主体</b>。UI 只表达意图，顺序、幂等、读回、回滚都在这里。</summary>
/// <remarks>
/// <para>
/// <b>为什么编排放在 Application 而不是 UI code-behind</b>：#80.0 的序列有顺序约束
/// （看门狗确认必须在切换之前、读回必须在切换之后、失败必须立刻回滚），
/// 写在 code-behind 里就只能靠"看代码的人记得"来保证，而且要验证它必须先起一个 WPF 窗口。
/// 放在这里之后，整条链可以在无窗口、无显示器、无权限的测试进程里逐条断言。
/// </para>
/// <para>
/// <b>为什么全同步调用、返回已完成的 <c>Task</c></b>：平台端口是微秒级的内核查询
/// （读配置、枚举指针设备、提交拓扑），没有 IO 等待，<b>不切线程</b>。
/// 用 <c>Task.Run</c> 包一层会做两件坏事：把微秒级调用排到线程池队尾（UI 线程反而更慢），
/// 以及让"写"与紧接着的"读回"之间存在被别的动作插入的机会。
/// </para>
/// <para>
/// <b>除参数校验外不抛异常</b>：所有失败都以 <see cref="DisplayOperationResult"/> 返回。
/// UI 的按钮回调里抛异常等于"点一下就崩"。
/// </para>
/// <para>
/// <b>不经 CommandGuard / 租约 / 能力门控</b>（#72.2）：显示与触控是<b>会话私有</b>状态，
/// 租约保护的是跨会话共享的硬件（风扇/功耗）。本类也不会去写任何硬件寄存器。
/// </para>
/// </remarks>
public sealed class DisplaySessionService
{
    /// <summary>操作日志里的 actor（UI 进程发起）。</summary>
    public const string ActorUi = "ui";

    /// <summary>设分辨率（#74）。</summary>
    public const string ActionApplyMode = "apply-1920x1080";

    /// <summary>绑定触控到自带屏（#76–#78）。</summary>
    public const string ActionBindTouch = "bind-touch";

    /// <summary>切到「仅外接」。</summary>
    public const string ActionShowOnlyExternal = "show-only-external";

    /// <summary>切到「仅内置」。</summary>
    public const string ActionShowOnlyInternal = "show-only-internal";

    /// <summary>方向未定就被拒绝时用的动作名（看门狗/无小屏这类前置拒绝）。</summary>
    public const string ActionToggle = "toggle-built-in";

    /// <summary>恢复上次显示配置（#80.11）。</summary>
    public const string ActionRestoreBackup = "restore-backup";

    /// <summary>S4a：写显示配置快照（#80.0）。</summary>
    public const string ActionCaptureBackup = "capture-backup";

    /// <summary>S2：清理/恢复残留 pending-topology（#80.12）。</summary>
    public const string ActionResolvePending = "resolve-pending";

    /// <summary>S9：提交拓扑变更（#80.9）。</summary>
    public const string ActionCommitPending = "commit-pending";

    /// <summary>锁定模式：把「内置 + 外接」摆成扩展。</summary>
    public const string ActionEnsureExtended = "ensure-extended";

    /// <summary>应用任意相对位置（B1.5-d §3.1：offset 相对主屏，位置编辑窗口的「应用」入口）。</summary>
    public const string ActionApplyLayout = "apply-layout";

    /// <summary>把某块屏设为 Windows 主屏（B1.5-d §3.5：换锚，目标屏落 (0,0)）。</summary>
    public const string ActionSetPrimary = "set-primary";

    /// <summary>设分辨率并进入"15 s 确认 + 超时自动回滚"安全链。</summary>
    /// <remarks>
    /// <b>为什么与 <see cref="ActionApplyMode"/> 分开记</b>：两条入口的风险等级不同——
    /// 不带 pending 的那条一旦把屏改黑就没有安全网（它只用于兼容路径）。
    /// 日志里必须能一眼区分"这次改分辨率带确认链"，否则事后无法判断某次黑屏该由谁兜底。
    /// </remarks>
    public const string ActionApplyModePending = "apply-1920x1080-pending";

    /// <summary>
    /// 按 pending 里记录的旧模式回滚分辨率（B3b-1；UI 的「立即恢复」与看门狗超时共用）。
    /// </summary>
    public const string ActionRestorePendingMode = "restore-mode-pending";

    /// <summary>
    /// 覆盖层确认倒计时（15 s，SDS #80.7）：UI 用它显示倒计时，超时后调
    /// <see cref="RestorePendingModeAsync"/> / <see cref="RestoreLastConfigAsync"/> 回滚。
    /// </summary>
    /// <remarks>
    /// 定义在服务层而不是 UI：倒计时时长与 pending 的 <c>deadlineUtc</c> 是同一个约定的两端，
    /// 分开写就会漂移成"UI 还在倒计时、看门狗已经开始回滚"。
    /// </remarks>
    public const int ConfirmCountdownSeconds = 15;

    /// <summary>pending 的截止余量：15 s 确认倒计时 + 5 s。</summary>
    /// <remarks>
    /// <para>
    /// <b>唯一定义在应用层</b>：拓扑 pending 由实现层写、模式 pending 由服务发起、看门狗读同一个
    /// <c>deadlineUtc</c>；三处各写一个 20 就等于给"什么时候该回滚"留下三个可漂移的答案。
    /// 实现层的同名常量直接引用这里（<c>Win32DisplayPlatform.PendingDeadlineSeconds</c>）。
    /// </para>
    /// <para>
    /// <b>为什么不是 15</b>：15 s 是给用户看倒计时的时长，20 s 是"没有人点任何按钮"时的兜底界线。
    /// 两者若相等，UI 的最后一拍与看门狗的判定会撞在同一毫秒上，产生"用户刚点保持、屏幕却已被回滚"。
    /// </para>
    /// </remarks>
    public const int PendingDeadlineSeconds = ConfirmCountdownSeconds + 5;

    /// <summary>F1 的目标分辨率宽。</summary>
    public const int NativeWidth = 1920;

    /// <summary>F1 的目标分辨率高。</summary>
    public const int NativeHeight = 1080;

    private const string RemoteTouchSuffix = " 已跳过（远程触控）";

    private readonly IDisplayPlatform _platform;
    private readonly DisplayActionLog _log;
    private readonly TimeProvider _time;
    private readonly Func<bool> _isRemoteSession;

    /// <summary>最近一次<b>成功或已发起</b>的扩展请求的<b>预设方向</b>（审核 P3-5）。</summary>
    private ExtendedLayout _lastExtendedPreset = ExtendedLayout.BuiltInRight;

    /// <summary>最近一次<b>成功或已发起</b>的扩展布局：内置屏相对主屏的桌面偏移（B1.5-d §3.5 第 6 条）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么服务自己记一份</b>：六条互锁里有两处要"恢复锁定模式"——「恢复上次显示配置」之后
    /// 自动重新 <c>EnsureExtendedAsync</c>（SDS §5.8 第 2 条），以及启动顺序里的自动扩展。
    /// 这两处都不该再问用户"内置在哪边"，而 UI 与托盘、热键三个入口也不共享同一个视图模型。
    /// 记在服务里，三个入口拿到的是同一个答案。
    /// </para>
    /// <para>
    /// <b>为什么从"左/右预设"改成"具体 offset"</b>（§3.5 第 6 条）：主屏可任一屏后，
    /// 预设的换算结果依赖"锚是谁、屏多宽"，重放时重算会拿到与当初不同的布局；
    /// 记住换算后的具体 offset，"恢复锁定模式"重放的就是用户当时真实得到的布局。
    /// </para>
    /// <para>
    /// <b>不持久化</b>：与 <see cref="_displayUsesAllowChanges"/> 同一条理由——本批没有为
    /// 「相对位置」增加存档字段（SDS §7.3 只加了 <c>language</c>/<c>builtInRect</c>），
    /// 重启后回落到产品默认（内置在外接右侧）。这只是默认值，不是"记住的错误值"。
    /// </para>
    /// </remarks>
    private LayoutOffset? _lastExtendedOffset;

    /// <summary>本机是否"必须带 <c>ALLOW_CHANGES</c> 才能摆位成功"。</summary>
    /// <remarks>
    /// <para>
    /// 记住它的唯一目的是<b>少闪一次屏</b>：精确摆位失败再重试时，屏幕已经闪了一次；
    /// 已知本机不接受精确摆位时直接从 <see cref="PositionApplyMode.AllowChanges"/> 起步。
    /// </para>
    /// <para>
    /// <b>不持久化</b>：这条结论只对"本次驱动的这块屏"成立，换屏/换驱动后可能反过来。
    /// 写进配置文件后，下次启动会拿一条过期的结论去覆盖一次真实探测。
    /// </para>
    /// </remarks>
    private bool _displayUsesAllowChanges;

    /// <summary>构造。</summary>
    /// <param name="platform">平台端口（实现层唯一一个 <c>net10.0-windows</c> 适配类）。</param>
    /// <param name="log">操作日志（fail-open，写失败不影响本类的判定）。</param>
    /// <param name="time">时钟（只用于 <c>durMs</c>；测试传 <c>FakeTimeProvider</c>）。</param>
    /// <param name="isRemoteSession">
    /// 是否远程会话（<c>GetSystemMetrics(SM_REMOTESESSION) != 0</c>）。
    /// <para>
    /// <b>生产必须传真实值</b>：UI 每次判定现取（RDP 可以在运行期连入/断开），不能缓存成构造期常量。
    /// 传 <c>null</c> 只在<b>测试</b>里成立（默认 <c>() =&gt; false</c>）；生产若走默认值，
    /// <c>DisplayCode.RemoteSession</c> 会变成<b>永不产生的死码</b>，而 <c>ApplyNativeResolutionAsync</c>
    /// 会在远程会话里真的执行 <c>SetMode</c>——那会写机器级显示库且退出不还原（#74.5 / #81.3）。
    /// </para>
    /// <para>
    /// 用委托而不是 <c>bool</c>：值必须在<b>每次调用时</b>取，构造期取一次会把"运行期断开 RDP"
    /// 之后的所有判定都固定在错误的那一侧。应用层不引 Win32，取值责任在 UI（<c>net10.0-windows</c>）。
    /// </para>
    /// </param>
    /// <param name="panelDelay">触控重枚举的异步等待，按毫秒计。</param>
    public DisplaySessionService(
        IDisplayPlatform platform,
        DisplayActionLog log,
        TimeProvider time,
        Func<bool>? isRemoteSession = null, Func<int, Task>? panelDelay = null)
    {
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _isRemoteSession = isRemoteSession ?? (static () => false);
        _panelDelay = panelDelay ?? Task.Delay;
    }

    public bool SupportsTouchMapping => _platform.IsGFlip;

    // A panel action is idempotent. A second request must not invert the first.
    public Task<DisplayOperationResult> SetSmallPanelAsync(bool on, ExtendedLayout layout, LayoutOffset? savedOffset = null,
        PanelPlacement? placement = null, Action<PanelPlacement?>? remember = null, PanelLayoutMemory? memory = null) =>
        GuardAsync(nameof(SetSmallPanelAsync), async () =>
        {
            if (!_platform.IsGFlip) return DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "未识别到 G-FLIP");
            if (_isRemoteSession()) return DisplayOperationResult.Failure(DisplayCode.RemoteSession, "请在本机切换小屏");
            if (_platform.ReadPending() is not null)
                return DisplayOperationResult.Failure(DisplayCode.PendingUnresolved, "请先处理显示变更");
            var before = _platform.ReadState();
            var panel = GFlipTouch.Target(before);
            int request = Interlocked.Increment(ref _panelRequest);
            if (on && panel is { IsActive: true })
                return await ConfirmPanelTouchAsync(request, panel, DisplayOperationResult.Success("GEM12")).ConfigureAwait(false);
            if (!on && (panel is { IsActive: false } || (before.Topology == TopologyKind.ExternalOnly && panel is null)))
                return DisplayOperationResult.Success("GEM12");
            if (!before.HasPhysicalExternal || before.PhysicalExternalTargets.Count == 0)
                return DisplayOperationResult.Failure(DisplayCode.NoExternalDisplay, "请先连接实体外接屏");
            if (on && before.Topology == TopologyKind.ExternalOnly)
            {
                DisplayTarget? opened = null;
                var result = await EnsureExtendedCore(savedOffset is null ? layout : null, savedOffset,
                    requirePanel: true, placement: placement, resolved: p => opened = p, memory: memory).ConfigureAwait(false);
                return !result.Ok || opened is null ? result :
                    await ConfirmPanelTouchAsync(request, opened, result).ConfigureAwait(false);
            }
            if (on || panel is not { IsActive: true } || before.Topology != TopologyKind.Extended ||
                !GFlipTouch.SameTarget(BuiltInDisplayResolver.Resolve(before), panel) ||
                !before.ActiveTargets.Any(t => t.IsActive && IsPhysicalExternalMember(before, t) &&
                    !string.Equals(t.GdiDeviceName, panel.GdiDeviceName, StringComparison.OrdinalIgnoreCase)))
                return DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "未确认 GEM12 和独立外接屏");

            var snapshot = TryResolveExtendedPair(before, out _, out var primary, out _)
                ? PanelPlacement.Capture(before, panel, primary) : null;
            var switched = await SetTopologyCore(true, panel).ConfigureAwait(false);
            if (!switched.Ok) return switched;
            var after = _platform.ReadState();
            if (after.Topology == TopologyKind.ExternalOnly && after.HasPhysicalExternal &&
                after.ActiveTargets.Any(t => t.IsActive && IsPhysicalExternalMember(after, t)) &&
                GFlipTouch.Target(after) is not { IsActive: true })
            {
                var commit = await CommitPendingAsync().ConfigureAwait(false);
                if (commit.Ok)
                {
                    remember?.Invoke(snapshot);
                    return commit;
                }
            }
            var rollback = await RestoreLastConfigAsync().ConfigureAwait(false);
            return DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable,
                rollback.Ok ? "未能确认外屏，已恢复原布局" : "恢复失败，请检查显示设置");
        });
    private int _panelRequest;
    private readonly Func<int, Task> _panelDelay;

    // HID frequently returns after the driver commits. Never hold a display
    // transaction open or roll back working video while waiting for touch.
    private async Task<DisplayOperationResult> ConfirmPanelTouchAsync(
        int request, DisplayTarget panel, DisplayOperationResult display)
    {
        var started = _time.GetTimestamp();
        TouchRebindOutcome? last = null;
        string? verified = null;
        int attempts = 0, failures = 0;
        string reason = "timeout";
        foreach (int delay in new[] { 180, 320, 400, 400, 550, 650, 750, 850, 900, 900 })
        {
            if (!AutoMapTouch) return display;
            await _panelDelay(delay).ConfigureAwait(false);
            if (request != Volatile.Read(ref _panelRequest) || !AutoMapTouch) return display;
            attempts++;
            try
            {
                if (_platform.ReadPending() is not null) { reason = "pending"; break; }
                last = BindTouchToBuiltInQuiet(panel, request);
                reason = last.Reason;
                if (reason is "target-changed" or "ambiguous-touch" or "mapping-disabled") break;
                if (last.Status == TouchRebindStatus.Failed && ++failures >= 3) break;
                if (last.Status == TouchRebindStatus.Ok || reason == "already-bound")
                {
                    string? path = last.Bindings.SingleOrDefault(b => b.Device.IsPhysicalHid)?.Device.DevicePath;
                    if (!string.IsNullOrWhiteSpace(path) && attempts >= 3 &&
                        string.Equals(verified, path, StringComparison.OrdinalIgnoreCase))
                        return await Finish(display with
                        {
                            Evidence = [.. display.Evidence, "panel-touch=confirmed", $"samples={attempts}"]
                        }, ActionBindTouch, panel, null, ProductNames(last.Bindings), false, started).ConfigureAwait(false);
                    verified = path;
                }
                else verified = null;
            }
            catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
            {
                reason = error.GetType().Name;
                verified = null;
            }
        }
        if (request != Volatile.Read(ref _panelRequest) || !AutoMapTouch) return display;
        return await Finish(new DisplayOperationResult(true, DisplayCode.TouchRebindFailed,
            "小屏已开，触控未恢复", [.. display.Evidence, "panel-touch=" + reason, $"samples={attempts}"]),
            ActionBindTouch, panel, null, last is null ? [] : ProductNames(last.Bindings), false, started).ConfigureAwait(false);
    }

    public bool CanMapTouch => SupportsTouchMapping && !_isRemoteSession();
    public bool AutoMapTouch => CanMapTouch && _platform.AutoMapTouch;
    public bool SetAutoMapTouch(bool enabled) => CanMapTouch && _platform.SetAutoMapTouch(enabled);

    // 启动或显式打开自动绑定时复用拓扑恢复的幂等检查，不变更分辨率和主屏。
    public Task<DisplayOperationResult> ApplyDefaultTouchAsync() =>
        GuardAsync(nameof(ApplyDefaultTouchAsync), () =>
        {
            var result = BindTouchToBuiltInQuiet();
            return Task.FromResult(result.Status == TouchRebindStatus.Failed
                ? DisplayOperationResult.Failure(result.Code, result.Reason, result.ToEvidenceLine())
                : DisplayOperationResult.Success(result.Status == TouchRebindStatus.Ok ? "GEM12" : "", result.ToEvidenceLine()));
        });

    /// <summary>读取当前显示状态（UI 每隔一拍读一次，用于决定按钮文案与诊断区）。</summary>
    /// <remarks>
    /// 纯透传，不做缓存：缓存的显示状态会在 <c>WM_DISPLAYCHANGE</c> 之后说谎，
    /// 而"按钮显示『关闭』却执行了『开启』"是本模块最不能接受的错误。
    /// </remarks>

    /// <summary>
    /// 端口异常收敛（X1 审核 P1-1）：契约上 <see cref="AOOSTAR.Application.Display.IDisplayPlatform"/> 不抛、
    /// 本类"除参数校验外不抛"，但 M6x 实机证明 Infrastructure 的契约违反真实发生过（结构体/常量错）。
    /// 意外异常穿透到 UI 的定时器/按钮回调会崩掉整个进程，这里折成
    /// <see cref="DisplayCode.PlatformUnavailable"/>；只带类型名，不带异常消息（避免泄漏路径等敏感内容）。
    /// </summary>
    private static async Task<DisplayOperationResult> GuardAsync(string operationName, Func<Task<DisplayOperationResult>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            return DisplayOperationResult.Failure(
                DisplayCode.PlatformUnavailable,
                operationName + ":" + exception.GetType().Name,
                "guard=unexpected-exception");
        }
    }

    public DisplayState GetState()
    {
        try
        {
            return _platform.ReadState();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // X1 审核 P1-1：读崩折成空态（与 Win32DisplayPlatform.EmptyState 同构），
            // UI 显示"没有屏"而不是让定时器回调崩掉进程；类型名进调试输出供排障。
            System.Diagnostics.Debug.WriteLine("GetState guard: " + exception.GetType().Name);
            return new DisplayState(
                Array.Empty<DisplayTarget>(),
                Array.Empty<DisplayTarget>(),
                null,
                HasPhysicalExternal: false,
                HasVirtualExternal: false,
                TopologyKind.Unknown,
                Array.Empty<DisplayTarget>());
        }
    }

    /// <summary>读取全部触控设备的绑定视图（供设置页的设备清单与"已绑定/未绑定"标记）。</summary>
    /// <remarks>
    /// 返回值<b>重新经 <see cref="TouchBindingMatcher.Match"/> 计算</b>，不是端口的视图原样透传：
    /// 端口交出的 <see cref="TouchBindingView.MappedGdiName"/> 与"设备自己报的映射名"是两条判据，
    /// 两套判据同时存在时，设置页的"已绑定"与服务里的幂等判定会各说一套。
    /// 这里统一成一条（#76.5 的纯函数），UI 与服务看到的是同一份结论。
    /// </remarks>
    public IReadOnlyList<TouchBindingView> GetTouchBindings()
    {
        if (!CanMapTouch) return [];
        var state = _platform.ReadState();
        return TouchBindingMatcher.Match(DevicesOf(_platform.ReadTouchBindings()), state.AllTargets);
    }

    /// <summary>F1：把目标屏设为 1920×1080（#74）。已是该分辨率则<b>零调用</b>成功。</summary>
    /// <param name="pinnedTarget">
    /// 强制指定的目标屏；<c>null</c> = 沿用 <see cref="BuiltInDisplayResolver.ResolveTarget"/> 的解析结果。
    /// <para>
    /// <b>为什么需要它</b>（SDS §5.8 互锁第 3 条）：锁定模式下本动作的落点必须是<b>内置屏</b>，
    /// 而解析器在 ②③⑤ 三种降级形态下给出的可能是外接屏——那时"设为 1920×1080"会把外接屏改成
    /// 1080p，小屏的分辨率一点没变，用户看到的却是"点了没反应"。UI 在锁定模式下把内置屏传进来，
    /// 判定不再依赖"解析器这一次恰好选对"。
    /// </para>
    /// <para>
    /// <b>为什么信调用方</b>：<paramref name="pinnedTarget"/> 仍需在本次读回里处于活动状态
    /// （下面会校验），否则返回 <see cref="DisplayCode.NoActiveDisplay"/>——传进来一块已经关掉的屏
    /// 不可能真的改到它。
    /// </para>
    /// </param>
        /// <summary>公共入口：经 <see cref="GuardAsync"/> 收敛端口意外异常（X1 审核 P1-1）。</summary>
    public Task<DisplayOperationResult> ApplyNativeResolutionAsync(DisplayTarget? pinnedTarget = null) =>
        GuardAsync("ApplyNativeResolutionAsync", () => ApplyNativeResolutionAsyncCore(pinnedTarget));

private Task<DisplayOperationResult> ApplyNativeResolutionAsyncCore(DisplayTarget? pinnedTarget)
    {
        var started = _time.GetTimestamp();

        // 第一个判断：远程会话（#81.3）。必须在任何读状态/枚举之前——
        // 远程会话里目标屏的概念不成立（RDP 的虚拟屏不是"自带屏"），
        // 而 SetMode 写的是机器级显示库，退出也不还原（#74.5），代价远大于早退。
        if (_isRemoteSession())
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.RemoteSession, "远程会话不设置分辨率（会写机器级显示库且退出不还原）"),
                ActionApplyMode,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var state = _platform.ReadState();

        // 目标屏解析与全屏共用同一函数（#73.2）：否则"改了分辨率的屏"与"全屏所在的屏"
        // 可能是两块不同的屏，用户看到的是分辨率变了但画面跑到别处去了。
        // 远程会话已在上面短路，这里传 false 只是"已知非远程"的显式表达。
        var resolution = BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession: false);
        var target = pinnedTarget is null ? resolution.Target : PinToActive(state, pinnedTarget);
        var evidence = new List<string>
        {
            $"degraded={(resolution.Degraded ? "true" : "false")}",
        };

        if (pinnedTarget is not null)
        {
            // 互锁 3 的取证：日志/证据里要能区分"解析器选的"与"锁定模式钉住的"。
            evidence.Add($"target-pinned={(target is null ? "inactive" : "true")}");
        }

        if (target is null)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.NoActiveDisplay,
                    "没有活动显示器，无法设置分辨率",
                    evidence.ToArray()),
                ActionApplyMode,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        if (target.CurrentMode is { Width: NativeWidth, Height: NativeHeight })
        {
            // 幂等（#74.1）：370 出厂即 1080p60，而 WM_DISPLAYCHANGE 会把本方法重新带进来。
            // 零调用是硬要求——每拍调一次 ChangeDisplaySettings 会让屏幕反复闪黑。
            evidence.Add($"target={target.GdiDeviceName}");
            evidence.Add("decision=no-op（已在 1920×1080）");

            var already = DisplayOperationResult.Success("已在 1920×1080", evidence.ToArray());
            return Finish(already, ActionApplyMode, target, target.CurrentMode?.ToString(), null, false, started);
        }

        // 成功判定只认端口返回的 Ok：端口内部已做读回（#74.3 明确禁止把 DISP_CHANGE_SUCCESSFUL 当达成）。
        var applied = _platform.SetMode(target, NativeWidth, NativeHeight);
        evidence.Add($"target={target.GdiDeviceName}");
        evidence.Add($"requested={NativeWidth}x{NativeHeight}");
        evidence.Add($"before={target.CurrentMode?.ToString() ?? "unknown"}");
        evidence.AddRange(applied.Evidence);

        var result = applied.Ok
            ? DisplayOperationResult.Success($"已切换到 {NativeWidth}×{NativeHeight}", evidence.ToArray())
            : applied with { Evidence = evidence };

        return Finish(result, ActionApplyMode, target, $"{NativeWidth}x{NativeHeight}", null, false, started);
    }

    /// <summary>
    /// F1（带安全链）：把目标屏设为 1920×1080，并写下"模式 pending"以便 15 s 内无人确认时自动回滚
    /// （B3b-1；审核 P1-2）。
    /// </summary>
    /// <param name="pinnedTarget">
    /// 强制指定的目标屏；语义与 <see cref="ApplyNativeResolutionAsync"/> 完全一致（锁定模式下钉内置屏）。
    /// </param>
    /// <remarks>
    /// <para>
    /// <b>为什么需要这条入口，而不是让 UI 继续用 <see cref="ApplyNativeResolutionAsync"/></b>：
    /// 后者只调 <c>SetMode</c> 就返回，不写 pending。壳层的 L3′ 覆盖层「保持」走的是
    /// <see cref="CommitPendingAsync"/>，它提交的是<b>上一次遗留</b>的 pending（没有就空跑返回 Ok）；
    /// 「超时/立即恢复」走 <see cref="RestoreLastConfigAsync"/>，它按 display-backup 整套还原拓扑/位置/触控。
    /// 三者对不上：错设 1920×1080 导致黑屏时，"保持"什么也没保住，"恢复"把用户刚摆好的布局一起拆了。
    /// 这条入口让"改分辨率"拥有与拓扑切换同级的 pending 事务。
    /// </para>
    /// <para>
    /// <b>为什么幂等判定在 pending 冲突之前</b>：这一支<b>没有写任何东西</b>（零调用是 F1 的硬要求，
    /// #74.1）。若先判 pending，用户在 15 s 倒计时里再点一次"设分辨率"会收到
    /// <see cref="DisplayCode.PendingUnresolved"/>——而他看到的屏幕其实已经是对的分辨率，
    /// 这个失败与他的操作毫无关系。
    /// </para>
    /// <para>
    /// <b>为什么快照仍然要写</b>：模式回滚只依赖 pending 里那块屏的旧宽高，但快照是"这次变更之前
    /// 的完整配置"的唯一凭证。改分辨率同样会走 <c>CDS_UPDATEREGISTRY</c> 写机器级显示库（#74.5），
    /// 万一驱动把拓扑也顺手改了，逃生口（「恢复上次显示配置」）需要一份与本次变更同时刻的快照。
    /// 顺序照 <c>EnsureExtendedCore</c> 的既有纪律：<b>先快照、再写 pending、最后动硬件</b>。
    /// </para>
    /// <para>
    /// <b>失败为什么也要回滚</b>（#80.8 同一口径）：端口返回 <c>Ok == false</c> 只是"它自己没确认达成"，
    /// 不代表屏幕没被改动。此时立刻按 pending 恢复旧模式，是唯一能保证用户不会停在
    /// "既不是旧分辨率、也不是 1080p"的形态上的动作；回滚同时清掉 pending，
    /// 否则一次失败的设置会让后续所有显示操作被 <see cref="DisplayCode.PendingUnresolved"/> 挡到
    /// <c>deadlineUtc</c> 过期。
    /// </para>
    /// </remarks>
    public Task<DisplayOperationResult> ApplyNativeResolutionWithPendingAsync(DisplayTarget? pinnedTarget = null) =>
        GuardAsync("ApplyNativeResolutionWithPendingAsync", () => ApplyNativeResolutionWithPendingCore(pinnedTarget));

    private Task<DisplayOperationResult> ApplyNativeResolutionWithPendingCore(DisplayTarget? pinnedTarget)
    {
        var started = _time.GetTimestamp();

        // 第一个判断：远程会话（#81.3，与既有 F1 / F3 同一条前置、同一个理由）。
        if (_isRemoteSession())
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.RemoteSession, "远程会话不设置分辨率（会写机器级显示库且退出不还原）"),
                ActionApplyModePending,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // S1：看门狗存活确认（#80.1）。这条链的全部价值在于"改黑了还有人能退回去"——
        // 看门狗不在场时写 pending 只是一份没人读的遗嘱，等于在可能黑屏的动作上关掉安全网。
        if (!_platform.IsWatchdogAlive())
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.WatchdogNotAlive,
                    "DisplayWatchdog 未存活，禁止设置分辨率（改黑后无人回滚）"),
                ActionApplyModePending,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var state = _platform.ReadState();

        // 目标解析与既有 F1 同源（#73.2）：否则"改了分辨率的屏"与"全屏所在的屏"可能不是同一块。
        var resolution = BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession: false);
        var target = pinnedTarget is null ? resolution.Target : PinToActive(state, pinnedTarget);
        var evidence = new List<string>
        {
            $"degraded={(resolution.Degraded ? "true" : "false")}",
        };

        if (pinnedTarget is not null)
        {
            evidence.Add($"target-pinned={(target is null ? "inactive" : "true")}");
        }

        if (target is null)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.NoActiveDisplay,
                    "没有活动显示器，无法设置分辨率",
                    evidence.ToArray()),
                ActionApplyModePending,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        if (target.CurrentMode is { Width: NativeWidth, Height: NativeHeight })
        {
            evidence.Add($"target={target.GdiDeviceName}");
            evidence.Add("decision=no-op（已在 1920×1080）");

            // 刻意不读 pending、不写 pending：本次没有动硬件，不存在"两个变更并发"的问题，
            // 写一份 pending 反而会让覆盖层在"其实什么都没改"的情况下弹出来。
            return Finish(
                DisplayOperationResult.Success("已在 1920×1080", evidence.ToArray()),
                ActionApplyModePending,
                target,
                target.CurrentMode?.ToString(),
                touchDevices: null,
                rollback: false,
                started);
        }

        // 已有 pending → 不并发改。单文件 pending 是"另一个显示变更还没结算"的唯一凭证：
        // 此时再写一份会覆盖掉它的回滚依据（拓扑或模式），看门狗到点后恢复的就不是用户原来的配置。
        var pending = _platform.ReadPending();
        if (pending is not null)
        {
            evidence.Add("pending=busy");
            evidence.Add($"pending-kind={pending.Kind}");
            evidence.Add($"phase={pending.Phase}");

            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.PendingUnresolved,
                    "另一个显示变更尚未结算（pending 存在），本次不并发修改分辨率",
                    evidence.ToArray()),
                ActionApplyModePending,
                target,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // S4a：快照先写成（§4.7 第 7 条）。写不成就不许动硬件——没有快照的回滚等于没有回滚。
        var captured = _platform.CaptureBackup();
        evidence.Add($"capture={captured.Code}");
        evidence.AddRange(captured.Evidence);

        if (!captured.Ok)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    captured.Code,
                    $"显示配置快照写入失败（{captured.Code}），已中止（分辨率未改动）",
                    evidence.ToArray()),
                ActionApplyModePending,
                target,
                $"{NativeWidth}x{NativeHeight}",
                touchDevices: null,
                rollback: false,
                started);
        }

        evidence.Add($"target={target.GdiDeviceName}");
        evidence.Add($"requested={NativeWidth}x{NativeHeight}");
        evidence.Add($"before={target.CurrentMode?.ToString() ?? "unknown"}");

        // S4b + S5：端口在<b>写硬件之前</b>落盘模式 pending，成功判定只认它内部的读回（#74.3）。
        // 服务层不直接写 pending：pending 的归属（谁写、阶段怎么更新）必须只有一处，
        // 否则 UI 的 stage 与文件的 stage 会在"截屏取证"时互相矛盾。
        var applied = _platform.SetModeWithPending(target, NativeWidth, NativeHeight);
        evidence.AddRange(applied.Evidence);

        if (!applied.Ok)
        {
            // SDS #80.8：端口自身失败也回滚。回滚用 pending 里那份"改之前的宽高"，
            // 不用 display-backup —— 那次变更只动了模式，退整套拓扑会把用户的布局一起拆掉。
            var rolledBack = _platform.RestorePendingMode();
            evidence.Add($"rollback={rolledBack.Code}");
            evidence.AddRange(rolledBack.Evidence);

            var message = rolledBack.Ok
                ? $"{applied.Message}；已恢复改之前的分辨率"
                : $"{applied.Message}；恢复旧分辨率失败（{rolledBack.Code}），超时后由 DisplayWatchdog 再试";

            return Finish(
                DisplayOperationResult.Failure(applied.Code, message, evidence.ToArray()),
                ActionApplyModePending,
                target,
                $"{NativeWidth}x{NativeHeight}",
                touchDevices: null,
                rollback: rolledBack.Ok,
                started);
        }

        evidence.Add($"{ConfirmCountdownSeconds}s-confirm=required（超时按 pending 恢复旧模式）");

        return Finish(
            DisplayOperationResult.Success(
                $"已切换到 {NativeWidth}×{NativeHeight}（{ConfirmCountdownSeconds} s 内未确认将自动回滚）",
                evidence.ToArray()),
            ActionApplyModePending,
            target,
            $"{NativeWidth}x{NativeHeight}",
            touchDevices: null,
            rollback: false,
            started);
    }

    /// <summary>按 pending 里记录的旧模式把该目标屏恢复回去（B3b-1；UI 的「立即恢复」入口）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么不是 <see cref="RestoreLastConfigAsync"/></b>：那个入口按 display-backup 整套还原
    /// （拓扑、位置、触控一起退）。"改分辨率超时"要退的只有那一个模式——用整套快照回滚会让用户
    /// 刚摆好的扩展布局消失，而他只是没在 15 s 内点「保持」。
    /// </para>
    /// <para>
    /// <b>为什么拓扑 pending 在这里一律不动</b>：两种 pending 的回滚依据不同（paths/modes vs 旧模式）。
    /// 拿模式路径去处理拓扑 pending 会"回滚一个不存在的模式"，拿拓扑路径去处理模式 pending
    /// 会拆掉用户没动过的布局。判据只有 <see cref="PendingTopology.Kind"/> 一个，
    /// 这里返回 <see cref="DisplayCode.PendingUnresolved"/> 是为了让调用方（UI 的覆盖层）
    /// 知道"那份 pending 不是我的，交给拓扑恢复路径"。
    /// </para>
    /// <para>
    /// 看门狗超时调用的是端口的 <c>RestorePendingMode</c>（它不经过本类，理由见 DisplayWatchdog），
    /// 两条路径落到同一个端口方法上，判定与落盘完全同源。
    /// </para>
    /// </remarks>
    public Task<DisplayOperationResult> RestorePendingModeAsync() =>
        GuardAsync("RestorePendingModeAsync", RestorePendingModeAsyncCore);

    private Task<DisplayOperationResult> RestorePendingModeAsyncCore()
    {
        var started = _time.GetTimestamp();
        var pending = _platform.ReadPending();

        if (pending is null)
        {
            return Finish(
                DisplayOperationResult.Success("无残留的模式 pending（无需恢复）", "pending=none"),
                ActionRestorePendingMode,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var evidence = new List<string>
        {
            $"kind={pending.Kind}",
            $"phase={pending.Phase}",
            $"deadlineUtc={pending.DeadlineUtc:O}",
        };

        if (pending.Kind != PendingKind.Mode)
        {
            evidence.Add("pending=topology（拓扑 pending 不由分辨率回滚路径处理）");

            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.PendingUnresolved,
                    "残留 pending 属于拓扑变更，请走拓扑恢复路径",
                    evidence.ToArray()),
                ActionRestorePendingMode,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var modeTarget = pending.ModeTarget;
        if (modeTarget is { } described)
        {
            evidence.Add($"modeTarget={described}");
        }

        var restored = _platform.RestorePendingMode();
        evidence.Add($"restore={restored.Code}");
        evidence.AddRange(restored.Evidence);

        // 目标屏按 GDI 名在本次读回里找：日志的 targets 字段要能指到那块屏，
        // 找不到（屏已拔掉）时留空，不编造一个身份。
        var target = modeTarget is { } wanted
            ? FindActiveTarget(_platform.ReadState(), wanted.GdiDeviceName)
            : null;

        var result = restored.Ok
            ? DisplayOperationResult.Success(
                modeTarget is { } done ? $"已恢复 {done.Width}×{done.Height}" : "已按 pending 恢复旧模式",
                evidence.ToArray())
            : restored with { Evidence = evidence };

        // 本动作按定义就是一次回滚（与 RestoreLastConfigAsync 同一口径）。
        return Finish(result, ActionRestorePendingMode, target, modeTarget?.ToString(), touchDevices: null, rollback: true, started);
    }

    /// <summary>把"钉住的目标屏"换成<b>本次读回里那份</b>活动视图；不在活动集合里返回 <c>null</c>。</summary>
    /// <remarks>
    /// <b>为什么不直接用调用方传进来的对象</b>：它可能来自几秒前的另一次读回（设置页 5 s 复核节拍），
    /// 而拓扑刚刚被别处改过。<c>SetMode</c> 需要的是"此刻这块屏"的当前模式（幂等判定靠它），
    /// 拿一份过期快照会让"已在 1920×1080"的判定失效，每次点击都真的写一次显示库。
    /// 按 GDI 名做身份（与 <see cref="FindActiveTarget"/> 同一口径），找不到就是不活动。
    /// </remarks>
    private static DisplayTarget? PinToActive(DisplayState state, DisplayTarget pinned) =>
        FindActiveTarget(state, pinned.GdiDeviceName);

    /// <summary>
    /// F2：把<b>物理 HID</b>触控设备绑定到自带显示器（#76–#78），已全绑则零调用。
    /// </summary>
    /// <param name="explicitSelection">
    /// 用户在设置页<b>逐设备勾选</b>的集合（#78.3 / MX-C9）。<c>null</c> = 默认集合（仅物理 HID）。
    /// <para>
    /// 显式集合<b>可以</b>含虚拟/远程数字化仪（MX-C9 就是要对 <c>monitor == 0</c> 的设备显式写入），
    /// 因此这里<b>不</b>把它过滤成物理 HID；但每一台非物理设备都会在证据里单列一行，
    /// 让"这次绑定包含远程输入"这件事事后可查——远程操作时手指与光标错位，唯一的线索就是这条日志。
    /// </para>
    /// <para>
    /// 选了但<b>不在当前枚举</b>里的设备一律剔除并写证据：设备路径是身份，枚举不到就无法取句柄
    /// （#77.4 要求调用前现取），拿一个陈旧的路径去调裸 syscall 只会得到无效句柄。
    /// </para>
    /// </param>
    public Task<DisplayOperationResult> BindTouchToBuiltInAsync(
        IReadOnlyList<TouchDeviceView>? explicitSelection = null) =>
        GuardAsync("BindTouchToBuiltInAsync", () => BindTouchToBuiltInCore(explicitSelection));

    /// <summary>Core 实现（X1 审核 P1-1 的异常收敛由公共壳负责）。</summary>
    private Task<DisplayOperationResult> BindTouchToBuiltInCore(
        IReadOnlyList<TouchDeviceView>? explicitSelection = null)
    {
        if (!SupportsTouchMapping)
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.PlatformUnavailable, "仅支持 G-FLIP 触控映射"));
        if (_isRemoteSession())
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.RemoteSession, "请在本机操作触控映射"));
        var started = _time.GetTimestamp();
        var state = _platform.ReadState();

        // 前置四码的顺序按 #81.1 的列举顺序：NoBuiltIn → NoTouchDevice → BuiltInInactive →（API 缺失由端口给）。
        // 先判"有没有那块屏"：没有目标时讨论设备清单没有意义。
        var builtIn = GFlipTouch.Target(state);
        if (builtIn is null)
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "未识别到自带显示器，无法确定绑定目标"),
                ActionBindTouch,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var devices = DevicesOf(_platform.ReadTouchBindings());

        // #76.5 / P1-10：绑定状态一律由纯函数 Match <b>现算</b>，不读端口视图里的 MappedGdiName。
        // 两套判据并存时，"端口说已绑、设备其实未映射"这种形态会让幂等判定直接返回成功——
        // 用户看到"已绑定"，手指却没有反应（370 实测未映射设备的矩形与整屏完全相等，
        // 任何"看起来对"的捷径都会踩在这里）。
        var matched = TouchBindingMatcher.Match(devices, state.AllTargets);
        var deviceLines = DescribeBindings(matched, builtIn);

        var notes = new List<string>();
        var selection = BuildSelection(explicitSelection, devices, notes);

        if (selection.Count == 0)
        {
            var evidence = new List<string>(deviceLines);
            evidence.AddRange(notes);

            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.NoTouchDevice,
                    explicitSelection is null
                        ? "没有物理 HID 触控设备（远程会话里只有虚拟数字化仪）"
                        : "显式勾选的设备都不在当前枚举里",
                    evidence.ToArray()),
                ActionBindTouch,
                builtIn,
                mode: null,
                touchDevices: ProductNames(matched),
                rollback: false,
                started);
        }

        if (!builtIn.IsActive)
        {
            var evidence = new List<string>(deviceLines);
            evidence.AddRange(notes);

            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.BuiltInInactive,
                    "自带显示器当前不活动（「仅外接」态），先开屏再绑定",
                    evidence.ToArray()),
                ActionBindTouch,
                builtIn,
                mode: null,
                touchDevices: ProductNames(matched),
                rollback: false,
                started);
        }

        if (TouchBindingMatcher.AllBound(matched, builtIn, selection))
        {
            // 幂等（#77.9）：全部已绑就零调用。重复点按钮不该重复调裸 syscall——
            // 那条调用没有 BOOL 归一化，重试的副作用不明（#77.5）。
            var evidence = new List<string> { $"decision=no-op（已全部绑定，devices={selection.Count}）" };
            evidence.AddRange(deviceLines);
            evidence.AddRange(notes);

            return Finish(
                DisplayOperationResult.Success("物理触控已全部绑定到自带显示器", evidence.ToArray()),
                ActionBindTouch,
                builtIn,
                mode: null,
                touchDevices: ProductNames(matched),
                rollback: false,
                started);
        }

        // 设备子集必须显式传（§4.7 第 6 条）：实现层不得自行"补全成全部 TOUCH"。
        var applied = _platform.BindTouchTo(builtIn, selection);

        // 再读一遍只为把每台设备的最终状态如实列进证据（#77.8 不得谎报部分成功）。
        var afterMatched = TouchBindingMatcher.Match(DevicesOf(_platform.ReadTouchBindings()), state.AllTargets);
        var afterOk = TouchBindingMatcher.AllBound(afterMatched, builtIn, selection);

        var resultEvidence = new List<string>
        {
            $"target={builtIn.GdiDeviceName}",
            $"devices={selection.Count}",
        };
        resultEvidence.AddRange(notes);
        resultEvidence.AddRange(applied.Evidence);
        resultEvidence.AddRange(DescribeBindings(afterMatched, builtIn));

        // 最终结果 = 端口 Ok ∧ 读回成立（P2-14）。只认其中一个，就会出现"端口说绑好了、
        // 读回仍写着 ✗"却报成功——那是把两套判据的分歧直接交给用户去发现。
        if (!applied.Ok)
        {
            // 端口码原样透出（#81.2 应用层不二次映射）：TouchMappingApiMissing 之类的信息
            // 一旦被改写成 ReadbackMismatch，用户与支持都无法判断是"API 缺失"还是"绑了没生效"。
            return Finish(
                applied with
                {
                    Message = $"触控绑定失败：{applied.Message}",
                    Evidence = resultEvidence,
                },
                ActionBindTouch,
                builtIn,
                mode: null,
                ProductNames(afterMatched),
                rollback: false,
                started);
        }

        if (!afterOk)
        {
            resultEvidence.Add($"mismatch=applied.Ok=true 但读回仍有设备未绑到 {builtIn.GdiDeviceName}");

            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.ReadbackMismatch,
                    "端口报成功，但读回仍有触控设备未绑到自带显示器",
                    resultEvidence.ToArray()),
                ActionBindTouch,
                builtIn,
                mode: null,
                ProductNames(afterMatched),
                rollback: false,
                started);
        }

        return Finish(
            DisplayOperationResult.Success("物理触控已绑定到自带显示器", resultEvidence.ToArray()),
            ActionBindTouch,
            builtIn,
            mode: null,
            ProductNames(afterMatched),
            rollback: false,
            started);
    }

    /// <summary>
    /// 触控<b>自动</b>重绑的 quiet 内层（B1.5-d §3.2 P2-6）：不写 <c>bind-touch</c> 操作日志，
    /// 返回绑定子结果，由宿主动作拼进自己的证据串与结果码。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么要抽出来</b>：手动按钮与自动重绑共享同一套"枚举 → 默认集合 → 写映射 → 读回"
    /// 判定链（P1-10 的 Match 口径、#77.8 的不谎报），但两者对日志与结果码的需求完全不同——
    /// 自动重绑嵌在宿主动作（扩展/开屏/换主屏）里，若自己写一行 <c>bind-touch</c> 日志，
    /// "一次用户操作产生两条动作日志"会让统计失真；若不返回子结果，宿主又无法把
    /// "拓扑成了但触控没绑上"如实呈现（§3.2 的部分成功形态）。
    /// </para>
    /// <para>
    /// <b>适用规则由本函数自判</b>（§3.2）：仅当<b>此刻</b>内置屏活动才动手；
    /// 读回显示已全部绑上时 no-op（宿主链路里 Windows 可能已保留映射，重复写裸 syscall 的
    /// 副作用不明，#77.5）。宿主不必预先判断内置活动态。
    /// </para>
    /// </remarks>
    internal TouchRebindOutcome BindTouchToBuiltInQuiet(DisplayTarget? expected = null, int request = 0)
    {
        if (!AutoMapTouch)
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "mapping-disabled", []);
        var state = _platform.ReadState();

        var builtIn = GFlipTouch.Target(state);
        if (expected is not null && !GFlipTouch.SameTarget(builtIn, expected))
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "target-changed", []);
        if (builtIn is null || !builtIn.IsActive)
        {
            // 内置屏不活动 = "开屏才需要重绑"的 R-3 反面：此时没有任何可绑的目标，
            // 也不是失败（关屏路径本来就不该绑，R-3 钉死测试依赖这一行为）。
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "built-in-inactive", Array.Empty<TouchBindingView>());
        }

        var devices = DevicesOf(_platform.ReadTouchBindings());
        var matched = TouchBindingMatcher.Match(devices, state.AllTargets);
        var selection = SelectDefaultDevices(devices);

        if (selection.Count > 1)
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "ambiguous-touch", matched);

        if (selection.Count == 0)
        {
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "no-touch-device", matched);
        }

        if (TouchBindingMatcher.AllBound(matched, builtIn, selection))
        {
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "already-bound", matched);
        }

        if (expected is not null && (request != Volatile.Read(ref _panelRequest) || !AutoMapTouch ||
            !GFlipTouch.SameTarget(GFlipTouch.Target(_platform.ReadState()), expected)))
            return new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "target-changed", []);
        var applied = _platform.BindTouchTo(builtIn, selection);

        // 再读一遍只为如实呈现每台设备的最终状态（#77.8 不得谎报部分成功）。
        var afterMatched = TouchBindingMatcher.Match(DevicesOf(_platform.ReadTouchBindings()), state.AllTargets);

        if (!applied.Ok)
        {
            // 端口码原样透出（#81.2）：TouchMappingApiMissing 之类的信息一旦被改写，
            // 用户与支持都无法判断是"API 缺失"还是"绑了没生效"。
            return new TouchRebindOutcome(TouchRebindStatus.Failed, applied.Code, applied.Message, afterMatched);
        }

        if (!TouchBindingMatcher.AllBound(afterMatched, builtIn, selection))
        {
            // 端口 Ok 但读回不符（P2-14 的合取）。
            return new TouchRebindOutcome(
                TouchRebindStatus.Failed,
                DisplayCode.ReadbackMismatch,
                "端口报成功，但读回仍有设备未绑到内置屏",
                afterMatched);
        }

        return new TouchRebindOutcome(TouchRebindStatus.Ok, DisplayCode.Ok, string.Empty, afterMatched);
    }

    /// <summary>F3：一键开关自带显示器（双态）。小屏活动 → 切「仅外接」；小屏不活动 → 切「仅内置」。</summary>
    /// <remarks>
    /// <para>
    /// <b>执行序列</b>（#80.0 的子集，严格按 S1 → S3 → S4a → S4b → S5 → S6 → S10 → S13）：
    /// 看门狗确认 → 事前拒绝 → 写快照 → 算预期 targetId → <c>ShowOnly*</c> → 读回校验 →
    /// 触控下游 → 操作日志。S2（残留 pending）与 S8/S9（倒计时与提交）由 UI 在启动/确认时
    /// 调 <see cref="TryResolvePendingAsync"/> 与 <see cref="CommitPendingAsync"/>；
    /// S7（窗口迁移 + 覆盖层）属于 UI。
    /// </para>
    /// <para>
    /// <b>S1 与 S3 之间还有一道 pending 互斥</b>：已有未结算的 pending 时直接拒绝。
    /// 本动作的 S4a 会写新快照、<c>ShowOnly*</c> 会写新 pending，两者都会顶掉上一份——
    /// 若上一份是<b>模式 pending</b>，15 s 到点的分辨率回滚就再也找不到"改之前是哪个模式"了。
    /// 这与 EnsureExtended / ApplyLayout / SetPrimary 的既有前置同一条判据，只是那三处的守卫
    /// 早就在（它们各自也要写 pending），而 Toggle 之前被漏掉了。
    /// </para>
    /// <para>
    /// <b>为什么 S1 必须在最前</b>：看门狗是"切坏了还有人能把配置恢复回来"的唯一保证。
    /// 它不在场时做拓扑切换，等于在一次可能把屏幕切黑的动作上同时关掉安全网。
    /// </para>
    /// <para>
    /// <b>为什么 S5 之后失败一律回滚，连端口自身失败也回滚</b>（SDS #80.8 新版）：
    /// 端口返回 <c>Ok == false</c> 只是"它<b>自己</b>没有确认达成"，不是"配置没有生效"。
    /// <c>SetDisplayConfig</c> 完全可能已经把一部分 path 提交下去，再在读回或落库阶段失败
    /// （<c>87</c>/<c>31</c> 都可能出现在提交之后）；此时若不回滚，用户会停在一套
    /// <b>既不是旧配置、也不是新配置</b>的半成品拓扑上——而 S8 的倒计时根本还没开始，
    /// 看门狗的兜底也读不到 pending（本实现把 pending 的写入留给 S4a 之后）。
    /// "先假设它已经动了拓扑"是这里唯一安全的假设：回滚在配置未变时是幂等的空动作，
    /// 不回滚在半改状态下则是用户只能靠逃生口自救。
    /// </para>
    /// <para>
    /// <b>S4 之前（S1/S3）的拒绝不回滚</b>：那时还<b>没有</b>动过拓扑，用旧快照覆盖当前配置
    /// 会让屏幕白抖一次，且旧快照可能比当前配置更旧（用户刚在系统设置里改过）。
    /// </para>
    /// <para>
    /// <b>失败不回滚拓扑的那一段（S10）</b>：#80.0 明确 S10–S12 是拓扑结果的<b>下游</b>。
    /// 触控绑定失败时把刚切好的拓扑回滚，会让用户的屏幕再黑一次，而问题（触控映射）根本没被解决。
    /// </para>
    /// </remarks>
        /// <summary>公共入口：经 <see cref="GuardAsync"/> 收敛端口意外异常（X1 审核 P1-1）。</summary>
    public Task<DisplayOperationResult> ToggleBuiltInDisplayAsync() =>
        GuardAsync("ToggleBuiltInDisplayAsync", () => SetTopologyCore(wantExternalOnlyOverride: null));

    /// <summary>显式切到「仅内置」（关掉外接屏，控制中心留在小屏）。</summary>
    /// <remarks>
    /// <b>为什么不能只靠 <see cref="ToggleBuiltInDisplayAsync"/></b>（SDS §5.9 三选一）：
    /// 双态开关的语义是"当前状态的反面"——扩展态下（两块都亮）它只会给出「仅外接」，
    /// 而设置页要的是一个<b>明确的目标</b>：用户点「仅内置」就是要关外接，与此刻亮着几块屏无关。
    /// 同一个 Core，只把"方向"从推导改成入参，其余前置/回滚/读回/触控口径完全共享。
    /// </remarks>
    public Task<DisplayOperationResult> ShowOnlyInternalAsync() =>
        GuardAsync("ShowOnlyInternalAsync", () => SetTopologyCore(wantExternalOnlyOverride: false));

    /// <summary>显式切到「仅外接」（关掉自带屏）。失败语义与双态开关一致（S3②③ 前置 + 回滚）。</summary>
    public Task<DisplayOperationResult> ShowOnlyExternalAsync() =>
        GuardAsync("ShowOnlyExternalAsync", () => SetTopologyCore(wantExternalOnlyOverride: true));

    /// <summary>
    /// 拓扑切换的唯一实现。
    /// </summary>
    /// <param name="wantExternalOnlyOverride">
    /// <c>null</c> = 按当前内置屏活动态推导（双态开关的 AT-13 语义）；
    /// <c>true</c>/<c>false</c> = 调用方已明确方向（设置页三选一）。
    /// </param>
private Task<DisplayOperationResult> SetTopologyCore(bool? wantExternalOnlyOverride, DisplayTarget? expectedPanel = null)
    {
        var started = _time.GetTimestamp();

        // 第一个判断：远程会话（#81.3）。先于 S1——远程会话里既不该切拓扑，也不该因为
        // "看门狗没起"给出一句误导性的错误码（远程会话根本不跑这套兜底）。
        if (_isRemoteSession())
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.RemoteSession, "远程会话不切换显示拓扑"),
                ActionToggle,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // S1：看门狗存活确认（#80.1）。
        if (!_platform.IsWatchdogAlive())
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.WatchdogNotAlive,
                    "DisplayWatchdog 未存活，禁止切换显示拓扑（切坏后无人回滚）"),
                ActionToggle,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // S2（互斥面，B3b-1）：已有 pending → 不并发改拓扑。pending 是"上一次变更还没结算"的
        // 唯一凭证，跨文件覆盖它的代价是"那次变更的回滚依据永久丢失"：模式 pending 被本动作写的
        // 拓扑 pending 顶掉之后，15 s 到点也找不到"改之前是 1920×1080 以外的哪个模式"。
        // 与 EnsureExtended / ApplyLayout / SetPrimary 同一条前置；读状态之前就拒，零副作用。
        var pending = _platform.ReadPending();
        if (pending is not null)
        {
            var pendingReason = pending.Kind == PendingKind.Mode
                ? "上一个分辨率变更尚未结算（pending 存在），本次不切换拓扑"
                : "另一个拓扑变更尚未结算（pending 存在），本次不切换拓扑";

            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.PendingUnresolved,
                    pendingReason,
                    "pending=busy",
                    $"pending-kind={pending.Kind}",
                    $"phase={pending.Phase}"),
                ActionToggle,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var before = _platform.ReadState();
        var builtIn = BuiltInDisplayResolver.Resolve(before);
        if (expectedPanel is not null && (before.Topology != TopologyKind.Extended ||
            !GFlipTouch.SameTarget(GFlipTouch.Target(before), expectedPanel) ||
            !GFlipTouch.SameTarget(builtIn, expectedPanel)))
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "小屏连接已变化"));
        if (builtIn is null)
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "未识别到自带显示器，没有可切换的目标"),
                ActionToggle,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // 双态语义（AT-13）：小屏活动 = "仅外接"，小屏不活动 = "仅内置"。
        // 设置页的三选一把方向作为入参传进来（扩展态下"仅内置"不是当前状态的反面）。
        var wantExternalOnly = wantExternalOnlyOverride ?? builtIn.IsActive;
        var action = wantExternalOnly ? ActionShowOnlyExternal : ActionShowOnlyInternal;
        var mode = wantExternalOnly ? "only-external" : "only-internal";

        if (wantExternalOnly)
        {
            // S3②：关掉内置屏后若只剩虚拟/远程屏，用户会失去可见画面
            // （虚拟屏不是"看得见的屏"，把画面切上去等于黑屏）。
            if (!before.HasPhysicalExternal && before.HasVirtualExternal)
            {
                return Finish(
                    DisplayOperationResult.Failure(
                        DisplayCode.BlockedByVirtualOnly,
                        "当前外接屏只有虚拟/远程屏，关闭自带屏会让用户失去可见画面"),
                    action,
                    builtIn,
                    mode,
                    touchDevices: null,
                    rollback: false,
                    started);
            }

            // S3③（本层可见的那一条）：没有物理外接 → 关屏即无屏。逃生口缺失（EscapeHatchMissing）
            // 由 UI 判定（它才知道热键与托盘两条通道的注册结果）。
            if (!before.HasPhysicalExternal)
            {
                return Finish(
                    DisplayOperationResult.Failure(DisplayCode.NoExternalDisplay, "没有物理外接显示器，关闭自带屏将无屏可用"),
                    action,
                    builtIn,
                    mode,
                    touchDevices: null,
                    rollback: false,
                    started);
            }
        }

        var evidence = new List<string>
        {
            $"action={mode}",
            $"target={builtIn.GdiDeviceName}",
        };

        // S4a：快照必须先写成（§4.7 第 7 条）。写不成就不许进 S5——
        // 没有快照的回滚等于没有回滚，而这个动作会把用户的画面切走。
        var captured = _platform.CaptureBackup();
        evidence.Add($"capture={captured.Code}");
        evidence.AddRange(captured.Evidence);

        if (!captured.Ok)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    captured.Code,
                    $"显示配置快照写入失败（{captured.Code}），已中止切换（拓扑未改动）",
                    evidence.ToArray()),
                action,
                builtIn,
                mode,
                touchDevices: null,
                rollback: false,
                started);
        }

        // S4b：预期 targetId 必须在动手**之前**算（#79.7 / §4.7 第 8 条）。
        // 动手之后再问端口"你选了哪块"，答案永远和自己一致，校验等于不存在。
        var expectedTargetId = wantExternalOnly ? SelectExpectedExternalTargetId(before) : null;
        if (expectedTargetId is not null)
        {
            evidence.Add($"expectedTargetId={expectedTargetId}");
        }

        // S5：提交拓扑。expectedTargetId 由应用层按 #79.3 规则算出后传给端口回填。
        var applied = wantExternalOnly ? _platform.ShowOnlyExternal(expectedTargetId) : _platform.ShowOnlyInternal();
        evidence.AddRange(applied.Evidence);

        if (!applied.Ok)
        {
            // SDS #80.8：端口自身失败**也**回滚（理由见方法注释）。
            var rolledBack = RestoreAfterFailure(applied.Code, $"拓扑切换失败（{applied.Code}）", evidence);
            return Finish(rolledBack.Result, action, builtIn, mode, touchDevices: null, rollback: rolledBack.RollbackOk, started);
        }

        // S6：读回校验（#79.7）。端口 Ok 不算达成——只认活动集合与预期一致。
        var afterState = _platform.ReadState();
        evidence.Add($"readback={JoinDeviceNames(afterState.ActiveTargets)}");

        if (!ReadbackMatches(afterState, wantExternalOnly, expectedTargetId, out var mismatch))
        {
            evidence.Add($"mismatch={mismatch}");

            // 读回不符 → 立即回滚，不等倒计时（#80.8）。
            var rolledBack = RestoreAfterFailure(
                DisplayCode.ReadbackMismatch,
                $"拓扑读回与预期不符（{mismatch}）",
                evidence);

            return Finish(rolledBack.Result, action, builtIn, mode, touchDevices: null, rollback: rolledBack.RollbackOk, started);
        }

        // S10：触控绑定的下游处理。
        var devicesBefore = CanMapTouch ? DevicesOf(_platform.ReadTouchBindings()) : [];

        if (wantExternalOnly)
        {
            // R-3：关内置屏**不改绑**（MX-C6 的判据就是"日志零 BindTouchTo"）。
            // 理由：绑定目标（自带屏）此刻已不在活动拓扑里，改写映射既无意义，
            // 又会毁掉"开屏后按原样恢复"的参照；这里只重读并如实记录。
            // 重读同样走 Match（P1-10），否则这里的 ✓/✗ 与设置页会是两套判据。
            var matched = TouchBindingMatcher.Match(devicesBefore, afterState.AllTargets);
            evidence.Add("touchBind=skipped（R-3 关屏不改绑）");
            evidence.AddRange(DescribeBindings(matched, builtIn));

            return Finish(
                DisplayOperationResult.Success("已切换为仅外接；触控绑定按 R-3 保持不变", evidence.ToArray()),
                action,
                builtIn,
                mode,
                ProductNames(matched),
                rollback: false,
                started);
        }

        // 开屏：S10 必须重建绑定（#80.0「仅当小屏活动」；B1.5-d §3.2 改走 quiet 重绑）。
        // 这里**不**套用 #77.9 的幂等短路：拓扑刚变过，Windows 可能已经把映射重置了——
        // quiet 内层现读现判，读回显示未绑才会真的写一次（写不写由读回决定，不由调用方猜）。
        var rebind = BindTouchToBuiltInQuiet();
        evidence.Add(rebind.ToEvidenceLine());
        evidence.AddRange(DescribeBindings(rebind.Bindings, builtIn));

        if (rebind.Status == TouchRebindStatus.Failed)
        {
            // 部分成功形态（B1.5-d §3.2 P2-5，与旧"触控失败=整体失败"分支统一）：
            // 拓扑目标已达成，回滚只会让屏幕再黑一次而触控问题依旧（#80.0 S10 下游不回滚）。
            // Ok=true + TouchRebindFailed 让状态条给黄色警告，证据行可取证。
            return Finish(
                new DisplayOperationResult(
                    true,
                    DisplayCode.TouchRebindFailed,
                    "已切换为仅内置，但触控自动重绑失败（" + rebind.Code + "）",
                    evidence.ToArray()),
                action,
                builtIn,
                mode,
                ProductNames(rebind.Bindings),
                rollback: false,
                started);
        }

        var summary = rebind.Status == TouchRebindStatus.Ok
            ? "已切换为仅内置，触控已重绑到自带显示器"
            : "已切换为仅内置（触控无需重绑：" + rebind.Reason + "）";

        return Finish(
            DisplayOperationResult.Success(summary, evidence.ToArray()),
            action,
            builtIn,
            mode,
            ProductNames(rebind.Bindings),
            rollback: false,
            started);
    }

    /// <summary>锁定模式：把「内置 + 外接」摆成扩展（SDS §5.2 两段式）。</summary>
    /// <param name="layout">内置屏相对外接屏的位置（只影响阶段 B 算出来的坐标）。</param>
    /// <remarks>
    /// <para>
    /// <b>为什么分两段</b>：<c>TOPOLOGY_EXTEND</c> 只保证"两块屏都亮"，不保证谁在 (0,0)。
    /// 而本模块后面所有几何（全屏摆放、净空、窗口化居中）都以"主屏在 (0,0)"算过
    /// （B1.5-d §3.5：主屏可任一屏，原点跟着主屏走），锚一旦不在原点，
    /// 整套坐标就都偏了一块屏（SDS §5.3 第 2 条的泛化）。所以阶段 A 点亮后必须<b>读回</b>，
    /// 按实际坐标再摆一次。
    /// </para>
    /// <para>
    /// <b>为什么落库只在最后</b>：阶段 A 与阶段 B 的 Exact/AllowChanges 都<b>不</b>带
    /// <c>SAVE_TO_DATABASE</c>。中途落库等于把"位置还没校验"的配置写进机器级显示库，
    /// 用户重启后看到的是半成品，而回滚也回不到他原来的配置。
    /// </para>
    /// <para>
    /// <b>为什么这里不判看门狗</b>：本动作在 pending 事务内完成并立即提交（§5.8），
    /// 兜底由 pending 的 deadline 与看门狗负责；S1 的存活前置属于 Toggle 那条交互链。
    /// </para>
    /// </remarks>
    public Task<DisplayOperationResult> EnsureExtendedAsync(ExtendedLayout layout) =>
        GuardAsync("EnsureExtendedAsync", () => EnsureExtendedCore(layout, null));

    /// <summary>
    /// 扩展态下按<b>具体偏移</b>重摆（B1.5-d §3.5 第 6 条 / §3.3 持久化管线）：
    /// <paramref name="offset"/> 是内置屏相对<b>主屏</b>的桌面偏移（物理像素，可为负）。
    /// </summary>
    /// <remarks>
    /// <b>为什么保留旧签名</b>：三个既有调用点（启动扩展 / 设置页两处）仍然表达"左/右"意图；
    /// 持久化管线（ui-prefs 的 <c>display.layout.offset</c>）则喂具体偏移。两条入口共享同一条
    /// <see cref="EnsureExtendedCore"/> 链，预设只在换算成 offset 之后参与规划。
    /// </remarks>
    public Task<DisplayOperationResult> EnsureExtendedAsync(LayoutOffset offset) =>
        GuardAsync("EnsureExtendedAsync", () => EnsureExtendedCore(null, offset));

    public Task<DisplayOperationResult> EnsurePanelExtendedAsync(ExtendedLayout layout, PanelLayoutMemory memory) =>
        GuardAsync(nameof(EnsurePanelExtendedAsync), () => EnsureExtendedCore(layout, null, memory: memory));

    private Task<DisplayOperationResult> EnsureExtendedCore(ExtendedLayout? preset, LayoutOffset? offset, bool requirePanel = false,
        PanelPlacement? placement = null, Action<DisplayTarget>? resolved = null, PanelLayoutMemory? memory = null)
    {
        var started = _time.GetTimestamp();

        // 相对位置意图的记档（offset / preset）延后到锚解析之后（见摆位意图解析段）：
        // 内置屏持主屏标志与否只有读回才知道，在不知道锚的情况下把 offset 记档，
        // 会把一个"主屏相对自身"的无意义值留给重放（审核 P2-2 的根源）。
        // 失败也记的原则不变：锚解析之后的失败路径照样先记档再回滚。

        // 第一个判断：远程会话（#81.3，与 ApplyNativeResolutionAsync / Toggle 同一条前置）。
        // RDP 的虚拟屏不是"内置 + 外接"，在这里改拓扑只会写机器级显示库且退出不还原。
        if (_isRemoteSession())
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.RemoteSession, "远程会话不切换显示拓扑"),
                ActionEnsureExtended,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // S1：看门狗存活确认（#80.1，与 Toggle 同一条）。
        // 扩展同样会写 pending、同样把"失败后自动回滚"兜底交给看门狗：
        // 看门狗不在时改拓扑，等于改坏了没人管。
        if (!_platform.IsWatchdogAlive())
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.WatchdogNotAlive,
                    "DisplayWatchdog 未存活，禁止切换显示拓扑（切坏后无人回滚）"),
                ActionEnsureExtended,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // 0. 必须真的有一块物理外接屏。
        //    没有这条前置时，装了 Splashtop/Parsec 之类虚拟显示器（IddCx）的机器上，
        //    "扩展"会把内置屏扩到一块虚拟屏上并落库——用户看到的是一次白闪，
        //    而显示库被改成了一份他不知道的布局。笔记本/开发机必踩。
        // 读状态本身不返回成败（失败时给空列表）：没有外接屏就直接拒，绝不改拓扑。
        var beforeState = _platform.ReadState();
        if (beforeState.PhysicalExternalTargets.Count == 0)
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoExternalDisplay, "未检测到外接显示器，无法扩展"),
                ActionEnsureExtended,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // 1. 已有 pending → 不并发改拓扑。pending 是"上一次变更还没结算"的唯一凭证，
        //    此时再切一次，看门狗到点后回滚的会是**第二次**改动的快照。
        var pending = _platform.ReadPending();
        if (pending is not null)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.PendingUnresolved,
                    "另一个拓扑变更尚未结算（pending 存在），本次不并发修改拓扑",
                    "pending=busy",
                    $"phase={pending.Phase}",
                    $"topology={pending.Topology}"),
                ActionEnsureExtended,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var evidence = new List<string>
        {
            preset is { } p ? $"layout={p}" : $"offset=({offset!.Value.X},{offset!.Value.Y})",
            "action=extended",
        };

        // 2. S4a：快照必须先写成（§4.7 第 7 条）。pending 由 platform 在写硬件之前内部落盘，
        //    服务层不直接写——两处都写会让 pending 的归属与阶段更新对不上。
        var captured = _platform.CaptureBackup();
        evidence.Add($"capture={captured.Code}");
        evidence.AddRange(captured.Evidence);

        if (!captured.Ok)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    captured.Code,
                    $"显示配置快照写入失败（{captured.Code}），已中止（拓扑未改动）",
                    evidence.ToArray()),
                ActionEnsureExtended,
                target: null,
                mode: "extended",
                touchDevices: null,
                rollback: false,
                started);
        }

        // 3. 阶段 A：点亮扩展。失败时拓扑可能已经被动过一半（SetDisplayConfig 没有原子性），
        //    所以必须回滚，不能"只是报个错"（与 Toggle 的回滚口径一致，#80.8）。
        var stageA = _platform.SetExtendedTopology();
        evidence.Add($"stageA={stageA.Code}");
        evidence.AddRange(stageA.Evidence);

        if (!stageA.Ok)
        {
            var rolledBack = RestoreAfterFailure(stageA.Code, $"扩展拓扑下发失败（{stageA.Code}）", evidence);
            return Finish(rolledBack.Result, ActionEnsureExtended, null, "extended", null, rolledBack.RollbackOk, started);
        }

        // 4. 读回：两块都活动、锚（=预期主屏）在 (0,0)。是则阶段 B 无事可做，直接进六条校验。
        var afterA = _platform.ReadState();
        evidence.Add($"readback={JoinDeviceNames(afterA.ActiveTargets)}");

        if (!TryResolveExtendedPair(afterA, out var builtIn, out var external, out var pairDetail) ||
            (requirePanel && !GFlipTouch.SameTarget(GFlipTouch.Target(afterA), builtIn)))
        {
            evidence.Add($"pair={pairDetail}");
            var rolledBack = RestoreAfterFailure(
                DisplayCode.ReadbackMismatch,
                $"扩展后读回缺少一块屏（{pairDetail}）",
                evidence);

            return Finish(rolledBack.Result, ActionEnsureExtended, null, "extended", null, rolledBack.RollbackOk, started);
        }

        evidence.Add($"builtIn={builtIn.GdiDeviceName}");
        evidence.Add($"external={external.GdiDeviceName}");

        // 锚（=预期主屏）：内置屏持 MONITORINFOF_PRIMARY 时锚就是内置屏（§3.5 第 3 条），
        // 否则落到外接屏（外接候选本身已按 IsPrimary → 原点顺序挑过）。
        var anchor = builtIn.IsPrimary ? builtIn : external;
        evidence.Add($"primary={anchor.GdiDeviceName}");

        // ── 摆位意图的解析（§3.5 第 6 条 + 审核 P2-2 / P3-5）──────────────────
        //
        // override 的对象随锚而定：
        // · 锚 = 外接屏（常见布局）：offset 入参按 API 契约对内置屏生效；
        //   预设经 TryConvertPreset 换算成内置屏的偏移。
        // · 锚 = 内置屏（内置屏持主屏标志，审核 P2-2）：预设换算对象是外接屏；而 offset 的
        //   "内置相对主屏"语义退化成"主屏相对自身的偏移"——非零值会让规划器把主屏挪离
        //   (0,0)，Windows 要么返回 87（回滚 → 白闪一次），要么静默归一化（摆了等于没摆）。
        //   因此<b>丢弃 override</b>，视为已就位：主屏恒在原点，其余屏按当前相对位形保持。
        //
        // 意图记档（审核 P3-5）：预设方向<b>无条件</b>记进 <see cref="_lastExtendedPreset"/>
        // （重放时按当时的锚重新换算）；具体偏移仅在锚 = 外接时记进 <see cref="_lastExtendedOffset"/>。
        // 记档在锚解析之后而不是入口：内置屏持主屏标志与否，只有读回才知道——
        // 在不知道锚的情况下把 offset 记档，会把一个无意义的值留给重放。
        var builtInIsAnchor = builtIn.IsPrimary;
        LayoutOffset? overrideOffset;
        resolved?.Invoke(builtIn);
        var resume = memory?.Resolve(afterA) ?? (requirePanel ? placement?.Resolve(afterA, builtIn, external) : null);
        // Windows may already have arranged several external displays during expansion.
        // A two-screen preset can overlap a third screen, so preserve a valid desktop.
        if (resume is null && afterA.ActiveTargets.Count > 2 && GFlipLayout.Read(afterA) is { } current &&
            current.Accepts(afterA, new(current.X, current.Y)))
            resume = new(current.X, current.Y);
        if (resume is { } actual)
        {
            preset = null;
            offset = actual;
            evidence.Add($"panel-resume=({actual.X},{actual.Y})");
        }
        var overrideGdi = builtIn.GdiDeviceName;
        if (preset is { } presetValue)
        {
            if (!ExtendedLayoutPlanner.TryConvertPreset(
                    presetValue,
                    builtInIsAnchor,
                    builtIn.Bounds,
                    external.Bounds,
                    out var converted,
                    out var convertError))
            {
                // 宽度读不到 → 与旧实现同一条拒绝路径：摆不了位只能按读回不符回滚。
                evidence.Add("preset=" + convertError);
                var rolledBack = RestoreAfterFailure(DisplayCode.ReadbackMismatch, "读不到屏宽，无法算扩展位置", evidence);
                return Finish(rolledBack.Result, ActionEnsureExtended, null, "extended", null, rolledBack.RollbackOk, started);
            }

            overrideGdi = builtInIsAnchor ? external.GdiDeviceName : builtIn.GdiDeviceName;
            overrideOffset = converted;
            evidence.Add($"preset={presetValue} offset=({converted.X},{converted.Y}) target={overrideGdi}");

            _lastExtendedPreset = presetValue;

            if (!builtInIsAnchor)
            {
                // 锚 = 外接时换算结果就是"内置相对主屏"的具体偏移，重放直接用它（最精确）。
                _lastExtendedOffset = converted;
            }
        }
        else if (offset is { } requested && !builtInIsAnchor)
        {
            overrideOffset = requested;
            _lastExtendedOffset = requested;
        }
        else
        {
            // 审核 P2-2：锚 = 内置屏时 offset 无意义，丢弃 override（不摆主屏）。
            if (offset is { })
            {
                evidence.Add("offset=dropped（内置屏即主屏，相对主屏的偏移无意义，视为已就位）");
            }

            overrideOffset = null;
        }

        // 阶段 B 的跳过条件按新语义泛化：锚已在 (0,0)、两块不重叠、且被 override 的屏
        // 已在期望位置。复制态下两块屏 Bounds 相同——只判锚在原点就会在六条校验的
        // 第 3 条上失败并回滚，明明摆一下就能修好（旧实现的同一条坑，随锚的泛化一起迁移）。
        // 最后一个条件是 offset 路径的必需品：锚在原点 ≠ 用户要的布局已经就位
        // （重放具体 offset 时，内置屏可能还停在旧的相对位置上，必须真的摆过去）。
        var overridePlaced = overrideOffset is not { } desired
            || (string.Equals(overrideGdi, builtIn.GdiDeviceName, StringComparison.OrdinalIgnoreCase)
                ? builtIn.Bounds.Left == desired.X && builtIn.Bounds.Top == desired.Y
                : external.Bounds.Left == desired.X && external.Bounds.Top == desired.Y);

        var alreadyArranged = anchor.Bounds.Left == 0
            && anchor.Bounds.Top == 0
            && !builtIn.Bounds.IntersectsWith(external.Bounds)
            && overridePlaced;

        var positions = new List<DisplayPositionTarget>(2);
        if (alreadyArranged)
        {
            // 已经摆好就别再动：Persist 会原样重放当前坐标（它仍要落库，阶段 A 刻意没落库）。
            evidence.Add($"stageB=skipped（{anchor.GdiDeviceName} 已在 (0,0) 且布局与请求一致）");
            foreach (var t in afterA.ActiveTargets)
                positions.Add(new DisplayPositionTarget(t.GdiDeviceName, t.Bounds.Left, t.Bounds.Top));
        }
        else if (overrideOffset is not { } planOffset)
        {
            // 审核 P2-2 的丢弃形态：无 override——锚 → (0,0)，其余屏按当前相对位形保持。
            // 锚已是主屏时它在真实 Windows 里恒在原点、其余屏本就贴合（alreadyArranged 通常
            // 已在此前拦截）；走到这里说明锚不在原点（伪态/极端驱动）或两块重叠——
            // 让规划器按"保持相对位形"重排一次仍是最接近用户意图的修复。
            var screens = CollectActiveScreens(afterA);

            if (!ExtendedLayoutPlanner.TryPlan(screens, anchor.GdiDeviceName, null, evidence, out var planned))
            {
                var rolledBack = RestoreAfterFailure(DisplayCode.ReadbackMismatch, "摆位规划被拒绝", evidence);
                return Finish(rolledBack.Result, ActionEnsureExtended, null, "extended", null, rolledBack.RollbackOk, started);
            }

            positions.AddRange(planned);
        }
        else
        {
            // 泛化规划（§3.1 P3-1）：锚 → (0,0)，被 override 的屏按偏移，消除两份摆位逻辑。
            var screens = CollectActiveScreens(afterA);
            var overrides = new[]
            {
                (GdiDeviceName: overrideGdi, Offset: planOffset),
            };

            if (!ExtendedLayoutPlanner.TryPlan(screens, anchor.GdiDeviceName, overrides, evidence, out var planned))
            {
                var rolledBack = RestoreAfterFailure(DisplayCode.ReadbackMismatch, "摆位规划被拒绝", evidence);
                return Finish(rolledBack.Result, ActionEnsureExtended, null, "extended", null, rolledBack.RollbackOk, started);
            }

            positions.AddRange(planned);
        }

        // 5. 阶段 B：Exact → AllowChanges（带缓存时反序），仍失败 → 回滚。
        if (!alreadyArranged)
        {
            var applied = ApplyPositionsWithFallback(positions, evidence);
            if (!applied.Ok)
            {
                var rolledBack = RestoreAfterFailure(applied.Code, $"摆位失败（{applied.Code}）", evidence);
                return Finish(rolledBack.Result, ActionEnsureExtended, builtIn, "extended", null, rolledBack.RollbackOk, started);
            }
        }

        // 5b–8. 重绑 → 六条校验 → 落库 → 提交：与 ApplyExtendedLayout / SetPrimary 共享同一条尾部
        //        （三条链的差别只在"怎么规划位置"，从摆位成功之后的判定与结算完全同构）。
        return FinalizeLayoutChange(
            ActionEnsureExtended,
            "extended",
            builtIn,
            external.GdiDeviceName,
            anchor.GdiDeviceName,
            positions,
            evidence,
            started,
            successMessage: "已切换为扩展（内置 + 外接），位置已落库",
            commitFailureMessage: "扩展已生效并落库，但 pending 提交失败（超时由看门狗按快照回滚）",
            deferPanelTouch: requirePanel, resume: resume);
    }

    /// <summary>
    /// 摆位成功之后的共同尾部（B1.5-d §3.2 + §3.5）：重绑触控 → 六条读回校验 → 落库 → 提交。
    /// 校验不通过或落库失败一律回滚。
    /// </summary>
    /// <param name="otherGdiName">与内置屏配对的另一块屏（外接/锚）；与内置同名时跳过配对项校验。</param>
    /// <param name="expectedPrimaryGdiName">本次应用的预期主屏（六条校验第 2 条的比对基准，§3.5 第 2 条）。</param>
    /// <remarks>
    /// <para>
    /// <b>重绑在六条校验之前</b>（§3.2 插入点）：Windows 在拓扑/摆位之后会重置触控映射，
    /// 若重绑放到校验之后，第 5 条（触控身份复验）会先判失败并回滚，永远走不到成功后的重绑。
    /// </para>
    /// <para>
    /// <b>重绑失败不阻断</b>（§3.2 P2-5）：六条全过时按 <c>Ok=true + TouchRebindFailed</c>
    /// 呈现（状态条黄色）；校验失败时回滚路径里带着重绑的证据行。
    /// </para>
    /// </remarks>
    private Task<DisplayOperationResult> FinalizeLayoutChange(
        string action,
        string? mode,
        DisplayTarget builtIn,
        string otherGdiName,
        string expectedPrimaryGdiName,
        IReadOnlyList<DisplayPositionTarget> positions,
        List<string> evidence,
        long started,
        string successMessage,
        string commitFailureMessage, bool deferPanelTouch = false, LayoutOffset? resume = null, LayoutOffset? preview = null,
        DisplayState? expectedDesktop = null)
    {
        // 触控自动重绑（§3.2）：quiet 内层自判内置活动态，no-op 不留痕。
        var rebind = deferPanelTouch
            ? new TouchRebindOutcome(TouchRebindStatus.NoOp, DisplayCode.Ok, "after-panel-commit", [])
            : BindTouchToBuiltInQuiet();
        evidence.Add(rebind.ToEvidenceLine());
        evidence.AddRange(DescribeBindings(rebind.Bindings, builtIn));

        // 六条读回校验（§5.3 + B1.5-d §3.5 第 2 条）。全过才允许落库——落库是不可逆的那一步。
        var afterB = _platform.ReadState();

        // 绑定状态一律由纯函数 Match <b>现算</b>（P1-10）：端口视图里的 MappedGdiName 与设置页的
        // ✓/✗ 必须是同一套判据，否则"服务说触控指对了、设置页说没绑"会同时出现在同一帧上。
        var bindings = !deferPanelTouch && AutoMapTouch ? TouchBindingMatcher.Match(DevicesOf(_platform.ReadTouchBindings()), afterB.AllTargets) : [];

        // B1.5-d §3.2"插入点"的冲突消解：重绑 Failed 时它已经对触控映射给出明确结论
        // （结论进了证据行与最终码），第 5 条（触控身份复验）若再独立否决，
        // "拓扑成功但触控没写上"就会被回滚——正是 P2-5 明令禁止的"触控失败判整体失败"。
        // 因此重绑失败时第 5 条退化为跳过（传空绑定视图），触控的成败由重绑结果呈现。
        var checkBindings = rebind.Status == TouchRebindStatus.Failed || !AutoMapTouch ||
            !GFlipTouch.SameTarget(GFlipTouch.Target(afterB), builtIn) ||
            bindings.Count(b => b.Device.IsPhysicalHid) != 1
            ? Array.Empty<TouchBindingView>()
            : bindings;
        evidence.Add($"readbackAfterPositions={JoinDeviceNames(afterB.ActiveTargets)}");
        if (expectedDesktop != null && (afterB.ActiveTargets.Count != expectedDesktop.ActiveTargets.Count ||
            expectedDesktop.ActiveTargets.Any(old => !afterB.ActiveTargets.Any(t => GFlipTouch.SameTarget(t, old) &&
                t.IsPrimary == old.IsPrimary && t.Bounds.Width == old.Bounds.Width && t.Bounds.Height == old.Bounds.Height))))
            return Finish(DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "显示器组合已变化"),
                action, builtIn, mode, null, false, started);
        if (deferPanelTouch)
        {
            var active = GFlipTouch.Target(afterB);
            if (!GFlipTouch.SameTarget(active, builtIn) ||
                (resume is { } point && (active!.Bounds.Left != point.X || active.Bounds.Top != point.Y)))
            {
                var rollback = RestoreAfterFailure(DisplayCode.ReadbackMismatch, "小屏身份或恢复位置与请求不符", evidence);
                return Finish(rollback.Result, action, builtIn, mode, null, rollback.RollbackOk, started);
            }
        }

        if (!ReadbackMatches(afterB, builtIn.GdiDeviceName, otherGdiName, expectedPrimaryGdiName, checkBindings, out var checkCode, out var checkDetail))
        {
            evidence.Add($"checks={checkDetail}");
            var rolledBack = RestoreAfterFailure(checkCode, $"读回校验不通过（{checkDetail}）", evidence);
            return Finish(rolledBack.Result, action, builtIn, mode, null, rolledBack.RollbackOk, started);
        }

        evidence.Add($"checks={checkDetail}");

        // 落库：整个动作里唯一带 SAVE_TO_DATABASE 的一次调用（§5.2 / §7.2）。
        if (preview is { } target)
        {
            if (GFlipLayout.Read(afterB) is not { } layout || layout.X != target.X || layout.Y != target.Y ||
                !GFlipTouch.SameTarget(GFlipTouch.Target(afterB), builtIn) || !layout.Accepts(afterB, target) ||
                positions.Any(p => !afterB.ActiveTargets.Any(t => t.GdiDeviceName == p.GdiDeviceName &&
                    t.Bounds.Left == p.X && t.Bounds.Top == p.Y)))
            {
                var failed = RestoreAfterFailure(DisplayCode.ReadbackMismatch, "临时布局与请求不符", evidence);
                return Finish(failed.Result, action, builtIn, mode, null, failed.RollbackOk, started);
            }
            _preview = (layout, positions);
            return Finish(DisplayOperationResult.Success("等待确认屏幕位置", evidence.ToArray()),
                action, builtIn, mode, null, false, started);
        }
        var persisted = _platform.ApplyPositions(positions, PositionApplyMode.Persist);
        evidence.Add($"persist={persisted.Code}");
        evidence.AddRange(persisted.Evidence);

        if (!persisted.Ok)
        {
            // 拓扑与位置都对，但没写进显示库：重启后回到旧配置，而用户以为已经锁定。
            // 按 ReadbackMismatch 处理（现有码里语义最近），证据串写明是落库这一步。
            evidence.Add("persist-failed=位置已对上但未落库");
            var rolledBack = RestoreAfterFailure(
                DisplayCode.ReadbackMismatch,
                $"位置校验已通过，但落库失败（{persisted.Code}）",
                evidence);

            return Finish(rolledBack.Result, action, builtIn, mode, null, rolledBack.RollbackOk, started);
        }

        if (UsesAllowChanges(persisted))
        {
            _displayUsesAllowChanges = true;
        }

        // S9：提交（清 pending）。走服务自己的入口，让"提交"在操作日志里也留一条独立痕迹
        // ——出问题时"切好了但没提交"与"提交了"是两种完全不同的处置。
        // 直接取结果而不是 await：本类的方法全部同步、返回的都是已完成的 Task（类注释），
        // 这里 await 一次只会多一次状态机开销，不会真的让出线程。
        var committed = CommitPendingAsync().GetAwaiter().GetResult();
        evidence.Add($"commit={committed.Code}");
        evidence.AddRange(committed.Evidence);

        if (!committed.Ok)
        {
            // 拓扑已经对了，不回滚（回滚会让屏幕再黑一次，且 pending 仍由看门狗兜底）。
            return Finish(
                DisplayOperationResult.Failure(
                    committed.Code,
                    commitFailureMessage,
                    evidence.ToArray()),
                action,
                builtIn,
                mode,
                touchDevices: null,
                rollback: false,
                started);
        }

        // 部分成功形态（§3.2 P2-5）：拓扑、位置、落库、提交全成了，只有触控没绑上
        // → Ok=true + TouchRebindFailed（状态条黄色），不判整体失败。
        if (rebind.Status == TouchRebindStatus.Failed)
        {
            return Finish(
                new DisplayOperationResult(
                    true,
                    DisplayCode.TouchRebindFailed,
                    successMessage + "；但触控自动重绑失败（" + rebind.Code + "）",
                    evidence.ToArray()),
                action,
                builtIn,
                mode,
                ProductNames(rebind.Bindings),
                rollback: false,
                started);
        }

        return Finish(
            DisplayOperationResult.Success(successMessage, evidence.ToArray()),
            action,
            builtIn,
            mode,
            touchDevices: null,
            rollback: false,
            started);
    }

    /// <summary>应用任意相对位置（B1.5-d §3.1 / §3.3 位置编辑窗口的「应用」入口）。</summary>
    /// <param name="offset">内置屏相对<b>主屏</b>的桌面偏移（物理像素，可为负；§3.5 第 6 条）。</param>
    /// <remarks>
    /// <para>
    /// <b>链路与 EnsureExtended 相同、但不点亮拓扑</b>：本动作面向<b>已经是扩展态</b>的调整
    /// （编辑窗口只在扩展态可用）。链为：远程会话前置 → 看门狗存活 → 物理外接前置 → pending 检查
    /// → 快照 → 规划（锚=当前 Windows 主屏）→ 摆位 → 重绑 → 六条校验 → 落库 → 提交。
    /// 在非扩展态调用时，六条校验第 4 条（拓扑形态）会拦下并回滚——不点亮拓扑是刻意的：
    /// "摆位置"不该隐含"改模式"，隐含会让一次误触改变整个拓扑。
    /// </para>
    /// <para>
    /// <b>其余屏保持相对位形</b>：规划时除内置屏（拿到 offset）之外的活动屏都按
    /// "当前相对锚的偏移"整体平移——锚（主屏）落到 (0,0)，多屏机器上第三块屏不会被丢下。
    /// </para>
    /// <para>
    /// <b>为什么记进 <see cref="_lastExtendedOffset"/></b>：编辑窗口应用的布局就是用户想要的
    /// 相对位置；此后"恢复锁定模式"重放它，而不是回落到左/右预设。
    /// </para>
    /// </remarks>
    public Task<DisplayOperationResult> ApplyExtendedLayoutAsync(LayoutOffset offset) =>
        GuardAsync("ApplyExtendedLayoutAsync", () => ApplyExtendedLayoutCore(offset));

    // Interactive edits remain temporary until the user accepts them in the desktop window.
    private (GFlipLayout Layout, IReadOnlyList<DisplayPositionTarget> Positions)? _preview;

    public Task<DisplayOperationResult> PreviewLayoutAsync(LayoutOffset offset, int revision) =>
        GuardAsync(nameof(PreviewLayoutAsync), () => ApplyExtendedLayoutCore(offset, revision));

    public Task<DisplayOperationResult> KeepLayoutAsync() => GuardAsync(nameof(KeepLayoutAsync), () =>
    {
        var preview = _preview;
        _preview = null;
        if (!CanMapTouch || preview is not { } p || GFlipLayout.Read(_platform.ReadState()) != p.Layout ||
            _platform.ReadPending() != null)
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "显示配置已变化"));
        var result = _platform.ApplyPositions(p.Positions, PositionApplyMode.Persist);
        if (!result.Ok) return Task.FromResult(result);
        if (GFlipLayout.Read(_platform.ReadState()) != p.Layout)
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.ReadbackMismatch, "保存后位置已变化"));
        _lastExtendedOffset = new LayoutOffset(p.Layout.X, p.Layout.Y);
        return Task.FromResult(result);
    });

    public Task<DisplayOperationResult> RestorePanelPositionAsync(LayoutOffset offset, int revision) =>
        GuardAsync(nameof(RestorePanelPositionAsync), async () =>
        {
            if (_preview != null)
                return DisplayOperationResult.Failure(DisplayCode.PendingUnresolved, "正在确认显示布局");
            var preview = await ApplyExtendedLayoutCore(offset, revision, automatic: true).ConfigureAwait(false);
            if (!preview.Ok) return preview;
            var verified = _preview?.Layout;
            var saved = await KeepLayoutAsync().ConfigureAwait(false);
            if (!saved.Ok && _platform.ReadPending() == null &&
                verified != null && GFlipLayout.Read(_platform.ReadState()) == verified)
                await RestoreLastConfigAsync().ConfigureAwait(false);
            return saved;
        });

    private Task<DisplayOperationResult> ApplyExtendedLayoutCore(LayoutOffset offset, int? revision = null,
        bool automatic = false)
    {
        var started = _time.GetTimestamp();

        if (revision == null) _lastExtendedOffset = offset;

        // 远程会话前置（#81.3，与 EnsureExtended 同一条）：RDP 的虚拟屏上"摆位"没有意义，
        // 且写的是机器级显示库。
        if (_isRemoteSession())
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.RemoteSession, "远程会话不调整显示布局"),
                ActionApplyLayout,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        if (!_platform.IsWatchdogAlive())
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.WatchdogNotAlive,
                    "DisplayWatchdog 未存活，禁止调整显示布局（切坏后无人回滚）"),
                ActionApplyLayout,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var beforeState = _platform.ReadState();
        if (revision is int expected && (!CanMapTouch || GFlipLayout.Read(beforeState) is not { } layout ||
            layout.Revision != expected || !layout.Accepts(beforeState, offset)))
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "显示布局无效或已变化"));
        if (beforeState.PhysicalExternalTargets.Count == 0)
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoExternalDisplay, "未检测到外接显示器，无法调整布局"),
                ActionApplyLayout,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var pending = _platform.ReadPending();
        if (pending is not null)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.PendingUnresolved,
                    "另一个拓扑变更尚未结算（pending 存在），本次不并发修改拓扑",
                    "pending=busy",
                    $"phase={pending.Phase}",
                    $"topology={pending.Topology}"),
                ActionApplyLayout,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var evidence = new List<string>
        {
            $"offset=({offset.X},{offset.Y})",
            "action=apply-layout",
        };

        var captured = _platform.CaptureBackup();
        evidence.Add($"capture={captured.Code}");
        evidence.AddRange(captured.Evidence);

        if (!captured.Ok)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    captured.Code,
                    $"显示配置快照写入失败（{captured.Code}），已中止（拓扑未改动）",
                    evidence.ToArray()),
                ActionApplyLayout,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        // 规划：锚 = 当前 Windows 主屏（IsPrimary → 原点退化），内置屏拿 offset，其余屏保持相对位形。
        var builtIn = BuiltInDisplayResolver.Resolve(beforeState);
        if (builtIn is null || !builtIn.IsActive)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.BuiltInInactive,
                    "自带显示器当前不活动，无法调整相对位置"),
                ActionApplyLayout,
                builtIn,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var anchor = ResolvePrimaryTarget(beforeState);
        evidence.Add($"primary={anchor.GdiDeviceName}");

        var screens = CollectActiveScreens(beforeState);
        var overrides = new[]
        {
            (GdiDeviceName: builtIn.GdiDeviceName, Offset: offset),
        };

        if (!ExtendedLayoutPlanner.TryPlan(screens, anchor.GdiDeviceName, overrides, evidence, out var positions))
        {
            // 规划拒绝（克隆态 / 重叠 / 矩形读不到）：拓扑未动过，事前拒绝不回滚
            // （与 Toggle 的 S3 同一口径——用旧快照覆盖没被改过的配置只会白抖一次）。
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.InvalidConfig,
                    "相对位置规划被拒绝（重叠、克隆态或矩形读不到）",
                    evidence.ToArray()),
                ActionApplyLayout,
                builtIn,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        if (automatic && GFlipLayout.Read(_platform.ReadState())?.Revision != revision)
            return Task.FromResult(DisplayOperationResult.Failure(DisplayCode.InvalidConfig, "显示布局已变化"));
        var applied = automatic ? _platform.ApplyPositions(positions, PositionApplyMode.Exact)
            : ApplyPositionsWithFallback(positions, evidence);
        if (automatic && !applied.Ok)
            return Finish(applied, ActionApplyLayout, builtIn, null, null, false, started);
        if (!applied.Ok)
        {
            var rolledBack = RestoreAfterFailure(applied.Code, $"摆位失败（{applied.Code}）", evidence);
            return Finish(rolledBack.Result, ActionApplyLayout, builtIn, null, null, rolledBack.RollbackOk, started);
        }

        return FinalizeLayoutChange(
            ActionApplyLayout,
            null,
            builtIn,
            anchor.GdiDeviceName,
            anchor.GdiDeviceName,
            positions,
            evidence,
            started,
            successMessage: "相对位置已应用（相对主屏），并已落库",
            commitFailureMessage: "相对位置已生效并落库，但 pending 提交失败（超时由看门狗按快照回滚）",
            preview: revision.HasValue ? offset : null, expectedDesktop: revision.HasValue ? beforeState : null);
    }

    /// <summary>把某块屏设为 Windows 主屏（B1.5-d §3.5「设为主屏」/ §5 质询结论 1）。</summary>
    /// <param name="target">要成为主屏的屏（须在当前活动拓扑里）。</param>
    /// <remarks>
    /// <para>
    /// <b>换锚规划</b>：目标屏 → (0,0)，其余活动屏按当前相对位形整体平移
    /// （<see cref="ExtendedLayoutPlanner"/> 无 override 的泛化形态）。Windows 主屏始终在桌面原点，
    /// 把 target 的 source 挪到原点即完成主屏切换；落库走既有 persist 档
    /// （<c>SdcSaveToDatabase</c>，即 <c>TopologyPlanner.PrimaryPersistFlags</c> 同组的落库 flag 组合）。
    /// </para>
    /// <para>
    /// <b>传入 target 用旧读回</b>：UI 持有的是几秒前的枚举视图，Core 会按 GDI 名在<b>本次</b>读回里
    /// 重新解析（与 <see cref="ApplyNativeResolutionAsync"/> 的 pinned 同一口径）；
    /// 不在活动集合里返回 <see cref="DisplayCode.NoActiveDisplay"/>——传一块已关掉的屏不可能成为主屏。
    /// </para>
    /// </remarks>
    public Task<DisplayOperationResult> SetPrimaryAsync(DisplayTarget target) =>
        GuardAsync("SetPrimaryAsync", () => SetPrimaryCore(target));

    private Task<DisplayOperationResult> SetPrimaryCore(DisplayTarget target)
    {
        var started = _time.GetTimestamp();

        if (_isRemoteSession())
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.RemoteSession, "远程会话不切换主屏"),
                ActionSetPrimary,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        if (!_platform.IsWatchdogAlive())
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.WatchdogNotAlive,
                    "DisplayWatchdog 未存活，禁止切换主屏（切坏后无人回滚）"),
                ActionSetPrimary,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var beforeState = _platform.ReadState();
        if (beforeState.PhysicalExternalTargets.Count == 0)
        {
            // 单屏机器没有"设主屏"可言（唯一屏必然已是主屏）；没有外接屏时整个功能不开放。
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoExternalDisplay, "未检测到外接显示器，无需切换主屏"),
                ActionSetPrimary,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var pending = _platform.ReadPending();
        if (pending is not null)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.PendingUnresolved,
                    "另一个拓扑变更尚未结算（pending 存在），本次不并发修改拓扑",
                    "pending=busy",
                    $"phase={pending.Phase}",
                    $"topology={pending.Topology}"),
                ActionSetPrimary,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var evidence = new List<string>
        {
            $"requested={target.GdiDeviceName}",
            "action=set-primary",
        };

        // 审核 P3-6②：目标屏不在当前活动拓扑 → <b>事前</b>直接失败（不写快照、不摆位）。
        // 传进来的视图可能来自几秒前的枚举，按 GDI 名在本次读回里重新解析（与
        // ApplyNativeResolutionAsync 的 pinned 同一口径）。这个检查必须在 CaptureBackup 之前：
        // 快照写在前面只是白写一次文件；而"仅外接态里内置屏本来就不活动"的常见误触
        // 若走到摆位才会失败，已经历了快照 + 摆位两次屏幕动作——事前拒绝一条都不该发生。
        var anchorTarget = FindActiveTarget(beforeState, target.GdiDeviceName);
        if (anchorTarget is null)
        {
            evidence.Add("requested=inactive");
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.NoActiveDisplay,
                    "目标屏不在当前活动拓扑里，无法设为主屏",
                    evidence.ToArray()),
                ActionSetPrimary,
                target,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var builtIn = BuiltInDisplayResolver.Resolve(beforeState);
        if (builtIn is null)
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoBuiltIn, "未识别到自带显示器"),
                ActionSetPrimary,
                anchorTarget,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var captured = _platform.CaptureBackup();
        evidence.Add($"capture={captured.Code}");
        evidence.AddRange(captured.Evidence);

        if (!captured.Ok)
        {
            return Finish(
                DisplayOperationResult.Failure(
                    captured.Code,
                    $"显示配置快照写入失败（{captured.Code}），已中止（拓扑未改动）",
                    evidence.ToArray()),
                ActionSetPrimary,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        evidence.Add($"primary={anchorTarget.GdiDeviceName}");

        // 换锚规划：目标屏 → (0,0)，其余屏按当前相对位形平移（无 override 的泛化形态）。
        var screens = CollectActiveScreens(beforeState);
        if (!ExtendedLayoutPlanner.TryPlan(screens, anchorTarget.GdiDeviceName, null, evidence, out var positions))
        {
            return Finish(
                DisplayOperationResult.Failure(
                    DisplayCode.InvalidConfig,
                    "主屏切换规划被拒绝（重叠、克隆态或矩形读不到）",
                    evidence.ToArray()),
                ActionSetPrimary,
                anchorTarget,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var applied = ApplyPositionsWithFallback(positions, evidence);
        if (!applied.Ok)
        {
            var rolledBack = RestoreAfterFailure(applied.Code, $"摆位失败（{applied.Code}）", evidence);
            return Finish(rolledBack.Result, ActionSetPrimary, builtIn, null, null, rolledBack.RollbackOk, started);
        }

        // 与内置屏配对校验的"另一块"：目标屏与内置屏不同时用目标屏；相同时退化成外接屏——
        // 两者同屏时六条校验的配对项退化为"内置 + 外接"的常规形态。
        var otherGdiName = string.Equals(anchorTarget.GdiDeviceName, builtIn.GdiDeviceName, StringComparison.OrdinalIgnoreCase)
            ? TryResolveExtendedPair(beforeState, out _, out var pairExternal, out _)
                ? pairExternal.GdiDeviceName
                : builtIn.GdiDeviceName
            : anchorTarget.GdiDeviceName;

        return FinalizeLayoutChange(
            ActionSetPrimary,
            null,
            builtIn,
            otherGdiName,
            anchorTarget.GdiDeviceName,
            positions,
            evidence,
            started,
            successMessage: "主屏已切换（目标屏已落桌面原点），并已落库",
            commitFailureMessage: "主屏已切换并落库，但 pending 提交失败（超时由看门狗按快照回滚）");
    }

    /// <summary>
    /// 活动屏里的 Windows 主屏（锚）。三级口径（审核 P3-6③，UI 侧的"主屏归属"判定向它对齐）：
    /// <list type="number">
    /// <item><see cref="DisplayTarget.IsPrimary"/>（<c>MONITORINFOF_PRIMARY</c> 投影）——唯一权威判据；</item>
    /// <item>桌面原点屏——标志位读不到（理论不可达）时的退化，与旧实现同口径；</item>
    /// <item><c>ActiveTargets[0]</c>（第一块活动屏，保持输入顺序）——最终兜底。
    /// 调用方保证活动集合非空；"有屏却拒绝"没有可解释的语义，因此兜底恒有返回。</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// <b>为什么锚以 IsPrimary 为准</b>（B1.5-d §3.5 第 3/4 条）：主屏可任一屏后，
    /// "原点屏 = 主屏"只在默认布局下成立；锚选错会让规划把错误的那块屏挪到原点。
    /// 兜底到首项而不是返回 <c>null</c>：本方法的调用方（摆位链）在空锚上没有合理的失败形态，
    /// "恒有锚"让判定链保持闭合，真正的异常（标志位与原点双缺）由六条校验的第 2 条兜住。
    /// </remarks>
    private static DisplayTarget ResolvePrimaryTarget(DisplayState state)
    {
        foreach (var candidate in state.ActiveTargets)
        {
            if (candidate.IsPrimary)
            {
                return candidate;
            }
        }

        foreach (var candidate in state.ActiveTargets)
        {
            if (candidate.Bounds.Left == 0 && candidate.Bounds.Top == 0)
            {
                return candidate;
            }
        }

        return state.ActiveTargets[0];
    }

    /// <summary>收集参与规划的活动屏（矩形面积必须为正）。</summary>
    private static List<LayoutScreen> CollectActiveScreens(DisplayState state)
    {
        var screens = new List<LayoutScreen>(state.ActiveTargets.Count);
        foreach (var target in state.ActiveTargets)
        {
            if (target.Bounds.Width > 0 && target.Bounds.Height > 0)
            {
                screens.Add(new LayoutScreen(target.GdiDeviceName, target.Bounds));
            }
        }

        return screens;
    }

    /// <summary>阶段 B 的摆位：带 <c>displayUsesAllowChanges</c> 缓存的 Exact/AllowChanges 双向重试。</summary>
    private DisplayOperationResult ApplyPositionsWithFallback(
        IReadOnlyList<DisplayPositionTarget> positions,
        List<string> evidence)
    {
        var firstMode = _displayUsesAllowChanges ? PositionApplyMode.AllowChanges : PositionApplyMode.Exact;
        var secondMode = _displayUsesAllowChanges ? PositionApplyMode.Exact : PositionApplyMode.AllowChanges;

        var result = _platform.ApplyPositions(positions, firstMode);
        evidence.Add($"apply[{firstMode}]={result.Code}");
        evidence.AddRange(result.Evidence);

        if (!result.Ok)
        {
            result = _platform.ApplyPositions(positions, secondMode);
            evidence.Add($"apply[{secondMode}]={result.Code}");
            evidence.AddRange(result.Evidence);
        }

        if (result.Ok && UsesAllowChanges(result))
        {
            _displayUsesAllowChanges = true;
            evidence.Add("displayUsesAllowChanges=true（后续直接 AllowChanges 起步）");
        }

        return result;
    }

    /// <summary>证据串里是否写着 <c>allow-changes=true</c>（实现层的唯一事实来源，SDS §5.1）。</summary>
    private static bool UsesAllowChanges(DisplayOperationResult result)
    {
        foreach (var line in result.Evidence)
        {
            if (string.Equals(line, "allow-changes=true", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>从读回里挑出「内置 + 外接」这一对（SDS §5.2 步骤 4 + B1.5-d §3.5 第 3 条）。挑不出就返回 <c>false</c>。</summary>
    /// <remarks>
    /// <para>
    /// <b>内置屏用 <see cref="BuiltInDisplayResolver.Resolve"/></b>：全仓只有这一份小屏识别规则，
    /// 这里另写一套会让"全屏摆在哪"与"扩展把谁算作内置"给出不同答案。
    /// </para>
    /// <para>
    /// <b>外接优先取物理外接组</b>（#79.3 的唯一过滤器）：扩展态里可能同时有 IddCx 虚拟屏，
    /// 把虚拟屏当外接会让主屏判据落到错误的屏上，之后每次校验都失败。
    /// 组内挑主屏候选的顺序（§3.5 第 3 条）：<see cref="DisplayTarget.IsPrimary"/> 优先——
    /// 主屏可任一屏后"原点屏 = 主屏"只在默认布局下成立；<b>原点只作退化</b>（标志位读不到时
    /// 与旧实现同口径），再退回第一个活动的。
    /// </para>
    /// </remarks>
    private static bool TryResolveExtendedPair(
        DisplayState state,
        out DisplayTarget builtIn,
        out DisplayTarget external,
        out string detail)
    {
        builtIn = null!;
        external = null!;

        var builtInCandidate = BuiltInDisplayResolver.Resolve(state);
        if (builtInCandidate is null)
        {
            detail = "built-in=unresolved";
            return false;
        }

        DisplayTarget? externalCandidate = null;
        DisplayTarget? primaryFlagged = null;
        DisplayTarget? originCandidate = null;
        DisplayTarget? firstPhysical = null;

        foreach (var target in state.ActiveTargets)
        {
            if (target.IsInternal || !IsPhysicalExternalMember(state, target))
            {
                continue;
            }

            firstPhysical ??= target;

            if (target.IsPrimary)
            {
                primaryFlagged ??= target;
            }
            else if (target.Bounds.Left == 0 && target.Bounds.Top == 0)
            {
                originCandidate ??= target;
            }
        }

        externalCandidate = primaryFlagged ?? originCandidate ?? firstPhysical;

        if (externalCandidate is null)
        {
            // 没有物理外接（只剩虚拟屏）时仍然给出一个候选：拓扑已经扩展过，
            // 这里报"没有外接"会把一次真实成功的扩展判成失败。
            foreach (var target in state.ActiveTargets)
            {
                if (!target.IsInternal)
                {
                    externalCandidate = target;
                    break;
                }
            }
        }

        if (externalCandidate is null)
        {
            detail = "external=unresolved";
            return false;
        }

        builtIn = builtInCandidate;
        external = externalCandidate;

        if (!builtIn.IsActive)
        {
            detail = "built-in=inactive";
            return false;
        }

        detail = $"built-in={builtIn.GdiDeviceName} external={external.GdiDeviceName}";
        return true;
    }

    /// <summary>该 target 是否属于实现层算好的物理外接组（按 targetId 关联，不看设备名）。</summary>
    private static bool IsPhysicalExternalMember(DisplayState state, DisplayTarget target)
    {
        foreach (var member in state.PhysicalExternalTargets)
        {
            if (member.TargetId == target.TargetId
                && string.Equals(member.GdiDeviceName, target.GdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 「恢复上次显示配置」（#80.11）：没有快照返回 <see cref="DisplayCode.NoBackup"/>，有则按快照精确还原。
    /// </summary>
        /// <summary>公共入口：经 <see cref="GuardAsync"/> 收敛端口意外异常（X1 审核 P1-1）。</summary>
    public Task<DisplayOperationResult> RestoreLastConfigAsync() => GuardAsync("RestoreLastConfigAsync", RestoreLastConfigAsyncCore);

private Task<DisplayOperationResult> RestoreLastConfigAsyncCore()
    {
        _preview = null;
        var started = _time.GetTimestamp();
        var backup = _platform.ReadBackup();

        if (backup is null)
        {
            return Finish(
                DisplayOperationResult.Failure(DisplayCode.NoBackup, "没有可恢复的显示配置快照"),
                ActionRestoreBackup,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var applied = _platform.RestoreFromBackup();
        var evidence = new List<string>
        {
            $"paths={backup.Paths.Count}",
            $"modes={backup.Modes.Count}",
            $"topology={backup.Topology}",
            $"capturedAt={backup.CapturedAt:O}",
        };
        evidence.AddRange(applied.Evidence);

        // B1.5-d §3.2：恢复成功后内置屏若活动（快照可能是"仅内置"或"扩展"），
        // Windows 已经把映射重置过 → 自动重绑一次。失败按部分成功形态呈现（不判恢复失败）。
        var result = applied with { Evidence = evidence };
        if (applied.Ok)
        {
            var rebind = BindTouchToBuiltInQuiet();
            evidence.Add(rebind.ToEvidenceLine());

            // 重绑后的设备清单以内置屏视角逐台列出；内置屏解析不到（理论不可达）就跳过清单，
            // 不编造一个目标。
            var restoredBuiltIn = BuiltInDisplayResolver.Resolve(_platform.ReadState());
            if (restoredBuiltIn is not null)
            {
                evidence.AddRange(DescribeBindings(rebind.Bindings, restoredBuiltIn));
            }

            if (rebind.Status == TouchRebindStatus.Failed)
            {
                result = new DisplayOperationResult(
                    true,
                    DisplayCode.TouchRebindFailed,
                    "已按快照恢复，但触控自动重绑失败（" + rebind.Code + "）",
                    evidence.ToArray());
            }
        }

        // 本动作按定义就是一次回滚，日志的 rollback 字段置 true（SDS §10 该字段指"本次动作是否含回滚"）。
        return Finish(result, ActionRestoreBackup, target: null, mode: null, touchDevices: null, rollback: true, started);
    }

    /// <summary>「恢复上次显示配置」，但<b>保留锁定模式</b>（SDS §5.8 互锁第 2 条）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么恢复之后要再扩展一次</b>：快照按定义是"扩展之前"的配置（<c>CaptureBackup</c> 在
    /// 阶段 A 之前），所以恢复必然而彻底地抹掉"内置 + 外接"的归属——这是六条入口里最容易
    /// 一次性毁掉整条需求的入口（托盘、热键、设置页三个都走它）。恢复完立刻重新
    /// <c>EnsureExtendedAsync</c>，用户看到的是"位置回来了、扩展还在"。
    /// </para>
    /// <para>
    /// <b>为什么"是否锁定"要在恢复<b>之前</b>判定</b>：恢复本身就会把拓扑改回非扩展，
    /// 恢复之后再读状态永远是"不锁定"，这条互锁就变成了死代码。
    /// </para>
    /// <para>
    /// <b>为什么不改写 <see cref="RestoreLastConfigAsync"/></b>：倒计时覆盖层的「立即恢复」
    /// 与看门狗回滚要的正是"回到扩展之前"，在那里重新扩展等于把用户的逃生门焊死。
    /// 两个意图必须有两个入口。
    /// </para>
    /// </remarks>
    public Task<DisplayOperationResult> RestoreLastConfigKeepLockAsync() =>
        GuardAsync("RestoreLastConfigKeepLockAsync", RestoreLastConfigKeepLockCore);

    private Task<DisplayOperationResult> RestoreLastConfigKeepLockCore()
    {
        var locked = _platform.ReadState().Topology == TopologyKind.Extended;

        // 恢复本身是一条完整动作（有自己的日志行），这里只合并返回给 UI 的结论。
        var restored = RestoreLastConfigAsyncCore().GetAwaiter().GetResult();
        if (!locked || !restored.Ok)
        {
            return Task.FromResult(restored);
        }

        // 审核 P3-5：重放优先级——具体 offset（锚 = 外接时记档）优先于预设方向；
        // 预设方向按<b>当时</b>的锚走 TryConvertPreset 重新换算，不再硬编码产品默认。
        var ensured = _lastExtendedOffset is { } offset
            ? EnsureExtendedCore(null, offset).GetAwaiter().GetResult()
            : EnsureExtendedCore(_lastExtendedPreset, null).GetAwaiter().GetResult();

        var evidence = new List<string> { "lock=reapplied-after-restore", $"restore={restored.Code}", $"extend={ensured.Code}" };
        evidence.AddRange(restored.Evidence);
        evidence.AddRange(ensured.Evidence);

        // 恢复成功、重锁失败：不能报 Ok（用户以为还在锁定模式），但也不能说"恢复失败"——
        // 屏幕现在的确回到了快照那份配置。结论行必须把两件事分开说。
        var result = ensured.Ok
            ? DisplayOperationResult.Success("已恢复上次显示配置，并重新锁定为扩展模式", evidence.ToArray())
            : DisplayOperationResult.Failure(
                ensured.Code,
                $"已恢复上次显示配置，但未能重新进入扩展模式（{ensured.Code}）",
                evidence.ToArray());

        return Task.FromResult(result);
    }

    /// <summary>S4a：写显示配置快照（#80.0 / §4.7 第 7 条）。失败时证据里带着端口返回的 <c>Code</c>。</summary>
    /// <remarks>
    /// <b>为什么要单独暴露</b>：S4 原本"藏"在 <c>ShowOnly*</c> 里，服务看不到成败——
    /// 快照没写成时服务照样发起 S5，等于在一次不可回滚的操作上把安全网关掉。
    /// 暴露之后，"没写成"是一个能被断言、能被日志取证的事实（P1-11 要求连 Code 一起进证据：
    /// 只写"失败"无法区分磁盘满（可修）与平台不可用（要换路径））。
    /// </remarks>
        /// <summary>公共入口：经 <see cref="GuardAsync"/> 收敛端口意外异常（X1 审核 P1-1）。</summary>
    public Task<DisplayOperationResult> CaptureBackupAsync() => GuardAsync("CaptureBackupAsync", CaptureBackupAsyncCore);

private Task<DisplayOperationResult> CaptureBackupAsyncCore()
    {
        var started = _time.GetTimestamp();
        var captured = _platform.CaptureBackup();
        var evidence = new List<string> { $"capture={captured.Code}" };
        evidence.AddRange(captured.Evidence);

        var result = captured.Ok
            ? DisplayOperationResult.Success("显示配置快照已写入", evidence.ToArray())
            : captured with { Evidence = evidence };

        return Finish(result, ActionCaptureBackup, target: null, mode: null, touchDevices: null, rollback: false, started);
    }

    /// <summary>S2：清理/恢复残留的 <c>pending-topology.json</c>（#80.12：UI 先读先持锁恢复）。</summary>
        /// <summary>公共入口：经 <see cref="GuardAsync"/> 收敛端口意外异常（X1 审核 P1-1）。</summary>
    public Task<DisplayOperationResult> TryResolvePendingAsync() => GuardAsync("TryResolvePendingAsync", TryResolvePendingAsyncCore);

private Task<DisplayOperationResult> TryResolvePendingAsyncCore()
    {
        var started = _time.GetTimestamp();
        var pending = _platform.ReadPending();

        if (pending is null)
        {
            return Finish(
                DisplayOperationResult.Success("无残留 pending-topology（无需恢复）", "pending=none"),
                ActionResolvePending,
                target: null,
                mode: null,
                touchDevices: null,
                rollback: false,
                started);
        }

        var evidence = new List<string>
        {
            $"kind={pending.Kind}",
            $"phase={pending.Phase}",
            $"topology={pending.Topology}",
            $"deadlineUtc={pending.DeadlineUtc:O}",
        };

        var resolved = _platform.ResolvePending();
        evidence.Add($"resolve={resolved.Code}");
        evidence.AddRange(resolved.Evidence);

        var result = resolved.Ok
            ? DisplayOperationResult.Success("残留 pending 已解决（" + resolved.Message + "）", evidence.ToArray())
            : resolved with { Evidence = evidence };

        // rollback 字段有意保持 false：ResolvePending 既可能"持锁清理一个没生效的 pending"，
        // 也可能"按快照恢复"，端口没有把这个区别告诉我们；写死 true 会在清理路径上谎报回滚。
        return Finish(result, ActionResolvePending, target: null, mode: null, touchDevices: null, rollback: false, started);
    }

    /// <summary>S9：提交拓扑变更（清 pending + 持久化新目标屏，#80.9）。</summary>
    /// <remarks>
    /// <b>为什么提交是独立入口而不是 Toggle 的尾巴</b>：S9 发生在用户点「保持」之后
    /// （#80.7 起 15 s 倒计时）。把它写进 Toggle 就等于"切完立刻提交"，
    /// 一旦新拓扑其实不可用（例如外接屏被拔掉后画面在空气里），用户再也没有回滚的机会。
    /// </remarks>
        /// <summary>公共入口：经 <see cref="GuardAsync"/> 收敛端口意外异常（X1 审核 P1-1）。</summary>
    public Task<DisplayOperationResult> CommitPendingAsync() => GuardAsync("CommitPendingAsync", CommitPendingAsyncCore);

private Task<DisplayOperationResult> CommitPendingAsyncCore()
    {
        var started = _time.GetTimestamp();
        var committed = _platform.CommitPending();
        var evidence = new List<string> { $"commit={committed.Code}" };
        evidence.AddRange(committed.Evidence);

        var result = committed.Ok
            ? DisplayOperationResult.Success(committed.Message + "（pending 已清除）", evidence.ToArray())
            : committed with { Evidence = evidence };

        return Finish(result, ActionCommitPending, target: null, mode: null, touchDevices: null, rollback: false, started);
    }

    /// <summary>读回是否与预期拓扑一致（#79.7）。</summary>
    /// <remarks>
    /// <para>
    /// 关内置：活动集合里 <b>0 条内置</b> 且 ≥1 条外部，且<b>预期 targetId 命中</b>。
    /// 开内置：<b>恰好 1 条内置</b> 且 0 条外部。
    /// <b>为什么不用 "调用返回 0" 判定</b>：<c>SDC_VALIDATE</c> 在 395 上接受过 targetAvailable=0、
    /// 乱填 outputTechnology、5 条同 target 的不可行配置并返回 0（#79.8）——它只做语法预检。
    /// </para>
    /// <para>
    /// <b>为什么"数个数"不够，必须比 targetId</b>（SDS §4.7 第 8 条 / #79.7）：两块物理外接时，
    /// "切到外接成功"与"切到了用户想关掉的那块之外的另一块"在活动集合上<b>完全同形</b>——
    /// 都是"0 条内置 + 1 条外部"。不比对 id，这个错误一路静默到用户在错误的屏上找窗口。
    /// 预期 id 由本类在 S5 之前从 <see cref="DisplayState.AllTargets"/> 按 #79.3 规则算出，
    /// 再交给端口回填；读回后按<b>同一个</b> id 校验，判定链因此闭合。
    /// </para>
    /// <para>
    /// 开内置时不做 id 比对：内部组按 #79.3 只有一块（<c>outputTechnology == INTERNAL</c>），
    /// 比对"恰好 1 条内置"已经唯一确定了它。
    /// </para>
    /// </remarks>
    private static bool ReadbackMatches(
        DisplayState state,
        bool expectedOnlyExternal,
        uint? expectedTargetId,
        out string detail)
    {
        var internalCount = 0;
        var externalCount = 0;
        var targetIdHit = expectedTargetId is null;

        foreach (var target in state.ActiveTargets)
        {
            if (target.IsInternal)
            {
                internalCount++;
                continue;
            }

            externalCount++;
            if (expectedTargetId is not null && target.TargetId == expectedTargetId)
            {
                targetIdHit = true;
            }
        }

        var expected = expectedOnlyExternal ? "only-external" : "only-internal";
        detail = $"expected={expected} internal={internalCount} external={externalCount} " +
            $"expectedTargetId={(expectedTargetId is null ? "any" : expectedTargetId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))} " +
            $"targetIdHit={targetIdHit}";

        var countsMatch = expectedOnlyExternal
            ? internalCount == 0 && externalCount >= 1
            : internalCount == 1 && externalCount == 0;

        return countsMatch && targetIdHit;
    }

    /// <summary>扩展态的多目标读回校验（SDS §5.3 六条，全部按表格顺序判，<b>第一条不过就返回</b>）。</summary>
    /// <remarks>
    /// <para>
    /// <b>为什么放在 Application 而不是 platform</b>：这里要读 <see cref="DisplayState"/> 与
    /// 触控视图再比对，与状态机同源；放在这里，六条失败分支都能用假 platform 在 395 上逐个覆盖。
    /// 放进实现层就只剩真机（C 类）能验，而"六条里坏了哪一条"正是排障时最需要区分的信息。
    /// </para>
    /// <para>
    /// <b>为什么用<b>改前</b>记下来的 GDI 名做判据</b>：拓扑一变，<c>IsInternal</c> 标识可能读不回来
    /// （输出技术字段来自 path，重读失败就退化成"非内置"）。用改前算出的身份去比对，
    /// 才能把"这块屏现在是外接"这种静默错位抓住；拿改后的 <c>BuiltIn</c> 去比，等于自己和自己比。
    /// </para>
    /// <para>
    /// 第 5 条只做到"能查到的部分"：设备侧的显示器身份 path 由实现层按
    /// <see cref="DisplayState.AllTargets"/> 的 gdi→path 映射填进
    /// <c>TouchDeviceView.MonitorDevicePath</c>（SDS §5.7 已落地），本方法再经
    /// <see cref="TouchBindingView.MappedGdiName"/> 反查同一块屏的 path——两条链路都落到
    /// <c>AllTargets</c> 的同一份映射上，结论等价，因此这里不重复比一遍设备侧 path。
    /// 拿不到 path 时退化为 GDI 名并在证据里写明，不声称做过身份复验。
    /// </para>
    /// </remarks>
    /// <param name="state">摆位之后的读回状态。</param>
    /// <param name="builtInGdiName">改前认定的内置屏 GDI 名。</param>
    /// <param name="otherGdiName">
    /// 与内置屏配对的另一块屏（外接/锚）GDI 名；与内置屏同名时配对项退化——
    /// 目标屏即内置屏的动作（换主屏到内置）没有"另一块"可校验。
    /// </param>
    /// <param name="expectedPrimaryGdiName">
    /// 本次应用的<b>预期主屏</b>（§3.5 第 2 条）：主屏可任一屏后，读回校验不再要求
    /// "外接在 (0,0)"，只要求读回的 <c>MONITORINFOF_PRIMARY</c> 屏与预期一致。
    /// </param>
    /// <param name="bindings">当前的触控绑定视图（<see cref="DisplaySessionService.GetTouchBindings"/> 同源）。</param>
    /// <param name="code">失败码；全过为 <see cref="DisplayCode.Ok"/>。</param>
    /// <param name="detail">可复制的逐条证据（进证据串，<b>不进</b>日志）。</param>
    private static bool ReadbackMatches(
        DisplayState state,
        string builtInGdiName,
        string otherGdiName,
        string expectedPrimaryGdiName,
        IReadOnlyList<TouchBindingView> bindings,
        out DisplayCode code,
        out string detail)
    {
        code = DisplayCode.Ok;

        var internalTarget = FindActiveTarget(state, builtInGdiName);
        var otherIsBuiltIn = string.Equals(otherGdiName, builtInGdiName, StringComparison.OrdinalIgnoreCase);
        var otherTarget = otherIsBuiltIn ? internalTarget : FindActiveTarget(state, otherGdiName);

        // 1. 两块 target 都活动（配对项退化时只校验内置屏）。
        if (internalTarget is null || (!otherIsBuiltIn && otherTarget is null))
        {
            code = DisplayCode.ReadbackMismatch;
            detail = $"check=1-active builtIn={DescribePresence(internalTarget)} other={DescribePresence(otherTarget)}";
            return false;
        }

        // 1b. 两块都得有真实面积。拿不到显示器时 Bounds 是零矩形，而零矩形恒满足
        //     "Left==0 && Top==0"、恒不与任何矩形相交——第 2、3 条会被它骗过去，
        //     把一份两块屏叠在原点（等于复制态）的布局当成"扩展已就位"直接落库。
        if (internalTarget.Bounds.Width <= 0 || internalTarget.Bounds.Height <= 0
            || (!otherIsBuiltIn && (otherTarget!.Bounds.Width <= 0 || otherTarget.Bounds.Height <= 0)))
        {
            code = DisplayCode.ReadbackMismatch;
            detail = $"check=1b-area builtIn={DescribeRect(internalTarget)} other={DescribePresence(otherTarget)}";
            return false;
        }

        // 2. 读回的 Windows 主屏 == 本次应用的预期主屏（B1.5-d §3.5 第 2 条）。
        //    主屏可任一屏后，"外接在原点"降级为默认布局；真正的不变量是
        //    MONITORINFOF_PRIMARY 落在预期的那块屏上（克隆态下该标志仍唯一，位置口径必然双标）。
        var primaryTarget = FindActivePrimary(state);
        if (primaryTarget is null
            || !string.Equals(primaryTarget.GdiDeviceName, expectedPrimaryGdiName, StringComparison.OrdinalIgnoreCase))
        {
            code = DisplayCode.PrimaryMismatch;
            detail = $"check=2-primary expected={expectedPrimaryGdiName} "
                + $"actual={primaryTarget?.GdiDeviceName ?? "none"}";
            return false;
        }

        // 3. 内置活动且与另一块屏不相交。相交意味着复制态或系统把位置改回去了，
        //    此时内置屏上根本看不到"另一侧"的桌面。
        if (!otherIsBuiltIn && internalTarget.Bounds.IntersectsWith(otherTarget!.Bounds))
        {
            code = DisplayCode.ReadbackMismatch;
            detail = $"check=3-overlap builtIn={DescribeRect(internalTarget)} other={DescribeRect(otherTarget)}";
            return false;
        }

        // 4. 拓扑形态。只数"两块都在"不够：复制态也是两块都在，但桌面只有一份。
        if (state.Topology != TopologyKind.Extended)
        {
            code = DisplayCode.ReadbackMismatch;
            detail = $"check=4-topology actual={state.Topology}";
            return false;
        }

        // 5. 触控身份 path 复验。
        if (!TouchIdentityMatches(state, builtInGdiName, bindings, out var touchDetail))
        {
            code = DisplayCode.TouchIdentityMismatch;
            detail = "check=5-touch " + touchDetail;
            return false;
        }

        // 6. 目标屏解析必须仍然落在内置屏上且不降级。降级（⑤ 按主屏兜底）时全屏窗口会跑到外接屏，
        //    而锁定模式的意义就是"小屏始终有画面"。
        var resolved = BuiltInDisplayResolver.ResolveTarget(state, isRemoteSession: false);
        if (resolved.Target is null
            || resolved.Degraded
            || !string.Equals(resolved.Target.GdiDeviceName, builtInGdiName, StringComparison.OrdinalIgnoreCase))
        {
            code = DisplayCode.ReadbackMismatch;
            detail = $"check=6-resolve target={resolved.Target?.GdiDeviceName ?? "none"} "
                + $"degraded={(resolved.Degraded ? "true" : "false")}";
            return false;
        }

        detail = $"check=all builtIn={builtInGdiName}@{DescribeRect(internalTarget)} "
            + $"other={otherGdiName}@{DescribeRect(otherTarget!)} primary={primaryTarget.GdiDeviceName} touch={touchDetail}";
        return true;
    }

    /// <summary>活动屏里的 Windows 主屏（MONITORINFOF_PRIMARY）；没有屏带该标志时返回 <c>null</c>（不猜）。</summary>
    /// <remarks>
    /// 读回校验不退化到原点规则：预期主屏是本次应用<b>动手前</b>定下的，
    /// 用"读回里恰好谁在原点"兜底等于拿一个不确定的判据去通过校验——
    /// 标志位读不到时校验失败并回滚，比放行一份主屏不明的布局安全。
    /// </remarks>
    private static DisplayTarget? FindActivePrimary(DisplayState state)
    {
        foreach (var target in state.ActiveTargets)
        {
            if (target.IsPrimary)
            {
                return target;
            }
        }

        return null;
    }

    /// <summary>第 5 条：物理 HID 触控是否仍指向内置屏（SDS §5.3 / §5.7 的"能查到的部分"）。</summary>
    /// <remarks>
    /// <para>
    /// <b>判据链</b>：设备 → <see cref="TouchBindingView.MappedGdiName"/> → <see cref="DisplayState.AllTargets"/>
    /// 里同一块屏的 <see cref="DisplayTarget.MonitorDevicePath"/> → 与内置屏的 path 比
    /// （<c>OrdinalIgnoreCase</c>）。path 才是显示器身份（EDID 那条），GDI 名在拓扑变化后可能被重新分配。
    /// </para>
    /// <para>
    /// <b>为什么不是假通过</b>：只有一个 GDI 名、没有 path 时，至少还能判定"指向的是不是内置那一块"；
    /// path 拿不到时证据里写明 <c>identity=gdi-only</c>，不声称做了身份复验。
    /// </para>
    /// <para>
    /// <b>为什么这里比的是"映射目标"而不是设备侧 path</b>：设备侧
    /// <c>TouchDeviceView.MonitorDevicePath</c> 正是由同一份 <see cref="DisplayState.AllTargets"/>
    /// 的 gdi→path 映射填出来的，与"映射名 → 那块屏 → path"是同一条链路；
    /// 再比一遍只是把同一个结论算两次。两者不一致的唯一可能是端口实现漂移，那属于端口契约问题，
    /// 应该在端口用例里抓，不该在这里互相兜底。<b>未映射</b>的物理设备不判失败：那是 F2 的职责
    /// （绑定还没做），不是拓扑变更把已绑定的触控弄丢了。
    /// </para>
    /// </remarks>
    private static bool TouchIdentityMatches(
        DisplayState state,
        string builtInGdiName,
        IReadOnlyList<TouchBindingView> bindings,
        out string detail)
    {
        var verified = 0;
        var unmapped = 0;
        var pathChecks = 0;
        var builtInTarget = FindTarget(state, builtInGdiName);

        foreach (var binding in bindings)
        {
            if (!binding.Device.IsPhysicalHid)
            {
                // 虚拟/远程数字化仪不属于默认集合（#78.2），拿它判失败会把 RDP 下的每次扩展都判成坏。
                continue;
            }

            var mapped = binding.MappedGdiName;
            if (string.IsNullOrEmpty(mapped))
            {
                unmapped++;
                continue;
            }

            var mappedTarget = FindTarget(state, mapped);
            if (mappedTarget is null)
            {
                // 映射名在本次枚举里找不到 = 指向一块已经不在的屏。不能当成"没映射"放过：
                // 那会让一条本来坏的绑定读成"还没绑"，用户的手指点在空气里。
                detail = $"{binding.Device.ProductName} mapped={mapped} unknown";
                return false;
            }

            var mappedPath = mappedTarget.MonitorDevicePath ?? string.Empty;
            var builtInPath = builtInTarget?.MonitorDevicePath ?? string.Empty;

            if (builtInPath.Length > 0 && mappedPath.Length > 0)
            {
                // path 是身份（EDID 那条）：GDI 名在拓扑变化后可能被重新分配，
                // 只比名字会在"名字被换给另一块屏"时判成功。
                if (!string.Equals(mappedPath, builtInPath, StringComparison.OrdinalIgnoreCase))
                {
                    detail = $"{binding.Device.ProductName} identity=path-mismatch mapped={mapped}";
                    return false;
                }

                pathChecks++;
            }
            else if (!string.Equals(mapped, builtInGdiName, StringComparison.OrdinalIgnoreCase))
            {
                // 拿不到 path（未启用 target name 的驱动/虚拟屏）：退化为名字比对，并在证据里标明降级。
                detail = $"{binding.Device.ProductName} identity=gdi-only mapped={mapped} expected={builtInGdiName}";
                return false;
            }

            verified++;
        }

        if (verified == 0 && unmapped == 0)
        {
            // 没有物理 HID 触控时这一条无事可判（370 解锁态、395 开发机都属此列）。
            // 写"skipped"而不是"ok"：事后要能区分"查过且对"与"没有可查的对象"。
            detail = "skipped(none) identity=unavailable";
            return true;
        }

        detail = pathChecks == verified && verified > 0
            ? $"verified={verified} unmapped={unmapped} identity=path"
            : $"verified={verified} unmapped={unmapped} identity=gdi-only";
        return true;
    }

    /// <summary>按 GDI 名在<b>全部</b> target 里找一块屏；找不到返回 <c>null</c>（不猜）。</summary>
    private static DisplayTarget? FindTarget(DisplayState state, string gdiDeviceName)
    {
        foreach (var target in state.AllTargets)
        {
            if (string.Equals(target.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }
        }

        return null;
    }

    private static DisplayTarget? FindActiveTarget(DisplayState state, string gdiDeviceName)
    {
        foreach (var target in state.ActiveTargets)
        {
            if (string.Equals(target.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }
        }

        return null;
    }

    private static string DescribePresence(DisplayTarget? target) =>
        target is null ? "inactive/missing" : "active@" + DescribeRect(target);

    private static string DescribeRect(DisplayTarget target) =>
        $"({target.Bounds.Left},{target.Bounds.Top},{target.Bounds.Width}x{target.Bounds.Height})";

    /// <summary>按 #79.3 选出「仅外接」应当命中哪一块：物理外接组里主屏优先，无主取面积最大。</summary>
    /// <remarks>
    /// <para>
    /// <b>候选只来自 <see cref="DisplayState.PhysicalExternalTargets"/></b>（M6x 审核 P1-3）：
    /// 那一组由实现层用 `TopologyPlanner.IsPhysicalExternalGroupMember`——也就是 <c>newPaths</c>
    /// 的<b>同一个</b>过滤器——算好。本层不再自己判"非内置 + 可用 + 有路径"：那套判据更宽，
    /// IddCx 虚拟屏同样满足，于是「活动虚拟屏 + 物理 HDMI」时预期 target 会落到虚拟屏上，
    /// 读回必然不符，白跑一次回滚。
    /// </para>
    /// <para>
    /// <b>"主屏"按 <see cref="DisplayTarget.IsPrimary"/> 判</b>（B1.5-d §3.5 第 4 条）：
    /// 主屏可任一屏后，原点判据只在默认布局下成立——<b>原点只作退化</b>（标志位读不到时
    /// 与旧实现同口径），再退到面积最大（与实现层 <c>TopologyPlanner.SelectTarget</c> 的
    /// 排序约定同源）。两处必须同一判据，否则"全屏摆在哪"与"预期是哪块"会给出不同的屏。
    /// </para>
    /// <para>
    /// 只在<b>当前活动</b>的物理外接里挑：读回校验的对象是 <c>ActiveTargets</c>，
    /// 拿一块不活动的屏当预期，会让每次关屏都判成不符。没有活动的才退到全部成员。
    /// </para>
    /// </remarks>
    private static uint? SelectExpectedExternalTargetId(DisplayState state)
    {
        var members = state.PhysicalExternalTargets;
        if (members.Count == 0)
        {
            // 算不出来就交 null：端口只做构成校验，本层也不会用一个编出来的 id 去判失败。
            return null;
        }

        var activeCandidates = new List<DisplayTarget>(members.Count);
        foreach (var target in members)
        {
            if (target.IsActive)
            {
                activeCandidates.Add(target);
            }
        }

        var candidates = activeCandidates.Count > 0 ? activeCandidates : members;

        foreach (var target in candidates)
        {
            if (target.IsPrimary)
            {
                return target.TargetId;
            }
        }

        foreach (var target in candidates)
        {
            if (target.Bounds.Left == 0 && target.Bounds.Top == 0)
            {
                return target.TargetId;
            }
        }

        var best = candidates[0];
        foreach (var target in candidates)
        {
            if (Area(target.Bounds) > Area(best.Bounds))
            {
                best = target;
            }
        }

        return best.TargetId;

        static long Area(DisplayRect rect) => (long)rect.Width * rect.Height;
    }

    /// <summary>S5 之后的失败统一走这里：回滚并如实报告回滚结果（#80.8）。</summary>
    /// <remarks>
    /// <para>
    /// <b>回滚失败不得谎报</b>：回滚失败时既不能沿用"已按快照回滚"的文案（用户会以为安全了），
    /// 也不能在这里发明码——因此<b>透传端口给的 <c>restore.Code</c></b>，并在 Message 里明说
    /// 回滚到了哪一步、以及唯一可做的事（逃生口两条通道 / 重新应用显示设置）。
    /// </para>
    /// <para>
    /// <b>部分回滚（<see cref="DisplayCode.PartialRestore"/>）是第三种形态</b>：
    /// 拓扑与模式都回来了、只有主屏位置没回来。它既不是成功（不能写"已按快照回滚"），
    /// 也不是失败（屏幕已经能看），所以文案单独一支，并且<b>照样结算 pending</b>——
    /// pending 盯的是拓扑，而拓扑此刻已经回去了。日志的 <c>rollback</c> 仍写 <c>false</c>
    /// （回滚未完全成立），partial 只落在 <c>code</c> 与证据串上，不新增 JSON 键。
    /// </para>
    /// <para>
    /// 返回的 <c>RollbackOk</c> 直接作为日志的 <c>rollback</c> 字段：该字段的语义是"回滚是否成立"，
    /// 不是"尝试过回滚"——写"尝试过"会让排查者以为屏幕已经恢复。
    /// </para>
    /// </remarks>
    private (DisplayOperationResult Result, bool RollbackOk) RestoreAfterFailure(
        DisplayCode primaryCode,
        string reason,
        List<string> evidence)
    {
        var restore = _platform.RestoreFromBackup();
        evidence.Add($"rollback={restore.Code}");
        evidence.AddRange(restore.Evidence);

        if (restore.Code == DisplayCode.PartialRestore)
        {
            // 部分回滚（SDS §5.4）：拓扑/模式已按快照还原，只有主屏位置没回去。
            // pending 同样要结算——它盯的是"拓扑还没回滚"，而拓扑此刻已经回去了；
            // 留着它会让下一次切换被永久挡住（用户只能重启）。
            var settledPartially = _platform.CommitPending();
            evidence.Add("pending=" + (settledPartially.Ok ? "cleared-after-partial-rollback" : "clear-failed-after-partial-rollback"));
            evidence.Add("rollback-state=partial");

            // 文案给的是用户唯一能做的事：显示模式已经回来了，位置可以再摆一次。
            // 日志的 rollback 仍写 false（回滚未完全成立），partial 只体现在 code 上（SDS §5.4 硬约束）。
            return (
                DisplayOperationResult.Failure(
                    DisplayCode.PartialRestore,
                    $"{reason}；已恢复显示模式，但主屏位置未恢复（可重新应用一次显示设置）",
                    evidence.ToArray()),
                false);
        }

        if (restore.Ok)
        {
            // 回滚成功后**必须结算 pending**。pending 是 platform 在写硬件之前落盘的"未结算凭证"，
            // 它不清掉，同一个进程里再点一次扩展就直接被"另一个变更尚未结算"挡住，
            // 用户唯一的出路是重启应用——而这时硬件其实已经回到快照状态了。
            // （看门狗在 UI 存活时不介入，所以不会有别人替他清。）
            var settled = _platform.CommitPending();
            evidence.Add("pending=" + (settled.Ok ? "cleared-after-rollback" : "clear-failed-after-rollback"));

            return (DisplayOperationResult.Failure(primaryCode, $"{reason}；已按快照回滚", evidence.ToArray()), true);
        }

        return (
            DisplayOperationResult.Failure(
                restore.Code,
                $"{reason}；回滚也失败（{restore.Code}），请用逃生口（Ctrl+Alt+F12 或托盘「恢复上次显示配置」）",
                evidence.ToArray()),
            false);
    }

    private Task<DisplayOperationResult> Finish(
        DisplayOperationResult result,
        string action,
        DisplayTarget? target,
        string? mode,
        IReadOnlyList<string>? touchDevices,
        bool rollback,
        long started)
    {
        var durMs = (long)_time.GetElapsedTime(started).TotalMilliseconds;

        _log.Write(
            ActorUi,
            action,
            result.Code,
            ExtractRc(result),
            target is null ? Array.Empty<string>() : new[] { target.GdiDeviceName },
            mode,
            touchDevices ?? Array.Empty<string>(),
            rollback,
            durMs);

        return Task.FromResult(result);
    }

    /// <summary>从证据里取原生返回码（端口约定用 <c>rc=</c> 开头的行携带它）。</summary>
    private static int? ExtractRc(DisplayOperationResult result)
    {
        foreach (var line in result.Evidence)
        {
            if (!line.StartsWith("rc=", StringComparison.Ordinal))
            {
                continue;
            }

            var value = line.AsSpan(3);
            var end = 0;
            while (end < value.Length && (char.IsDigit(value[end]) || (end == 0 && value[end] == '-')))
            {
                end++;
            }

            if (end > 0 && int.TryParse(value[..end], out var rc))
            {
                return rc;
            }
        }

        return null;
    }

    /// <summary>
    /// 默认绑定集合：<b>所有</b> <see cref="TouchDeviceView.IsPhysicalHid"/> 为真的设备（#78.2）。
    /// </summary>
    private static List<TouchDeviceView> SelectDefaultDevices(IReadOnlyList<TouchDeviceView> devices)
    {
        var selection = new List<TouchDeviceView>(devices.Count);
        foreach (var device in devices)
        {
            if (device.IsPhysicalHid)
            {
                selection.Add(device);
            }
        }

        return selection;
    }

    /// <summary>
    /// 把"用户勾选的集合"折算成"本次要写映射的集合"，并把每一处折算写进证据。
    /// </summary>
    /// <remarks>
    /// <b>为什么显式集合不按物理 HID 过滤</b>：MX-C9 的判据本身就是"对 <c>monitor == 0</c> 的
    /// <c>VIRTUAL_DIGITIZER</c> 显式勾选写入"。过滤掉它就等于让"逐设备勾选"这个功能永远无效。
    /// 但<b>剔除</b>仍然要发生：不在当前枚举里的设备取不到句柄（#77.4 要求现取），
    /// 拿陈旧路径去调裸 syscall 只会拿到无效句柄，而"看不见的剔除"会让用户以为已经绑上了。
    /// </remarks>
    private static List<TouchDeviceView> BuildSelection(
        IReadOnlyList<TouchDeviceView>? explicitSelection,
        IReadOnlyList<TouchDeviceView> devices,
        List<string> notes)
    {
        if (explicitSelection is null)
        {
            return SelectDefaultDevices(devices);
        }

        var selection = new List<TouchDeviceView>(explicitSelection.Count);
        foreach (var chosen in explicitSelection)
        {
            var current = FindDevice(devices, chosen.DevicePath);
            if (current is null)
            {
                notes.Add($"selection=已剔除（不在当前枚举）:{chosen.ProductName}");
                continue;
            }

            selection.Add(current);

            if (!current.IsPhysicalHid)
            {
                // 默认集合不含它，这里之所以包含，是用户逐设备勾选的结果（#78.3）。
                notes.Add($"selection={current.ProductName} 非物理 HID（#78.3 逐设备勾选，默认集合不含）");
            }
        }

        return selection;
    }

    /// <summary>按设备路径（身份，大小写不敏感）在现枚举里找同一台设备。</summary>
    private static TouchDeviceView? FindDevice(IReadOnlyList<TouchDeviceView> devices, string devicePath)
    {
        foreach (var device in devices)
        {
            if (string.Equals(device.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }
        }

        return null;
    }

    /// <summary>取端口返回的绑定视图里的设备清单（<see cref="TouchBindingMatcher.Match"/> 的输入）。</summary>
    private static List<TouchDeviceView> DevicesOf(IReadOnlyList<TouchBindingView> bindings)
    {
        var devices = new List<TouchDeviceView>(bindings.Count);
        foreach (var binding in bindings)
        {
            devices.Add(binding.Device);
        }

        return devices;
    }

    /// <summary>逐设备一行绑定结果：#78.4 要求的可复制诊断形态（<c>MPI7003 ✓</c> / <c>VIRTUAL_DIGITIZER 已跳过</c>）。</summary>
    private static List<string> DescribeBindings(IReadOnlyList<TouchBindingView> bindings, DisplayTarget builtIn)
    {
        var lines = new List<string>(bindings.Count + 1);
        if (bindings.Count == 0)
        {
            lines.Add("touchDevices=none");
            return lines;
        }

        foreach (var binding in bindings)
        {
            if (!binding.Device.IsPhysicalHid)
            {
                // 非物理设备不参与默认集合，但必须逐条写出来（#78.3：被排除的设备要单列）。
                lines.Add(binding.Device.ProductName + RemoteTouchSuffix);
                continue;
            }

            var bound = TouchBindingMatcher.IsBoundTo(binding, builtIn);
            var identity = binding.Identity == TouchIdentity.Degraded ? " identity=degraded" : string.Empty;

            lines.Add(bound
                ? binding.Device.ProductName + " ✓" + identity
                : binding.Device.ProductName + " ✗（mapped=" + (binding.MappedGdiName ?? "none") + identity + "）");
        }

        return lines;
    }

    /// <summary>日志用的触控设备字段：<b>仅设备名 + 是否物理 HID</b>。</summary>
    private static IReadOnlyList<string> ProductNames(IReadOnlyList<TouchBindingView> bindings)
    {
        if (bindings.Count == 0)
        {
            return Array.Empty<string>();
        }

        var names = new List<string>(bindings.Count);
        foreach (var binding in bindings)
        {
            names.Add(binding.Device.ProductName + (binding.Device.IsPhysicalHid ? " physical" : " virtual"));
        }

        return names;
    }

    private static string JoinDeviceNames(IReadOnlyList<DisplayTarget> targets)
    {
        if (targets.Count == 0)
        {
            return "none";
        }

        var names = new List<string>(targets.Count);
        foreach (var target in targets)
        {
            names.Add(target.GdiDeviceName);
        }

        return string.Join(",", names);
    }
}

using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using Microsoft.Extensions.Time.Testing;

namespace AOOSTAR.Application.Tests.Display;

/// <summary>
/// 显示/触控用例的公共构造助手：固定矩形、目标屏、设备与一份自洽的 <see cref="DisplayState"/>。
/// </summary>
/// <remarks>
/// <para>
/// 数值全部取自 370 实测（整屏 <c>(0,0,1920,1080)</c>、工作区 <c>(0,0,1920,1032)</c>、
/// 小屏友好名 <c>GEM12</c>、物理触控 <c>MPI7003</c>、虚拟数字化仪 <c>VIRTUAL_DIGITIZER</c>）。
/// 用实测值而不是随手编的数，是为了让"这条断言在真机上还成不成立"能一眼看出来。
/// </para>
/// <para>
/// <b>为什么不直接把 <see cref="DisplayState"/> 手工填六个字段</b>：<c>ActiveTargets</c>
/// 与 <c>BuiltIn</c> 必须和 <c>AllTargets</c> 自洽，否则用例测的是"一份不可能存在的状态"。
/// 这里统一经 <see cref="BuiltInDisplayResolver.Resolve"/> 派生，保证输入永远自洽。
/// </para>
/// </remarks>
internal static class DisplayTestData
{
    /// <summary>370 实测整屏矩形（含任务栏）。</summary>
    public static readonly DisplayRect FullHd = new(0, 0, 1920, 1080);

    /// <summary>370 实测工作区矩形（任务栏占 48 px）。</summary>
    public static readonly DisplayRect WorkArea = new(0, 0, 1920, 1032);

    /// <summary>右侧副屏。</summary>
    public static readonly DisplayRect RightScreen = new(1920, 0, 3840, 1080);

    /// <summary>面板不是 16:9 时的整屏矩形（1920×1200）。</summary>
    public static readonly DisplayRect TallScreen = new(0, 0, 1920, 1200);

    /// <summary>内置屏的输出技术值（<c>DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL</c>）。</summary>
    public const uint TechInternal = 0x80000000;

    /// <summary>HDMI。</summary>
    public const uint TechHdmi = 0x5;

    /// <summary>间接（虚拟）输出技术值之一（IddCx）。</summary>
    public const uint TechIndirect = 0x8000000B;

    /// <summary>1080p60。</summary>
    public static DisplayMode Mode1080p => new(1920, 1080, 60, 32);

    /// <summary>720p。</summary>
    public static DisplayMode Mode720p => new(1280, 720, 60, 32);

    /// <summary>内置屏（默认活动、1080p）。</summary>
    /// <param name="isPrimary">是否为 Windows 主屏（MONITORINFOF_PRIMARY，B1.5-d §3.1）。默认 false。</param>
    public static DisplayTarget Internal(
        bool active = true,
        DisplayMode? mode = null,
        string gdi = @"\\.\DISPLAY1",
        DisplayRect? bounds = null,
        string friendlyName = "GEM12",
        uint targetId = 100,
        bool isPrimary = false) =>
        new(
            gdi,
            @"\\?\DISPLAY#GEM12#5&1&0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
            friendlyName,
            bounds ?? FullHd,
            TechInternal,
            IsInternal: true,
            IsActive: active,
            TargetAvailable: true,
            mode ?? Mode1080p)
        {
            TargetId = targetId,
            IsPrimary = isPrimary,
        };

    /// <summary>物理外接屏（HDMI，设备路径非空）。</summary>
    /// <param name="isPrimary">是否为 Windows 主屏（MONITORINFOF_PRIMARY，B1.5-d §3.1）。默认 false：
    /// 只有"外接占据桌面原点的默认布局"场景才显式给 true，其余场景的夹具必须逐个声明，
    /// 避免"顺手给上主屏标志"让六条校验的第 2 条测不到它该拦的形态。</param>
    public static DisplayTarget External(
        string gdi = @"\\.\DISPLAY2",
        DisplayRect? bounds = null,
        string friendlyName = "DELL U2412M",
        bool active = true,
        DisplayMode? mode = null,
        uint targetId = 200,
        bool isPrimary = false) =>
        new(
            gdi,
            @"\\?\DISPLAY#DELA1B4#4&2&0#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}",
            friendlyName,
            bounds ?? RightScreen,
            TechHdmi,
            IsInternal: false,
            IsActive: active,
            TargetAvailable: true,
            mode ?? Mode1080p)
        {
            TargetId = targetId,
            IsPrimary = isPrimary,
        };

    /// <summary>虚拟/远程外接屏（IddCx，设备路径为空 → 不算物理外接）。</summary>
    public static DisplayTarget Virtual(
        string gdi = @"\\.\DISPLAY3",
        DisplayRect? bounds = null,
        bool active = true,
        uint targetId = 300) =>
        new(
            gdi,
            string.Empty,
            "IddCx Virtual Display",
            bounds ?? RightScreen,
            TechIndirect,
            IsInternal: false,
            IsActive: active,
            TargetAvailable: true,
            Mode1080p)
        {
            TargetId = targetId,
        };

    /// <summary>
    /// 组装一份自洽的显示状态。<paramref name="hasPhysicalExternal"/> 等派生标志必须显式给出：
    /// 它们来自实现层的物理外接过滤器（#79.3），不该在本层被重新推导（否则用例会自证自话）。
    /// </summary>
    /// <param name="all">全部 target。</param>
    /// <param name="hasPhysicalExternal">是否存在物理外接屏。</param>
    /// <param name="hasVirtualExternal">是否存在虚拟/远程外接屏。</param>
    /// <param name="topology">拓扑形态。</param>
    /// <param name="physicalExternalTargets">
    /// 物理外接组成员（§4.7 的 <c>DisplayState.PhysicalExternalTargets</c>）。<c>null</c> = 由夹具按
    /// "非内置 ∧ 可用 ∧ 设备路径非空"派生，仅为让既有用例不必逐个补参数；
    /// 需要钉死"虚拟屏不在这一组里"的用例（P1-3）必须显式传入。
    /// </param>
    public static DisplayState State(
        IReadOnlyList<DisplayTarget> all,
        bool hasPhysicalExternal = false,
        bool hasVirtualExternal = false,
        TopologyKind topology = TopologyKind.Extended,
        IReadOnlyList<DisplayTarget>? physicalExternalTargets = null)
    {
        var active = new List<DisplayTarget>(all.Count);
        foreach (var target in all)
        {
            if (target.IsActive)
            {
                active.Add(target);
            }
        }

        var physical = physicalExternalTargets ?? DerivePhysicalExternal(all);
        var builtIn = BuiltInDisplayResolver.Resolve(
            new DisplayState(all, active, null, hasPhysicalExternal, hasVirtualExternal, topology, physical));

        return new DisplayState(all, active, builtIn, hasPhysicalExternal, hasVirtualExternal, topology, physical);
    }

    /// <summary>夹具侧的默认派生（<b>不是</b>生产判据：生产由实现层的 #79.3 过滤器填充）。</summary>
    private static IReadOnlyList<DisplayTarget> DerivePhysicalExternal(IReadOnlyList<DisplayTarget> all)
    {
        var result = new List<DisplayTarget>(all.Count);
        foreach (var target in all)
        {
            if (!target.IsInternal && target.TargetAvailable && !string.IsNullOrEmpty(target.MonitorDevicePath))
            {
                result.Add(target);
            }
        }

        return result;
    }

    /// <summary>物理 HID 触控（370 的 <c>MPI7003</c>，路径形如 <c>\\?\HID#VID_0484...&amp;Col01</c>）。</summary>
    /// <param name="productName">产品名。</param>
    /// <param name="monitorGdiName">设备自报的映射显示器 GDI 名（<c>null</c> = 未映射）。</param>
    /// <param name="monitorDevicePath">
    /// 设备自报的映射显示器设备路径（<c>null</c> = 读不到，此时判定必须退化为
    /// <c>IsInternal + TargetId</c> 并标 <c>identity=degraded</c>）。默认 <c>null</c>：
    /// 既有用例走的就是"旧端口不带 path"的形态，默认给值会让它们悄悄换一套判据。
    /// </param>
    public static TouchDeviceView PhysicalTouch(
        string productName = "MPI7003",
        string? monitorGdiName = @"\\.\DISPLAY1",
        string? monitorDevicePath = null) =>
        new(@"\\?\HID#VID_0484&PID_5750&Col01#8&1&0#{4d1e55b2-f16f-11cf-88cb-001111000030}", productName, monitorGdiName, IsPhysicalHid: true)
        {
            MonitorDevicePath = monitorDevicePath,
        };

    /// <summary>虚拟/远程数字化仪（370 实测 <c>monitor = 0x0</c>，即未映射）。</summary>
    public static TouchDeviceView RemoteTouch(string productName = "VIRTUAL_DIGITIZER") =>
        new(@"\??\VIRTUAL_DIGITIZER", productName, MonitorGdiName: null, IsPhysicalHid: false);

    /// <summary>已映射到某块屏的绑定视图。</summary>
    public static TouchBindingView Bound(TouchDeviceView device, string gdiDeviceName, DisplayRect? bounds = null) =>
        new(device, gdiDeviceName, bounds ?? FullHd);

    /// <summary>
    /// 未映射设备的绑定视图。<b>矩形刻意填整屏</b>——370 实测未映射设备的 <c>displayRect</c>
    /// 与整屏完全相等，保留这个形态才能让"用矩形判绑定"的实现被用例抓住。
    /// </summary>
    public static TouchBindingView Unmapped(TouchDeviceView device) => new(device, null, FullHd);

    /// <summary>一份含 rotation / scaling / scanLineOrdering / refreshRate 的快照（AT-12 用）。</summary>
    public static DisplayConfigBackup Backup()
    {
        var adapter = new DisplayAdapterId(@"\\?\PCI#VEN_8086&DEV_46A0", 0x0000_1234, 0x5678_9ABC);
        return new DisplayConfigBackup(
            new[]
            {
                new PathSnapshot(adapter, 100, 0, 0xFFFF_FFFF, 0xFFFF_FFFF, 1, 2, 1, new DisplayMode(1920, 1080, 60, 32), true, 0x1),
                new PathSnapshot(adapter, 200, 1, 3, 4, 2, 1, 2, new DisplayMode(1920, 1080, 50, 32), true, 0x1),
            },
            new[]
            {
                new ModeSnapshot(1, 1, adapter, 1920, 1080, 32, 0, 0, 1920, 1080, 60, 1),
                new ModeSnapshot(2, 2, adapter, 1920, 1080, 32, 1920, 0, 1920, 1080, 50, 1),
            },
            TopologyKind.Extended,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }

    /// <summary>
    /// 一份残留的 <c>pending-topology.json</c>（S2 用）。<c>phase</c> 用 <see cref="PendingPhase.Applied"/>：
    /// 这是唯一"已经动过拓扑、还没提交"的状态，也是看门狗兜底唯一该动手的那种。
    /// </summary>
    public static PendingTopology Pending()
    {
        var backup = Backup();
        return new PendingTopology(
            Version: 1,
            TimestampUtc: new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero),
            DeadlineUtc: new DateTimeOffset(2026, 10, 30, 9, 0, 20, TimeSpan.Zero),
            Phase: PendingPhase.Applied,
            UiPid: 4321,
            UiSessionId: 1,
            Topology: TopologyKind.ExternalOnly,
            Paths: backup.Paths,
            Modes: backup.Modes,
            Crc32: 0xDEAD_BEEF);
    }
}

/// <summary>
/// 可脚本化的显示平台桩：计数器 + 调用序列 + "受理了但拓扑没变"的形态。
/// </summary>
/// <remarks>
/// <b>为什么要有调用序列而不只是计数器</b>：AT-8 的判据是"顺序"（看门狗确认必须在
/// <c>ShowOnlyExternal</c> 之前、读回必须在之后），只有顺序能证明编排没有把 S1/S6 调换。
/// 计数只能证明"都调了"。
/// </remarks>
internal sealed class StubDisplayPlatform : IDisplayPlatform
{
    public bool IsGFlip { get; set; } = true;
    public bool AutoMapTouch { get; set; } = true;
    public bool SetAutoMapTouch(bool enabled) { AutoMapTouch = enabled; return true; }

    /// <summary>按发生顺序记录的调用名。</summary>
    public List<string> Calls { get; } = new();

    /// <summary>当前显示状态（<c>ShowOnly*</c> 成功后由用例改写）。</summary>
    public DisplayState State { get; set; } = DisplayTestData.State(new[] { DisplayTestData.Internal() });

    /// <summary>当前触控绑定视图。</summary>
    public IReadOnlyList<TouchBindingView> Bindings { get; set; } = Array.Empty<TouchBindingView>();

    /// <summary>
    /// <c>ShowOnlyExternal</c> 之后的状态。<c>null</c> = 端口"受理了但拓扑没变"，
    /// 这正是 AT-6 要构造的"读回不符"形态。
    /// </summary>
    public DisplayState? StateAfterExternal { get; set; }

    /// <summary><c>ShowOnlyInternal</c> 之后的状态；<c>null</c> 同义。</summary>
    public DisplayState? StateAfterInternal { get; set; }

    /// <summary><c>BindTouchTo</c> 成功后的绑定视图；<c>null</c> = 端口不改绑定。</summary>
    public IReadOnlyList<TouchBindingView>? BindingsAfterBind { get; set; }

    public DisplayOperationResult SetModeResult { get; set; } = DisplayOperationResult.Success("已设置");

    public DisplayOperationResult ShowExternalResult { get; set; } = DisplayOperationResult.Success("已切换");

    public DisplayOperationResult ShowInternalResult { get; set; } = DisplayOperationResult.Success("已切换");

    public DisplayOperationResult BindResult { get; set; } = DisplayOperationResult.Success("已绑定");

    public DisplayOperationResult RestoreResult { get; set; } = DisplayOperationResult.Success("已恢复");

    /// <summary>S4a 的结果（SDS §4.7 第 7 条：失败时服务不得进入 S5）。</summary>
    public DisplayOperationResult CaptureResult { get; set; } = DisplayOperationResult.Success("已写入快照");

    /// <summary>S2 的残留 pending；<c>null</c> = 干净启动。</summary>
    public PendingTopology? Pending { get; set; }

    /// <summary>S2 的结果（只有 <see cref="Pending"/> 非空时才会被调用）。</summary>
    public DisplayOperationResult ResolvePendingResult { get; set; } = DisplayOperationResult.Success("已解决");

    /// <summary>S9 的结果。</summary>
    public DisplayOperationResult CommitPendingResult { get; set; } = DisplayOperationResult.Success("已提交");

    public DisplayConfigBackup? Backup { get; set; }

    public bool WatchdogAlive { get; set; } = true;

    public int SetModeCalls { get; private set; }

    public int ShowOnlyExternalCalls { get; private set; }

    public int ShowOnlyInternalCalls { get; private set; }

    /// <summary>
    /// 阶段 A（<c>SetExtendedTopology</c>）的结果。默认成功：多数用例关心的是阶段 B 与六条校验。
    /// </summary>
    public DisplayOperationResult SetExtendedTopologyResult { get; set; } =
        DisplayOperationResult.Success("已点亮扩展", "rc=0");

    /// <summary>阶段 A 之后的状态；<c>null</c> = 不改状态。</summary>
    public DisplayState? StateAfterStageA { get; set; }

    /// <summary>摆位之后的状态（每次 <c>ApplyPositions</c> 都会写入）；<c>null</c> = 不改状态。</summary>
    public DisplayState? StateAfterPositions { get; set; }

    /// <summary><see cref="PositionApplyMode.Exact"/> 的结果。</summary>
    public DisplayOperationResult ExactResult { get; set; } =
        DisplayOperationResult.Success("已精确摆位", "allow-changes=false");

    /// <summary><see cref="PositionApplyMode.AllowChanges"/> 的结果。</summary>
    public DisplayOperationResult AllowChangesResult { get; set; } =
        DisplayOperationResult.Success("已摆位（系统微调）", "allow-changes=true");

    /// <summary><see cref="PositionApplyMode.Persist"/> 的结果。</summary>
    public DisplayOperationResult PersistResult { get; set; } =
        DisplayOperationResult.Success("已落库", "allow-changes=false");

    public int SetExtendedTopologyCalls { get; private set; }

    /// <summary>每一次摆位用的档位（按发生顺序）。</summary>
    public List<PositionApplyMode> PositionModes { get; } = new();

    /// <summary>每一次摆位收到的坐标（按发生顺序，与 <see cref="PositionModes"/> 同序）。</summary>
    public List<IReadOnlyList<DisplayPositionTarget>> PositionCalls { get; } = new();


    public int BindTouchToCalls { get; private set; }

    public int RestoreFromBackupCalls { get; private set; }

    public int CaptureBackupCalls { get; private set; }

    public int ResolvePendingCalls { get; private set; }

    public int CommitPendingCalls { get; private set; }

    /// <summary>最近一次 <c>BindTouchTo</c> 的目标（AT-9 要断言"绑的是小屏"）。</summary>
    public DisplayTarget? LastBindTarget { get; private set; }

    /// <summary>最近一次 <c>BindTouchTo</c> 收到的<b>设备子集</b>（§4.7 第 6 条）。</summary>
    public IReadOnlyList<TouchDeviceView>? LastBindDevices { get; private set; }

    /// <summary>
    /// 最近一次 <c>ShowOnlyExternal</c> 收到的预期 targetId（#79.7 的比对基准）。
    /// </summary>
    public uint? LastExpectedTargetId { get; private set; }

    /// <summary>最近一次 <c>SetMode</c> 的入参。</summary>
    public (int Width, int Height)? LastSetMode { get; private set; }

    /// <summary>
    /// 最近一次 <c>SetMode</c> 收到的<b>目标屏</b>（SDS §5.8 互锁第 3 条：锁定模式下必须钉住内置屏）。
    /// </summary>
    /// <remarks>
    /// 只记尺寸判不出"改的是哪块屏"——两块屏都可能被要求改成 1920×1080，而互锁要的恰恰是
    /// "落点必须是内置屏"。没有这个字段，那条互锁在 395 上无法验证。
    /// </remarks>
    public DisplayTarget? LastSetModeTarget { get; private set; }

    /// <summary>注入后 <see cref="ReadState"/> 抛此异常（验证 X1 审核 P1-1 的收敛壳；null = 正常）。</summary>
    public Exception? ReadStateException { get; set; }

    public DisplayState ReadState()
    {
        Calls.Add("ReadState");
        if (ReadStateException is not null)
        {
            throw ReadStateException;
        }

        return State;
    }

    public IReadOnlyList<TouchBindingView> ReadTouchBindings()
    {
        Calls.Add("ReadTouchBindings");
        return Bindings;
    }

    public DisplayOperationResult SetMode(DisplayTarget display, int width, int height)
    {
        SetModeCalls++;
        LastSetMode = (width, height);
        LastSetModeTarget = display;
        Calls.Add($"SetMode({width}x{height})");
        return SetModeResult;
    }

    /// <summary>带 pending 的分辨率设置结果（B3b-1）。</summary>
    public DisplayOperationResult SetModeWithPendingResult { get; set; } =
        DisplayOperationResult.Success("已切换（pending=mode）");

    public int SetModeWithPendingCalls { get; private set; }

    /// <summary>最近一次带 pending 的设置的入参尺寸。</summary>
    public (int Width, int Height)? LastSetModeWithPending { get; private set; }

    /// <summary>最近一次带 pending 的设置的目标屏（互锁 3：锁定模式下必须钉住内置屏）。</summary>
    public DisplayTarget? LastSetModeWithPendingTarget { get; private set; }

    /// <summary>按 pending 恢复旧模式的结果（B3b-1）。</summary>
    public DisplayOperationResult RestorePendingModeResult { get; set; } = DisplayOperationResult.Success("已恢复旧模式");

    public int RestorePendingModeCalls { get; private set; }

    public DisplayOperationResult SetModeWithPending(DisplayTarget display, int width, int height)
    {
        SetModeWithPendingCalls++;
        LastSetModeWithPending = (width, height);
        LastSetModeWithPendingTarget = display;
        Calls.Add($"SetModeWithPending({width}x{height})");
        return SetModeWithPendingResult;
    }

    public DisplayOperationResult RestorePendingMode()
    {
        RestorePendingModeCalls++;
        Calls.Add("RestorePendingMode");
        return RestorePendingModeResult;
    }

    public DisplayOperationResult ShowOnlyExternal(uint? expectedTargetId = null)
    {
        ShowOnlyExternalCalls++;
        LastExpectedTargetId = expectedTargetId;
        Calls.Add("ShowOnlyExternal");
        if (StateAfterExternal is not null)
        {
            State = StateAfterExternal;
        }

        return ShowExternalResult;
    }

    public DisplayOperationResult ShowOnlyInternal()
    {
        ShowOnlyInternalCalls++;
        Calls.Add("ShowOnlyInternal");
        if (StateAfterInternal is not null)
        {
            State = StateAfterInternal;
        }

        return ShowInternalResult;
    }

    public DisplayOperationResult SetExtendedTopology()
    {
        SetExtendedTopologyCalls++;
        Calls.Add("SetExtendedTopology");
        if (StateAfterStageA is not null)
        {
            State = StateAfterStageA;
        }

        return SetExtendedTopologyResult;
    }

    public DisplayOperationResult ApplyPositions(
        IReadOnlyList<DisplayPositionTarget> positions,
        PositionApplyMode mode)
    {
        PositionModes.Add(mode);
        PositionCalls.Add(positions);
        Calls.Add($"ApplyPositions({mode})");

        if (StateAfterPositions is not null)
        {
            State = StateAfterPositions;
        }

        return mode switch
        {
            PositionApplyMode.Exact => ExactResult,
            PositionApplyMode.AllowChanges => AllowChangesResult,
            PositionApplyMode.Persist => PersistResult,
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
    }

    public DisplayOperationResult BindTouchTo(DisplayTarget display, IReadOnlyList<TouchDeviceView> devices)
    {
        BindTouchToCalls++;
        LastBindTarget = display;
        LastBindDevices = devices;
        Calls.Add($"BindTouchTo({display.GdiDeviceName}:{devices.Count})");
        if (BindingsAfterBind is not null)
        {
            Bindings = BindingsAfterBind;
        }

        return BindResult;
    }

    public DisplayOperationResult CaptureBackup()
    {
        CaptureBackupCalls++;
        Calls.Add("CaptureBackup");
        return CaptureResult;
    }

    public PendingTopology? ReadPending()
    {
        Calls.Add("ReadPending");
        return Pending;
    }

    public DisplayOperationResult ResolvePending()
    {
        ResolvePendingCalls++;
        Calls.Add("ResolvePending");
        return ResolvePendingResult;
    }

    public DisplayOperationResult CommitPending()
    {
        CommitPendingCalls++;
        Calls.Add("CommitPending");
        return CommitPendingResult;
    }

    public DisplayConfigBackup? ReadBackup()
    {
        Calls.Add("ReadBackup");
        return Backup;
    }

    public DisplayOperationResult RestoreFromBackup()
    {
        RestoreFromBackupCalls++;
        Calls.Add("RestoreFromBackup");
        return RestoreResult;
    }

    public bool IsWatchdogAlive()
    {
        Calls.Add("IsWatchdogAlive");
        return WatchdogAlive;
    }
}

/// <summary>临时日志文件（用完即删，用例之间不共享状态）。</summary>
internal sealed class TempLogFile : IDisposable
{
    public TempLogFile()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "aoostar-display-tests",
            Guid.NewGuid().ToString("N") + ".log");
    }

    public string Path { get; }

    public DisplayActionLog CreateLog(TimeProvider? time = null) => new(Path, time);

    public IReadOnlyList<string> Lines() =>
        File.Exists(Path) ? File.ReadAllLines(Path) : Array.Empty<string>();

    public void Dispose()
    {
        // 轮转用例会留下 .log.1 … .log.4，一并清掉：临时目录里残留分卷会让下一次
        // "目录里有哪些文件"的断言变成随执行顺序通过的假阳性。
        for (var index = 0; index <= DisplayActionLog.VolumeCount; index++)
        {
            var volume = index == 0 ? Path : Path + "." + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (File.Exists(volume))
            {
                File.Delete(volume);
            }
        }
    }
}

/// <summary>服务的完整装配（真实服务 + 真实日志到临时文件 + 假时钟 + 桩平台）。</summary>
internal sealed class DisplayHarness : IDisposable
{
    private readonly TempLogFile _temp = new();

    public DisplayHarness()
    {
        Log = _temp.CreateLog(Time);

        // 生产必须注入真实值（#81.3），测试里用可切换的标志位，默认"本地会话"。
        Service = new DisplaySessionService(Platform, Log, Time, () => RemoteSession,
            ms => { OnPanelDelay?.Invoke(ms); return Task.CompletedTask; });
    }

    public Action<int>? OnPanelDelay { get; set; }
    public StubDisplayPlatform Platform { get; } = new();

    public FakeTimeProvider Time { get; } = new(TestData.At);

    /// <summary>远程会话标志（对应 <c>SM_REMOTESESSION</c> 的委托取值）。</summary>
    public bool RemoteSession { get; set; }

    public DisplayActionLog Log { get; }

    public DisplaySessionService Service { get; }

    public IReadOnlyList<string> LogLines => _temp.Lines();

    /// <summary>调用序列里某次调用的下标；不存在返回 -1。</summary>
    public int IndexOf(string call) => Platform.Calls.IndexOf(call);

    /// <summary>同一形态的调用可能出现多次，取最后一次的下标。</summary>
    public int LastIndexOf(string call) => Platform.Calls.LastIndexOf(call);

    public void Dispose() => _temp.Dispose();
}

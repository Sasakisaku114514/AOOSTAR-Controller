using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.Infrastructure.Display;
using AOOSTAR.UI.Services;

namespace AOOSTAR.UI;

/// <summary>
/// <c>--selftest &lt;json 路径&gt;</c>：在**真实会话**里跑 M6x 的 C 类判据并落 JSON（排障/验收开关）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么把判定放进 UI 而不是外部探针</b>：C1/C8 的判据对象是"这个窗口"（整屏矩形、任务栏遮挡、
/// 脱屏自愈），外部探针拿不到同一份 WPF 状态；而 C2/C3/C5a 需要**计数**平台调用，只有在本进程里
/// 包一层装饰器才能证明"零调用"，外部只能看结果看不到调用次数。
/// </para>
/// <para>
/// <b>为什么判据只用只读或负向动作</b>：C5a 是"无物理外接 → 禁用"的负分支，
/// 断言的是"没有调用切换"；真正会改拓扑的 C5b 要等 HDMI 负载件，本模式**绝不**去改拓扑/分辨率。
/// 唯一的写动作是 C8 把自己的窗口挪到屏外，随后等 UI 自己搬回来（SDS #73.7 的行为），
/// 结束时若仍不在屏内则主动摆回，避免把用户留在一屏之外。
/// </para>
/// <para>
/// 本类属于诊断路径，与生产启动路径共用同一套 <see cref="DisplaySessionService"/> 与计数装饰器，
/// 不复制任何业务判定（否则测的就不是产品代码）。
/// </para>
/// </remarks>
internal static class SelfTest
{
    /// <summary>跑完全部判据并把结果写到 <paramref name="outputPath"/>。</summary>
    public static async Task RunAsync(Window window, string outputPath)
    {
        var checks = new List<Check>();
        var log = new DisplayActionLog(Path.Combine(DisplayStateFiles.DefaultDirectory, "ui-actions.log"));
        var counting = new CountingPlatform(Win32DisplayPlatform.CreateDefault());
        var service = new DisplaySessionService(
            counting, log, TimeProvider.System, SessionEnvironment.IsRemoteSession);

        // 窗口刚 Show 时 GetWindowRect 还是 (0,0,0,0)、GetDpiForWindow 还是 0（395 实测），
        // 必须先等宿主把布局与 DPI 落定，否则 C1 会量到假值。
        await Task.Delay(2500).ConfigureAwait(true);

        var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var state = counting.ReadState();
        var builtIn = state.BuiltIn;

        // 【诊断】ReadState 收敛成空状态时（NoActiveDisplay/NoBuiltIn 连锁），必须能区分
        // "QDC 本身失败" 与 "QDC 成功但 BuildState 抛异常被吞"——两者的修法完全不同。
        // 这里直接调最底层的 GetDisplayConfigBufferSizes（无结构体、无封送风险），rc 就是铁证。
        var diagRc = NativeDisplayMethodsProbe.GetDisplayConfigBufferSizes(1, out var diagPaths, out var diagModes);
        Record(checks, "DIAG-qdc-buffersizes", diagRc == 0 && diagPaths > 0,
            "rc=" + diagRc + " paths=" + diagPaths + " modes=" + diagModes
            + " smMonitors=" + NativeUi.GetSystemMetrics(80)
            + " stateTargets=" + state.AllTargets.Count + " stateActive=" + state.ActiveTargets.Count
            + " topology=" + state.Topology
            + " readDiag=" + string.Join(" | ", Win32DisplayPlatform.SnapshotReadDiagnostics()));

        Record(checks, "C1-window-session", window.IsVisible && hwnd != IntPtr.Zero,
            "session=" + Environment.UserName + " hwnd=0x" + hwnd.ToString("X"));

        // C1：整屏矩形（含任务栏），而不是工作区
        if (builtIn is not null && SessionEnvironment.TryGetWindowRect(hwnd, out var rect))
        {
            var expected = builtIn.Bounds;
            Record(checks, "C1-fullscreen-rect",
                rect.Left == expected.Left && rect.Top == expected.Top
                && rect.Right == expected.Right && rect.Bottom == expected.Bottom,
                "window=" + rect + " display=" + expected + " (" + builtIn.GdiDeviceName + ")");
        }
        else
        {
            Record(checks, "C1-fullscreen-rect", false, "无法取窗口矩形或未识别内置屏");
        }

        // C1：任务栏区域（工作区之外的那条）必须点到自己，否则"占满整屏"只是尺寸对。
        // 370 实测：无人交互时任务栏会在 Topmost 带内反超非前台窗口（z 序竞态）——
        // 判据的本意是"用户点屏幕时界面在最上"，所以先模拟一次点击把窗口带到前台再测。
        if (builtIn is not null && NativeUi.GetSystemMetrics(NativeUi.SmCxScreen) > 0)
        {
            var probeX = builtIn.Bounds.Left + builtIn.Bounds.Width / 2;
            var probeY = builtIn.Bounds.Bottom - 8;
            var hit = NativeUi.WindowFromPoint(new NativeUi.PointStruct { X = probeX, Y = probeY });
            if (hit != hwnd)
            {
                // 点窗口中心（物理坐标 → SendInput 的 0..65535 归一化坐标），激活后复测一次。
                InputInjector.Click(builtIn.Bounds.Left + builtIn.Bounds.Width / 2,
                    builtIn.Bounds.Top + builtIn.Bounds.Height / 2);
                await Task.Delay(600).ConfigureAwait(true);
                hit = NativeUi.WindowFromPoint(new NativeUi.PointStruct { X = probeX, Y = probeY });
            }

            Record(checks, "C1-covers-taskbar", hit == hwnd,
                "probe=(" + probeX + "," + probeY + ") hit=0x" + hit.ToString("X") + " self=0x" + hwnd.ToString("X")
                + " (点击激活后复测)");
        }

        // V1（SDS §2.1 / §2.8 行 3）：界面实际的<b>净比</b>（设计单位 → 物理像素）必须等于
        // min(1, 物理宽/1920)。renderScale 只是"排版倍数"，它等于 0.8 并不代表界面变小了——
        // 1920 物理宽 @125% 的 renderScale=0.8、净比=1.00，物理尺寸与 100% 完全一致。
        //
        // 为什么不再断言公式常量：M7 首版这里断言旧缩放公式（<c>UiScalePolicy</c> 的 Compute，
        // 已随 D1 删除）算出的 2.5，而产品路径走的是 <see cref="UiScaleScope"/>（1:1 下恒 1.0）——
        // 公式与界面脱节，断言恒真/恒假都与用户看到的画面无关，形成了 false-green（已在 M7 记录）。
        // 现在读的是产品自己赋给根容器的那两个量（Scale / DpiScale），再与本次实测的物理宽交叉验证。
        SessionEnvironment.TryGetDpiScale(hwnd, out var dpiScale);
        SessionEnvironment.TryGetPhysicalSize(hwnd, out var physicalWidth, out var physicalHeight);

        var scaleLive = (window as MainWindow)?.ScaleScope;
        var liveScale = scaleLive?.Scale ?? double.NaN;
        var liveDpi = scaleLive?.DpiScale ?? double.NaN;
        var liveNet = liveScale * liveDpi;

        // 期望净比：只由物理宽决定（物理宽 ≥1920 → 1；<1920 → 比例）。±1e-6 是浮点容差，
        // 不是"允许差一点"——净比差 1e-6 肉眼不可见，差 1e-3 就已经是把 1920 排成 1918 了。
        var expectedNet = Math.Min(1.0, physicalWidth / (double)UiScaleScope.DesignWidthPx);

        Record(checks, "V1-scale-live",
            scaleLive is not null
            // 不再加 "liveNet == scaleLive.NetScale" 那一句：liveNet 就是 Scale×Dpi，
            // 与 NetScale 是同一个表达式的两种写法，恒真——看起来在交叉验证，实际什么也没验。
            && Math.Abs(liveNet - expectedNet) < 1e-6,
            "render=" + liveScale.ToString("F4")
            + " net=" + liveNet.ToString("F4")
            + " reportedNet=" + (scaleLive?.NetScale ?? double.NaN).ToString("F4")
            + " expectedNet=min(1," + physicalWidth + "/" + UiScaleScope.DesignWidthPx + ")=" + expectedNet.ToString("F4")
            + " dpi=" + dpiScale.ToString("F4")
            + " physical=" + physicalWidth + "x" + physicalHeight);

        // V1（SDS §2.8 行 3）：缩放链路的<b>前置条件</b>只剩"两个量能取到正数"。
        // 旧版断言 dpi==1 且窗口 1920×1080——那是把"只在 100% 档成立"当成契约，
        // 200% 档（960 DIP / 1920 物理）必然红，而那一档恰恰是新契约要支持的形态。
        // 现在 dpi 与物理宽都合法就够了：净比由 V1-scale-live 单独判。
        var windowDpi = NativeUi.GetDpiForWindow(hwnd);
        Record(checks, "V1-dpi-precondition",
            dpiScale > 0 && physicalWidth == 1920 && physicalHeight == 1080,
            "GetDpiForWindow=" + windowDpi + " dpiScale=" + dpiScale.ToString("F4")
            + " window=" + physicalWidth + "x" + physicalHeight
            + " 期望=dpiScale>0 且 物理 1920x1080（全屏态；任意 DPI 档都必须过，窗口化排障态由 C1 单独判）"); // i18n:ignore selftest 证据串

        // F1（SDS §5.8 互锁表 + §2.8 行 3）：判据是"设计单位 → 物理像素的净比 = 1"，
        // <b>不再</b>要求"根容器上没有变换"。125%/150% 档上 renderScale 挂 0.8/0.667 的
        // LayoutTransform 恰恰是正确实现（0.8 × 1.25 = 1），旧判据会在这些档上误红，
        // 而它想保证的那件事（元素物理尺寸不变）由净比直接表达。
        var scaleRoot = (window as MainWindow)?.ScaleRootElement;
        var rootTransform = scaleRoot?.LayoutTransform;
        var netDetail = "净比=" + liveNet.ToString("F4") // i18n:ignore 诊断证据串（与下一行同一句）
            + " 判据=净比必须为 1（与是否挂变换无关）" // i18n:ignore selftest 证据串
            + " transform=" + (rootTransform is null ? "<null>" : rootTransform.GetType().Name)
            + " ScaleX=" + (rootTransform is ScaleTransform probe ? probe.ScaleX.ToString("F4") : "—")
            + " render=" + liveScale.ToString("F4")
            + " dpi=" + dpiScale.ToString("F4")
            + " root=" + (scaleRoot?.ActualWidth ?? 0).ToString("F0") + "x" + (scaleRoot?.ActualHeight ?? 0).ToString("F0")
            + " windowDips=" + window.ActualWidth.ToString("F0") + "x" + window.ActualHeight.ToString("F0");

        Record(checks, "V1-scale-is-identity", Math.Abs(liveNet - 1.0) < 1e-6, netDetail);

        // C2：已经是 1920×1080 → 必须零调用 SetMode（幂等，不闪屏）
        var resolution = await service.ApplyNativeResolutionAsync().ConfigureAwait(true);
        Record(checks, "C2-resolution-idempotent",
            resolution.Ok && counting.SetModeCalls == 0,
            "code=" + resolution.Code + " SetModeCalls=" + counting.SetModeCalls
            + " mode=" + (builtIn?.CurrentMode?.ToString() ?? "<null>"));

        // C3：绑定基线（事实，不计达成）——两个 TOUCH 设备的映射与物理性
        var bindings = counting.ReadTouchBindings();
        var baseline = string.Join(" | ", bindings.Select(b =>
            b.Device.ProductName + " physical=" + b.Device.IsPhysicalHid + " -> " + (b.MappedGdiName ?? "<unmapped>")));
        Record(checks, "C3-binding-baseline", bindings.Count > 0,
            baseline + " touchDiag=" + string.Join(" | ", Win32TouchBinding.SnapshotTouchDiagnostics())
            + " platDiag=" + string.Join(" | ", Win32DisplayPlatform.SnapshotReadDiagnostics()
                .Where(d => d.Contains("touch"))));

        // C11：默认集合不得包含虚拟/远程触控（370 实测存在 \??\VIRTUAL_DIGITIZER）
        var virtualOnes = bindings.Where(b => !b.Device.IsPhysicalHid).Select(b => b.Device.ProductName).ToList();
        Record(checks, "C11-virtual-excluded", virtualOnes.Count == 0 || !bindings.Any(b =>
                b.Device.IsPhysicalHid == false && b.MappedGdiName == builtIn?.GdiDeviceName),
            "非物理设备=" + (virtualOnes.Count == 0 ? "<none>" : string.Join(",", virtualOnes)));

        // C3：已全部绑在小屏 → 一键绑定必须零调用 BindTouchTo
        var bind = await service.BindTouchToBuiltInAsync().ConfigureAwait(true);
        Record(checks, "C3-bind-idempotent",
            bind.Ok && counting.BindTouchToCalls == 0,
            "code=" + bind.Code + " BindTouchToCalls=" + counting.BindTouchToCalls
            + " evidence=" + string.Join(";", bind.Evidence));

        // C5a/F3（SDS §5.8 互锁表末行）：F3 的<b>前置</b>不再是"必须只有内置屏"——
        // "拓扑为仅内置或扩展均可"。扩展态下物理外接存在，开关的语义就是"关闭自带屏"，
        // 那是一次真实的拓扑写入；本模式<b>绝不</b>改拓扑，因此这一项记为<b>跳过</b>而不是通过。
        // 旧版在这里记 <c>Record(true)</c>：汇总里与"真的验过且过了"完全一样，370 上等于
        // 这一条根本不存在（审核 M4）。跳过必须有自己的状态，能在 JSON 与汇总行里被看见。
        // 只在"没有物理外接"时跑负分支：那正是 F3 要证明的"禁用且零调用"。
        var hasPhysicalExternal = state.PhysicalExternalTargets.Count > 0;
        if (hasPhysicalExternal)
        {
            checks.Add(ExternalNegativeSkipped(state.PhysicalExternalTargets.Count, state.Topology));
        }
        else
        {
            var toggle = await service.ToggleBuiltInDisplayAsync().ConfigureAwait(true);
            Record(checks, "C5a-no-external-disabled",
                toggle.Code == DisplayCode.NoExternalDisplay && counting.ShowOnlyExternalCalls == 0
                && counting.ShowOnlyInternalCalls == 0,
                "code=" + toggle.Code + " showExternal=" + counting.ShowOnlyExternalCalls
                + " showInternal=" + counting.ShowOnlyInternalCalls
                + " physicalExternal=" + state.PhysicalExternalTargets.Count
                + " hasVirtual=" + state.HasVirtualExternal);
        }

        Record(checks, "C5-watchdog-alive", counting.IsWatchdogAlive(),
            "IsWatchdogAlive=" + counting.IsWatchdogAlive());

        // C8：把窗口挪到屏外 → 2 s 自检应把它搬回活动屏（SDS #73.7）
        var moved = NativeUi.SetWindowPos(hwnd, IntPtr.Zero, -6000, -6000, physicalWidth, physicalHeight,
            NativeUi.SwpNoZOrder | NativeUi.SwpNoActivate);
        await Task.Delay(3200).ConfigureAwait(true);
        var backHome = SessionEnvironment.IsAttachedToAnyMonitor(hwnd);
        SessionEnvironment.TryGetWindowRect(hwnd, out var afterRect);
        Record(checks, "C8-offscreen-selfheal", moved && backHome,
            "moved=" + moved + " attachedAfter=" + backHome + " rectAfter=" + afterRect);

        if (!backHome && builtIn is not null)
        {
            // 自愈没发生也必须把窗口摆回，否则用户会停在一屏之外看不到界面。
            NativeUi.SetWindowPos(hwnd, IntPtr.Zero, builtIn.Bounds.Left, builtIn.Bounds.Top,
                builtIn.Bounds.Width, builtIn.Bounds.Height,
                NativeUi.SwpNoZOrder | NativeUi.SwpNoActivate);
            Record(checks, "C8-manual-restore", true, "自愈未发生，已手动摆回");
        }

        var payload = new
        {
            ts = DateTimeOffset.UtcNow.ToString("o"),
            session = Process.GetCurrentProcess().SessionId,
            user = Environment.UserName,
            remoteSession = SessionEnvironment.IsRemoteSession(),
            dpiScale,
            physicalWidth,
            physicalHeight,
            // ok 仍是"这一条过了没有"（跳过 = false），另外给 skipped/status 两个新字段：
            // 现有消费方（tools/selftest_370.py 只读 V1-* 的 ok）不受影响，
            // 而"没跑"与"跑失败"从此在 JSON 里可区分。
            checks = checks.Select(c => new
            {
                id = c.Id,
                ok = c.Ok,
                skipped = c.Skipped,
                status = c.Status.ToString(),
                detail = c.Detail,
            }),
            summary = new
            {
                total = checks.Count,
                passed = checks.Count(c => c.Status == CheckStatus.Passed),
                failed = checks.Count(c => c.Status == CheckStatus.Failed),
                // 跳过单独计数：混进 passed 就等于把"没验"写成"验过了"。
                skipped = checks.Count(c => c.Status == CheckStatus.Skipped),
            },
        };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine("selftest write failed: " + ex.GetType().Name);
        }

        window.Dispatcher.Invoke(
            () => System.Windows.Application.Current.Shutdown(
                checks.All(c => c.Status != CheckStatus.Failed) ? 0 : 3),
            DispatcherPriority.Normal);
    }

    /// <summary>
    /// 有物理外接时 F3 的结论：<b>跳过</b>（不是通过），并写明原因。
    /// </summary>
    /// <param name="physicalExternalCount">读回里的物理外接数。</param>
    /// <param name="topology">读回里的拓扑。</param>
    /// <remarks>
    /// 抽成可测的工厂：这条判据在 370 上的<b>常态</b>就是"跳过"（机器接着外接屏），
    /// 若只断言"有外接时 bool 为真"，它和"真的验过"永远分不开——那正是审核 M4 指出的假绿。
    /// </remarks>
    internal static Check ExternalNegativeSkipped(int physicalExternalCount, TopologyKind topology) =>
        new(
            "C5a-no-external-disabled",
            CheckStatus.Skipped,
            "physicalExternal=" + physicalExternalCount + " topology=" + topology
            + " 原因=物理外接存在，该项由显示区接管（F3 只验证无外接时的负分支，本模式不改拓扑）"); // i18n:ignore 诊断证据串

    private static void Record(List<Check> checks, string id, bool ok, string detail) =>
        checks.Add(new Check(id, ok ? CheckStatus.Passed : CheckStatus.Failed, detail));

    /// <summary>一条判据的结论。<b>跳过是有别于通过与失败的第三态</b>。</summary>
    /// <param name="Id">判据 id（与 SDS 的 C 类编号对应）。</param>
    /// <param name="Status">通过 / 失败 / 跳过。</param>
    /// <param name="Detail">证据串。</param>
    /// <remarks>
    /// <b>为什么不是三个 bool</b>：三态用枚举表达后，<c>switch</c> 会强制每个分支都被处理，
    /// 而"跳过却算通过"这类混淆在枚举上写不出来。JSON 里同时给 <c>ok</c>（向后兼容）、
    /// <c>skipped</c> 与 <c>status</c>，老消费方读 ok 不会崩。
    /// </remarks>
    internal sealed record Check(string Id, CheckStatus Status, string Detail)
    {
        /// <summary>这一条是否通过（跳过为 <c>false</c>）。</summary>
        public bool Ok => Status == CheckStatus.Passed;

        /// <summary>这一条是否因前置不成立而未执行。</summary>
        public bool Skipped => Status == CheckStatus.Skipped;
    }

    /// <summary>自检判据的三态。</summary>
    internal enum CheckStatus
    {
        /// <summary>判据成立。</summary>
        Passed,

        /// <summary>判据不成立。</summary>
        Failed,

        /// <summary>前置不成立，本模式不执行（<b>不等于通过</b>）。</summary>
        Skipped,
    }

    /// <summary>
    /// 自检专用的输入注入（把全屏窗口带到前台）。
    /// </summary>
    /// <remarks>
    /// 只用于复测"盖住任务栏"：点击目标是自己这块全屏窗口的中心，属于会话内常规输入，
    /// 不涉及 UIPI 越权，也不改变任何显示配置。
    /// </remarks>
    private static class InputInjector
    {
        private const uint MouseMove = 0x0001;
        private const uint MouseLeftDown = 0x0002;
        private const uint MouseLeftUp = 0x0004;
        private const uint MouseAbsolute = 0x8000;

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint DwFlags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public MouseInput Mi;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, [MarshalAs(UnmanagedType.LPArray, SizeConst = 3)] Input[] pInputs, int cbSize);

        public static void Click(int physicalX, int physicalY)
        {
            var nx = physicalX * 65535 / NativeUi.GetSystemMetrics(0);
            var ny = physicalY * 65535 / NativeUi.GetSystemMetrics(1);
            var inputs = new[]
            {
                new Input { Type = 0, Mi = new MouseInput { Dx = nx, Dy = ny, DwFlags = MouseMove | MouseAbsolute } },
                new Input { Type = 0, Mi = new MouseInput { DwFlags = MouseLeftDown } },
                new Input { Type = 0, Mi = new MouseInput { DwFlags = MouseLeftUp } },
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        }
    }

    /// <summary>
    /// 自检专用的最小 P/Invoke（只读、无结构体封送）。
    /// </summary>
    /// <remarks>
    /// 不能复用 <c>NativeDisplayMethods</c>：它是 internal。这里的签名与
    /// Infrastructure 的声明逐字一致，仅用于把"平台读失败"钉到具体 rc 上。
    /// </remarks>
    private static class NativeDisplayMethodsProbe
    {
        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetDisplayConfigBufferSizes(
            uint flags,
            out uint numPathArrayElements,
            out uint numModeInfoArrayElements);
    }

    /// <summary>
    /// 计数装饰器：只转发到真实平台，额外记调用次数。
    /// </summary>
    /// <remarks>
    /// "零调用"这类判据无法从结果反推（一个幂等实现和一个真调用后恰好没变的实现，结果一样），
    /// 所以必须在调用边界上数。装饰器只加计数，不改语义，保证测的是产品代码本身。
    /// </remarks>
    private sealed class CountingPlatform : IDisplayPlatform
    {
        private readonly IDisplayPlatform _inner;

        public CountingPlatform(IDisplayPlatform inner) => _inner = inner;

        public int SetModeCalls { get; private set; }

        public bool IsGFlip => _inner.IsGFlip;
        public bool AutoMapTouch => _inner.AutoMapTouch;
        public int BindTouchToCalls { get; private set; }

        public int ShowOnlyExternalCalls { get; private set; }

        public int ShowOnlyInternalCalls { get; private set; }

        public int SetExtendedTopologyCalls { get; private set; }

        public int ApplyPositionsCalls { get; private set; }

        public DisplayState ReadState() => _inner.ReadState();

        public IReadOnlyList<TouchBindingView> ReadTouchBindings() => _inner.ReadTouchBindings();

        public DisplayOperationResult SetMode(DisplayTarget display, int width, int height)
        {
            SetModeCalls++;
            return _inner.SetMode(display, width, height);
        }

        public DisplayOperationResult ShowOnlyExternal(uint? expectedTargetId = null)
        {
            ShowOnlyExternalCalls++;
            return _inner.ShowOnlyExternal(expectedTargetId);
        }

        public DisplayOperationResult ShowOnlyInternal()
        {
            ShowOnlyInternalCalls++;
            return _inner.ShowOnlyInternal();
        }

        public DisplayOperationResult SetExtendedTopology()
        {
            SetExtendedTopologyCalls++;
            return _inner.SetExtendedTopology();
        }

        public DisplayOperationResult ApplyPositions(
            IReadOnlyList<DisplayPositionTarget> positions,
            PositionApplyMode mode)
        {
            ApplyPositionsCalls++;
            return _inner.ApplyPositions(positions, mode);
        }

        public DisplayOperationResult BindTouchTo(DisplayTarget display, IReadOnlyList<TouchDeviceView> devices)
        {
            BindTouchToCalls++;
            return _inner.BindTouchTo(display, devices);
        }

        public DisplayOperationResult CaptureBackup() => _inner.CaptureBackup();

        public PendingTopology? ReadPending() => _inner.ReadPending();

        public DisplayOperationResult ResolvePending() => _inner.ResolvePending();

        public DisplayOperationResult CommitPending() => _inner.CommitPending();

        public DisplayConfigBackup? ReadBackup() => _inner.ReadBackup();

        public DisplayOperationResult RestoreFromBackup() => _inner.RestoreFromBackup();

        public bool IsWatchdogAlive() => _inner.IsWatchdogAlive();
    }
}

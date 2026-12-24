using System.Globalization;
using System.Runtime.InteropServices;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;

namespace AOOSTAR.Infrastructure.Display;

/// <summary>
/// 触控映射 API 的解析结果（SDS §5.7 #77.1 / #77.2）。
/// </summary>
/// <param name="Available">按名导出可取得且（若可取序号）地址一致。</param>
/// <param name="Missing">按名取不到导出。</param>
/// <param name="Mismatch">序号 2532 解引用后与按名导出<b>不等</b>。</param>
/// <param name="ByName">按名取得的函数地址。</param>
/// <param name="ByOrdinal">按序号取得的转发桩地址（0 = 取不到）。</param>
/// <param name="Diagnostic">判定依据（地址以十六进制记录，属允许进日志的字段）。</param>
public readonly record struct TouchMappingApi(
    bool Available,
    bool Missing,
    bool Mismatch,
    IntPtr ByName,
    IntPtr ByOrdinal,
    string Diagnostic);

/// <summary>
/// 触控绑定（SDS §5.7 #76 / #77 / #78）的实现层：枚举指针设备、写映射、<b>读回</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>成功判定只有一条路：重新枚举 + 比显示器 GDI 名</b>（#77.7）。裸 syscall 没有 BOOL 归一化，
/// 返回值 0/1 的约定至今未定（TBD-M6X-1），把 rc 当成功会造出"按钮说成功、手指没反应"的结果。
/// 这也是 <c>rc</c> 只进证据、不进判定的原因（#77.5）。
/// </para>
/// <para>
/// <b>为什么每次调用都重新枚举</b>（#77.4）：<c>POINTER_DEVICE_INFO.device</c> 是不透明句柄，
/// 不跨枚举存活（设备插拔、会话切换后即失效）。缓存它会造成"上一次能绑、这一次静默失败"，
/// 而这种失败在读回里会表现成"全都没绑上"，与"API 不生效"无法区分。
/// </para>
/// <para>
/// <b>为什么不用 <c>GetPointerDeviceRects</c> 判绑定</b>（#76）：它的 <c>displayRect</c> 语义是
/// "设备原始范围 + 当前分辨率"，不是桌面坐标。370 实测未映射的 <c>\??\VIRTUAL_DIGITIZER</c>
/// 拿到的就是 <c>(0,0)-(1920,1080)</c>，与整屏矩形完全相等——用它判绑定会把"没绑"判成"已绑"。
/// </para>
/// </remarks>
public sealed class Win32TouchBinding
{
    /// <summary>承载 <c>NtUserSetDisplayMapping</c> 的模块（370/395 实测按名可取）。</summary>
    public const string Win32uModuleName = "win32u.dll";

    /// <summary>按名查找的导出名。</summary>
    public const string MappingExportName = "NtUserSetDisplayMapping";

    /// <summary><c>user32</c> 里的序号（<c>FF 25</c> 转发桩，用于地址一致性校验）。</summary>
    public const int User32MappingOrdinal = 2532;

    /// <summary><c>HWND_BROADCAST</c>。</summary>
    private static readonly IntPtr HwndBroadcast = new(0xFFFF);

    /// <summary>
    /// 枚举当前会话里的全部 TOUCH 指针设备。
    /// </summary>
    /// <param name="displays">
    /// 用于把设备映射到的 GDI 名翻成显示器设备路径的列表（SDS §5.7：<b>不新增接口方法</b>，
    /// 直接用 <c>ReadState().AllTargets</c> 现算 gdi→path 映射）。
    /// </param>
    /// <remarks>
    /// <para>
    /// 只收 <c>POINTER_DEVICE_TYPE_TOUCH</c>：笔（<c>INTEGRATED_PEN</c>/<c>EXTERNAL_PEN</c>）的映射语义
    /// 与触摸不同，把笔绑到屏幕上会让用户在别的屏上写字时笔迹跑到小屏。
    /// </para>
    /// <para>
    /// <b>为什么要把 path 填进视图</b>：设备自己只交出 <c>HMONITOR</c>，GDI 名是从它上面读出来的，
    /// 而 GDI 名会在切换主屏后重排（SDS §5.7）。path 由这里的映射补齐后，
    /// 应用层的判定与读回校验才有同一套身份可比。
    /// </para>
    /// </remarks>
    public IReadOnlyList<TouchDeviceView> EnumerateTouchDevices(IReadOnlyList<DisplayTarget> displays)
    {
        ArgumentNullException.ThrowIfNull(displays);

        var devices = new List<TouchDeviceView>();
        var pointerDevices = EnumeratePointerDevices();
        foreach (var device in pointerDevices)
        {
            try
            {
                devices.Add(new TouchDeviceView(
                    device.DevicePath,
                    device.ProductName,
                    device.MonitorGdiName,
                    PhysicalHidClassifier.IsPhysicalHid(device.DevicePath))
                {
                    MonitorDevicePath = ResolveMonitorDevicePath(device.MonitorGdiName, displays),
                });
            }
            catch (Exception exception)
            {
                NoteTouch("touch-view exception " + exception.GetType().Name + ": " + exception.Message);
            }
        }

        NoteTouch($"touch-devices pointers={pointerDevices.Count} out={devices.Count}");
        return devices;
    }

    /// <summary>枚举设备并按显示器列表解析绑定视图（判定本身在应用层的纯函数里）。</summary>
    /// <param name="displays">用于比对的显示器（通常传 <c>ReadState().AllTargets</c>）。</param>
    public IReadOnlyList<TouchBindingView> ReadBindings(IReadOnlyList<DisplayTarget> displays)
    {
        var devices = EnumerateTouchDevices(displays);
        var matched = TouchBindingMatcher.Match(devices, displays);
        NoteTouch($"match in={devices.Count} displays={displays.Count} out={matched.Count}");
        return matched;
    }

    /// <summary>
    /// 把设备映射到的 GDI 名翻成显示器设备路径（<c>gdi → path</c>）。
    /// </summary>
    /// <returns>找不到那块屏、或该屏本身没有 path 时为 <c>null</c>（判定方据此退化为 target 编号口径）。</returns>
    /// <remarks>
    /// <b>为什么按 GDI 名反查而不是新接口</b>：设备只给 <c>HMONITOR</c>，而
    /// <c>DisplayConfigGetDeviceInfo</c> 的 target 名需要 path 的 adapterId/targetId 做入参，
    /// 从 <c>HMONITOR</c> 拿不到。既有的 <c>ReadState().AllTargets</c> 已经把 path 与 GDI 名
    /// 配对给出，现算映射比新增一个端口方法（还要两处实现）更省且不会分叉。
    /// </remarks>
    private static string? ResolveMonitorDevicePath(string? gdiDeviceName, IReadOnlyList<DisplayTarget> displays)
    {
        if (string.IsNullOrEmpty(gdiDeviceName))
        {
            // 未映射（monitor == NULL）：没有可归属的屏，自然也没有 path（#76.2 不猜）。
            return null;
        }

        foreach (var display in displays)
        {
            if (!string.Equals(display.GdiDeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return string.IsNullOrEmpty(display.MonitorDevicePath) ? null : display.MonitorDevicePath;
        }

        return null;
    }

    /// <summary>
    /// 解析映射 API（#77.1 / #77.2）。
    /// </summary>
    /// <remarks>
    /// <b>禁止</b>用"地址落在 win32u 范围内"做校验（#77.3）：该模块的导出全是 <c>NtUser*/NtGdi*</c>
    /// 系统调用桩，任何序号错位都落在范围内，信息量为零。唯一有用的校验是
    /// "<c>user32#2532</c> 的转发桩解引用后等于按名导出"。
    /// </remarks>
    public TouchMappingApi ProbeApi()
    {
        var win32u = NativeDisplayMethods.GetModuleHandleW(Win32uModuleName);
        if (win32u == IntPtr.Zero)
        {
            return new TouchMappingApi(false, true, false, IntPtr.Zero, IntPtr.Zero, "win32u 模块未加载");
        }

        var byName = NativeDisplayMethods.GetProcAddress(win32u, MappingExportName);
        if (byName == IntPtr.Zero)
        {
            return new TouchMappingApi(false, true, false, IntPtr.Zero, IntPtr.Zero, "按名取不到 " + MappingExportName);
        }

        var user32 = NativeDisplayMethods.GetModuleHandleW("user32.dll");
        var byOrdinal = user32 == IntPtr.Zero
            ? IntPtr.Zero
            : NativeDisplayMethods.GetProcAddress(user32, new IntPtr(User32MappingOrdinal));

        if (byOrdinal == IntPtr.Zero)
        {
            // 序号取不到不做否定判定（#77.2 的校验是"若也可取"）：按名导出已足够调用。
            return new TouchMappingApi(
                true,
                false,
                false,
                byName,
                IntPtr.Zero,
                $"byName=0x{byName.ToInt64():X} ordinal=unavailable");
        }

        var stubHead = new byte[16];
        try
        {
            Marshal.Copy(byOrdinal, stubHead, 0, stubHead.Length);
        }
        catch (AccessViolationException)
        {
            // 理论上不会发生（代码段可读）；真发生了说明传进来的不是代码地址，按不可比处理。
            return new TouchMappingApi(
                true,
                false,
                false,
                byName,
                byOrdinal,
                $"byName=0x{byName.ToInt64():X} ordinal=0x{byOrdinal.ToInt64():X} stub=unreadable");
        }

        // FF 25 disp32 = jmp qword ptr [rip+disp32]：必须先解引用 IAT 槽再比较，
        // 直接拿操作数地址会在 user32 的 .data 里，永远比不上（370 实测的坑）。
        if (stubHead[0] != 0xFF || stubHead[1] != 0x25)
        {
            return new TouchMappingApi(
                true,
                false,
                false,
                byName,
                byOrdinal,
                $"byName=0x{byName.ToInt64():X} ordinal=0x{byOrdinal.ToInt64():X} stub=not-a-forwarder");
        }

        var displacement = BitConverter.ToInt32(stubHead, 2);
        var slot = Marshal.ReadIntPtr(byOrdinal + 6 + displacement);
        var equal = slot == byName;
        return new TouchMappingApi(
            !equal,
            false,
            !equal,
            byName,
            byOrdinal,
            $"byName=0x{byName.ToInt64():X} resolved=0x{slot.ToInt64():X} equal={(equal ? "true" : "false")}");
    }

    /// <summary>
    /// 把 <paramref name="devices"/> 逐个映射到 <paramref name="targetMonitor"/>，然后读回判定。
    /// </summary>
    /// <param name="devices">设备<b>子集</b>（应用层算好，默认 = 物理 HID）。</param>
    /// <param name="targetMonitor">目标显示器的 <c>HMONITOR</c>（调用前现取；绑定 API 只吃它）。</param>
    /// <param name="target">目标显示器（读回按 <b>path</b> 比对身份，GDI 名只作证据）。</param>
    /// <param name="displays">用于读回时把"设备新映射到的 GDI 名"翻成 path 的显示器列表（同一份 AllTargets）。</param>
    /// <remarks>
    /// <para>
    /// <b>不谎报部分成功</b>（#77.8）：任一条读回不符即 <c>Ok=false</c>，证据逐条列出 ✓/✗。
    /// </para>
    /// <para>
    /// <b>读回为什么也要走 path</b>（SDS §5.7）：句柄 → GDI 名是系统给的，但"GDI 名指向哪块屏"
    /// 会随拓扑重排。只比名字时，"绑到了刚变成同一号名的另一块屏"与"绑对了"读起来一模一样。
    /// 这里把读回的 GDI 名翻成 path 再与目标屏的 path 比；判据本身复用
    /// <see cref="TouchBindingMatcher.IsBoundTo"/>，避免端口与应用层各有一套。
    /// </para>
    /// </remarks>
    public DisplayOperationResult Bind(
        IReadOnlyList<TouchDeviceView> devices,
        IntPtr targetMonitor,
        DisplayTarget target,
        IReadOnlyList<DisplayTarget> displays)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(displays);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.GdiDeviceName);

        if (devices.Count == 0)
        {
            return DisplayOperationResult.Failure(DisplayCode.NoTouchDevice, "没有需要绑定的触控设备");
        }

        if (targetMonitor == IntPtr.Zero)
        {
            return DisplayOperationResult.Failure(
                DisplayCode.NoActiveDisplay,
                "目标显示器当前不在活动拓扑里，取不到句柄");
        }

        var api = ProbeApi();
        if (api.Missing)
        {
            return DisplayOperationResult.Failure(
                DisplayCode.TouchMappingApiMissing,
                "系统未提供触控映射接口（按名取不到导出）",
                "api=" + api.Diagnostic);
        }

        if (api.Mismatch)
        {
            return DisplayOperationResult.Failure(
                DisplayCode.TouchMappingApiMismatch,
                "触控映射接口的地址一致性校验不通过，已禁用该功能",
                "api=" + api.Diagnostic);
        }

        var evidence = new List<string> { "api=" + api.Diagnostic };

        // 调用前重新枚举：句柄不跨枚举存活（#77.4）。
        var live = new Dictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in EnumeratePointerDevices())
        {
            if (device.DevicePath.Length != 0)
            {
                live[device.DevicePath] = device.Handle;
            }
        }

        var handles = new List<(TouchDeviceView Device, IntPtr Handle)>(devices.Count);
        foreach (var device in devices)
        {
            if (!live.TryGetValue(device.DevicePath, out var handle) || handle == IntPtr.Zero)
            {
                evidence.Add(device.ProductName + " ✗（本次枚举里找不到该设备）");
                return new DisplayOperationResult(
                    false,
                    DisplayCode.NoTouchDevice,
                    "目标触控设备已不在当前枚举里（可能被拔出或会话已切换）",
                    evidence);
            }

            handles.Add((device, handle));
        }

        var setMapping = Marshal.GetDelegateForFunctionPointer<SetDisplayMappingDelegate>(api.ByName);
        var rcs = new List<int>(handles.Count);
        foreach (var (device, handle) in handles)
        {
            int rc;
            try
            {
                rc = setMapping(handle, targetMonitor);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                // 委托签名与目标地址不匹配时 .NET 会抛；这属于环境异常，折成 Code 而不是崩溃。
                evidence.Add(device.ProductName + " ✗（调用失败：" + exception.GetType().Name + "）");
                return new DisplayOperationResult(
                    false,
                    DisplayCode.PlatformUnavailable,
                    "触控映射调用无法执行",
                    evidence);
            }

            rcs.Add(rc);
            evidence.Add(device.ProductName + " rc=" + rc.ToString(CultureInfo.InvariantCulture));
        }

        // 协议要求 rc 原样进证据且**不参与**判定（#77.5）：服务会从 "rc=" 行取它写日志。
        evidence.Insert(1, "rc=" + rcs[0].ToString(CultureInfo.InvariantCulture));

        BroadcastSettingChange(evidence);

        // 读回：唯一成功判据（#77.7）。重新枚举 + 经 gdi→path 映射还原身份，再与目标屏的 path 比。
        var after = TouchBindingMatcher.Match(EnumerateTouchDevices(displays), displays);

        var allBound = true;
        foreach (var (device, _) in handles)
        {
            var view = FindBinding(after, device.DevicePath);
            var bound = view is not null && TouchBindingMatcher.IsBoundTo(view, target);
            allBound &= bound;
            evidence.Add(
                device.ProductName + (bound ? " ✓" : " ✗")
                + "（mapped=" + (view?.MappedGdiName ?? "none")
                + " expected=" + target.GdiDeviceName
                + " identity=" + DescribeIdentity(view) + "）");
        }

        return allBound
            ? new DisplayOperationResult(true, DisplayCode.Ok, "触控已绑定到目标显示器（本次会话内生效）", evidence)
            : new DisplayOperationResult(
                false,
                DisplayCode.ReadbackMismatch,
                "触控映射已下发，但读回与目标显示器不符",
                evidence);
    }

    /// <summary>
    /// 广播 <c>WM_SETTINGCHANGE</c>（#77.6）。参数 <c>"Display"</c> 是系统设置页用的同一约定。
    /// </summary>
    /// <remarks>
    /// <c>SMTO_ABORTIFHUNG</c> + 2 s 上限：广播是"通知"，不是"等待所有人处理完"。
    /// 不加这两个限制时，任何一个挂死的顶层窗口都会让本调用停在自己的超时上，
    /// 而这段代码跑在 UI 线程的按钮回调里。
    /// </remarks>
    private static void BroadcastSettingChange(List<string> evidence)
    {
        var result = NativeDisplayMethods.SendMessageTimeout(
            HwndBroadcast,
            DisplayConfigNative.WmSettingChange,
            IntPtr.Zero,
            "Display",
            DisplayConfigNative.SmtoAbortIfHung,
            DisplayConfigNative.SettingChangeTimeoutMs,
            out _);

        evidence.Add("broadcast=WM_SETTINGCHANGE result=" + (result == IntPtr.Zero ? "timeout" : "ok"));
    }

    private static readonly System.Collections.Generic.List<string> TouchDiagnostics = new();

    /// <summary>按设备路径找读回视图（路径是设备身份，大小写不敏感）。</summary>
    private static TouchBindingView? FindBinding(IReadOnlyList<TouchBindingView> bindings, string devicePath)
    {
        foreach (var binding in bindings)
        {
            if (string.Equals(binding.Device.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase))
            {
                return binding;
            }
        }

        return null;
    }

    /// <summary>证据里的身份口径（<c>path</c> / <c>degraded</c> / <c>unknown</c>）。</summary>
    private static string DescribeIdentity(TouchBindingView? binding) => binding?.Identity switch
    {
        TouchIdentity.Path => "path",
        TouchIdentity.Degraded => "degraded",
        _ => "unknown",
    };

    private static void NoteTouch(string message)
    {
        // 保最新：满后丢最旧的（此前丢最新的实现把异常证据挤出了列表，370 验收教训）。
        if (TouchDiagnostics.Count >= 40)
        {
            TouchDiagnostics.RemoveAt(0);
        }

        TouchDiagnostics.Add(message);
    }

    /// <summary>触控枚举诊断（370 实机验收用：读失败收敛成空列表后，没有它就无法区分"没设备"与"读失败"）。</summary>
    public static string[] SnapshotTouchDiagnostics() => TouchDiagnostics.ToArray();

    private static IReadOnlyList<PointerDeviceSnapshot> EnumeratePointerDevices()
    {
        var devices = new List<PointerDeviceSnapshot>();
        uint count = 0;
        var first = NativeDisplayMethods.GetPointerDevices(ref count, null);
        if (!first || count == 0)
        {
            NoteTouch($"pointer-devices first={first} count={count} err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            return devices;
        }

        var buffer = new NativeDisplayMethods.PointerDeviceInfo[count];
        var second = NativeDisplayMethods.GetPointerDevices(ref count, buffer);
        if (!second)
        {
            NoteTouch($"pointer-devices second-call failed err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()} count={count}");
            return devices;
        }

        NoteTouch($"pointer-devices count={count} bufferSize={System.Runtime.InteropServices.Marshal.SizeOf<NativeDisplayMethods.PointerDeviceInfo>()}");
        for (var i = 0; i < count && i < buffer.Length; i++)
        {
            var info = buffer[i];
            NoteTouch($"dev[{i}] type={info.pointerDeviceType} monitor=0x{info.monitor.ToInt64():X} "
                + $"productLen={info.productString?.Length ?? 0}");
            if (info.pointerDeviceType != DisplayConfigNative.PointerDeviceTypeTouch)
            {
                continue;
            }

            try
            {
                devices.Add(new PointerDeviceSnapshot(
                    info.device,
                    info.productString ?? string.Empty,
                    ReadDevicePath(info.device),
                    ReadMonitorGdiName(info.monitor)));
            }
            catch (Exception exception)
            {
                // 单个设备读失败不能拖垮整个列表（370 有 2 个 TOUCH，一个坏不能让另一个也消失）。
                NoteTouch($"dev[{i}] snapshot exception " + exception.GetType().Name + ": " + exception.Message);
            }
        }

        return devices;
    }

    private static string ReadDevicePath(IntPtr device)
    {
        uint size = 0;
        var probe = NativeDisplayMethods.GetRawInputDeviceInfo(
            device,
            DisplayConfigNative.RidiDeviceName,
            IntPtr.Zero,
            ref size);

        if (probe == uint.MaxValue || size == 0)
        {
            return string.Empty;
        }

        // RIDI_DEVICENAME 的 size 是**字符数**（含结尾 NUL），不是字节数。
        var buffer = Marshal.AllocHGlobal((int)size * sizeof(char));
        try
        {
            var written = NativeDisplayMethods.GetRawInputDeviceInfo(
                device,
                DisplayConfigNative.RidiDeviceName,
                buffer,
                ref size);

            return written == uint.MaxValue || written == 0
                ? string.Empty
                : Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string? ReadMonitorGdiName(IntPtr monitor)
    {
        if (monitor == IntPtr.Zero)
        {
            // 未映射（#76.2）：不猜。370 实测 \??\VIRTUAL_DIGITIZER 就是这一支。
            return null;
        }

        var info = new NativeDisplayMethods.MonitorInfoEx
        {
            cbSize = Marshal.SizeOf<NativeDisplayMethods.MonitorInfoEx>(),
            szDevice = string.Empty,
        };

        return NativeDisplayMethods.GetMonitorInfo(monitor, ref info) && info.szDevice.Length != 0
            ? info.szDevice
            : null;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetDisplayMappingDelegate(IntPtr touchHandle, IntPtr hMonitor);

    private readonly record struct PointerDeviceSnapshot(
        IntPtr Handle,
        string ProductName,
        string DevicePath,
        string? MonitorGdiName);
}

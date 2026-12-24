using System.Runtime.InteropServices;

namespace AOOSTAR.Infrastructure.Display;

/// <summary>
/// M6x 显示/触控用到的全部 P/Invoke 与 Win32 结构体（SDS §5.7 #74–#80）。
/// </summary>
/// <remarks>
/// <para>
/// <b>全部 <c>SetLastError = true</c></b>：本层每条失败路径都要能报出原生错误码（SDS §10：
/// 现场只有它可查）。取码必须紧跟调用、用 <see cref="Marshal.GetLastPInvokeError"/>——
/// 中间插一句其它 P/Invoke 就会把它覆盖掉。
/// </para>
/// <para>
/// <b>为什么这里用 <c>DllImport</c> 而不是既有代码里的 <c>LibraryImport</c></b>：
/// <c>DISPLAYCONFIG_*</c> 一族带内联字符数组（<c>[MarshalAs(ByValTStr)]</c>），
/// 这套布局已由 <c>tools/AOOSTAR.DisplayProbe</c> 在 370/395 真机上逐字段实测过
/// （324 条 path、5 条 phantom source、<c>tech=0x80000000</c> 等事实都来自它）。
/// <c>LibraryImport</c> 只能把内联字符数组投影成 <c>fixed char</c> 缓冲，
/// 那等于把二十来个结构体的封送布局重新验一遍——在真机上重新做一次这件事没有收益。
/// </para>
/// <para>
/// <b>只申明用到的</b>：判据是"有没有调用点"，不是"规格里提没提"。
/// </para>
/// </remarks>
internal static class NativeDisplayMethods
{
    // ── 会话与模块 ────────────────────────────────────────────────────────────

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    internal static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

    /// <summary>按序号取导出（<c>user32#2532</c> 的地址一致性校验用）。</summary>
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    internal static extern IntPtr GetProcAddress(IntPtr hModule, IntPtr ordinal);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint GetCurrentProcessId();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ProcessIdToSessionId(uint dwProcessId, out uint pSessionId);

    // ── 显示配置（QDC/SDC） ───────────────────────────────────────────────────

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int SetDisplayConfig(
        uint numPathArrayElements,
        [In] DisplayConfigPathInfo[]? pathArray,
        uint numModeInfoArrayElements,
        [In] DisplayConfigModeInfo[]? modeInfoArray,
        uint flags);

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME</c> 形态。</summary>
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", SetLastError = true)]
    internal static extern int DisplayConfigGetTargetName(ref DisplayConfigTargetDeviceName deviceInfo);

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME</c> 形态。</summary>
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", SetLastError = true)]
    internal static extern int DisplayConfigGetSourceName(ref DisplayConfigSourceDeviceName deviceInfo);

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME</c> 形态。</summary>
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", SetLastError = true)]
    internal static extern int DisplayConfigGetAdapterName(ref DisplayConfigAdapterName deviceInfo);

    // ── 显示器枚举与模式 ─────────────────────────────────────────────────────

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplayMonitors(
        IntPtr hdc,
        IntPtr lprcClip,
        MonitorEnumProc lpfnEnum,
        IntPtr dwData);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool EnumDisplaySettingsEx(
        string lpszDeviceName,
        int iModeNum,
        ref DevModeW lpDevMode,
        uint dwFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    internal static extern int ChangeDisplaySettingsEx(
        string? lpszDeviceName,
        ref DevModeW lpDevMode,
        IntPtr hwnd,
        uint dwflags,
        IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    internal static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint msg,
        IntPtr wParam,
        string lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    // ── 指针设备（触摸） ─────────────────────────────────────────────────────

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetPointerDevices(ref uint deviceCount, [Out] PointerDeviceInfo[]? pointerDevices);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetRawInputDeviceInfoW")]
    internal static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

    internal delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref Rect lprcMonitor, IntPtr dwData);

    // ── 结构体 ───────────────────────────────────────────────────────────────

    /// <summary>本地唯一标识（LUID）：<b>只在实现层出现</b>（§4.7 禁止跨层）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        internal uint LowPart;
        internal int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        internal int Left;
        internal int Top;
        internal int Right;
        internal int Bottom;

        internal readonly int Width => Right - Left;

        internal readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigRational
    {
        internal uint Numerator;
        internal uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfig2DRegion
    {
        internal uint cx;
        internal uint cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigPathSourceInfo
    {
        internal Luid adapterId;
        internal uint id;
        internal uint modeInfoIdx;
        internal uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigPathTargetInfo
    {
        internal Luid adapterId;
        internal uint id;
        internal uint modeInfoIdx;
        internal uint outputTechnology;
        internal uint rotation;
        internal uint scaling;
        internal DisplayConfigRational refreshRate;
        internal uint scanLineOrdering;

        /// <summary><c>targetAvailable</c>：<b>BOOL</b>（4 字节），不是 <c>bool</c>。</summary>
        internal int targetAvailable;

        internal uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigPathInfo
    {
        internal DisplayConfigPathSourceInfo sourceInfo;
        internal DisplayConfigPathTargetInfo targetInfo;
        internal uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigVideoSignalInfo
    {
        internal ulong pixelRate;
        internal DisplayConfigRational hSyncFreq;
        internal DisplayConfigRational vSyncFreq;
        internal DisplayConfig2DRegion activeSize;
        internal DisplayConfig2DRegion totalSize;
        internal uint videoStandard;
        internal uint scanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigTargetMode
    {
        internal DisplayConfigVideoSignalInfo targetVideoSignalInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigSourceMode
    {
        internal uint width;
        internal uint height;
        internal uint pixelFormat;
        internal int positionX;
        internal int positionY;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct DisplayConfigModeInfoUnion
    {
        [FieldOffset(0)] internal DisplayConfigTargetMode targetMode;

        [FieldOffset(0)] internal DisplayConfigSourceMode sourceMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigModeInfo
    {
        internal uint infoType;
        internal uint id;
        internal Luid adapterId;
        internal DisplayConfigModeInfoUnion modeInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DisplayConfigDeviceInfoHeader
    {
        internal uint type;
        internal uint size;
        internal Luid adapterId;
        internal uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DisplayConfigTargetDeviceName
    {
        internal DisplayConfigDeviceInfoHeader header;
        internal uint flags;

        /// <summary>
        /// 该 target 的<b>唯一</b>输出技术来源（path 里也有一份，以 path 为准；
        /// 这里只用于 target 没有 path 时的兜底诊断）。
        /// </summary>
        internal uint outputTechnology;

        internal ushort edidManufactureId;
        internal ushort edidProductCodeId;
        internal uint connectorInstance;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        internal string monitorFriendlyDeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        internal string monitorDevicePath;
    }

    /// <summary>
    /// <c>DISPLAYCONFIG_SOURCE_DEVICE_NAME</c>。
    /// </summary>
    /// <remarks>
    /// <para><b>SDK 里只有一个 32 WCHAR 字段</b>（<c>viewGdiDeviceName</c>），native size = 20+64 = 84。
    /// 370 实机曾因多写一个字段（size=148）让每次 <c>DisplayConfigGetDeviceInfo</c> 返回
    /// 87（ERROR_INVALID_PARAMETER），GDI 名全空 → 所有 target 被跳过 → 全屏/缩放/绑定全部静默失效。
    /// 该结构体必须与 wingdi.h 逐字段核对，单元测试用假件根本测不出这类错误。</para>
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DisplayConfigSourceDeviceName
    {
        internal DisplayConfigDeviceInfoHeader header;

        /// <summary>GDI 设备名（<c>\\.\DISPLAY1</c>）——跨层唯一的显示器身份（#76.1）。</summary>
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DisplayConfigAdapterName
    {
        internal DisplayConfigDeviceInfoHeader header;

        /// <summary>适配器设备接口路径（<c>\\?\PCI#VEN_...</c>）：快照里"哪块卡"的可读身份。</summary>
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        internal string adapterDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MonitorInfoEx
    {
        internal int cbSize;
        internal Rect rcMonitor;
        internal Rect rcWork;
        internal int dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string szDevice;
    }

    /// <summary>
    /// <c>DEVMODEW</c>（220 字节）。字段顺序与 <c>tools/AOOSTAR.DisplayProbe</c> 一致：
    /// <c>dmPosition</c> 是 8 字节（两点）与 <c>dmDisplayOrientation</c>/<c>dmDisplayFixedOutput</c> 的并集，
    /// 这里按"总是存在 posX/posY + orientation + fixedOutput"的展开形态声明（Win32 的常见写法），
    /// 与 <c>sizeof(DEVMODEW)==220</c> 对齐。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DevModeW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string dmDeviceName;

        internal short dmSpecVersion;
        internal short dmDriverVersion;
        internal short dmSize;
        internal short dmDriverExtra;
        internal int dmFields;
        internal int dmPositionX;
        internal int dmPositionY;
        internal int dmDisplayOrientation;
        internal int dmDisplayFixedOutput;
        internal short dmColor;
        internal short dmDuplex;
        internal short dmYResolution;
        internal short dmTTOption;
        internal short dmCollate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        internal string dmFormName;

        internal short dmLogPixels;
        internal int dmBitsPerPel;
        internal int dmPelsWidth;
        internal int dmPelsHeight;
        internal int dmDisplayFlags;
        internal int dmDisplayFrequency;
        internal int dmICMMethod;
        internal int dmICMIntent;
        internal int dmMediaType;
        internal int dmDitherType;
        internal int dmReserved1;
        internal int dmReserved2;
        internal int dmPanningWidth;
        internal int dmPanningHeight;
    }

    /// <summary><c>POINTER_DEVICE_INFO</c>：<paramref name="monitor"/> 是<b>唯一</b>可信的映射判据（#76）。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct PointerDeviceInfo
    {
        internal uint displayOrientation;
        internal IntPtr device;
        internal int pointerDeviceType;
        internal IntPtr monitor;
        internal uint startingCursorId;
        internal ushort maxActiveContacts;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 520)]
        internal string productString;
    }
}

/// <summary>
/// <c>QDC_*</c> / <c>SDC_*</c> / <c>DISPLAYCONFIG_*</c> 的常量（SDS §5.7 #79.2，数值钉死）。
/// </summary>
/// <remarks>
/// <para>
/// <b>只放常量、不放逻辑</b>：`TopologyPlanner` 负责"怎么组合"，这里负责"某个位是什么值"。
/// 把两者混在一起，测试就只能断言"计划结果"，无法单独钉住"数值有没有写错"——
/// 而 87（<c>ERROR_INVALID_PARAMETER</c>）有一半来自漏写/多写一个位。
/// </para>
/// <para>
/// <b>组合约束（实测，不是文档推断）</b>：<c>SAVE</c> 只配 <c>USE_SUPPLIED</c>；
/// <c>ALLOW_CHANGES</c> 必须配 <c>USE_SUPPLIED</c>；<c>PATH_PERSIST_IF_REQUIRED</c> 只能配
/// <c>TOPOLOGY_*</c>；<c>VALIDATE</c>/<c>APPLY</c> 单独使用均返回 87。
/// </para>
/// </remarks>
internal static class DisplayConfigNative
{
    // QDC_*
    internal const uint QdcAllPaths = 0x0000_0001;
    internal const uint QdcOnlyActivePaths = 0x0000_0002;

    // SDC_*
    internal const uint SdcTopologyInternal = 0x0000_0001;
    internal const uint SdcTopologyClone = 0x0000_0002;
    internal const uint SdcTopologyExtend = 0x0000_0004;
    internal const uint SdcTopologyExternal = 0x0000_0008;
    internal const uint SdcUseSuppliedDisplayConfig = 0x0000_0020;
    internal const uint SdcValidate = 0x0000_0040;
    internal const uint SdcApply = 0x0000_0080;
    internal const uint SdcSaveToDatabase = 0x0000_0200;
    internal const uint SdcAllowChanges = 0x0000_0400;
    internal const uint SdcPathPersistIfRequired = 0x0000_0800;

    // DISPLAYCONFIG_PATH_*
    internal const uint PathActive = 0x0000_0001;

    // DISPLAYCONFIG_MODE_INFO_TYPE（modeInfo.infoType）
    internal const uint ModeInfoTypeSource = 1;
    internal const uint ModeInfoTypeTarget = 2;

    /// <summary><c>DISPLAYCONFIG_PATH_MODE_IDX_INVALID</c>。</summary>
    internal const uint ModeIdxInvalid = 0xFFFF_FFFF;

    /// <summary>"这条 path 没有可用 source"的哨兵（与 mode idx 同值，但语义不同，单列一个名字）。</summary>
    internal const uint SourceIdInvalid = 0xFFFF_FFFF;

    // DISPLAYCONFIG_DEVICE_INFO_TYPE
    internal const uint GetSourceName = 1;
    internal const uint GetTargetName = 2;
    internal const uint GetAdapterName = 4;

    // DISPLAYCONFIG_OUTPUT_TECHNOLOGY（SDS §5.7 #79.3 的白名单原文）
    internal const uint OutputTechnologyHd15 = 0;
    internal const uint OutputTechnologySvideo = 1;
    internal const uint OutputTechnologyComposite = 2;
    internal const uint OutputTechnologyComponent = 3;
    internal const uint OutputTechnologyDvi = 4;
    internal const uint OutputTechnologyHdmi = 5;
    internal const uint OutputTechnologyDJapan = 8;
    internal const uint OutputTechnologyDisplayPortExternal = 10;
    internal const uint OutputTechnologyUdiExternal = 12;
    internal const uint OutputTechnologyInternal = 0x8000_0000;
    internal const uint OutputTechnologyMiracast = 15;
    internal const uint OutputTechnologyIndirectWired = 16;
    internal const uint OutputTechnologyIndirectVirtual = 17;

    // DISPLAYCONFIG_PIXELFORMAT
    internal const uint PixelFormat8Bpp = 1;
    internal const uint PixelFormat16Bpp = 2;
    internal const uint PixelFormat24Bpp = 3;
    internal const uint PixelFormat32Bpp = 4;

    // POINTER_DEVICE_TYPE
    /// <summary>
/// <c>POINTER_DEVICE_TYPE_TOUCH</c> = <b>3</b>（SDK 顺序：1=INTEGRATED_PEN、2=EXTERNAL_PEN、
/// 3=TOUCH、4=TOUCH_PAD）。
/// </summary>
/// <remarks>
/// 370 实机验收曾写成 2（EXTERNAL_PEN）：两个真实触控设备（type=3）全部被类型过滤器丢弃，
/// 表现为"一键绑定"永远 NoTouchDevice，且单元测试全绿——常量错误只有真机诊断能抓到。
/// </remarks>
internal const int PointerDeviceTypeTouch = 3;

    // RIDI_DEVICENAME
    internal const uint RidiDeviceName = 0x2000_0007;

    // DEVMODE.dmFields（只保留改分辨率必需的位：#74.3 只比宽高的前提下，
    // 少写一位会让"请求的分辨率"根本不下发，多写一位会让刷新率被强制改掉）
    internal const int DmBitsPerPel = 0x0004_0000;
    internal const int DmPelsWidth = 0x0008_0000;
    internal const int DmPelsHeight = 0x0010_0000;
    internal const int DmDisplayFrequency = 0x0040_0000;

    // 显示器模式枚举
    internal const int EnumCurrentSettings = -1;

    // ChangeDisplaySettingsEx flags / 返回码
    internal const uint CdsUpdateRegistry = 0x0000_0001;
    internal const int DispChangeSuccessful = 0;
    internal const int DispChangeBadMode = -2;

    // 消息
    internal const uint WmSettingChange = 0x001A;
    internal const uint SmtoAbortIfHung = 0x0002;
    internal const uint SettingChangeTimeoutMs = 2000;
}

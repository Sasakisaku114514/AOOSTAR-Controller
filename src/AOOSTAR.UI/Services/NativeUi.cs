using System.Runtime.InteropServices;

namespace AOOSTAR.UI.Services;

/// <summary>
/// UI 壳层用到的 Win32 调用（<b>只允许 UI 层用</b>，显示/触控的平台调用一律走
/// <c>DisplaySessionService</c>，见 SDS §5.7 #72.1）。
/// </summary>
/// <remarks>
/// <para>
/// 集中在一个类里而不是散落各处：这些签名写错时的失败形态最难查——
/// <c>SetWindowPos</c> 返回 false 但窗口看着"差不多对"、<c>NOTIFYICONDATA</c> 的
/// <c>cbSize</c> 差 4 字节时托盘图标静默不出现。集中之后至少只有一处需要核对。
/// </para>
/// <para>
/// 所有会设 <c>GetLastError</c> 的导入都带 <c>SetLastError = true</c>：
/// 失败原因（<c>87</c>/<c>5</c>/<c>1400</c>）要能进状态条，否则"全屏失败"只能靠猜。
/// </para>
/// <para>
/// 本类<b>不</b>做任何业务判定，只做签名与常量；"该摆哪块屏""该不该回滚"在
/// <c>FullscreenShell</c> / <c>DisplaySessionService</c>。
/// </para>
/// </remarks>
internal static class NativeUi
{
    /// <summary>显示模式变化（分辨率/拓扑），#73.2 的重算触发点。</summary>
    public const int WmDisplayChange = 0x007E;

    /// <summary>窗口 DPI 变化（PerMonitorV2），#75 的重算触发点。</summary>
    public const int WmDpiChanged = 0x02E0;

    /// <summary>全局热键。</summary>
    public const int WmHotKey = 0x0312;

    /// <summary>跨进程投递（单实例 <c>--windowed</c> 用）。</summary>
    public const int WmCopyData = 0x004A;

    /// <summary><c>WM_APP</c>：托盘回调消息的基址。</summary>
    public const int WmApp = 0x8000;

    /// <summary><c>WM_NULL</c>：托盘菜单关闭后的"拍一下消息队列"（MSDN 的托盘菜单惯例）。</summary>
    public const int WmNull = 0x0000;

    /// <summary><c>SM_REMOTESESSION</c>：非零即远程会话（#81.3）。</summary>
    public const int SmRemoteSession = 0x1000;

    /// <summary><c>MONITOR_DEFAULTTONULL</c>：不在任何显示器上时返回 <c>NULL</c>（#73.7 的判据）。</summary>
    public const uint MonitorDefaultToNull = 0x00000000;

    /// <summary>
    /// <c>MONITOR_DEFAULTTONEAREST</c>：窗口夹在两块屏之间时给"最近的那块"。
    /// </summary>
    /// <remarks>
    /// 悬浮框吸附要的是"用户此刻拖到了哪块屏上"，不是"是否严格落在某块屏里"。
    /// 用 <see cref="MonitorDefaultToNull"/> 会在边缘那一两像素上拿到 <c>NULL</c>，
    /// 落点计算就没有工作区可夹。
    /// </remarks>
    public const uint MonitorDefaultToNearest = 0x00000002;

    /// <summary><c>MONITORINFOF_PRIMARY</c>：这块是主屏（悬浮框的监视器名失效时的回退判据）。</summary>
    public const uint MonitorInfoPrimary = 0x00000001;

    /// <summary><c>SWP_SHOWWINDOW</c>。</summary>
    public const uint SwpShowWindow = 0x0040;

    /// <summary><c>SWP_NOSIZE</c>：只挪位置，尺寸交给 WPF 的 Width/Height。</summary>
    public const uint SwpNoSize = 0x0001;

    /// <summary><c>SWP_NOMOVE</c>：只恢复可见性，不改变位置。</summary>
    public const uint SwpNoMove = 0x0002;

    /// <summary><c>SWP_NOZORDER</c>：自检搬窗时不要改层级（否则会把 Topmost 打掉）。</summary>
    public const uint SwpNoZOrder = 0x0004;

    /// <summary><c>SWP_NOACTIVATE</c>：自检搬窗时不要抢焦点。</summary>
    public const uint SwpNoActivate = 0x0010;

    /// <summary><c>SM_CXSCREEN</c>：主屏宽（自检里只用来判断"有没有屏"，不参与定位）。</summary>
    public const int SmCxScreen = 0x0000;

    /// <summary><c>HWND_TOPMOST</c>。</summary>
    public static readonly IntPtr HwndTopmost = new(-1);

    /// <summary><c>HWND_MESSAGE</c>：只收消息的窗口（托盘/热键用）。</summary>
    public static readonly IntPtr HwndMessage = new(-3);

    /// <summary><c>WS_POPUP</c>：消息窗口的最小合法样式（<c>CreateWindowEx</c> 不接受样式 0）。</summary>
    public const int WsPopup = unchecked((int)0x80000000);

    /// <summary><c>MOD_ALT</c>。</summary>
    public const uint ModAlt = 0x0001;

    /// <summary><c>MOD_CONTROL</c>。</summary>
    public const uint ModControl = 0x0002;

    /// <summary><c>MOD_NOREPEAT</c>：按住不放不重复触发（逃生口只该按一次生效一次）。</summary>
    public const uint ModNoRepeat = 0x4000;

    /// <summary><c>VK_F12</c>。</summary>
    public const uint VkF12 = 0x7B;

    /// <summary><c>IDI_APPLICATION</c>：托盘图标的兜底图标（不依赖外部资源）。</summary>
    public static readonly IntPtr IdiApplication = new(32512);

    /// <summary>桌面窗口矩形（物理像素）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary><c>POINT</c>。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PointStruct
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// <c>MONITORINFOEXW</c>：显示器矩形、<b>工作区</b>与 GDI 设备名。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么用 EX 版而不是 <c>MONITORINFO</c></b>：悬浮框要把"上次在哪块屏"写进偏好，
    /// 而偏好里可持久化的标识只有 GDI 设备名（<c>\\.\DISPLAY1</c>）；<c>MONITORINFO</c> 里没有它。
    /// </para>
    /// <para>
    /// <b><c>CbSize</c> 必须由调用方写成 <c>Marshal.SizeOf</c></b>：写错（或少写 <c>SzDevice</c>）
    /// 时 <c>GetMonitorInfo</c> 返回 false，落点会静默退回主屏——看起来"能用"，但用户拖到副屏的
    /// 位置永远记不住。
    /// </para>
    /// <para>
    /// <b>吸附用 <c>Work</c> 不用 <c>Monitor</c></b>：<c>Monitor</c> 含任务栏那一条，
    /// 贴底时悬浮框会有一半被任务栏盖住（5 寸屏上就是整块看不见）。
    /// </para>
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MonitorInfoEx
    {
        public int CbSize;
        public RectStruct Monitor;
        public RectStruct Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string SzDevice;
    }

    /// <summary><c>COPYDATASTRUCT</c>。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CopyDataStruct
    {
        public IntPtr DwData;
        public int CbData;
        public IntPtr LpData;
    }

    /// <summary>
    /// <c>NOTIFYICONDATAW</c>（V3 全字段）。
    /// </summary>
    /// <remarks>
    /// 必须给全字段并传 <c>cbSize = sizeof</c>：只声明到 <c>szTip</c> 的旧版本在
    /// <c>NIM_ADD</c> 时也能过，但后续 <c>szInfo</c> 越界写会把栈打坏——这类崩溃
    /// 只在托盘气泡出现时才复现。
    /// </remarks>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NotifyIconData
    {
        public int CbSize;
        public IntPtr HWnd;
        public int UId;
        public int UFlags;
        public int UCallbackMessage;
        public IntPtr HIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string SzTip;

        public int DwState;
        public int DwStateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string SzInfo;

        public int UTimeoutOrVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string SzInfoTitle;

        public int DwInfoFlags;
        public Guid GuidItem;
        public IntPtr HBalloonIcon;
    }

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    /// <summary>把进程号映射到终端服务会话号（<c>SM_REMOTESESSION</c> 之外的补充判据）。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    /// <summary>当前物理控制台所在的会话号；无控制台（如纯 SSH）时返回 0xFFFFFFFF。</summary>
    [DllImport("kernel32.dll")]
    public static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowRect(IntPtr hwnd, out RectStruct rect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetClientRect(IntPtr hwnd, out RectStruct rect);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    /// <summary>
    /// <c>EnumDisplayMonitors</c> 的回调（返回 <c>false</c> 可提前停止枚举）。
    /// </summary>
    /// <remarks>
    /// 委托必须在调用期间保持存活：把它临时内联成 lambda 时，GC 可能在原生枚举途中回收掉它，
    /// 表现为"偶尔只枚举到一块屏"——只在副屏机器上偶发，最难查。
    /// </remarks>
    public delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr clip, IntPtr data);

    /// <summary>
    /// 枚举当前桌面上的全部显示器（给悬浮框按 GDI 名找回上次那块屏）。
    /// </summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    /// <summary>取显示器信息（矩形 + 工作区 + GDI 名）。<see cref="MonitorInfoEx.CbSize"/> 必须由调用方设置。</summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr insertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindowAsync(IntPtr hwnd, int command);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr LoadIcon(IntPtr instance, IntPtr iconName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern uint ExtractIconEx(string file, int index, IntPtr large, out IntPtr small, uint count);

    /// <summary>
    /// 释放 <see cref="ExtractIconEx"/> 创建的图标句柄。
    /// </summary>
    /// <remarks>
    /// <b>只对"自己创建的"句柄有效</b>：<see cref="LoadIcon"/> 取的是系统共享图标，
    /// 销毁它会把别的进程（包括资源管理器）的图标一起弄坏。
    /// </remarks>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool AppendMenu(IntPtr menu, uint flags, IntPtr itemId, string? item);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr TrackPopupMenuEx(
        IntPtr menu,
        uint flags,
        int x,
        int y,
        IntPtr hwnd,
        IntPtr parameters);

    /// <summary>
    /// 取屏幕坐标处的窗口。
    /// </summary>
    /// <remarks>
    /// 自检用它验"任务栏那条区域是否真的被本窗口盖住"——只看 <c>GetWindowRect</c> 无法区分
    /// "尺寸对但被任务栏压在上面"与"真的盖住"。
    /// </remarks>
    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(PointStruct point);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetCursorPos(out PointStruct point);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wParam, ref CopyDataStruct lParam,
        uint flags, uint timeout, out IntPtr result);
}

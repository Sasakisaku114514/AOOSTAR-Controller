using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AOOSTAR.Application.Display;
using AOOSTAR.Domain;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 逃生口：托盘图标 + 全局热键 <c>Ctrl+Alt+F12</c>（SDS §5.7 #73.6）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么它是安全关键而不是"锦上添花"</b>：切拓扑会把画面移到另一块屏，
/// 一旦新拓扑其实不可用（外接屏被拔掉），用户看到的是黑屏且没有任何按钮可点。
/// 两条通道（热键、托盘）是唯一的自救路径，因此两条都不可用时要上报
/// <see cref="DisplayCode.EscapeHatchMissing"/>，并由设置页据此禁用开关按钮。
/// </para>
/// <para>
/// <b>注册失败不抛异常</b>：<c>RegisterHotKey</c> 失败最常见的两个原因
/// （热键已被别的程序占用、另一个实例还占着）都是可预期的环境事实。
/// 抛出去等于"热键被占用就打不开设置页"，这比没有热键严重得多。
/// </para>
/// <para>
/// <b>托盘菜单用原生 <c>TrackPopupMenuEx</c> 而不是 WPF <c>ContextMenu</c></b>：
/// 托盘没有 WPF 的视觉父级，<c>ContextMenu</c> 需要一个宿主窗口来捕获"点外面关闭"，
/// 用 <c>Popup</c> 拼出来常见的结果是"菜单点不掉、焦点被抢走"。
/// <c>TPM_RETURNCMD | TPM_NONOTIFY</c> 让它同步返回选择结果，也省掉 <c>WM_COMMAND</c> 分支。
/// </para>
/// </remarks>
public sealed class TrayAndHotkey : IDisposable
{
    private const int TrayIconId = 1;
    private const int HotkeyId = 0x4D36; // 任意进程内唯一值
    private const int TrayCallbackMessage = NativeUi.WmApp + 1;

    private const int MenuShow = 1;
    private const int MenuRestore = 2;
    private const int MenuExit = 3;
    private const int FirstMode = 10;
    private const uint MfPopup = 0x10, MfChecked = 8, MfGray = 1;
    internal sealed record Mode(string Action, string Label, bool Enabled, bool Active);
    internal sealed record Modes(Mode[] Power, Mode[] Fan);
    internal Func<Task<Modes>>? ReadModes { get; init; }
    internal Func<string, Task>? ApplyMode { get; init; }
    private bool _menuOpen;

    private const uint NifMessage = 0x01;
    private const uint NifIcon = 0x02;
    private const uint NifTip = 0x04;
    private const uint NimAdd = 0x0000;
    private const uint NimModify = 0x0001;
    private const uint NimDelete = 0x0002;

    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;

    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;

    private readonly DisplaySessionService _service;
    private readonly Action<DisplayCode?, string> _report;
    private readonly Action _showWindow;
    private readonly Action _afterRestore;
    private readonly Action _exit;

    /// <summary>
    /// 托盘图标句柄的唯一持有者（N27）。
    /// </summary>
    /// <remarks>
    /// <c>NIM_ADD</c>、切语言后的 <c>NIM_MODIFY</c> 与停机时的 <c>NIM_DELETE</c> 都要一份
    /// <c>HICON</c>；每次都 <c>LoadImage</c> 等于每切一次语言漏一个 USER 句柄。
    /// </remarks>
    private readonly AppIconCache _icon = new();

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _disposed;
    /// <summary>构造。</summary>
    /// <param name="service">显示编排服务（恢复动作的唯一入口）。</param>
    /// <param name="report">状态条上报。</param>
    /// <param name="showWindow">「显示主界面」的回调。</param>
    /// <param name="afterRestore">恢复成功后让主窗口重摆/重算缩放的回调。</param>
    /// <param name="exit">「退出」的回调。</param>
    public TrayAndHotkey(
        DisplaySessionService service,
        Action<DisplayCode?, string> report,
        Action showWindow,
        Action afterRestore,
        Action exit)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _report = report ?? throw new ArgumentNullException(nameof(report));
        _showWindow = showWindow ?? throw new ArgumentNullException(nameof(showWindow));
        _afterRestore = afterRestore ?? throw new ArgumentNullException(nameof(afterRestore));
        _exit = exit ?? throw new ArgumentNullException(nameof(exit));
    }

    /// <summary>托盘图标是否创建成功。</summary>
    public bool TrayAvailable { get; private set; }

    /// <summary>全局热键是否注册成功。</summary>
    public bool HotkeyRegistered { get; private set; }

    /// <summary>
    /// 逃生口的"缺陷码"：热键失败 → <see cref="DisplayCode.HotkeyUnavailable"/>；
    /// 两条通道都失败 → <see cref="DisplayCode.EscapeHatchMissing"/>；都正常 → <c>null</c>。
    /// </summary>
    public DisplayCode? EscapeHatchCode { get; private set; }

    /// <summary>创建消息窗口、托盘图标与热键。</summary>
    /// <remarks>消息窗口是 <c>HWND_MESSAGE</c> 子窗口：不出现在任务栏/Alt+Tab，只负责收 <c>WM_HOTKEY</c> 与托盘回调。</remarks>
    public void Attach()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_source is not null)
        {
            return;
        }

        var parameters = new HwndSourceParameters("AOOSTAR.UI.TrayWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = NativeUi.WsPopup,
            ParentWindow = NativeUi.HwndMessage,
        };

        _source = new HwndSource(parameters);
        _source.AddHook(OnMessage);
        _hwnd = _source.Handle;

        TrayAvailable = AddTrayIcon();
        if (!TrayAvailable)
        {
            _report(null, LocalizedText.Format("S.Tray.IconCreateFailed"));
        }

        HotkeyRegistered = NativeUi.RegisterHotKey(
            _hwnd,
            HotkeyId,
            NativeUi.ModControl | NativeUi.ModAlt | NativeUi.ModNoRepeat,
            NativeUi.VkF12);

        if (!HotkeyRegistered)
        {
            // 降级：不抛、不禁用整个 UI，只在状态条标注 HotkeyUnavailable，托盘通道仍可用。
            // E2：不展示 Win32 错误码（rc=…）——用户拿它做不了任何决定，排查靠日志。
            _report(
                DisplayCode.HotkeyUnavailable,
                LocalizedText.Format("S.Tray.HotkeyTaken"));
        }

        EscapeHatchCode = HotkeyRegistered
            ? null
            : TrayAvailable
                ? DisplayCode.HotkeyUnavailable
                : DisplayCode.EscapeHatchMissing;

        if (EscapeHatchCode == DisplayCode.EscapeHatchMissing)
        {
            _report(DisplayCode.EscapeHatchMissing, LocalizedText.Format("S.Tray.EscapeHatchMissing"));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_source is null)
        {
            // 消息窗口没建起来：托盘没挂上，但句柄可能已加载过（RefreshText 前的兜底路径）。
            // Dispose 是幂等的，照常释放。
            _icon.Dispose();
            return;
        }

        if (HotkeyRegistered)
        {
            NativeUi.UnregisterHotKey(_hwnd, HotkeyId);
            HotkeyRegistered = false;
        }

        if (TrayAvailable)
        {
            var data = CreateIconData();
            NativeUi.Shell_NotifyIcon(NimDelete, ref data);
            TrayAvailable = false;
        }

        _source.RemoveHook(OnMessage);
        _source.Dispose();
        _source = null;
        _hwnd = IntPtr.Zero;

        // 必须在 NIM_DELETE 之后：托盘还在用这个句柄时销毁它，图标会变成空白方块。
        _icon.Dispose();
    }

    public void Warn(string text) => Notify(text, true);

    internal void Notify(string text, bool warning = false)
    {
        if (!TrayAvailable || string.IsNullOrWhiteSpace(text)) return;
        var data = CreateIconData();
        data.UFlags = 0x10; // NIF_INFO
        data.SzInfoTitle = "AOOSTAR Controller";
        data.SzInfo = text.Length > 255 ? text[..255] : text;
        data.DwInfoFlags = warning ? 2 : 1;
        NativeUi.Shell_NotifyIcon(NimModify, ref data);
    }

    private bool AddTrayIcon()
    {
        var data = CreateIconData();
        return NativeUi.Shell_NotifyIcon(NimAdd, ref data);
    }

    private NativeUi.NotifyIconData CreateIconData() => new()
    {
        CbSize = Marshal.SizeOf<NativeUi.NotifyIconData>(),
        HWnd = _hwnd,
        UId = TrayIconId,
        UFlags = (int)(NifMessage | NifIcon | NifTip),
        UCallbackMessage = TrayCallbackMessage,
        HIcon = _icon.Handle,
        SzTip = TouchText,
        SzInfo = string.Empty,
        SzInfoTitle = string.Empty,
    };

    /// <summary>
    /// 托盘提示文字（SDS §4.1 的 <c>TouchText</c> 路径）：每次现取，切语言后调用
    /// <see cref="RefreshText"/> 就能让 <c>SzTip</c> 跟着变。
    /// </summary>
    /// <remarks>
    /// <b>为什么不缓存第一次的结果</b>：缓存之后切语言要"记得清缓存"，而托盘是原生窗口、
    /// 没有任何绑定能替我们清；现取一次 <c>Dictionary</c> 查找比一个会忘记失效的字段可靠。
    /// </remarks>
    private static string TouchText => LocalizerHost.Current.Get("S.Tray.Tip");

    /// <summary>
    /// 重建托盘提示文字（B0-3：切语言后由壳层调用）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么要 <c>NIM_MODIFY</c></b>：<c>SzTip</c> 只在 <c>NIM_ADD</c> 时写入。
    /// 不调这一次，鼠标悬停在托盘上仍是上一门语言的提示，而界面上其它地方已经变了。
    /// </para>
    /// <para>
    /// <b>只改提示文字</b>：<c>UFlags</c> 置 <c>NIF_TIP</c>，图标/回调消息保持原样——
    /// 带 <c>NIF_ICON</c> 却没有有效的 <c>HIcon</c> 会把图标换成空白。
    /// </para>
    /// </remarks>
    public void RefreshText()
    {
        if (_disposed || !TrayAvailable || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateIconData();
        data.UFlags = (int)NifTip;
        NativeUi.Shell_NotifyIcon(NimModify, ref data);
    }

    /// <summary>
    /// 托盘图标 = 程序自己的图标（从自身 exe 的图标资源取），而不是系统默认应用图标。
    /// </summary>
    /// <remarks>
    /// <b>为什么从文件读而不是按资源 id 取</b>：<c>ApplicationIcon</c> 编进 PE 的图标组 id
    /// 由 MSBuild 决定（不同工具链可能不同），写死 <c>#32512</c> 这类常量等于赌实现细节。
    /// 取不到时退回系统默认图标——托盘没有图标比没有托盘更糟。句柄的缓存与释放见
    /// <see cref="AppIconCache"/>。
    /// </remarks>
    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == TrayCallbackMessage)
        {
            // 低 16 位是鼠标消息（NOTIFYICON_VERSION_4 之前的行为，本工程不启用 V4）。
            var mouseMessage = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMessage == WmLButtonUp)
            {
                handled = true;
                _showWindow();
            }
            else if (mouseMessage == WmRButtonUp)
            {
                handled = true;
                ShowTrayMenu();
            }

            return IntPtr.Zero;
        }

        if (msg == NativeUi.WmHotKey && wParam.ToInt64() == HotkeyId)
        {
            handled = true;
            RestoreLastConfig();
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 打开托盘上下文菜单（U-14②：触屏上右键托盘不可达，设置页给一个等价入口）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么复用 <see cref="ShowTrayMenu"/></b>：三项动作、分隔线与"每次现取语言"都在那一处；
    /// 设置页另拼一份 WPF 菜单，切语言后必然有一份还是旧语言，而且"退出"会走上另一条关窗路径。
    /// </para>
    /// <para>
    /// <b>菜单落在光标处</b>：触屏点按会把光标移到手指位置（Windows 的触摸→鼠标消息转换），
    /// 因此菜单出现在用户手指旁边；用键盘触发时落在上一次光标处——可接受，总比固定在屏幕角落好。
    /// </para>
    /// </remarks>
    public void ShowContextMenu()
    {
        if (_source is null)
        {
            // 消息窗口都没建起来（Attach 失败/尚未调用）：没有可弹出的原生菜单。
            // 这里只报一句，不抛——设置页的按钮不该因为托盘不可用而变成"点了崩"。
            _report(DisplayCode.PlatformUnavailable, LocalizerHost.Current.Get("S.Tray.Unavailable"));
            return;
        }

        ShowTrayMenu();
    }

    private static void AddModes(IntPtr menu, string label, Mode[] choices, List<Mode> actions)
    {
        var child = NativeUi.CreatePopupMenu();
        if (child == IntPtr.Zero) return;
        try
        {
            foreach (var mode in choices)
            {
                uint flags = (mode.Enabled ? MfString : MfGray) | (mode.Active ? MfChecked : 0);
                if (!NativeUi.AppendMenu(child, flags, new IntPtr(FirstMode + actions.Count), mode.Label)) return;
                actions.Add(mode);
                if (mode.Active) label += "    " + mode.Label;
            }
            if (NativeUi.AppendMenu(menu, MfPopup, child, label))
                child = IntPtr.Zero; // Parent now owns this submenu.
        }
        finally
        {
            if (child != IntPtr.Zero) NativeUi.DestroyMenu(child);
        }
    }

    private async void ShowTrayMenu()
    {
        if (_disposed || _menuOpen) return;
        _menuOpen = true;
        try
        {
            var modes = ReadModes is null ? null : await ReadModes();
            if (!_disposed && TrackMenu(modes) is { Enabled: true } selected && ApplyMode is not null)
                await ApplyMode(selected.Action);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_disposed) Warn(LocalizerHost.Current.Get("S.Error.ControlUnavailable"));
        }
        finally { _menuOpen = false; }
    }

    private Mode? TrackMenu(Modes? modes)
    {
        List<Mode> actions = [];
        var menu = NativeUi.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            _report(DisplayCode.PlatformUnavailable, LocalizedText.Format("S.Tray.MenuOpenRetry"));
            return null;
        }

        try
        {
            // 菜单文字每次现取（B0-3）：原生菜单不吃 WPF 绑定，切语言后下次右键就是新语言。
            NativeUi.AppendMenu(menu, MfString, new IntPtr(MenuShow), LocalizerHost.Current.Get("S.Tray.ShowMain"));
            if (modes != null)
            {
                NativeUi.AppendMenu(menu, MfSeparator, IntPtr.Zero, item: null);
                AddModes(menu, LocalizerHost.Current.Get("S.Tray.PowerMode"), modes.Power, actions);
                AddModes(menu, LocalizerHost.Current.Get("S.Tray.FanMode"), modes.Fan, actions);
                NativeUi.AppendMenu(menu, MfSeparator, IntPtr.Zero, item: null);
            }
            NativeUi.AppendMenu(menu, MfString, new IntPtr(MenuRestore), LocalizerHost.Current.Get("S.Tray.RestoreLast"));
            NativeUi.AppendMenu(menu, MfSeparator, IntPtr.Zero, item: null);
            NativeUi.AppendMenu(menu, MfString, new IntPtr(MenuExit), LocalizerHost.Current.Get("S.Tray.Exit"));

            if (!NativeUi.GetCursorPos(out var cursor))
            {
                _report(DisplayCode.PlatformUnavailable, LocalizedText.Format("S.Tray.MenuOpenRetryShort"));
                return null;
            }

            // 必须先置前台：否则菜单在别处点击时不会关闭（MSDN 对 TrackPopupMenu 的硬性要求）。
            NativeUi.SetForegroundWindow(_hwnd);
            var command = NativeUi.TrackPopupMenuEx(
                menu,
                TpmRightButton | TpmReturnCmd | TpmNoNotify,
                cursor.X,
                cursor.Y,
                _hwnd,
                IntPtr.Zero);

            // 菜单关闭后给消息队列拍一下，避免菜单残影（托盘菜单的既有惯例）。
            NativeUi.PostMessage(_hwnd, NativeUi.WmNull, IntPtr.Zero, IntPtr.Zero);

            int index = command.ToInt32() - FirstMode;
            if ((uint)index < actions.Count) return actions[index];
            switch (command.ToInt64())
            {
                case MenuShow:
                    _showWindow();
                    break;
                case MenuRestore:
                    RestoreLastConfig();
                    break;
                case MenuExit:
                    _exit();
                    break;
                default:
                    // 用户点了菜单外面（TrackPopupMenuEx 返回 0）：什么都不做。
                    break;
            }
            return null;
        }
        finally
        {
            NativeUi.DestroyMenu(menu);
        }
    }

    /// <summary>
    /// 托盘「恢复上次显示配置」：走<b>保留锁定</b>的入口（SDS §5.8 互锁第 2 条）。
    /// </summary>
    /// <remarks>
    /// <b>为什么不是 <c>RestoreLastConfigAsync</c></b>：快照按定义是"扩展之前"的配置，
    /// 恢复它必然抹掉"内置 + 外接"，而控制中心此刻就在内置屏上——用不带锁的入口，
    /// 用户点一次托盘恢复就把自己从锁定模式里踢了出来，还得再进设置页点回「扩展」。
    /// 互锁第 2 条把托盘与热键、设置页并列，三者必须走同一个入口。
    /// <c>internal</c> 而不是 <c>private</c>：它的调用点（原生菜单回调）在用例里起不来，
    /// 而"到底调了哪个入口"只能靠一个真 <see cref="DisplaySessionService"/> 加桩平台来证明。
    /// </remarks>
    internal void RestoreLastConfig()
    {
        // 同步取结果：服务返回的是已完成的 Task（内部无 IO 等待），不会阻塞消息泵。
        var result = _service.RestoreLastConfigKeepLockAsync().GetAwaiter().GetResult();
        _report(result.Code, LocalizedText.Format("S.Tray.EscapeHatchResult", ("detail", result.Message)));
        _afterRestore();
    }
}

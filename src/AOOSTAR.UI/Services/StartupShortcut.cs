using System.IO;
using System.Reflection;
using AOOSTAR.UI.Services.Diagnostics;

namespace AOOSTAR.UI.Services;

/// <summary>
/// 用户级「开机自启」快捷方式：<c>%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\AOOSTAR.lnk</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么需要用户级这一个</b>：安装器把自启写在<b>公共</b>启动目录（<c>%ProgramData%\…\Startup</c>），
/// 那份需要管理员权限，应用内改不了——于是"我不想开机自启"这件事在界面上没有出口，
/// 用户只能去重装/手删文件。用户级启动目录写权限是当前用户自己的，不需要提权，
/// 也不触发 UAC，正好补上这个出口。
/// </para>
/// <para>
/// <b>与安装器同源</b>：仍用 <c>WScript.Shell</c> 写 <c>.lnk</c>（安装脚本用的是同一个 COM 组件），
/// 这样两处产出的快捷方式在目标/工作目录/图标上的行为一致；COM 不可用时退回
/// "把公共启动目录那份复制过来"，至少名字与目标是对的（图标可能缺，视觉上仍可辨认）。
/// </para>
/// </remarks>
public sealed class StartupShortcut
{
    /// <summary>快捷方式文件名（与安装器的 <c>AOOSTAR.lnk</c> 同名：两处只应有一份意图）。</summary>
    public const string LinkName = "AOOSTAR.lnk";

    private readonly string _userStartupDir;
    private readonly string _commonStartupDir;
    private readonly string _targetPath;

    /// <summary>构造。</summary>
    /// <param name="userStartupDir">
    /// 用户启动目录。<c>null</c> = 系统的 <see cref="Environment.SpecialFolder.Startup"/>。
    /// 注入点存在是为了让用例在临时目录里验"建了/删了"，而不去碰真实启动目录。
    /// </param>
    /// <param name="commonStartupDir">
    /// 公共启动目录。<c>null</c> = <see cref="Environment.SpecialFolder.CommonStartup"/>。
    /// 只读：应用内不写这里（要管理员权限），仅在 COM 失败时当作复制源。
    /// </param>
    /// <param name="targetPath">
    /// 快捷方式指向的可执行文件。<c>null</c> = 当前进程的可执行文件
    /// （<see cref="Environment.ProcessPath"/>）。
    /// </param>
    public StartupShortcut(
        string? userStartupDir = null,
        string? commonStartupDir = null,
        string? targetPath = null)
    {
        _userStartupDir = userStartupDir
            ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        _commonStartupDir = commonStartupDir
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        _targetPath = targetPath ?? Environment.ProcessPath ?? string.Empty;
    }

    /// <summary>用户级快捷方式的完整路径。</summary>
    public string UserLinkPath => Path.Combine(_userStartupDir, LinkName);

    /// <summary>安装器写的公共级快捷方式路径。</summary>
    public string CommonLinkPath => Path.Combine(_commonStartupDir, LinkName);

    /// <summary>用户级快捷方式是否存在。</summary>
    public bool UserLinkExists => File.Exists(UserLinkPath);

    /// <summary>公共级（安装器）快捷方式是否存在。</summary>
    public bool CommonLinkExists => File.Exists(CommonLinkPath);

    /// <summary>开机自启是否生效：两处任一份存在即生效（同一 exe 单实例，重叠无副作用）。</summary>
    public bool IsEnabled => UserLinkExists || CommonLinkExists;

    /// <summary>
    /// 建用户级快捷方式（幂等：已存在直接成功）。
    /// </summary>
    /// <returns>成功后 <see cref="UserLinkPath"/> 必然存在；失败返回 <c>false</c>（原因已进日志）。</returns>
    public bool Create()
    {
        // 已存在就不重建：重建会覆盖用户手工改过的工作目录/图标，而"打开"的语义只是"确保有"。
        if (UserLinkExists)
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(_userStartupDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("startup", "用户启动目录不可写：" + _userStartupDir, ex); // i18n:ignore 日志串
            return false;
        }

        if (TryCreateWithCom())
        {
            return true;
        }

        return TryCopyCommonLink();
    }

    /// <summary>删用户级快捷方式（不存在也算成功：目标是"没有它"）。</summary>
    /// <returns>删除后 <see cref="UserLinkExists"/> 为 <c>false</c> 时返回 <c>true</c>。</returns>
    public bool Remove()
    {
        try
        {
            File.Delete(UserLinkPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("startup", "删除自启快捷方式失败：" + UserLinkPath, ex); // i18n:ignore 日志串
        }

        return !UserLinkExists;
    }

    /// <summary>用 <c>WScript.Shell</c> 写快捷方式（与安装脚本同源）。</summary>
    /// <remarks>
    /// 走反射而不是 <c>dynamic</c>：这是唯一的 COM 晚绑定调用点，反射让"调了哪些属性"
    /// 在代码里一眼可数，也不必为一次调用引入动态分派。
    /// </remarks>
    private bool TryCreateWithCom()
    {
        if (_targetPath.Length == 0)
        {
            // 取不到自身路径（极窄的宿主场景）：无从建快捷方式，交给复制兜底。
            UiLog.Write("startup", "没有可用的目标路径，跳过 COM 创建"); // i18n:ignore 日志串
            return false;
        }

        try
        {
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                UiLog.Write("startup", "WScript.Shell 不可用，改用复制兜底"); // i18n:ignore 日志串
                return false;
            }

            object? shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return false;
            }

            object? shortcut = shellType.InvokeMember(
                "CreateShortcut", BindingFlags.InvokeMethod, null, shell, [UserLinkPath]);
            if (shortcut is null)
            {
                return false;
            }

            Type shortcutType = shortcut.GetType();
            _ = shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, [_targetPath]);
            string? workingDirectory = Path.GetDirectoryName(_targetPath);
            if (!string.IsNullOrEmpty(workingDirectory))
            {
                _ = shortcutType.InvokeMember(
                    "WorkingDirectory", BindingFlags.SetProperty, null, shortcut, [workingDirectory]);
            }
            _ = shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, ["AOOSTARController"]);
            // Save 才真正落盘：前面几步都只改内存里的快捷方式对象。
            _ = shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);

            return UserLinkExists;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // COM 晚绑定的失败面很宽（组件注销、策略禁用脚本宿主、属性名不被识别……）。
            // 这里不细分类型：任何一条都只意味着"这条创建路径不可用"，下一步走复制兜底。
            UiLog.Error("startup", "通过 WScript.Shell 创建快捷方式失败", ex); // i18n:ignore 日志串
            return false;
        }
    }

    /// <summary>兜底：把安装器写的公共级 <c>.lnk</c> 复制到用户级启动目录。</summary>
    /// <remarks>
    /// 复制出来的快捷方式指向同一个 exe（内容就是一份 .lnk 文件），所以"能不能自启"这件事成立；
    /// 只有"COM 创建"才有的自定义项（描述、工作目录）会沿用安装器那份的值。
    /// </remarks>
    private bool TryCopyCommonLink()
    {
        if (!File.Exists(CommonLinkPath))
        {
            UiLog.Write("startup", "没有可复制的公共快捷方式：" + CommonLinkPath); // i18n:ignore 日志串
            return false;
        }

        try
        {
            File.Copy(CommonLinkPath, UserLinkPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Error("startup", "复制公共快捷方式失败", ex); // i18n:ignore 日志串
            return false;
        }
    }
}

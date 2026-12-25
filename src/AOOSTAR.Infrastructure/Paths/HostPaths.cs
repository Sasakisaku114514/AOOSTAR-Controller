namespace AOOSTAR.Infrastructure;

/// <summary>宿主用到的全部路径（SDS §2.2 部署视图）。<b>可注入</b>：控制台模式与测试不该写进真实安装目录。</summary>
/// <remarks>
/// <para>
/// <b>为什么从 <c>AOOSTAR.AgentService.Composition</c> 下沉到本层</b>：
/// Guardian 是独立进程，<b>不引用</b> AgentService 工程，但存活判定与回退需要
/// heartbeat / capability / audit 三条路径（M5 计划 §2.3 交付物 11）。
/// 路径常量放组合根会让 Guardian 要么复制一份（两处漂移 = 审计链读错目录），要么反向依赖宿主（层次倒置）。
/// </para>
/// <para>
/// 下沉只移动位置，<b>语义不变</b>：生产路径仍是 <c>%ProgramFiles%\AOOSTARController</c> + <c>%ProgramData%\AOOSTARController</c>。
/// </para>
/// </remarks>
/// <param name="InstallRoot">安装根，例如 <c>%ProgramFiles%\AOOSTARController</c>（只读）。</param>
/// <param name="DataRoot">机器级数据根，例如 <c>%ProgramData%\AOOSTARController</c>。</param>
public sealed record HostPaths(string InstallRoot, string DataRoot)
{
    /// <summary>生产路径。安装根<b>从进程自身位置反推</b>，不是写死的 <c>%ProgramFiles%\AOOSTARController</c>。</summary>
    public static HostPaths Default { get; } = CreateDefault();

    private static HostPaths CreateDefault()
    {
        var dataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AOOSTARController");
        var installRoot = FindInstallRoot(AppContext.BaseDirectory)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AOOSTARController");
        return new HostPaths(installRoot, dataRoot);
    }

    /// <summary>从某目录向上最多找 4 层，返回第一份"完整安装"的根；找不到返回 null。</summary>
    internal static string? FindInstallRoot(string startDirectory)
    {
        DirectoryInfo? current;
        try
        {
            current = new DirectoryInfo(startDirectory);
        }
        catch (ArgumentException)
        {
            // 路径形态非法（控制台模式下偶见相对路径）：当作找不到，走回退分支。
            return null;
        }

        for (var depth = 0; depth < 4 && current is not null; depth++)
        {
            if (LooksLikeInstallRoot(current.FullName))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    private static bool LooksLikeInstallRoot(string directory)
        => (File.Exists(Path.Combine(directory, "manifest.json"))
            || File.Exists(Path.Combine(directory, "config", "manifest.json")))
           && Directory.Exists(Path.Combine(directory, "ui"))
           && Directory.Exists(Path.Combine(directory, "service", "agent"));

    /// <summary>审计目录（<c>audit\</c>，SDS §7）。</summary>
    public string AuditDirectory => Path.Combine(DataRoot, "audit");

    /// <summary>心跳文件（<c>heartbeat.bin</c>）。</summary>
    public string HeartbeatFile => Path.Combine(DataRoot, "heartbeat.bin");

    /// <summary>诊断日志目录（<c>logs\</c>）：guardian 等单文件日志都落在这里。</summary>
    /// <remarks>
    /// 只派生一次、由各宿主共用的理由：日志目录写错的表现是"日志凭空消失"，
    /// 而排查的人一定先来这里找文件——路径拼接分散在各处就会一处处对不上。
    /// </remarks>
    public string LogDirectory => Path.Combine(DataRoot, "logs");

    /// <summary>上次会话状态标记（<c>last-session.json</c>，服务侧 <c>ISessionStateMarker</c> 的落盘位置）。</summary>
    public string SessionStateFile => Path.Combine(DataRoot, "last-session.json");

    /// <summary>崩溃熔断计数目录（<c>startup-count.json</c> 落在这一层）。</summary>
    public string StartupCountDirectory => DataRoot;

    /// <summary>新布局配置目录（<c>config\</c>）：manifest 与 capability 从根移入的位置。</summary>
    public string ConfigDirectory => Path.Combine(InstallRoot, "config");

    /// <summary>新布局脚本目录（<c>scripts\</c>）：uninstall.ps1 从根移入的位置。</summary>
    public string ScriptsDirectory => Path.Combine(InstallRoot, "scripts");

    /// <summary>新布局是否为实际生效形态（仅 config\manifest.json 存在）。</summary>
    public bool IsNewLayout => File.Exists(Path.Combine(ConfigDirectory, "manifest.json"));

    /// <summary>
    /// 清单路径：新布局 <c>config\manifest.json</c> 优先，旧布局根 <c>manifest.json</c> 回退。
    /// </summary>
    public string ManifestJson => ResolvePath("manifest.json", Path.Combine("config", "manifest.json"));

    /// <summary>能力配置（与 detached 签名 <c>.p7s</c> 同目录），新布局优先。</summary>
    public string CapabilityJson => ResolvePath("capability.json", Path.Combine("config", "capability.json"));

    /// <summary>按"新路径优先、旧根回退"解析安装根下文件；调用方只读取，不写。</summary>
    private string ResolvePath(string legacyRelative, string newRelative)
    {
        var preferred = Path.Combine(InstallRoot, newRelative);
        return File.Exists(preferred) ? preferred : Path.Combine(InstallRoot, legacyRelative);
    }

    /// <summary>机器级设置（<c>settings.json</c>，只读给用户）。</summary>
    public string MachineSettings => Path.Combine(DataRoot, "settings.json");
}

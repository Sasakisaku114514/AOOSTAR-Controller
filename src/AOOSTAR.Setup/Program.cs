// AOOSTARController 一键安装 bootstrapper（M9 D1，docs/plans/2026-11-02-m9-ui-2-plan.md §3、2026-11-03-m9.1 §4）
//
// 流程：双击 → 检测管理员令牌，无则 runas 重启自身（UAC）→ 解压内嵌 zip 到
// %TEMP%\AOOSTARSetup-<rand> → ① 安装位置页（默认值 + 浏览 + 校验）→ ② 调包内 install.cmd
// （捕获输出，一行不改——它已过真机验证）→ 成功：绿字"安装完成"+ 桌面快捷方式复选框 + 启动按钮；
//   失败：红字 + 退出码透传 + 安装日志路径。退出前清理解压目录。
//
// 硬约束：
//  - 失败绝不静默：窗口可读错误 + 日志落盘（%TEMP%\AOOSTARController-Setup-<ts>.log）+ 退出码透传。
//  - install.cmd / install_aoostar.ps1 既有安装语义零改动（只新增 -InstallRoot 的传递与路径变量化）。
//  - dry-run（--dry-run）：跳过 UAC 与 UI，完整演练"解压 → 定位 install.cmd → 校验安装位置 →
//    调用链"，但把 install.cmd 换成 cmd /c echo（不真装）；另做一次 child exit 42 的退出码透传演练。
//    供 tools/verify_setup_exe.ps1 在本机做集成验证。
//
// 参数（内部）：
//  --dry-run           演练模式，无窗口、无 UAC、不真装
//  --install-root <p>  dry-run 下覆盖安装位置（用于验证自定义路径与非法路径两条分支）
//  --machine-model <c> 机型预选（M14.1，auto|gem12|gem12max|gem12plus|macol|maco|aoostaramd|aoostarintel；
//                      旧值 hx370 仍接收并迁移为 aoostaramd + cpu=hx370）：只预选安装页下拉 / dry-run 直送命令行
//  --cpu-model <code>  CPU 预选（M14.1 成对校验：须 ∈ 所选机型的清单∪other，auto 时 ∈ 全集）：同上。
//                      非法值/非法对均双双回缺省并留 machine-profile-arg-ignored 日志（预选失败不影响安装）
//  --log <path>        显式指定日志路径（verify 脚本用；缺省落 %TEMP%）
//  --result-file <p>   UAC 提权重启后，子进程把 "<退出码>\t<日志路径>" 写回该文件，
//                      父进程读取后原样退出（runas 的子进程退出码不能可靠经句柄取回）
//  --uninstall         卸载模式（控制面板的 UninstallString 指向本 exe 的这个开关）：
//                      三步页 确认 → 进度 → 完成，实际删除由 uninstall.ps1 执行
//  --wait-pid <pid>    卸载副本专用：先等该进程退出（父进程的 exe 映像锁会让目录删不掉）
//  --probe-uninstall   SetupDriver 的探针形态 = --uninstall --dry-run（dry-run 也建窗口）
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
// Compile Include 进来的 Domain 文件（M14：机型枚举 + CPU 清单）在其自己的命名空间里
using AOOSTAR.Domain;

using Metrics = AOOSTAR.Setup.SetupLayout;

namespace AOOSTAR.Setup;

internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitInternalError = 1;
    private const int ExitUacCancelled = 1223; // ERROR_CANCELLED，与 shell 提权取消语义一致
    // 用户在安装位置页主动取消：沿用 Windows Installer 的 ERROR_INSTALL_USEREXIT(1602)，
    // 与"安装失败(1)"和"UAC 取消(1223)"区分开——三者对用户/外层脚本的动作完全不同。
    private const int ExitUserCancelled = 1602;

    // 卸载时找不到安装位置：**必须自己判**，不能靠 uninstall.ps1 报"未安装"——
    // 它在目录不存在时一路跑到 exit 0，外层会以为卸干净了（SDS v1.1 修订 5）。
    private const int ExitNotInstalled = 2;

    /// <summary>卸载脚本路径：新布局 <c>scripts\uninstall.ps1</c> 优先，旧根回退。</summary>
    private static string ResolveUninstallPs1(string root)
    {
        var preferred = Path.Combine(root, "scripts", "uninstall.ps1");
        return File.Exists(preferred) ? preferred : Path.Combine(root, "uninstall.ps1");
    }

    /// <summary>目录里确实有卸载脚本（新布局或旧根均可）。</summary>
    private static bool HasUninstallPs1(string dir) => File.Exists(ResolveUninstallPs1(dir));

    // 安装子进程的硬超时（N19）：install.ps1 自带 180 s/服务的启动等待、20 s/服务的删除等待，
    // 加上数百 MB 分组件复制，正常升级在 2-3 分钟量级；15 分钟只会在真卡死时触发。
    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(15);

    // 超时提示必须回答三件事：装到一半（不是"没装"）、回滚没有执行（快照因此还在）、
    // 以及重试时可能撞上的那个守卫（装到一半时 manifest.json 还没落盘，重跑会被判"不是 AOOSTARController 安装"）。
    // 旧文案对全新安装是错的：首装分支的快照是空的（install_aoostar.ps1 的 -Snapshot ''），
    // 那句"已保留回滚快照"会让用户去一个不存在的地方找快照。
    //
    // 四句话是**一段完整提示**，不是四个可独立重排的句子：de/ru 里"日志："这半句要落在
    // 不同的位置、安装目录必须跟在自己的定语后面，所以整段做成一个模板（SDS §3.3 / 风险 R2）。
    // 换行留在模板里（JSON 的 \n 与源码的 "\n" 是同一个字符），不靠调用方拼 <br>。
    private static string RunTimeoutMessage(string installRoot) =>
        InstallerText.T("setup.fail.run-timeout", ("root", installRoot), ("log", _logPath));

    private static readonly object LogLock = new();
    private static readonly StringBuilder InstallOutput = new();
    private static readonly StringBuilder InstallTrace = new();
    private static readonly ConcurrentQueue<(int Seq, string Key, string Detail)> StageQueue = new();
    private static string _logPath = "";

    /// <summary>预览模式（<c>--preview-ui</c>）：只画界面，不提权、不解包、不允许安装。</summary>
    private static bool PreviewMode;

    /// <summary>预览窗口句柄（供 60 秒自动关闭用；非预览模式恒为 Zero）。</summary>
    private static IntPtr _previewWindow;

    /// <summary>预览卸载（<c>--preview-uninstall</c>）：本机没装也能画确认页，不允许真卸载。</summary>
    private static bool PreviewUninstallMode;

    /// <summary>卸载项在注册表里的位置（安装器/卸载器读的是同一条）。</summary>
    private const string UninstallKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController";

    [STAThread]
    private static int Main(string[] args)
    {
        // --probe-uninstall 是 SetupDriver 的探针形态：等价于 --uninstall --dry-run。
        // dry-run 也建窗口（SDS v1.1 修订 7），否则"复选框默认值"没有任何观测面。
        bool probeUninstall = HasArg(args, "--probe-uninstall");
        // --preview-uninstall（2026-11-27）：本机没装也能看卸载确认页。
        // 必须在 uninstall/dryRun 判定**之前**解析：这两个分支都要读它（顺序错了会掉进安装路径）。
        PreviewUninstallMode = HasArg(args, "--preview-uninstall");
        // 独立卸载器（AOOSTARController.Uninstall.exe）：**按文件名**默认进卸载模式，不需要调用方带 --uninstall。
        // 用文件名而不是第二个编译开关：同一份二进制改个名字就能当卸载器，
        // 不必维护第二套入口/第二份分支（两份入口最容易在后续改动里漂移）。
        bool uninstallerExe = UninstallCopyArgs.IsStandalone(Environment.ProcessPath);
        bool uninstall = uninstallerExe || HasArg(args, "--uninstall") || probeUninstall || PreviewUninstallMode;
        // 预览卸载按 dry-run 走：不提权、不删文件，只把确认页画出来（卸载按钮另外禁用）。
        bool dryRun = HasArg(args, "--dry-run") || probeUninstall || PreviewUninstallMode;
        // -Silent（QuietUninstallString 用的）：卸载三步页不等人点击，走完即退。
        // 不新增"无界面"分支：那会让复选框默认值、状态行这类只在窗口里存在的验收面失去观察点。
        // --preview-ui（2026-11-27）：只画安装页、不提权、不允许安装。
        // 存在理由：正常路径会提权重启，窗口落在 UAC 之后的桌面上，开发机抓不到画面，
        // 界面改动只能"改完上真机再看"。有了它，布局能在本机截图里迭代（也供设计评审）。
        PreviewMode = HasArg(args, "--preview-ui");
        bool silent = HasSwitch(args, "-Silent") || HasArg(args, "--silent");
        // --delete-data / -DeleteData（2026-11-25）：静默卸载此前无法表达"连用户数据一起删"——
        // GUI 靠确认页复选框，而无人在场时复选框恒不勾（-KeepData 恒派生），
        // 现场表现为"静默卸载完成，%ProgramData%\AOOSTARController 还在"。开关把这件事变成可脚本化的意图。
        bool deleteData = HasSwitch(args, "--delete-data");
        string? resultFile = GetArgValue(args, "--result-file");
        string? logArg = GetArgValue(args, "--log");
        _logPath = logArg ?? Path.Combine(
            Path.GetTempPath(), "AOOSTARController-Setup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");

        // 文案表必须在**任何窗口出现之前**就位（SDS §2.2）：窗口标题/按钮一旦先按字面量建出来，
        // 之后 Load 也换不回首帧。日志出口先接上再 Load，否则加载失败的诊断只写进 Debug.WriteLine，
        // Release 下等于没日志（Debug 输出没有监听者）——这正是本批审核要求接线的理由。
        //
        // dry-run（含 --probe-uninstall）是 CI 的自动化/验收路径：按 SDS §2.2 第 3 条跳过 Load，
        // 不把验收脚本硬绑在文案资源上。安装侧该分支本来就没有窗口；探针形态即使建窗口，
        // chrome 5 条也有 FallbackChrome 兜底，不会出现空字。
        InstallerText.LogSink = SafeLog;

        // --probe-text[=all|<lang>]（G3 诊断）：只把文案表加载一遍、把结果打到标准输出，
        // 不建窗口、不碰注册表、不读 payload。存在的理由：真机（370）的 SSH 会话在 session 0，
        // GUI 起不来，"表能不能在目标机上从嵌入资源里读出来"就只剩人眼看截图这一条证据；
        // 有了这个开关，它变成一行可断言的文本。
        if (HasArg(args, "--probe-text") || args.Any(a => a.StartsWith("--probe-text=", StringComparison.OrdinalIgnoreCase)))
        {
            return ProbeText(GetArgValue(args, "--probe-text"));
        }

        if (!dryRun || PreviewUninstallMode)
        {
            // 语言候选链（G3）：落盘的原选择 → 落盘的 UI 值 → 系统 UI 语言 → 缺省。
            // 预览卸载虽然走 dry-run，但界面要给人看：不加载文案表，标题会显示成 ⟦key⟧。
            // 每一级都真的 Load 一次，失败（表没打包）才轮到下一级——不能只挑一个值就完事：
            // 静默安装从没写过注册表时，之前会直接落 zh-Hans，日文/法文用户第一次看到的就是中文。
            LoadStartupLanguage(uninstall);
        }

        int code;
        try
        {
            code = uninstall
                ? RunUninstall(args, dryRun, probeUninstall || PreviewUninstallMode, silent, deleteData)
                : Run(args, dryRun);
        }
        catch (Exception ex)
        {
            SafeLog("FATAL " + ex.GetType().Name + ": " + ex.Message);
            SafeLog(ex.StackTrace ?? "(no stack)");
            // 模式不同，用户看到的程序名必须跟着变：卸载时弹"安装程序内部错误"只会让人以为是装错了东西。
            // 程序名与"内部错误/日志"两段必须整句成模板：de/ru 的语序会把程序名放到句尾，
            // 前后缀拼接在翻译后必错（SDS §3.3 / 风险 R2）。两个键各带自己的程序名，不共用半句。
            // 两个分支各写一次 T("字面量键") 而不是把键塞进三元：键必须能被双向闭包测试直接扫到，
            // 否则"表里有、代码里没有"和"代码里有、表里没有"两种错都会从这个接缝溜过去。
            string fatalMessage = uninstall
                ? InstallerText.T("setup.window.fatal.uninstall", ("message", ex.Message), ("log", _logPath))
                : InstallerText.T("setup.window.fatal.install", ("message", ex.Message), ("log", _logPath));
            ShowFatal(dryRun, fatalMessage);
            code = ExitInternalError;
        }

        SafeLog("exit=" + code);
        if (resultFile is not null)
        {
            try { File.WriteAllText(resultFile, code + "\t" + _logPath, new UTF8Encoding(false)); }
            catch { /* 尽力而为；父进程侧还有句柄退出码兜底 */ }
        }
        return code;
    }

    // ------------------------------------------------------------------ 主流程

    /// <summary>
    /// 启动时的语言候选链：依次尝试直到有一张表真的能载入。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 顺序的理由：<c>SetupLanguage</c> 是用户上次在安装器里选的（含 fr/ru/es/ja），最能代表意图；
    /// <c>InstallLanguage</c> 是给主程序 UI 的映射值（旧版本只写过这一个）；系统 UI 语言用于
    /// **首次静默安装**（注册表里什么都没有）；最后才是缺省。
    /// </para>
    /// <para>
    /// <b>为什么不用"读到一个值就 Load、失败就放弃"</b>：注册表里可能留着旧版本写的、本版本没有表的
    /// 代码（例如将来删掉某种语言）。逐级回退保证界面永远有字，而不是退化成兜底 chrome。
    /// </para>
    /// </remarks>
    private static void LoadStartupLanguage(bool uninstall)
    {
        var candidates = new List<string?>(5)
        {
            uninstall ? UninstallLanguage.Resolve(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                ReadRegistryLanguage("InstallLanguage"), CultureInfo.CurrentUICulture) : null,
            ReadRegistryLanguage("SetupLanguage"),
            ReadRegistryLanguage("InstallLanguage"),
            MapCultureToLanguage(CultureInfo.CurrentUICulture.Name),
            InstallerText.DefaultLang,
        };

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !tried.Add(candidate))
            {
                continue;
            }

            InstallerText.Load(candidate);
            if (InstallerText.LastLoadError is null)
            {
                SafeLog("installer-text lang=" + InstallerText.CurrentLang);
                return;
            }

            SafeLog("installer-text load failed lang=" + candidate + " err=" + InstallerText.LastLoadError);
        }

        // 全部失败：留一张"空表 + 兜底 chrome"。Load 已经写过 LastLoadError，失败页会显示。
        InstallerText.Load(InstallerText.DefaultLang);
    }

    /// <summary>读 HKLM\SOFTWARE\AOOSTARController 下的一个语言值；不存在/为空/读失败返回 <c>null</c>。</summary>
    private static string? ReadRegistryLanguage(string valueName)
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\AOOSTARController");
            if (key?.GetValue(valueName) is string value && !string.IsNullOrWhiteSpace(value))
            {
                SafeLog("setup-language read " + valueName + "=" + value);
                return value;
            }
        }
        catch (Exception ex)
        {
            // 语言只是偏好：读不到就交给下一级，绝不能因为一个注册表值把安装/卸载拦下。
            SafeLog("setup-language read failed " + valueName + ": " + ex.GetType().Name + " " + ex.Message);
        }

        return null;
    }

    /// <summary>
    /// 只加载文案表并输出结果（诊断用，见 <c>--probe-text</c>）。
    /// </summary>
    /// <param name="which">语言代码；<c>null</c> 或 <c>all</c> = 全部已打包语言。</param>
    /// <returns>全部加载成功 <see cref="ExitOk"/>，否则 <see cref="ExitInternalError"/>。</returns>
    /// <remarks>
    /// 逐语言 <c>Load</c> 一次：这走的是产品路径上的同一句资源查找（<c>GetManifestResourceStream</c>），
    /// 所以它能证明"单文件出包后表仍在主程序集里"——那正是 G1a 风险 R4 的验收点。
    /// 输出格式固定（<c>PROBE-TEXT &lt;lang&gt; OK|FAIL …</c>），供脚本断言。
    /// </remarks>
    private static int ProbeText(string? which)
    {
        string[] languages = which is null || which.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? ["zh-Hans", "en", "zh-Hant", "ja", "fr", "ru", "es", "de"]
            : [which];

        int failed = 0;
        foreach (string lang in languages)
        {
            InstallerText.Load(lang);
            if (InstallerText.LastLoadError is null)
            {
                SafeLog("probe-text lang=" + lang + " ok");
                Console.WriteLine("PROBE-TEXT " + lang + " OK title=" + InstallerText.T("setup.window.title"));
            }
            else
            {
                failed++;
                SafeLog("probe-text lang=" + lang + " FAIL " + InstallerText.LastLoadError);
                Console.WriteLine("PROBE-TEXT " + lang + " FAIL " + InstallerText.LastLoadError);
            }
        }

        Console.WriteLine("PROBE-TEXT-SUMMARY total=" + languages.Length + " failed=" + failed);
        return failed == 0 ? ExitOk : ExitInternalError;
    }

    /// <summary>
    /// 系统 UI 语言 → 安装器语言代码（G3 起摆在 Program 层：启动期要它，SetupUi 也要它）。
    /// </summary>
    /// <remarks>
    /// 繁体三地（台/港/澳）先于泛 zh 判断：否则 zh-TW 会被归到简体。
    /// 认不出的一律给 <c>en</c>——它是最可能"有表且能读"的兜底，而不是某种用户看不懂的语言。
    /// </remarks>
    private static string MapCultureToLanguage(string name)
    {
        if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return name.Contains("TW", StringComparison.OrdinalIgnoreCase)
                || name.Contains("HK", StringComparison.OrdinalIgnoreCase)
                || name.Contains("MO", StringComparison.OrdinalIgnoreCase)
                ? "zh-Hant"
                : "zh-Hans";
        }

        foreach (string prefix in new[] { "en", "fr", "ru", "es", "ja", "de" })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return prefix;
            }
        }

        return "en";
    }

    private static int Run(string[] args, bool dryRun)
    {
        SafeLog("start exe=" + Environment.ProcessPath + " dryRun=" + dryRun +
                (args.Length > 0 ? " args=" + string.Join(' ', args) : ""));

        // UAC：非 dry-run 且非管理员 → runas 重启自身，结果经 result-file 透传。
        // 预览模式不提权：它不写任何东西，提权只会把窗口搬到一个截不到图的桌面上。
        if (!dryRun && !PreviewMode && !IsAdmin())
        {
            return RelaunchElevated(args);
        }

        if (PreviewMode)
        {
            // 预览路径不读 payload（开发机构建没有嵌入 zip），也不碰注册表：
            // 只借 UpgradePlan 给出一页正常的标题/按钮文案，把界面画出来。
            (string previewRoot, string _) = ResolveDefaultInstallRoot();
            UpgradeDecision previewDecision = UpgradePlan.Decide(
                ReadInstalledState(), "0.0.0-preview", "0.0.0", false, false);
            SafeLog("preview-ui: 只画界面，不安装");  // i18n:ignore 日志/排障

            // 60 秒后自己关窗：预览进程是提权起来的（清单要求 admin），
            // 关闭它需要同等级权限——自动化脚本关不掉，只能让它自己退，
            // 否则每抓一次图就在桌面上留一个窗口。
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                if (_previewWindow != IntPtr.Zero)
                {
                    _ = Native.PostMessageW(_previewWindow, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                }
            });

            return InstallWithUi(
                "preview-install.cmd", "1.0.0-beta.2", previewRoot, previewDecision, null, false);
        }

        string extractDir = Path.Combine(
            dryRun ? Path.GetTempPath() : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AOOSTARSetup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extractDir);
        try
        {
            ExtractPayload(extractDir);
            SafeLog("extract=" + extractDir + " files=" +
                    Directory.EnumerateFiles(extractDir, "*", SearchOption.AllDirectories).Count());

            string packageDir = LocatePackageDir(extractDir);
            VerifyRequiredFiles(packageDir);
            string installCmd = Path.Combine(packageDir, "install.cmd");
            SafeLog("install.cmd=" + installCmd);
            (string version, string numeric, string head, bool versionUnknown) = ReadPackageManifest(packageDir);
            SafeLog("package version=" + version + " numeric=" + numeric + " head=" + head
                    + " versionUnknown=" + versionUnknown
                    + "（版本/commit 与 zip 同源：读自包内 manifest.json）");  // i18n:ignore 日志/排障

            // 版本闸：包版本 × 本机已装版本。任何一边"不可比较"都默认拒绝，
            // 只有用户显式 --force-version-unknown 才放行（SDS §3.2）。
            bool forceVersionUnknown = HasSwitch(args, "--force-version-unknown");
            UpgradeDecision decision = UpgradePlan.Decide(
                ReadInstalledState(), version, numeric, versionUnknown, forceVersionUnknown);
            SafeLog("upgrade-plan=" + decision.Kind + " installed=" + decision.InstalledLabel
                    + " package=" + decision.PackageLabel
                    + (decision.Note is null ? "" : " note=" + decision.Note));

            (string defaultRoot, string rootSource) = ResolveDefaultInstallRoot();
            SafeLog("default install root=" + defaultRoot + "（来源 " + rootSource + "）");  // i18n:ignore 日志/排障

            // CLI 预选（M14.1 SDS §4）：--machine-model/--cpu-model 成对归一后只预选安装页下拉；
            // dry-run 没有下拉，预选值直接折进 install-args。非法值/非法对不阻断安装：双双回缺省 + 留日志
            // （与 install.ps1 对 -CpuModel 非法值仍 Fail 的语义刻意不同）——预选失败不该把"装"这件事拦下。
            (string cliMachine, string cliCpu) =
                NormalizeMachineProfileArgs(GetArgValue(args, "--machine-model"), GetArgValue(args, "--cpu-model"));
            SetupUi.SetCliMachineProfile(cliMachine, cliCpu);

            if (dryRun)
            {
                return DryRun(extractDir, installCmd, version, head,
                    GetArgValue(args, "--install-root"), defaultRoot, rootSource, decision, cliMachine, cliCpu);
            }

            // --install-root：与 dry-run 同一个参数名。给运维/自动化用，也让验收驱动
            // 不必往编辑框里注入文本（跨进程 WM_SETTEXT 在 370 上出现过"返回成功但文本没变"）。
            string? cliRoot = GetArgValue(args, "--install-root");
            if (!string.IsNullOrWhiteSpace(cliRoot))
            {
                SafeLog("install root from command line: " + cliRoot);
            }
            return InstallWithUi(installCmd, version, defaultRoot, decision, cliRoot, forceVersionUnknown);
        }
        finally
        {
            TryCleanup(extractDir);
        }
    }

    private static bool IsAdmin()
        => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    // ------------------------------------------------------------------ 卸载（同一 exe 的第二模式）
    //
    // 卸载器就是安装器自己：控制面板的 UninstallString 指向 <InstallRoot>\AOOSTARController.Setup.exe --uninstall。
    // 双模式而不是独立 uninstaller 的理由是"只有一份 UI 代码"——主题、自绘按钮、进度条、日志口径
    // 全部复用，卸载界面不可能与安装界面长得不一样。
    //
    // 三层进程（SDS v1.1 修订 1）：
    //   ① 父（在 InstallRoot 内，exe 映像锁会挡住删目录）→ 复制自身到 %TEMP%\AOOSTARUninstall-<rand>
    //      → 启动副本 → **立即退出 0**（等副本退出再删，等于什么都没解决）
    //   ② 副本：--wait-pid 等父真正消失 → 提权 → 三步页
    //   ③ 提权后的副本：调 uninstall.ps1 干活（删除/注册表全在脚本里，界面只做壳）
    private static int RunUninstall(string[] args, bool dryRun, bool probe, bool silent = false, bool deleteData = false)
    {
        SafeLog("uninstall start exe=" + Environment.ProcessPath + " dryRun=" + dryRun
                + " probe=" + probe + (args.Length > 0 ? " args=" + string.Join(' ', args) : ""));

        string? root = ResolveUninstallRoot(args);
        if (root is null && PreviewUninstallMode)
        {
            // 预览：本机没装也照样画确认页，摘要用一条示例路径（不会被执行——dry-run + 按钮禁用）。
            root = @"C:\Program Files\AOOSTAR Controller";
            SafeLog("preview-uninstall: 使用示例安装路径 " + root);  // i18n:ignore 日志/排障
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                if (_previewWindow != IntPtr.Zero)
                {
                    _ = Native.PostMessageW(_previewWindow, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                }
            });
        }

        if (root is null)
        {
            SafeLog("uninstall: no install root found");
            // 两句话合成**一个**键：它们是一段完整提示（结论 + 下一步），译文里"请在设置里重试"
            // 可能落到句首；拆成两个键再拼，de/ru 的语序就没有落地的地方了（SDS §3.3 / R2）。
            MessageBoxSafe(
                InstallerText.T("setup.error.uninstall-root-missing"),
                error: true, caption: InstallerText.T("setup.window.caption.uninstall"));
            return ExitNotInstalled;
        }
        SafeLog("uninstall root=" + root);

        string? waitPid = GetArgValue(args, "--wait-pid");

        // 自己在安装目录里就得换到 TEMP 再动手：Windows 不允许删除正在执行的 exe，
        // uninstall.ps1 的 Remove-Item 会失败，残留判定随后判"目录仍存在" → 每次卸载 exit 2。
        if (!dryRun && waitPid is null && IsUnderDirectory(Environment.ProcessPath ?? string.Empty, root))
        {
            return SpawnUninstallCopy(root, silent, dryRun, probe, deleteData);
        }

        if (waitPid is not null)
        {
            if (int.TryParse(waitPid, out int pid))
            {
                WaitForPidExit(pid);
            }
            else
            {
                SafeLog("wait-pid ignored (not a number): " + waitPid);
            }
        }

        // 提权放在等待之后：父进程以普通身份启动也没关系，删除动作在提权后的副本里做。
        if (!dryRun && !IsAdmin())
        {
            return RelaunchElevated(args);
        }

        // 两种 dry-run 形态（SDS v1.1 修订 7）：
        //  --probe-uninstall  停在确认页等探针操作（AOOSTAR.SetupDriver 用它读复选框默认值并点"卸载"）；
        //  --uninstall --dry-run 全自动走完三步页（verify_setup_exe 用 Start-Process -Wait 等退出码，
        //  等人的点击会让它永远等下去）。两者都完整建窗口，都只把子进程换成 cmd /c echo。
        int exitCode = UninstallWithUi(root, ReadUninstallInfo(root), dryRun, autoRun: (dryRun && !probe) || silent, deleteData);
        // 副本（%TEMP%\AOOSTARUninstall-*）退出前安排延时自删：自己删不掉自己的映像。
        ScheduleSelfCleanup();
        return exitCode;
    }

    /// <summary>副本收尾：延时删除自己所在的 TEMP 目录（SDS v1.1 修订 1 第 5 步）。</summary>
    /// <remarks>
    /// 运行中的 exe 删不掉自己，所以交给一次性 cmd：<c>ping -n 3</c> 是"等 2 秒"的可移植写法
    /// （Windows 没有 sleep 命令）。只在 <c>%TEMP%\AOOSTARUninstall-*</c> 里做——安装目录里的
    /// Setup exe 退出时绝不能去删自己的安装目录。
    /// </remarks>
    private static void ScheduleSelfCleanup()
    {
        string? dir = Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty);
        string tempPrefix = Path.Combine(Path.GetTempPath(), "AOOSTARUninstall-");
        if (string.IsNullOrEmpty(dir) || !dir.StartsWith(tempPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            _ = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q " + Quote(dir),
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            SafeLog("self-cleanup scheduled: " + dir);
        }
        catch (Exception ex)
        {
            // 删不掉临时目录只是留几十 MB 垃圾，绝不能反过来影响"卸载已完成"这个结论。
            SafeLog("self-cleanup failed: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>
    /// 定位要卸载的安装根。顺序（SDS v1.1 修订 5）：显式参数 &gt; 注册表 InstallLocation &gt;
    /// exe 自身目录（有 manifest.json + uninstall.ps1）&gt; QuietUninstallString 的 -File 解析。
    /// </summary>
    /// <remarks>
    /// 第四条不能换成 UninstallString：新版它指向 Setup exe（没有 <c>-File</c>），
    /// <see cref="RootFromUninstallCommand"/> 恒返回 null——所以必须留注册表与自身目录两条更早的路径。
    /// </remarks>
    private static string? ResolveUninstallRoot(string[] args)
    {
        string? cli = GetArgValue(args, "--install-root");
        if (!string.IsNullOrWhiteSpace(cli))
        {
            string explicitRoot = NormalizeRoot(cli);
            // 显式参数也要求目录真的存在：手滑传错盘符时应该立刻说"没找到"，而不是让脚本
            // 去处理一个不存在的地方（它在目录不存在时一路跑到 exit 0）。
            // 刻意**不**校验 manifest.json：卸载必须能处理"装了一半 / 清单被删"的目录，
            // 而 dry-run 验收用的正是空临时目录（加清单校验会把它判成"未安装"）。
            if (Directory.Exists(explicitRoot))
            {
                SafeLog("uninstall root from command line: " + explicitRoot);
                return explicitRoot;
            }
            // 显式给了根就不再往下猜：落到注册表里的另一个安装上，等于拿错参数卸错目录。
            SafeLog("uninstall root from command line is not a directory: " + explicitRoot);
            return null;
        }

        if (RegistryUninstallRoot() is { } fromRegistry)
        {
            SafeLog("uninstall root from registry InstallLocation: " + fromRegistry);
            return fromRegistry;
        }

        string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty) ?? string.Empty;
        if (exeDir.Length > 0
            && File.Exists(Path.Combine(exeDir, "manifest.json"))
            && HasUninstallPs1(exeDir))
        {
            SafeLog("uninstall root from exe dir: " + exeDir);
            return NormalizeRoot(exeDir);
        }

        string? fromQuiet = QuietUninstallStringRoot();
        if (fromQuiet is not null)
        {
            SafeLog("uninstall root from QuietUninstallString: " + fromQuiet);
            return fromQuiet;
        }

        return null;
    }

    private static string? RegistryUninstallRoot()
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? sub = baseKey.OpenSubKey(UninstallKeyPath);
            if (sub?.GetValue("InstallLocation") is string loc && loc.Trim().Length > 0)
            {
                string raw = loc.Trim();
                if (Path.IsPathFullyQualified(raw))
                {
                    string normalized = NormalizeRoot(raw);
                    // 目录被手删过就不算"装了"：脚本在目录不存在时一路跑到 exit 0，
                    // 信任这个值等于让控制面板报"卸载成功"而什么都没删（审核建议 10）。
                    if (Directory.Exists(normalized))
                    {
                        return normalized;
                    }
                    SafeLog("registry InstallLocation missing on disk: " + normalized);
                }
                else
                {
                    SafeLog("registry InstallLocation not fully qualified: " + raw);
                }
            }
        }
        catch (Exception ex)
        {
            // 读不到注册表就当"没装过"继续往下找（可能是手删过键、只剩目录）。
            SafeLog("registry InstallLocation read failed: " + ex.GetType().Name + " " + ex.Message);
        }
        return null;
    }

    private static string? QuietUninstallStringRoot()
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? sub = baseKey.OpenSubKey(UninstallKeyPath);
            if (sub?.GetValue("QuietUninstallString") is string cmd && cmd.Length > 0)
            {
                return RootFromUninstallCommand(cmd);
            }
        }
        catch (Exception ex)
        {
            SafeLog("registry QuietUninstallString read failed: " + ex.GetType().Name + " " + ex.Message);
        }
        return null;
    }

    /// <summary>路径规范化：与 uninstall_aoostar.ps1 同一条口径（尾分隔符会让"看起来相同"的两串不相等）。</summary>
    private static string NormalizeRoot(string raw)
    {
        string text = raw.Trim();
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            SafeLog("root normalize failed: " + text + " :: " + ex.GetType().Name);
            return text;
        }
    }

    /// <summary>
    /// <paramref name="file"/> 是否位于 <paramref name="dir"/> 之内（不含 dir 本身）。
    /// 规范化 + OrdinalIgnoreCase 是必须的：`...\AOOSTARController\` 与 `...\AOOSTARController` 不相等时父子会各复制一次副本。
    /// </summary>
    private static bool IsUnderDirectory(string file, string dir)
    {
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(dir))
        {
            return false;
        }
        try
        {
            string f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(file));
            string d = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            return f.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            SafeLog("path compare failed: " + file + " vs " + dir + " :: " + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>把自身复制到 %TEMP%\AOOSTARUninstall-&lt;rand&gt; 并以副本继续卸载；本进程立即退出 0。</summary>
    /// <remarks>
    /// 退出码固定 0 而不是透传副本结果：控制面板不读它（也不等），真实结论在副本的完成页上；
    /// 父进程多活一毫秒都在和删除目录抢那把文件锁。
    /// 日志由副本自己写：两个进程共用一个日志文件只会交错，而继续跑完卸载的是副本。
    /// </remarks>
    private static int SpawnUninstallCopy(string root, bool silent, bool dryRun, bool probe, bool deleteData)
    {
        string self = Environment.ProcessPath
            ?? throw new InvalidOperationException(InstallerText.T("setup.error.self-path-missing"));
        string temp = Path.Combine(
            Path.GetTempPath(), "AOOSTARUninstall-" + Guid.NewGuid().ToString("N")[..8]);
        string copy = Path.Combine(temp, "AOOSTARController.Setup.exe");
        Directory.CreateDirectory(temp);
        File.Copy(self, copy, overwrite: true);

        var psi = new ProcessStartInfo
        {
            FileName = copy,
            WorkingDirectory = temp,
            UseShellExecute = false,
        };
        // 开关必须透传（2026-11-25 真机缺陷）：漏 -Silent → 副本停在确认页，
        // 父进程已 exit 0，用户看到的是"卸载了但什么都没发生"；
        // 漏 --dry-run / --probe-uninstall → 探针与演练会变成真卸载。
        foreach (var arg in UninstallCopyArgs.Build(
            root,
            Environment.ProcessId,
            Path.Combine(temp, "uninstall.result"),
            silent,
            dryRun,
            probe,
            deleteData))
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? child = Process.Start(psi);
        if (child is null)
        {
            throw new InvalidOperationException(InstallerText.T("setup.error.uninstall-copy-start-failed"));
        }
        SafeLog("uninstall copy=" + copy + " wait-pid=" + Environment.ProcessId + "（父立即退出 0）");  // i18n:ignore 日志/排障
        return ExitOk;
    }

    /// <summary>副本等父进程真正消失（等不到不算失败：最坏结果是删文件时多撞一次锁）。</summary>
    private static void WaitForPidExit(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            p.WaitForExit();
            SafeLog("wait-pid " + pid + " exited");
        }
        catch (ArgumentException)
        {
            // 进程已经不在：正是我们要的状态。
            SafeLog("wait-pid " + pid + " already gone");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            SafeLog("wait-pid " + pid + " wait failed: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>确认页要显示的事实：版本与安装位置（一行摘要）。</summary>
    /// <remarks>
    /// <b>为什么不再带数据占用</b>：那一项要给 PowerShell 一次 15 s 超时的全目录递归，
    /// 正是"点卸载先卡十几秒"的来源（审核建议 8）；而它换来的只是确认页上多一行参考数字。
    /// </remarks>
    /// <summary>
    /// 卸载确认页需要的三件事。<c>Version</c> 为 <c>null</c> = 注册表里读不到版本，
    /// **不要**在这里塞本地化的"未知"（见 <see cref="ReadDisplayVersion"/> 的注释）。
    /// </summary>
    private sealed record UninstallInfo(string? Version, string InstallRoot, string DataRoot);

    private static UninstallInfo ReadUninstallInfo(string root)
    {
        string dataRoot = Path.TrimEndingDirectorySeparator(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "AOOSTARController"));
        return new UninstallInfo(ReadDisplayVersion(), root, dataRoot);
    }

    private static string? ReadDisplayVersion()
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? sub = baseKey.OpenSubKey(UninstallKeyPath);
            if (sub?.GetValue("DisplayVersion") is string v && v.Trim().Length > 0)
            {
                return v.Trim();
            }
        }
        catch (Exception ex)
        {
            SafeLog("DisplayVersion read failed: " + ex.GetType().Name + " " + ex.Message);
        }
        // 读不到就返回 null，由渲染侧取词（G2 审核 S6）：
        // 以前在这里就取好"未知"并塞进 UninstallInfo，切语言后摘要会变成
        // "Installed 未知 · C:/..."——本地化必须发生在**渲染时**，不能发生在读取时。
        return null;
    }

    private static int UninstallWithUi(string root, UninstallInfo info, bool dryRun, bool autoRun, bool deleteData = false)
    {
        // dry-run / 探针形态不发声（M15 §4）：自动化环境里完成页的声音没有接收者，还会拖慢验具。
        SetupUi.SetDryRun(dryRun);

        // 自引用闭包：与安装侧同款——委托里要用 ui（PostDone），而 ui 的构造又要这个委托。
        SetupUi ui = null!;
        ui = new SetupUi(InstallerText.T("setup.window.title.uninstall"), _logPath, root, info,
            deleteData => StartUninstall(ui, root, deleteData, dryRun));
        ui.ShowUninstallConfirmPage();
        if (autoRun)
        {
            // 全自动：只把"点击"换成消息，页面仍然逐页建出来并切换（窗口创建/布局的缺陷照样会暴露）。
            // --delete-data 在这里落到复选框上：点击处理读的是控件状态，不认命令行意图。
            ui.AutoRun(deleteData ? true : null);
        }
        ui.MessageLoop();

        if (!ui.InstallStarted)
        {
            // 确认页取消/关窗：1602（ERROR_INSTALL_USEREXIT），不是"卸载失败"。
            SafeLog("cancelled at uninstall confirm page");
            return ui.Cancelled ? ExitUserCancelled : ExitInternalError;
        }
        return ui.ExitCode;
    }

    private static void StartUninstall(SetupUi ui, string root, bool deleteData, bool dryRun)
    {
        SafeLog("uninstall start root=" + root + " deleteData=" + deleteData + " dryRun=" + dryRun);
        var worker = new Thread(() =>
        {
            int exitCode = ExitInternalError;
            string output = "";
            try
            {
                lock (InstallOutput)
                {
                    _ = InstallOutput.Clear();
                }

                lock (InstallTrace)
                {
                    _ = InstallTrace.Clear();
                }

                string arguments = UninstallArguments(root, deleteData, dryRun, out var scriptPath);
                // dry-run 只换掉子进程（cmd /c echo）：派生的命令行必须原样进日志，
                // 验收脚本与 SetupDriver 都靠它断言 -KeepData 有没有被正确派生。
                string file = Path.Combine(Environment.SystemDirectory, dryRun ? "cmd.exe" : @"WindowsPowerShell\v1.0\powershell.exe");
                string callArgs = dryRun ? "/c echo [DRY-RUN] powershell.exe " + arguments : arguments;
                SafeLog("uninstall-call: " + file + " " + callArgs);
                // 工作目录不能落在被删的 root 上：cwd 在目录里同样是删除锁（370 卸载取证）。
                // dry-run 的 --install-root 可能是空目录（验收用例）——两种情况都落 TEMP。
                try
                {
                    (exitCode, output) = RunStreaming(file, callArgs, Environment.SystemDirectory, root);
                }
                finally
                {
                    if (!dryRun) File.Delete(scriptPath);
                }
                SafeLog("uninstall-script exit=" + exitCode);
                if (exitCode != ExitOk)
                {
                    SafeLog("uninstall output tail: " + Tail(output, 4000));
                }
            }
            catch (Exception ex)
            {
                SafeLog("uninstall thread FATAL " + ex.Message);
                // 这行是失败页详情区**第一行**（TailOf 之前），用户看得见：异常消息是数据，句子进表。
                output = InstallerText.T("setup.error.script-launch-failed.uninstall", ("message", ex.Message));
                exitCode = ExitInternalError;
            }
            ui.PostDone(exitCode, output);
        });
        worker.Start();
    }

    /// <summary>
    /// 卸载脚本的参数行。
    /// </summary>
    /// <remarks>
    /// <b>不传 -Silent</b>（SDS v1.1 修订 2）：静默模式下脚本把 <c>###</c> 行只写进日志文件，
    /// 界面就收不到任何进度，进度条永远停在 0。此时进程已提权、会话可交互，脚本的 1223 分支不会触发。
    /// <b>-KeepData 的语义</b>：勾"删除用户数据" = 不传（脚本默认删）；不勾 = 传（保留）。
    /// </remarks>
    private static string UninstallArguments(string root, bool deleteData, bool dryRun, out string tempPs1)
    {
        // Run the embedded community script from a protected location outside the tree it removes.
        tempPs1 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AOOSTAR-uninstall-" + Guid.NewGuid().ToString("N") + ".ps1");
        if (!dryRun)
        {
            var manifest = Path.Combine(root, "config", "manifest.json");
            using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest));
            if (doc.RootElement.GetProperty("channel").GetString() != "community")
                throw new InvalidOperationException("Use the uninstaller for the installed channel.");
            using var resource = typeof(Program).Assembly.GetManifestResourceStream("CommunityUninstall.ps1")
                ?? throw new InvalidDataException("Missing community uninstall script.");
            using var script = new FileStream(tempPs1, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            resource.CopyTo(script);
        }
        string args = "-NoProfile -ExecutionPolicy RemoteSigned -File " + Quote(tempPs1) +
                      " -InstallRoot " + Quote(root);
        return deleteData ? args : args + " -KeepData";
    }

    /// <summary>非管理员时以管理员身份重启自己，<b>原样转发调用方的参数</b>。</summary>
    /// <param name="args">本进程收到的命令行。</param>
    /// <remarks>
    /// <b>为什么必须转发</b>（2026-11-13 审核 P1-9）：旧实现只拼 <c>--result-file</c>，把
    /// <c>--install-root</c> 等入参全部丢掉——非管理员会话里指定目录启动时，提权后的子进程
    /// 解析不到该参数，会静默装回默认目录。而 dry-run 不提权，反而能看到正确目录，
    /// 正好把这条掩盖过去。
    /// 用 <see cref="ProcessStartInfo.ArgumentList"/> 而不是拼字符串：路径含空格时拼串必然出错。
    /// 调用方若自带 <c>--result-file</c> 先剥掉，避免两个值同时存在时胜出方不确定。
    /// </remarks>
    private static int RelaunchElevated(string[] args)
    {
        string resultFile = Path.Combine(
            Path.GetTempPath(),
            "AOOSTARSetup-" + Guid.NewGuid().ToString("N") + ".result");
        var psi = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath
                ?? throw new InvalidOperationException(InstallerText.T("setup.error.self-path-missing")),
            UseShellExecute = true,
            Verb = "runas",
        };

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            // 开关与值一起跳过（2026-11-13 复核）：只跳过 `--result-file` 本身会把它的值
            // 留成一个裸参数传下去。`--result-file-x` 不算命中（要求精确或后接 '='）。
            if (string.Equals(arg, "--result-file", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (arg.StartsWith("--result-file=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // --wait-pid 同理（值一起跳过）：那一步已经由本进程做完了，转发下去会让提权子进程
            // 去等**本进程**退出，而本进程正在等它——父子互等，卸载永远到不了确认页。
            if (string.Equals(arg, "--wait-pid", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (arg.StartsWith("--wait-pid=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            psi.ArgumentList.Add(arg);
        }

        psi.ArgumentList.Add("--result-file");
        psi.ArgumentList.Add(resultFile);
        SafeLog("not admin -> relaunch elevated (UAC)");
        try
        {
            using Process? p = Process.Start(psi);
            if (p is null)
            {
                throw new InvalidOperationException(InstallerText.T("setup.error.elevate-restart-failed"));
            }
            p.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            SafeLog("UAC declined: " + ex.NativeErrorCode + " " + ex.Message);
            // 卸载也走这条提权路径：文案跟着模式变，否则用户会以为自己在装东西。
            bool uninstallMode = HasArg(args, "--uninstall");
            // 两个分支各写一次 T("字面量键")，不把键塞进三元：双向闭包测试按字面量扫键，
            // 键一旦是拼出来的，"表里有、代码里没有"就会从这个接缝溜过去（同 Main 的 fatal 分支）。
            MessageBoxSafe(
                uninstallMode
                    ? InstallerText.T("setup.error.admin-required.uninstall")
                    : InstallerText.T("setup.error.admin-required.install"),
                error: false,
                caption: uninstallMode
                    ? InstallerText.T("setup.window.caption.uninstall")
                    : InstallerText.T("setup.window.caption.install"));
            return ExitUacCancelled;
        }

        // 子进程退出前写 result-file；WaitForExit 后短兜底轮询
        for (int i = 0; i < 50 && !File.Exists(resultFile); i++)
        {
            Thread.Sleep(100);
        }
        if (File.Exists(resultFile))
        {
            string[] parts = File.ReadAllText(resultFile).TrimEnd().Split('\t');
            if (int.TryParse(parts[0], out int childCode))
            {
                SafeLog("elevated child exit=" + childCode +
                        " log=" + (parts.Length > 1 ? parts[1] : "?"));
                return childCode;
            }
        }
        SafeLog("result file missing after elevated exit");
        // 同一段提示两句话一个键（结论 + 该去看哪个文件），理由同 uninstall-root-missing。
        MessageBoxSafe(InstallerText.T("setup.error.elevated-result-missing"), error: true);
        return ExitInternalError;
    }

    // ------------------------------------------------------------------ 内嵌 zip

    private static Stream OpenPayloadStream()
    {
        Stream? s = typeof(Program).Assembly.GetManifestResourceStream("AOOSTARPayload.zip");
        if (s is null)
        {
            // 异常消息就是错误框正文（Main 的 catch 把它塞进 setup.window.fatal.install 的
            // {message}），所以这里必须取词：换成别的语言时"请用 xxx 产出正式安装包"不能留在中文。
            throw new InvalidOperationException(InstallerText.T("setup.error.payload-missing"));
        }
        return s;
    }

    private static void ExtractPayload(string dir)
    {
        using Stream stream = OpenPayloadStream();
        var checksum = typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == "PayloadSha256")?.Value;
        if (checksum is not { Length: 64 } || !stream.CanSeek ||
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) != checksum)
            throw new InvalidDataException("Community payload checksum mismatch.");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            // 防 zip-slip：条目路径逃出解压根即拒绝（内嵌包虽来自我们自己，仍按不可信输入处理）
            string target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
            if (!target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                // 这条经 fatal.{message} 弹给用户（与"解压不完整"同类），不是日志：必须进表 + 兜底。
                throw new InvalidOperationException(
                    InstallerText.T("setup.error.package-unsafe-entry", ("entry", entry.FullName)));
            }
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static string LocatePackageDir(string extractDir)
    {
        string[] hits = Directory.GetFiles(extractDir, "install.cmd", SearchOption.AllDirectories);
        if (hits.Length == 0)
        {
            throw new InvalidOperationException(InstallerText.T("setup.error.package-structure"));
        }
        return Path.GetDirectoryName(hits[0])!;
    }

    private static void VerifyRequiredFiles(string packageDir)
    {
        string[] required =
        {
            "install.cmd", "install.ps1", "uninstall.ps1", "manifest.json",
            "capability.json", "capability.json.p7s", "manifest.json.p7s", "LICENSE", "THIRD-PARTY-NOTICES.md",
            "PawnIO_setup.exe", "PawnIO_setup.sha256", "AOOSTARController.exe", "AOOSTARController.Uninstall.exe",
            "app\\ui\\AOOSTARController.Desktop.exe", "app\\ui\\AOOSTARController.UI.exe.sha256",
            "app\\ui\\AOOSTARController.UI.exe.sha256.p7s",
            "app\\agent\\AOOSTARController.AgentService.exe", "app\\agent\\AOOSTARController.PowerGate.exe",
            "app\\agent\\vcruntime140.dll", "app\\agent\\vcruntime140_1.dll",
            "app\\guardian\\AOOSTARController.Guardian.exe",
            "app\\guardian\\vcruntime140.dll", "app\\guardian\\vcruntime140_1.dll",
            "app\\displaywatchdog\\AOOSTARController.DisplayWatchdog.exe",
            "app\\ui\\AOOSTARController.UI.exe", "app\\ui\\coreclr.dll", "app\\ui\\hostfxr.dll",
            "app\\ui\\PresentationCore.dll", "app\\ui\\PresentationFramework.dll",
            "app\\ui\\wpfgfx_cor3.dll", "app\\ui\\D3DCompiler_47_cor3.dll",
            "app\\ui\\vcruntime140.dll", "app\\ui\\vcruntime140_1.dll",
        };
        List<string> missing = required.Where(f => !File.Exists(Path.Combine(packageDir, f))).ToList();
        if (missing.Count > 0)
        {
            // 文件清单是数据（路径不含汉字），句子是模板：{files} 落在句尾/句中由译文决定。
            throw new InvalidOperationException(
                InstallerText.T("setup.error.package-incomplete", ("files", string.Join("; ", missing))));
        }
        SafeLog("require ok " + required.Length + "/" + required.Length);
    }

    private static (string Version, string Numeric, string Head, bool Unknown) ReadPackageManifest(string packageDir)
    {
        // 包内 manifest.json 由 package_release.ps1 写入；packageVersion/numeric/head 与 zip 同源
        //（bootstrapper 嵌的就是这个 zip）。展示号用于标题，数字版本用于升级判定——
        // 两者必须分别取："V0.06" 不能参与 Version 比较。
        // versionUnknown 是打包方自报的"没有可比较的数字版本"：这一位比"解析失败"更早、
        // 也更明确（解析失败还可能是用户手改了注册表），两者都归到同一档未知态。
        try
        {
            using JsonDocument doc = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(packageDir, "manifest.json")));
            JsonElement root = doc.RootElement;
            string ver = root.TryGetProperty("packageVersion", out JsonElement v) ? v.GetString() ?? "?" : "?";
            string num = root.TryGetProperty("packageVersionNumeric", out JsonElement n) ? n.GetString() ?? "" : "";
            string head = root.TryGetProperty("head", out JsonElement h) ? h.GetString() ?? "?" : "?";
            bool unknown = root.TryGetProperty("versionUnknown", out JsonElement u)
                && u.ValueKind == JsonValueKind.True;
            return (ver, num, head, unknown);
        }
        catch (Exception ex)
        {
            SafeLog("manifest.json 读取失败： " + ex.Message);  // i18n:ignore 日志/排障
            throw new InvalidOperationException(
                InstallerText.T("setup.error.package-incomplete", ("files", "manifest.json (invalid JSON)")), ex);
        }
    }

    /// <summary>读本机已装事实（卸载键 + 安装根可用性）。读不到一律返回 <see cref="InstalledState.None"/>。</summary>
    /// <remarks>
    /// 判据必须包含"安装根里确实有 manifest.json"：只有注册表值就当作已安装，
    /// 会在用户手删目录后把"全新安装"误判成"升级"，进而跳过首次安装才需要的清理。
    /// </remarks>
    private static InstalledState ReadInstalledState()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController";
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? sub = baseKey.OpenSubKey(key);
            if (sub is null)
            {
                return InstalledState.None;
            }

            string name = sub.GetValue("DisplayName") as string ?? string.Empty;
            string version = sub.GetValue("DisplayVersion") as string ?? string.Empty;
            string root = (sub.GetValue("InstallLocation") as string ?? string.Empty).Trim();

            // VersionUnknown 是安装时写下的"DWORD 事实"（0 = 已知，1 = 安装时就没有可比较的版本）。
            // 它在旧版本卸载键里不存在 → 按 0 处理，与"写了 0"语义相同。
            bool versionUnknown = sub.GetValue("VersionUnknown") is int flag && flag != 0;

            bool usable = false;
            if (root.Length > 0)
            {
                try
                {
                    root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                    // 2026-12-03：新布局 config\manifest.json 优先，旧根 manifest 回退。
                    usable = Directory.Exists(root)
                        && (File.Exists(Path.Combine(root, "config", "manifest.json"))
                            || File.Exists(Path.Combine(root, "manifest.json")));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    SafeLog("installed root unusable: " + root + " :: " + ex.GetType().Name);
                    root = string.Empty;
                }
            }

            var state = new InstalledState(name, version, root, usable, versionUnknown);
            SafeLog("installed state=" + (usable ? "present" : "residual")
                    + " version=" + version + " versionUnknown=" + versionUnknown + " root=" + root);
            return state;
        }
        catch (Exception ex)
        {
            // 读不到注册表不是致命错误（首次安装本来就没有），但必须留痕：
            // 否则"为什么没识别出升级"在日志里无从解释。
            SafeLog("installed state read failed: " + ex.GetType().Name + " " + ex.Message);
            return InstalledState.None;
        }
    }

    // ------------------------------------------------------------------ dry-run（verify 脚本入口）

    private static int DryRun(string extractDir, string installCmd, string version, string head,
        string? requestedRoot, string defaultRoot, string rootSource, UpgradeDecision decision,
        string machineModel, string cpuModel)
    {
        Say("== AOOSTAR.Setup dry-run ==");
        Say("log=" + _logPath);
        Say("extract=" + extractDir);
        Say("package version=" + version + " head=" + head);
        Say("install.cmd=" + installCmd);
        Say("install-root-default=" + defaultRoot + " source=" + rootSource);
        // 升级判定进 dry-run 输出：验收脚本据此断言"同样的机器状态下判定稳定"。
        Say("upgrade-plan=" + decision.Kind + " installed=" + decision.InstalledLabel
            + " package=" + decision.PackageLabel
            + " root=" + (decision.Installed.Root.Length == 0 ? "-" : decision.Installed.Root));

        // 位置校验走的是与真实安装完全相同的那一个函数：dry-run 若能在这里放过 C:\Windows，
        // 真机也一定会放过——所以非法路径必须在这里就非零退出，verify 脚本以它为判据。
        string candidate = requestedRoot ?? defaultRoot;
        bool probeWritable = IsAdmin();
        Say("validate-probe=" + (probeWritable ? "elevated" : "skipped（dry-run 未提权，写权限探测在真实安装时执行）"));  // i18n:ignore 日志/排障
        string? invalid = ValidateInstallRoot(candidate, probeWritable, out string installRoot);
        Say("install-root=" + (invalid is null ? installRoot : candidate));
        if (invalid is not null)
        {
            Say("validate=FAIL " + invalid);
            SafeLog("dryrun validate FAIL: " + invalid);
            return ExitInternalError;
        }
        Say("validate=ok");

        // 调用链演练：与真实安装走同一条 RunStreaming 管道，只是把 install.cmd 换成 echo（不真装）。
        // 参数形态必须与真实安装一致（含 -InstallRoot 与机型/CPU 追加段），否则"参数传不过去"
        // 这类问题 dry-run 看不出来。install-args 落日志供 T10 断言（避免读 ps1 日志的间接证据）。
        string profileArgs = MachineProfileArgs(machineModel, cpuModel);
        SafeLog("install-args=" + Quote(installCmd) + " -CommunityConsent -InstallRoot " + Quote(installRoot) + profileArgs);
        var (code, output) = RunStreaming(
            "cmd.exe", "/c echo [DRY-RUN] " + Quote(installCmd) + " -CommunityConsent -InstallRoot " + Quote(installRoot) + profileArgs,
            Path.GetDirectoryName(installCmd)!, installRoot);
        SafeLog("dryrun-call exit=" + code + " output=" + output.Trim());
        Say("dryrun-call exit=" + code + " output=" + output.Trim());
        if (code != 0 || !output.Contains(installRoot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "dry-run 调用链演练失败：exit=" + code + "，或输出里没有安装位置 " + installRoot);  // i18n:ignore 日志/排障
        }

        // 退出码透传演练：子进程 exit 42 必须原样回来（对应完成标准"退出码透传"）
        var (code42, _) = RunStreaming("cmd.exe", "/c exit /b 42", Path.GetDirectoryName(installCmd)!, installRoot);
        SafeLog("passthrough expected=42 actual=" + code42);
        Say("passthrough expected=42 actual=" + code42);
        if (code42 != 42)
        {
            throw new InvalidOperationException("退出码透传校验失败：expected=42 actual=" + code42);  // i18n:ignore 日志/排障
        }

        Say("result=PASS");
        return ExitOk;
    }

    // ------------------------------------------------------------------ 真实安装（带 UI）
    //
    // 两个页面共用**一个窗口、一条消息循环**：安装位置页拿到的选择要在同一个 UI 线程里交给
    // 安装线程；若先关掉对话框再重开一个窗口跑安装，控件句柄与安装线程会跨两段生命周期，
    // 一旦某段提前销毁，PostMessage 就会打到已失效的窗口上（静默丢消息 = 界面永远停在"正在安装"）。
    private static int InstallWithUi(string installCmd, string version, string defaultRoot,
        UpgradeDecision decision, string? cliRoot, bool forceVersionUnknown)
    {
        // 自引用闭包：SetupUi 在"安装"点击时回调本委托，而委托又要用 ui（PostDone）。
        // 构造顺序保证委托只在窗口显示后才可能被调用，因此此处 null! 是安全的。
        SetupUi ui = null!;
        ui = new SetupUi(
            // 窗口标题走文案表（chrome 键，FallbackChrome 兜底）；版本号不是文案，仍在这里拼。
            InstallerText.T("setup.window.title") + (version == "?" ? "" : " " + version),
            _logPath, defaultRoot, decision, cliRoot,
            root => StartInstall(ui, installCmd, root, forceVersionUnknown),
            version == "?" ? null : version);
        ui.ShowPathPage();
        ui.MessageLoop();

        if (!ui.InstallStarted)
        {
            // 用户在位置页取消/关窗：既不是成功也不是失败，用 1602 让外层区分。
            SafeLog("cancelled at path page");
            return ui.Cancelled ? ExitUserCancelled : ExitInternalError;
        }
        if (ui.ExitCode != ExitOk)
        {
            return ui.ExitCode; // 退出码透传：install.cmd（→ install.ps1）的失败码原样上交
        }
        if (ui.CreateShortcutChecked && !TryCreateDesktopShortcut(ui.InstallRoot))
        {
            MessageBoxSafe(
                InstallerText.T("setup.error.shortcut-failed", ("log", _logPath)), error: true);
        }
        if (ui.LaunchRequested)
        {
            LaunchUi(ui.InstallRoot);
        }
        return ExitOk;
    }

    private static void StartInstall(SetupUi ui, string installCmd, string installRoot, bool forceVersionUnknown)
    {
        SafeLog("install start root=" + installRoot);
        var worker = new Thread(() =>
        {
            int exitCode = ExitInternalError;
            string output = "";
            try
            {
                lock (InstallOutput)
                {
                    _ = InstallOutput.Clear();
                }

                lock (InstallTrace)
                {
                    _ = InstallTrace.Clear();
                }

                // 机型/CPU 只从安装页下拉的当前选中值取（UI 是唯一录入口）；dry-run 无 UI，
                // 由 DryRun 自己记 install-args，两边日志格式一致（T10 断言它）。
                string machineModel = SetupUi.SelectedMachineModel();
                string cpuModel = SetupUi.SelectedCpuModel();
                SafeLog("machine-profile=" + machineModel + "/" + cpuModel + " (source=installer-ui)");
                bool autoStart = SetupUi.AutoStartRequested();
                SafeLog("autostart=" + (autoStart ? "requested" : "not-requested") + " (source=installer-ui)");
                string installArgs = InstallCommandLine(
                    installCmd, installRoot, forceVersionUnknown, machineModel, cpuModel, autoStart);
                // 派生的完整命令行原样进日志：验收脚本据此断言参数有没有被正确拼装。
                SafeLog("install-args=" + installArgs);
                (exitCode, output) = RunStreaming(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c " + installArgs,
                    Path.GetDirectoryName(installCmd)!, installRoot);
                SafeLog("install.cmd exit=" + exitCode);
                if (exitCode != ExitOk)
                {
                    SafeLog("install output tail: " + Tail(output, 4000));
                }
            }
            catch (Exception ex)
            {
                SafeLog("install thread FATAL " + ex.Message);
                // 同卸载侧：这句会作为失败页详情区第一行显示（用户可见），不是日志串。
                output = InstallerText.T("setup.error.script-launch-failed.install", ("message", ex.Message));
                exitCode = ExitInternalError;
            }
            ui.PostDone(exitCode, output);
        });
        worker.Start();
    }

    private static string InstallCommandLine(string installCmd, string installRoot, bool forceVersionUnknown,
        string machineModel, string cpuModel, bool autoStart)
    {
        // cmd 的引号规则：/c 之后整串以引号开头、以引号结尾时，cmd 会剥掉最外层那一对，
        // 于是 install.cmd 看到的是 "C:\pkg\install.cmd" -InstallRoot "C:\Program Files\X"。
        // 这正是 install.cmd 里 %* 原样转发给 install.ps1 的形态（见 package_release.ps1 的 install.cmd）。
        // 强制开关必须一起转发：Setup 已放行，install.ps1 若看不到它就会在同一判定上再拦一次。
        string force = forceVersionUnknown ? " -ForceVersionUnknown" : string.Empty;
        // 机型/CPU 不加引号：追加的是白名单 token（无空格），加引号反而会让 T10 的
        // "-MachineModel aoostaramd" 子串断言对不上。
        string profile = MachineProfileArgs(machineModel, cpuModel);
        // 开机自启动：只在用户勾了才传（install.ps1 缺省就是关，不传等价于"不要"）。
        string autoStartArg = autoStart ? " -AutoStart" : string.Empty;
        return "\"\"" + installCmd + "\" -CommunityConsent -InstallRoot \"" + installRoot + "\"" + force + profile + autoStartArg + "\"";
    }

    /// <summary>
    /// 机型/CPU 的命令行追加段（缺省 = 空串）。
    /// </summary>
    /// <remarks>
    /// <b>只在非缺省时追加</b>（M14 v1.0 §5.3）：缺省值（<c>auto</c> / 空串）追加进去只会让日志多两段噪音，
    /// install.ps1 的参数缺省本来就是这个值。真实安装与 dry-run 共用本函数，
    /// 保证 T10 断言的 install-args 两侧同源。
    /// </remarks>
    private static string MachineProfileArgs(string machineModel, string cpuModel)
    {
        string args = "";
        if (!string.Equals(machineModel, "auto", StringComparison.Ordinal))
        {
            args += " -MachineModel " + machineModel;
        }
        if (cpuModel.Length > 0)
        {
            args += " -CpuModel " + cpuModel;
        }
        return args;
    }


    /// <summary>
    /// 跑安装脚本并按行读取输出：每个 <c>### key :: detail</c> 立刻投一条进度消息到 UI。
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>为什么必须流式</b>：install.ps1 的每一步都用 <c>T 'key' ...</c> 打点（27 个键），
    /// 这是唯一能回答"还要多久"的事实来源。用 <c>ReadToEnd</c> 只能等进程退出才拿到全部输出，
    /// 界面就只剩一个不定态跑马灯（用户 2026-11-05 反馈"没有进度条"）。
    /// </para>
    /// <para>
    /// <b>为什么要有超时（N19）</b>：旧实现直接 <c>WaitForExit()</c> 无限等。安装脚本卡在
    /// 某个 SCM 调用或驱动器上时，界面会永远停在"正在安装"，而 <c>WM_CLOSE</c> 又被吞掉——
    /// 用户唯一的出路是任务管理器强杀，那正好留下半套安装（回滚没机会跑）。
    /// 超时判定放在这里而不是 <see cref="ProcessRunner"/> 里：进程执行与"等多久算超时"
    /// 是两件事，后者是宿主的口径（SDS §2.4）。
    /// </para>
    /// </remarks>
    private static (int Code, string Output) RunStreaming(
        string fileName, string arguments, string workingDir, string installRoot)
    {
        // 每次调用一个 runner：Kill 只该作用于本次子进程（同一个实例跑两次是调用方 bug）。
        IProcessRunner runner = new ProcessRunner();
        // 每次调用一份状态：dry-run 会在同一进程里连跑两次，用静态标志会被上一轮的结局污染。
        RunScope scope = new();
        Task<ProcessRunResult> task = Task.Run(
            () => runner.Run(fileName, arguments, workingDir, line => OnRunLine(scope, line)));

        if (!WaitQuietly(task, RunTimeout))
        {
            // 超时：先作废本轮，再杀进程树（cmd → powershell → install.ps1 是三层），最后等它把
            // 输出收完，否则函数已经返回、后台还在往 InstallOutput 里写。装到一半不是"没装"：
            // install.ps1 的失败路径自己会回滚，被外力杀掉不会——快照因此留在 rollback\ 下。
            // 作废必须在 Kill 之前：被杀的三层进程还会吐出管道里剩下的行，那些阶段打点属于
            // 已经放弃的这一轮，进了界面只会让失败页上的进度条继续乱跳。
            scope.Abandon();
            SafeLog("run timeout after " + RunTimeout.TotalMinutes + "min: " + fileName + " " + arguments);
            runner.Kill();
            _ = WaitQuietly(task, TimeSpan.FromSeconds(10));

            string partial;
            lock (InstallOutput)
            {
                partial = InstallOutput.ToString();
            }

            return (ExitInternalError, partial + Environment.NewLine + RunTimeoutMessage(installRoot));
        }

        // 正常结束（或任务已失败）：GetAwaiter().GetResult() 抛的是原始异常，
        // 不会像 Task.Wait 那样包一层 AggregateException——启动失败的可读性保持与旧实现一致。
        ProcessRunResult result = task.GetAwaiter().GetResult();
        return (result.Code, result.Output);
    }

    /// <summary>等任务结束，只回答"等到了没有"；任务自身失败由调用方取异常。</summary>
    private static bool WaitQuietly(Task task, TimeSpan timeout)
    {
        try
        {
            return task.Wait(timeout);
        }
        catch (AggregateException)
        {
            return true; // 已结束（失败）：让调用方用 GetAwaiter() 拿到未包装的原始异常
        }
    }

    /// <summary>子进程的一行输出：进累积缓冲（超时时要能交出已产生的输出）并解析进度打点。</summary>
    private static void OnRunLine(RunScope scope, string line)
    {
        // 本轮已被超时放弃：进程树被杀之后管道里还有余行（安装脚本的 T 打点、cmd 的回显），
        // 再收进来就是给一张失败页继续喂进度。
        if (scope.Abandoned)
        {
            return;
        }

        lock (InstallOutput)
        {
            _ = InstallOutput.AppendLine(line);
        }

        // 只有阶段行推进进度；回滚/失败/FAILKEY/TOTAL 行都不该让进度条动一下
        // （旧实现会把 `### INSTALL FAILED :: why` 当成 key="INSTALL FAILED" 投进队列，
        // 表里命中不了而静默丢弃——结果一样，但语义是错的，加分类器后就明确分开）。
        if (StageProgress.Classify(line) == StageLineKind.Stage
            && StageProgress.TryParseStage(line, out int seq, out string key, out string detail))
        {
            StageQueue.Enqueue((seq, key, detail));
            SetupUi.PostStageMessage();
        }
    }

    /// <summary>一次 <see cref="RunStreaming"/> 的可变状态：本轮是否已因超时被放弃。</summary>
    /// <remarks>
    /// 实例而非静态字段：dry-run 在同一进程里连跑两次调用，静态标志会让第二次共用第一次的结局。
    /// <c>volatile</c> 是因为写的一方在调用线程、读的一方在管道读取线程。
    /// </remarks>
    private sealed class RunScope
    {
        private volatile bool _abandoned;

        public bool Abandoned => _abandoned;

        public void Abandon() => _abandoned = true;
    }

    private static bool TryCreateDesktopShortcut(string installRoot)
    {
        installRoot = RegistryUninstallRoot() ?? installRoot;
        try
        {
            string uiExe = Path.Combine(installRoot, "ui", "AOOSTARController.UI.exe");
            if (!File.Exists(uiExe))
            {
                SafeLog("desktop-shortcut skipped: 未找到 " + uiExe);  // i18n:ignore 日志/排障
                return false;
            }
            string lnkPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AOOSTAR.lnk");
            // WScript.Shell 经 IDispatch 动态调用（与 install.ps1 同款做法），避免手写 IShellLink 互操作
            Type? shellType = Type.GetTypeFromProgID("WScript.Shell")
                ?? throw new InvalidOperationException("WScript.Shell COM 不可用");  // i18n:ignore 日志/排障
            object? shell = null;
            object? lnk = null;
            dynamic dShell;
            dynamic dLnk;
            try
            {
                shell = Activator.CreateInstance(shellType);
                dShell = shell!;
                lnk = dShell.CreateShortcut(lnkPath);
                dLnk = lnk!;
                if (File.Exists(lnkPath) &&
                    ((File.GetAttributes(lnkPath) & FileAttributes.ReparsePoint) != 0 ||
                     !string.Equals((string)dLnk.TargetPath, uiExe, StringComparison.OrdinalIgnoreCase) ||
                     !string.IsNullOrEmpty((string)dLnk.Arguments)))
                    return false;
                dLnk.TargetPath = uiExe;
                dLnk.WorkingDirectory = Path.GetDirectoryName(uiExe)!;
                dLnk.Description = "AOOSTARController";
                dLnk.IconLocation = uiExe + ",0";
                dLnk.Save();
            }
            finally
            {
                if (lnk is not null) { Marshal.FinalReleaseComObject(lnk); }
                if (shell is not null) { Marshal.FinalReleaseComObject(shell); }
            }
            SafeLog("desktop-shortcut ok: " + lnkPath + " -> " + uiExe);
            return File.Exists(lnkPath);
        }
        catch (Exception ex)
        {
            SafeLog("desktop-shortcut failed: " + ex.Message);
            return false;
        }
    }

    private static void LaunchUi(string installRoot)
    {
        installRoot = RegistryUninstallRoot() ?? installRoot;
        string uiExe = Path.Combine(installRoot, "ui", "AOOSTARController.UI.exe");
        try
        {
            // 经 explorer 代启：bootstrapper 已提权，直接 Start 会以管理员跑 UI；
            // 走 shell 代理让 UI 回到用户令牌（与服务交互的常规权限面）。
            if (File.Exists(uiExe))
            {
                _ = Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = Quote(uiExe), UseShellExecute = true });
            }
            else
            {
                _ = Process.Start(new ProcessStartInfo
                {
                    FileName = uiExe,
                    WorkingDirectory = Path.GetDirectoryName(uiExe)!,
                    UseShellExecute = true,
                });
            }
            SafeLog("launch ui ok: " + uiExe);
        }
        catch (Exception ex)
        {
            SafeLog("launch ui failed: " + ex.Message);
            // 换行留在模板里（JSON 的 \r\n 与 Environment.NewLine 在 Windows 上是同一个字符）：
            // "可从开始菜单…"那句的落点由译文决定，调用方拼换行等于把版面钉死在中文语序上。
            MessageBoxSafe(
                InstallerText.T("setup.error.launch-failed", ("message", ex.Message)), error: true);
        }
    }

    // ------------------------------------------------------------------ 安装位置：默认值 / 校验 / 浏览

    // D3 覆盖安装：先取注册表的 InstallLocation，缺失再解析 UninstallString 里的 -File 路径。
    // 为什么必须沿用旧路径（而不是写死 Program Files）：用户上次装到 D:\Apps\AOOSTARController 时，
    // 若这次默认 Program Files，服务名相同 → 新目录的服务覆盖旧目录的映像路径，
    // 但两套文件都还在磁盘上：桌面/开始菜单指向新的、卸载只删新的，旧的成了永远删不掉的孤儿。
    private static (string Root, string Source) ResolveDefaultInstallRoot()
    {
        const string key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController";
        string fallback = Path.TrimEndingDirectorySeparator(
            Path.Combine(
                Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\",
                "AOOSTARController"));
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? sub = baseKey.OpenSubKey(key);
            if (sub is null)
            {
                return (fallback, "default");
            }
            if (sub.GetValue("ClientLocation") is string chosen && Path.IsPathFullyQualified(chosen))
                return (Path.TrimEndingDirectorySeparator(chosen), "registry:ClientLocation");
            if (sub.GetValue("InstallLocation") is string loc && loc.Trim().Length > 0)
            {
                string p = Path.TrimEndingDirectorySeparator(loc.Trim());
                if (Path.IsPathFullyQualified(p))
                {
                    return (p, "registry:InstallLocation");
                }
            }
            foreach (string name in new[] { "UninstallString", "QuietUninstallString" })
            {
                if (sub.GetValue(name) is not string cmd)
                {
                    continue;
                }
                string? root = RootFromUninstallCommand(cmd);
                if (root is not null)
                {
                    return (root, "registry:" + name);
                }
            }
            return (fallback, "default");
        }
        catch (Exception ex)
        {
            // 读不到注册表不是致命错误（首次安装本来就没有），但必须留痕：
            // 否则"为什么没沿用旧路径"在日志里无从解释。
            SafeLog("registry default root read failed: " + ex.GetType().Name + " " + ex.Message);
            return (fallback, "default");
        }
    }

    // UninstallString 形如：powershell.exe ... -File "D:\Apps\AOOSTARController\uninstall.ps1" -InstallRoot "..."
    private static string? RootFromUninstallCommand(string command)
    {
        int idx = command.IndexOf("-File", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }
        string rest = command[(idx + "-File".Length)..].TrimStart();
        string file;
        if (rest.StartsWith('"'))
        {
            int end = rest.IndexOf('"', 1);
            if (end <= 1) { return null; }
            file = rest[1..end];
        }
        else
        {
            int end = rest.IndexOf(' ');
            file = end < 0 ? rest : rest[..end];
        }
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(file));
            if (dir is null) { return null; }
            dir = Path.TrimEndingDirectorySeparator(dir);
            // 只认"目录里确实有 uninstall.ps1"的路径：注册表值可能是旧版格式或被手改过，
            // 拿一个不存在的目录当默认值，用户会以为是安装器自己乱填。
            return Directory.Exists(dir) && HasUninstallPs1(dir) ? dir : null;
        }
        catch
        {
            return null;
        }
    }

    // 返回 null 表示通过；否则返回**给用户看的原因**（就地红字显示，不前进）。
    // 校验顺序刻意从便宜到贵：格式/路径策略 → 同名文件 → 写权限探测（会真的建目录/写文件）。
    //
    // probeWritable：写权限探测必须以"实际会执行安装的那个身份"来做。真实安装前已 UAC 提权，
    // 故传 true；dry-run 故意不提权，此时探测 Program Files 必然失败（那是权限的假象，不是路径的
    // 问题），所以按 IsAdmin() 的结果决定是否探测，并由调用方把这一点写进日志。
    private static string? ValidateInstallRoot(string raw, bool probeWritable, out string normalized)
    {
        normalized = "";
        string text = raw.Trim();
        if (text.Length == 0)
        {
            return InstallerText.T("setup.guide.path.required");
        }
        // 非法字符：Path.GetInvalidPathChars 不含 * ? "（它们在 NTFS 里非法、但字符串层面合法），
        // 而安装器会把路径写进注册表命令行与服务 ImagePath，引号/通配符必须现在拦住。
        foreach (char c in text)
        {
            if (c < 32 || "\"<>|*?".IndexOf(c) >= 0)
            {
                // 整句模板 + 嵌套取词："{char}" 的取值"控制字符"也是一条文案，不是拼在前缀后的半句。
                return InstallerText.T("setup.guide.path.illegal-char",
                    ("char", c < 32
                        ? InstallerText.T("setup.guide.path.illegal-char.control")
                        : c.ToString()));
            }
        }
        if (!Path.IsPathFullyQualified(text))
        {
            return InstallerText.T("setup.guide.path.absolute");
        }
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
        }
        catch (Exception ex)
        {
            return InstallerText.T("setup.guide.path.unresolvable", ("message", ex.Message));
        }
        string windowsRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programFilesRoot = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86Root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string programDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string userProfileRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? volume = Path.GetPathRoot(full) ?? Path.GetPathRoot(windowsRoot);
        if (string.IsNullOrEmpty(volume) || string.IsNullOrEmpty(windowsRoot))
        {
            return InstallerText.T("setup.guide.path.unresolvable", ("message", "system path unavailable"));
        }

        bool networkVolume;
        try
        {
            // UNC 之外，映射网络盘也呈本地盘符形式；LocalSystem 服务不能依赖登录时才映射的卷。
            networkVolume = new DriveInfo(volume).DriveType == DriveType.Network;
        }
        catch (Exception ex)
        {
            return InstallerText.T("setup.guide.path.unresolvable", ("message", ex.Message));
        }

        static string NormalizeFact(string value) =>
            string.IsNullOrWhiteSpace(value) ? "" : Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));

        string normalizedWindows = NormalizeFact(windowsRoot);
        string normalizedUsers = NormalizeFact(Path.Combine(Path.GetPathRoot(normalizedWindows)!, "Users"));
        string[] profileRoots =
        [
            NormalizeFact(userProfileRoot),
            NormalizeFact(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
            NormalizeFact(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            normalizedUsers,
        ];
        var pathFacts = new InstallPathFacts(
            NormalizeFact(volume), normalizedWindows, NormalizeFact(programFilesRoot),
            NormalizeFact(programFilesX86Root), NormalizeFact(programDataRoot),
            profileRoots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            InstallSecurityPolicy.IsParentChainProtected(full), networkVolume);
        InstallPathIssue pathIssue = InstallSecurityPolicy.EvaluateLocation(full, pathFacts);
        // A user-owned parent can host a directory junction. LocalSystem binaries are
        // installed at a separately protected location on the selected drive.
        bool linked = pathIssue is InstallPathIssue.ProfileDirectory or InstallPathIssue.UntrustedParent;
        if (pathIssue != InstallPathIssue.None && !linked)
        {
            return pathIssue switch
            {
                InstallPathIssue.InvalidPath => InstallerText.T("setup.guide.path.absolute"),
                InstallPathIssue.NetworkPath => InstallerText.T("setup.guide.path.network-unsupported"),
                InstallPathIssue.VolumeRoot => InstallerText.T("setup.guide.path.drive-root"),
                InstallPathIssue.WindowsDirectory => InstallerText.T("setup.guide.path.windows-dir"),
                InstallPathIssue.SystemDirectory => InstallerText.T("setup.guide.path.system-dir", ("path", full)),
                InstallPathIssue.ProfileDirectory or InstallPathIssue.UntrustedParent =>
                    InstallerText.T("setup.guide.path.untrusted-root", ("path", full)),
                _ => InstallerText.T("setup.guide.path.unresolvable", ("message", "unknown path policy result")),
            };
        }
        if (File.Exists(full))
        {
            return InstallerText.T("setup.guide.path.file-exists");
        }
        if (linked || !probeWritable)
        {
            // 未提权（dry-run）时不做写入探测：把"进程不是管理员"误报成"目录不可写"，
            // 会让用户去改目录权限，而真正的原因在 UAC 上。
            normalized = full;
            return null;
        }

        bool created = false;
        try
        {
            if (!Directory.Exists(full))
            {
                Directory.CreateDirectory(full);
                created = true;
            }
            string probe = Path.Combine(full, ".aoostar-write-probe-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            // 失败不静默：把异常类型与消息一起给出来，否则"没权限"和"磁盘满了"在界面上长得一样。
            if (created) { TryRemoveEmptyDir(full); }
            return InstallerText.T("setup.guide.path.not-writable",
                ("type", ex.GetType().Name), ("message", ex.Message));
        }
        if (created)
        {
            // 选择页只做探测：空目录留着会让"取消安装"也留下痕迹，交给安装器在真正开始时创建。
            TryRemoveEmptyDir(full);
        }
        normalized = full;
        return null;
    }

    private static void TryRemoveEmptyDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch (Exception ex)
        {
            SafeLog("probe dir cleanup failed: " + dir + " :: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ 日志 / 工具

    private static void SafeLog(string message)
    {
        try
        {
            lock (LogLock)
            {
                File.AppendAllText(_logPath,
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine,
                    new UTF8Encoding(false));
            }
        }
        catch { /* 日志本身不能反过来打断安装流程 */ }
    }

    private static void Say(string message)
    {
        // WinExe 无控制台；verify 脚本以重定向句柄启动时输出可见，双击直启时静默。
        // 空 catch 是有意的：stdout 句柄可能已关闭（双击启动时没有控制台），
        // 让它抛出就会在"写日志"这一步打断安装——日志失败绝不能反过来弄坏主体流程。
        try { Console.WriteLine(message); } catch { }
        SafeLog(message);
    }

    private static void TryCleanup(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            SafeLog("cleanup=ok (" + dir + ")");
        }
        catch (Exception ex)
        {
            SafeLog("cleanup=failed " + ex.Message);
        }
    }

    private static void ShowFatal(bool dryRun, string message)
    {
        if (dryRun) { Say("FATAL " + message); return; }

        // 必须先把结论落到日志再弹框：弹框是"告知现场的人"，日志是"事后能查的唯一凭据"。
        // 只弹框的话，用户点掉确定就什么都不剩了——而安装失败恰恰是最需要事后复盘的时刻。
        SafeLog("FATAL " + message);
        MessageBoxSafe(message, error: true);
    }

    /// <summary>信息框的 owner 窗口（没有窗口时保持 <see cref="IntPtr.Zero"/>）。</summary>
    /// <remarks>
    /// <b>为什么不把 <c>_hwnd</c> 直接传给 MessageBoxSafe</b>：这个方法是静态的，
    /// 而 <c>_hwnd</c> 属于 <c>SetupUi</c>；改成实例方法会牵动所有调用点（含提权前的早期路径）。
    /// 持有一个"当前 UI 窗口"的静态引用，窗口建好时写入、销毁时清零，调用点一处都不用改。
    /// <b>不传 owner 的代价</b>：无主 MessageBox 由系统摆在屏幕左上角（用户反馈"信息框偏左上"）。
    /// </remarks>
    private static IntPtr _messageOwner;

    /// <summary>登记/清除信息框的 owner 窗口（清零 = 之后的信息框仍按无主处理）。</summary>
    private static void SetMessageOwner(IntPtr hwnd) => _messageOwner = hwnd;

    /// <summary>信息框的 caption；<c>null</c> = 安装器自己的名字（取词，不再写死字面量）。</summary>
    private static void MessageBoxSafe(string message, bool error, string? caption = null)
    {
        try
        {
            _ = Native.MessageBoxW(_messageOwner, message,
                caption ?? InstallerText.T("setup.window.caption.install"), error ? 0x10 : 0x40);
        }
        catch
        {
            // 空 catch 是有意的：弹框失败（无桌面会话 / 会话被锁 / 消息框 DLL 不可用）时
            // 已经没有更低一层的提示手段了；此时再抛只会把"安装失败"变成"安装程序崩溃"。
            // 结论已经由 ShowFatal 写进 SafeLog，不会丢。
        }
    }

    private static string Quote(string s) => "\"" + s + "\"";

    private static string Tail(string s, int max)
    {
        if (s.Length <= max) { return s; }
        string cut = s[^max..];
        int nl = cut.IndexOf('\n');
        return nl >= 0 ? cut[(nl + 1)..] : cut;
    }

    private static bool HasArg(string[] args, string name)
        => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 开关是否存在，<b>按归一化名比较</b>：<c>--force-version-unknown</c> 与本产品惯例的
    /// <c>-ForceVersionUnknown</c> 必须等价（Setup 会原样转发命令行，运维两边都可能在用）。
    /// </summary>
    private static bool HasSwitch(string[] args, string name)
    {
        string want = NormalizeArgName(name);
        return args.Any(a => NormalizeArgName(a) == want);
    }

    private static string? GetArgValue(string[] args, string name)
    {
        // 参数名的三种写法都收：`--install-root`（文档/dry-run 用的）、
        // `-InstallRoot`（命令行习惯、install.ps1 同名参数）、`/InstallRoot`（cmd 习惯）。
        // 不宽容的后果是静默失效——370 矩阵首轮就是这样"传了根却装回旧目录"，
        // 日志里看不出任何异常。
        string want = NormalizeArgName(name);
        for (int i = 0; i < args.Length; i++)
        {
            int equals = args[i].IndexOf('=');
            if (equals > 0 && NormalizeArgName(args[i][..equals]) == want)
            {
                return args[i][(equals + 1)..];
            }

            if (NormalizeArgName(args[i]) == want)
            {
                return i + 1 < args.Length ? args[i + 1] : null;
            }
        }
        return null;
    }

    /// <summary>参数名归一：去掉前导 - / 与中间的连字符，转小写（<c>-InstallRoot</c> == <c>--install-root</c>）。</summary>
    private static string NormalizeArgName(string raw) =>
        raw.TrimStart('-', '/').Replace("-", string.Empty).ToLowerInvariant();

    /// <summary>
    /// 机型/CPU 预选参数的成对归一（M14.1 SDS §4）。
    /// </summary>
    /// <returns>归一后的 (机型 token, CPU token)；CPU 缺省为空串（= 未指定）。</returns>
    /// <remarks>
    /// <para>判定顺序：① 机型 ∈ 注册目录白名单（与 <see cref="MachineCatalog.AllMachineTokens"/> 同源，
    /// M14 旧值 <c>hx370</c> 仍接收——老脚本/文档在用）；② CPU 空串恒合法；③ CPU 成对校验：
    /// 机型非 auto 时 ∈ 该机型清单 ∪ other，auto 时 ∈ 全集。</para>
    /// <para><b>为什么非法值/非法对要双双回缺省</b>（SDS §4）：只回 CPU 会留下"机型 gem12 + 未指定"
    /// 的半残预选——用户从没给出一个成立过的成对意愿，安装记录却像他选过机型一样；整对作废让
    /// "这次预选没成立"成为唯一事实。</para>
    /// <para><b>为什么迁移直接走 <see cref="MachineModelMigration.Normalize"/></b>：hx370 → G-FLIP-AMD
    /// （未给 CPU 补 hx370）与成对校验在 Domain 侧合在同一入口是既有纪律——Setup 再写一份映射，
    /// 加机型时必然漏改一处。原 NormalizeMachineModelArg/NormalizeCpuModelArg 两个单值函数被本函数取代：
    /// "双双回缺省"要求机型与 CPU 一起裁决，拆成两个单值返回做不到。</para>
    /// </remarks>
    private static (string Machine, string Cpu) NormalizeMachineProfileArgs(string? rawMachine, string? rawCpu)
    {
        string machine = (rawMachine ?? string.Empty).Trim().ToLowerInvariant();
        string cpu = (rawCpu ?? string.Empty).Trim().ToLowerInvariant();

        if (machine.Length > 0 && machine != MachineCatalog.TokenAuto
            && machine != "hx370" && !MachineCatalog.TryGetMachine(machine, out _))
        {
            SafeLog("machine-profile-arg-ignored=" + machine);
            return (MachineCatalog.TokenAuto, string.Empty);
        }

        if (machine == "hx370")
        {
            // 旧值迁移留痕：排障时能分清"调用方传了旧值"与"本来就传 aoostaramd"。
            SafeLog("machine-profile-arg-migrated=hx370->aoostaramd");
        }

        // 迁移 + 成对校验（同一入口）：Normalize 对不属于该机型的 CPU 折成空串。
        // CPU 显式给了却被折空 → 非法对，机型也一并回缺省（见 remarks）。
        var (model, cpuToken) = MachineModelMigration.Normalize(MachineModelTokens.FromToken(machine), cpu);
        if (cpu.Length > 0 && cpuToken.Length == 0)
        {
            SafeLog("machine-profile-arg-ignored=" + machine + "/" + cpu);
            return (MachineCatalog.TokenAuto, string.Empty);
        }

        return (MachineModelTokens.ToToken(model), cpuToken);
    }

    // ------------------------------------------------------------------ Win32 UI（纯 P/Invoke，无 WPF/WinForms）
    //
    // 单窗口、单实例，全部状态静态化：窗口回调必须是静态可 marshal 的委托，
    // 一次运行只有一个窗口，静态即实例。安装线程经 PostMessage 回 UI 线程，无跨线程摸控件。
    //
    // 两个页面（安装位置 / 进度结果）不是两个窗口，而是同一窗口的控件显隐：
    // 换窗口意味着换 hwnd，安装线程手里的目标窗口会在切换的一瞬间失效。
    // 客户区高度取两页所需的最大值一次定死——换页只切显隐、窗口不动。
    //
    // 布局全部以**物理像素**计算（逻辑值 × scale），文本行高由 GetTextExtentPoint32W 实测，
    // 多行区高度由 DrawTextW(DT_CALCRECT) 实测折行结果。旧版把"两行 38px"这类估算写进
    // 控件高度，而 Microsoft YaHei UI 的实际行高约 1.47×字号——折行数一旦比估算多一行，
    // 最后一行就被裁掉，用户看到的是"字被压住/半行不见"（370 真机反馈）。
    //
    // 视觉与主程序 AOOSTAR.UI 同源：深色底 + 薄荷绿 Accent（#4CC2A4），按钮自绘，
    // 复选框与只读文本的滚动条走 comctl32 v6 的 DarkMode_Explorer 主题（见 app.manifest）。
    private sealed class SetupUi
    {
        // ---- 控件 id（沿用旧值：日志/验证脚本里已有认知，不为重设计改号） ----
        private const int IdStatus = 101, IdDetail = 102, IdProgress = 103, IdChkShortcut = 104, IdBtnStart = 105, IdBtnClose = 106;
        // 完成页 [哔啵啵一下]（M15 §4）：新 id + 新槽位，与既有按钮行互不挤占（见 Metrics.BibiX）。
        private const int IdBtnBibi = 107, IdHeaderClose = 220;
        private const int ApplicationIconGroup = 32512; // .NET apphost 的 RT_GROUP_ICON，非单张 RT_ICON
        private const int IdRootEdit = 201, IdBtnBrowse = 202, IdPathLabel = 203, IdHint = 204, IdError = 205,
            IdBtnInstall = 206, IdBtnCancel = 207, IdVersion = 208, IdLangLabel = 209, IdLangButton = 210;
        // 机型/CPU 行（M14）：标签 + 两个自绘下拉按钮，id 顺延本段（211 与卸载页 212-215 之间的空档刻意不填，
        // SetupDriver 按 id 找控件，号段规则保持"一段一页"）。
        private const int IdProfileLabel = 216, IdModelButton = 217, IdCpuButton = 218;
        // 开机自启动（2026-11-27）：安装前就问清楚，安装器自己决定要不要写启动项。
        private const int IdChkAutoStart = 219;
        // 卸载页专属：复选框必须是新 id（_chk 建时默认勾选、WmDestroy 又会把它读成"创建桌面快捷方式"，
        // 复用会让两个互不相干的意图互相污染）；两个按钮也各有唯一 id，SetupDriver 靠 id 找控件。
        private const int IdChkKeepData = 212, IdBtnOpenLog = 213, IdBtnDone = 214;
        // 卸载确认页的一行摘要（SS_ENDELLIPSIS：路径过长时由系统打省略号，不再折行溢出）。
        private const int IdSummary = 215;

        // ---- 样式位 ----
        private const int WsChild = 0x40000000, WsVisible = 0x10000000, WsTabstop = 0x00010000, WsGroup = 0x00020000;
        private const int EsAutoHScroll = 0x0080, EsMultiline = 0x0004, EsReadOnly = 0x0800, EsAutoVScroll = 0x0040;
        private const int WsVScroll = 0x00200000;
        // 顶层无框窗口保留系统菜单，标题区由客户端统一绘制。
        private const int WsFixedWindow = unchecked((int)0x80000000) | 0x00080000 | 0x02000000;
        private const uint WmNcHitTest = 0x0084;
        private const int HtCaption = 2;
        private const int BsOwnerDraw = 0x0B, BsAutoCheckbox = 0x3;
        private const int SsLeft = 0x0, SsRight = 0x2;
        // 单行 + 尾部省略号：确认页摘要里的安装路径可能很长，折行会把它变成两行"次要信息"。
        private const int SsEndEllipsis = 0x4000;
        private const uint WmAppDone = 0x8000; // WM_APP：安装线程 -> UI 线程（wParam = 退出码）
        private const uint WmAppStage = 0x8001; // WM_APP：安装线程 -> UI 线程（有一条阶段输出待处理）

        // ---- 消息号 ----
        private const uint WmDestroy = 0x0002, WmPaint = 0x000F, WmClose = 0x0010, WmNcPaint = 0x0085,
            WmEraseBkgnd = 0x0014, WmDrawItem = 0x002B, WmSetFont = 0x0030,
            WmCtlColorBtn = 0x0135, WmCtlColorEdit = 0x0133, WmCtlColorStatic = 0x0138, WmActivate = 0x0006,
            WmKeyDown = 0x0100, WmLButtonDown = 0x0201,
            WmCommand = 0x0111, WmMouseMove = 0x0200, WmNcDestroy = 0x0082;
        private const int WaInactive = 0, VkEscape = 0x1B, VkUp = 0x26, VkDown = 0x28, VkReturn = 0x0D;
        private const int WsExToolWindow = 0x00000080;
        private const string LangPopupClass = "AOOSTARLangPopup";
        private const uint DmGetDefId = 0x0400, TmeLeave = 0x0002;
        private const uint WmMouseLeave = 0x02A3;
        private const int PbsSmooth = 0x01;
        private const int PbmSetPos = 0x0402, PbmSetRange32 = 0x0406, PbmSetBarColor = 0x0409, PbmSetBkColor = 0x2001, EmSetSel = 0x00B1;
        private const int BmGetCheck = 0x00F0, BmSetCheck = 0x00F1, BstChecked = 0x1;
        private const int SwShow = 5, SwHide = 0;
        // FlashWindowEx 的位标志：标题栏 + 任务栏都闪；一直闪到窗口被激活为止。
        private const uint FlashwAll = 0x00000003, FlashwTimerNoFg = 0x0000000C;
        private static readonly IntPtr HwndTop = IntPtr.Zero;
        // 2026-12-03：SwpNoMove 原写 0x1（实为 SWP_NOSIZE），切语言时 SetWindowPos 真的把窗口搬到 (0,0)。
    // Win32 正确值：NOSIZE=0x1、NOMOVE=0x2、NOZORDER=0x4、NOACTIVATE=0x10、SHOWWINDOW=0x40。
    private const uint SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpNoMove = 0x2, SwpShowWindow = 0x40;
        private const int IdCancel = 2;        // 系统约定：IsDialogMessage 把 ESC 翻译成 IDCANCEL
        private const int DcHasDefId = 0x534B; // DM_GETDEFID 的"有默认按钮"标记

        // ---- 绘制 ----
        private const int Transparent = 1, Opaque = 2;
        private const uint DtLeft = 0x0, DtCenter = 0x1, DtVcenter = 0x4, DtSingleLine = 0x20,
            DtWordBreak = 0x10, DtCalcRect = 0x400, DtNoPrefix = 0x800, DtEndEllipsis = 0x8000;
        private const uint WmGetFont = 0x0031;
        private const int OdSSelected = 0x1, OdSDisabled = 0x4, OdSFocus = 0x10;
        private const int NullPen = 8;   // GetStockObject(NULL_PEN)
        // COLORREF 0x00BBGGRR（与 AOOSTAR.UI 的 #RRGGBB 对应）
        private static readonly bool LightMode = ReadLightMode();
        private static bool ReadLightMode()
        {
            var args = Environment.GetCommandLineArgs();
            if (HasArg(args, "--preview-ui") || HasArg(args, "--preview-uninstall"))
            {
                if (HasArg(args, "--preview-dark")) return false;
                if (HasArg(args, "--preview-light")) return true;
            }
            try
            {
                using var prefs = Registry.CurrentUser.OpenSubKey(@"Software\AOOSTARController\Desktop");
                if (prefs?.GetValue("Theme") is string mode && mode is "Light" or "Dark") return mode == "Light";
                using var theme = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return theme?.GetValue("AppsUseLightTheme") is 1;
            }
            catch (Exception) { return false; }
        }

        // Win32 COLORREF 采用 BGR 顺序。语义色与控制中心的深浅主题一致。
        // Share RGB values with the desktop palette. Win32 COLORREF is BGR.
        private static int ThemeColor(int light, int dark)
        {
            int rgb = LightMode ? light : dark;
            return (rgb & 0xff) << 16 | (rgb & 0xff00) | rgb >> 16;
        }
        private static readonly int ColorBg = ThemeColor(0xeff3f8, 0x0a0e15);
        private static readonly int ColorSide = ThemeColor(0xf9fbfe, 0x0e141e);
        private static readonly int ColorPanel = ThemeColor(0xffffff, 0x141c28);
        private static readonly int ColorField = ThemeColor(0xf9fbfe, 0x0e141e);
        private static readonly int ColorLine = ThemeColor(0xdce5ee, 0x233040);
        private static readonly int ColorText = ThemeColor(0x13243b, 0xecf3fe);
        private static readonly int ColorBody = ColorText;
        private static readonly int ColorMuted = ThemeColor(0x556a80, 0x91a2b8);
        private static readonly int ColorDisabled = ThemeColor(0x718599, 0x76879b);
        private static readonly int ColorAccent = ThemeColor(0x007a82, 0x52e4dc);
        private static readonly int ColorSubtle = ThemeColor(0xe0f4f5, 0x153337);
        private static readonly int ColorAccentOn = ThemeColor(0xffffff, 0x0a0e15);
        private static readonly int ColorDanger = ThemeColor(0xb62d43, 0xff8593);
        private const int ColorWhite = 0x00FFFFFF;

        // ---- 逻辑布局（乘 scale 得物理像素） ----
        // 所有页面共用 SetupLayout 的边距和尺寸。
        private const int MarginX = SetupLayout.Margin;
        private const int PathEditLogicalHeight = 22; // 路径 EDIT 单独收窄：单行 EDIT 字按字体行高贴顶，控件高≈字高才视觉居中

        // 提示文案：Fresh 档刻意不显示（2026-12-02 用户裁决），升级/修复/阻断仍由 UpgradePlan.Hint 取词。
        // 空串时 STATIC 控件不画字不画框；保留控件与布局占位，避免误伤升级提示出口与探针。
        // 求值时机在 InstallerText.Load 之后（窗口一定在建表之后才建），静态字段 _hintForLayout 初值正确。
        private static string HintText => "";
        // 卸载模式的大标题：升级/修复的判定与卸载无关，不能从 UpgradePlan 取。
        // 取词属性而不是 const：这句话在 CreateControls 里上屏，而 const 只能在编译期定值——
        // 那样 G3 之后这句大标题永远停在中文（与 UninstallStageFallback 同一处理）。
        private static string UninstallTitle => InstallerText.T("setup.page.uninstall.title");

        /// <summary>
        /// 窗口标题：安装侧 = 表里的"安装程序" + 版本号，卸载侧 = 卸载程序。
        /// </summary>
        /// <remarks>
        /// 版本号在构造期拼进 <see cref="_title"/> 会让切语言后标题仍停在旧语言
        /// （"AOOSTARController 安装程序 0.8.0" 出现在英文界面里），所以这里按需重拼；版本不是文案，不进表。
        /// </remarks>
        private static string TitleText() =>
            _uninstall
                ? InstallerText.T("setup.window.title.uninstall")
                : InstallerText.T("setup.window.title") +
                  (string.IsNullOrEmpty(_titleVersion) ? string.Empty : " " + _titleVersion);

        // 切换语言时立即更新安装器，退出安装流程时同步主程序语言。
        // 选项用各语言的原生名称——用户在自己的语言里能认出来，不需要先懂中文。
        // 这 7 行**不进翻译表**：原生名就是"该语言里的名字"，翻译它等于让法语用户看到"Chinois simplifié"，
        // 反而认不出自己的语言。G3 加表时也不许把这几行搬进 JSON（i18n:ignore 是给后续门禁看的锚点）。
        private static readonly (string Code, string Label)[] Languages =
        {
            ("zh-Hans", "简体中文"), // i18n:ignore 语言原生名
            ("zh-Hant", "繁體中文"), // i18n:ignore 语言原生名
            ("en", "English"), // i18n:ignore 语言原生名
            ("fr", "Français"), // i18n:ignore 语言原生名
            ("ru", "Русский"), // i18n:ignore 语言原生名
            ("es", "Español"), // i18n:ignore 语言原生名
            ("ja", "日本語"), // i18n:ignore 语言原生名
            ("de", "Deutsch"),
        };

        // 机型下拉项（M14.1 SDS §1/§4）：首项 auto，优先显示识别到的机型。
        // Code/Label 直接取目录的 token/DisplayName——不手抄第二份清单：加机型时改 MachineCatalog
        // 一处，下拉、install.ps1 白名单与成对校验跟着走（集合相等由测试钉住）。
        // 「自动」**不再**借 MachineModelResolver.AutoDisplayName（那是主程序设置页的词）：安装器有自己的
        // 8 语言表，同一个词在安装器里要能单独翻译（今日两处同文，显示结果不变）。
        // 可变而非 readonly（M11-G G2a）：「自动」这一项的文字是取词的，切语言后要按新表重建；
        // 数组元素本身不变（token/产品名），只有首项标签跟着语言走。
        private static readonly Lazy<string> DetectedModel = new(() =>
        {
            try
            {
                using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
                using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                foreach (var key in new[] { "SystemProductName", "BaseBoardProduct", "SystemFamily" })
                {
                    var model = MachineCatalog.Devices.Detect((bios?.GetValue(key) as string) + " " + cpu?.GetValue("ProcessorNameString"));
                    if (model != MachineCatalog.TokenAuto) return model;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            return MachineCatalog.TokenAuto;
        });

        private static (string Code, string Label)[] _machineModels = BuildMachineModels();

        private static (string Code, string Label)[] BuildMachineModels()
        {
            var items = new (string Code, string Label)[MachineCatalog.All.Count + 1];
            items[0] = (MachineCatalog.TokenAuto, InstallerText.T("setup.field.model.auto"));
            int i = 1;
            foreach (var machine in MachineCatalog.ForPicker(DetectedModel.Value))
                items[i++] = (machine.Token, machine.DisplayName);
            return items;
        }

        // CPU 下拉项（M14.1 SDS §3 级联）：首项 ("", 自动/未指定) = 未指定（不进命令行、不写注册表值），
        // 其后 = MachineCatalog.CpusFor(当前机型)（auto = 全集聚合，具体机型 = 它自己的清单，other 恒末位）。
        // **静态初值是 auto 全集**：创建控件时按 CLI 预选机型重灌一次，此后每次机型变更重灌（RebuildCpuItems）。
        // 置灰项（FitState=Unavailable）照常入表——弹窗要画出灰字；可点性在 DropRowEnabled 里判。
        // other 的 Label 直接用清单 DisplayName——安装器没有 UI 字典，中文兜底可接受（SDS v1.0 §5.1 明示）。
        // 置灰理由（NoteKey）不显示：本安装器文案全中文常量、无字典可查，灰字本身已传达"不可选"。
        private static (string Code, string Label)[] _cpuItems = BuildCpuItems(MachineModel.Auto);

        private static (string Code, string Label)[] BuildCpuItems(MachineModel model)
        {
            var cpus = MachineCatalog.CpusFor(model);
            var items = new (string Code, string Label)[cpus.Count + 1];
            // 首项是"用户没选"的字段标签（上屏），进表；空 Code 表示不落盘、不进命令行。
            items[0] = ("", InstallerText.T("setup.field.cpu.auto"));
            for (int i = 0; i < cpus.Count; i++)
            {
                // CPU 产品名（Ryzen AI 9 HX 370…）同理不翻译：型号即标识。
                items[i + 1] = (cpus[i].Token, cpus[i].DisplayName); // i18n:ignore 产品名
            }
            return items;
        }

        // 防 GC 回收回调（WndProc/子类过程一旦被回收，消息一来即崩溃）
        private static readonly Native.WndProcProc ProcRef = WndProc;
        private static readonly Native.SubclassProc BtnSubclassProcRef = ButtonSubclassProc;
        private static readonly Native.SubclassProc CheckboxSubclassProcRef = CheckboxSubclassProc;
        private static readonly HashSet<IntPtr> Hovered = new();

        private static IntPtr _hwnd, _status, _versionLabel, _headerClose, _headerIcon, _detail, _chk, _btnStart, _btnClose, _btnBibi;
        private static IntPtr _pathLabel, _rootEdit, _btnBrowse, _hint, _error, _btnInstall, _btnCancel;
        private static IntPtr _langLabel, _langButton;
        // 机型/CPU 行（M14）：标签 + 两个下拉按钮的句柄
        private static IntPtr _profileLabel, _modelButton, _cpuButton;
        // CLI 预选值（--machine-model/--cpu-model，调用方已归一为合法值）；CreateControls 读一次
        private static string _cliMachineModel = "auto";
        private static string _cliCpuModel = "";
        private static int _langIndex, _modelIndex, _cpuIndex;
        // 下拉弹窗通用化（M14 v1.0 §5.1）：**单弹窗实例**，同时只服务一个字段。
        // 两个弹窗并存时"点到外面关哪个"没有确定答案；数据（项表）与归属（字段）在打开时
        // 记进 _activeField/_activeItems，绘制/命中/键盘/回显全部读它们，窗口类与交互零改动。
        // 注册类名仍叫 AOOSTARLangPopup（SetupDriver 的 FindWindow 依赖这个名字，改了就断探针）。
        private enum DropField { Language, Model, Cpu }
        private static DropField _activeField = DropField.Language;
        private static (string Code, string Label)[] _activeItems = Languages;
        private static IntPtr _dropPopup;
        private static int _hoverDropRow = -1;
        private static int _dropStart, _dropFocus, _wheelDelta;
        private static bool _dropDragging;
        private static long _typedAt;
        private static string _typed = "";
        private static int DropRows => Math.Min(_activeItems.Length, SetupLayout.PopupRows);
        private static bool Scrollable => DropRows < _activeItems.Length;
        private static readonly Native.WndProcProc DropProcRef = DropPopupProc;
        private static readonly Native.SubclassProc EditSubclassProcRef = EditSubclassProc;
        private static IntPtr _brushBg = IntPtr.Zero, _brushField = IntPtr.Zero, _brushLine = IntPtr.Zero;
        private static SetupArt? _art;
        private static IntPtr _brushAccent, _brushPanel, _brushSide, _fontIcon, _fontAction;
        private static IntPtr _fontTitle = IntPtr.Zero, _fontBody = IntPtr.Zero, _fontSmall = IntPtr.Zero;
        private static Action<string>? _onConfirm;
        private static int _statusColor = ColorText;
        private static Metrics? _metrics;
        private static int _progressPercent;
        private static bool _progressVisible;
        private static int _lastStageSeq;
        private static int _exitCode = ExitInternalError;
        private static bool _installing, _installStarted, _cancelled, _launchRequested, _createShortcut;
        private static string _pendingOutput = "";
        private static string _logPath = "";
        private static string _installRoot = "";
        private static double _scale = 1.0;
        private static int _lineTitle, _lineBody, _lineSmall; // 实测行高（物理像素）
        private static string _initialRoot = "";             // 位置页初始值（CreateControls 是静态的）
        // 窗口标题里的版本号（不是文案）：切语言时标题要重拼，所以把版本单独留着
        private static string _titleVersion = "";
        // 当前阶段的键与标签键（G2a）：切语言时要把进度页那行说明按新表重渲染
        private static string _lastStageKey = "";
        private static string _lastStageLabelKey = "";
        // 完成/失败页是否已经渲染过（区分"空闲"与"_exitCode 恰好是内部错误码"）
        private static bool _done;
        private static UpgradeDecision _decision;            // 升级判定（标题/提示/按钮/完成页共用）
        private static string _hintForLayout = HintText;      // 布局期实测行高用的提示文本
        private static bool _uiLaunched;                      // 升级成功后是否已自动拉起 UI
        private static bool _hintDanger;                      // 提示行是否用错误色（降级阻断）

        // ---- 卸载模式（同一窗口、同一套自绘控件；页序换成 确认 → 进度 → 完成） ----
        private static bool _uninstall;
        private static UninstallInfo? _uninstallInfo;
        private static Action<bool>? _onUninstallConfirm;
        private static IntPtr _chkKeepData, _btnOpenLog, _btnDone, _summary;

        // 安装页的「开机时自动启动」复选框（卸载页不建，恒为 Zero）。
        private static IntPtr _chkAutoStart;
        private static bool _deleteData;              // 复选框的意图（点击时与关窗时各读一次）
        private static string _uninstallLogPath = ""; // 完成页 [打开日志] 的目标（脚本输出的 log=）
        private static bool _autoRun;                 // dry-run 全自动：用消息代替人工点击
        private static bool _dryRunUi;                // dry-run / 探针形态（M15 §4）：完成页不发声
        private static bool _bibiSpoken;              // 失败自动朗读只读一次（M15 §4）
        private static byte[]? _bibiWav;              // 最近一次的 WAV 内存映像（PlaySound SND_ASYNC 要求它存活）
        // 复选框文案同样取词属性：它在确认页首帧就上屏，早于任何用户交互（const 取不到表里的语言）。
        private static string KeepDataText => InstallerText.T("setup.page.uninstall.keep-data");

        /// <summary>卸载进度页的兜底一行说明（阶段名没登记时用它，绝不空着）。</summary>
        /// <remarks>
        /// 取词属性而不是 <c>const</c>：它会在进度页**首帧**上屏，而首帧发生在 <c>InstallerText.Load</c>
        /// 之后、脚本打点之前——<c>const</c> 只能在编译期定值，取不到表里的语言。
        /// </remarks>
        private static string UninstallStageFallback => InstallerText.T("setup.stage.uninstall.fallback");

        // 主显示器逻辑尺寸（GetSystemMetrics 的 SM_CXSCREEN / SM_CYSCREEN）
        private const int SmCxScreen = 0, SmCyScreen = 1;

        private readonly string _title;
        private readonly string _logPathForWindow;

        public SetupUi(string title, string logPath, string defaultRoot, UpgradeDecision decision,
            string? rootOverride, Action<string> onConfirm, string? version = null)
        {
            _title = title;
            _titleVersion = version ?? string.Empty;
            _logPathForWindow = logPath;
            // 命令行给了安装根就用它（仍然要过 ValidateInstallRoot，非法值会在点安装时红字拦下）。
            _initialRoot = string.IsNullOrWhiteSpace(rootOverride) ? defaultRoot : rootOverride;
            _decision = decision;
            _hintForLayout = UpgradePlan.Hint(decision, HintText);
            _hintDanger = !decision.CanInstall;
            _onConfirm = onConfirm;
        }

        /// <summary>卸载模式：与安装共用一个窗口骨架，只换页序与文案。</summary>
        /// <remarks>
        /// <c>_decision</c> 保持默认值：卸载不参与"能不能装"的判定，所有读它的地方都在安装分支里。
        /// </remarks>
        public SetupUi(string title, string logPath, string installRoot, UninstallInfo info,
            Action<bool> onUninstallConfirm)
        {
            _title = title;
            _logPathForWindow = logPath;
            _uninstall = true;
            _uninstallInfo = info;
            _installRoot = installRoot;
            _initialRoot = installRoot;
            // 确认页只有一行摘要，没有提示行：这里留空串让布局实测到一个稳定基线
            // （仍按安装页的 HintY/ChkY 算格子，只是不再有文字占高）。
            _hintForLayout = "";
            _onUninstallConfirm = onUninstallConfirm;
        }

        /// <summary>
        /// 记录 CLI 预选值（<c>--machine-model</c>/<c>--cpu-model</c>，调用方已归一为合法值）。
        /// 仅在 <see cref="CreateControls"/> 建下拉时读一次；卸载模式不读（卸载页没有这两个下拉）。
        /// </summary>
        public static void SetCliMachineProfile(string machineModel, string cpuModel)
        {
            _cliMachineModel = machineModel;
            _cliCpuModel = cpuModel;
        }

        /// <summary>
        /// 标记"本窗口处于 dry-run / 探针形态"（M15 §4）。
        /// </summary>
        /// <remarks>
        /// <b>为什么 dry-run 不发声</b>：自动化环境（verify 脚本）里完成页一闪而过甚至立即自关，
        /// 声音没有接收者，还会拖慢验具；发声只属于有人看着的真实安装/卸载。
        /// 安装侧 dry-run 根本不建窗口（<c>Run</c> 提前返回），这条标记实际只作用于卸载侧。
        /// </remarks>
        public static void SetDryRun(bool value) => _dryRunUi = value;

        public bool LaunchRequested => _launchRequested;
        public bool CreateShortcutChecked => _createShortcut;
        public bool InstallStarted => _installStarted;
        public bool Cancelled => _cancelled;
        public int ExitCode => _exitCode;
        public string InstallRoot => _installRoot;

        public void ShowPathPage()
        {
            BuildWindow();

            BringToFront(_hwnd);
            _ = Native.SetFocus(_rootEdit);
            _ = Native.SendMessageW(_rootEdit, EmSetSel, IntPtr.Zero, (IntPtr)(-1)); // 全选，便于直接覆盖输入
        }

        /// <summary>
        /// 把窗口提到最前：<c>ShowWindow</c> 只负责"可见"，不负责"在前"。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>为什么必须显式请求前台</b>：本进程是提权启动的（UAC 之后由系统创建），
        /// Windows 的前台锁只允许"当前前台进程授权的进程"抢前台，裸 <c>ShowWindow(SW_SHOW)</c>
        /// 会让窗口出现在 z 序后方——用户看到的是"卸载程序没反应，点任务栏才冒出来"。
        /// </para>
        /// <para>
        /// <b>被拒时闪任务栏而不是静默</b>：提权进程即使调了 <c>SetForegroundWindow</c> 仍可能被拒
        /// （系统限制，无法在应用层绕过）。此时至少让任务栏按钮闪烁，用户知道程序已经起来、
        /// 在等他点一下；没有这条兜底，"窗口不可见"就变成了"程序没启动"。
        /// </para>
        /// </remarks>
        private static void BringToFront(IntPtr hwnd)
        {
            _ = Native.ShowWindow(hwnd, SwShow);
            if (Native.SetForegroundWindow(hwnd))
            {
                return;
            }

            var info = new Native.FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<Native.FLASHWINFO>(),
                hwnd = hwnd,
                // FLASHW_ALL（标题栏 + 任务栏）。**不带 TIMERNOFG**：那个标志的语义是
                // "一直闪到窗口到前台为止"，会忽略 uCount——前台锁持续存在时就成了屏幕一直在闪。
                // 闪 3 下正好提示"有窗口在等你"，不构成骚扰。
                dwFlags = FlashwAll,
                uCount = 3,
                dwTimeout = 0, // 0 = 用系统默认闪烁频率
            };
            _ = Native.FlashWindowEx(ref info);
        }

        /// <summary>卸载确认页：一行摘要 +「同时删除用户数据」（默认不勾）+ 卸载/取消。</summary>
        public void ShowUninstallConfirmPage()
        {
            BuildWindow();
            FillUninstallInfo();
            // 建窗口这件事必须留痕：dry-run 的验收脚本没有别的办法判断"窗口真的建出来了"。
            SafeLog("uninstall confirm page root=" + _installRoot
                    + " data=" + (_uninstallInfo?.DataRoot ?? "?")
                    + " version=" + (_uninstallInfo?.Version ?? "(unknown)"));

            BringToFront(_hwnd);
            // 焦点给"卸载"而不是复选框：默认不勾（保留数据）不需要用户先做决定。
            _ = Native.SetFocus(_btnInstall);
        }

        /// <summary>
        /// dry-run 全自动：确认页"点卸载"、完成页"点完成"都用消息模拟。
        /// </summary>
        /// <remarks>
        /// <b>为什么需要</b>：tools/verify_setup_exe.ps1 用 <c>Start-Process -Wait</c> 等退出码，
        /// 等人点击会让它永远等下去；而"建窗口"这件事仍必须发生（窗口/布局缺陷要在这一层暴露）。
        /// 探针形态（<c>--probe-uninstall</c>）不走这里：它要停在确认页让驱动读复选框。
        /// </remarks>
        public void AutoRun(bool? deleteData = null)
        {
            _autoRun = true;

            // 命令行要"连数据一起删"时，先把复选框置为勾选：点击处理读控件状态，
            // 只改字段会被后面的 BmGetCheck 覆盖回未勾选（2026-11-25 静默卸载保留数据就是这个机制）。
            if (deleteData is { } want && _chkKeepData != IntPtr.Zero)
            {
                _ = Native.SendMessageW(
                    _chkKeepData,
                    BmSetCheck,
                    (IntPtr)(want ? BstChecked : 0),
                    IntPtr.Zero);
            }

            _ = Native.PostMessageW(_hwnd, WmCommand, (IntPtr)IdBtnInstall, IntPtr.Zero);
        }

        /// <summary>建窗口 + 控件 + 主题。页序由调用方决定，窗口骨架两模式共用。</summary>
        private void BuildWindow()
        {
            _logPath = _logPathForWindow;

            var sdpi = Native.GetDpiForSystem();
            _scale = ScaleFor(sdpi == 0 ? 96u : sdpi);

            var hinst = Native.GetModuleHandleW(null);
            var metrics = PrepareMetrics();

            RegisterClass(hinst);
            // 先建隐藏窗口：PerMonitorV2 下窗口 DPI 才是它所在屏的真实缩放，
            // 与系统 DPI 不同时按窗口 DPI 重算一遍（平板单屏通常相同，不影响布局）。
            _hwnd = Native.CreateWindowExW(0, WindowClass, TitleText(), WsFixedWindow,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hinst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("CreateWindow 失败：" + Marshal.GetLastWin32Error());  // i18n:ignore 日志/排障
            }
            // 从这里开始所有信息框都有主：无主 MessageBox 会被系统摆到屏幕左上角。
            SetMessageOwner(_hwnd);
            _previewWindow = _hwnd;

            uint wdpi = Native.GetDpiForWindowSafe(_hwnd);
            if (wdpi != 0 && Math.Abs((wdpi / 96.0) - _scale) > 0.01)
            {
                _scale = ScaleFor(wdpi);
                metrics = PrepareMetrics();
            }

            ResizeAndCenter(metrics);
            _metrics = metrics;
            CreateControls(metrics);
            ApplyTheme();
        }

        public void PostDone(int code, string output)
        {
            _pendingOutput = output;
            _ = Native.PostMessageW(_hwnd, WmAppDone, (IntPtr)code, IntPtr.Zero);
        }

        public void MessageLoop()
        {
            // GetMessage 返回 -1（错误）/0（WM_QUIT）/正数；>0 才继续泵
            while (Native.GetMessageW(out Native.MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                // IsDialogMessage 提供 TAB 遍历、回车→默认按钮、ESC→IDCANCEL。
                // 旧版是裸循环，这些一个都没有：WS_TABSTOP 只是样式位，没有对话框管理器
                // 就没人做焦点遍历（TAB 键完全无效），回车也不会落到"安装"上。
                if (_dropPopup == IntPtr.Zero && Native.IsDialogMessageW(_hwnd, ref msg))
                {
                    continue;
                }
                _ = Native.TranslateMessage(ref msg);
                _ = Native.DispatchMessageW(ref msg);
            }
        }

        // ------------------------------------------------------------ 尺寸与布局

        private static double ScaleFor(uint dpi) => Math.Max(1.0, dpi / 96.0);

        /// <summary>逻辑值 → 物理像素（逐点取整；整块布局都用这一个函数，不产生相对漂移）。</summary>
        private static int P(int logical) => (int)Math.Round(logical * _scale);

        private static int LineWidth => Math.Max(1, P(1));

        /// <summary>建字体 + 实测行高 + 算布局，并按屏幕可用区收缩一次（不改 DPI 感知模式）。</summary>
        private static Metrics PrepareMetrics()
        {
            DestroyFonts();
            CreateFonts();
            MeasureLineHeights();
            var m = ComputeLayout();

            int screenW = Native.GetSystemMetrics(SmCxScreen);
            int screenH = Native.GetSystemMetrics(SmCyScreen);
            double limitW = screenW * 0.92, limitH = screenH * 0.86;
            if (m.ClientW > limitW || m.ClientH > limitH)
            {
                // 宁可字小一点，也不让窗口出屏：超出工作区时按比例收缩后重算一次。
                // 线性关系，一次收敛；下限 1.0 防止糊到读不清。
                double shrink = Math.Min(limitW / m.ClientW, limitH / m.ClientH);
                _scale = Math.Max(1.0, _scale * shrink);
                DestroyFonts();
                CreateFonts();
                MeasureLineHeights();
                m = ComputeLayout();
            }
            return m;
        }

        private static void CreateFonts()
        {
            // 字号随 scale 放大；CLEARTYPE_QUALITY 在深底上仍是最清晰的选择。
            string family = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "Deng.ttf"))
                ? "DengXian" : "Microsoft YaHei UI";
            static IntPtr Font(string name, int size, int weight) =>
                Native.CreateFontW(-P(size), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, name);
            _fontTitle = Font(family, 21, 700);
            _fontBody = Font(family, 16, 400);
            _fontSmall = Font(family, 14, 400);
            _fontAction = Font(family, 16, 700);
            _fontIcon = Font("Segoe MDL2 Assets", 17, 400);
        }

        private static void DestroyFonts()
        {
            foreach (IntPtr f in new[] { _fontTitle, _fontBody, _fontSmall, _fontAction, _fontIcon })
            {
                if (f != IntPtr.Zero) { _ = Native.DeleteObject(f); }
            }
            _fontTitle = _fontBody = _fontSmall = _fontIcon = _fontAction = IntPtr.Zero;
        }

        private static void MeasureLineHeights()
        {
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            try
            {
                _lineTitle = MeasureLine(dc, _fontTitle);
                _lineBody = MeasureLine(dc, _fontBody);
                _lineSmall = MeasureLine(dc, _fontSmall);
            }
            finally
            {
                _ = Native.ReleaseDC(IntPtr.Zero, dc);
            }
        }

        private static int MeasureLine(IntPtr dc, IntPtr font)
        {
            IntPtr old = Native.SelectObject(dc, font);
            try
            {
                // 用中英混排样本测：纯西文行高偏小，中文的字面框才是真实占用
                // 样本本身不是文案（不上屏、不翻译），只是"含一个汉字的最短串"——所以整行豁免。
                _ = Native.GetTextExtentPoint32W(dc, "国Ag", 3, out Native.SIZE size);  // i18n:ignore 度量样本
                return size.cy + P(2);
            }
            finally
            {
                _ = Native.SelectObject(dc, old);
            }
        }

        /// <summary>实测一段文本在给定宽度下折行后的高度（物理像素）。</summary>
        private static int MeasureText(string text, int width, IntPtr font)
        {
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            try
            {
                IntPtr old = Native.SelectObject(dc, font);
                try
                {
                    var rc = new Native.RECT { left = 0, top = 0, right = width, bottom = 0 };
                    _ = Native.DrawTextW(dc, text, text.Length, ref rc, DtLeft | DtWordBreak | DtCalcRect | DtNoPrefix);
                    return (rc.bottom - rc.top) + P(2);
                }
                finally
                {
                    _ = Native.SelectObject(dc, old);
                }
            }
            finally
            {
                _ = Native.ReleaseDC(IntPtr.Zero, dc);
            }
        }

        private static Metrics ComputeLayout()
        {
            int width = P(SetupLayout.Width) - 2 * P(MarginX);
            int checkboxWidth = width - P(2) - P(18) - P(10);
            // Hidden uninstall text must not reserve an extra line in the two setup rows.
            int check = _uninstall ? MeasureText(KeepDataText, checkboxWidth, _fontBody) : Math.Max(
                MeasureText(InstallerText.T("setup.page.install.option.shortcut"), checkboxWidth, _fontBody),
                MeasureText(InstallerText.T("setup.page.install.option.autostart"), checkboxWidth, _fontBody));
            return new Metrics(_scale, _lineTitle, _lineBody, _lineSmall,
                MeasureText(_hintForLayout, width, _fontSmall), check, _uninstall,
                _done ? _exitCode == ExitOk : null,
                Native.GetSystemMetrics(SmCxScreen) * 0.92 >= P(SetupLayout.Width + SetupLayout.Sidebar));
        }

        private static int ConfirmSummaryH => _lineBody;

        private static int ConfirmChkY(Metrics m) => m.DetailY + ConfirmSummaryH + P(24);

        private static void ResizeAndCenter(Metrics m)
        {
            int winW = m.ClientW, winH = m.ClientH;
            int screenW = Native.GetSystemMetrics(SmCxScreen);
            int screenH = Native.GetSystemMetrics(SmCyScreen);
            int x = Math.Max(0, (screenW - winW) / 2);
            int y = Math.Max(0, (screenH - winH) / 2);
            _ = Native.SetWindowPos(_hwnd, IntPtr.Zero, x, y, winW, winH, SwpNoZOrder | SwpNoActivate);
        }

        private static void CreateControls(Metrics m)
        {
            int contentW = m.ContentW;

            // ---- 共享（两页都不隐藏的只有标题与副标） ----
            // 大标题按判定变：升级/修复不是"安装"，文案必须与用户预期一致——
            // 同版本重跑时写"安装 AOOSTARController"会让人以为还要再装一份。
            // SS_ENDELLIPSIS：状态行是单行，放不下时**必须**以省略号收尾。
            // 不加的话 STATIC 直接在字形中间截断（en 的阶段句今天就已经超过这条线，de/ru 只会更长）；
            // 完整的阶段名仍在下方输出区（InstallTrace 只保留当前一步），信息不会丢。
            _status = Ctrl(IdStatus, "STATIC",
                StateStatusText(),
                SsLeft | SsEndEllipsis | WsVisible,
                m.TitleX, m.TitleY, m.TitleW, m.TitleH, _fontTitle);
            string version = _uninstall ? _uninstallInfo?.Version ?? "" : _titleVersion;
            if (version.Length > 0 && char.IsAsciiDigit(version[0])) version = "v" + version;
            _versionLabel = Ctrl(IdVersion, "STATIC", version, SsRight | SsEndEllipsis | WsVisible,
                m.VersionX, m.VersionY, m.VersionW, m.VersionH, _fontSmall);
            _headerClose = Ctrl(IdHeaderClose, "BUTTON", InstallerText.T("setup.button.close"),
                BsOwnerDraw | WsTabstop, m.CloseX, m.CloseY, m.CloseSize, m.CloseSize, _fontBody);
            _art = new SetupArt(m.RailW == 0 ? (LightMode ? "badge-light.png" : "badge-dark.png")
                                            : (LightMode ? "brand-light.png" : "brand-dark.png"));
            _headerIcon = LoadBrandMark(m);

            // 只读多行区两模式共用，显示安装步骤或结果，以及卸载失败时的诊断。
            // 用只读多行 EDIT 而不是 STATIC：内容超出时自带滚动条，还能 Ctrl+C 复制（报障要粘日志）。
            _detail = Ctrl(IdDetail, "EDIT", "",
                EsMultiline | EsReadOnly | EsAutoVScroll | WsVScroll,
                m.ContentX, m.DetailY, contentW, m.DetailH,
                _fontBody, visible: false);
            PadDetail();

            _langIndex = DefaultLanguageIndex();

            if (_uninstall)
            {
                CreateUninstallControls(m, contentW);
                return;
            }

            // ---- 位置页 ----
            _pathLabel = Ctrl(IdPathLabel, "STATIC", InstallerText.T("setup.page.install.field.root"), SsLeft | WsVisible,
                m.ContentX, m.LabelY, contentW, m.LabelH, _fontBody);
            _langLabel = Ctrl(IdLangLabel, "STATIC", InstallerText.T("setup.page.install.field.language"), SsLeft | WsVisible,
                m.LangLabelX, m.ProfileLabelY, m.LangLabelW, m.LabelH, _fontBody);
            // 语言选择：系统 ComboBox 在深色界面下是白底块（370 实测），改自绘按钮 + 自绘弹出列表
            _langButton = Ctrl(IdLangButton, "BUTTON", LanguageButtonText(),
                BsOwnerDraw | WsTabstop | WsVisible,
                m.LangButtonX, m.ProfileY, m.LangButtonW, m.ProfileH, _fontBody);
            // 机型/CPU 行（M14.1）：预选值来自 CLI（已成对归一），无预选时落首项（自动 / 自动/未指定）。
            // CPU 清单先按预选机型重灌再定位索引——级联在创建期也要成立，首屏不能是 auto 全集残留。
            // 标签垂直居中于行内：行高 30 DIP 是按钮高度，STATIC 默认顶对齐会显得趴在行底。
            _modelIndex = IndexOfCode(_machineModels, _cliMachineModel);
            _cpuItems = BuildCpuItems(MachineModelTokens.FromToken(SelectedMachineModel()));
            _cpuIndex = IndexOfCode(_cpuItems, _cliCpuModel);
            _profileLabel = Ctrl(IdProfileLabel, "STATIC", InstallerText.T("setup.page.install.field.model"), SsLeft | WsVisible,
                m.ProfileLabelX, m.ProfileLabelY, m.ProfileLabelW, m.LabelH, _fontBody);
            _modelButton = Ctrl(IdModelButton, "BUTTON", MachineButtonText(),
                BsOwnerDraw | WsTabstop | WsVisible,
                m.ModelButtonX, m.ProfileY, m.ModelButtonW, m.ProfileH, _fontBody);
            // 2026-12-03 用户裁决：安装器不再提供 CPU 选择——功耗写入按硬件 CPU 检测，
            // 机型是用户唯一需要选的维度（-CpuModel 命令行参数保留给旧自动化，UI 不再传）。
            // 控件不创建；保留字段/分支仅为兼容既有代码路径（全部按 IntPtr.Zero 判空）。
            _cpuButton = IntPtr.Zero;
            // 路径框单独收窄到 22 DIP 并在原 34 DIP 行内垂直居中：单行 EDIT 文字贴顶是 Win32 行为，
            // 控件高≈字体行高才会视觉居中；浏览按钮仍用 m.EditH(34) 保持触摸高度。
            int pathEditH = P(PathEditLogicalHeight);
            int pathEditY = m.EditY + (m.EditH - pathEditH) / 2;
            _rootEdit = Ctrl(IdRootEdit, "EDIT", _initialRoot,
                EsAutoHScroll | WsTabstop | WsVisible,
                m.ContentX + P(2), pathEditY, m.BrowseX - m.ContentX - P(10) - 2 * P(2), pathEditH, _fontBody);
            // 文字不贴边框：EM_SETMARGINS 左右各留 14。
            _ = Native.SendMessageW(_rootEdit, 0x00D3 /* EM_SETMARGINS */, new IntPtr(0x0003 /* EC_LEFTMARGIN|EC_RIGHTMARGIN */),
                new IntPtr((P(14) << 16) | P(14)));
            _btnBrowse = Ctrl(IdBtnBrowse, "BUTTON", InstallerText.T("setup.button.browse"),
                BsOwnerDraw | WsTabstop | WsVisible,
                m.BrowseX, m.EditY, m.BrowseW, m.EditH, _fontBody);
            _hint = Ctrl(IdHint, "STATIC", _hintForLayout, SsLeft | WsVisible,
                m.ContentX, m.HintY, contentW, m.HintH, _fontSmall);
            _error = Ctrl(IdError, "STATIC", "", SsLeft | WsVisible,
                m.ContentX, m.ErrY, contentW, m.ErrH, _fontSmall);
            _chk = Ctrl(IdChkShortcut, "BUTTON", InstallerText.T("setup.page.install.option.shortcut"),
                BsAutoCheckbox | WsTabstop | WsGroup | WsVisible,
                m.ContentX, m.ChkY, contentW, m.ChkH, _fontBody);
            // 开机自启动：默认**不勾**（install.ps1 的缺省也是关）——这是要用户点头的决策，
            // 不能靠"多数软件都开"替客户做主；勾上才在命令行追加 -AutoStart。
            _chkAutoStart = Ctrl(IdChkAutoStart, "BUTTON", InstallerText.T("setup.page.install.option.autostart"),
                BsAutoCheckbox | WsTabstop | WsVisible,
                m.ContentX, m.ChkAutoY, contentW, m.ChkH, _fontBody);
            // 主按钮只有 Fresh 这一档的"安装"是 chrome 键；升级/修复/阻断的文案由 UpgradePlan
            // 按判定给出（第 3 批才搬），这里不能用一个 T 覆盖六档，否则"升级"会被画成"安装"。
            string primaryText = _decision.Kind == UpgradeKind.Fresh
                ? InstallerText.T("setup.button.install")
                : UpgradePlan.PrimaryButton(_decision);
            _btnInstall = Ctrl(IdBtnInstall, "BUTTON", primaryText,
                BsOwnerDraw | WsTabstop | WsVisible,
                m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH, _fontBody);
            if (!_decision.CanInstall || PreviewMode)
            {
                // 降级阻断：主按钮直接禁用。仅靠 OnInstallClick 里 return 会让按钮看起来可点，
                // 用户点完毫无反应——必须让"不可用"是可见事实。
                _ = Native.EnableWindow(_btnInstall, false);
            }
            _btnCancel = Ctrl(IdBtnCancel, "BUTTON", InstallerText.T("setup.button.cancel"),
                BsOwnerDraw | WsTabstop | WsVisible,
                m.SecondaryX, m.BtnY, m.SecondaryW, m.BtnH, _fontBody);

            // ---- 进度 / 结果页（先建好但隐藏，切换只改显隐） ----
            // _detail 已在共享段建好（这里只改显隐，两模式同一份实现）。
            // 确定态进度条（V0.05）：install.ps1 每步输出 `### key :: detail`，
            // Setup 流式解析后推进百分比——比"来回滚的跑马灯"能回答"还要多久"。
            // 进度条不建子控件：msctls_progress32 在深色界面上「不吃」PBM_SETBARCOLOR/
            // PBM_SETBKCOLOR（370 实测整条画成纯黑），系统主题也关不干净。
            // 改为父窗口 WM_PAINT 自绘（见 PaintProgress），颜色与品牌色同源。
            _btnStart = Ctrl(IdBtnStart, "BUTTON", InstallerText.T("setup.button.launch"),
                BsOwnerDraw | WsTabstop, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH, _fontBody, visible: false);
            _btnOpenLog = Ctrl(IdBtnOpenLog, "BUTTON", InstallerText.T("setup.button.open-log"),
                BsOwnerDraw | WsTabstop, m.OpenLogX, m.BtnY, m.SecondaryW, m.BtnH, _fontBody, visible: false);
            _btnClose = Ctrl(IdBtnClose, "BUTTON", InstallerText.T("setup.button.close"),
                BsOwnerDraw | WsTabstop, m.SecondaryX, m.BtnY, m.SecondaryW, m.BtnH, _fontBody, visible: false);
            // [哔啵啵一下]（M15 §4）：只在安装成功页显示（OnDone 里 SwShow）；彩蛋级动作，
            // 高度/字号用语言按钮的 30/_fontSmall 量纲，不与主按钮并列。
            _btnBibi = Ctrl(IdBtnBibi, "BUTTON", InstallerText.T("setup.button.bibi"),
                BsOwnerDraw | WsTabstop, m.BibiX, m.BibiY, m.BibiW, P(30), _fontSmall, visible: false);


            // 勾选态是"用户意图"：默认勾选（升级用户桌面快捷方式不会悄悄消失），换页不重置
            _ = Native.SendMessageW(_chk, BmSetCheck, (IntPtr)BstChecked, IntPtr.Zero);
        }

        /// <summary>卸载确认页的控件：一行摘要、复选框（新 id）、卸载/取消，以及完成页的两个按钮。</summary>
        private static void CreateUninstallControls(Metrics m, int contentW)
        {
            // 摘要单行 + 尾部省略：版本与位置是用户唯一需要的两个事实。
            // SS_ENDELLIPSIS 由系统在放不下时截断（路径通常比这行宽），不会折成第二行把复选框顶走。
            _summary = Ctrl(IdSummary, "STATIC", "", SsLeft | SsEndEllipsis | WsVisible,
                m.ContentX, m.DetailY, contentW, ConfirmSummaryH, _fontBody);
            // 默认**不勾** = 保留数据（审计日志是排障证据）。勾选态只由用户点击决定，绝不在这里预设。
            _chkKeepData = Ctrl(IdChkKeepData, "BUTTON", KeepDataText,
                BsAutoCheckbox | WsTabstop | WsGroup | WsVisible,
                m.ContentX, ConfirmChkY(m), contentW, m.ChkH, _fontBody);
            // "卸载"复用主按钮 id（206）：自绘面色、默认按钮、SetupDriver 的点击路径全都一致。
            _btnInstall = Ctrl(IdBtnInstall, "BUTTON", InstallerText.T("setup.button.uninstall"),
                BsOwnerDraw | WsTabstop | WsVisible,
                m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH, _fontBody);
            if (PreviewUninstallMode)
            {
                // 预览不许真卸载：按钮禁用比"点了再拒"省一次误操作。
                _ = Native.EnableWindow(_btnInstall, false);
            }
            _btnCancel = Ctrl(IdBtnCancel, "BUTTON", InstallerText.T("setup.button.cancel"),
                BsOwnerDraw | WsTabstop | WsVisible,
                m.SecondaryX, m.BtnY, m.SecondaryW, m.BtnH, _fontBody);
            // 语言按钮（G2d）：与安装页同一个 id 与同一个弹窗（只服务文案，不影响卸载脚本）。
            // 复核 B3 的裁决是"卸载页没有入口"，这一批把它补上；进度页仍不提供（安装/卸载中改语言无意义）。
            _langButton = IntPtr.Zero;
            _btnOpenLog = Ctrl(IdBtnOpenLog, "BUTTON", InstallerText.T("setup.button.open-log"),
                BsOwnerDraw | WsTabstop, m.OpenLogX, m.BtnY, m.SecondaryW, m.BtnH, _fontBody, visible: false);
            _btnDone = Ctrl(IdBtnDone, "BUTTON", InstallerText.T("setup.button.done"),
                BsOwnerDraw | WsTabstop, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH, _fontBody, visible: false);
        }

        /// <summary>确认页的一行摘要：<c>已安装 V0.4.8 · C:\Program Files\AOOSTARController</c>。</summary>
        /// <remarks>
        /// 整句模板而不是 <c>"已安装 " + v + " · " + root</c>：分隔符与"已安装"的位置随语言变，
        /// 拼接版在 de/ru 里会把版本号甩到句首（SDS §3.3）。版本缺失时嵌的是同一张表里的
        /// <c>version-unknown</c>，两处不会各写一句"未知"。
        /// </remarks>
        private static string UninstallSummary() =>
            InstallerText.T(
                "setup.page.uninstall.summary",
                ("version", _uninstallInfo?.Version ?? InstallerText.T("setup.page.uninstall.version-unknown")),
                ("root", _installRoot));

        /// <summary>把摘要写进确认页，并落一条日志供验收脚本断言（窗口内容脚本读不到）。</summary>
        private static void FillUninstallInfo()
        {
            string summary = UninstallSummary();
            _ = Native.SetWindowTextW(_summary, summary);
            SafeLog("confirm-summary=" + summary);
        }

        private static IntPtr Ctrl(int id, string cls, string text, int style,
            int x, int y, int w, int h, IntPtr font, bool visible = true)
        {
            IntPtr hwnd = Native.CreateWindowExW(0, cls, text,
                style | WsChild | (visible ? WsVisible : 0),
                x, y, w, h, _hwnd, new IntPtr(id), Native.GetModuleHandleW(null), IntPtr.Zero);
            if (font != IntPtr.Zero && hwnd != IntPtr.Zero)
            {
                _ = Native.SendMessageW(hwnd, WmSetFont, font, IntPtr.Zero);
            }
            return hwnd;
        }

        private static IntPtr LoadBrandMark(Metrics m)
        {
            // 使用控制中心的透明徽标，任务栏继续用带底色的应用图标。
            string resource = m.RailW == 0 ? (LightMode ? "badge-light.png" : "badge-dark.png")
                : (LightMode ? "brand-light.png" : "brand-dark.png");
            using var stream = typeof(Program).Assembly.GetManifestResourceStream(resource);
            if (stream is null) return IntPtr.Zero;
            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return Native.CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x00030000,
                m.RailW > 0 ? P(148) : m.MarkWidth, m.RailW > 0 ? P(29) : m.IconSize, 0);
        }

        private static void ApplyTheme()
        {
            // 支持的系统由 DWM 绘制原生圆角，旧系统保持矩形。
            int corners = 2;
            _ = Native.DwmSetWindowAttributeSafe(_hwnd, 33, ref corners, sizeof(int));
            // 系统菜单沿用主题。
            int on = LightMode ? 0 : 1;
            if (Native.DwmSetWindowAttributeSafe(_hwnd, 20, ref on, sizeof(int)) != 0)
            {
                _ = Native.DwmSetWindowAttributeSafe(_hwnd, 19, ref on, sizeof(int));
            }

            // comctl32 v6 的官方深色变体：复选框的方框/文字与只读 EDIT 的滚动条跟随深色。
            // 需要 app.manifest 里的 Common-Controls v6 依赖，否则这两个调用静默无效。
            // 两模式各有自己的复选框（_chk 只存在于安装页，_chkKeepData 只存在于卸载页）。
            _ = Native.SetWindowTheme(_uninstall ? _chkKeepData : _chk, LightMode ? "Explorer" : "DarkMode_Explorer", null);
            _ = Native.SetWindowTheme(_detail, LightMode ? "Explorer" : "DarkMode_Explorer", null);

            // 其余控件关掉系统主题：Win11 主题会在控件边缘画自己的 border part
            // （370 实测 #BABDC7），深色界面上就是那道"白边"。自绘按钮与输入框
            // 都不需要系统边框，关掉后由 WM_NCPAINT / WM_PAINT 自己收边。
            // 未创建的控件句柄是 Zero，这里的调用会静默失败（不是错误路径）。
            foreach (IntPtr b in new[]
                     { _btnInstall, _btnCancel, _btnBrowse, _btnStart, _btnClose, _btnBibi, _langButton, _modelButton, _cpuButton, _btnOpenLog, _btnDone, _headerClose })
            {
                _ = Native.SetWindowTheme(b, "", "");
            }

            _ = Native.SetWindowTheme(_rootEdit, "", "");

            // 进度条是父窗口自绘（PaintProgress），不需要任何控件级配色。

            // 自绘按钮：悬停/按下状态需要鼠标进入事件，父窗口收不到子控件上的 WM_MOUSEMOVE，
            // 只能子类化每个按钮（SetWindowSubclass，comctl32 v6 提供）
            foreach (IntPtr b in new[]
                     { _btnInstall, _btnCancel, _btnBrowse, _btnStart, _btnClose, _btnBibi, _langButton, _modelButton, _cpuButton, _btnOpenLog, _btnDone, _headerClose })
            {
                _ = Native.SetWindowSubclass(b, BtnSubclassProcRef, (IntPtr)1, IntPtr.Zero);
            }

            // 路径框使用父窗口绘制的边框。详情区保留原生滚动条，正文绘制后只描客户区边缘。
            foreach (IntPtr e in new[] { _rootEdit, _detail })
            {
                _ = Native.SetWindowSubclass(e, EditSubclassProcRef, (IntPtr)2, IntPtr.Zero);
            }

            // 复选框（A1，2026-11-27）：BUTTON 的文字色由系统按 COLOR_BTNTEXT 画成深灰，
            // 深底不可读（用户截图）；WM_CTLCOLORBTN 只能改背景、CTLCOLORSTATIC 名单不含 BUTTON——
            // 唯一出路是子类化接管 WM_PAINT 自绘（勾框 + 勾 + 文字）。
            // 勾选状态机仍走系统 BM_GETCHECK/BM_SETCHECK（默认勾 2835、dry-run 自动勾、探针、
            // 业务读勾共 6 处依赖），不自维护。三颗各有归属：不在场的（卸载页没有 _chk/_chkAutoStart、
            // 安装页没有 _chkKeepData）是 IntPtr.Zero，SetWindowSubclass 静默失败（2924 同款先例）。
            foreach (IntPtr c in new[] { _chk, _chkAutoStart, _chkKeepData })
            {
                _ = Native.SetWindowSubclass(c, CheckboxSubclassProcRef, (IntPtr)3, IntPtr.Zero);
            }
        }

        private static void RegisterClass(IntPtr hinst)
        {
            _brushPanel = Native.CreateSolidBrush(ColorPanel);
            _brushSide = Native.CreateSolidBrush(ColorSide);
            _brushBg = Native.CreateSolidBrush(ColorBg);
            _brushField = Native.CreateSolidBrush(ColorField);
            _brushLine = Native.CreateSolidBrush(ColorLine);
            _brushAccent = Native.CreateSolidBrush(ColorAccent);

            var wc = new Native.WNDCLASS
            {
                style = 0x00020000, // CS_DROPSHADOW
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ProcRef),
                hInstance = hinst,
                hIcon = Native.LoadImageW(hinst, new IntPtr(ApplicationIconGroup), 1 /* IMAGE_ICON */, 0, 0,
                    0x00008000 /* LR_SHARED */ | 0x00000040 /* LR_DEFAULTSIZE */),
                hCursor = Native.LoadCursorW(IntPtr.Zero, new IntPtr(32512)),
                // 背景由 WM_ERASEBKGND 自绘（类刷子在消息之前被系统 fill，翻页时子控件
                // 会闪一下原色）
                hbrBackground = IntPtr.Zero,
                lpszClassName = WindowClass,
            };
            if (Native.RegisterClassW(ref wc) == 0)
            {
                throw new InvalidOperationException("RegisterClass 失败：" + Marshal.GetLastWin32Error());  // i18n:ignore 日志/排障
            }

            // 下拉弹窗（独立窗口类：语言/机型/CPU 三字段共用——主窗口的 WndProc 不该为弹窗的状态分叉）
            var lc = new Native.WNDCLASS
            {
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(DropProcRef),
                hInstance = hinst,
                hIcon = IntPtr.Zero,
                hCursor = Native.LoadCursorW(IntPtr.Zero, new IntPtr(32512)),
                hbrBackground = IntPtr.Zero,
                lpszClassName = LangPopupClass,
            };
            if (Native.RegisterClassW(ref lc) == 0)
            {
                throw new InvalidOperationException("RegisterClass(lang) 失败：" + Marshal.GetLastWin32Error());  // i18n:ignore 日志/排障
            }
        }

        private const string WindowClass = "AOOSTARSetupWnd";

        // ------------------------------------------------------------ 消息处理

        private static IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            switch (m)
            {
                case WmNcHitTest:
                {
                    // 屏幕坐标在副屏可以为负。普通 STATIC 把命中交给父窗口。
                    if (_metrics is { } layout && Native.GetWindowRect(h, out var bounds))
                    {
                        int x = unchecked((short)(long)l) - bounds.left;
                        int y = unchecked((short)((long)l >> 16)) - bounds.top;
                        if (layout.IsCaption(x, y)) return (IntPtr)HtCaption;
                    }
                    break;
                }
                case WmEraseBkgnd:
                {
                    if (Native.GetClientRect(h, out Native.RECT rc))
                    {
                        _ = Native.FillRect(w, ref rc, _brushBg);
                    }
                    return (IntPtr)1; // 已擦除：不让系统再刷一遍默认色
                }

                case WmPaint:
                {
                    IntPtr dc = Native.BeginPaint(h, out Native.PAINTSTRUCT ps);
                    PaintSurface(dc);
                    _ = Native.EndPaint(h, ref ps);
                    return IntPtr.Zero;
                }

                case 0x0318: // WM_PRINTCLIENT，原生打印及离屏回归与 WM_PAINT 走同一条路径
                    if (Native.GetClientRect(h, out var client)) _ = Native.FillRect(w, ref client, _brushBg);
                    PaintSurface(w);
                    return IntPtr.Zero;

                case WmDrawItem:
                    DrawOwnerButton(l);
                    return (IntPtr)1;

                case WmCtlColorStatic:
                {
                    // 只读多行 EDIT 的背景走的是 CTLCOLORSTATIC 而不是 CTLCOLOREDIT
                    // （Win32 的老坑：只读 EDIT 按静态控件通知父窗口）——按 EDIT 染色
                    // 会得到"深色窗口上浮一块白底黑字"。
                    _ = Native.SetBkMode(w, l == _detail ? Opaque : Transparent);
                    if (l == _detail) _ = Native.SetBkColor(w, ColorField);
                    int color = ColorBody;
                    if (l == _status) { color = _statusColor; }
                    else if (l == _versionLabel) { color = ColorMuted; }
                    else if (l == _pathLabel) { color = ColorMuted; }
                    else if (l == _profileLabel) { color = ColorMuted; }
                    else if (l == _hint) { color = _hintDanger ? ColorDanger : ColorMuted; }
                    else if (l == _langLabel) { color = ColorMuted; }
                    else if (l == _error) { color = ColorDanger; }
                    _ = Native.SetTextColor(w, color);
                    if (l == _status || l == _versionLabel) return _brushBg;
                    return l == _detail ? _brushField : _brushPanel;
                }

                case WmCtlColorEdit:
                    _ = Native.SetBkMode(w, Opaque);
                    _ = Native.SetBkColor(w, ColorField);
                    _ = Native.SetTextColor(w, ColorText);
                    return _brushField;

                case WmCtlColorBtn:
                    // owner-draw 按钮仍会收到 WM_CTLCOLORBTN 用于擦背景；不接就会拿到系统白刷子，
                    // 圆角外的小角立刻变白。返回面板底色，让任何未覆盖的像素都与背景同色。
                    return _brushBg;

                case WmAppStage:
                    DrainStages();
                    return IntPtr.Zero;

                case WmAppDone:
                    DrainStages();
                    _progressPercent = 100;
                    _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, false);
                    OnDone((int)(long)w);
                    return IntPtr.Zero;

                case DmGetDefId:
                {
                    // 回车落到哪个按钮。三个状态：进行中（无默认按钮——否则会 BM_CLICK
                    // 隐藏的"启动 AOOSTARController"/"完成"、绕过进行中禁关窗）、首屏、完成页。
                    // 首屏默认安装或卸载；安装成功默认启动，失败默认关闭，卸载结束默认完成。
                    if (_installing) { return IntPtr.Zero; }
                    IntPtr def = !_installStarted
                        ? _btnInstall
                        : (_uninstall ? _btnDone : _exitCode == ExitOk ? _btnStart : _btnClose);
                    if (!Native.IsWindowVisible(def)) { return IntPtr.Zero; }
                    int defId = !_installStarted ? IdBtnInstall : (_uninstall ? IdBtnDone : _exitCode == ExitOk ? IdBtnStart : IdBtnClose);
                    return (IntPtr)((DcHasDefId << 16) | defId);
                }

                case WmCommand:
                    int id = (int)(long)w & 0xFFFF;
                    int notify = ((int)(long)w) >> 16;
                    if (notify == 0) // BN_CLICKED
                    {
                        switch (id)
                        {
                            case IdBtnInstall:
                                if (_uninstall) { OnUninstallClick(); }
                                else { OnInstallClick(); }
                                break;
                            case IdChkKeepData:
                                // 勾选态本身即意图：OnUninstallClick/WmDestroy 各读一次，
                                // 不再为它换提示文案（确认页只留一行摘要，说明文字已删除）。
                                SafeLog("uninstall keep-data click");
                                break;
                            case IdBtnOpenLog:
                                OpenSetupLog();
                                break;
                            case IdHeaderClose:
                            case IdBtnDone:
                            case IdBtnClose:
                                _ = Native.PostMessageW(h, WmClose, IntPtr.Zero, IntPtr.Zero);
                                break;
                            case IdBtnCancel:
                            case IdCancel: // ESC 经 IsDialogMessage 翻译成 IDCANCEL
                                if (_installing)
                                {
                                    // 与 × 一致：安装中关不掉，但必须给出可见反馈（N19）。
                                    SafeLog("cancel ignored: installing");
                                    NotifyCloseBlocked();
                                    break;
                                }
                                if (!_installStarted) { _cancelled = true; } // 位置页取消 = 1602，不是失败
                                _ = Native.DestroyWindow(h);
                                break;
                            case IdBtnBrowse:
                                OnBrowse();
                                break;
                            case IdLangButton:
                                if (_uninstall || _langButton == IntPtr.Zero) break;
                                // 安装中控件已隐藏，这里再兜一次：键盘/消息重放仍可能把 BN_CLICKED 送进来。
                                // 只用 _installing：_installStarted 全程不复位，用它会让完成页的按钮永久失效。
                                if (_installing)
                                {
                                    SafeLog("lang-click ignored: installing");
                                    break;
                                }
                                TogglePopup(DropField.Language, _langButton);
                                break;
                            case IdModelButton:
                            case IdCpuButton:
                                // 机型/CPU 下拉（M14）：与语言同一套 installing 兜底与单弹窗语义
                                if (_installing)
                                {
                                    SafeLog("profile-click ignored: installing");
                                    break;
                                }
                                TogglePopup(id == IdModelButton ? DropField.Model : DropField.Cpu,
                                    id == IdModelButton ? _modelButton : _cpuButton);
                                break;
                            case IdBtnStart:
                                if (!_done || _exitCode != ExitOk || _uninstall) break;
                                // 升级/修复成功后已经自动拉起过一份（_uiLaunched）：
                                // 再点一次"启动"会让同一个用户会话里出现两个 UI，跳过。
                                if (!_uiLaunched)
                                {
                                    _launchRequested = true;
                                }
                                _ = Native.DestroyWindow(h);
                                break;
                            case IdBtnBibi:
                                // 完成页彩蛋（M15 §4）：点一下读一句「安装完成了！」。
                                // 不关窗、不改任何状态——纯附加动作，失败在 SpeakBibi 内部静默。
                                // 上屏（发声）文案照样进表：G3 之后这句要跟着界面语言走。
                                SpeakBibi(InstallerText.T("setup.page.done.spoken"));
                                break;
                        }
                    }
                    return IntPtr.Zero;

                case WmClose:
                    // 安装中不允许半途关窗：install.ps1 自带回滚，被外力杀掉只会留下半套安装。
                    // 但也不能装作没发生（N19）：静默 return 时用户会以为界面卡死 → 反复点 ×（无效）
                    // → 最后去任务管理器强杀安装进程，那才真会留下半套安装。
                    if (_installing)
                    {
                        SafeLog("close ignored: installing");
                        NotifyCloseBlocked();
                        return IntPtr.Zero;
                    }
                    if (!_installStarted) { _cancelled = true; } // 位置页关窗 = 取消，不是失败
                    _ = Native.DestroyWindow(h);
                    return IntPtr.Zero;

                case WmDestroy:
                    // 窗口销毁前读复选框（此后句柄失效，不能再 SendMessage）。
                    // 两个复选框分属两页：卸载页的 _chk 是 Zero，安装页的 _chkKeepData 是 Zero，
                    // 所以必须按模式分支，不能"都读一遍"。
                    if (_uninstall)
                    {
                        _deleteData = _chkKeepData != IntPtr.Zero
                            && Native.SendMessageW(_chkKeepData, BmGetCheck, IntPtr.Zero, IntPtr.Zero) == (IntPtr)BstChecked;
                    }
                    else
                    {
                        _createShortcut = Native.SendMessageW(_chk, BmGetCheck, IntPtr.Zero, IntPtr.Zero) == (IntPtr)BstChecked;
                    }
                    foreach (IntPtr b in new[] { _brushBg, _brushField, _brushLine, _brushAccent, _brushPanel, _brushSide })
                    {
                        if (b != IntPtr.Zero) { _ = Native.DeleteObject(b); }
                    }
                    _brushBg = _brushField = _brushLine = _brushPanel = _brushSide = _brushAccent = IntPtr.Zero;
                    _art?.Dispose();
                    _art = null;
                    if (_headerIcon != IntPtr.Zero)
                    {
                        _ = Native.DestroyIcon(_headerIcon);
                        _headerIcon = IntPtr.Zero;
                    }
                    DestroyFonts();
                    // 完成页/失败朗读用的是 PlaySound(SND_ASYNC)：异步播放的工作线程**不拷贝**调用方内存
                    //（MSDN 明示缓冲必须存活到播放结束）。进程紧跟着退出，把正在播的那一声显式掐掉，
                    // 关死"线程还在读 _bibiWav 而缓冲已随进程消失"的理论窗口（PlaySound(null,0,0) 阻塞等停）。
                    _ = Native.PlaySound(null, IntPtr.Zero, 0);
                    // 窗口没了，owner 也必须清：留着旧 hwnd 会让之后的信息框挂在一个
                    // 已销毁的窗口上（MessageBox 可能因无效 owner 直接失败）。
                    SetMessageOwner(IntPtr.Zero);
                    Native.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
            return Native.DefWindowProcW(h, m, w, l);
        }

        private static void Surface(IntPtr dc, Native.RECT r, int face, int edge, int radius)
        {
            if (_art?.Box(dc, r.left, r.top, r.right - r.left, r.bottom - r.top, P(radius), face, edge, LineWidth) == true) return;
            var pen = Native.CreatePen(0, LineWidth, edge);
            var brush = Native.CreateSolidBrush(face);
            var oldPen = Native.SelectObject(dc, pen);
            var oldBrush = Native.SelectObject(dc, brush);
            try
            {
                _ = Native.RoundRect(dc, r.left, r.top, r.right, r.bottom, P(radius * 2), P(radius * 2));
            }
            finally
            {
                _ = Native.SelectObject(dc, oldBrush);
                _ = Native.SelectObject(dc, oldPen);
                _ = Native.DeleteObject(brush);
                _ = Native.DeleteObject(pen);
            }
        }

        private static void DrawLabel(IntPtr dc, IntPtr font, string text, Native.RECT bounds, int color, bool center)
        {
            var prev = Native.SelectObject(dc, font);
            int oldMode = Native.SetBkMode(dc, Transparent), oldColor = Native.SetTextColor(dc, color);
            _ = Native.DrawTextW(dc, text, text.Length, ref bounds,
                (center ? DtCenter : DtLeft) | DtVcenter | DtSingleLine | DtNoPrefix | DtEndEllipsis);
            _ = Native.SetTextColor(dc, oldColor);
            _ = Native.SetBkMode(dc, oldMode);
            _ = Native.SelectObject(dc, prev);
        }

        private static void PaintSidebar(IntPtr dc, Metrics m)
        {
            var area = new Native.RECT { right = m.RailW, bottom = m.ClientH };
            _ = Native.FillRect(dc, ref area, _brushSide);
            FillEdge(dc, m.RailW - LineWidth, 0, m.RailW, m.ClientH);
            int logoX = (m.RailW - P(148)) / 2, logoY = (m.DividerY - P(29)) / 2;
            if (_art?.Brand(dc, logoX, logoY, P(148), P(29)) != true &&
                (_headerIcon == IntPtr.Zero || !Native.DrawIconEx(dc, logoX, logoY, _headerIcon, P(148), P(29), 0, IntPtr.Zero, 3)))
                DrawLabel(dc, _fontTitle, "AOOSTAR", new Native.RECT { right = m.RailW, bottom = m.DividerY }, ColorText, true);
            int current = _done ? 2 : _progressVisible ? 1 : 0;
            bool failed = _done && _exitCode != ExitOk;
            string[] labels = [InstallerText.T("setup.nav.options"), InstallerText.T("setup.nav.progress"),
                InstallerText.T("setup.nav.result")];
            for (int i = 0; i < labels.Length; i++)
            {
                int y = m.DividerY + P(6 + i * 50);
                bool active = i == current;
                int accent = active && failed ? ColorDanger : ColorAccent;
                var row = new Native.RECT { left = P(12), top = y, right = m.RailW - P(12), bottom = y + P(42) };
                if (active)
                {
                    int fill = failed ? Blend(ColorSide, ColorDanger, 0.13) : ColorSubtle;
                    Surface(dc, row, fill, fill, 10);
                    var stripe = new Native.RECT { left = row.left, right = row.left + P(3), top = y + P(11), bottom = y + P(31) };
                    Surface(dc, stripe, accent, accent, 2);
                }
                string glyph = i < current ? "\uE73E" : i == 0 ? "\uE713" : i == 1 ? "\uE895" : failed ? "\uEA39" : "\uE930";
                var icon = row;
                icon.left += P(10);
                icon.right = icon.left + P(28);
                DrawLabel(dc, _fontIcon, glyph, icon, i <= current ? accent : ColorMuted, true);
                row.left = icon.right + P(8);
                row.right -= P(6);
                DrawLabel(dc, active ? _fontAction : _fontBody, labels[i], row, active ? accent : ColorMuted, false);
            }
        }

        private static void PaintSurface(IntPtr dc)
        {
            if (_metrics is not { } m) return;
            if (m.RailW > 0) PaintSidebar(dc, m);
            else if (_done || _progressVisible || (_art?.Brand(dc, m.MarkX, m.IconY, m.MarkWidth, m.IconSize) != true &&
                (_headerIcon == IntPtr.Zero || !Native.DrawIconEx(dc, m.MarkX, m.IconY, _headerIcon, m.MarkWidth, m.IconSize, 0, IntPtr.Zero, 3))))
                DrawStageMark(dc, P(MarginX), m.IconY, m.IconSize, _done && _exitCode != ExitOk ? ColorDanger : ColorAccent);
            var border = new Native.RECT { right = m.ClientW, bottom = m.ClientH };
            _ = Native.FrameRect(dc, ref border, _brushLine);
            var card = new Native.RECT { left = m.CardLeft, top = m.CardTop, right = m.CardRight, bottom = m.CardBottom };
            Surface(dc, card, ColorPanel, ColorLine, 15);
            if (!_uninstall && !_progressVisible && !_done)
            {
                var field = new Native.RECT { left = m.ContentX, top = m.EditY, right = m.BrowseX - P(10), bottom = m.EditY + m.EditH };
                Surface(dc, field, ColorField, Native.GetFocus() == _rootEdit ? ColorAccent : ColorLine, 9);
                if (m.HintH == 0)
                    FillEdge(dc, m.ContentX, m.ChkY - P(9), m.ContentX + m.ContentW, m.ChkY - P(9) + LineWidth);
            }
            if (_progressVisible)
            {
                PaintProgress(dc);
                int mid = (card.top + card.bottom) / 2;
                var label = new Native.RECT { left = m.ContentX, right = m.ContentX + m.ContentW, top = mid - P(16), bottom = mid + P(14) };
                string stage = _lastStageLabelKey.Length == 0
                    ? InstallerText.T(_uninstall ? "setup.stage.uninstall.install-root" : "setup.stage.preinstall")
                    : InstallerText.T(_lastStageLabelKey);
                DrawLabel(dc, _fontAction, stage, label, ColorText, true);
                label.top = mid + P(16);
                label.bottom = mid + P(42);
                DrawLabel(dc, _fontSmall, _installRoot, label, ColorMuted, true);
                int cx = (card.left + card.right) / 2;
                var tile = new Native.RECT { left = cx - P(21), right = cx + P(21), top = mid - P(66), bottom = mid - P(24) };
                Surface(dc, tile, ColorSubtle, ColorSubtle, 12);
                DrawLabel(dc, _fontIcon, _uninstall ? "\uE74D" : "\uE896", tile, ColorAccent, true);
            }
        }

        private static void DrawStageMark(IntPtr dc, int left, int top, int size, int accent)
        {
            var badge = new Native.RECT { left = left, top = top, right = left + size, bottom = top + size };
            int tint = Blend(ColorBg, accent, LightMode ? 0.10 : 0.16);
            Surface(dc, badge, tint, tint, 9);
            var pen = Native.CreatePen(0, P(2), accent);
            var old = Native.SelectObject(dc, pen);
            try
            {
                // 先确定实际像素中心，再缩放正负偏移，避免分数 DPI 下左右分别舍入。
                int cx = left + size / 2, cy = top + size / 2;
                void Start(int x, int y) => Native.MoveToEx(dc, cx + P(x), cy + P(y), IntPtr.Zero);
                void To(int x, int y) => Native.LineTo(dc, cx + P(x), cy + P(y));
                if (_done && _exitCode != ExitOk)
                {
                    Start(-6, -6); To(6, 6); Start(-6, 6); To(6, -6);
                }
                else if (_done)
                {
                    Start(-8, 0); To(-2, 6); To(8, -6);
                }
                else if (_progressVisible)
                {
                    Start(-11, 0); To(-6, 0); To(-2, -8); To(2, 8); To(5, 0); To(11, 0);
                }
                else
                {
                    int Y(int y) => _uninstall ? -y : y;
                    Start(0, Y(-9)); To(0, Y(3));
                    Start(-6, Y(-3)); To(0, Y(3)); To(6, Y(-3));
                    Start(-8, Y(5)); To(-8, Y(9)); To(8, Y(9)); To(8, Y(5));
                }
            }
            finally
            {
                _ = Native.SelectObject(dc, old);
                _ = Native.DeleteObject(pen);
            }
        }

        private static void PaintHeaderClose(Native.DRAWITEMSTRUCT item, bool hover, bool pressed)
        {
            var r = item.rcItem;
            var dc = item.hDC;
            _ = Native.FillRect(dc, ref r, _brushBg);
            bool focused = (item.itemState & OdSFocus) != 0;
            if (hover || pressed || focused)
            {
                int fill = Blend(ColorBg, ColorDanger, pressed ? 0.23 : hover ? 0.13 : 0);
                Surface(dc, r, fill, focused ? ColorAccent : fill, 9);
            }
            int cx = (r.left + r.right) / 2, cy = (r.top + r.bottom) / 2, offset = P(6);
            var pen = Native.CreatePen(0, Math.Max(1, P(2)), hover || pressed ? ColorDanger : ColorMuted);
            var old = Native.SelectObject(dc, pen);
            _ = Native.MoveToEx(dc, cx - offset, cy - offset, IntPtr.Zero);
            _ = Native.LineTo(dc, cx + offset, cy + offset);
            _ = Native.MoveToEx(dc, cx + offset, cy - offset, IntPtr.Zero);
            _ = Native.LineTo(dc, cx - offset, cy + offset);
            _ = Native.SelectObject(dc, old);
            _ = Native.DeleteObject(pen);
        }

        /// <summary>自绘按钮：圆角填充 + 居中文字 + 焦点内框；按下加深、禁用预混、悬停提亮。</summary>
        private static void DrawOwnerButton(IntPtr l)
        {
            if (l == IntPtr.Zero) { return; }
            var dis = Marshal.PtrToStructure<Native.DRAWITEMSTRUCT>(l);
            bool primary = IsPrimaryButton((int)dis.CtlID);
            bool disabled = (dis.itemState & OdSDisabled) != 0;
            bool pressed = (dis.itemState & OdSSelected) != 0;
            bool hover = Hovered.Contains(dis.hwndItem);
            if (dis.CtlID == IdHeaderClose)
            {
                PaintHeaderClose(dis, hover, pressed);
                return;
            }

            // GDI 没有 alpha 合成：禁用态用"预混到背景色"的实色，而不是半透明。
            // 与 WM_NCPAINT 共用同一函数——两处口径分叉就会在控件边缘看到一圈异色。
            int fill = ButtonFaceColor((int)dis.CtlID, disabled, pressed, hover);

            IntPtr dc = dis.hDC;
            var rect = dis.rcItem;

            // 先铺面板底色，再画圆角面。
            // 为什么必须铺：BS_OWNERDRAW 按钮在 WM_DRAWITEM 之前会用 WM_CTLCOLORBTN 返回的刷子擦背景，
            // 而父窗口不处理该消息时 DefWindowProc 给的是 COLOR_WINDOW（纯白）；RoundRect 只填圆角内部，
            // 圆角外那几像素于是留白——1x 下就是"四个白角 + 看起来像一圈白边"（用户 2026-11-06 截图）。
            // 之前用 PaintButtonRing 压 1px 面色只能盖住直边，盖不住圆角外的小三角，所以"还是有细微白边"。
            bool inCard = dis.CtlID is IdBtnBrowse or IdModelButton or IdCpuButton or IdBtnBibi ||
                (dis.CtlID == IdLangButton && !_done && !_uninstall);
            _ = Native.FillRect(dc, ref rect, inCard ? _brushPanel : _brushBg);
            int stroke = primary ? fill : hover ? ColorAccent : ColorLine;
            bool focus = (dis.itemState & OdSFocus) != 0;
            Surface(dc, rect, fill, focus && !primary ? ColorAccent : stroke, 9);
            string text = Text(dis.hwndItem);
            var tr = rect;
            bool dropdown = dis.CtlID is IdLangButton or IdModelButton or IdCpuButton;
            if (dropdown)
            {
                tr.left += P(14);
                tr.right -= P(34);
                text = text.TrimEnd(' ', '\u25BE');
                var arrow = rect;
                arrow.left = arrow.right - P(36);
                _ = Native.SetBkMode(dc, Transparent);
                DrawLabel(dc, _fontIcon, "\uE70D", arrow, ColorMuted, true);
            }
            _ = Native.SetBkMode(dc, Transparent);
            bool browse = dis.CtlID == IdBtnBrowse;
            int ink = primary ? ColorAccentOn : browse ? ColorAccent : ColorBody;
            DrawLabel(dc, primary || browse ? _fontAction : dropdown ? _fontBody : _fontSmall,
                text, tr, disabled ? Blend(ink, fill, 0.50) : ink, !dropdown);
            if (primary && focus && (dis.itemState & 0x0200 /* ODS_NOFOCUSRECT */) == 0)
            {
                var fr = new Native.RECT { left = P(4), top = P(4), right = rect.right - P(4), bottom = rect.bottom - P(4) };
                Surface(dc, fr, fill, Blend(ink, fill, 0.55), 6);
                DrawLabel(dc, _fontAction, text, tr, ink, true);
            }
        }

        private static IntPtr ButtonSubclassProc(IntPtr h, uint m, IntPtr w, IntPtr l, IntPtr id, IntPtr data)
        {
            switch (m)
            {
                case WmMouseMove:
                {
                    if (Hovered.Add(h)) { _ = Native.InvalidateRect(h, IntPtr.Zero, false); }
                    var tme = new Native.TRACKMOUSEEVENT
                    {
                        cbSize = Marshal.SizeOf<Native.TRACKMOUSEEVENT>(),
                        dwFlags = TmeLeave,
                        hwndTrack = h,
                    };
                    _ = Native.TrackMouseEvent(ref tme);
                    break;
                }
                case WmMouseLeave:
                    if (Hovered.Remove(h)) { _ = Native.InvalidateRect(h, IntPtr.Zero, false); }
                    break;
                case WmPaint:
                {
                    // 先让按钮正常绘制（owner-draw 的 WM_DRAWITEM 在这里被父窗口处理），
                    // 再压一圈同色描边：实测（370 V0.05 截图）主题的浅色边落在**客户区**边缘，
                    // 只接管 WM_NCPAINT 根本没碰到它。返回 1 之前把边覆盖掉才是有效修复。
                    // 背景已在 WM_DRAWITEM 里铺成面板色，这里不再补边：
                    // 补边会把圆角按钮外圈涂成 1px 面色方框，反而让"方角"更显眼。
                    return Native.DefSubclassProc(h, m, w, l);
                }
                case WmNcPaint:
                    // 无系统边框的自绘按钮，不能在非客户区重绘时再填充整块按钮。
                    return (IntPtr)1;
                case WmNcDestroy:
                    Hovered.Remove(h);
                    _ = Native.RemoveWindowSubclass(h, BtnSubclassProcRef, id);
                    break;
            }
            return Native.DefSubclassProc(h, m, w, l);
        }

        /// <summary>复选框子类过程：只接管绘制（见 PaintCheckbox），勾选状态机全部直通系统。</summary>
        /// <remarks>
        /// 为什么不用 owner-draw（计划初稿的方案，已撤回）：BS_OWNERDRAW 与 BS_AUTOCHECKBOX
        /// 互斥，改了之后 BM_GETCHECK/BM_SETCHECK 一律返回 0——默认勾选（2835）、dry-run 自动勾、
        /// SetupDriver 探针、业务读勾共 6 处全部失效。子类化只接管绘制，状态机零改动。
        /// </remarks>
        private static IntPtr CheckboxSubclassProc(IntPtr h, uint m, IntPtr w, IntPtr l, IntPtr id, IntPtr data)
        {
            switch (m)
            {
                case WmPaint:
                    PaintCheckbox(h);
                    return (IntPtr)1;
                case 0x0318 when w != IntPtr.Zero: // WM_PRINTCLIENT
                    PaintCheckbox(h, w);
                    return IntPtr.Zero;
                case WmNcDestroy:
                    _ = Native.RemoveWindowSubclass(h, CheckboxSubclassProcRef, id);
                    break;
            }
            return Native.DefSubclassProc(h, m, w, l);
        }

        /// <summary>复选框自绘：勾框 + 勾 + 文字（A1）。状态只读 BM_GETCHECK，不自维护。</summary>
        private static void PaintCheckbox(IntPtr h, IntPtr print = default)
        {
            var ps = new Native.PAINTSTRUCT();
            IntPtr dc = print != IntPtr.Zero ? print : Native.BeginPaint(h, out ps);
            try
            {
                if (!Native.GetClientRect(h, out var rect)) return;
                _ = Native.FillRect(dc, ref rect, _brushPanel);
                bool enabled = Native.IsWindowEnabled(h);
                bool checkable = Native.SendMessageW(h, BmGetCheck, IntPtr.Zero, IntPtr.Zero) == (IntPtr)BstChecked;

                int box = P(18);
                int boxTop = rect.top + ((rect.bottom - rect.top) - box) / 2;
                int boxLeft = rect.left + P(2);
                var boxRect = new Native.RECT { left = boxLeft, top = boxTop, right = boxLeft + box, bottom = boxTop + box };

                bool removing = h == _chkKeepData && checkable;
                int ink = !enabled ? ColorDisabled : removing ? ColorDanger : checkable ? ColorAccent : ColorMuted;
                Surface(dc, boxRect, checkable ? ink : ColorField, ink, 4);
                if (checkable)
                {
                    IntPtr pen = Native.CreatePen(0, Math.Max(1, P(2)), ColorAccentOn);
                    IntPtr oldPen = Native.SelectObject(dc, pen);
                    _ = Native.MoveToEx(dc, boxLeft + P(3), boxTop + box / 2, IntPtr.Zero);
                    _ = Native.LineTo(dc, boxLeft + P(7), boxTop + box - P(5));
                    _ = Native.LineTo(dc, boxLeft + box - P(4), boxTop + P(5));
                    _ = Native.SelectObject(dc, oldPen);
                    _ = Native.DeleteObject(pen);
                }

                if (Native.GetFocus() == h)
                {
                    // 键盘焦点可见反馈：同 DrawOwnerButton 3259-3272 的 1px 内描边先例。
                    var fr = new Native.RECT
                    {
                        left = rect.left + P(2),
                        top = rect.top + P(2),
                        right = rect.right - P(2),
                        bottom = rect.bottom - P(2),
                    };
                    IntPtr fb = Native.CreateSolidBrush(ColorMuted);
                    _ = Native.FrameRect(dc, ref fr, fb);
                    _ = Native.DeleteObject(fb);
                }

                string text = Text(h);
                var tr = new Native.RECT
                {
                    left = boxLeft + box + P(10),
                    top = rect.top,
                    right = rect.right,
                    bottom = rect.bottom,
                };
                _ = Native.SetBkMode(dc, Transparent);
                // 禁用态文字色：SDS 写 ColorMuted，实现取 ColorDisabled（状态色、暗一档）——
                // 与"不可选"语义一致，避免有人把次级信息当成可点（审核 S5 报备）。
                _ = Native.SetTextColor(dc, !enabled ? ColorDisabled : removing ? ColorDanger : ColorBody);
                IntPtr font = Native.SendMessageW(h, WmGetFont, IntPtr.Zero, IntPtr.Zero);
                IntPtr oldFont = IntPtr.Zero;
                if (font != IntPtr.Zero) { oldFont = Native.SelectObject(dc, font); }
                var measured = tr;
                uint flags = DtLeft | DtWordBreak | DtNoPrefix;
                _ = Native.DrawTextW(dc, text, text.Length, ref measured, flags | DtCalcRect);
                tr.top += Math.Max(0, (tr.bottom - measured.bottom) / 2);
                _ = Native.DrawTextW(dc, text, text.Length, ref tr, flags);
                if (oldFont != IntPtr.Zero) { _ = Native.SelectObject(dc, oldFont); }
            }
            finally
            {
                if (print == IntPtr.Zero) _ = Native.EndPaint(h, ref ps);
            }
        }

        /// <summary>EDIT（路径输入与只读输出）的子类过程：只为接管非客户区绘制。</summary>
        private static IntPtr EditSubclassProc(IntPtr h, uint m, IntPtr w, IntPtr l, IntPtr id, IntPtr data)
        {
            switch (m)
            {
                case 0x0318 when h == _rootEdit && w != IntPtr.Zero: // WM_PRINTCLIENT
                {
                    // 单行 EDIT 在离屏打印时不输出正文，正常键入和滚动仍由系统绘制。
                    if (!Native.GetClientRect(h, out var r)) return IntPtr.Zero;
                    _ = Native.FillRect(w, ref r, _brushField);
                    r.left += P(14);
                    r.right -= P(14);
                    IntPtr old = Native.SelectObject(w, _fontBody);
                    int bg = Native.SetBkMode(w, Transparent);
                    int fg = Native.SetTextColor(w, ColorBody);
                    string path = Text(h);
                    _ = Native.DrawTextW(w, path, path.Length, ref r,
                        DtLeft | DtVcenter | DtSingleLine | DtNoPrefix | 0x4000 /* DT_PATH_ELLIPSIS */);
                    _ = Native.SetTextColor(w, fg);
                    _ = Native.SetBkMode(w, bg);
                    _ = Native.SelectObject(w, old);
                    return IntPtr.Zero;
                }
                case 0x0007: // WM_SETFOCUS
                case 0x0008: // WM_KILLFOCUS
                    if (h == _rootEdit) _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, false);
                    break;
                case WmPaint:
                {
                    // 先让 EDIT 正常绘制（文字/背景/滚动条），再压一条 1px 深色边。
                    // 为什么两处都做：主题的浅色边可能落在非客户区（WM_NCPAINT 负责），
                    // 也可能画在客户区最外圈（这里负责）——不实测分不清，两条都堵。
                    IntPtr result = Native.DefSubclassProc(h, m, w, l);
                    if (h != _rootEdit) PaintClientEdge(h);
                    return result;
                }
                case WmNcPaint:
                    // 只读 EDIT 更新滚动条时也会触发 WM_NCPAINT。整窗填色会擦掉已经绘制的正文。
                    // 由系统绘制滚动条，路径输入框没有原生边框。
                    return h == _detail ? Native.DefSubclassProc(h, m, w, l) : (IntPtr)1;
                case WmNcDestroy:
                    _ = Native.RemoveWindowSubclass(h, EditSubclassProcRef, id);
                    break;
            }

            return Native.DefSubclassProc(h, m, w, l);
        }

        /// <summary>在控件客户区最外圈压一条 1px 深色边（覆盖主题画的浅色 border）。</summary>
        private static void PadDetail()
        {
            int inset = P(10);
            if (!Native.GetClientRect(_detail, out var rc) || rc.right < inset * 2 || rc.bottom < inset * 2) return;
            rc.left = rc.top = inset;
            rc.right -= inset;
            rc.bottom -= inset;
            _ = Native.SendMessageRect(_detail, 0x00B4 /* EM_SETRECTNP */, IntPtr.Zero, ref rc);
        }

        private static void PaintClientEdge(IntPtr h)
        {
            IntPtr dc = Native.GetDC(h);
            if (dc == IntPtr.Zero)
            {
                return;
            }

            try
            {
                if (!Native.GetClientRect(h, out Native.RECT rc) || rc.right <= 2 || rc.bottom <= 2)
                {
                    return;
                }

                FillEdge(dc, 0, 0, rc.right, LineWidth);
                FillEdge(dc, 0, rc.bottom - LineWidth, rc.right, rc.bottom);
                FillEdge(dc, 0, 0, LineWidth, rc.bottom);
                FillEdge(dc, rc.right - LineWidth, 0, rc.right, rc.bottom);
            }
            finally
            {
                _ = Native.ReleaseDC(h, dc);
            }
        }

        private static void FillEdge(IntPtr dc, int left, int top, int right, int bottom)
        {
            var edge = new Native.RECT { left = left, top = top, right = right, bottom = bottom };
            _ = Native.FillRect(dc, ref edge, _brushLine);
        }

        /// <summary>
        /// 按钮的面色（WM_DRAWITEM 与 WM_NCPAINT 共用，保证两处同色）。
        /// </summary>
        private static int ButtonFaceColor(int ctlId, bool disabled, bool pressed, bool hover)
        {
            bool primary = IsPrimaryButton(ctlId);
            if (primary)
            {
                int action = _uninstall && ctlId == IdBtnInstall ? ColorDanger : ColorAccent;
                return disabled ? Blend(action, ColorBg, 0.55)
                    : pressed ? Blend(action, 0x000000, 0.12)
                    : hover ? Blend(action, ColorWhite, 0.10)
                    : action;
            }
            int baseColor = ctlId == IdBtnBrowse ? ColorSubtle
                : ctlId is IdBtnCancel or IdBtnClose or IdBtnOpenLog || (ctlId == IdLangButton && (_done || _uninstall))
                    ? ColorPanel : ColorField;
            return disabled ? Blend(baseColor, ColorBg, 0.5)
                : pressed ? Blend(baseColor, ColorAccent, 0.21)
                : hover ? Blend(baseColor, ColorAccent, 0.08)
                : baseColor;
        }

        private static bool IsPrimaryButton(int ctlId) =>
            ctlId is IdBtnInstall or IdBtnStart or IdBtnDone || (ctlId == IdBtnClose && _done && _exitCode != ExitOk);

        /// <summary>把 b 向 a 混色（t=0 得 a，t=1 得 b）；COLORREF 分通道算，别把三个字节一起算。</summary>
        private static int Blend(int a, int b, double t)
        {
            int r = (int)Math.Round((a & 0xFF) * (1 - t) + (b & 0xFF) * t);
            int g = (int)Math.Round(((a >> 8) & 0xFF) * (1 - t) + ((b >> 8) & 0xFF) * t);
            int bl = (int)Math.Round(((a >> 16) & 0xFF) * (1 - t) + ((b >> 16) & 0xFF) * t);
            return Math.Clamp(r, 0, 255) | (Math.Clamp(g, 0, 255) << 8) | (Math.Clamp(bl, 0, 255) << 16);
        }

        // ------------------------------------------------------------ 页面切换与结果

        private static void OnInstallClick()
        {
            // 幂等守卫：一次点击 = 一次安装。没有它时，重复触发（连点/消息重放/键盘重复）
            // 会起两个安装线程 → 两个 install.ps1 并发 → 互相占用文件 → 安装失败
            // （2026-11-05 370 实测：install-20261105-113434 成功、113437 同一时刻
            //  以"System.Private.CoreLib.dll 被占用"失败，并在 rollback 留下一份 300 MB 快照）。
            if (_installing || _installStarted)
            {
                SafeLog("install-click ignored: already started");
                return;
            }

            // 降级阻断的兜底：按钮已禁用，但键盘/消息重放仍可能把 BN_CLICKED 送进来。
            // 这里再拒一次，保证"判定为不可装"时一定不会真的去覆盖更高版本。
            if (PreviewMode) return;
            if (!_decision.CanInstall)
            {
                SafeLog("install-click rejected: downgrade-blocked");
                return;
            }

            // 此处一定能写：真实安装路径在 Run() 里已完成 UAC 提权，probeWritable 传 true
            string? invalid = ValidateInstallRoot(Text(_rootEdit), probeWritable: true, out string root);
            if (invalid is not null)
            {
                // 就地红字、不前进：不弹模态框，用户改完可直接再点"安装"
                _ = Native.SetWindowTextW(_error, invalid);
                FitErrorHeight(invalid);
                SafeLog("install-root rejected: " + invalid);
                return;
            }
            _ = Native.SetWindowTextW(_error, "");
            // Yes / No, warning icon, default No. Never start the script on a missing translation.
            if (!InstallerText.TryGet("setup.community.consent", out var warning) ||
                string.IsNullOrWhiteSpace(warning) ||
                Native.MessageBoxW(_hwnd, warning, InstallerText.T("setup.window.caption.install"), 0x134) != 6)
                return;

            _installRoot = root;
            _installStarted = true;
            _installing = true;
            SwapToInstallPage();
            SafeLog("install-root accepted: " + root);
            _onConfirm?.Invoke(root);
        }

        /// <summary>
        /// 切到进度页时的首帧状态行：安装 / 升级 / 修复三档各取一句**整句**模板。
        /// </summary>
        /// <remarks>
        /// <b>为什么不是"动词 + 固定后缀"</b>：旧实现是 <c>Verb() + " AOOSTARController…"</c>，中文读得通，
        /// 但 de/ru 的语序会把动词放到句尾或把宾语提前，拼接必然错（SDS §3.3 / 风险 R2）。
        /// 键按档位分开（不是把动词当参数塞进一个模板）：不同语言对"安装/升级/修复"的句式
        /// 可能整句都不同，参数化只会把语法差异藏进一个洞里。
        /// </remarks>
        private static string IdleStatusText() =>
            _decision.Kind switch
            {
                UpgradeKind.Upgrade => InstallerText.T("setup.page.install.status.upgrading"),
                UpgradeKind.Repair => InstallerText.T("setup.page.install.status.repairing"),
                _ => InstallerText.T("setup.page.install.status.installing"),
            };

        /// <summary>阶段打点推进时的状态行（整句模板，<c>{stage}</c> 由表里的阶段名填入）。</summary>
        /// <remarks>与 <see cref="IdleStatusText"/> 成对：同一档位、同一句式，只多一个阶段名洞。</remarks>
        private static string StageStatusText(string stage) =>
            _decision.Kind switch
            {
                UpgradeKind.Upgrade => InstallerText.T("setup.page.install.stage.upgrading", ("stage", stage)),
                UpgradeKind.Repair => InstallerText.T("setup.page.install.stage.repairing", ("stage", stage)),
                _ => InstallerText.T("setup.page.install.stage.installing", ("stage", stage)),
            };

        private static void FitErrorHeight(string message)
        {
            if (_metrics is not { } m) return;
            int needed = MeasureText(message, m.ContentW, _fontSmall);
            if (!m.EnsureErrorHeight(needed)) return;
            ResizeInPlace(m);
            Reposition(m);
            _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, true);
        }

        /// <summary>语言槽位的初值：已载入的表优先，其次系统 UI 语言。</summary>
        /// <remarks>
        /// <b>为什么不能只看系统 UI 语言</b>（G2 审核 B4）：Main 里已按
        /// HKLM\SOFTWARE\AOOSTARController\InstallLanguage 载入了表，按钮却按系统语言显示别的项——
        /// 用户看到"简体中文"选中、界面却是英文；一旦他在别的字段上点一下触发落盘，
        /// 还会把 <c>en</c> 写回 HKLM，偏好被静默改掉。表是真相，按钮必须跟表走。
        /// </remarks>
        private static int DefaultLanguageIndex()
        {
            for (int i = 0; i < Languages.Length; i++)
            {
                if (string.Equals(Languages[i].Code, InstallerText.CurrentLang, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            string code = MapCultureToLanguage(CultureInfo.CurrentUICulture.Name);
            for (int i = 0; i < Languages.Length; i++)
            {
                if (string.Equals(Languages[i].Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return 2; // en
        }

        private static string SelectedLanguage()
            => _langIndex >= 0 && _langIndex < Languages.Length ? Languages[_langIndex].Code : "en";

        private static string LanguageButtonText()
            => Languages[_langIndex].Label + "  \u25BE";

        /// <summary>机型下拉按钮文案（与语言同一形态：Label + ▾）。</summary>
        private static string MachineButtonText()
            => _machineModels[_modelIndex].Label + "  \u25BE";

        /// <summary>CPU 下拉按钮文案（首项 Label =「自动/未指定」）。</summary>
        private static string CpuButtonText()
            => _cpuItems[_cpuIndex].Label + "  \u25BE";

        /// <summary>按 code 找下拉项索引（CLI 预选用）；找不到回 0（首项 = 缺省）。</summary>
        /// <remarks>
        /// 上游归一化（NormalizeMachineProfileArgs 成对裁决）已保证 code 合法，
        /// 兜底回 0 只是防"表改了、校验没跟上"时静默越界——越界会把 CreateWindowExW 的文案读崩。
        /// </remarks>
        private static int IndexOfCode((string Code, string Label)[] items, string code)
        {
            for (int i = 0; i < items.Length; i++)
            {
                if (string.Equals(items[i].Code, code, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return 0;
        }

        /// <summary>当前选中的机型 code（安装命令行与 machine-profile 日志用；越界兜底回缺省）。</summary>
        internal static string SelectedMachineModel()
            => _modelIndex >= 0 && _modelIndex < _machineModels.Length ? _machineModels[_modelIndex].Code : "auto";

        /// <summary>
        /// CPU token：UI 不再提供选择，只回传 CLI 显式给出的值（空串 = 让服务端按硬件检测）。
        /// </summary>
        internal static string SelectedCpuModel() => _cliCpuModel;

        /// <summary>用户是否勾了「开机时自动启动」（默认不勾）。</summary>
        internal static bool AutoStartRequested()
            => _chkAutoStart != IntPtr.Zero
                && Native.SendMessageW(_chkAutoStart, BmGetCheck, IntPtr.Zero, IntPtr.Zero) == (IntPtr)BstChecked;

        /// <summary>
        /// 把安装时选择的语言落盘，供主程序（M11）读取。
        /// 为什么写 HKLM 而不是 M11 的 %LocalAppData%\ui-settings.json：安装器是提权进程，
        /// 若是"其他管理员账号"提权，CurrentUser 的 LocalAppData 会落到那个账号下，用户自己
        /// 反而读不到。机器级键是"安装者选的默认值"，用户级 ui-settings 之后覆盖它——两层语义分开。
        /// 写失败不影响安装结论（语言只是偏好）。
        /// </summary>
        /// <remarks>
        /// <b>机型/CPU（M14）刻意不在这里落盘</b>：它们经 install.cmd 转给 install.ps1 写 HKLM
        /// （见 <see cref="InstallCommandLine"/> 的追加段）。Setup 若再写一份就是双真相源——
        /// 两条写入路径时机不同（脚本中途回滚时 Setup 侧不回滚），读侧无法判断哪份可信。
        /// </remarks>
        private static void PersistInstallLanguage()
        {
            // 写入的是"UI 能用的语言"，不是安装器下拉里那一个（M11-G G3）：
            // 主程序暂未提供法语和西班牙语，这两项使用英文。
            string selected = SelectedLanguage();
            string lang = InstallLanguageMap.ToUiLanguage(selected);
            SafeLog("install-language=" + selected + " ui=" + lang);
            try
            {
                using RegistryKey key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\AOOSTARController");
                // 两个值各有读者：InstallLanguage 给主程序 UI（必须是它能识别的值），
                // SetupLanguage 给安装器自己下次启动（原选择，含 fr/ru/es/ja）。
                key.SetValue("InstallLanguage", lang, RegistryValueKind.String);
                key.SetValue("SetupLanguage", selected, RegistryValueKind.String);
                SafeLog("install-language persisted at HKLM\\SOFTWARE\\AOOSTARController");
            }
            catch (Exception ex)
            {
                SafeLog("install-language persist failed: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        /// <summary>
        /// 选中语言后立刻换表并重绘（M11-G G2a）。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>失败要保留旧表</b>：<see cref="InstallerText.Load"/> 在资源缺失/JSON 坏掉时
        /// 只降级 chrome、不清空已载入的表；这里把 <c>LastLoadError</c> 当判据——失败就不重绘，
        /// 界面继续用上一种语言（并写日志），而不是让整屏变成 ⟦key⟧。
        /// </para>
        /// <para>
        /// <b>不在这里落盘</b>：见 OnDone 的注释——升级路径的旧版卸载会清掉
        /// <c>HKLM\SOFTWARE\AOOSTARController</c>，早写等于白写；落盘统一放在结束点。
        /// </para>
        /// </remarks>
        private static void SwitchLanguage(string code)
        {
            if (string.Equals(code, InstallerText.CurrentLang, StringComparison.OrdinalIgnoreCase))
            {
                return; // 选回原语言：不重绘，避免无谓的窗口抖动
            }

            InstallerText.Load(code);
            if (InstallerText.LastLoadError is not null)
            {
                _langIndex = DefaultLanguageIndex();
                SafeLog("language switch failed lang=" + code + " err=" + InstallerText.LastLoadError);
                return;
            }

            SafeLog("language switched to " + InstallerText.CurrentLang);
            Relocalize();
        }

        /// <summary>下拉弹窗的行高（物理像素）——三个字段共用同一几何（M14 通用化）。</summary>
        private static int DropItemHeight() => _lineBody + P(8);

        /// <summary>关掉下拉弹窗（安装开始 / 完成后归位时用）；未打开则什么都不做。</summary>
        private static void CloseDropPopupIfOpen()
        {
            if (_dropPopup == IntPtr.Zero)
            {
                return;
            }

            _ = Native.DestroyWindow(_dropPopup);
            _dropPopup = IntPtr.Zero;
            _ = Native.SetFocus(_hwnd);
        }

        /// <summary>字段 → 项表（弹窗打开时记进 _activeItems，此后绘制/命中只读 _activeItems）。</summary>
        /// <remarks>CPU 字段取 <see cref="_cpuItems"/> 的**当前引用**：级联重灌后打开弹窗看到的就是新清单。</remarks>
        private static (string Code, string Label)[] ItemsFor(DropField field) => field switch
        {
            DropField.Model => _machineModels,
            DropField.Cpu => _cpuItems,
            _ => Languages,
        };

        /// <summary>弹窗当前服务字段的选中索引——读与写都按 <see cref="_activeField"/> 路由。</summary>
        /// <remarks>
        /// 三个字段各持索引（<see cref="_langIndex"/>/<see cref="_modelIndex"/>/<see cref="_cpuIndex"/>），
        /// 弹窗过程对"当前是哪个字段"无感：它只碰这一对存取器。
        /// </remarks>
        private static int ActiveIndex
        {
            get => _activeField switch
            {
                DropField.Model => _modelIndex,
                DropField.Cpu => _cpuIndex,
                _ => _langIndex,
            };
            set
            {
                switch (_activeField)
                {
                    case DropField.Model: _modelIndex = value; break;
                    case DropField.Cpu: _cpuIndex = value; break;
                    default: _langIndex = value; break;
                }
            }
        }

        /// <summary>
        /// 打开/关闭指定字段的下拉弹窗（原 ToggleLanguagePopup，M14 按 v1.0 §5.1 通用化）。
        /// </summary>
        /// <remarks>
        /// 打开时把字段与项表记进 <see cref="_activeField"/>/<see cref="_activeItems"/>：
        /// 弹窗过程（<see cref="DropPopupProc"/>）为三个字段共用，它必须从这两处读"现在在服务谁"。
        /// <b>单实例</b>：已开着就先关——即使再次点击来自另一个字段（点别的按钮会先让弹窗失活销毁，
        /// 这里只是消息重放时的兜底）。
        /// </remarks>
        private static void TogglePopup(DropField field, IntPtr button)
        {
            if (_dropPopup != IntPtr.Zero)
            {
                _ = Native.DestroyWindow(_dropPopup);
                return;
            }
            _activeField = field;
            _activeItems = ItemsFor(field);
            if (!Native.GetWindowRect(button, out Native.RECT br))
            {
                return;
            }
            int itemH = DropItemHeight();
            int h = DropRows * itemH + 2 * P(5);
            _dropFocus = ActiveIndex;
            _dropStart = SetupLayout.PopupStart(0, _dropFocus, _activeItems.Length);
            _typed = "";
            _wheelDelta = 0;
            _dropDragging = false;
            int w = br.right - br.left;
            _hoverDropRow = -1;
            // WS_POPUP 的最高位在 int 里是负数，必须 unchecked；parent 设主窗口 → 主窗口销毁时连带销毁
            int y = br.bottom;
            var info = new Native.MONITORINFO { size = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfoW(Native.MonitorFromWindow(button, 2 /* MONITOR_DEFAULTTONEAREST */), ref info))
                y = SetupLayout.PopupTop(br.top, br.bottom, h, info.work.top, info.work.bottom);
            _dropPopup = Native.CreateWindowExW(WsExToolWindow, LangPopupClass, "",
                unchecked((int)0x80000000), br.left, y, w, h,
                _hwnd, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
            if (_dropPopup == IntPtr.Zero)
            {
                SafeLog("drop-popup create failed: " + Marshal.GetLastWin32Error());
                return;
            }
            _ = Native.ShowWindow(_dropPopup, SwShow);
            _ = Native.SetFocus(_dropPopup);
        }

        private static void PaintDropPopup(IntPtr h)
        {
            IntPtr dc = Native.BeginPaint(h, out Native.PAINTSTRUCT ps);
            IntPtr oldFont = Native.SelectObject(dc, _fontSmall);
            try
            {
                if (!Native.GetClientRect(h, out Native.RECT rc))
                {
                    return;
                }
                _ = Native.FillRect(dc, ref rc, _brushField);
                int itemH = DropItemHeight();
                int selected = ActiveIndex;
                if (Scrollable)
                {
                    int height = DropRows * itemH;
                    int y = P(5) + height * _dropStart / _activeItems.Length;
                    var thumb = new Native.RECT { left = rc.right - P(10), right = rc.right - P(5),
                        top = y, bottom = y + height * DropRows / _activeItems.Length };
                    _ = Native.FillRect(dc, ref thumb, _brushAccent);
                }
                for (int offset = 0; offset < DropRows; offset++)
                {
                    int i = offset + _dropStart;
                    var row = new Native.RECT
                    {
                        left = 0,
                        top = P(5) + offset * itemH,
                        right = rc.right - (Scrollable ? P(14) : 0),
                        bottom = P(5) + (offset + 1) * itemH,
                    };
                    // 置灰行不做悬停高亮（M14.1 SDS §4）：高亮暗示"可点"，与灰字自相矛盾。
                    if (((i == _hoverDropRow || i == _dropFocus) && DropRowEnabled(i)) || i == selected)
                    {
                        IntPtr b = Native.CreateSolidBrush(
                            i == selected ? Blend(ColorField, ColorAccent, 0.22) : ColorLine);
                        _ = Native.FillRect(dc, ref row, b);
                        _ = Native.DeleteObject(b);
                    }
                    var tr = new Native.RECT
                    {
                        left = row.left + P(12),
                        top = row.top,
                        right = row.right - P(8),
                        bottom = row.bottom,
                    };
                    _ = Native.SetBkMode(dc, Transparent);
                    // 置灰行灰字（M14.1 SDS §4）；选中行仍用 Accent——CLI 成对预选允许指向
                    // 清单内但置灰的 CPU（合法性=成员资格，见 NormalizeMachineProfileArgs），
                    // 这种边缘态保持"当前选中"的视觉优先。
                    _ = Native.SetTextColor(dc,
                        i == selected ? ColorAccent
                        : DropRowEnabled(i) ? ColorBody
                        : ColorDisabled);
                    _ = Native.DrawTextW(dc, _activeItems[i].Label, _activeItems[i].Label.Length, ref tr,
                        DtLeft | DtVcenter | DtSingleLine | DtNoPrefix);
                }
                // 弹窗没有系统边框，自己描 1px（否则与背后的客户区糊在一起）
                var frame = new Native.RECT { left = 0, top = 0, right = rc.right, bottom = rc.bottom };
                IntPtr fb = Native.CreateSolidBrush(ColorLine);
                _ = Native.FrameRect(dc, ref frame, fb);
                _ = Native.DeleteObject(fb);
            }
            finally
            {
                _ = Native.SelectObject(dc, oldFont);
                _ = Native.EndPaint(h, ref ps);
            }
        }

        private static int DropRowAt(IntPtr l)
        {
            return SetupLayout.PopupHit(unchecked((short)((long)l >> 16)) - P(5),
                DropItemHeight(), _dropStart, _activeItems.Length);
        }

        private static void ScrollDrop(IntPtr h, int start)
        {
            _dropStart = SetupLayout.PopupStart(start, -1, _activeItems.Length);
            _hoverDropRow = -1;
            _ = Native.InvalidateRect(h, IntPtr.Zero, false);
        }

        private static void DragDropBar(IntPtr h, IntPtr l)
        {
            int y = unchecked((short)((long)l >> 16)) - P(5);
            ScrollDrop(h, (int)Math.Round((double)y * _activeItems.Length / (DropRows * DropItemHeight()) - DropRows / 2.0));
        }

        private static void FocusDrop(IntPtr h, int row)
        {
            if (row < 0 || row >= _activeItems.Length || !DropRowEnabled(row)) return;
            _dropFocus = row;
            ScrollDrop(h, SetupLayout.PopupStart(_dropStart, row, _activeItems.Length));
        }

        /// <summary>
        /// 把弹窗里的选中结果同步回<b>该字段自己的按钮</b>（M14 v1.1 修订 5）。
        /// </summary>
        /// <remarks>
        /// 旧实现硬编码 <c>SetWindowTextW(_langButton, …)</c>；通用化后弹窗可能服务三个字段中的任何一个，
        /// 不按 <see cref="_activeField"/> 路由按钮句柄与文案函数，CPU 下拉里按 ↑↓ 就会改语言按钮的文字
        /// ——索引写对了、回显写错了窗口，两者必须成对路由。
        /// 级联触发点（M14.1 SDS §3/§4）：机型字段的选中一变，CPU 清单立即按新机型重灌。
        /// 放在回显的汇合点而不是点击/键盘分支里——那两条路径共三处调用，漏改一处就会出现
        /// "键盘换机型后 CPU 清单还是旧的"。语言字段不经此触发（只判 Model）。
        /// </remarks>
        private static void SyncDropSelection()
        {
            if (_activeField == DropField.Model)
            {
                RebuildCpuItems();
            }
            else if (_activeField == DropField.Language)
            {
                SwitchLanguage(SelectedLanguage());
            }
            IntPtr button = _activeField switch
            {
                DropField.Model => _modelButton,
                DropField.Cpu => _cpuButton,
                _ => _langButton,
            };
            string text = _activeField switch
            {
                DropField.Model => MachineButtonText(),
                DropField.Cpu => CpuButtonText(),
                _ => LanguageButtonText(),
            };
            if (button != IntPtr.Zero) { _ = Native.SetWindowTextW(button, text); }
            _ = Native.InvalidateRect(button, IntPtr.Zero, false);
            if (_dropPopup != IntPtr.Zero)
            {
                _ = Native.InvalidateRect(_dropPopup, IntPtr.Zero, false);
            }
        }

        /// <summary>
        /// 按当前机型重灌 CPU 下拉（M14.1 SDS §3 级联）。
        /// </summary>
        /// <remarks>
        /// 清单 = <see cref="MachineCatalog.CpusFor"/>(选中机型)（含末位 other；auto = 全集聚合）。
        /// 已选 CPU 不在新清单里 → 回退未指定并留 machine-cpu-reset 日志：绝不静默保留一个
        /// 不属于该机型的 CPU——那等于按错误硬件口径下发参数。只在弹窗交互路径（SyncDropSelection）
        /// 与创建控件两处触发，CPU 按钮此时必然已建成。重灌只换 <see cref="_cpuItems"/> 与 CPU 按钮文案，
        /// 语言下拉不受影响（字段路由已隔离）。
        /// </remarks>
        private static void RebuildCpuItems()
        {
            string previous = SelectedCpuModel();
            _cpuItems = BuildCpuItems(MachineModelTokens.FromToken(SelectedMachineModel()));
            // IndexOfCode 找不到回 0（首项 code 是空串，不可能与 previous 撞）：
            // previous 非空却落到 0，即"旧 CPU 不在新机型清单"→ 回退未指定。
            _cpuIndex = IndexOfCode(_cpuItems, previous);
            if (previous.Length > 0 && _cpuIndex == 0)
            {
                _cliCpuModel = "";
                SafeLog("machine-cpu-reset=" + previous);
            }
            if (_cpuButton != IntPtr.Zero)
            {
                _ = Native.SetWindowTextW(_cpuButton, CpuButtonText());
                _ = Native.InvalidateRect(_cpuButton, IntPtr.Zero, false);
            }

            // 机型选「自动」时 CPU 一并置灰：自动档下 CPU 清单是全集，手选等于给自动识别塞例外，
            // 而 install.ps1 收到「auto 机型 + 具体 CPU」只会更难解释。置灰而不是隐藏——
            // 用户能看到"这里有一步，但这一档轮不到我选"（2026-11-27 决策项收口）。
            if (_cpuButton != IntPtr.Zero)
            {
                _ = Native.EnableWindow(
                    _cpuButton,
                    !string.Equals(SelectedMachineModel(), "auto", StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// 弹窗某行是否可选（M14.1 SDS §4 置灰）：仅 CPU 字段按目录判——未指定首项与 other 恒可选，
        /// 其余按 <see cref="MachineCpu.FitState"/>（Unavailable → 不可选）。语言/机型字段恒可选。
        /// </summary>
        private static bool DropRowEnabled(int row)
        {
            if (_activeField != DropField.Cpu || row < 0 || row >= _activeItems.Length)
            {
                return true;
            }
            string code = _activeItems[row].Code;
            if (code.Length == 0 || code == MachineCatalog.TokenOther)
            {
                return true;
            }
            return MachineCatalog.TryGetCpu(MachineModelTokens.FromToken(SelectedMachineModel()), code, out var cpu)
                && cpu.FitState == CpuFitState.Available;
        }

        /// <summary>从 <paramref name="from"/> 沿 <paramref name="direction"/> 找下一个可选行（置灰行跳过）；没有返回 -1。</summary>
        /// <remarks>
        /// 键盘"跳过"而不是"把置灰行当墙"：auto 模式下灰字占绝大多数，当墙会让键盘永远
        /// 到不了可选的 hx370/other；跳过与 WPF 对 IsEnabled=false 的方向键导航同语义，
        /// 且从不把索引写到置灰行上（SDS §4"键盘选中忽略"）。
        /// </remarks>
        private static int NextEnabledRow(int from, int direction)
        {
            for (int i = from + direction; i >= 0 && i < _activeItems.Length; i += direction)
            {
                if (DropRowEnabled(i))
                {
                    return i;
                }
            }
            return -1;
        }

        private static IntPtr DropPopupProc(IntPtr h, uint m, IntPtr w, IntPtr l)
        {
            switch (m)
            {
                case WmPaint:
                    PaintDropPopup(h);
                    return IntPtr.Zero;

                case 0x020A: // WM_MOUSEWHEEL
                    _wheelDelta += unchecked((short)((long)w >> 16));
                    ScrollDrop(h, _dropStart - 3 * (_wheelDelta / 120));
                    _wheelDelta %= 120;
                    return IntPtr.Zero;

                case 0x0202: // WM_LBUTTONUP
                    if (_dropDragging) _ = Native.ReleaseCapture();
                    _dropDragging = false;
                    return IntPtr.Zero;
                case 0x0215: // WM_CAPTURECHANGED
                    _dropDragging = false;
                    return IntPtr.Zero;

                case WmMouseMove:
                {
                    if (_dropDragging) { DragDropBar(h, l); return IntPtr.Zero; }
                    int row = DropRowAt(l);
                    if (row != _hoverDropRow)
                    {
                        _hoverDropRow = row;
                        _ = Native.InvalidateRect(h, IntPtr.Zero, false);
                    }
                    var tme = new Native.TRACKMOUSEEVENT
                    {
                        cbSize = Marshal.SizeOf<Native.TRACKMOUSEEVENT>(),
                        dwFlags = TmeLeave,
                        hwndTrack = h,
                    };
                    _ = Native.TrackMouseEvent(ref tme);
                    return IntPtr.Zero;
                }

                case WmMouseLeave:
                    if (_hoverDropRow != -1)
                    {
                        _hoverDropRow = -1;
                        _ = Native.InvalidateRect(h, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;

                case WmLButtonDown:
                {
                    if (Scrollable && Native.GetClientRect(h, out var box) && unchecked((short)(long)l) >= box.right - P(14))
                    {
                        _dropDragging = true;
                        _ = Native.SetCapture(h);
                        DragDropBar(h, l);
                        return IntPtr.Zero;
                    }
                    int row = DropRowAt(l);
                    // 置灰行点击忽略（不写索引，M14.1 SDS §4）：弹窗仍关闭，与"点了外面"同一落点。
                    if (row >= 0 && DropRowEnabled(row))
                    {
                        ActiveIndex = row;
                        SyncDropSelection();
                    }
                    _ = Native.DestroyWindow(h);
                    return IntPtr.Zero;
                }

                case WmKeyDown:
                {
                    int vk = (int)(long)w;
                    if (vk == VkEscape || vk == VkReturn)
                    {
                        if (vk == VkReturn && DropRowEnabled(_dropFocus))
                        {
                            ActiveIndex = _dropFocus;
                            SyncDropSelection();
                        }
                        _ = Native.DestroyWindow(h);
                    }
                    else
                    {
                        FocusDrop(h, vk switch
                        {
                            VkUp => NextEnabledRow(_dropFocus, -1),
                            VkDown => NextEnabledRow(_dropFocus, +1),
                            0x24 => NextEnabledRow(-1, 1), // Home
                            0x23 => NextEnabledRow(_activeItems.Length, -1), // End
                            0x21 => Math.Max(0, _dropFocus - DropRows),
                            0x22 => Math.Min(_activeItems.Length - 1, _dropFocus + DropRows),
                            _ => -1
                        });
                    }
                    return IntPtr.Zero;
                }

                case 0x0102 when _activeField == DropField.Model: // WM_CHAR
                {
                    var now = Environment.TickCount64;
                    char c = (char)(long)w;
                    if (now - _typedAt > 1200) _typed = "";
                    _typedAt = now;
                    if (c == '\b' && _typed.Length > 0) _typed = _typed[..^1];
                    else if (!char.IsControl(c) && _typed.Length < 48) _typed += c;
                    else return IntPtr.Zero;
                    var match = Array.FindIndex(_activeItems, item =>
                        item.Label.StartsWith(_typed, StringComparison.OrdinalIgnoreCase));
                    if (match < 0)
                        match = Array.FindIndex(_activeItems, item =>
                            MachineCatalog.TryGetMachine(item.Code, out var machine) && machine.Matches(_typed));
                    FocusDrop(h, match);
                    return IntPtr.Zero;
                }

                case WmActivate:
                    // 点到别处就收起（SW_SHOW 会激活弹窗，失活即"点了外面"）
                    if ((int)(long)w == WaInactive)
                    {
                        _ = Native.DestroyWindow(h);
                    }
                    return IntPtr.Zero;

                case WmDestroy:
                    _dropPopup = IntPtr.Zero;
                    return IntPtr.Zero;
            }
            return Native.DefWindowProcW(h, m, w, l);
        }

        private static void OnBrowse()
        {
            string? picked = FolderPicker.Pick(_hwnd, Text(_rootEdit).Trim());
            if (picked is null)
            {
                return; // 用户取消选择：保留原值，也不刷错误行
            }
            _ = Native.SetWindowTextW(_rootEdit, picked);
            _ = Native.SetWindowTextW(_error, "");
        }

        /// <summary>
        /// 切语言后的一次性重绘入口（M11-G G2a）：换表 → 重算文案 → 重排 → 重新上屏。
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>只做三件事</b>：文案、下拉项标签、布局。不碰工作线程、输出队列、进程与进度百分比——
        /// 安装进行中切语言是允许的（用户可能在装错语言的版本里等十几分钟），
        /// 但进度只能由 <see cref="ApplyStage"/> 推进，重绘不能把阶段行刷回"正在安装 AOOSTARController…"。
        /// 这就是 <see cref="_lastStageKey"/> 存在的理由：重绘时按它重新取词。
        /// </para>
        /// <para>
        /// <b>顺序是"先重排、后上屏"</b>：英文比中文长，提示行/窗口高度都会变；先按旧槽位写文字，
        /// 长的那一行会被 STATIC 裁掉最后一行 descender（V0.03 修过的老问题）。
        /// </para>
        /// <para>
        /// <b>探针/无窗口形态直接返回</b>：<c>--probe-uninstall</c> 与 dry-run 不建窗口，
        /// 也没有 <c>InstallerText.Load</c>（SDS §2.2 第 3 条），重绘无处可落。
        /// </para>
        /// </remarks>
        private static void Relocalize()
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            // 下拉项标签（首项「自动」/「自动/未指定」是建控件时取好的词）：重建但保留用户选择。
            string machine = SelectedMachineModel();
            string cpu = _uninstall ? "" : SelectedCpuModel();
            _machineModels = BuildMachineModels();
            _modelIndex = Math.Max(0, IndexOfCode(_machineModels, machine));
            if (!_uninstall)
            {
                _cpuItems = BuildCpuItems(MachineModelTokens.FromToken(SelectedMachineModel()));
                _cpuIndex = Math.Max(0, IndexOfCode(_cpuItems, cpu));
                // 升级/修复/阻断的提示整句含译文，重算一次；高度随后由 ComputeLayout 实测。
                _hintForLayout = UpgradePlan.Hint(_decision, HintText);
                _hintDanger = !_decision.CanInstall;
            }

            RefreshLayout();
            ApplyTexts();
            // Repaint the entire previous card footprint and every owner-drawn child.
            // A language change may shrink the card, move the footer or change only the text.
            const uint invalidate = 0x0001, erase = 0x0004, children = 0x0080, now = 0x0100, frame = 0x0400;
            _ = Native.RedrawWindow(_hwnd, IntPtr.Zero, IntPtr.Zero, invalidate | erase | children | now | frame);
        }

        /// <summary>按新文案重设所有可见文字（不含脚本原始输出区）。</summary>
        private static void ApplyTexts()
        {
            _ = Native.SetWindowTextW(_hwnd, TitleText());
            _ = Native.SetWindowTextW(_headerClose, InstallerText.T("setup.button.close"));
            _ = Native.SetWindowTextW(_status, StateStatusText());

            if (_uninstall)
            {
                _ = Native.SetWindowTextW(_summary, _done && _exitCode == ExitOk ?
                    InstallerText.T("setup.page.done.root", ("root", _installRoot)) : UninstallSummary());
                if (_done && _exitCode != ExitOk)
                {
                    _ = Native.SetWindowTextW(_detail, BuildUninstallFailureDetail());
                }
                _ = Native.SetWindowTextW(_chkKeepData, KeepDataText);
                _ = Native.SetWindowTextW(_btnInstall, InstallerText.T("setup.button.uninstall"));
                _ = Native.SetWindowTextW(_btnCancel, InstallerText.T("setup.button.cancel"));
                _ = Native.SetWindowTextW(_btnOpenLog, InstallerText.T("setup.button.open-log"));
                _ = Native.SetWindowTextW(_btnDone, InstallerText.T("setup.button.done"));
                return;
            }

            _ = Native.SetWindowTextW(_pathLabel, InstallerText.T("setup.page.install.field.root"));
            _ = Native.SetWindowTextW(_langLabel, InstallerText.T("setup.page.install.field.language"));
            _ = Native.SetWindowTextW(_profileLabel, InstallerText.T("setup.page.install.field.model"));
            _ = Native.SetWindowTextW(_langButton, LanguageButtonText());
            _ = Native.SetWindowTextW(_modelButton, MachineButtonText());
            if (_cpuButton != IntPtr.Zero) { _ = Native.SetWindowTextW(_cpuButton, CpuButtonText()); }
            _ = Native.SetWindowTextW(_btnBrowse, InstallerText.T("setup.button.browse"));
            _ = Native.SetWindowTextW(_hint, _hintForLayout);
            _ = Native.SetWindowTextW(_chk, InstallerText.T("setup.page.install.option.shortcut"));
            _ = Native.SetWindowTextW(_chkAutoStart, InstallerText.T("setup.page.install.option.autostart"));
            _ = Native.SetWindowTextW(_btnCancel, InstallerText.T("setup.button.cancel"));
            _ = Native.SetWindowTextW(_btnStart, InstallerText.T("setup.button.launch"));
            _ = Native.SetWindowTextW(_btnOpenLog, InstallerText.T("setup.button.open-log"));
            _ = Native.SetWindowTextW(_btnClose, InstallerText.T("setup.button.close"));
            _ = Native.SetWindowTextW(_btnBibi, InstallerText.T("setup.button.bibi"));
            _ = Native.SetWindowTextW(_btnInstall, _decision.Kind == UpgradeKind.Fresh
                ? InstallerText.T("setup.button.install")
                : UpgradePlan.PrimaryButton(_decision));

            // 错误行是"针对当前输入"的校验结论：有字就按新语言重跑同一条校验，
            // 而不是留在旧语言里（切完语言红字还是中文比不显示更让人困惑）。
            if (Text(_error).Trim().Length > 0)
            {
                string? invalid = ValidateInstallRoot(Text(_rootEdit), probeWritable: true, out _);
                _ = Native.SetWindowTextW(_error, invalid ?? "");
                if (invalid is not null) FitErrorHeight(invalid);
            }

            // 完成/失败页的结论文本按新语言重渲染（脚本原文区 _detail 的尾巴保持原样，
            // 只有我们自己写的那几行会变——那是"结论"，属于界面文案）。
            if (_done)
            {
                _ = Native.SetWindowTextW(_detail, _exitCode == ExitOk ? BuildSuccessDetail() : BuildFailureDetail());
            }
        }

        /// <summary>当前状态下状态行应显示什么（重绘入口与页面切换共用同一判据）。</summary>
        private static string StateStatusText()
        {
            if (_installing)
            {
                if (_lastStageKey.Length == 0)
                {
                    return _uninstall ? UninstallStageFallback : IdleStatusText();
                }

                return _uninstall
                    ? UninstallStagePhrase(_lastStageKey)
                    : StageStatusText(InstallerText.T(_lastStageLabelKey));
            }

            if (_done)
            {
                if (_exitCode == ExitOk)
                {
                    return _uninstall
                        ? InstallerText.T("setup.page.uninstall.done.ok")
                        : UpgradePlan.CompletionTitle(_decision);
                }

                return _uninstall
                    ? InstallerText.T("setup.page.uninstall.done.failed")
                    : InstallerText.T("setup.fail.title.with-code",
                        ("title", InstallerText.T("setup.fail.title")), ("code", _exitCode));
            }

            return _uninstall ? UninstallTitle : UpgradePlan.WindowTitle(_decision);
        }

        /// <summary>完成页正文（结论/位置/说明/迁移）：切语言后可重算，不含副作用。</summary>
        private static string BuildSuccessDetail()
        {
            string extra = "";
            string? reported = ParseRoot(_pendingOutput);
            if (reported is not null && !string.Equals(reported, _installRoot, StringComparison.OrdinalIgnoreCase))
            {
                extra = Environment.NewLine + InstallerText.T("setup.page.done.root-mismatch", ("reported", reported));
            }

            string launched = _uiLaunched
                ? Environment.NewLine + InstallerText.T("setup.page.done.auto-launched")
                : "";

            return UpgradePlan.CompletionLead(_decision) + Environment.NewLine +
                   InstallerText.T("setup.page.done.root", ("root", _installRoot)) + Environment.NewLine +
                   UpgradePlan.CompletionNote(_decision) +
                   (_decision.IsInstalled && _decision.Installed.Root.Length > 0
                    && !string.Equals(_decision.Installed.Root, _installRoot, StringComparison.OrdinalIgnoreCase)
                       ? Environment.NewLine + InstallerText.T("setup.page.done.migrated", ("root", _decision.Installed.Root))
                       : "") +
                   extra + launched;
        }

        private static string BuildFailureDetail() => FailureDetail(_logPath);

        private static string BuildUninstallFailureDetail() =>
            FailureDetail(_uninstallLogPath.Length > 0 ? _uninstallLogPath : _logPath);

        // 首屏直接给出本地化结论和日志位置，原始错误保留在可滚动、可复制的下方。
        private static string FailureDetail(string log)
        {
            string reason = FailureKeyText(_pendingOutput) ?? InstallerText.T("setup.fail.key.generic");
            string location = InstallerText.T("setup.page.done.log", ("log", log));
            return reason + Environment.NewLine + location + Environment.NewLine + Environment.NewLine +
                   TailOf(_pendingOutput, 900);
        }

        /// <summary>切语言或显示结果时原位重排，保留用户的窗口位置。</summary>
        private static void RefreshLayout()
        {
            Metrics m = ComputeLayout();
            _metrics = m;
            ResizeInPlace(m);
            Reposition(m);
        }

        private static void ResizeInPlace(Metrics m)
        {
            _ = Native.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0,
                m.ClientW, m.ClientH,
                SwpNoZOrder | SwpNoActivate | SwpNoMove);
        }

        /// <summary>把每个控件移到新布局算出的位置（几何与 CreateControls 同源，避免两套坐标漂移）。</summary>
        private static void Reposition(Metrics m)
        {
            int contentW = m.ContentW;

            static void Move(IntPtr h, int x, int y, int w, int hgt)
            {
                if (h != IntPtr.Zero)
                {
                    _ = Native.SetWindowPos(h, IntPtr.Zero, x, y, w, hgt, SwpNoZOrder | SwpNoActivate);
                }
            }

            Move(_status, m.TitleX, m.TitleY, m.TitleW, m.TitleH);
            Move(_versionLabel, m.VersionX, m.VersionY, m.VersionW, m.VersionH);
            Move(_headerClose, m.CloseX, m.CloseY, m.CloseSize, m.CloseSize);
            Move(_detail, m.ContentX, m.DetailY, contentW, m.DetailH);
            PadDetail();

            if (_uninstall)
            {
                int summaryY = _done && _exitCode == ExitOk ? (m.CardTop + m.CardBottom - ConfirmSummaryH) / 2 : m.DetailY;
                Move(_summary, m.ContentX, summaryY, contentW, ConfirmSummaryH);
                Move(_chkKeepData, m.ContentX, ConfirmChkY(m), contentW, m.ChkH);
                Move(_btnInstall, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH);
                Move(_btnCancel, m.SecondaryX, m.BtnY, m.SecondaryW, m.BtnH);
                Move(_btnOpenLog, m.OpenLogX, m.BtnY, m.SecondaryW, m.BtnH);
                Move(_btnDone, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH);
                return;
            }

            Move(_pathLabel, m.ContentX, m.LabelY, contentW, m.LabelH);
            Move(_langLabel, m.LangLabelX, m.ProfileLabelY, m.LangLabelW, m.LabelH);
            // 2026-12-03：完成页切语言走 Relocalize → Reposition，不能把语言按钮搬回
            // 安装位置页右上角（否则按钮行空、按钮跑到空区）。完成页与卸载完成页同口径。
            if (_done)
                Move(_langButton, m.LangRowButtonX, m.BtnY, m.FooterLanguageWidth, m.BtnH);
            else
                Move(_langButton, m.LangButtonX, m.ProfileY, m.LangButtonW, m.ProfileH);
            Move(_profileLabel, m.ProfileLabelX, m.ProfileLabelY, m.ProfileLabelW, m.LabelH);
            Move(_modelButton, m.ModelButtonX, m.ProfileY, m.ModelButtonW, m.ProfileH);
            int pathEditH2 = P(PathEditLogicalHeight);
            Move(_rootEdit, m.ContentX + P(2), m.EditY + (m.EditH - pathEditH2) / 2, m.BrowseX - m.ContentX - P(10) - 2 * P(2), pathEditH2);
            Move(_btnBrowse, m.BrowseX, m.EditY, m.BrowseW, m.EditH);
            Move(_hint, m.ContentX, m.HintY, contentW, m.HintH);
            Move(_error, m.ContentX, m.ErrY, contentW, m.ErrH);
            Move(_chk, m.ContentX, m.ChkY, contentW, m.ChkH);
            Move(_chkAutoStart, m.ContentX, m.ChkAutoY, contentW, m.ChkH);
            Move(_btnInstall, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH);
            Move(_btnCancel, m.SecondaryX, m.BtnY, m.SecondaryW, m.BtnH);
            Move(_btnStart, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH);
            Move(_btnOpenLog, m.OpenLogX, m.BtnY, m.SecondaryW, m.BtnH);
            if (_done && _exitCode != ExitOk)
                Move(_btnClose, m.PrimaryX, m.BtnY, m.PrimaryW, m.BtnH);
            else
                Move(_btnClose, m.SecondaryX, m.BtnY, m.SecondaryW, m.BtnH);
            Move(_btnBibi, m.BibiX, m.BibiY, m.BibiW, P(30));
        }

        private static void SwapToInstallPage()
        {
            foreach (IntPtr c in new[] { _pathLabel, _rootEdit, _btnBrowse, _hint, _error, _chk, _chkAutoStart,
                                         _btnInstall, _btnCancel, _profileLabel, _modelButton, _cpuButton })
            {
                _ = Native.ShowWindow(c, SwHide);
            }
            // 不 ResizeClient：两页客户区同一高度（ComputeLayout 取最大值），换页零跳动
            _statusColor = ColorBody;
            // 安装中一律不显示语言控件（用户 2026-11-05 真机截图：点开的下拉盖住进度页，
            // 而且安装已经开始、改语言不会有任何效果）。完成页由 PlaceLanguageInButtonRow 放回按钮行。
            // 机型/CPU 下拉不放回：安装已经开始，它们的值已随命令行定死，完成页再显示只会误导。
            CloseDropPopupIfOpen();
            _ = Native.ShowWindow(_langLabel, SwHide);
            _ = Native.ShowWindow(_langButton, SwHide);
            _ = Native.SetWindowTextW(_status, IdleStatusText());
            _ = Native.SetWindowTextW(_detail, "");
            _ = Native.ShowWindow(_detail, SwHide);
            _progressVisible = true;
            _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, true);
            _ = Native.InvalidateRect(_status, IntPtr.Zero, true);
        }

        // ------------------------------------------------------------ 卸载页

        /// <summary>点"卸载"：冻结确认页、切进度页、把用户的删除意图交给工作线程。</summary>
        private static void OnUninstallClick()
        {
            // 与安装同一个幂等守卫：连点/消息重放会起两个 uninstall.ps1，互相占文件。
            if (_installing || _installStarted)
            {
                SafeLog("uninstall-click ignored: already started");
                return;
            }

            _deleteData = Native.SendMessageW(_chkKeepData, BmGetCheck, IntPtr.Zero, IntPtr.Zero) == (IntPtr)BstChecked;
            _installStarted = true;
            _installing = true;
            SwapToUninstallProgressPage();
            SafeLog("uninstall accepted root=" + _installRoot + " deleteData=" + _deleteData);
            _onUninstallConfirm?.Invoke(_deleteData);
        }

        /// <summary>切进度页：只留进度条 + 一行说明（卸载不展示脚本原始输出，那是日志的活）。</summary>
        /// <remarks>
        /// <b>为什么卸载页不显示 detail</b>：卸载只有"做没做完"两个结果，逐步的脚本输出对用户
        /// 没有决策价值，只会把进度条挤成一小条；失败时的输出已经在日志里，完成页给 [打开日志]。
        /// 安装页相反（"卡在哪一步"是用户判断要不要强退的依据），行为保持不变。
        /// </remarks>
        private static void SwapToUninstallProgressPage()
        {
            foreach (IntPtr c in new[] { _chkKeepData, _summary, _btnInstall, _btnCancel })
            {
                _ = Native.ShowWindow(c, SwHide);
            }
            _statusColor = ColorBody;
            _ = Native.SetWindowTextW(_status, UninstallStageFallback);
            _progressVisible = true;
            _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, true);
            _ = Native.InvalidateRect(_status, IntPtr.Zero, true);
        }

        /// <summary>卸载完成页：一行结论 + [打开日志][完成]，不显示退出码（日志里可查）。</summary>
        private static void OnUninstallDone(int code)
        {
            _progressVisible = false;
            // 脚本在非静默模式下把 `log=<路径>` 打在自己 stdout 的末尾；取不到就退回本进程日志。
            _uninstallLogPath = ParseLogPath(_pendingOutput) ?? _logPath;
            _ = Native.ShowWindow(_btnInstall, SwHide);
            _ = Native.ShowWindow(_btnCancel, SwHide);
            _ = Native.ShowWindow(_chkKeepData, SwHide);
            _ = Native.ShowWindow(_summary, SwHide);

            // 结论只说"成了没有"：退出码是排障数据，用户点 [打开日志] 就能看到，
            // 放在完成页只会让人去猜"退出码 3 是什么意思"。
            _statusColor = code == ExitOk ? ColorAccent : ColorDanger;
            // 两档各一条完整句，不做"卸载"+"完成/未完成"的拼装：语序与否定词的位置都属于语言。
            // 这两句也进了 FallbackChrome——探针（--probe-uninstall）按 SDS §2.2 跳过 Load，
            // SetupDriver 正是靠 status 里有没有"已卸载"判 PASS/FAIL，兜底一断探针就永远红。
            _ = Native.SetWindowTextW(_status, code == ExitOk
                ? InstallerText.T("setup.page.uninstall.done.ok")
                : InstallerText.T("setup.page.uninstall.done.failed"));

            _ = Native.ShowWindow(_btnOpenLog, SwShow);
            _ = Native.ShowWindow(_btnDone, SwShow);
            // 完成页把语言按钮放回：用户可能在卸载前选错了语言，这里是他最后一次改回的机会。
            if (code == ExitOk)
            {
                _ = Native.SetWindowTextW(_summary, InstallerText.T("setup.page.done.root", ("root", _installRoot)));
                _ = Native.ShowWindow(_summary, SwShow);
            }
            if (code != ExitOk)
            {
                // 失败结论写进只读输出区（status 保持既有两档整句：SetupDriver 的探针断言依赖它）。
                _ = Native.SetWindowTextW(_detail, BuildUninstallFailureDetail());
                _ = Native.ShowWindow(_detail, SwShow);
            }
            _ = Native.SetFocus(_btnDone);
            _ = Native.InvalidateRect(_status, IntPtr.Zero, true);

            if (_autoRun)
            {
                // 自动模式的完成页不留人：结论已经进日志，退出码才是 verify 脚本的判据。
                _ = Native.PostMessageW(_hwnd, WmCommand, (IntPtr)IdBtnDone, IntPtr.Zero);
            }
        }

        /// <summary>从脚本输出里取 <c>log=</c> 行（唯一可能指向卸载日志的地方）。</summary>
        private static string? ParseLogPath(string output)
        {
            const string Prefix = "log=";
            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (!line.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    continue;
                }
                string path = line[Prefix.Length..].Trim();
                if (path.Length > 0)
                {
                    return path;
                }
            }
            return null;
        }

        /// <summary>打开本次安装或卸载日志：用 notepad 直开，避免 .log 没有关联程序时点了没反应。</summary>
        private static void OpenSetupLog()
        {
            string target = _uninstall ? _uninstallLogPath : _logPath;
            if (target.Length == 0 || !File.Exists(target))
            {
                // 日志不在就明说：按钮点了没反应是最难排查的失败面。
                // 冒号后跟的可能是路径，也可能是一条"脚本没回路径"的说明——两者都由模板收口，
                // 调用方不再拼中文括号（括号形状也是语言的一部分）。
                SafeLog("open-log: missing " + target);
                MessageBoxSafe(
                    InstallerText.T(
                        "setup.page.uninstall.log-missing",
                        ("path", target.Length == 0
                            ? InstallerText.T("setup.page.uninstall.log-missing.no-path")
                            : target)),
                    error: true, caption: TitleText());
                return;
            }
            try
            {
                _ = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "notepad.exe"),
                    ArgumentList = { target },
                    UseShellExecute = false,
                });
                SafeLog("open-log: " + target);
            }
            catch (Exception ex)
            {
                SafeLog("open-log failed: " + ex.GetType().Name + " " + ex.Message);
                // 异常消息原样嵌进模板：它不是文案，位置才是（"无法打开日志："永远在句首）。
                MessageBoxSafe(
                    InstallerText.T("setup.page.uninstall.log-open-failed", ("message", ex.Message)),
                    error: true, caption: TitleText());
            }
        }

        /// <summary>
        /// 安装中收到关闭请求：不关窗，但必须给一条看得见的反馈（N19）。
        /// </summary>
        /// <remarks>
        /// 只改状态行、不动进度条与输出区：下一次阶段打点（<see cref="ApplyStage"/>）会把状态行
        /// 改回"正在安装 AOOSTARController：xxx…"，因此这是一条**临时**提示，不会污染进度口径。
        /// 不弹模态框也是刻意的——模态框只是把"能不能关"换了个地方再问一遍，而答案是不关。
        /// </remarks>
        private static void NotifyCloseBlocked()
        {
            // 文案只说事实：关窗被挡住了。旧文案"此时关闭会中断安装"与实现矛盾——
            // 关不掉就不会中断，用户按字面理解会去找关机/强杀，反而真把安装打断在半途。
            // 两档各一句整句模板：中文的"X中不能关闭"换个语言就得重排，把"卸载/安装"当参数
            // 塞进同一个模板等于把语序差异藏进一个洞里（SDS §3.3）。卸载这条是**进度页状态行**，
            // 不是卸载页正文——卸载确认页的摘要与复选框文案仍在第 4 批。
            _ = Native.SetWindowTextW(_status, _uninstall
                ? InstallerText.T("setup.page.uninstall.status.close-blocked")
                : InstallerText.T("setup.page.install.status.close-blocked"));
            _ = Native.InvalidateRect(_status, IntPtr.Zero, true);
        }

        /// <summary>
        /// 把语言控件摆到按钮行（安装页与完成页），并提到 z 序最前。
        /// </summary>
        /// <remarks>
        /// <b>为什么必须改位置</b>（截屏 2026-11-05 145627）：完成页沿用了位置页的坐标，
        /// 语言按钮正压在只读输出区的右上角——用户既看不清它，点下去也落到输入区。
        /// <b>为什么还要 HWND_TOP</b>：只读 EDIT 创建晚于按钮，z 序在按钮之上；
        /// 只改坐标不改 z 序，按钮仍被盖住。
        /// </remarks>
        private static void PlaceLanguageInButtonRow()
        {
            if (_metrics is null || _langButton == IntPtr.Zero)
            {
                return;
            }

            _ = Native.ShowWindow(_langLabel, SwHide);
            int y = _metrics.BtnY;
            _ = Native.SetWindowPos(
                _langButton, HwndTop, _metrics.LangRowButtonX, y,
                _metrics.FooterLanguageWidth, _metrics.BtnH, SwpNoActivate | SwpShowWindow);
        }

        /// <summary>安装阶段 → 进度百分比与阶段名（译文由 <c>setup.stage.*</c> 给出）。</summary>
        /// <remarks>
        /// 键来自 <c>install.ps1</c> 的 <c>T 'key' ...</c>（输出形态 <c>### key :: detail</c>）。
        /// 只前进不后退（<see cref="ApplyStage"/> 取 max）：脚本里有条件分支，个别步骤可能跳过或重复。
        /// 未知键不推进——宁可停在上一格，也不要用猜的百分比骗用户。
        /// <b>Label 直接写 T("…") 而不是先拼一个辅助方法</b>：键必须能在源码里被 grep、被
        /// <c>InstallerTextKeysTests</c> 的正则直接扫到——经过变量传参的键会被当成"表里没有的死键"。
        /// <b>求值时机</b>：静态初始化器在 <see cref="SetupUi"/> 首次被访问时跑一次（<c>Main</c> 里
        /// <c>InstallerText.Load</c> 早于任何静态成员访问），与原字面量同为"进程内定值"；
        /// dry-run/探针按 SDS §2.2 跳过 Load，那时会显示 ⟦key⟧（与第 2 批的按钮键同口径）。
        /// 按脚本实际执行顺序给进度。重复打点只计首次，备份 ACL 在复制前已经执行。
        /// </remarks>
        private static readonly (string Key, int Percent, string LabelKey)[] InstallStages =
        [
            ("admin", 4, "setup.stage.admin"),
            ("platform-os", 5, "setup.stage.preinstall"),
            ("platform-build", 5, "setup.stage.preinstall"),
            ("install-lock", 6, "setup.stage.install-lock"),
            ("source", 7, "setup.stage.source"),
            ("build", 7, "setup.stage.build"),
            ("selfcontained-payload", 8, "setup.stage.source"),
            ("versionLabel", 9, "setup.stage.versionLabel"),
            ("version", 9, "setup.stage.version"),
            ("upgrade-plan", 10, "setup.stage.upgrade-plan"),
            ("preserve-data", 11, "setup.stage.preserve-data"),
            ("dotnet-exe", 11, "setup.stage.dotnet-exe"),
            ("pawnio", 12, "setup.stage.pawnio"),
            ("pawnio-driver", 12, "setup.stage.pawnio"),
            ("pawnio-lib", 12, "setup.stage.pawnio"),
            ("pawnio-setup-signature", 13, "setup.stage.pawnio"),
            ("pawnio-install", 13, "setup.stage.pawnio"),
            ("pawnio-install-exit", 13, "setup.stage.pawnio"),
            ("pawnio-service-start", 13, "setup.stage.pawnio"),
            ("previous-install", 14, "setup.stage.previous-install"),
            ("rollback-acl", 15, "setup.stage.rollback-acl"),
            ("preinstall", 16, "setup.stage.preinstall"),
            ("preinstall-snapshot", 22, "setup.stage.preinstall-snapshot"),
            ("install-root-acl", 24, "setup.stage.acl"),
            ("install-acl", 24, "setup.stage.acl"),
            ("service-snapshot", 28, "setup.stage.service-snapshot"),
            ("old-processes-stopped", 31, "setup.stage.old-processes-stopped"),
            ("old-uninstall", 31, "setup.stage.old-uninstall"),
            ("ui-merge", 42, "setup.stage.ui-merge"),
            ("uninstall-script", 44, "setup.stage.uninstall-script"),
            ("launcher", 44, "setup.stage.uninstall-script"),
            ("capability", 46, "setup.stage.capability"),
            ("capability-sig", 48, "setup.stage.capability-sig"),
            ("capability-anchor", 50, "setup.stage.capability-anchor"),
            ("capability-anchor-readback", 52, "setup.stage.capability-anchor-readback"),
            ("capability-image-anchor", 52, "setup.stage.capability-image-anchor"),
            ("acl", 60, "setup.stage.acl"),
            ("audit-head-backup", 62, "setup.stage.audit-head-backup"),
            ("binpath-agent", 64, "setup.stage.binpath-agent"),
            ("binpath-guardian", 64, "setup.stage.binpath-guardian"),
            ("apphost-agent", 66, "setup.stage.apphost-agent"),
            ("apphost-guardian", 66, "setup.stage.apphost-guardian"),
            ("restore-service-props", 69, "setup.stage.restore-service-props"),
            ("agent-cse-env", 72, "setup.stage.agent-cse-env"),
            ("sc-starttype", 74, "setup.stage.sc-starttype"),
            ("shortcut-backup", 76, "setup.stage.shortcut"),
            ("shortcut", 78, "setup.stage.shortcut"),
            ("autostart", 80, "setup.stage.autostart"),
            ("uninstall-key-backup", 82, "setup.stage.uninstall-key-backup"),
            ("uninstall-key", 84, "setup.stage.uninstall-key"),
            ("uninstall-string", 84, "setup.stage.uninstall-string"),
            ("machine-model", 86, "setup.stage.machine-model"),
            ("rollback-sweep", 88, "setup.stage.rollback-sweep"),
            ("hello-handshake", 92, "setup.stage.hello-handshake"),
            ("post-install-verify", 94, "setup.stage.post-install-verify"),
            ("preserve-data-audit-head", 95, "setup.stage.preserve-data-audit-head"),
            ("circuit-breaker", 96, "setup.stage.circuit-breaker"),
            ("shortcut-backup-cleanup", 97, "setup.stage.shortcut"),
            ("migrate-cleanup", 97, "setup.stage.migrate-cleanup"),
        ];

        /// <summary>
        /// 卸载阶段 → 中文步骤名。**按前缀匹配**（见 <see cref="ApplyStage"/>）：脚本里有
        /// <c>remove-&lt;路径&gt;</c> 这类带变量的键，精确匹配永远命不中。
        /// 因此具体键必须排在 <c>remove-</c> 之前，否则会被通用行先吃掉。
        /// </summary>
        private static readonly (string Key, int Percent, string LabelKey)[] UninstallStages =
        [
            ("install-root", 4, "setup.stage.uninstall.install-root"),
            // 2026-12-04（M4）：卸载现在与安装共用 Global\AOOSTARController-Install 锁。
            ("uninstall-lock", 5, "setup.stage.uninstall.admin"),
            ("admin", 8, "setup.stage.uninstall.admin"),
            ("elevate", 9, "setup.stage.uninstall.elevate"),
            ("pending-marker", 12, "setup.stage.uninstall.pending-marker"),
            ("powergate", 16, "setup.stage.uninstall.powergate"),
            ("power-restore", 20, "setup.stage.uninstall.power-restore"),
            ("AOOSTARControllerGuardian", 28, "setup.stage.uninstall.AOOSTARControllerGuardian"),
            ("AOOSTARControllerAgentService", 32, "setup.stage.uninstall.AOOSTARControllerAgentService"),
            ("proc-", 40, "setup.stage.uninstall.proc-"),
            ("remove-shortcuts", 46, "setup.stage.uninstall.remove-shortcuts"),
            ("remove-autostart", 48, "setup.stage.uninstall.remove-autostart"),
            ("remove-desktop-shortcut", 50, "setup.stage.uninstall.remove-desktop-shortcut"),
            ("capability-anchor", 54, "setup.stage.uninstall.capability-anchor"),
            ("remove-trust-anchor", 58, "setup.stage.uninstall.remove-trust-anchor"),
            ("remove-machine-model", 60, "setup.stage.uninstall.remove-machine-model"),
            ("remove-parent-key", 62, "setup.stage.uninstall.remove-parent-key"),
            // remove-<路径> 排在具体键之前只为"精确命中优先"的兜底顺序服务，Percent 按执行序：
            // 脚本先删文件/目录（70）、再删卸载键（78）、最后删证书（84）。
            ("remove-", 70, "setup.stage.uninstall.remove-"),
            ("remove-uninstall-key", 78, "setup.stage.uninstall.remove-uninstall-key"),
            ("whatif", 86, "setup.stage.uninstall.whatif"),
            ("residual-", 92, "setup.stage.uninstall.residual-"),
        ];

        /// <summary>
        /// 卸载阶段名 → 用户可读的<b>一行</b>说明（进度页只显示这一行）。
        /// </summary>
        /// <remarks>
        /// <b>为什么不复用 <see cref="UninstallStages"/> 的中文名</b>：那张表的名词是给
        /// "正在卸载 AOOSTARController：xxx…" 这种句式用的（且安装页仍在用）；卸载页现在只剩一行，
        /// 必须是"正在做什么"的完整句子。两套表各管一件事，改一套不会静默影响另一套。
        /// 与 <see cref="UninstallStages"/> 同样按前缀匹配，具体键必须排在 <c>remove-</c> 之前。
        /// <b>键名为什么多一层 <c>phrase.</c></b>：两张表的 <c>Key</c> 列同名（19×19），
        /// 同一命名空间会让「确认安装位置」与「正在确认安装位置…」抢同一个键。
        /// </remarks>
        private static readonly (string Key, string PhraseKey)[] UninstallStageLabels =
        [
            ("install-root", "setup.stage.uninstall.phrase.install-root"),
            ("admin", "setup.stage.uninstall.phrase.admin"),
            ("pending-marker", "setup.stage.uninstall.phrase.pending-marker"),
            ("powergate", "setup.stage.uninstall.phrase.powergate"),
            ("power-restore", "setup.stage.uninstall.phrase.power-restore"),
            ("AOOSTARControllerGuardian", "setup.stage.uninstall.phrase.AOOSTARControllerGuardian"), // -delete 变体也会命中；"停止"对用户已足够，不多造一句
            ("AOOSTARControllerAgentService", "setup.stage.uninstall.phrase.AOOSTARControllerAgentService"),
            ("proc-", "setup.stage.uninstall.phrase.proc-"),
            ("remove-shortcuts", "setup.stage.uninstall.phrase.remove-shortcuts"),
            ("remove-autostart", "setup.stage.uninstall.phrase.remove-autostart"),
            ("remove-desktop-shortcut", "setup.stage.uninstall.phrase.remove-desktop-shortcut"),
            ("capability-anchor", "setup.stage.uninstall.phrase.capability-anchor"),
            ("remove-trust-anchor", "setup.stage.uninstall.phrase.remove-trust-anchor"),
            ("remove-machine-model", "setup.stage.uninstall.phrase.remove-machine-model"),
            ("remove-parent-key", "setup.stage.uninstall.phrase.remove-parent-key"),
            ("remove-uninstall-key", "setup.stage.uninstall.phrase.remove-uninstall-key"),
            ("remove-", "setup.stage.uninstall.phrase.remove-"),
            ("residual-", "setup.stage.uninstall.phrase.residual-"),
        ];

        /// <summary>阶段键 → 一行说明；没登记的键回退"正在卸载…"（绝不空着）。</summary>
        private static string UninstallStagePhrase(string key)
        {
            foreach (var (prefix, phraseKey) in UninstallStageLabels)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    // 表里存的是键而不是取好的句子：切语言后同一张表就能直接重渲染，
                    // 不需要"重算表"这种会把静态初始化器变成可变状态的脏机制（M11-G G2b）。
                    return InstallerText.T(phraseKey);
                }
            }
            return UninstallStageFallback;
        }

        /// <summary>把一条 <c>### [n] key :: detail</c> 折成进度与状态行（UI 线程调用）。</summary>
        /// <param name="seq">脚本自增的步骤序号（进度的唯一权威）。</param>
        /// <param name="stages">阶段表（key → 百分比/阶段名；阶段名已是译文，见 <see cref="InstallStages"/>）。</param>
        /// <param name="stageTotal">脚本打点总数（进度分母）。</param>
        /// <param name="prefixMatch">
        /// <c>true</c> 用前缀匹配：卸载脚本的键里带路径（<c>remove-C:\Program Files\AOOSTARController</c>）。
        /// 安装脚本必须精确匹配——<c>trust-cert</c> 是 <c>trust-cert-ui</c> 的前缀，前缀匹配会认错步。
        /// </param>
        /// <remarks>
        /// 安装侧的句式由 <see cref="StageStatusText"/> 按判定给整句模板；卸载侧走
        /// <see cref="UninstallStagePhrase"/>（整句已键化在 <c>setup.stage.uninstall.phrase.*</c>）。旧实现传一个"动词"进来再拼
        /// <c>verb + " AOOSTARController：" + label + "…"</c>，那是 G1a 明令禁止的前后缀拼接（SDS §3.3）。
        /// </remarks>
        private static void ApplyStage(int seq, string key, string detail,
            (string Key, int Percent, string LabelKey)[] stages, bool prefixMatch)
        {
            // 乱序到达的旧步骤直接丢弃：序号比已见的小，说明它被管道延后了。
            if (seq < _lastStageSeq)
            {
                return;
            }

            _lastStageSeq = seq;

            int hit = FindStage(stages, key, prefixMatch);
            if (hit >= 0)
            {
                // 记住当前阶段：切语言时状态行要按新表重新取词（StageProgress 只解析，不存文案）。
                _lastStageKey = key;
                _lastStageLabelKey = stages[hit].LabelKey;
                _progressPercent = StageProgress.NextPercent(_progressPercent, stages[hit].Percent);
                // 进度相同时也要更新卡片中的阶段名称。
                _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, false);

                // 卸载页只剩一行说明（"正在停止服务…"），不再拼"正在卸载 AOOSTARController：xxx…"——
                // 那句话在只剩一行的版面上会折成两行，而阶段名本来就不该被读成句子的一部分。
                // 安装页是整句模板（setup.page.install.stage.*），{stage} 填表里的阶段名。
                _ = Native.SetWindowTextW(_status, _uninstall
                    ? UninstallStagePhrase(key)
                    : StageStatusText(InstallerText.T(stages[hit].LabelKey)));
                _ = Native.InvalidateRect(_status, IntPtr.Zero, true);

                lock (InstallTrace)
                {
                    // 只留当前步骤一行：进度条回答"到哪了"，这一行回答"在做什么"。
                    _ = InstallTrace.Clear();
                    _ = InstallTrace.Append(InstallerText.T(stages[hit].LabelKey));
                }

                return;
            }

            // 未登记的键：不推进，但把 detail 留在输出区，排障时能看出卡在哪一步。
            _ = detail.Length;
        }

        /// <summary>
        /// 在阶段表里找命中的下标：<b>精确命中优先</b>，没有精确命中才做前缀匹配。
        /// </summary>
        /// <remarks>
        /// <b>为什么必须两轮</b>：卸载脚本里既有 <c>remove-cert</c> 这样的具体键，也有
        /// <c>remove-&lt;路径&gt;</c> 这种前缀。单轮按表序前缀匹配时，具体键的表位置被迫排在
        /// 通用行的前面，Percent 就只好跟着表序走（旧表因此出现 78 / 84 / 72 / 92 的非单调）。
        /// 先扫一遍精确命中，表就可以按 Percent 单调排，顺序不再是暗规则。
        /// </remarks>
        /// <returns>命中下标；未命中返回 -1（调用方不推进进度）。</returns>
        private static int FindStage((string Key, int Percent, string LabelKey)[] stages, string key, bool prefixMatch)
        {
            for (int i = 0; i < stages.Length; i++)
            {
                if (string.Equals(stages[i].Key, key, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            if (!prefixMatch)
            {
                return -1;
            }

            for (int i = 0; i < stages.Length; i++)
            {
                if (key.StartsWith(stages[i].Key, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>从安装线程投一条"有阶段输出待处理"的消息（无窗口的 dry-run 里静默无效）。</summary>
        internal static void PostStageMessage()
        {
            if (_hwnd != IntPtr.Zero)
            {
                _ = Native.PostMessageW(_hwnd, WmAppStage, IntPtr.Zero, IntPtr.Zero);
            }
        }

        /// <summary>画进度条：底槽 + 已完成的 Accent 段（父窗口自绘，不依赖系统控件）。</summary>
        private static void PaintProgress(IntPtr dc)
        {
            if (_metrics is not { } m) return;
            var track = new Native.RECT
            {
                left = m.ContentX, top = m.ProgY,
                right = m.ClientW - P(MarginX + 78), bottom = m.ProgY + m.ProgH,
            };
            int percent = Math.Clamp(_progressPercent, 0, 100);
            Surface(dc, track, ColorLine, ColorLine, 5);
            int width = (track.right - track.left) * percent / 100;
            if (width > 0)
            {
                var fill = track;
                fill.right = fill.left + width;
                Surface(dc, fill, ColorAccent, ColorAccent, 5);
            }
            var label = new Native.RECT
            {
                left = track.right + P(8), right = m.ClientW - P(MarginX),
                top = m.BtnY, bottom = m.BtnY + m.BtnH,
            };
            _ = Native.FillRect(dc, ref label, _brushBg);
            var previous = Native.SelectObject(dc, _fontBody);
            _ = Native.SetBkMode(dc, Transparent);
            _ = Native.SetTextColor(dc, ColorAccent);
            string text = percent.ToString(CultureInfo.CurrentCulture) + "%";
            _ = Native.DrawTextW(dc, text, text.Length, ref label, DtCenter | DtVcenter | DtSingleLine | DtNoPrefix);
            _ = Native.SelectObject(dc, previous);
        }

        /// <summary>把安装线程投递过来的阶段消息处理掉（UI 线程）。</summary>
        private static void DrainStages()
        {
            string? latest = null;
            while (StageQueue.TryDequeue(out var item))
            {
                if (_uninstall)
                {
                    ApplyStage(item.Seq, item.Key, item.Detail,
                        UninstallStages, prefixMatch: true);
                }
                else
                {
                    ApplyStage(item.Seq, item.Key, item.Detail,
                        InstallStages, prefixMatch: false);
                }
                latest = item.Detail;
            }

            // 输出区只显示"当前正在做什么"：既不给原始 ### 行（含临时目录与用户名），
            // 也不堆历史（异步投递下顺序对用户没有意义，还会看起来像乱序）。
            // 卸载模式没有输出区（进度页只有进度条 + 一行说明）：往隐藏控件里写字
            // 谁也不会看到，还会在"切到完成页"时留下一条随时可能被重绘出来的旧文本。
            if (!_uninstall && InstallTrace.Length > 0)
            {
                _ = Native.SetWindowTextW(_detail, InstallTrace.ToString());
                _ = Native.InvalidateRect(_detail, IntPtr.Zero, true);
            }

            _ = latest;
        }

        private static void OnDone(int code)
        {
            _installing = false;
            _exitCode = code;
            _done = true;
            RefreshLayout();
            _ = Native.InvalidateRect(_hwnd, IntPtr.Zero, true);

            // 失败完成页自动朗读一次（M15 §4）：安装与卸载共用 PostDone 路径（语义一致），
            // 只读一次——失败页上反复刷新输出不该连环哔啵；dry-run/探针形态不发声。
            if (code != ExitOk && !_dryRunUi && !_bibiSpoken)
            {
                _bibiSpoken = true;
                SafeLog("bibi speak: fail");
                SpeakBibi(_uninstall
                    ? InstallerText.T("setup.fail.spoken.uninstall")
                    : InstallerText.T("setup.fail.spoken.install"));
            }

            // 卸载完成页与安装完成页的分支完全不同（版本/迁移/自动拉起/快捷方式都不适用）：
            // 只有"进行中→结束"的骨架共用。
            if (_uninstall)
            {
                OnUninstallDone(code);
                return;
            }

            _launchRequested = false;
            // 两个分支都要把语言控件放回按钮行：SwapToInstallPage 已经把它隐藏，
            // 失败页若不放回，用户就再也看不到语言选择了。
            _ = Native.ShowWindow(_detail, SwShow);
            PlaceLanguageInButtonRow();

            // 语言在**结束时点**落盘，成功与失败都写（G2 审核 S10）：
            // 旧的"只在 ExitOk 写"会让中途选了英文却装失败的用户丢选择；
            // 而"选中即写"同样不行——升级路径上旧版卸载会在脚本中途清掉整个
            // HKLM\SOFTWARE\AOOSTARController（机器级事实不跨版本继承），早写等于白写。
            if (!_dryRunUi && !PreviewMode) PersistInstallLanguage();

            if (code == ExitOk)
            {
                _statusColor = ColorAccent;
                _ = Native.SetWindowTextW(_status, UpgradePlan.CompletionTitle(_decision));
                string extra = "";
                string? reported = ParseRoot(_pendingOutput);
                if (reported is not null && !string.Equals(reported, _installRoot, StringComparison.OrdinalIgnoreCase))
                {
                    // 选了 A 却装到 B 是"参数没传到安装器"的典型症状：必须说出来，不能只报成功
                    extra = Environment.NewLine + InstallerText.T(
                        "setup.page.done.root-mismatch", ("reported", reported));
                    SafeLog("root mismatch requested=" + _installRoot + " reported=" + reported);
                }
                // 成功页只说结果：版本变化 + 安装位置 + 数据是否保留。
                // 日志路径含用户名与临时目录，属于排障数据（用户 2026-11-05 口径：不上界面），
                // 只在失败页出现——那时它是用户唯一能提供给我们的线索。
                string launched = "";
                if (!_dryRunUi && !PreviewMode && _decision.Kind is (UpgradeKind.Upgrade or UpgradeKind.Repair))
                {
                    // 升级/修复时旧 UI 已被安装器结束（文件占用），这里自动拉起新版：
                    // 否则用户看到"升级完成"之后还得自己找快捷方式，体验上像被关掉了一次。
                    LaunchUi(_installRoot);
                    _uiLaunched = true;
                    launched = Environment.NewLine + InstallerText.T("setup.page.done.auto-launched");
                    SafeLog("auto-launch after " + _decision.Kind);
                }

                // 正文由 BuildSuccessDetail 统一构造（切语言时同一个函数重算一遍）。
                // 前缀这里已算过的 extra/launched 只用于日志（root mismatch / 自动拉起），
                // 重复计算没有副作用：ParseRoot 只解析输出，_uiLaunched 是幂等事实。
                _ = extra;
                _ = launched;
                _ = Native.SetWindowTextW(_detail, BuildSuccessDetail());
                _progressVisible = false;
                _ = Native.ShowWindow(_chk, SwHide);      // 复选框只属于位置页
                _ = Native.ShowWindow(_btnStart, SwShow);
                _ = Native.ShowWindow(_btnClose, SwShow);
                _ = Native.ShowWindow(_btnBibi, SwShow);  // [哔啵啵一下]（M15 §4）：只在成功完成页
                _ = Native.SetFocus(_btnStart);
            }
            else
            {
                _statusColor = ColorDanger;
                // SDS §3.4：标题与"（退出码 N）"必须是一个整句模板。先取"安装失败"（chrome 键，
                // 资源坏了也有字），再把整句交给 with-code——反过来的拼接（T(title) + 中文括号）
                // 在 de/ru 里会把退出码甩到句首。with-code 同样进了兜底表，见 FallbackChrome。
                string failTitle = InstallerText.T("setup.fail.title");
                _ = Native.SetWindowTextW(_status,
                    InstallerText.T("setup.fail.title.with-code", ("title", failTitle), ("code", code)));
                // 失败页是"唯一给得出排障线索"的那一页：日志路径必须在这里（成功页反而刻意不给）。
                // G1b：脚本原文（TailOf 900）保持不动；若有 ### FAILKEY 且当前语言有该键，
                // 在原文后追加一行本地化结论。产出侧（ps1 的 Fail 双行输出）属于 G2——
                // 没有 FAILKEY 时这里静默退回原文，不会因为"消费端先上线"而少给线索。
                _ = Native.SetWindowTextW(_detail, BuildFailureDetail());
                _progressVisible = false;
                _ = Native.ShowWindow(_btnStart, SwHide);
                _ = Native.ShowWindow(_btnOpenLog, SwShow);
                _ = Native.ShowWindow(_btnClose, SwShow);
                _ = Native.SetFocus(_btnClose);
            }
            _ = Native.InvalidateRect(_status, IntPtr.Zero, true);
        }

        /// <summary>
        /// 把脚本的 <c>### FAILKEY &lt;key&gt; &lt;args&gt;</c> 行渲染成本地化结论。
        /// </summary>
        /// <returns>有结构化失败码且当前语言有对应文案时返回本地化结论；否则返回 <c>null</c>（调用方用通用兜底）。</returns>
        /// <remarks>
        /// 键名的命名空间是 <c>setup.fail.key.&lt;failcode&gt;</c>：<c>failcode</c> 由脚本产出、
        /// G2 起冻结，不随文案改写而变。查不到文案不猜、不空着——失败页宁可少一行解释，
        /// 也不能因为缺一条翻译而显示 <c>⟦key⟧</c>。
        /// </remarks>
        private static string? FailureKeyText(string output)
        {
            if (!StageProgress.TryParseFailKey(output, out string code, out string args))
            {
                return null;
            }

            if (!FailKeys.IsKnown(code))
            {
                // 未登记的码：脚本比安装器新（或有人改名了）。不猜文案，退回原文。
                SafeLog("failkey unknown: " + code);
                return null;
            }

            string key = FailKeys.Prefix + code;
            if (!InstallerText.TryGet(key, out _))
            {
                SafeLog("failkey without text: " + code);
                return null;
            }

            return code == "system-tool-unavailable"
                ? InstallerText.T(key, ("tool", FailKeys.SystemToolName(args)))
                : InstallerText.T(key, ("args", args));
        }

        /// <summary>合成并播放一句哔啵啵（M15 §4）。失败静默，只留一条 SafeLog。</summary>
        /// <remarks>
        /// <para>
        /// <b>为什么失败静默</b>：发声是彩蛋/附加通道，无声卡与静音机器上播放抛异常
        /// 不该影响安装流程本身；安装器没有 UiLog，SafeLog 一条便于排障。
        /// </para>
        /// <para>
        /// <b>为什么是 winmm PlaySound</b>（见 <see cref="Native.PlaySound"/> 的 remarks）：
        /// SoundPlayer 在本工程的 TFM 下不可用；PlaySound 的 SND_ASYNC 语义天然满足
        /// "新播放立即停旧的"（再次调用即替换），WAV 映像保存在静态字段里等播完。
        /// </para>
        /// </remarks>
        private static void SpeakBibi(string text)
        {
            try
            {
                _bibiWav = AOOSTAR.Domain.BibiBobo.ToWav(AOOSTAR.Domain.BibiBobo.Synth(text));
                _ = Native.PlaySound(_bibiWav, IntPtr.Zero, Native.SndMemory | Native.SndAsync | Native.SndNodefault);
            }
            catch (Exception ex)
            {
                SafeLog("bibi speak failed: " + ex.GetType().Name + " " + ex.Message);
            }
        }

        private static string Text(IntPtr h)
        {
            int len = Native.GetWindowTextLengthW(h);
            var sb = new StringBuilder(len + 2);
            _ = Native.GetWindowTextW(h, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string? ParseRoot(string output)
        {
            // install.ps1 完成时输出 "   root=<InstallRoot> files=..."；取第一个前导空白后的 root= 记号。
            // 路径可能带空格（C:\Program Files\AOOSTARController），不能"读到空白为止"——那会把 root 截成
            // "C:\Program"，随后一致性比对误报"安装器报告的位置与所选不一致"（M11 真机实测抓到）。
            // 正确边界是 install.ps1 紧跟其后的 " files=" 分隔符。
            int idx = 0;
            while ((idx = output.IndexOf("root=", idx, StringComparison.Ordinal)) >= 0)
            {
                if (idx == 0 || char.IsWhiteSpace(output[idx - 1]))
                {
                    int start = idx + "root=".Length;
                    int end = output.IndexOf(" files=", start, StringComparison.Ordinal);
                    if (end > start)
                    {
                        return output[start..end].TrimEnd();
                    }
                    // 分隔符缺失（输出格式变了）：退化为读到空白，至少不比旧实现更差
                    end = start;
                    while (end < output.Length && !char.IsWhiteSpace(output[end])) { end++; }
                    if (end > start) { return output[start..end]; }
                }
                idx += "root=".Length;
            }
            // 读不到就返回 null（而不是猜一个默认路径）：结果页要用它和用户所选做一致性比对，
            // 猜出来的值会让"参数没传到安装器"被伪装成一致。
            return null;
        }

        private static string TailOf(string s, int max)
        {
            if (s.Length <= max) { return s; }
            string cut = s[^max..];
            int nl = cut.IndexOf('\n');
            return nl >= 0 ? cut[(nl + 1)..] : cut;
        }
    }

    // ------------------------------------------------------------------ 文件夹选择（IFileDialog + FOS_PICKFOLDERS）
    //
    // 为什么不用 SHBrowseForFolder：那是 XP 时代的老树形对话框，不能直接输入/粘贴路径；
    // 用户想把安装位置改成 D:\Apps\AOOSTARController 时只能一层层点。Vista 起微软给的替代就是
    // IFileDialog + FOS_PICKFOLDERS。
    // 注意：这里只声明用得到的切片，但 vtable 顺序必须与 shobjidl.h 完全一致——
    // 少声明/错位一个槽位，后面所有调用都会打到别的函数上（表现为 HRESULT 乱码或崩溃）。
    private static class FolderPicker
    {
        private const uint FosPickFolders = 0x20, FosForceFileSystem = 0x40;
        private const uint SigdnFileSysPath = 0x80058000;
        private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7");
        private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr parent);                                // IModalWindow
            [PreserveSig] int SetFileTypes(uint count, IntPtr filterSpec);
            [PreserveSig] int SetFileTypeIndex(uint index);
            [PreserveSig] int GetFileTypeIndex(out uint index);
            [PreserveSig] int Advise(IntPtr events, out uint cookie);
            [PreserveSig] int Unadvise(uint cookie);
            [PreserveSig] int SetOptions(uint options);
            [PreserveSig] int GetOptions(out uint options);
            [PreserveSig] int SetDefaultFolder(IShellItem item);
            [PreserveSig] int SetFolder(IShellItem item);
            [PreserveSig] int GetFolder(out IShellItem item);
            [PreserveSig] int GetCurrentSelection(out IShellItem item);
            [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            [PreserveSig] int GetFileName(out IntPtr name);
            [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            [PreserveSig] int GetResult(out IShellItem item);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr bindCtx, ref Guid handler, ref Guid riid, out IntPtr result);
            [PreserveSig] int GetParent(out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint sigdn, out IntPtr name);
            [PreserveSig] int GetAttributes(uint mask, out uint attributes);
            [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            string path, IntPtr bindCtx, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        public static string? Pick(IntPtr owner, string initial)
        {
            object? com = null;
            IShellItem? startFolder = null;
            IShellItem? result = null;
            try
            {
                Type? type = Type.GetTypeFromCLSID(ClsidFileOpenDialog);
                if (type is null)
                {
                    SafeLog("folder-picker: CLSID 解析失败");  // i18n:ignore 日志/排障
                    return null;
                }
                com = Activator.CreateInstance(type);
                if (com is not IFileDialog dialog)
                {
                    SafeLog("folder-picker: 实例未实现 IFileDialog");  // i18n:ignore 日志/排障
                    return null;
                }
                _ = dialog.GetOptions(out uint options);
                _ = dialog.SetOptions(options | FosPickFolders | FosForceFileSystem);
                _ = dialog.SetTitle(InstallerText.T("setup.window.folder-picker.title"));
                _ = dialog.SetOkButtonLabel(InstallerText.T("setup.button.pick-folder"));
                // 初始目录不致命：设不进去（路径不存在/权限）也让对话框自己决定起点，不要因此打不开
                if (initial.Length > 0 && Directory.Exists(initial))
                {
                    try
                    {
                        Guid iid = IidShellItem;
                        if (SHCreateItemFromParsingName(initial, IntPtr.Zero, ref iid, out IShellItem item) == 0)
                        {
                            startFolder = item;
                            _ = dialog.SetFolder(item);
                        }
                    }
                    catch (Exception ex)
                    {
                        SafeLog("folder-picker: 设置初始目录失败（忽略）: " + ex.Message);  // i18n:ignore 日志/排障
                    }
                }
                int hr = dialog.Show(owner);
                if (hr != 0)
                {
                    // 取消返回 HRESULT_FROM_WIN32(ERROR_CANCELLED)=0x800704C7，属正常路径
                    SafeLog("folder-picker: Show hr=0x" + hr.ToString("X8"));
                    return null;
                }
                if (dialog.GetResult(out result) != 0 || result is null)
                {
                    SafeLog("folder-picker: 无结果");  // i18n:ignore 日志/排障
                    return null;
                }
                if (result.GetDisplayName(SigdnFileSysPath, out IntPtr namePtr) != 0 || namePtr == IntPtr.Zero)
                {
                    SafeLog("folder-picker: 结果不是文件系统路径");  // i18n:ignore 日志/排障
                    return null;
                }
                try
                {
                    return Marshal.PtrToStringUni(namePtr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(namePtr);
                }
            }
            catch (Exception ex)
            {
                SafeLog("folder-picker failed: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
            finally
            {
                if (result is not null) { Marshal.FinalReleaseComObject(result); }
                if (startFolder is not null) { Marshal.FinalReleaseComObject(startFolder); }
                if (com is not null) { Marshal.FinalReleaseComObject(com); }
            }
        }
    }

    private static class Native
    {
        public delegate IntPtr WndProcProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        /// <summary>SetWindowSubclass 的子类过程（comctl32 v6）。</summary>
        public delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
            IntPtr uIdSubclass, IntPtr dwRefData);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASS
        {
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INITCOMMONCONTROLSEX
        {
            public int dwSize;
            public int dwICC;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public bool fErase;
            public RECT rcPaint;
            public bool fRestore;
            public bool fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DRAWITEMSTRUCT
        {
            public uint CtlType;
            public uint CtlID;
            public uint itemID;
            public uint itemAction;
            public uint itemState;
            public IntPtr hwndItem;
            public IntPtr hDC;
            public RECT rcItem;
            public IntPtr itemData;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT
        {
            public int cbSize;
            public uint dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassW(ref WNDCLASS wc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(int exStyle, string cls, string name,
            int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool SetWindowTextW(IntPtr h, string text);

        /// <summary>主显示器尺寸（PerMonitorV2 进程未创建窗口时，按主屏 DPI 换算）。</summary>
        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int index);

        /// <summary>
        /// winmm 播放内存 WAV（M15）：<see cref="SndMemory"/> 直接吃完整的 WAV 文件映像
        /// （<c>BibiBobo.ToWav</c> 的输出就是它），<see cref="SndAsync"/> 让播放不占 UI 线程。
        /// </summary>
        /// <remarks>
        /// <b>为什么不用 System.Media.SoundPlayer</b>：该类型在纯 WinExe 的
        /// <c>net10.0-windows</c>（未引 WindowsDesktop 框架）上不可用（CS1069，M15 实测）。
        /// winmm 是系统 DLL，零依赖；再次调用本函数即停掉上一次的异步播放（winmm 语义）。
        /// </remarks>
        [DllImport("winmm.dll", SetLastError = false)]
        public static extern bool PlaySound(byte[]? sound, IntPtr module, int flags);

        /// <summary>PlaySound 标志：内存映像 / 异步播放 / 找不到设备时不用系统默认声。</summary>
        public const int SndMemory = 0x4, SndAsync = 0x1, SndNodefault = 0x2;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLengthW(IntPtr h);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr h, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr h, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern IntPtr SetFocus(IntPtr h);

        [DllImport("user32.dll")]
        public static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);

        [DllImport("user32.dll")]
        public static extern int GetMessageW(out MSG m, IntPtr h, int min, int max);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG m);

        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessageW(ref MSG m);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int code);

        [DllImport("user32.dll")]
        public static extern bool PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);

        [DllImport("user32.dll", EntryPoint = "SendMessageW", ExactSpelling = true)]
        public static extern IntPtr SendMessageRect(IntPtr h, uint m, IntPtr w, ref RECT rect);

        /// <summary>CB_ADDSTRING / WM_SETTEXT 这类要传字符串指针的消息用这个重载。</summary>
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
        public static extern IntPtr SendMessageTextW(IntPtr h, uint m, IntPtr w, string l);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr h, int cmd);

        /// <summary>
        /// 请求把窗口提到前台。<b>提权进程常被前台锁拒绝</b>（返回 false），调用方必须据此走兜底，
        /// 不能假定"ShowWindow 之后它就在最前"——那正是"卸载窗口看不见、点任务栏才出来"的成因。
        /// </summary>
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr h);

        /// <summary>任务栏闪烁（前台锁拒绝时的可见兜底）。</summary>
        [DllImport("user32.dll")]
        public static extern bool FlashWindowEx(ref FLASHWINFO info);

        /// <summary>FLASHWINFO（user32）：<c>cbSize</c> 必须等于结构体大小，否则调用直接失败。</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct FLASHWINFO
        {
            public uint cbSize;
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        [DllImport("user32.dll")]
        public static extern bool EnableWindow(IntPtr h, bool enable);

        [DllImport("user32.dll")]
        public static extern bool DestroyWindow(IntPtr h);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int MessageBoxW(IntPtr h, string text, string caption, int type);

        [DllImport("user32.dll")]
        public static extern IntPtr CreateIconFromResourceEx(byte[] bytes, uint size, bool icon, uint version,
            int width, int height, uint flags);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr icon);

        [DllImport("user32.dll")]
        public static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height,
            uint step, IntPtr brush, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr LoadImageW(IntPtr inst, IntPtr name, uint type, int cx, int cy, uint load);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr LoadCursorW(IntPtr inst, IntPtr name);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForSystem();

        /// <summary>
        /// 窗口所在屏幕的 DPI。Win10 1607+ 才有这个导出；取不到（老系统）时返回 0，
        /// 调用方退回 GetDpiForSystem——安装器不该因为一个查询 API 缺失就打不开。
        /// </summary>
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetDpiForWindow(IntPtr h);

        public static uint GetDpiForWindowSafe(IntPtr h)
        {
            try { return GetDpiForWindow(h); }
            catch (EntryPointNotFoundException) { return 0; }
        }

        /// <summary>TAB 遍历 / 回车→默认按钮 / ESC→IDCANCEL 都由它驱动；裸消息循环里这些全都没有。</summary>
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool IsDialogMessageW(IntPtr h, ref MSG m);

        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr h, out RECT r);

        [DllImport("user32.dll")]
        public static extern IntPtr SetCapture(IntPtr h);

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int size;
            public RECT monitor, work;
            public uint flags;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

        /// <summary>屏幕坐标（用于把语言下拉贴在按钮正下方）。</summary>
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr h, out RECT r);

        [DllImport("user32.dll")]
        public static extern bool InvalidateRect(IntPtr h, IntPtr rect, bool erase);

        [DllImport("user32.dll")]
        public static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr region, uint flags);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr h);

        [DllImport("user32.dll")]
        public static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);

        [DllImport("user32.dll")]
        public static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);

        [DllImport("user32.dll")]
        public static extern int FillRect(IntPtr hdc, ref RECT r, IntPtr brush);

        [DllImport("user32.dll")]
        public static extern int FrameRect(IntPtr hdc, ref RECT r, IntPtr brush);

        [DllImport("user32.dll")]
        public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT t);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr h);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr h, IntPtr dc);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr h);

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>
        /// 深色标题栏。属性 20 是 Win11/20H1+ 的 DWMWA_USE_IMMERSIVE_DARK_MODE，
        /// 更早的 1809-19041 用 19；两者都不支持时返回非 0，调用方静默接受系统默认外观。
        /// </summary>
        public static int DwmSetWindowAttributeSafe(IntPtr hwnd, int attribute, ref int value, int size)
        {
            try { return DwmSetWindowAttribute(hwnd, attribute, ref value, size); }
            catch (DllNotFoundException) { return -1; }
            catch (EntryPointNotFoundException) { return -1; }
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int SetWindowTheme(IntPtr h, string? subAppName, string? subIdList);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        public static extern bool SetWindowSubclass(IntPtr h, SubclassProc proc, IntPtr id, IntPtr data);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        public static extern bool RemoveWindowSubclass(IntPtr h, SubclassProc proc, IntPtr id);

        [DllImport("comctl32.dll", ExactSpelling = true)]
        public static extern IntPtr DefSubclassProc(IntPtr h, uint m, IntPtr w, IntPtr l);

        [DllImport("user32.dll")]
        public static extern IntPtr GetFocus();

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreatePen(int style, int width, int color);

        [DllImport("gdi32.dll")]
        public static extern bool MoveToEx(IntPtr dc, int x, int y, IntPtr point);

        [DllImport("gdi32.dll")]
        public static extern bool LineTo(IntPtr dc, int x, int y);

        [DllImport("gdi32.dll")]
        public static extern int SetTextColor(IntPtr dc, int color);

        [DllImport("gdi32.dll")]
        public static extern int SetBkColor(IntPtr dc, int color);

        [DllImport("gdi32.dll")]
        public static extern int SetBkMode(IntPtr dc, int mode);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateFontW(int height, int width, int esc, int orient, int weight,
            uint italic, uint underline, uint strikeout, uint charset, uint outPrec, uint clipPrec,
            uint quality, uint pitchFamily, string face);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateSolidBrush(int color);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern IntPtr GetStockObject(int index);

        [DllImport("gdi32.dll")]
        public static extern bool RoundRect(IntPtr dc, int left, int top, int right, int bottom, int width, int height);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetTextExtentPoint32W(IntPtr dc, string text, int length, out SIZE size);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int DrawTextW(IntPtr dc, string text, int length, ref RECT r, uint format);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandleW(string? name);

        [DllImport("comctl32.dll")]
        public static extern bool InitCommonControlsEx(ref INITCOMMONCONTROLSEX c);
    }
}

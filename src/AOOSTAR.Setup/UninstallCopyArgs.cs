using System.Globalization;

namespace AOOSTAR.Setup;

/// <summary>
/// 卸载副本（<c>%TEMP%\AOOSTARUninstall-*</c>）的启动参数构造。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么单独成文件</b>：参数构造有"必须一字不差地转发开关"这种可测契约，而它原来内联在
/// <see cref="Program.SpawnUninstallCopy"/> 里——那段代码要落盘、要起进程，没法在单测里验。
/// 抽成纯函数后由 <c>AOOSTAR.Tools.Tests</c> 直接编译链接（与 <c>UpgradePlan.cs</c> 同款做法）。
/// </para>
/// <para>
/// <b>2026-11-25 真机缺陷</b>：<c>-Silent</c> 没被转发。卸载器位于安装根内时必须复制自身再跑，
/// 副本拿不到 <c>-Silent</c> → <c>autoRun=false</c> → 停在确认页等人点。表现是
/// "父进程 exit 0、什么都没卸载、副本进程挂在后台"——静默卸载在常规安装形态下**永久失效**。
/// 同一个坑还有更危险的一面：<c>--probe-uninstall</c> / <c>--dry-run</c> 没转发时，
/// 副本会按"真卸载"跑，探针路径等于直接删掉用户的安装。
/// </para>
/// </remarks>
internal static class UninstallCopyArgs
{
    // 发布包使用 AOOSTARController 前缀，保留早期独立卸载器名称。不要匹配目录名或近似名称。
    internal static bool IsStandalone(string? processPath)
    {
        string? name = Path.GetFileName(processPath);
        return string.Equals(name, "AOOSTARController.Uninstall.exe", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "AOOSTAR.Uninstall.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>构造副本参数：安装根 + 等父进程 + 结果文件 + 三个开关透传。</summary>
    /// <param name="installRoot">安装根（副本据此定位 manifest 与 uninstall.ps1）。</param>
    /// <param name="waitPid">父进程 PID（副本要等它退掉才能删目录里的 exe 映像）。</param>
    /// <param name="resultFile">副本写结论的文件（父进程退出后由调用方读取）。</param>
    /// <param name="silent">静默卸载（<c>-Silent</c>）：三步页不等人点击。</param>
    /// <param name="dryRun">演练（<c>--dry-run</c>）：完整建窗、不真删。</param>
    /// <param name="probe">探针（<c>--probe-uninstall</c>）：停在确认页等外部操作。</param>
    /// <param name="deleteData">连用户数据一起删（<c>--delete-data</c>）：静默卸载唯一的表达方式。</param>
    /// <returns>按顺序排列的参数列表。</returns>
    internal static IReadOnlyList<string> Build(
        string installRoot,
        int waitPid,
        string resultFile,
        bool silent,
        bool dryRun,
        bool probe,
        bool deleteData = false)
    {
        var args = new List<string>(12)
        {
            "--uninstall",
            "--install-root",
            installRoot,
            "--wait-pid",
            waitPid.ToString(CultureInfo.InvariantCulture),
            "--result-file",
            resultFile,
        };

        // 顺序无关，但要都带上：漏任何一个都会让副本跑成"另一种形态"。
        if (silent)
        {
            args.Add("-Silent");
        }

        if (dryRun)
        {
            args.Add("--dry-run");
        }

        if (probe)
        {
            args.Add("--probe-uninstall");
        }

        // 静默卸载默认保留数据（GUI 复选框默认不勾）；要删必须显式带这个开关。
        if (deleteData)
        {
            args.Add("--delete-data");
        }

        return args;
    }
}

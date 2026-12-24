using System.Diagnostics;

// 根目录启动器：只做一件事——用 ui\ 里的真实 exe 拉起界面。
// 不等待子进程：启动器进程立即退出，不在安装根留下文件句柄（卸载递归删除才不会被锁）。
// exe 位置按自身目录解析（快捷方式/控制面板/双击都从安装根起），不用注册表。
var exeDir = Path.GetDirectoryName(Environment.ProcessPath)
    ?? AppContext.BaseDirectory;
var uiExe = Path.Combine(exeDir, "ui", "AOOSTARController.UI.exe");
if (!File.Exists(uiExe))
{
    Console.Error.WriteLine("AOOSTAR Controller UI is missing. Please repair the installation.");
    return 2;
}

try
{
using var child = Process.Start(new ProcessStartInfo(uiExe)
{
    WorkingDirectory = Path.GetDirectoryName(uiExe),
    UseShellExecute = true,
});
return child is null ? 3 : 0;
}
catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
{
    Console.Error.WriteLine("Unable to start AOOSTAR Controller UI: " + ex.GetType().Name);
    return 3;
}

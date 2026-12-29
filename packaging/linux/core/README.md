# AOOSTAR Linux Core

**English** · [简体中文](#简体中文)

Use this library in a .NET 10 app on x86-64 Linux. For the desktop monitor, download the DEB, RPM or AppImage from the separate `aoostar-linux-preview` build.

Extract the whole kit. With the .NET 10 SDK, run the example from the extracted directory.

```sh
dotnet run --project example/Sample.csproj
```

The sample references both assemblies and prints one JSON snapshot. No GTK, administrator account or background service is needed. For continuous monitoring, reuse one `LinuxMonitor` instance. The first call waits 350 ms for a CPU baseline. Further calls use the change since the preceding sample. After a pause, call `await monitor.ReadAsync(restartInterval: true, cancellationToken: token)` once to establish a new CPU baseline. Cancellation stops a pending sample between reads. It cannot interrupt an operating system read already in progress. Driver readings are optional. Check for null and empty lists.

## 简体中文

这是面向 x86-64 Linux 的 .NET 10 开发包。桌面用户请下载 `aoostar-linux-preview` 里的 DEB、RPM 或 AppImage。

完整解压后，在装有 .NET 10 SDK 的 Linux 上进入解压目录，执行上面的命令。示例同时引用两个 DLL，只输出一份 JSON 快照。运行时不需要 GTK、管理员权限或后台服务。

连续监测时请复用同一个 `LinuxMonitor` 实例。首次读取会等待 350 毫秒建立 CPU 基线，后续按两次采样的差值计算占用率。暂停后，首次恢复请调用 `await monitor.ReadAsync(restartInterval: true, cancellationToken: token)` 重新建立 CPU 基线。取消令牌可在相邻读取之间停止采样，已经进入系统调用的读取需要等它返回。驱动未提供数据时，调用方需要处理空值或空列表。

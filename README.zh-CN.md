# AOOSTAR Controller Linux 版

> [!IMPORTANT]
> **开发中，当前仅提供只读监测预览。** 下一步优先适配 Ubuntu 上的 NEX 395，实机兼容性尚待验证。飞牛 fnOS 和 GEAK OS 的适配均未完成，暂缓开发。

[English](README.md) · **简体中文** · [Windows 主分支](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [飞牛 fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) · [geakOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/geakOS) · [安全政策](SECURITY.md)

[![Linux 预览版](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) [![ClamAV](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3Alinux)

**0.1.0-preview.4 · Linux x86-64 · 只读监测**

打开 **AOOSTAR 硬件监测**，即可查看 CPU、内存、根分区占用和系统开放的传感器读数。窗口每两秒刷新，可查看机型和 BIOS 日期、暂停采样、切换中英文或复制本地报告。运行只需普通账户，不会安装后台服务。

![AOOSTAR 硬件监测简体中文界面](docs/screenshots/linux/desktop-zh.png)

*截图来自 X11 下实际运行的 GTK 3 窗口，使用[模拟读数](tests/AOOSTAR.Linux.DesktopSmoke/Program.cs)。实际可见项目取决于主板和驱动。*

**预览版 4** 在暂停后重新计算 CPU 占用，跳过计数异常的采样区间。复制报告和导出的 HTML 现已包含显示接口，状态未知时会保留提示。

## 桌面使用

Linux 和 Windows 采用相同的左侧导航和总览布局。窗口边框、移动、最大化与缩放由 Linux 桌面环境管理。

| 页面 | 可以查看或操作的内容 |
| --- | --- |
| 系统总览、性能监控 | 处理器与内存、最近 60 次 CPU 采样、显卡 PCI 标识和驱动提供的显存占用 |
| 存储空间 | 根分区的总容量、已用量和当前账户可用量 |
| 散热监测、功耗监测 | 温度、风扇转速和功耗通道。请按驱动和传感器名称区分处理器、显卡和其他设备 |
| 屏幕信息 | 内核报告为已连接的显示接口，以及单独统计的 USB 小屏候选设备 |
| 设备信息、设置中心 | 系统和 BIOS 信息、软件版本、中英文、深浅色切换、暂停与继续 |

**快捷键**　`Ctrl+1` 至 `Ctrl+8` 按侧栏顺序切换页面，`Ctrl+P` 暂停或继续，`Ctrl+R` 复制文本报告，`Ctrl+L` 切换语言，`Ctrl+D` 切换主题。偏好设置只在当前会话生效。

## 选择安装包

登录 GitHub，打开最近一次成功的 [Linux 构建](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux)，在页面下方的 **Artifacts** 下载 **`aoostar-linux-preview`**，完整解压 ZIP。构建包保留 14 天。开发者可单独下载 [`aoostar-linux-core`](#嵌入-linux-监测核心)。

| 使用环境 | 文件 | 使用方式 |
| --- | --- | --- |
| Debian 或 Ubuntu 桌面 | `.deb` | `sudo apt install ./aoostar-linux_*_amd64.deb` |
| Fedora 桌面 | `.rpm` | `sudo dnf install ./aoostar-linux-*.x86_64.rpm` |
| 其他使用 glibc 的桌面系统 | `.AppImage` | 添加执行权限后，从文件管理器打开 |
| 使用 glibc 的无桌面主机 | `*-linux-x64.tar.gz` | 解压后在终端运行 |
| Alpine 等 musl 系统 | `*-linux-musl-x64.tar.gz` | 使用单独的 musl 运行包 |

安装前请在解压目录检查架构、C 运行库和文件校验值。按上表选择一种格式即可。

```sh
uname -m
ldd --version 2>&1 | head -n 2
sha256sum -c SHA256SUMS
```

### 打开桌面窗口

安装 DEB 或 RPM 后，在应用菜单中搜索 **AOOSTAR 硬件监测**，也可在终端运行 `aoostar-linux --desktop`。窗口使用 GTK 3，支持 X11 和 Wayland。如果系统缺少 GTK 3，请从发行版软件源安装对应运行库。Debian 12 使用 `libgtk-3-0`，Ubuntu 24.04 使用 `libgtk-3-0t64`，Fedora 使用 `gtk3`。桌面包和命令行运行包均已包含 .NET。

便携版可在下载目录执行以下命令。

```sh
chmod +x AOOSTAR-Monitor-*-x86_64.AppImage
./AOOSTAR-Monitor-*-x86_64.AppImage --desktop
```

系统没有 FUSE 时，可执行 `./AOOSTAR-Monitor-*-x86_64.AppImage --appimage-extract-and-run --desktop`，临时目录需允许执行。卸载时删除 AppImage 文件，或根据所安装的系统包执行 `sudo apt remove aoostar-linux` 或 `sudo dnf remove aoostar-linux`。

### 使用终端或导出报告

命令行无需 GTK 或桌面环境。musl 系统请把下面两处 `linux-x64` 换成 `linux-musl-x64`。解压后请保留整个目录。已安装 DEB 或 RPM 的用户可跳过前两行，直接运行 `aoostar-linux`，去掉命令开头的 `./`。

```sh
tar -xzf aoostar-*-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux --version
./aoostar-linux --json > snapshot.json
./aoostar-linux --zh --html > report.html
./aoostar-linux --zh --watch
```

按 **Ctrl+C** 结束持续监测。使用 `--jsonl` 可逐行输出连续采样的 JSON，省略模式参数则只输出一次文本快照。HTML 报告可离线打开。用 `--zh` 或 `--en` 指定语言。移除压缩包版时，删除解压目录和自行保存的报告即可。

## 如何判断数据是否可用

- CPU 占用按采样间隔计算，核心、线程和内存从 procfs 读取。容器可能看到宿主机总量。虚拟化标识可能被隐藏，未检测到标识也不能据此断定是物理机。
- 机型名称复用 AOOSTAR 机型目录，仅用于展示。识别到虚拟机或容器时，隐藏整机型号和 BIOS 日期。验证主板功能时请在宿主机运行。
- 从 [hwmon 接口](https://docs.kernel.org/hwmon/sysfs-interface.html) 获取温度、风扇转速、功耗，保留驱动和通道名。风扇实测为零时保留 0 RPM。缺失值显示为短横线，JSON 中为 `null`。跳过 `drivetemp` 驱动。
- 显卡显示 PCI 标识及驱动提供的占用和显存。USB 小屏仅按 `0416:90a1` 统计候选设备，不打开串口。
- 本版仅监测，未提供风扇、SMU、功耗、小屏或 BIOS 写入。Windows 机型表中的控制能力需要在 Linux 下逐项实测。

如需反馈，请先在本地检查报告，再附上系统、内核、机型、预期和实际读数，以及相关驱动和通道。程序不主动读取序列号、机器 ID 或主机名。厂商自定义标签可能含设备信息，分享前请检查。报告不会自动上传。

## 嵌入 Linux 监测核心

从同一次构建下载 **`aoostar-linux-core`**，完整解压，在安装了 .NET 10 SDK 的 Linux 上运行 `dotnet run --project example/Sample.csproj`。开发包包含核心库、共享机型库及[示例](packaging/linux/core/README.md#简体中文)，不依赖桌面程序。

在 .NET 10 项目中引用 `src/AOOSTAR.Linux.Core/AOOSTAR.Linux.Core.csproj`，复用同一个采样器计算 CPU 占用。根分区的已用容量按总量减空闲量计算，普通账户可用空间可能更少。

```csharp
var monitor = new AOOSTAR.Linux.LinuxMonitor();
var snapshot = await monitor.ReadAsync();
Console.WriteLine(snapshot.ToJson());
```

## 从源码构建

构建机需要 .NET 10 SDK 和 Python 3.9 或更高版本。

```sh
git clone --branch linux --single-branch https://github.com/Sasakisaku114514/AOOSTAR-Controller.git
cd AOOSTAR-Controller
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
python3 tools/package-linux-core.py
python3 tools/package-linux.py
```

两个脚本分别生成 `artifacts/linux-core/` 开发包，以及 `dist/` 中的两份运行包和 `SHA256SUMS`。要继续生成 DEB、RPM、AppImage，请在 Ubuntu x86-64 构建机安装 `rpm squashfs-tools desktop-file-utils curl` 后运行 `bash packaging/linux/build.sh`。

仓库保留了历史 Windows 源文件。此分支的 [AOOSTAR.slnx](AOOSTAR.slnx) 只构建 [Linux 监测核心](src/AOOSTAR.Linux.Core)、[共享机型库](src/AOOSTAR.Domain)、[桌面和命令行程序](src/AOOSTAR.Linux) 及测试，不打包 Windows 界面、设备服务或驱动。

## 验证范围

| 环境 | 已覆盖的检查 |
| --- | --- |
| Ubuntu 24.04 构建机 | 监测与导出、独立开发包示例、虚拟 X11 桌面交互、Wayland 窗口启动、AppImage 解压运行 |
| Debian 12 和 Fedora 43 容器 | 系统包安装、命令行运行、完整性校验和卸载 |
| Debian 12 和 Alpine 容器 | 普通账户、只读文件系统、无网络环境下的 JSON 采样 |

以上自动化检查无法验证特定主板传感器或所有桌面发行版。PVE 可通过 `pveKernel` 字段识别带 `-pve` 后缀的内核，宿主机适配仍待实测。NAS 平台进度请分别查看 [飞牛 fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/fnOS/README.zh-CN.md) 和 [GEAK OS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/geakOS/README.zh-CN.md)。

[构建流程](.github/workflows/linux.yml) · [核心测试](tests/AOOSTAR.Linux.Tests) · [桌面测试](packaging/linux/desktop-test.sh) · [许可协议](LICENSE)

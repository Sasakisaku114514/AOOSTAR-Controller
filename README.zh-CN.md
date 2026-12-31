# AOOSTAR Controller Linux 版

> [!IMPORTANT]
> **开发中。** 通用包提供硬件监测和桌面功能。风扇与功耗控制已在一台单独部署了[控制服务](packaging/linux/control/README.md)的 Ubuntu NEX 395 上验证。飞牛 fnOS 和 GEAK OS 暂缓开发。

[English](README.md) · **简体中文** · [Windows 主分支](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [飞牛 fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) · [geakOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/geakOS) · [安全政策](SECURITY.md)

[![Linux 预览版](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) [![ClamAV](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3Alinux)

**0.1.0-preview.4 · Linux x86-64 · 开发分支**

打开 **AOOSTAR 硬件监测**，即可查看 CPU、内存、显卡、存储和系统开放的传感器读数。可在设置中心选择语言、主题和刷新间隔。桌面端以普通账户运行，通用包不安装硬件服务或内核驱动。

![AOOSTAR 硬件监测简体中文界面](docs/screenshots/linux/desktop-zh.png)

*截图来自 X11 下实际运行的 GTK 3 窗口，使用[模拟读数](tests/AOOSTAR.Linux.DesktopSmoke/Program.cs)。实际可见项目取决于主板和驱动。*

## NEX 395 功率管理与风扇联动

![Ubuntu 功率管理简体中文界面](docs/screenshots/linux/power-zh-CN.png)

按 `Ctrl+5` 打开**功率管理**。选择安静、平衡或性能会立即应用对应档位，并联动风扇。选择自定义后可以调整瓦数，点击**应用**才会更新功耗和散热策略，点击**取消**则保留当前档位。顶部显示实测功率和温度，点**功耗详情**可查看曲线和各传感器读数。

**开机恢复功耗设置**决定下次开机是否恢复功耗。风扇开机策略可在设置中心（`Ctrl+8`）单独设置。进入风扇控制（`Ctrl+4`）单独切换曲线时，功耗保持不变。[查看桌面功能及验证范围](docs/LINUX-PARITY.md)

## 桌面使用

Linux 和 Windows 采用相同的左侧导航和总览布局。窗口边框、移动、最大化与缩放由 Linux 桌面环境管理。

| 页面 | 可以查看或操作的内容 |
| --- | --- |
| 系统总览、性能监控 | 处理器与内存、最近 60 次 CPU 采样、显卡 PCI 标识和驱动提供的显存占用 |
| 存储空间 | 总容量、已用量、可用量、物理盘、分区及系统提供的 SMART 缓存 |
| 风扇控制、功率管理 | 温度、风扇转速和功耗。未连接控制服务时显示监测数据及 Linux 提供的系统电源模式 |
| 屏幕信息 | 内核报告为已连接的显示接口，以及单独统计的 USB 小屏候选设备 |
| 设备信息、设置中心 | 系统和 BIOS 信息、软件版本、七种语言、深浅色切换、暂停与继续 |

**快捷键**　`Ctrl+1` 至 `Ctrl+8` 按侧栏顺序切换页面，`Ctrl+P` 暂停或继续，`Ctrl+R` 复制文本报告，`Ctrl+L` 切换简体中文和英文，`Ctrl+D` 切换主题。偏好设置保存在本地。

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
- 命令行采样保持只读。可选控制服务要求主板、BIOS 和驱动与实测配置匹配，手动选择机型不会授予硬件控制权限。暂不支持 USB 小屏或 BIOS 写入。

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
| NEX 395，Ubuntu 26.04.1 LTS，BIOS 1.03 | 单台实机验证三档预设、自定义功耗、风扇联动、开机策略、重启恢复和恢复设备默认设置 |
| Ubuntu 24.04 构建机 | 监测与导出、独立开发包示例、虚拟 X11 桌面交互、Wayland 窗口启动、AppImage 解压运行 |
| Debian 12 和 Fedora 43 容器 | 系统包安装、命令行运行、完整性校验和卸载 |
| Debian 12 和 Alpine 容器 | 普通账户、只读文件系统、无网络环境下的 JSON 采样 |

以上自动化检查无法验证特定主板传感器或所有桌面发行版。PVE 可通过 `pveKernel` 字段识别带 `-pve` 后缀的内核，宿主机适配仍待实测。NAS 平台进度请分别查看 [飞牛 fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/fnOS/README.zh-CN.md) 和 [GEAK OS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/geakOS/README.zh-CN.md)。

[构建流程](.github/workflows/linux.yml) · [核心测试](tests/AOOSTAR.Linux.Tests) · [桌面测试](packaging/linux/desktop-test.sh) · [许可协议](LICENSE)

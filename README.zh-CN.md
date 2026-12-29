# AOOSTAR Controller Linux 版

[English](README.md) · **简体中文** · [Windows 主分支](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [飞牛 fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) · [geakOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/geakOS) · [安全政策](SECURITY.md)

[![Linux 预览版](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) [![ClamAV](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=linux)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3Alinux)

**0.1.0-preview.2 · x86-64 · 只读监测**

打开应用菜单中的 **AOOSTAR 硬件监测**，查看 CPU、内存、根分区、显卡和传感器。窗口每两秒刷新，可暂停、切换中英文及复制报告。桌面使用系统 GTK 3，支持 X11 和 Wayland。无桌面系统可直接使用命令行，无需 GTK、预装 .NET 或管理员权限。程序不安装后台服务、不监听端口、不写入硬件。

## 下载和运行

登录 GitHub，在 [Linux 预览版构建记录](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux) 中选择成功的构建，下载 `aoostar-linux-preview` 并解压 ZIP。构建产物保留 14 天，也可以按下文自行编译。在解压后的目录中检查架构、C 运行库和校验值。

```sh
uname -m
ldd --version 2>&1 | head -n 2
sha256sum -c SHA256SUMS
```

| 目标系统 | 选用包 | 适配进度 |
| --- | --- | --- |
| Ubuntu、Debian x86-64 | glibc 用 `linux-x64` | GTK 桌面、终端和本地报告。传感器取决于具体主板和驱动 |
| Proxmox VE（PVE） | 宿主机用 `linux-x64` | 单独记录运行中的内核及 `-pve` 标识，待宿主机实测 |
| 飞牛 fnOS、geakOS、其他定制 NAS 系统 | 根据 x86-64 设备实际运行库选包 | 待实机核对系统、内核、权限、传感器和 USB 设备 |
| Alpine 等 musl 环境 | `linux-musl-x64` | 独立运行包，精简系统可能缺少基础动态库 |

## 选择使用方式

**1. 系统安装包**　按宿主机选择一种包。安装时不会启动后台服务，运行监测时使用普通账户。

| 系统 | 安装 | 卸载 |
| --- | --- | --- |
| Debian / Ubuntu | `sudo apt install ./aoostar-linux_*_amd64.deb` | `sudo apt remove aoostar-linux` |
| Fedora | `sudo dnf install ./aoostar-linux-*.x86_64.rpm` | `sudo dnf remove aoostar-linux` |

桌面缺少 GTK 3 时，请从系统软件源安装对应的运行库。可用 `--zh` 或 `--en` 指定显示语言。终端和 JSON 输出不依赖图形会话。

```sh
aoostar-linux --desktop
aoostar-linux --watch
aoostar-linux --jsonl
```

**2. AppImage 免安装版**　适用于 glibc x86-64 环境。通过终端启动。没有 FUSE 时可改用最后一条命令，临时目录须允许执行程序。删除 AppImage 即可移除。

```sh
chmod +x AOOSTAR-Monitor-*-x86_64.AppImage
./AOOSTAR-Monitor-*-x86_64.AppImage --desktop
./AOOSTAR-Monitor-*-x86_64.AppImage --appimage-extract-and-run --desktop
```

**备用压缩包**　用于 musl 或受限的 NAS 系统。以下以 glibc 为例。musl 环境将压缩包名和目录名中的 `linux-x64` 都替换为 `linux-musl-x64`。请保留整个解压目录，使用普通用户在允许执行程序的位置运行。

```sh
tar -xzf aoostar-0.1.0-preview.2-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux --zh
./aoostar-linux --json > snapshot.json
./aoostar-linux --zh --html > report.html
./aoostar-linux --zh --watch
```

持续监控每两秒刷新一次，按 Ctrl+C 结束。网页报告是单次快照，可复制到电脑上离线查看。移除时删除解压目录和自行保存的报告即可。

## 如何判断数据是否可用

- CPU 占用按采样间隔计算，核心、线程和内存从 procfs 读取。容器可能看到宿主机总量。虚拟化标识可能被隐藏，未检测到标识也不能据此断定是物理机。
- 机型名称复用 AOOSTAR 机型目录，仅用于展示。识别到虚拟机或容器时，隐藏整机型号和 BIOS 日期。验证主板功能时请在宿主机运行。
- 从 [hwmon 接口](https://docs.kernel.org/hwmon/sysfs-interface.html) 获取温度、风扇转速、功耗，保留驱动和通道名。风扇实测为零时保留 0 RPM。缺失值显示为短横线，JSON 中为 `null`。跳过 `drivetemp` 驱动。
- 显卡显示 PCI 标识及驱动提供的占用和显存。USB 小屏仅按 `0416:90a1` 统计候选设备，不打开串口。
- 本版仅监测，未提供风扇、SMU、功耗、小屏或 BIOS 写入。Windows 机型表中的控制能力需要在 Linux 下逐项实测。

如需反馈，请先在本地检查报告，再附上系统、内核、机型、预期和实际读数，以及相关驱动和通道。程序不主动读取序列号、机器 ID 或主机名。厂商自定义标签可能含设备信息，分享前请检查。报告不会自动上传。

## 嵌入 Linux 监测核心

在 .NET 10 项目中引用 `src/AOOSTAR.Linux.Core/AOOSTAR.Linux.Core.csproj`，复用同一个采样器计算 CPU 占用。根分区的已用容量按总量减空闲量计算，普通账户可用空间可能更少。

```csharp
var monitor = new AOOSTAR.Linux.LinuxMonitor();
var snapshot = await monitor.ReadAsync();
Console.WriteLine(snapshot.ToJson());
```

## 从源码构建

构建机需要 .NET 10 SDK 和 Python 3.9 或更高版本。本分支解决方案只加载 [Linux 监测核心](src/AOOSTAR.Linux.Core)、共享机型库、桌面及命令行入口和测试。

```sh
git clone --branch linux --single-branch https://github.com/Sasakisaku114514/AOOSTAR-Controller.git
cd AOOSTAR-Controller
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
python3 tools/package-linux.py
```

Python 脚本在 `dist/` 生成两份压缩包和 `SHA256SUMS`。要生成 DEB、RPM 和 AppImage，在 Ubuntu x86-64 安装 `rpm squashfs-tools desktop-file-utils curl`，再执行 `bash packaging/linux/build.sh`。脚本校验固定版本的 AppImage 加载器和许可文件。持续集成在 Ubuntu 运行监控测试，并在普通用户权限的 Debian 和 Alpine 容器中试运行两个压缩包。另在 Debian 和 Fedora 测试安装和卸载，并以解压模式验证 AppImage。X11 和 Wayland 使用虚拟显示器验证。界面截图来自独立测试程序的模拟数据，不上传构建机报告。

下一步优先验证 NAS 和 PVE 宿主机，核对各主板的传感器对应关系，再单独联调 GEM12 和 WTR Max 的 USB 小屏。硬件控制需要逐机型验证。

[许可协议](LICENSE) · [Linux 源码](src/AOOSTAR.Linux) · [测试](tests/AOOSTAR.Linux.Tests)

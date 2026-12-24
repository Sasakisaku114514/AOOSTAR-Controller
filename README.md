# AOOSTAR-Controller

**AOOSTAR-Controller** 是面向 AOOSTAR（天钡）迷你主机的 Windows 11 控制中心。你可以实时查看硬件负载、温度和风扇转速，并在兼容机型上自定义风扇曲线、调节处理器功率。

在 G-FLIP 上，机身的 **5 英寸触控屏** 还能变成独立仪表盘。全屏游戏时，直接在小屏上查看 CPU 温度、GPU 占用率和功率档位，主屏可以一直留给游戏。

| 四季时钟与硬件读数 | 电竞仪表盘 |
| :---: | :---: |
| ![冬季时钟与硬件监控面板](docs/winter.png) | ![平衡模式下的 CPU、内存和 GPU 仪表盘](docs/balanced-demo.png) |

*截图使用演示数据。*

## 主要功能

- **硬件监控**　查看 CPU、GPU、内存占用及存储健康信息。多显卡设备可指定显示某张显卡，也可轮换显示。
- **散热与功率**　选择安静、平衡或性能档位，按温度绘制风扇曲线，或在设备允许的范围内设置处理器功率。
- **自定义小窗**　选择读数、调整排列，搭配个人照片、四季壁纸或电竞仪表盘。没有内置副屏时也能在桌面使用。
- **本地运行**　硬件监控无需登录。账号、反馈与版本查询使用单独配置的可选服务。

[机型目录](src/AOOSTAR.Domain/MachineCatalog.cs)涵盖 G-FLIP、GEM、MACO、NEX 等系列。风扇、功率和触控功能取决于实际硬件、固件和服务状态。选择机型不会授予写入权限。

## 安装前请读

**社区测试版 EXE 没有 Windows 代码签名。** Windows 可能显示“未知发布者”或阻止运行。你可以只阅读源码，也可以自行构建。请先确认来源并核对下载文件的 SHA-256。无法确认来源、校验结果不符或系统阻止运行时，请取消安装，保留系统安全设置。

安装需要管理员权限，会注册 Agent 和 Guardian 后台服务，用于硬件监测、控制和保护。如果 PawnIO 驱动未就绪，安装器会在你同意后尝试安装随包提供的官方驱动。卸载应用时会保留该驱动。社区版不会向 Windows 受信任根或受信任的发布者证书库添加证书。

确认框默认选择“否”。若已安装其他渠道的 AOOSTAR Controller，请先用原版本的卸载程序卸载。详细的[安装说明与构建步骤](docs/COMMUNITY.md)包含校验命令和安装范围。

## 源码构建

本仓库提供 Beta 版源码和部分单元测试。建议使用 Windows 11 x64、.NET 10 SDK、Rust stable 的 MSVC 工具链，以及带 C++ 构建工具和 Windows SDK 的 Visual Studio Build Tools。

在仓库根目录打开 PowerShell，构建 .NET 服务、WPF 宿主、安装器外壳和可选的 ASP.NET Core 服务。

```powershell
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
```

Rust 桌面和触控界面可以单独构建和预览。最后一条命令打开紧凑小窗，去掉 `-- --compact` 可预览桌面。

```powershell
Set-Location src/AOOSTAR.RustUI
cargo test --locked
cargo run --locked -- --compact
```

单独预览时未连接设备服务，部分读数和控制项不可用。编译不会安装驱动或注册系统服务。完整硬件控制依赖已配置的设备服务、权限验证及匹配的驱动，请保留硬件检测与温度保护。

本源码版使用[通用仪表图标](tools/Build-CommunityAssets.ps1)，不附带厂商品牌图稿、签名私钥、整机出厂配置、驱动安装包或 CrystalDiskInfo 程序。常规构建只生成安装器外壳。制作完整社区安装包请使用 [Build-Community.ps1](tools/Build-Community.ps1)。部分源文件的注释引用内部设计记录，这些记录不随源码发布。

## 致谢

感谢 **[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)** 社区、**[Blacktempel](https://github.com/Blacktempel)**、**[namazso](https://github.com/namazso)**、**[hiyohiyo](https://github.com/hiyohiyo/CrystalDiskInfo)** 和 **[RyzenAdj](https://github.com/FlyGoat/RyzenAdj)** 的贡献者为硬件监控、设备访问和平台研究提供的工具与资料。

感谢 **[hakihakii（Lumoswitch）](https://github.com/hakihakii/bibibobo)** 的 bibibobo 音效算法、**[Emil Ernerfeldt](https://github.com/emilk/egui)** 与 egui 社区的界面框架，以及 .NET、Rust、Serde、image-rs 和 SQLite 等项目的开发者与维护者。

[第三方组件声明](THIRD-PARTY-NOTICES.md) · [依赖版本、作者与许可清单](docs/DEPENDENCIES.md)

## 许可范围

本源码版中由项目贡献者持有版权并有权按本协议发布的原创代码和文档，采用 **[MIT + NO CLAUDE（MITNC-1.0）](LICENSE)**，标识为 `LicenseRef-MITNC-1.0`。这是含特定主体排除条款的源码可用许可，未获 OSI 开源认证。第 2 条说明了 Anthropic 相关限制以及独立开发者选择工具的条件。

**单独授权的文件**包括 [bibibobo 的 C# 移植](src/AOOSTAR.Domain/BibiBobo.cs)和 [AOOSTAR Gauge 字体与构建脚本](src/AOOSTAR.RustUI/fonts/)，均保留各自的 MIT 许可。第三方组件按上游条款授权，MITNC 的附加限制不适用于这些材料。产品名称与商标权归各自权利人所有。

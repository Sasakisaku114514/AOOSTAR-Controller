# 第三方声明与致谢

[English](THIRD-PARTY-NOTICES.en.md) · **简体中文** · [项目首页](README.zh-CN.md)

以下按实际用途区分随仓库提供的文件、构建时还原的依赖和外部工具。感谢各项目的作者及贡献者。本页列出上游关系，不代表这些作者参与了本项目的开发或为其背书。

## 随源码提供的独立许可文件

| 材料 | 作者与来源 | 适用许可 |
|---|---|---|
| [BibiBobo.cs](src/AOOSTAR.Domain/BibiBobo.cs) | Copyright (c) 2026 hakihakii (Lumoswitch) · [bibibobo](https://github.com/hakihakii/bibibobo) 的 C# 移植，桌面与安装器共用 | [MIT 全文](licenses/bibibobo-MIT.txt)，文件头亦保留声明 |
| [AOOSTAR Gauge](src/AOOSTAR.RustUI/fonts/) | Copyright (c) 2026 AOOSTAR Controller contributors · 本项目的仪表数字字体、字形构建脚本 | [MIT 全文](src/AOOSTAR.RustUI/fonts/LICENSE-MIT.txt) |

上述文件保留其 MIT 授权。根目录的 [MITNC-1.0](LICENSE) 仅适用于本版有权如此许可的原创部分。感谢 [The Shop](https://github.com/the-shop/mitnc) 提供许可模板。根许可没有为第三方作品或商标另行授予权利。

## 硬件监控

下表链接到 NuGet 元数据记录的对应源码提交。构建时通过包管理器引用，下列库的二进制文件不随本源码仓库提供。

| 项目 | 版本 | 作者或维护者 | 许可和用途 |
|---|---|---|---|
| [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701) | 0.9.6 | LibreHardwareMonitor 贡献者 | MPL-2.0，采集传感器、访问硬件 |
| [BlackSharp.Core](https://github.com/Blacktempel/BlackSharp/tree/c70b735c6cec123ee8a046ac4a0bc6c606f52cf0) | 1.0.7 | Blacktempel 及贡献者 | MPL-2.0，通用组件 |
| [DiskInfoToolkit](https://github.com/Blacktempel/DiskInfoToolkit/tree/25319eae5781e75bcf141e844ceab2afe94d40ea) | 1.1.2 | Blacktempel 及贡献者 | MPL-2.0，磁盘信息 |
| [RAMSPDToolkit-NDD](https://github.com/Blacktempel/RAMSPDToolkit/tree/3b47b960e0830fef344624ad5e389675d5f0a1ce) | 1.4.2 | Blacktempel 及贡献者 | MPL-2.0，内存 SPD 信息 |
| [HidSharp](https://www.nuget.org/packages/HidSharp/2.6.4) | 2.6.4 | Copyright 2010–2025 James F. Bellinger | Apache-2.0，HID 访问 |
| [Mono.Posix.NETStandard](https://www.nuget.org/packages/Mono.Posix.NETStandard/1.0.0) | 1.0.0 | Microsoft 与 Mono 贡献者 | MIT，平台接口 |

分发含 MPL 组件的可执行文件时，请按 [MPL 2.0 第 3 条](https://www.mozilla.org/en-US/MPL/2.0/) 告知接收方如何取得相应版本的受保护源码，包括适用的修改。请随实际发行物保留各组件所要求的许可、版权声明与 NOTICE。

## 界面、运行时与工具链

| 项目 | 作者与用途 | 许可 |
|---|---|---|
| [.NET](https://github.com/dotnet/runtime)、[WPF](https://github.com/dotnet/wpf)、[ASP.NET Core](https://github.com/dotnet/aspnetcore)、[Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | .NET Foundation、Microsoft 及贡献者，应用运行时、桌面宿主与可选服务 | MIT |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw)、[SQLite](https://www.sqlite.org/copyright.html) | Eric Sink 及 SQLite 项目贡献者，数据库访问 | 包装库 Apache-2.0，SQLite 核心由作者置于公有领域 |
| [egui / eframe](https://github.com/emilk/egui) | Emil Ernerfeldt 及贡献者，Rust 桌面与小屏 | MIT OR Apache-2.0 |
| [epaint_default_fonts](https://docs.rs/crate/epaint_default_fonts/0.31.1/source/fonts/) | Hack、Noto Emoji、Ubuntu Light、emoji-icon-font 及各自作者 | 包声明为 (MIT OR Apache-2.0) AND OFL-1.1 AND Ubuntu-font-1.0。字体原始声明见包内文件 |
| [ab_glyph](https://github.com/alexheretic/ab-glyph) | Alex Butler 及贡献者，字形渲染 | Apache-2.0 |
| [Serde](https://github.com/serde-rs/serde)、[serde_json](https://github.com/serde-rs/json)、[image](https://github.com/image-rs/image) | Erick Tryzelaar、David Tolnay、image-rs 团队及贡献者，数据交换与图片处理 | MIT OR Apache-2.0 |
| [windows-sys](https://github.com/microsoft/windows-rs)、[raw-window-handle](https://github.com/rust-windowing/raw-window-handle)、[winresource](https://github.com/BenjaminRi/winresource) | Microsoft、rust-windowing、Max Resch 等，平台接口、窗口句柄和资源构建 | 分别为 MIT OR Apache-2.0、MIT OR Apache-2.0 OR Zlib、MIT |
| [XamlMcp.Wpf](https://www.nuget.org/packages/XamlMcp.Wpf/1.0.0-preview.3) | Rahul TR，Debug 界面检查 | Apache-2.0 |
| [xUnit.net](https://github.com/xunit/xunit)、[FsCheck](https://github.com/fscheck/FsCheck)、[Coverlet](https://github.com/coverlet-coverage/coverlet)、[fontTools](https://github.com/fonttools/fonttools) | 测试、性质验证、覆盖率与字体重建 | 分别为 Apache-2.0、BSD-3-Clause、MIT、MIT。附属组件见各项目声明 |

详细版本及传递依赖见[依赖与贡献者索引](docs/DEPENDENCIES.md)。社区版安装器在安装目录的 `config` 目录中提供本声明、项目许可和 `licenses` 文件夹，其中包含运行时及字体许可、第三方声明和 `INDEX.txt`。可从上方硬件监控表的项目链接取得本版使用的未修改 MPL 组件的对应源码，许可全文见 [MPL 2.0](licenses/MPL-2.0.txt)。

社区 EXE 另含 Microsoft Visual C++ x64 运行库文件 `vcruntime140.dll`、`vcruntime140_1.dll` 和 namazso 的官方 PawnIO 2.2.0 安装器，均按各自上游条款使用。安装器会检查这些文件的 Windows 签名，驱动安装器还会比对固定的 SHA-256。源码压缩包不附带这些二进制文件。若自行再分发，请核对 [Microsoft 的 Visual C++ 再发行说明](https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files) 和下方 PawnIO 发行条件。

## 外部程序与技术参考

- **[PawnIO](https://pawnio.eu/)** 由 namazso 及贡献者维护。感谢 [PawnIO](https://github.com/namazso/PawnIO)、[PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) 和 PawnIOLib。程序从 LibreHardwareMonitor 读取 RyzenSMU 模块。开源驱动使用 GPL v2 或更高版本并含接口例外，模块和用户态库见相应 LGPL 条款。官方签名二进制有[单独的发行说明](https://github.com/namazso/PawnIO.Modules/wiki/Using-PawnIO-Modules#licensing-considerations)。本仓库不提供驱动安装器。
- **[CrystalDiskInfo](https://github.com/hiyohiyo/CrystalDiskInfo)** 由 hiyohiyo（Crystal Dew World）及贡献者开发。旧版调用接口与报告解析器保留为兼容性测试资料，不编入当前服务。当前版本直接向 Windows 查询硬盘健康信息，无需运行 CrystalDiskInfo。主程序采用 [MIT](https://crystalmark.info/en/software/crystaldiskinfo/crystaldiskinfo-license/)。本仓库未附带 Shizuku 版可执行文件、主题、语音、配套 DLL 或真实磁盘记录。
- **[RyzenAdj](https://github.com/FlyGoat/RyzenAdj)** 由 FlyGoat 及贡献者维护，采用 LGPL-3.0。感谢其公开的处理器功率接口与数据布局资料。[SmuMailbox.cs](src/AOOSTAR.Adapters.Smu/PawnIo/SmuMailbox.cs) 和 [PowerDefaults.cs](src/AOOSTAR.Domain/Power/PowerDefaults.cs) 标出了参考位置。此源码包未附带 RyzenAdj 的 C 源文件、摘录或二进制文件。

## 小屏动图借物说明

USB 小屏《AI 娘一起上班》系列动图的角色造型参考了 **ZipZipPipe** 在哔哩哔哩发布的[《所有的AI们，和OpenCode》](https://www.bilibili.com/opus/1233069202138464289)。工作室场景和角色动作是为小屏重新创作的。仓库和社区版安装包均未收录原图或动图。

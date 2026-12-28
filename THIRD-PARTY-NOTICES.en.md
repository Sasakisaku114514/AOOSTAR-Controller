# Third-party notices and credits

**English** · [简体中文](THIRD-PARTY-NOTICES.md) · [Project overview](README.md) · [Dependency index](docs/DEPENDENCIES.en.md)

We thank the authors and contributors of the projects below. This page distinguishes files included in the repository, dependencies restored at build time and external tools. Acknowledging an upstream project does not imply that its authors helped develop or endorse AOOSTAR Controller.

## Separately licensed files included with the source

| Material | Author and origin | License |
| --- | --- | --- |
| [BibiBobo.cs](src/AOOSTAR.Domain/BibiBobo.cs) | Copyright (c) 2026 hakihakii (Lumoswitch) · C# port of [bibibobo](https://github.com/hakihakii/bibibobo), shared by the desktop app and installer | [MIT license](licenses/bibibobo-MIT.txt). The file header also retains the notice. |
| [AOOSTAR Gauge](src/AOOSTAR.RustUI/fonts/) | Copyright (c) 2026 AOOSTAR Controller contributors · The project's numeric gauge font and glyph generation scripts | [MIT license](src/AOOSTAR.RustUI/fonts/LICENSE-MIT.txt) |

These files retain their MIT licenses. The [MITNC-1.0 license](LICENSE) at the repository root applies only to original work that this project has the right to license under those terms. Thanks to [The Shop](https://github.com/the-shop/mitnc) for the license template. The root license grants no additional rights to third-party works or trademarks.

## Hardware monitoring

The table links to the source revisions recorded in NuGet metadata or to the corresponding package pages. The package manager restores these libraries during the build. This source repository does not include their binaries.

| Project | Version | Author or maintainer | License and use |
| --- | --- | --- | --- |
| [LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/tree/3d331e3370efb858411f19511373eff65a218701) | 0.9.6 | LibreHardwareMonitor contributors | MPL-2.0 · Sensor readings and hardware access |
| [BlackSharp.Core](https://github.com/Blacktempel/BlackSharp/tree/c70b735c6cec123ee8a046ac4a0bc6c606f52cf0) | 1.0.7 | Blacktempel and contributors | MPL-2.0 · Shared utilities |
| [DiskInfoToolkit](https://github.com/Blacktempel/DiskInfoToolkit/tree/25319eae5781e75bcf141e844ceab2afe94d40ea) | 1.1.2 | Blacktempel and contributors | MPL-2.0 · Drive information |
| [RAMSPDToolkit-NDD](https://github.com/Blacktempel/RAMSPDToolkit/tree/3b47b960e0830fef344624ad5e389675d5f0a1ce) | 1.4.2 | Blacktempel and contributors | MPL-2.0 · Memory SPD data |
| [HidSharp](https://www.nuget.org/packages/HidSharp/2.6.4) | 2.6.4 | Copyright 2010–2025 James F. Bellinger | Apache-2.0 · HID access |
| [Mono.Posix.NETStandard](https://www.nuget.org/packages/Mono.Posix.NETStandard/1.0.0) | 1.0.0 | Microsoft and Mono contributors | MIT · Platform APIs |

When distributing executables that include MPL components, follow [Section 3 of the MPL 2.0](https://www.mozilla.org/en-US/MPL/2.0/) and tell recipients how to obtain the corresponding covered source for those versions, including any applicable modifications. Include the license texts, copyright notices and NOTICE files required by each component in the distribution.

## User interface, runtimes and tools

| Project | Authors and use | License |
| --- | --- | --- |
| [.NET](https://github.com/dotnet/runtime), [WPF](https://github.com/dotnet/wpf), [ASP.NET Core](https://github.com/dotnet/aspnetcore), [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | .NET Foundation, Microsoft and contributors · Application runtime, desktop host and optional services | MIT |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw), [SQLite](https://www.sqlite.org/copyright.html) | Eric Sink and SQLite project contributors · Database access | Apache-2.0 for the wrapper. The authors placed the SQLite core in the public domain. |
| [egui / eframe](https://github.com/emilk/egui) | Emil Ernerfeldt and contributors · Rust desktop and small-screen interfaces | MIT OR Apache-2.0 |
| [epaint_default_fonts](https://docs.rs/crate/epaint_default_fonts/0.31.1/source/fonts/) | Hack, Noto Emoji, Ubuntu Light, emoji-icon-font and their respective authors | The package declares (MIT OR Apache-2.0) AND OFL-1.1 AND Ubuntu-font-1.0. See the files in the package for the original font notices. |
| [ab_glyph](https://github.com/alexheretic/ab-glyph) | Alex Butler and contributors · Glyph rendering | Apache-2.0 |
| [Serde](https://github.com/serde-rs/serde), [serde_json](https://github.com/serde-rs/json), [image](https://github.com/image-rs/image) | Erick Tryzelaar, David Tolnay, the image-rs team and contributors · Data exchange and image processing | MIT OR Apache-2.0 |
| [windows-sys](https://github.com/microsoft/windows-rs), [raw-window-handle](https://github.com/rust-windowing/raw-window-handle), [winresource](https://github.com/BenjaminRi/winresource) | Microsoft, rust-windowing, Max Resch and others · Platform APIs, window handles and resource compilation | MIT OR Apache-2.0, MIT OR Apache-2.0 OR Zlib, and MIT, respectively |
| [XamlMcp.Wpf](https://www.nuget.org/packages/XamlMcp.Wpf/1.0.0-preview.3) | Rahul TR · UI inspection in Debug builds | Apache-2.0 |
| [xUnit.net](https://github.com/xunit/xunit), [FsCheck](https://github.com/fscheck/FsCheck), [Coverlet](https://github.com/coverlet-coverage/coverlet), [fontTools](https://github.com/fonttools/fonttools) | Testing, property-based checks, code coverage and font generation | Apache-2.0, BSD-3-Clause, MIT and MIT, respectively. See each project's notices for additional components. |

The [dependency and contributor index](docs/DEPENDENCIES.en.md) lists versions and transitive dependencies. The community installer places the notices, project license and a `licenses` folder under `config` in the installation directory. The folder includes runtime and font licenses, third-party notices and `INDEX.txt`. The [hardware monitoring table](#hardware-monitoring) links to the corresponding source for the unmodified MPL components used in this build. See the [full MPL 2.0 text](licenses/MPL-2.0.txt).

The community EXE also includes the Microsoft Visual C++ x64 runtime files `vcruntime140.dll` and `vcruntime140_1.dll`, plus namazso's official PawnIO 2.2.0 installer. Each is subject to its own upstream terms. The installer checks the Windows signatures on these files and compares the driver installer against a pinned SHA-256 hash. The source archive excludes these binaries. Before redistributing them, review [Microsoft's Visual C++ redistribution guidance](https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files) and the PawnIO distribution terms below.

## External programs and technical references

- **[PawnIO](https://pawnio.eu/)** is maintained by namazso and contributors. Thanks to [PawnIO](https://github.com/namazso/PawnIO), [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) and PawnIOLib. The app reads the RyzenSMU module from LibreHardwareMonitor. The open-source driver uses GPL v2 or later with an interface exception. See the applicable LGPL terms for the modules and user-mode library. The official signed binaries have [separate distribution terms](https://github.com/namazso/PawnIO.Modules/wiki/Using-PawnIO-Modules#licensing-considerations). This repository does not include the driver installer.
- **[CrystalDiskInfo](https://github.com/hiyohiyo/CrystalDiskInfo)** is developed by hiyohiyo (Crystal Dew World) and contributors. The legacy integration and report parser remain as compatibility test material and are excluded from the current service. The controller queries Windows directly for drive health, so CrystalDiskInfo does not need to run. The main CrystalDiskInfo program uses the [MIT license](https://crystalmark.info/en/software/crystaldiskinfo/crystaldiskinfo-license/). This repository includes no Shizuku edition executable, themes, voices, companion DLLs or real drive records.
- **[RyzenAdj](https://github.com/FlyGoat/RyzenAdj)** is maintained by FlyGoat and contributors under LGPL-3.0. We thank the project for its public information on CPU power interfaces and data layouts. [SmuMailbox.cs](src/AOOSTAR.Adapters.Smu/PawnIo/SmuMailbox.cs) and [PowerDefaults.cs](src/AOOSTAR.Domain/Power/PowerDefaults.cs) identify the references. This source package contains no RyzenAdj C source files, excerpts or binaries.

## USB panel artwork credits

The character designs in the *AI at Work* GIFs for the USB panel are based on the illustrations shared by **ZipZipPipe** in [所有的AI们，和OpenCode](https://www.bilibili.com/opus/1233069202138464289) on Bilibili. The studio scenes and animation are adaptations made for the panel. Neither the repository nor the community installer includes the original illustrations or the GIFs.

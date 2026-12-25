# Dependencies and contributors

**English** · [简体中文](DEPENDENCIES.md) · [Project overview](../README.md) · [Third-party notices](../THIRD-PARTY-NOTICES.en.md)

Thank you to the authors and maintainers of the projects below. The author column uses package metadata. Where no individual author is listed, the entry points to the project that maintains the package. Many other contributors may have worked on each package.

This index covers dependencies used to build the source. See the [third-party notices](../THIRD-PARTY-NOTICES.en.md) for ported code, fonts, external tools and links to corresponding source code. Before distributing a binary, check which components it actually includes and which license texts and credits must accompany it.

## NuGet

The .NET 10 Release restore and project files identify 56 package and version combinations. The table includes direct and transitive references, test tools and a separately listed Debug-only dependency. The restore graph can include runtime packages for other platforms that do not ship in the Windows build.

| Package and version | Author or project | License | Reference | Use |
| --- | --- | --- | --- | --- |
| [BlackSharp.Core 1.0.7](https://www.nuget.org/packages/BlackSharp.Core/1.0.7) | Blacktempel and contributors | MPL-2.0 | Transitive | Build or runtime |
| [coverlet.collector 6.0.4](https://www.nuget.org/packages/coverlet.collector/6.0.4) | tonerdo | MIT | Direct | Tests |
| [DiskInfoToolkit 1.1.2](https://www.nuget.org/packages/DiskInfoToolkit/1.1.2) | Blacktempel and contributors | MPL-2.0 | Transitive | Build or runtime |
| [FsCheck.Xunit 2.16.6](https://www.nuget.org/packages/FsCheck.Xunit/2.16.6) | Kurt Schelfthout and contributors | BSD-3-Clause | Direct | Tests |
| [FsCheck 2.16.6](https://www.nuget.org/packages/FsCheck/2.16.6) | Kurt Schelfthout and contributors | BSD-3-Clause | Transitive | Tests |
| [FSharp.Core 4.2.3](https://www.nuget.org/packages/FSharp.Core/4.2.3) | Microsoft and F# Software Foundation | MIT | Transitive | Tests |
| [HidSharp 2.6.4](https://www.nuget.org/packages/HidSharp/2.6.4) | James F. Bellinger | Apache-2.0 | Transitive | Build or runtime |
| [LibreHardwareMonitorLib 0.9.6](https://www.nuget.org/packages/LibreHardwareMonitorLib/0.9.6) | LibreHardwareMonitor contributors | MPL-2.0 | Direct | Build or runtime |
| [Microsoft.CodeCoverage 17.14.1](https://www.nuget.org/packages/Microsoft.CodeCoverage/17.14.1) | Microsoft | MIT | Transitive | Tests |
| [Microsoft.Data.Sqlite.Core 10.0.14](https://www.nuget.org/packages/Microsoft.Data.Sqlite.Core/10.0.14) | Microsoft | MIT | Transitive | Build or runtime |
| [Microsoft.Data.Sqlite 10.0.14](https://www.nuget.org/packages/Microsoft.Data.Sqlite/10.0.14) | Microsoft | MIT | Direct | Build or runtime |
| [Microsoft.Extensions.TimeProvider.Testing 10.11.0](https://www.nuget.org/packages/Microsoft.Extensions.TimeProvider.Testing/10.11.0) | Microsoft | MIT | Direct | Tests |
| [Microsoft.NET.ILLink.Tasks 10.0.14](https://www.nuget.org/packages/Microsoft.NET.ILLink.Tasks/10.0.14) | Microsoft | MIT | Transitive | Build or runtime |
| [Microsoft.NET.Test.Sdk 17.14.1](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/17.14.1) | Microsoft | MIT | Direct | Tests |
| [Microsoft.TestPlatform.ObjectModel 17.14.1](https://www.nuget.org/packages/Microsoft.TestPlatform.ObjectModel/17.14.1) | Microsoft | MIT | Transitive | Tests |
| [Microsoft.TestPlatform.TestHost 17.14.1](https://www.nuget.org/packages/Microsoft.TestPlatform.TestHost/17.14.1) | Microsoft | MIT | Transitive | Tests |
| [Mono.Posix.NETStandard 1.0.0](https://www.nuget.org/packages/Mono.Posix.NETStandard/1.0.0) | Microsoft | MIT | Transitive | Build or runtime |
| [Newtonsoft.Json 13.0.3](https://www.nuget.org/packages/Newtonsoft.Json/13.0.3) | James Newton-King | MIT | Transitive | Tests |
| [RAMSPDToolkit-NDD 1.4.2](https://www.nuget.org/packages/RAMSPDToolkit-NDD/1.4.2) | Blacktempel and contributors | MPL-2.0 | Transitive | Build or runtime |
| [runtime.android-arm.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.android-arm.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.android-arm64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.android-arm64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.android-x64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.android-x64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.android-x86.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.android-x86.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-arm.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-arm.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-arm64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-arm64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-bionic-arm64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-bionic-arm64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-bionic-x64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-bionic-x64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-musl-arm.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-musl-arm.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-musl-arm64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-musl-arm64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-musl-x64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-musl-x64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.linux-x64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.linux-x64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.maccatalyst-arm64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.maccatalyst-arm64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.maccatalyst-x64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.maccatalyst-x64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.osx-arm64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.osx-arm64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [runtime.osx-x64.runtime.native.System.IO.Ports 10.0.3](https://www.nuget.org/packages/runtime.osx-x64.runtime.native.System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [SQLitePCLRaw.bundle_e_sqlite3 2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.13) | Eric Sink | Apache-2.0 | Transitive | Build or runtime |
| [SQLitePCLRaw.core 2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.13) | Eric Sink | Apache-2.0 | Transitive | Build or runtime |
| [SQLitePCLRaw.lib.e_sqlite3 2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.lib.e_sqlite3/2.1.13) | Eric Sink | Apache-2.0 | Transitive | Build or runtime |
| [SQLitePCLRaw.provider.e_sqlite3 2.1.13](https://www.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3/2.1.13) | Eric Sink | Apache-2.0 | Transitive | Build or runtime |
| [System.CodeDom 10.0.2](https://www.nuget.org/packages/System.CodeDom/10.0.2) | Microsoft | MIT | Transitive | Build or runtime |
| [System.Diagnostics.EventLog 10.0.2](https://www.nuget.org/packages/System.Diagnostics.EventLog/10.0.2) | Microsoft | MIT | Transitive | Build or runtime |
| [System.IO.FileSystem.AccessControl 5.0.0](https://www.nuget.org/packages/System.IO.FileSystem.AccessControl/5.0.0) | Microsoft | MIT | Transitive | Build or runtime |
| [System.IO.Ports 10.0.3](https://www.nuget.org/packages/System.IO.Ports/10.0.3) | Microsoft | MIT | Transitive | Build or runtime |
| [System.Management 10.0.2](https://www.nuget.org/packages/System.Management/10.0.2) | Microsoft | MIT | Direct | Build or runtime |
| [System.Security.Cryptography.Pkcs 10.0.14](https://www.nuget.org/packages/System.Security.Cryptography.Pkcs/10.0.14) | Microsoft | MIT | Direct | Build or runtime |
| [System.ServiceProcess.ServiceController 10.0.2](https://www.nuget.org/packages/System.ServiceProcess.ServiceController/10.0.2) | Microsoft | MIT | Direct | Build or runtime |
| [XamlMcp.Wpf 1.0.0-preview.3](https://www.nuget.org/packages/XamlMcp.Wpf/1.0.0-preview.3) | Rahul TR | Apache-2.0 | Direct | Debug only |
| [xunit.abstractions 2.0.3](https://www.nuget.org/packages/xunit.abstractions/2.0.3) | James Newkirk, Brad Wilson | Apache-2.0 | Transitive | Tests |
| [xunit.analyzers 1.18.0](https://www.nuget.org/packages/xunit.analyzers/1.18.0) | jnewkirk, bradwilson, marcind | Apache-2.0 | Transitive | Tests |
| [xunit.assert 2.9.3](https://www.nuget.org/packages/xunit.assert/2.9.3) | jnewkirk, bradwilson | Apache-2.0 | Transitive | Tests |
| [xunit.core 2.9.3](https://www.nuget.org/packages/xunit.core/2.9.3) | jnewkirk, bradwilson | Apache-2.0 | Transitive | Tests |
| [xunit.extensibility.core 2.9.3](https://www.nuget.org/packages/xunit.extensibility.core/2.9.3) | jnewkirk, bradwilson | Apache-2.0 | Transitive | Tests |
| [xunit.extensibility.execution 2.9.3](https://www.nuget.org/packages/xunit.extensibility.execution/2.9.3) | jnewkirk, bradwilson | Apache-2.0 | Transitive | Tests |
| [xunit.runner.visualstudio 3.1.4](https://www.nuget.org/packages/xunit.runner.visualstudio/3.1.4) | jnewkirk, bradwilson | Apache-2.0 | Direct | Tests |
| [xunit 2.9.3](https://www.nuget.org/packages/xunit/2.9.3) | jnewkirk, bradwilson | Apache-2.0 | Direct | Tests |

## Rust

[Cargo.lock](../src/AOOSTAR.RustUI/Cargo.lock) pins 270 external crate and version combinations. Running `cargo metadata --locked --filter-platform x86_64-pc-windows-msvc` identifies the 127 entries below for Windows x64, including build tools. Resolve dependencies again for other target platforms.

The license expressions follow the declarations in each crate. **OR** allows a choice of licenses. **AND** requires compliance with all the listed licenses.

| Crate and version | Maintainer or project | License |
| --- | --- | --- |
| [ab_glyph 0.2.33](https://crates.io/crates/ab_glyph/0.2.33) | [Alex Butler](https://github.com/alexheretic/ab-glyph) | Apache-2.0 |
| [ab_glyph_rasterizer 0.1.10](https://crates.io/crates/ab_glyph_rasterizer/0.1.10) | [Alex Butler](https://github.com/alexheretic/ab-glyph) | Apache-2.0 |
| [adler2 2.0.1](https://crates.io/crates/adler2/2.0.1) | [Jonas Schievink, oyvindln](https://github.com/oyvindln/adler2) | 0BSD OR MIT OR Apache-2.0 |
| [ahash 0.8.17](https://crates.io/crates/ahash/0.8.17) | [Tom Kaitchuck](https://github.com/tkaitchuck/ahash) | MIT OR Apache-2.0 |
| [arboard 3.7.0](https://crates.io/crates/arboard/3.7.0) | [1Password and contributors](https://github.com/1Password/arboard) | MIT OR Apache-2.0 |
| [autocfg 1.5.2](https://crates.io/crates/autocfg/1.5.2) | [Josh Stone](https://github.com/cuviper/autocfg) | Apache-2.0 OR MIT |
| [bitflags 2.13.2](https://crates.io/crates/bitflags/2.13.2) | [The Rust Project Developers](https://github.com/bitflags/bitflags) | MIT OR Apache-2.0 |
| [bytemuck 1.25.2](https://crates.io/crates/bytemuck/1.25.2) | [Lokathor](https://github.com/Lokathor/bytemuck) | Zlib OR Apache-2.0 OR MIT |
| [bytemuck_derive 1.12.1](https://crates.io/crates/bytemuck_derive/1.12.1) | [Lokathor](https://github.com/Lokathor/bytemuck) | Zlib OR Apache-2.0 OR MIT |
| [byteorder-lite 0.1.0](https://crates.io/crates/byteorder-lite/0.1.0) | [image-rs and contributors](https://github.com/image-rs/byteorder-lite) | Unlicense OR MIT |
| [cfg-if 1.0.5](https://crates.io/crates/cfg-if/1.0.5) | [Alex Crichton](https://github.com/rust-lang/cfg-if) | MIT OR Apache-2.0 |
| [cfg_aliases 0.2.2](https://crates.io/crates/cfg_aliases/0.2.2) | [Zicklag](https://github.com/katharostech/cfg_aliases) | MIT |
| [clipboard-win 5.5.0](https://crates.io/crates/clipboard-win/5.5.0) | [Douman](https://github.com/DoumanAsh/clipboard-win) | BSL-1.0 |
| [crc32fast 1.5.6](https://crates.io/crates/crc32fast/1.5.6) | [Sam Rijs, Alex Crichton](https://github.com/srijs/rust-crc32fast) | MIT OR Apache-2.0 |
| [cursor-icon 1.2.0](https://crates.io/crates/cursor-icon/1.2.0) | [Kirill Chibisov](https://github.com/rust-windowing/cursor-icon) | MIT OR Apache-2.0 OR Zlib |
| [displaydoc 0.2.7](https://crates.io/crates/displaydoc/0.2.7) | [Jane Lusby](https://github.com/yaahc/displaydoc) | MIT OR Apache-2.0 |
| [document-features 0.2.12](https://crates.io/crates/document-features/0.2.12) | [Slint Developers](https://github.com/slint-ui/document-features) | MIT OR Apache-2.0 |
| [dpi 0.1.2](https://crates.io/crates/dpi/0.1.2) | [rust-windowing and contributors](https://github.com/rust-windowing/winit) | Apache-2.0 AND MIT |
| [ecolor 0.31.1](https://crates.io/crates/ecolor/0.31.1) | [Emil Ernerfeldt, Andreas Reich](https://github.com/emilk/egui) | MIT OR Apache-2.0 |
| [eframe 0.31.1](https://crates.io/crates/eframe/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui/tree/master/crates/eframe) | MIT OR Apache-2.0 |
| [egui 0.31.1](https://crates.io/crates/egui/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui) | MIT OR Apache-2.0 |
| [egui-winit 0.31.1](https://crates.io/crates/egui-winit/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui/tree/master/crates/egui-winit) | MIT OR Apache-2.0 |
| [egui_glow 0.31.1](https://crates.io/crates/egui_glow/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui/tree/master/crates/egui_glow) | MIT OR Apache-2.0 |
| [emath 0.31.1](https://crates.io/crates/emath/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui/tree/master/crates/emath) | MIT OR Apache-2.0 |
| [epaint 0.31.1](https://crates.io/crates/epaint/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui/tree/master/crates/epaint) | MIT OR Apache-2.0 |
| [epaint_default_fonts 0.31.1](https://crates.io/crates/epaint_default_fonts/0.31.1) | [Emil Ernerfeldt](https://github.com/emilk/egui/tree/master/crates/epaint_default_fonts) | (MIT OR Apache-2.0) AND OFL-1.1 AND Ubuntu-font-1.0 |
| [error-code 3.4.0](https://crates.io/crates/error-code/3.4.0) | [Douman](https://github.com/DoumanAsh/error-code) | BSL-1.0 |
| [fax 0.2.7](https://crates.io/crates/fax/0.2.7) | [Sebastian K](https://github.com/pdf-rs/fax) | MIT |
| [fdeflate 0.3.7](https://crates.io/crates/fdeflate/0.3.7) | [The image-rs Developers](https://github.com/image-rs/fdeflate) | MIT OR Apache-2.0 |
| [flate2 1.1.11](https://crates.io/crates/flate2/1.1.11) | [Alex Crichton, Josh Triplett](https://github.com/rust-lang/flate2-rs) | MIT OR Apache-2.0 |
| [form_urlencoded 1.2.3](https://crates.io/crates/form_urlencoded/1.2.3) | [The rust-url developers](https://github.com/servo/rust-url) | MIT OR Apache-2.0 |
| [gl_generator 0.14.0](https://crates.io/crates/gl_generator/0.14.0) | [Brendan Zabarauskas, Corey Richardson, Arseny Kapoulkine](https://github.com/brendanzab/gl-rs/) | Apache-2.0 |
| [glow 0.16.0](https://crates.io/crates/glow/0.16.0) | [Joshua Groves, Dzmitry Malyshau](https://github.com/grovesNL/glow) | MIT OR Apache-2.0 OR Zlib |
| [glutin 0.32.3](https://crates.io/crates/glutin/0.32.3) | [Kirill Chibisov](https://github.com/rust-windowing/glutin) | Apache-2.0 |
| [glutin-winit 0.5.0](https://crates.io/crates/glutin-winit/0.5.0) | [Kirill Chibisov](https://github.com/rust-windowing/glutin) | MIT |
| [glutin_egl_sys 0.7.1](https://crates.io/crates/glutin_egl_sys/0.7.1) | [Kirill Chibisov](https://github.com/rust-windowing/glutin) | Apache-2.0 |
| [glutin_wgl_sys 0.6.1](https://crates.io/crates/glutin_wgl_sys/0.6.1) | [Kirill Chibisov](https://github.com/rust-windowing/glutin) | Apache-2.0 |
| [half 2.7.1](https://crates.io/crates/half/2.7.1) | [Kathryn Long](https://github.com/VoidStarKat/half-rs) | MIT OR Apache-2.0 |
| [icu_collections 2.4.0](https://crates.io/crates/icu_collections/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [icu_locale_core 2.4.0](https://crates.io/crates/icu_locale_core/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [icu_normalizer 2.4.0](https://crates.io/crates/icu_normalizer/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [icu_normalizer_data 2.4.0](https://crates.io/crates/icu_normalizer_data/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [icu_properties 2.4.0](https://crates.io/crates/icu_properties/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [icu_properties_data 2.4.0](https://crates.io/crates/icu_properties_data/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [icu_provider 2.4.0](https://crates.io/crates/icu_provider/2.4.0) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [idna 1.1.0](https://crates.io/crates/idna/1.1.0) | [The rust-url developers](https://github.com/servo/rust-url/) | MIT OR Apache-2.0 |
| [idna_adapter 1.2.2](https://crates.io/crates/idna_adapter/1.2.2) | [The rust-url developers](https://github.com/hsivonen/idna_adapter) | Apache-2.0 OR MIT |
| [image 0.25.10](https://crates.io/crates/image/0.25.10) | [The image-rs Developers](https://github.com/image-rs/image) | MIT OR Apache-2.0 |
| [itoa 1.0.19](https://crates.io/crates/itoa/1.0.19) | [David Tolnay](https://github.com/dtolnay/itoa) | MIT OR Apache-2.0 |
| [khronos_api 3.1.0](https://crates.io/crates/khronos_api/3.1.0) | [Brendan Zabarauskas, Corey Richardson, Arseny Kapoulkine, Pierre Krieger](https://github.com/brendanzab/gl-rs/) | Apache-2.0 |
| [libloading 0.8.9](https://crates.io/crates/libloading/0.8.9) | [Simonas Kazlauskas](https://github.com/nagisa/rust_libloading/) | ISC |
| [litemap 0.8.3](https://crates.io/crates/litemap/0.8.3) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [litrs 1.1.0](https://crates.io/crates/litrs/1.1.0) | [Lukas Kalbertodt](https://github.com/LukasKalbertodt/litrs) | MIT OR Apache-2.0 |
| [lock_api 0.4.14](https://crates.io/crates/lock_api/0.4.14) | [Amanieu d'Antras](https://github.com/Amanieu/parking_lot) | MIT OR Apache-2.0 |
| [log 0.4.35](https://crates.io/crates/log/0.4.35) | [The Rust Project Developers](https://github.com/rust-lang/log) | MIT OR Apache-2.0 |
| [memchr 2.8.4](https://crates.io/crates/memchr/2.8.4) | [Andrew Gallant, bluss](https://github.com/BurntSushi/memchr) | Unlicense OR MIT |
| [memoffset 0.9.1](https://crates.io/crates/memoffset/0.9.1) | [Gilad Naaman](https://github.com/Gilnaa/memoffset) | MIT |
| [miniz_oxide 0.8.9](https://crates.io/crates/miniz_oxide/0.8.9) | [Frommi and contributors](https://github.com/Frommi/miniz_oxide/tree/master/miniz_oxide) | MIT OR Zlib OR Apache-2.0 |
| [miniz_oxide 0.9.1](https://crates.io/crates/miniz_oxide/0.9.1) | [Frommi and contributors](https://github.com/Frommi/miniz_oxide/tree/master/miniz_oxide) | MIT OR Zlib OR Apache-2.0 |
| [moxcms 0.8.2](https://crates.io/crates/moxcms/0.8.2) | [Radzivon Bartoshyk](https://github.com/awxkee/moxcms.git) | BSD-3-Clause OR Apache-2.0 |
| [nohash-hasher 0.2.0](https://crates.io/crates/nohash-hasher/0.2.0) | [Parity Technologies](https://github.com/paritytech/nohash-hasher) | Apache-2.0 OR MIT |
| [num-traits 0.2.19](https://crates.io/crates/num-traits/0.2.19) | [The Rust Project Developers](https://github.com/rust-num/num-traits) | MIT OR Apache-2.0 |
| [once_cell 1.21.4](https://crates.io/crates/once_cell/1.21.4) | [Aleksey Kladov](https://github.com/matklad/once_cell) | MIT OR Apache-2.0 |
| [owned_ttf_parser 0.25.3](https://crates.io/crates/owned_ttf_parser/0.25.3) | [Alex Butler](https://github.com/alexheretic/owned-ttf-parser) | Apache-2.0 |
| [parking_lot 0.12.5](https://crates.io/crates/parking_lot/0.12.5) | [Amanieu d'Antras](https://github.com/Amanieu/parking_lot) | MIT OR Apache-2.0 |
| [parking_lot_core 0.9.12](https://crates.io/crates/parking_lot_core/0.9.12) | [Amanieu d'Antras](https://github.com/Amanieu/parking_lot) | MIT OR Apache-2.0 |
| [percent-encoding 2.3.2](https://crates.io/crates/percent-encoding/2.3.2) | [The rust-url developers](https://github.com/servo/rust-url/) | MIT OR Apache-2.0 |
| [pin-project-lite 0.2.19](https://crates.io/crates/pin-project-lite/0.2.19) | [taiki-e and contributors](https://github.com/taiki-e/pin-project-lite) | Apache-2.0 OR MIT |
| [png 0.18.1](https://crates.io/crates/png/0.18.1) | [The image-rs Developers](https://github.com/image-rs/image-png) | MIT OR Apache-2.0 |
| [potential_utf 0.1.6](https://crates.io/crates/potential_utf/0.1.6) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [proc-macro2 1.0.107](https://crates.io/crates/proc-macro2/1.0.107) | [David Tolnay, Alex Crichton](https://github.com/dtolnay/proc-macro2) | MIT OR Apache-2.0 |
| [profiling 1.0.18](https://crates.io/crates/profiling/1.0.18) | [Philip Degarmo](https://github.com/aclysma/profiling) | MIT OR Apache-2.0 |
| [pxfm 0.2.3](https://crates.io/crates/pxfm/0.2.3) | [Radzivon Bartoshyk](https://github.com/awxkee/pxfm) | BSD-3-Clause OR Apache-2.0 |
| [quick-error 2.0.1](https://crates.io/crates/quick-error/2.0.1) | [Paul Colomiets, Colin Kiegel](https://github.com/tailhook/quick-error) | MIT OR Apache-2.0 |
| [quote 1.0.47](https://crates.io/crates/quote/1.0.47) | [David Tolnay](https://github.com/dtolnay/quote) | MIT OR Apache-2.0 |
| [raw-window-handle 0.6.2](https://crates.io/crates/raw-window-handle/0.6.2) | [Osspial](https://github.com/rust-windowing/raw-window-handle) | MIT OR Apache-2.0 OR Zlib |
| [scopeguard 1.2.0](https://crates.io/crates/scopeguard/1.2.0) | [bluss](https://github.com/bluss/scopeguard) | MIT OR Apache-2.0 |
| [serde 1.0.230](https://crates.io/crates/serde/1.0.230) | [Erick Tryzelaar, David Tolnay](https://github.com/serde-rs/serde) | MIT OR Apache-2.0 |
| [serde_core 1.0.230](https://crates.io/crates/serde_core/1.0.230) | [Erick Tryzelaar, David Tolnay](https://github.com/serde-rs/serde) | MIT OR Apache-2.0 |
| [serde_derive 1.0.230](https://crates.io/crates/serde_derive/1.0.230) | [Erick Tryzelaar, David Tolnay](https://github.com/serde-rs/serde) | MIT OR Apache-2.0 |
| [serde_json 1.0.157](https://crates.io/crates/serde_json/1.0.157) | [serde-rs and contributors](https://github.com/serde-rs/json) | MIT OR Apache-2.0 |
| [simd-adler32 0.3.10](https://crates.io/crates/simd-adler32/0.3.10) | [Marvin Countryman](https://github.com/mcountryman/simd-adler32) | MIT |
| [smallvec 1.16.7](https://crates.io/crates/smallvec/1.16.7) | [The Servo Project Developers](https://github.com/smallvec/smallvec) | MIT OR Apache-2.0 |
| [smol_str 0.2.2](https://crates.io/crates/smol_str/0.2.2) | [Aleksey Kladov](https://github.com/rust-analyzer/smol_str) | MIT OR Apache-2.0 |
| [stable_deref_trait 1.2.1](https://crates.io/crates/stable_deref_trait/1.2.1) | [Robert Grosse](https://github.com/storyyeller/stable_deref_trait) | MIT OR Apache-2.0 |
| [static_assertions 1.1.0](https://crates.io/crates/static_assertions/1.1.0) | [Nikolai Vazquez](https://github.com/nvzqz/static-assertions-rs) | MIT OR Apache-2.0 |
| [syn 2.0.119](https://crates.io/crates/syn/2.0.119) | [David Tolnay](https://github.com/dtolnay/syn) | MIT OR Apache-2.0 |
| [syn 3.0.10](https://crates.io/crates/syn/3.0.10) | [David Tolnay](https://github.com/dtolnay/syn) | MIT OR Apache-2.0 |
| [synstructure 0.14.0](https://crates.io/crates/synstructure/0.14.0) | [Nika Layzell](https://github.com/mystor/synstructure) | MIT |
| [tiff 0.11.3](https://crates.io/crates/tiff/0.11.3) | [The image-rs Developers](https://github.com/image-rs/image-tiff) | MIT |
| [tinystr 0.8.5](https://crates.io/crates/tinystr/0.8.5) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [tracing 0.1.45](https://crates.io/crates/tracing/0.1.45) | [Eliza Weisman, Tokio Contributors](https://github.com/tokio-rs/tracing) | MIT |
| [tracing-core 0.1.37](https://crates.io/crates/tracing-core/0.1.37) | [Tokio Contributors](https://github.com/tokio-rs/tracing) | MIT |
| [ttf-parser 0.25.1](https://crates.io/crates/ttf-parser/0.25.1) | [Caleb Maclennan, Laurenz Stampfl, Yevhenii Reizner, خالد حسني (Khaled Hosny)](https://github.com/harfbuzz/ttf-parser) | MIT OR Apache-2.0 |
| [unicode-ident 1.0.27](https://crates.io/crates/unicode-ident/1.0.27) | [David Tolnay](https://github.com/dtolnay/unicode-ident) | (MIT OR Apache-2.0) AND Unicode-3.0 |
| [unicode-segmentation 1.14.0](https://crates.io/crates/unicode-segmentation/1.14.0) | [kwantam, Manish Goregaokar](https://github.com/unicode-rs/unicode-segmentation) | MIT OR Apache-2.0 |
| [url 2.5.9](https://crates.io/crates/url/2.5.9) | [The rust-url developers](https://github.com/servo/rust-url) | MIT OR Apache-2.0 |
| [utf8_iter 1.1.0](https://crates.io/crates/utf8_iter/1.1.0) | [Henri Sivonen](https://github.com/hsivonen/utf8_iter) | Apache-2.0 OR MIT |
| [utf_types 1.0.0](https://crates.io/crates/utf_types/1.0.0) | [Henri Sivonen](https://github.com/hsivonen/utf_types) | Apache-2.0 OR MIT |
| [version_check 0.9.5](https://crates.io/crates/version_check/0.9.5) | [Sergio Benitez](https://github.com/SergioBenitez/version_check) | MIT OR Apache-2.0 |
| [web-time 1.1.0](https://crates.io/crates/web-time/1.1.0) | [daxpedda and contributors](https://github.com/daxpedda/web-time) | MIT OR Apache-2.0 |
| [webbrowser 1.2.8](https://crates.io/crates/webbrowser/1.2.8) | [amodm and contributors](https://github.com/amodm/webbrowser-rs) | MIT OR Apache-2.0 |
| [weezl 0.1.12](https://crates.io/crates/weezl/0.1.12) | [The image-rs Developers](https://github.com/image-rs/weezl) | MIT OR Apache-2.0 |
| [winapi 0.3.9](https://crates.io/crates/winapi/0.3.9) | [Peter Atashian](https://github.com/retep998/winapi-rs) | MIT OR Apache-2.0 |
| [windows-link 0.2.1](https://crates.io/crates/windows-link/0.2.1) | [microsoft and contributors](https://github.com/microsoft/windows-rs) | MIT OR Apache-2.0 |
| [windows-sys 0.52.0](https://crates.io/crates/windows-sys/0.52.0) | [Microsoft](https://github.com/microsoft/windows-rs) | MIT OR Apache-2.0 |
| [windows-sys 0.59.0](https://crates.io/crates/windows-sys/0.59.0) | [Microsoft](https://github.com/microsoft/windows-rs) | MIT OR Apache-2.0 |
| [windows-sys 0.61.2](https://crates.io/crates/windows-sys/0.61.2) | [microsoft and contributors](https://github.com/microsoft/windows-rs) | MIT OR Apache-2.0 |
| [windows-targets 0.52.6](https://crates.io/crates/windows-targets/0.52.6) | [Microsoft](https://github.com/microsoft/windows-rs) | MIT OR Apache-2.0 |
| [windows_x86_64_msvc 0.52.6](https://crates.io/crates/windows_x86_64_msvc/0.52.6) | [Microsoft](https://github.com/microsoft/windows-rs) | MIT OR Apache-2.0 |
| [winit 0.30.13](https://crates.io/crates/winit/0.30.13) | [The winit contributors, Pierre Krieger](https://github.com/rust-windowing/winit) | Apache-2.0 |
| [winresource 0.1.34](https://crates.io/crates/winresource/0.1.34) | [Max Resch](https://github.com/BenjaminRi/winresource) | MIT |
| [writeable 0.6.4](https://crates.io/crates/writeable/0.6.4) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [xml-rs 0.8.29](https://crates.io/crates/xml-rs/0.8.29) | [Vladimir Matveev](https://github.com/kornelski/xml-rs) | MIT |
| [yoke 0.8.4](https://crates.io/crates/yoke/0.8.4) | [Manish Goregaokar](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [yoke-derive 0.8.4](https://crates.io/crates/yoke-derive/0.8.4) | [Manish Goregaokar](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [zerocopy 0.8.66](https://crates.io/crates/zerocopy/0.8.66) | [google and contributors](https://github.com/google/zerocopy) | BSD-2-Clause OR Apache-2.0 OR MIT |
| [zerocopy-derive 0.8.66](https://crates.io/crates/zerocopy-derive/0.8.66) | [google and contributors](https://github.com/google/zerocopy) | BSD-2-Clause OR Apache-2.0 OR MIT |
| [zerofrom 0.1.8](https://crates.io/crates/zerofrom/0.1.8) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [zerofrom-derive 0.1.8](https://crates.io/crates/zerofrom-derive/0.1.8) | [Manish Goregaokar](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [zerotrie 0.2.5](https://crates.io/crates/zerotrie/0.2.5) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [zerovec 0.11.9](https://crates.io/crates/zerovec/0.11.9) | [The ICU4X Project Developers](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [zerovec-derive 0.11.7](https://crates.io/crates/zerovec-derive/0.11.7) | [Manish Goregaokar](https://github.com/unicode-org/icu4x) | Unicode-3.0 |
| [zlib-rs 0.6.10](https://crates.io/crates/zlib-rs/0.6.10) | [trifectatechfoundation and contributors](https://github.com/trifectatechfoundation/zlib-rs) | Zlib |
| [zmij 1.0.23](https://crates.io/crates/zmij/1.0.23) | [David Tolnay](https://github.com/dtolnay/zmij) | MIT |
| [zune-core 0.5.5](https://crates.io/crates/zune-core/0.5.5) | [etemesi254 and contributors](https://github.com/etemesi254/zune-image) | MIT OR Apache-2.0 OR Zlib |
| [zune-jpeg 0.5.17](https://crates.io/crates/zune-jpeg/0.5.17) | [caleb](https://github.com/etemesi254/zune-image/tree/dev/crates/zune-jpeg) | MIT OR Apache-2.0 OR Zlib |

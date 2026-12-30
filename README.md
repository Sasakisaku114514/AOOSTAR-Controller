# AOOSTAR Controller

**English** · [简体中文](README.zh-CN.md) · [Linux preview](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux)

[![Windows build and tests](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/windows.yml/badge.svg?branch=Windows)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/windows.yml?query=branch%3AWindows) · [![ClamAV source scan](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=Windows)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3AWindows) · [What this check covers](#what-users-can-verify) · [Security policy and private reporting](SECURITY.md#report-a-vulnerability)

**[Download 1.1.1.7 for Windows 11 x64](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7)** · [Release notes](docs/1.1.1.7.en.md) · [Model support](docs/models-1.1.md) · [Install and use](docs/COMMUNITY.en.md) · [Build from source](docs/COMMUNITY.en.md#build-from-source)

Monitor hardware, adjust CPU power limits and tune fan curves on supported AOOSTAR mini PCs. Version 1.1.1.7 remembers G-FLIP layouts across monitor changes and puts the agreement on the first setup page. Local monitoring works without an account.

[Report an issue](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues/new/choose) · [Contribute](CONTRIBUTING.md) · [Versioning and release checks](docs/WINDOWS-RELEASE.md)

| Platform | Availability |
| --- | --- |
| [Windows 11 x64](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/latest) | Community release available. Read the [setup and verification guide](docs/COMMUNITY.en.md) first. |
| [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) | In development. The preview supports read-only monitoring. Ubuntu on the NEX 395 is the next target. |
| [fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) | Incomplete and on hold. No stable installer is available. |
| [GEAK OS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/geakOS) | Incomplete and on hold. No stable installer is available. |

[Browse all screenshots](docs/SCREENSHOTS.en.md) · [Settings](docs/SCREENSHOTS.en.md#settings) · [Mini panel](docs/SCREENSHOTS.en.md#mini-panel) · [Supported languages](#supported-languages)

| Desktop overview | Settings on G-FLIP |
| :---: | :---: |
| [![Desktop overview](docs/screenshots/en/home.png)](docs/screenshots/en/home.png) | [![Settings on G-FLIP](docs/screenshots/en/settings-strip.png)](docs/screenshots/en/settings-strip.png) |

| GEM12+ Pro · Animated GIF | G-FLIP · Custom power mode |
| :---: | :---: |
| [![GEM12+ Pro · Animated GIF](docs/screenshots/en/usb-gif.png)](docs/screenshots/en/usb-gif.png) | [![G-FLIP · Custom power mode](docs/screenshots/en/game-custom.png)](docs/screenshots/en/game-custom.png) |

*Screenshots use sample data. Features vary by model.*

## Supported languages

Open **[Settings → Language](docs/screenshots/en/language.png)** to choose one of seven languages for the desktop, mini panel and tray. Select a language below to preview the clock.

[简体中文](docs/winter.png) · [繁體中文](docs/screenshots/zh-Hant/winter.png) · [English](docs/screenshots/en/winter.png) · [日本語](docs/screenshots/ja/winter.png) · [Deutsch](docs/screenshots/de/winter.png) · [Русский](docs/screenshots/ru/winter.png) · [Español](docs/screenshots/es/winter.png)

<a name="github-版与官网自分发版"></a>

## GitHub edition and vendor edition

Both editions share the core controller features. Builds based on the same source version use the same model-specific rules for monitoring, power limits, fan control and the mini window.

| Comparison | GitHub edition | Vendor edition |
| --- | --- | --- |
| How to get it | Get the [community installer](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7) or build from source. | Obtain the installer directly from the manufacturer. |
| Support options | No built-in customer support module. | **Contact us** in the sidebar shows support options for the selected interface language. |
| Source and packaging | This repository contains the community source code and build scripts. | The manufacturer maintains the support module and packaging configuration separately, outside this repository. |

Building directly from this repository produces the GitHub edition. Installer file versions and checksums can differ between editions. Check your download against the checksum supplied with the same edition and build.

<a name="主要功能"></a>

## Features

- **Overview.** See physical CPU cores and logical threads at a glance. The main window and small display adapt to the available screen space.
- **Hardware monitoring.** Track CPU, memory and GPU usage. Select a GPU or cycle through adapters. Read SMART data for fixed drives through Windows without installing CrystalDiskInfo.
- **Power and cooling.** Selecting a power preset also sets the fan profile. Changing cooling alone leaves power unchanged. Copy a preset to edit its curve.
- **Linked fans on NEX 395.** On verified systems with BIOS 1.02, a single preset or curve controls both fans. Each fan has its own RPM reading. Returning control to the firmware restores automatic control for both fans together.
- **Floating mini window.** The orb cycles through available readings every 3 seconds. Click it to see CPU usage, temperature and power, GPU and RAM usage, and fan speed in one strip. Click the CPU ring to collapse it. At the screen edge, the window retracts to a small tab.
- **Full-screen games.** Choose [Auto-hide, Keep edge tab or Keep on top](docs/1.0.6.en.md#games-and-full-screen-apps) for the monitor running the full-screen app. All three modes pass mouse input through to the app.
- **G-FLIP display.** Choose **Panel** or **Floating strip** under **Settings → Theme → Mini window**. The seasonal clock pairs a full-screen landscape with a frosted glass readout. Choose your readings, crop wallpaper or switch to the dark animated gaming dashboard.
- **G-FLIP layout memory.** In extended mode, make an external monitor primary. In **Display & touch → Desktop layout**, drag the built-in display and choose **Apply → Keep**. The app remembers up to 24 layouts locally, one for each monitor combination and choice of primary display. Reconnecting monitors or switching the primary restores the panel position without rearranging your external displays. For a new combination, the app tries the previous edge first.
- **Display controls.** Toggle the built-in screen, arrange displays and map touch input on supported systems. On [compatible USB panels](docs/usb-panel-1.1.en.md), switch between live dashboards and a local GIF, control playback or blank the panel while staying connected.
- **Feedback.** Create a diagnostic report from Settings and share a redacted excerpt through [GitHub Issues](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues). Use [private reporting](SECURITY.md#report-a-vulnerability) for security issues.

The [model catalog](src/AOOSTAR.Domain/MachineCatalog.cs) is used for detection and manual selection. Available readings and controls depend on the hardware, firmware, drivers and running services.

<a name="安装与构建"></a>

## What users can verify

- **Source scan.** The [ClamAV workflow](.github/workflows/clamav.yml) scans the files tracked in each pushed commit. Open the badge above for the `Windows` branch results, commit ID, signature version and file counts. A pass means no detections in that scan. It does not certify an installer or hardware behavior.
- **Installer check.** Open the [release verification run](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/release-check.yml) for your tag. The workflow verifies the published files against GitHub and `SHA256SUMS.txt`, then scans the EXE without executing it.
- **Installation.** The [community installer](docs/COMMUNITY.en.md) is unsigned and needs administrator privileges. It installs the Agent and Guardian services and may install PawnIO. Compare the exact download with its published SHA-256. A matching hash alone does not identify the publisher.
- **Hardware controls.** See the [temperature checks](tests/AOOSTAR.Application.Tests/Safety/CriticalTemperatureMonitorTests.cs) and [firmware fallback tests](tests/AOOSTAR.Guardian.Tests/FallbackExecutorTests.cs). On MACO PRO 6850H, a test unit reported an unverified fan handoff (`1006`). Hardware verification is pending. If this occurs, stop the workload and collect diagnostics before attempting further changes.

## Installation and builds

Download the installer and `SHA256SUMS.txt` from [Releases](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7). **Community installers are unsigned.** Verify the source and compare the SHA-256 checksum before installing. Installation requires administrator privileges. Review the agreement on the first setup page. To continue, select the checkbox and choose **Next**. Installed copies do not prompt again on first launch.

[Installation and build guide](docs/COMMUNITY.en.md) · [Third-party notices and credits](THIRD-PARTY-NOTICES.en.md) · [USB panel GIF credits](THIRD-PARTY-NOTICES.en.md#usb-panel-artwork-credits) · [Dependency index](docs/DEPENDENCIES.en.md)

<a name="许可范围"></a>

## License

Original work is licensed under [MIT + NO CLAUDE (MITNC-1.0)](LICENSE). This license excludes specified parties and is not OSI-approved. The [bibibobo port](src/AOOSTAR.Domain/BibiBobo.cs) and [AOOSTAR Gauge font and scripts](src/AOOSTAR.RustUI/fonts/) have separate MIT licenses. Third-party components retain their respective licenses. Trademarks belong to their respective owners.

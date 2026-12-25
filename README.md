# AOOSTAR Controller

**English** · [简体中文](README.zh-CN.md)

[![ClamAV source scan](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=main)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3Amain) · [What this check covers](#what-users-can-verify) · [Security policy and private reporting](SECURITY.md#report-a-vulnerability)

Monitor hardware, adjust CPU power limits and tune fan curves on AOOSTAR mini PCs running **Windows 11 x64**. The current **1.0.6 test build** uses Rust for the desktop interface and mini window. Local monitoring works without an account.

[Install and use](docs/COMMUNITY.en.md) · [Build from source](docs/COMMUNITY.en.md#build-from-source) · [What's new in 1.0.6](docs/1.0.6.en.md) · [1.0.5 features and GPU list](docs/1.0.5.en.md)

[Browse all screenshots](docs/SCREENSHOTS.en.md) · [Settings](docs/SCREENSHOTS.en.md#settings) · [Mini panel](docs/SCREENSHOTS.en.md#mini-panel) · [Supported languages](#supported-languages)

| Desktop overview | Settings on G-FLIP |
| :---: | :---: |
| [![Desktop overview](docs/screenshots/en/home.png)](docs/screenshots/en/home.png) | [![Settings on G-FLIP](docs/screenshots/en/settings-strip.png)](docs/screenshots/en/settings-strip.png) |

| G-FLIP · Seasonal clock | G-FLIP · Gaming dashboard |
| :---: | :---: |
| [![G-FLIP · Seasonal clock](docs/screenshots/en/winter.png)](docs/screenshots/en/winter.png) | [![G-FLIP · Gaming dashboard](docs/screenshots/en/game.png)](docs/screenshots/en/game.png) |

*Screenshots use sample data. Features vary by model.*

## Supported languages

Open **[Settings → Language](docs/screenshots/en/language.png)** to choose one of six languages for the desktop, mini panel and tray. Select a language below to preview the clock.

[简体中文](docs/winter.png) · [繁體中文](docs/screenshots/zh-Hant/winter.png) · [English](docs/screenshots/en/winter.png) · [日本語](docs/screenshots/ja/winter.png) · [Deutsch](docs/screenshots/de/winter.png) · [Русский](docs/screenshots/ru/winter.png)

<a name="github-版与官网自分发版"></a>

## GitHub edition and vendor edition

Both editions share the core controller features. Builds based on the same source version use the same model-specific rules for monitoring, power limits, fan control and the mini window.

| Comparison | GitHub edition | Vendor edition |
| --- | --- | --- |
| How to get it | Build from the source in this repository. | Obtain the installer directly from the manufacturer. |
| Support options | No built-in customer support module. | **Contact us** in the sidebar shows support options for the selected interface language. |
| Source and packaging | This repository contains the community source code and build scripts. | The manufacturer maintains the support module and packaging configuration separately, outside this repository. |

Building directly from this repository produces the GitHub edition. Installer file versions and checksums can differ between editions. Check your download against the checksum supplied with the same edition and build.

<a name="主要功能"></a>

## Features

- **Overview.** See physical CPU cores and logical threads at a glance. The main window and small display adapt to the available screen space.
- **Hardware monitoring.** Track CPU, memory and GPU usage. Select a GPU or cycle through adapters. Read SMART data for fixed drives through Windows without installing CrystalDiskInfo.
- **Power and cooling.** Adjust CPU power limits, edit fan curves or right-click the tray icon to switch power and fan modes.
- **Linked fans on NEX 395.** On verified systems with BIOS 1.02, a single preset or curve controls both fans. Each fan has its own RPM reading. Returning control to the firmware restores automatic control for both fans together.
- **Floating mini window.** The orb cycles through available readings every 3 seconds. Click it to see CPU usage, temperature and power, GPU and RAM usage, and fan speed in one strip. Click the CPU ring to collapse it. At the screen edge, the window retracts to a small tab.
- **Full-screen games.** Choose [Auto-hide, Keep edge tab or Keep on top](docs/1.0.6.en.md#games-and-full-screen-apps) for the monitor running the full-screen app. All three modes pass mouse input through to the app.
- **G-FLIP display.** Choose **Panel** or **Floating strip** under **Settings → Theme → Mini window**. The seasonal clock pairs a full-screen landscape with a frosted glass readout. Choose your readings, crop wallpaper or switch to the dark animated gaming dashboard.
- **Display controls.** Toggle the built-in screen independently, drag displays to arrange a dual-screen desktop and map touch input on GEM12.
- **Preferences.** Choose a language and a light or dark theme. Accounts, feedback and update checks require a separately configured cloud service.

The [model catalog](src/AOOSTAR.Domain/MachineCatalog.cs) is used for detection and manual selection. Available readings and controls depend on the hardware, firmware, drivers and running services.

<a name="安装与构建"></a>

## What users can verify

- **Source scan.** The [ClamAV workflow](.github/workflows/clamav.yml) scans the files tracked in each pushed commit. Open the badge above for the main branch results, commit ID, signature version and file counts. A pass means no detections in that scan. It does not certify an installer or hardware behavior.
- **Installation.** The [community installer](docs/COMMUNITY.en.md) is unsigned and needs administrator privileges. It installs the Agent and Guardian services and may install PawnIO. Compare the exact download with its published SHA-256. A matching hash alone does not identify the publisher.
- **Hardware controls.** See the [temperature checks](tests/AOOSTAR.Application.Tests/Safety/CriticalTemperatureMonitorTests.cs) and [firmware fallback tests](tests/AOOSTAR.Guardian.Tests/FallbackExecutorTests.cs). On MACO PRO 6850H, a test unit reported an unverified fan handoff (`1006`). Hardware verification is pending. If this occurs, stop the workload and collect diagnostics before attempting further changes.

## Installation and builds

The main branch provides source code. **Community installers are unsigned.** Verify the source and compare the SHA-256 checksum before installing. Installation requires administrator privileges. Read and accept the usage notice on first launch.

[Installation and build guide](docs/COMMUNITY.en.md) · [Third-party notices and credits](THIRD-PARTY-NOTICES.en.md) · [Dependency index](docs/DEPENDENCIES.en.md)

<a name="许可范围"></a>

## License

Original work is licensed under [MIT + NO CLAUDE (MITNC-1.0)](LICENSE). This license excludes specified parties and is not OSI-approved. The [bibibobo port](src/AOOSTAR.Domain/BibiBobo.cs) and [AOOSTAR Gauge font and scripts](src/AOOSTAR.RustUI/fonts/) have separate MIT licenses. Third-party components retain their respective licenses. Trademarks belong to their respective owners.

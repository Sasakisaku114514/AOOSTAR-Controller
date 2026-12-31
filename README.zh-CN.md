# AOOSTAR Controller

[English](README.md) · **简体中文** · [Linux 预览版](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux)

[![Windows 构建与测试](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/windows.yml/badge.svg?branch=Windows)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/windows.yml?query=branch%3AWindows) · [![ClamAV 源码查杀](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml/badge.svg?branch=Windows)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3AWindows) · [查看检查范围](#用户可以核实什么) · [安全政策与私密漏洞报告](SECURITY.md#私密报告安全问题)

**[国内官网 · 下载自分发版](https://www.sztbkj.com/support/?dir=Aoostar%E6%8E%A7%E5%88%B6%E4%B8%AD%E5%BF%83)** · [查看两个版本的区别](#github-版与官网自分发版)

**[GitHub · 下载 1.1.1.7 社区版（Windows 11 x64）](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7)** · [更新说明](docs/1.1.1.7.md) · [适配机型](docs/models-1.1.md#简体中文) · [安装与构建](docs/COMMUNITY.md)

AOOSTAR（天钡）迷你主机控制中心支持硬件监控、功耗调节与风扇曲线管理。1.1.1.7 支持 G-FLIP 多屏布局记忆，并将使用协议移至安装首页。本地监控无需登录。

[反馈问题](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues/new/choose) · [参与贡献](CONTRIBUTING.md) · [版本与发布检查](docs/WINDOWS-RELEASE.md)

| 平台 | 当前状态 |
| --- | --- |
| [Windows 11 x64](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/latest) | 已发布社区版。使用前请阅读[安装权限及校验说明](docs/COMMUNITY.md)。 |
| [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/README.zh-CN.md) | 开发中，现有预览版仅支持只读监测。下一步优先适配 Ubuntu 上的 NEX 395。 |
| [飞牛 fnOS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/fnOS/README.zh-CN.md) | 开发未完成，暂缓推进。没有正式安装包。 |
| [GEAK OS](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/geakOS/README.zh-CN.md) | 开发未完成，暂缓推进。没有正式安装包。 |

[查看全部截图](docs/SCREENSHOTS.md) · [设置中心](docs/SCREENSHOTS.md#设置中心) · [小屏与悬浮胶囊](docs/SCREENSHOTS.md#小屏与悬浮胶囊) · [支持的语言](#支持的语言)

| 系统总览 | G-FLIP 设置中心 |
| :---: | :---: |
| [![系统总览](docs/screenshots/zh-CN/home.png)](docs/screenshots/zh-CN/home.png) | [![G-FLIP 设置中心](docs/screenshots/zh-CN/settings-strip.png)](docs/screenshots/zh-CN/settings-strip.png) |

| GEM12+ Pro · 自定义动图 | G-FLIP · 自定义功耗 |
| :---: | :---: |
| [![GEM12+ Pro · 自定义动图](docs/screenshots/zh-CN/usb-gif.png)](docs/screenshots/zh-CN/usb-gif.png) | [![G-FLIP · 自定义功耗](docs/screenshots/zh-CN/game-custom.png)](docs/screenshots/zh-CN/game-custom.png) |

*截图使用演示数据，功能因机型而异。*

## 支持的语言

在[设置中心 → 显示语言](docs/screenshots/zh-CN/language.png)中，可为桌面、小窗和托盘切换以下七种语言。点击语言名称可预览对应的时钟界面。

[简体中文](docs/winter.png) · [繁體中文](docs/screenshots/zh-Hant/winter.png) · [English](docs/screenshots/en/winter.png) · [日本語](docs/screenshots/ja/winter.png) · [Deutsch](docs/screenshots/de/winter.png) · [Русский](docs/screenshots/ru/winter.png) · [Español](docs/screenshots/es/winter.png)

[1.0.6 新功能与验收清单](docs/1.0.6.md) · [1.0.5 版本简介与功能清单](docs/1.0.5.md)

## GitHub 版与官网自分发版

两个版本共用控制中心的核心功能。以同一版本的源码为基础时，硬件监控、功耗管理、风扇控制和小窗功能遵循相同的机型适配规则。

| 项目 | GitHub 版 | 官网自分发版 |
| --- | --- | --- |
| 获取方式 | 从 [Releases](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7) 下载安装包或自行构建 | 从[天钡国内官网](https://www.sztbkj.com/support/?dir=Aoostar%E6%8E%A7%E5%88%B6%E4%B8%AD%E5%BF%83)下载自分发版安装包 |
| 客服入口 | 不包含厂商客服模块 | 在左侧导航中提供「联系我们」，根据界面语言显示相应的支持渠道 |
| 源码范围 | 本仓库包含社区版的构建脚本和源码 | 客服模块和自分发版打包配置由厂商单独维护，不随本仓库发布 |

从本仓库直接构建得到的是 GitHub 版。两个渠道的安装包可能有不同的文件版本和校验值，请使用对应渠道提供的校验信息。

## 主要功能

- **系统概览**　首页显示物理核心数和线程数。主窗口和小屏会随可用宽高调整布局。
- **硬件监控**　查看 CPU、内存和显卡负载，指定或轮换显示显卡。通过 Windows 原生接口读取固定硬盘 SMART，无需 CrystalDiskInfo。
- **功率与散热**　切换功耗预设会同步风扇档位，单独调节风扇保持功耗不变。可复制预设并编辑曲线。
- **NEX 395 双风扇联动**　已验证的 BIOS 1.02 机型共用一套风扇预设和曲线，两路转速分别显示。交还固件时会同时恢复两路自动控制。
- **紧凑小窗**　悬浮球每 3 秒轮换一项可用读数。靠边停留会自动收起。同屏应用全屏时可自动隐藏、保留边缘入口或保持置顶，三种模式均开启鼠标穿透。单击展开胶囊，同时查看 CPU 占用、温度、功率、GPU 占用、内存占用和风扇转速。再点圆环收起。
- **G-FLIP 布局记忆**　在扩展模式下将外接屏设为主屏，进入「屏幕与触控 → 桌面布局」，拖动内置屏，点击「应用」并选择「保持」。程序在本机按外接屏组合和主屏分别记住最近 24 套布局。重连或切换主屏后自动恢复内置屏位置。首次使用新组合时优先沿用原来的贴边方向，不重排外接屏。
- **G-FLIP 小屏**　在「设置中心 → 外观 → 小窗样式」切换小屏看板和悬浮胶囊。支持独立开关、调整内置屏位置和触控映射。四季时钟使用全屏风景和液态玻璃读数区。可自选读数、裁剪壁纸或切换到深色动态仪表盘。
- **[USB 小屏](docs/usb-panel-1.1.md)**　在监控看板与本地 GIF 之间切换，支持暂停播放、调整画面大小和单独开关小屏。
- **问题反馈**　在设置中生成诊断报告，检查并隐去个人信息后，可将相关日志片段附到 [GitHub Issues](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues)。安全问题请走[私密报告通道](SECURITY.md#私密报告安全问题)。

[机型目录](src/AOOSTAR.Domain/MachineCatalog.cs)用于识别与选择机型。可用读数和控制项取决于硬件、固件、驱动及服务状态。

## 用户可以核实什么

- **源码查杀**　[ClamAV 工作流](.github/workflows/clamav.yml)会扫描每次推送的提交中由 Git 跟踪的文件。点击上方徽章可核对 `Windows` 分支的提交、病毒库版本、扫描文件数和检出数。通过仅表示本次扫描未检出威胁，不代表安装包或硬件控制已经通过安全认证。
- **安装包检查**　在[发布检查记录](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/release-check.yml)中找到对应标签。工作流会对照 GitHub 记录和 `SHA256SUMS.txt` 核实发布文件，然后扫描 EXE，不运行安装程序。
- **安装权限**　[社区版安装包](docs/COMMUNITY.md)未签名，需要管理员权限，会安装 Agent、Guardian 服务，必要时还会安装 PawnIO 驱动。请核对对应版本的 SHA-256。哈希一致只能核对文件内容，不能证明发布者身份。
- **硬件控制**　可查看[关键温度检查](tests/AOOSTAR.Application.Tests/Safety/CriticalTemperatureMonitorTests.cs)和[风扇回退测试](tests/AOOSTAR.Guardian.Tests/FallbackExecutorTests.cs)。MACO PRO 6850H 样机曾出现无法确认风扇交还固件的情况（`1006`），仍待实机复验。若遇到该提示，请停止高负载任务，保留诊断报告，暂停继续调节。

## 安装与构建

请从 [Releases](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases/tag/v1.1.1.7) 下载对应版本的安装包和 `SHA256SUMS.txt`。社区版安装包未签名，请先核实来源并核对 SHA-256。安装需要管理员权限。安装器在首页显示《软件使用协议与知情同意书》，默认不勾选。确认同意后才能继续，安装后首次启动不再重复弹窗。

[安装说明与源码构建](docs/COMMUNITY.md) · [第三方声明与致谢](THIRD-PARTY-NOTICES.md) · [小屏动图借物说明](THIRD-PARTY-NOTICES.md#小屏动图借物说明) · [依赖清单](docs/DEPENDENCIES.md)

## 许可范围

原创部分采用 [MIT + NO CLAUDE（MITNC-1.0）](LICENSE)，含特定主体排除条款，未获 OSI 开源认证。[bibibobo 移植](src/AOOSTAR.Domain/BibiBobo.cs)和 [AOOSTAR Gauge 字体与脚本](src/AOOSTAR.RustUI/fonts/)单独采用 MIT 许可。第三方组件遵循各自许可，商标权归原权利人所有。

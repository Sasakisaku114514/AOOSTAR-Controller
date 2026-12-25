# AOOSTAR Controller

面向 AOOSTAR（天钡）迷你主机的 Windows 11 x64 控制中心，当前为 **1.0.4 样机测试版**。桌面和小窗采用 Rust 界面，本地硬件监控无需登录。

| G-FLIP · 四季时钟 | G-FLIP · 电竞仪表盘 |
| :---: | :---: |
| ![冬季时钟与硬件读数示例](docs/winter.png) | ![平衡模式下的仪表盘示例](docs/balanced-demo.png) |

*截图使用演示数据。*

## 主要功能

- **硬件监控**　查看 CPU、内存和显卡负载，指定或轮换显示显卡。通过 Windows 原生接口读取固定硬盘 SMART，无需 CrystalDiskInfo。
- **功率与散热**　调整处理器功率、编辑风扇曲线，也可右键托盘图标快速切换性能和风扇模式。
- **NEX 395 双风扇联动**　已验证的 BIOS 1.02 机型共用一套风扇预设和曲线，两路转速分别显示。交还固件时会同时恢复两路自动控制。
- **紧凑小窗**　非 G-FLIP 机型的悬浮球每 3 秒轮换一项可用读数。单击展开胶囊，同时查看 CPU 占用、温度、功率、GPU 占用、内存占用和风扇转速。再点圆环收起。
- **G-FLIP 小屏**　支持独立开关、拖动排列双屏和 GEM12 触控映射。四季时钟使用全屏风景和液态玻璃读数区。可自选读数、裁剪壁纸或切换到深色动态仪表盘。
- **个性化**　支持多语言和明暗主题。账号、反馈与更新检查需另行配置云服务。

[机型目录](src/AOOSTAR.Domain/MachineCatalog.cs)用于识别与选择机型。可用读数和控制项取决于硬件、固件、驱动及服务状态。

## 安装与构建

主分支提供源码。社区版安装包未签名，请先核实来源并核对 SHA-256。安装需要管理员权限，首次使用须阅读并同意使用须知。

[安装说明与源码构建](docs/COMMUNITY.md) · [第三方声明与致谢](THIRD-PARTY-NOTICES.md) · [依赖清单](docs/DEPENDENCIES.md)

## 许可范围

原创部分采用 [MIT + NO CLAUDE（MITNC-1.0）](LICENSE)，含特定主体排除条款，未获 OSI 开源认证。[bibibobo 移植](src/AOOSTAR.Domain/BibiBobo.cs)和 [AOOSTAR Gauge 字体与脚本](src/AOOSTAR.RustUI/fonts/)单独采用 MIT 许可。第三方组件遵循各自许可，商标权归原权利人所有。

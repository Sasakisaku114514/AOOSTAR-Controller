# Windows 社区版 · 1.0.6 样机测试版

[English](COMMUNITY.en.md) · **简体中文** · [项目首页](../README.zh-CN.md)

[1.0.6 新功能与验收清单](1.0.6.md) · [1.0.5 功能清单](1.0.5.md)

## 安装与卸载

适用于 Windows 11 x64。主分支与旧版安装包可能不同，请按安装包对应的标签核对源码。

**社区版 EXE 未签名。** 请在 PowerShell 中核对文件的 SHA-256，将示例文件名替换为实际文件名。

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\AOOSTAR-Controller-Setup.exe
```

请与可信来源提供的校验值比对。哈希用于检查文件内容，无法验证发布者身份。来源不明、校验不符或系统阻止运行时，请取消安装并保留系统安全设置。

- 其他渠道的版本共用服务名，请先卸载。启动安装器后确认管理员权限，选择安装位置、机型、语言及快捷方式。安装确认框默认选择“否”。
- 确认安装后会部署控制中心、显示看门狗及 Agent、Guardian 服务。缺少 PawnIO 时会尝试安装随包附带的官方驱动。安装器不会向 Windows 信任库添加证书。
- 新装、升级或修复完成后，点击“启动程序”才会打开主窗口。选择“关闭”仅退出安装器，后台服务继续运行。
- 首次启动须阅读并同意使用须知。硬件控制按实际检测结果开放，手动选择机型不会解锁写入。
- 从 Windows「设置 → 应用 → 已安装的应用」卸载。可按需保留个人设置。卸载或安装中断后，PawnIO 驱动可能仍保留在系统中。

## 关闭主窗口

开启「关闭窗口时提示确认」后，点主窗口的 × 可选择「取消」「最小化到任务栏」或「退出」。最小化会保留当前运行状态，点任务栏图标可恢复窗口。退出时会交还风扇控制权。关闭该提示后，× 仍直接退出。

## 紧凑小窗

从控制中心左侧或屏幕管理页打开「紧凑小窗」。G-FLIP 内置屏和浮动小窗的四季时钟使用全屏风景，右侧读数区采用液态玻璃模糊。四季各有清晨、白天和夜间三种场景。自定义照片和电竞仪表盘保持原有布局。

G-FLIP 默认打开小屏看板，可在「设置中心 → 外观 → 小窗样式」改选「悬浮胶囊」。切换样式会重新打开正在使用的小窗。内置屏开关和触控映射保持原设置。其他机型默认使用悬浮胶囊。

悬浮球初始位于屏幕右侧，大小为 56 × 56 逻辑像素，跟随系统缩放和控制中心明暗主题。

- 将悬浮球或胶囊拖至工作区任一边缘，指针移开约 0.8 秒后只保留短柄。移入或点击短柄即可恢复。
- 同屏应用全屏时默认自动隐藏，也可在「设置中心 → 外观」选择保留边缘入口或保持置顶。此时鼠标穿透小窗，切出或退出全屏后恢复交互。独占全屏游戏可能遮挡置顶小窗。

- 每 3 秒依次显示 CPU 占用、温度、功率、GPU 占用、内存占用和风扇转速。自动跳过不可用的读数，保留 0 RPM。

- 单击悬浮球展开 476 × 68 的胶囊，再点 CPU 圆环或按 Esc 收起。靠右时向左展开。拖动圆环或读数区均可移动小窗。
- 双击展开后的读数区返回控制中心。图钉切换置顶，× 关闭小窗。收起时按 Esc 也可关闭。
- 展开后的圆环显示 CPU 占用率，温度和功率是处理器的实时读数。GPU 跟随主界面选择的显卡，RAM 显示内存占用率。
- RPM 显示可用的风扇转速。MACO、MACO-L、WORK 仅显示 CPU 风扇，NEX 395 按风扇 1、2 的顺序同时显示转速。缺失或失效的读数显示「—」。
- 胶囊只用于查看数据。修改功耗、风扇或显卡来源请打开控制中心。

## 样机写入测试

本版沿用 1.0.1 为 MACO PRO 6850H、MACO-L 7735U、WORK H 255、GT37 HX 370、GEM12 和 GEM12+ PRO 8845HS 提供的写入测试。功耗和风扇分别检查硬件。GT37 安静、平衡、性能三档分别为 35、45、54 W，每档的 STAPM、慢速 PPT 和快速 PPT 取相同值。7735U 和 NEX 395 保留各自的限制。

MACO、MACO-L 和 WORK 只显示 CPU 风扇。新增样机仅试用 IT8613E 第一控制路，需有对应的转速反馈。请人工核对转速是否随设置变化，完成后交还固件。芯片、接线和实际响应仍待逐机确认。

## NEX 395 双风扇联动

在风扇控制页选择一个预设或应用一条曲线，两把风扇会使用相同的占空比。界面分别显示两路转速，数值可能不同。选择交还固件会同时恢复两路自动控制。此功能需要系统识别为 NEX、Ryzen AI Max+ 395、BIOS 1.02，且两路转速反馈正常。任一路写入或读回失败时，控制中心会尝试将两路都交还固件。

## 源码构建

准备 .NET 10 SDK、Rust stable MSVC 工具链、Visual Studio C++ 构建工具和 Windows SDK。在仓库根目录运行以下命令。

```powershell
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
cargo build --manifest-path src/AOOSTAR.RustUI/Cargo.toml --release --locked
cargo test --manifest-path src/AOOSTAR.RustUI/Cargo.toml --release --locked
```

Rust 负责桌面、详情页和小窗，.NET 宿主负责托盘与系统交互。上述命令分别构建组件，不会注册服务或安装驱动。

## 制作社区版 EXE

准备 PowerShell 7.4 或更新版本、Microsoft VC++ x64 运行库，以及 [PawnIO 官方项目](https://github.com/namazso/PawnIO/releases) 的 2.2.0 安装器。请将安装器放在仓库外，SHA-256 应为 `1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032`。

```powershell
.\tools\Build-Community.ps1 -PawnIoSetup 'D:\Downloads\PawnIO_setup.exe'
```

安装包输出到 `artifacts\community`。依赖均已缓存时可加 `-Offline`。构建脚本使用一次性密钥签署内部配置和组件清单，私钥不随包分发。应用内部校验凭据有效期为五年，到期需更换构建。EXE 本身没有 Windows 代码签名。

## 可选云服务

账号、反馈与更新检查默认未配置生产地址。本地联调可运行以下命令，将 [cloud.json.example](../src/AOOSTAR.Cloud/cloud.json.example) 另存为桌面宿主同目录下的 `cloud.json`，再启动控制中心。

```powershell
dotnet run --project src/AOOSTAR.Cloud -c Release -- --urls http://127.0.0.1:5086
```

远程服务请使用 HTTPS。更新检查仅查询版本。许可和署名见 [LICENSE](../LICENSE) 与 [第三方声明](../THIRD-PARTY-NOTICES.md)。

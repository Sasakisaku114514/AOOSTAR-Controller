# Windows 社区测试版

## 下载与选择

使用 Windows 11 x64。下载前请检查项目所有者、仓库名、版本及文件名。只想查看源代码时，下载源码 ZIP 即可。运行 EXE 完全自愿。

**安装包未签名，Windows 无法验证发布者身份。** 在保存文件的文件夹中运行以下 PowerShell 命令，逐位对照可信渠道提供的 `SHA256SUMS.txt`。

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\AOOSTAR-Controller-1.0.0-beta-community-win-x64.exe
```

匹配的哈希说明文件与该校验值对应。如果校验值和程序来自同一处，二者可能一起被替换。源码可读也无法证明某份 EXE 出自这份源码。来源不确定、哈希不符或系统阻止运行时，请停止安装。无需导入证书、关闭安全软件或修改 Windows 防护设置。

## 安装会更改什么

- 启动安装器会请求管理员权限，可在 Windows 权限提示中取消。选择安装位置并点击安装后，还会出现确认框。默认选“否”可返回安装页。关闭窗口可退出。
- 同意后，安装程序会部署桌面程序、显示看门狗、Agent 和 Guardian 服务，写入安装记录和应用配置。程序会读取硬件，在支持的设备上还可调整风扇及处理器功率。请确认机型与散热条件。
- 若 PawnIO 未就绪，安装程序会调用随包附带的官方 PawnIO 2.2.0 安装器。即使后续步骤未完成，驱动也可能留在系统中。卸载本应用会保留 PawnIO，以免影响使用它的其他程序。
- 不添加或删除 Windows 系统信任证书。社区版与其他渠道使用相同服务名，不能并存。如已安装其他版本，请先使用其卸载程序。
- 从 Windows“设置 → 应用 → 已安装的应用”卸载 AOOSTAR Controller。若需保留个人设置，请留意卸载页的数据选项。

## 制作社区版 EXE

除 [README 的编译环境](../README.md)外，需要 Windows 上的 PowerShell 7.4 或更新版本、已安装的 Microsoft VC++ x64 运行库，以及从 [PawnIO 官方项目](https://github.com/namazso/PawnIO/releases) 取得的原版 2.2.0 安装器。请在源码目录之外存放该文件。本版接受的 SHA-256 为 `1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032`。

```powershell
.\tools\Build-Community.ps1 -PawnIoSetup 'D:\Downloads\PawnIO_setup.exe'
```

默认输出在 `artifacts\community`。如果 NuGet 和 Cargo 已完整缓存依赖，可以加 `-Offline`。脚本本身不安装应用或驱动。构建目录中的 `work-*` 是中间文件，只取最外层的安装 EXE。普通构建不会启用 Rust 截图功能。

## 校验范围

构建时在内存生成一次性密钥，给配置、组件清单和 UI 主程序与程序集的摘要记录制作 CMS 分离签名。安装器校验嵌入包摘要，安装脚本核对清单和组件哈希，服务用应用专属的指纹检查配置和 UI。该指纹位于 `HKLM\SOFTWARE\AOOSTARController\Trust`，仅供本应用使用。私钥不随包发布。应用内部校验凭据有效期为五年，过期后需要安装新的构建。每次构建的校验值会变化。

可用 `--dry-run` 演练解包、必需文件检查、路径与退出码传递。该模式跳过管理员提权、安装脚本和真实硬件操作。发布前仍需在隔离的兼容设备上检查取消安装、全新安装、服务握手、驱动加载、重启、升级与卸载。

项目许可、第三方源码获取方式和署名见 [LICENSE](../LICENSE) 与 [第三方声明](../THIRD-PARTY-NOTICES.md)。

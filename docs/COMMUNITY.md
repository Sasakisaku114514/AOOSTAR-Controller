# Windows 社区版 · Beta

## 安装与卸载

适用于 Windows 11 x64。主分支与旧版安装包可能不同，请按安装包对应的标签核对源码。

**社区版 EXE 未签名。** 请在 PowerShell 中核对文件的 SHA-256，将示例文件名替换为实际文件名。

```powershell
Get-FileHash -Algorithm SHA256 -LiteralPath .\AOOSTAR-Controller-Setup.exe
```

请与可信来源提供的校验值比对。哈希用于检查文件内容，无法验证发布者身份。来源不明、校验不符或系统阻止运行时，请取消安装并保留系统安全设置。

- 其他渠道的版本共用服务名，请先卸载。启动安装器后确认管理员权限，选择安装位置、机型、语言及快捷方式。安装确认框默认选择“否”。
- 确认安装后会部署控制中心、显示看门狗及 Agent、Guardian 服务。缺少 PawnIO 时会尝试安装随包附带的官方驱动。安装器不会向 Windows 信任库添加证书。
- 首次启动须阅读并同意使用须知。硬件控制按实际检测结果开放，手动选择机型不会解锁写入。
- 从 Windows「设置 → 应用 → 已安装的应用」卸载。可按需保留个人设置。卸载或安装中断后，PawnIO 驱动可能仍保留在系统中。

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

# Windows versioning and release checks / Windows 版本与发布检查

[English](#version-fields) · [简体中文](#版本字段) · [Windows CI](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/windows.yml) · [Release checks / 发布检查](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/release-check.yml)

## Version fields

The fourth number identifies a particular Windows build. Keep it in every new release tag, installer name, release note and download link. Earlier three-part releases retain their original tags. The examples below describe the existing version and a hypothetical release candidate.

| Source / 来源 | Stable / 正式版 | Example candidate / 候选版示例 |
| --- | --- | --- |
| [Directory.Build.props](../Directory.Build.props) · `Version` | `1.1.1` | `1.1.2` |
| `AOOSTARAlphaVersion` and [Cargo package](../src/AOOSTAR.RustUI/Cargo.toml) | `1.1.1` | `1.1.2-rc.1` |
| `FileVersion` | `1.1.1.7` | `1.1.2.1` |
| Git tag / 标签 | `v1.1.1.7` | `v1.1.2.1-rc.1` |
| Installer / 安装包 | `AOOSTAR-Controller-Setup-1.1.1.7-x64.exe` | `AOOSTAR-Controller-Setup-1.1.2.1-rc.1-x64.exe` |

Update Cargo.lock when the package version changes. Use `alpha`, `beta` or `rc` with an optional numeric suffix for previews. Increment the build number for a new distribution of the same package. Preserve published tags and files.

## Before publishing

1. Start with a clean Windows checkout. Update the versions, bilingual notes, model limitations, download links and any changed third-party notices together. Review the [build requirements](COMMUNITY.en.md#package-the-community-installer).
2. Substitute the intended tag and local PawnIO path in the [commands below](#powershell). `-ExpectedTag` compares the supplied name with the version fields. Check the intended Git commit separately.
3. Windows CI checks the version fields, .NET build and tests, eight installer languages, Rust Clippy and Rust tests. Packaging also checks the EXE version resources and performs a payload dry run. Review hardware behavior separately. Record unresolved issues such as the MACO PRO 6850H firmware handoff warning (`1006`).
4. Review the EXE and `SHA256SUMS.txt` together in `artifacts\community\<tag>\`. A local rebuild uses a fresh internal key and timestamp, so its checksum may differ. Keep the exact files that were tested. State that the EXE is unsigned and needs administrator permission.
5. Publishing is manual. After publication, the verification workflow downloads the two files, checks names, sizes, GitHub digests and the checksum entry, then scans the installer with ClamAV without running it. For an existing four-part release, select **Run workflow**, choose `Windows` and enter its tag. Inspect the run summary. A checksum and scan cannot establish publisher identity or guarantee safe hardware behavior.

## 版本字段

第四段用于区分同一软件版本下的不同 Windows 构建。新发布的标签、安装包文件名、说明和下载链接都保留第四段。历史三段式标签保持原样。上表第二个版本仅演示候选版的写法。

修改包版本时同步更新 Cargo.lock。预览版后缀支持 `alpha`、`beta`、`rc`，可追加数字序号。同一包版本重新分发时递增构建号，保留已发布的标签与文件。

## 发布前后

1. 从干净的 Windows 工作区开始。同步更新版本、中英文说明、机型限制、下载链接和有变动的第三方声明。先检查[构建依赖](COMMUNITY.md)。
2. 将下方命令中的标签和 PawnIO 路径换成实际值。`-ExpectedTag` 会核对版本字段，目标提交需另行核实。
3. Windows 自动检查覆盖版本、.NET 构建与测试、八种安装语言、Rust Clippy 和测试。本地打包还会核验 EXE 版本并演练解包。硬件行为需单独验证，保留 MACO PRO 6850H 交还固件警告（`1006`）等未解决问题的说明。
4. 检查 `artifacts\community\<标签>\` 中成对生成的 EXE 和 `SHA256SUMS.txt`。每次构建都会生成新的内部密钥和时间戳，重新打包后的哈希可能不同。请保留实际受测文件，注明 EXE 未签名且安装需要管理员权限。
5. 发布需手动操作。发布后，工作流会下载两个文件，核对文件名、大小、GitHub 摘要和校验清单，再用 ClamAV 扫描安装包，全程不执行下载的 EXE。复查已有四段式版本时，在[发布检查](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/release-check.yml)选择 **Run workflow**，选择 `Windows` 并填写标签。结果见运行摘要。校验和扫描无法验证发布者身份，也不能保证硬件操作安全。

## PowerShell

```powershell
.\tools\Test-CommunityVersion.ps1 -Tag v1.1.1.7
.\tools\Build-Community.ps1 -ExpectedTag v1.1.1.7 -PawnIoSetup 'D:\Downloads\PawnIO_setup.exe'
```

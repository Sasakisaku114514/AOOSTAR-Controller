# Contributing / 参与项目

[English](#before-you-start) · [简体中文](#开始之前)

## Before you start

- For setup questions, visit [Discussions](https://github.com/Sasakisaku114514/AOOSTAR-Controller/discussions). For a bug, model report or idea, search [Issues](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues) and [choose a form](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues/new/choose). English and Chinese are welcome.
- Share only redacted excerpts. Use the [private reporting channel](SECURITY.md) for vulnerabilities. Do not retrigger a cooling fault or bypass protection to collect evidence.
- Start from the branch you intend to change. `Windows` is the default. The `linux` preview provides read-only monitoring, with Ubuntu on NEX 395 next. `fnOS` and `geakOS` are incomplete and on hold.

## Pull requests

Keep each change focused. Record what you tested, the commands and any untested hardware. For fan or power changes, explain limits, failure behavior and how firmware regains control. Keep binaries, credentials and diagnostic archives out of commits. Review the [license](LICENSE) and [community guidelines](CODE_OF_CONDUCT.md). Document the source, version, license and attribution for new dependencies in the [third-party notices](THIRD-PARTY-NOTICES.en.md).

Use the [Windows build guide](docs/COMMUNITY.en.md#build-from-source) and the checks below. See [versioning](docs/WINDOWS-RELEASE.md) for packaging changes. For Linux, follow the [preview workflow](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/.github/workflows/linux.yml).

## 开始之前

- 安装与使用问题请到[讨论区](https://github.com/Sasakisaku114514/AOOSTAR-Controller/discussions)。提交故障、兼容性反馈或建议前，请先搜索[已有问题](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues)，再[选择表单](https://github.com/Sasakisaku114514/AOOSTAR-Controller/issues/new/choose)。中英文均可。
- 只提供已脱敏的片段。安全漏洞请[私密报告](SECURITY.md#私密报告安全问题)。无需为了收集证据重复触发散热故障或绕过保护。
- 请从目标分支开始修改。默认分支为 `Windows`。`linux` 是只读监测预览版，下一步优先适配 Ubuntu 上的 NEX 395。`fnOS` 和 `geakOS` 均未完成，暂缓开发。

## 提交改动

每个拉取请求集中解决一个问题。写清验证命令、结果及未实测的硬件。涉及风扇或功耗时，请说明安全边界、故障处理和交还固件的方式。请勿提交二进制产物、凭据或诊断包。请阅读[许可协议](LICENSE)和[社区规范](CODE_OF_CONDUCT.md)。引入依赖时，在[第三方声明](THIRD-PARTY-NOTICES.md)中补全来源、版本、许可和署名。

Windows 依赖见[构建说明](docs/COMMUNITY.md)，打包改动请参阅[版本管理](docs/WINDOWS-RELEASE.md)。Linux 验证步骤见[预览版工作流](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/.github/workflows/linux.yml)。

## Windows checks / Windows 检查

```powershell
.\tools\Test-CommunityVersion.ps1
dotnet build AOOSTAR.slnx -c Release
dotnet test AOOSTAR.slnx -c Release --no-build
cargo clippy --release --all-targets --locked --manifest-path src/AOOSTAR.RustUI/Cargo.toml --target x86_64-pc-windows-msvc -- -D warnings
cargo test --release --locked --manifest-path src/AOOSTAR.RustUI/Cargo.toml --target x86_64-pc-windows-msvc
```

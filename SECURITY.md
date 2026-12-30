# Security policy

[English](#report-a-vulnerability) · [简体中文](#私密报告安全问题)

## Report a vulnerability

[Report a vulnerability privately on GitHub](https://github.com/Sasakisaku114514/AOOSTAR-Controller/security/advisories/new). Sign in to use the form. Please keep sensitive details out of public issues, discussions and pull requests.

This policy covers the community code on `Windows` and community builds published through [GitHub Releases](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases). Include the exact commit or installer version. If the issue affects an older build, identify it in the report. You do not need to reproduce a hardware fault on a newer build to report it.

Use the same private channel for Linux preview, fnOS and GEAK OS reports. Specify the branch, commit and package source. The NAS ports are incomplete and on hold. Do not deploy an experimental build on production storage to reproduce a problem.

Include what happened, the expected behavior, potential impact, and any steps you already took. For hardware issues, include the machine model, CPU, firmware, OS and kernel version where applicable, relevant error codes and timestamps. Remove usernames, device serial numbers, email addresses, tokens and other private data from any excerpts. Avoid uploading a complete diagnostic archive.

If cooling is uncertain or the controller cannot confirm a return to firmware control, stop the workload and pause fan and power changes. Do not bypass a protection lock to reproduce a problem.

## What you can verify

- [ClamAV runs](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3AWindows) show the commit and scan results for tracked repository files. A passing scan does not certify a separately distributed binary or guarantee safe hardware operation.
- [Release verification](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/release-check.yml) checks the published Windows installer and checksum file, then scans the EXE without running it. Look for the matching tag in the run summary.
- [Installation and checksums](docs/COMMUNITY.en.md) explains administrator permissions, services, drivers and how to verify the downloaded file. A SHA-256 match alone does not authenticate a publisher.
- [Hardware checks and known limitations](README.md#what-users-can-verify) distinguish software tests from checks on physical machines.

## 私密报告安全问题

请登录 GitHub，通过[私密漏洞报告入口](https://github.com/Sasakisaku114514/AOOSTAR-Controller/security/advisories/new)提交。请勿在公开的 Issue、讨论或拉取请求中披露敏感细节。

本政策涵盖 `Windows` 分支的社区版源码及通过 [GitHub Releases](https://github.com/Sasakisaku114514/AOOSTAR-Controller/releases) 发布的社区版。请注明具体提交或安装包版本。旧版本出现的问题也可报告，无需在新版本上重复触发硬件故障。

Linux 预览版、飞牛 fnOS 和 GEAK OS 的安全问题也请通过上方私密渠道报告，注明分支、提交及安装包来源。两个 NAS 平台尚未完成，现已暂缓开发。无需在生产存储设备上安装实验版复现问题。

请说明实际现象、预期行为、潜在影响和已经做过的操作。涉及硬件时，请附上机型、CPU、固件、操作系统及适用的内核版本、错误码和发生时间。只提供相关日志片段，删除用户名、设备序列号、邮箱、令牌等个人信息，避免直接上传完整诊断包。

如果无法确认散热正常或风扇已交还固件，请停止高负载任务，暂停调节风扇和功率。请勿绕过保护锁定来复现问题。

## 可以核实的内容

- [ClamAV 运行记录](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/clamav.yml?query=branch%3AWindows)列出提交及仓库文件的扫描结果。通过扫描不能证明另行分发的安装包或硬件操作绝对安全。
- [发布检查](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/release-check.yml)核对已发布的 Windows 安装包与校验文件，再扫描 EXE，不运行安装程序。请在运行摘要中核对版本标签。
- [安装与校验说明](docs/COMMUNITY.md)列出管理员权限、服务、驱动和文件校验方法。单独核对 SHA-256 不能验证发布者身份。
- [硬件检查与已知限制](README.zh-CN.md#用户可以核实什么)说明软件测试范围和仍需实机验证的问题。

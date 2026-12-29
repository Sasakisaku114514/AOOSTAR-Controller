# GEAK OS · x86-64

[English](#host-validation) · [简体中文](#宿主机验证) · [GEAK OS](https://www.geakos.com/) · [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux)

## Host validation

This branch tracks host compatibility separately from fnOS. GEAK OS documents a Debian base and support for x86 installs on Debian and Ubuntu. Test a **read-only snapshot on the host** before selecting an integration. The Linux build can see only what the current user and kernel expose. A container may hide devices or report host-wide counters.

1. Download a matching [Linux build](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux). Use the glibc archive first, without changing the NAS package database.
2. Confirm the actual kernel and C library. Compare CPU, available memory and sensor channels with the NAS status page. A generic Debian name can be valid. Do not infer GEAK OS from Debian alone.
3. Record the GEAK OS version separately, together with the board, kernel, missing readings and visible USB display candidates. Review the snapshot before sharing. Remove the extracted files and test output when done.

```sh
uname -m
uname -r
ldd --version 2>&1 | head -n 2
tar -xzf aoostar-0.1.0-preview.1-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux --json > snapshot.json
./aoostar-linux --html > report.html
```

No GEAK OS app store integration, automatic installation, new listener or hardware writes are enabled. Native application metadata, authentication and lifecycle hooks still require GEAK OS documentation and a test host.

## 宿主机验证

根据 [GEAK OS 官方说明](https://www.geakos.com/)，该系统以 Debian 为基础，亦提供面向 Debian 和 Ubuntu 的 x86 安装方式。本分支独立验证 GEAK OS，暂不套用飞牛的应用包、网关或账号接口。

先按上面命令在宿主机运行通用 glibc 压缩包，无需修改 NAS 的系统软件包。核对系统实际内核和运行库，再将 CPU、可用内存和传感器读数与 NAS 状态页对照。容器可能隐藏设备或显示宿主机总量。仅凭 Debian 发行版名称不能判定为 GEAK OS。

请记录 GEAK OS 版本、整机型号、内核、缺失的传感器和可见的小屏候选设备。分享前检查报告，测试结束后删除测试目录和报告。专用应用中心格式、鉴权和生命周期等待官方规范及实机验证。当前不自动安装、不开放新端口、不写入硬件。

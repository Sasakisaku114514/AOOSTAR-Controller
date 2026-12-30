# AOOSTAR Controller · GEAK OS

> [!IMPORTANT]
> **GEAK OS 开发未完成，暂缓推进。** 本分支保留已有的测试资料，尚无面向日常使用的正式安装包。当前 Linux 适配优先面向 [Ubuntu 上的 NEX 395](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/README.zh-CN.md)。

[English](README.md) · **简体中文** · [Windows 主分支](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) · [安全政策](SECURITY.md)

**GEAK OS · x86-64 · 宿主机兼容性验证**

本分支记录 GEAK OS 的适配进度。现阶段使用 [Linux 通用版](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/README.zh-CN.md) 的只读程序核对宿主机读数。专用应用包、登录鉴权、启停和卸载流程尚未接入，实机兼容性待验证。

## 先测试一次

1. 在宿主机用普通账户运行 `uname -m`、`uname -r` 和 `ldd --version`，确认处理器架构、内核和 C 运行库。在容器里看到的 CPU、内存或传感器可能与宿主机不同。
2. 登录 GitHub，打开最近一次成功的 [Linux 构建](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux)，下载并完整解压 `aoostar-linux-preview`。x86-64 且使用 glibc 的系统可在解压目录运行以下命令，无需安装系统软件包。

```sh
sha256sum -c SHA256SUMS
tar -xzf aoostar-*-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux --json > snapshot.json
./aoostar-linux --html > report.html
```

用浏览器打开本地报告，与 NAS 状态页核对 CPU、可用内存和可见传感器。请单独记录 GEAK OS 版本，系统名称有可能只显示 Debian。报告留在本地，分享前请检查内容。测试完可删除解压目录和报告。程序不会打开监听端口或写入硬件。

[宿主机验证步骤](docs/geakOS.md#宿主机验证) · [飞牛专用分支](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) · [许可协议](LICENSE)

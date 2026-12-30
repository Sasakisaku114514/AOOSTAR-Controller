# AOOSTAR Controller · fnOS

> [!IMPORTANT]
> **fnOS 开发未完成，暂缓推进。** 本分支保留已有的测试资料，尚无面向日常使用的正式安装包。当前 Linux 适配优先面向 [Ubuntu 上的 NEX 395](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/README.zh-CN.md)。

[English](README.md) · **简体中文** · [Windows 主分支](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) · [安全政策](SECURITY.md)

[![fnOS build](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/fnos.yml/badge.svg?branch=fnOS)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/fnos.yml?query=branch%3AfnOS)

**飞牛 fnOS · x86-64 · 原生应用调试版**

在飞牛桌面查看处理器、内存和系统开放的传感器读数，支持暂停刷新、切换中英文、导出 HTML 和 JSON。页面默认每 10 秒刷新一次，关闭后停止轮询。当前只读，缺失的传感器保留为空，不调节风扇、功耗或小屏。

## 安装前请了解

- 本分支使用飞牛原生 FPK 包。应用以专用账户运行，由统一网关处理用户会话，页面和导出仅供管理员访问。
- 当前可在本地生成未签名调试包，供专用测试机使用。自动化构建会模拟网关请求和启停流程。实机权限、升级、卸载和应用商店审核尚待验证，GitHub 不分发此调试包。
- 如果要在 Ubuntu 或 Debian 桌面打开监测窗口，或在其他应用中接入新版核心库，请转到 [Linux 通用版](https://github.com/Sasakisaku114514/AOOSTAR-Controller/blob/linux/README.zh-CN.md)。本分支的 FPK 独立构建和验证。

## 本地构建

在 Ubuntu x86-64 上准备 .NET 10 SDK、Python 3、Bash、curl 和 util-linux，使用普通账户运行。

```sh
git clone --branch fnOS --single-branch https://github.com/Sasakisaku114514/AOOSTAR-Controller.git
cd AOOSTAR-Controller
bash packaging/fnos/build.sh
(cd dist && sha256sum -c SHA256SUMS)
```

[平台配置与实机验收清单](docs/fnOS.md#简体中文) · [应用源码](src/AOOSTAR.FnOS) · [打包脚本](packaging/fnos) · [许可协议](LICENSE)

# AOOSTAR Controller · 飞牛 fnOS

[English](#english) · [简体中文](#简体中文) · [构建记录 / Builds](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/fnos.yml?query=branch%3AfnOS)

## 简体中文

这是用于专用测试机的 x86-64 原生应用调试包。使用 [fnpack](https://developer.fnnas.com/docs/cli/fnpack/) 1.3.4 的 `--nosign` 模式构建。尚未在飞牛实机上验证，不能作为已签名上架包提交。软件包内不包含开发者私钥、证书或系统凭据。

### 设计依据

| 项目 | 本分支的实现 | 规范 |
| --- | --- | --- |
| 应用身份 | 包名 `aoostarmonitor`，`platform=x86`，二进制为 x86-64，第三方原生应用 | [Manifest](https://developer.fnnas.com/docs/core-concepts/manifest/) |
| 版本与入口 | 国内版统一网关按官方案例声明最低版本 `1.1.3100`。这是网关要求，实际兼容范围待测。入口 `aoostarmonitor.main` | [原生应用案例](https://developer.fnnas.com/docs/examples/native/) |
| 桌面权限 | iframe 仅管理员可见。配置 `allUsers=false` 和 `control.accessPerm=readonly`，后端独立检查权限 | [应用入口](https://developer.fnnas.com/docs/core-concepts/app-entry/) |
| 服务权限 | 专用包用户运行，不请求共享文件夹、附加用户组或 root 权限 | [应用权限](https://developer.fnnas.com/docs/core-concepts/privilege/) |
| 请求路径 | 只监听 `TRIM_APPDEST/app.sock`。网关挂载点为 `/app/aoostarmonitor`。后端校验 `X-Trim-Userid` 和 `X-Trim-Isadmin`，不使用独立 TCP 端口 | [统一网关](https://developer.fnnas.com/docs/core-concepts/gateway-registration/) |
| 生命周期 | `cmd/main` 支持启动、停止、状态查询。停止状态返回 3。升级和卸载前停止自身进程。运行时只管理自己的 PID、锁文件和套接字 | [生命周期](https://developer.fnnas.com/docs/core-concepts/framework/) · [环境变量](https://developer.fnnas.com/docs/core-concepts/environment-variables/) |

页面默认每 10 秒刷新，可暂停、中英文切换、导出 HTML 或 JSON。请求按需采样，短时间内共享快照。关闭页面后不持续轮询。无传感器时保留空值，USB 小屏仅统计候选设备。报告由浏览器下载，服务不持久化监测历史，不访问 NAS 个人文件。

[官方文档索引](https://developer.fnnas.com/llms.txt)列出了宿主平台配置、页面交互、授权和文件能力。本次查阅未找到公开的风扇曲线、SMU 功耗或机身小屏写入 API。本版只读取 Linux 当前可见的 procfs、sysfs 和发行版信息。后续控制能力须单独核对硬件接口和权限。

### 构建与实机验收

1. 在 Ubuntu x86-64 构建机上，使用 .NET 10 SDK、Python 3、curl、Bash 和 util-linux，以普通用户运行 `bash packaging/fnos/build.sh`。脚本校验官方工具哈希，并对解包后的程序模拟网关请求和生命周期。成功后在 `dist/` 执行 `sha256sum -c SHA256SUMS`。应用版本采用工具接受的数字格式 `0.1.0-1`。CI 只检查构建，不发布未签名包。
2. 使用专用测试 NAS，记录型号、CPU、fnOS 版本、内核及运行库。在应用中心使用[手动安装](https://developer.fnnas.com/docs/quick-started/test-application/)。如果系统不接受无签名调试包，按平台要求使用开发者签名，不关闭系统保护。
3. 启动后确认管理员可以打开页面，普通用户不能通过直达链接读取页面或导出报告。确认网关可以访问应用用户创建的私有套接字，若无法访问先核实网关运行身份和目录权限，勿向所有用户开放套接字。
4. 与宿主机系统监视器逐项对照，记录传感器缺失、名称、单位及实际偏差。检查暂停、恢复、语言切换和两个导出按钮。
5. 测试重复启动、停止、重启系统、原地升级及卸载。确认进程、套接字、应用目录和测试文件清理情况。删除测试期间下载的报告，保留用户已有数据。

模拟测试不能覆盖 NAS 登录转发、系统用户创建、目录授权、内核驱动或应用中心卸载。上架前另行完成[开发者签名](https://developer.fnnas.com/docs/quick-started/app-signing/)和[上架审核](https://developer.fnnas.com/docs/quick-started/publish-application/)。

## English

The x86-64 fnOS preview uses the native package format and a dedicated application account. It exposes only a Unix socket under the installed target. The fnOS unified gateway authenticates sessions. The application checks both the user ID and administrator status before serving the dashboard or an export. It requests no NAS shares or hardware write permissions.

Build on Ubuntu x86-64 as a regular user with .NET 10, Bash, Python 3, curl and util-linux. Run `bash packaging/fnos/build.sh`. The build checks the downloaded fnpack binary against a pinned hash, generates an unsigned debug FPK, then tests the extracted service with simulated gateway requests and lifecycle calls. The debug package stays in your local `dist/` directory. CI does not publish it.

Install only on a dedicated fnOS test unit. The domestic gateway minimum follows the official example. Validate the actual system version, socket permissions, admin and user access, sensor readings, HTML and JSON exports, process restarts, upgrades and removal on real hardware. A debug package cannot be submitted to the app store. The [official developer guide](https://developer.fnnas.com/docs/guide/) covers signing and review.

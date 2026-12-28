# 1.1.0 model and BIOS coverage

**English** · [简体中文](#简体中文) · [USB panels](usb-panel-1.1.en.md)

The [AOOSTAR download center](https://aoostar.com/pages/drives-systems) lists 34 BIOS entries, including duplicate downloads and shared firmware. The table groups them by product. Dates on the site are publication dates. This update neither downloads nor flashes firmware.

**Shared** means the controller has a power profile for matching hardware. Quiet, Balanced and Performance use 30/35/40, 40/45/54 and 45/54/65 W respectively (STAPM, slow PPT, fast PPT). Custom covers 30–70 W. The service still checks the physical board, CPU identity and device capabilities. **Monitor** means identification and available telemetry only. A listing does not establish a fan channel or verify a write.

| Product | CPU in the catalog | Profile |
| --- | --- | --- |
| GEM10 | 6800H, 7735H, 7735HS, 7840HS, 7940HS | Shared |
| GEM12 | 6900HX, 7840HS, 8745HS, 8845HS, PRO 8845HS, 8945HS | Shared |
| GEM12 Max | 6900HX, 8745HS, 8845HS | Shared |
| GEM12+, GEM12+ Pro | 8845HS, PRO 8845HS | Shared |
| GEM12+ | PRO 8945HS | Shared |
| GEM12 Pro / Pro Max | 8845HS, also PRO 8845HS on Pro | Shared |
| GEM12 Intel, GEM10 Intel | 12900HK / 13900H, N100 respectively | Monitor |
| GEM12 | 5825U | Monitor |
| G-FLIP AMD | HX 370, 8845HS, H 255 and existing profiles | Shared, firmware checks apply |
| MACO / MACO-L | 6850H, H 255, HX 470, also 8845HS on MACO | Shared |
| GT37 | HX 370 | 35 / 45 / 54 W |
| GOD77 / GOD78 / GOD88 | 7735HS / 7840HS / 8845HS respectively | Monitor |
| GOD Y / GOD Z | 7940HX / 7435HS respectively | Monitor |
| R1 / R7 | N100, N150 / 5700U, 5825U respectively | Monitor |
| WTR Pro | N100, N150, 5825U | Monitor |
| WTR Max AMD / Intel | 8845HS, PRO 8845HS / 1235U respectively | Monitor |
| MN58 / G5 / TA95X3D | 5800U / 5825U / 9955HX3D respectively | Monitor |

[WTR Max AMD](https://aoostar.com/products/aoostar-wtr-max-amd-r7-pro-8845hs-11-bays-mini-pc) includes the PRO processor variant. [GOD Z](https://aoostar.com/products/aoostar-godz-amd-ryzen-7-7435hs-amd-radeon-rx-6600m8g-mini-gaming-pc) uses the retail CPU name 7435HS. The shorter BIOS label is a search alias. The RX 7600 XT on GOD Y is a GPU. CPU references for [GOD77](https://www.notebookcheck.net/Aoostar-GOD77-review-Mini-PC-with-lighting-effects-and-AMD-Ryzen-7-7735HS-in-an-eye-catching-cyberpunk-case.808283.0.html), [GOD78](https://www.gizmochina.com/2023/11/03/aoostar-god78-mini-pc-launched/) and [GOD88](https://www.notebookcheck.net/AOOSTAR-GOD88-gaming-mini-PC-debuts-with-AMD-Ryzen-7-8845HS-and-Cyberpunk-themed-design.799443.0.html) supplement the model-only BIOS labels.

## 简体中文

上表按[官网 BIOS 清单](https://aoostar.com/zh/pages/drives-systems)归并重复项和共用固件，同时保留已有机型。官网日期是发布日期。软件不会自动下载或刷写 BIOS。

- **Shared** 表示匹配通用功耗表。安静、平衡、性能三档依次为 30/35/40、40/45/54、45/54/65 W，顺序为 STAPM、慢速 PPT、快速 PPT。自定义范围为 30–70 W。GT37、AI Max 395 和已有 7735U 专属表不变。
- **Monitor** 表示仅监控。新收录的主板和 NAS 在核对控制通道前只显示可读数据。Intel、GOD Y 和 GOD Z 保持仅监控。N1 Pro 不在目录内。
- GEM12+ Pro 可能仅上报 GEM12。处理器为 PRO 8845HS 时，安装器与界面优先显示 GEM12+ Pro。设备服务仍按实际主板、CPU 和硬件探测结果判断。此组合已通过离线回放，真实写入和风扇转速待实机核对。
- [USB 小屏](usb-panel-1.1.md)先开放 GEM12+ Pro 和 Pro Max 的预览。普通 Pro 和 WTR Max 两个平台保留接口。选择档案不会自动打开串口。

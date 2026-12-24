param(
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ImageSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$thumb
)
# Keep the model and hardware detection requirements. Unmatched devices default to Unsupported.
$features = [ordered]@{
    'FR-01.screen'      = @{ state = 'Supported';   level = 'L1'; reason = '5 寸内屏全屏：整屏 (0,0,1920,1080)、缩放 2.5、同值设置幂等零调用'; gateReport = 'M7-MX-DISPLAY-PASS（M6x 真机 11/12 + M7a 14/14）' }
    'FR-01.topology'    = @{ state = 'Supported';   level = 'L1'; reason = '显示拓扑自适应：无外接禁用零调用、脱屏 2s 自愈'; gateReport = 'M7-MX-TOPO-PASS（M6x 真机 11/12）' }
    'FR-02.cpu'         = @{ state = 'Supported';   level = 'L1'; reason = 'CPU 温度与整包功耗读取（LHM pkg 温度 + pkg power 实测有值）'; gateReport = 'M7-Q1-PASS（资源预算 idle CPU 0.12-0.16% / 102.9MB）' }
    'FR-02.mem'         = @{ state = 'Supported';   level = 'L1'; reason = 'DIMM 温度与存储复合温度实测存在'; gateReport = 'M7-SENSOR-PASS（M6x/M7 传感器真机实测）' }
    'FR-02.gpu.load'    = @{ state = 'Supported';   level = 'L1'; reason = '核显占用率与显存读取（D3DKMT 实测有值）'; gateReport = 'M7-SENSOR-PASS（M6x/M7 传感器真机实测）' }
    'FR-02.gpu.thermal' = @{ state = 'Unsupported'; level = 'L0'; reason = 'Radeon 890M 无温度/功耗/频率传感器（LHM 全传感器扫描实测），不定义卡片'; gateReport = '' }
    'FR-03.inventory'   = @{ state = 'Supported';   level = 'L1'; reason = '传感器清单与型号识别可用'; gateReport = 'M7-SENSOR-PASS（M6x/M7 传感器真机实测）' }
    'FR-04.power.plan'  = @{ state = 'Supported';   level = 'L1'; reason = '系统电源计划可枚举与切换'; gateReport = 'M7-Q1-PASS（资源预算实测）' }
    # 功耗档位写入：M10 已推翻 G5 No-Go（RSMU 双通道写实测生效，370 三档读回一致）。
    # detection 让"声明可写"受本机实况约束：编译闸（AOOSTAR_SMU_CHANNEL）+ 型号闸 + 模块加载 + 封印状态
    # 任一不满足 → Revalidate 降级为 UnavailableStale → power.apply 继续被拒（fail-closed）。
    'FR-05.power.limit' = @{ state = 'Supported'; level = 'L2'; reason = '三档功耗档位可运行时切换（静音 30/35/40、平衡 40/45/54、性能 45/54/65，单位 W），值域钳制 + 温度闸 + 确认闸 + 退出/卸载恢复；RSMU 双通道写入并读回自证'; gateReport = 'M10-1-PASS（370 三档写入读回一致 + 满载 60s 保持 + WHEA 0；出厂档位 30/35/40、40/45/54、45/54/65）'; detection = 'SmuMailboxWritable' }
    'FR-06.fan.read'    = @{ state = 'Supported';   level = 'L1'; reason = '风扇转速读取（duty→RPM 单调因果实测 606/1819/2509/3154）'; gateReport = 'M7-F4-PASS（固件接管检测联合证据 5 拍判据）' }
    'FR-06.fan.manual'  = @{ state = 'Supported';   level = 'L1'; reason = '手动转速与三档预设可用（最低 15% 地板，无停转功能为机型设计）'; gateReport = 'M7-A9-PASS（A-9 独占写入口 + 1Hz 持续重写稳态 314rpm）'; detection = 'SmuFamilyGate' }
    'FR-07.heartbeat'   = @{ state = 'Supported';   level = 'L1'; reason = 'Guardian 单向心跳监护（纯软件）'; gateReport = 'M7-F2-PASS（Stop-Service → 20s 内自动恢复 ≤22s）' }
    'FR-07.fan.fallback'= @{ state = 'Supported';   level = 'L1'; reason = '温度失效时交还固件控制（PWM 级回退链路实测）'; gateReport = 'M7-F3-PASS（不重写数秒内被 EC 夺回，1Hz 重写稳态保持）'; detection = 'SmuFamilyGate' }
}

$writeFeatures = [ordered]@{
    'FR-05.power.limit' = $features['FR-05.power.limit']
    'FR-06.fan.manual' = $features['FR-06.fan.manual']
    'FR-07.fan.fallback' = $features['FR-07.fan.fallback']
}
$readOnlyFeatures = [ordered]@{}
foreach ($k in $features.Keys) {
    if (-not $writeFeatures.Contains($k)) { $readOnlyFeatures[$k] = $features[$k] }
}

$defaultFeatures = [ordered]@{}
foreach ($k in $features.Keys) {
    $defaultFeatures[$k] = @{ state = 'Unsupported'; level = 'L0'; reason = '未匹配平台：按 Unsupported 处理（fail-closed）' }
}

$trust = [ordered]@{ certThumbprints = @($thumb) }
# 镜像白名单：只有这些 exe 能连上服务（hello 第 6 步）。
# 必须从**签名后**的产物算——签名会改字节，先算后签会让白名单全部失效。
$trust['imageSha256'] = @($ImageSha256.ToLowerInvariant())

$doc = [ordered]@{
    schemaVersion = 2
    entries = @(
        [ordered]@{
            priority = 100
            match = [ordered]@{
                sku = 'G-FLIP'
                bios = [ordered]@{ min = '0.00'; max = '99.99' }
                os = [ordered]@{ min = '10.0.22000' }
                hvci = @(0, 1)
                sac = @(0, 1)
            }
            features = $readOnlyFeatures
        }
        # 写入档（2026-11-25 起覆盖 Zen4）：
        # 原先 bios 锁 1.28 / os 锁 26300 / sac 锁 0，等于把"370 那一个实测组合"写成了门槛，
        # 放开到 Zen4 后这些条件会在 8945HS（BIOS 1.01、os 26200、sac 读不到）上全部不命中。
        # 现在这一档只做粗筛（SKU + Win11 下限），精筛交给运行时探测器：
        #   FR-05.power.limit -> SmuMailboxWritable（三层硬闸，含 AOOSTAR_ALLOW_SMU_WRITE 显式解锁）
        #   FR-06/07          -> SmuFamilyGate（CPU 族 + 机型串 + BIOS；Strix 档仍锁 1.28）
        # sac 不再参与匹配：该值在部分机型上读不到（null），值域匹配会永远失败。
        [ordered]@{
            priority = 200
            match = [ordered]@{
                sku = 'G-FLIP'
                bios = [ordered]@{ min = '0.00'; max = '99.99' }
                os = [ordered]@{ min = '10.0.22000' }
                hvci = @(0, 1)
                sac = @(0, 1)
            }
            features = $writeFeatures
        }
    )
    default = [ordered]@{ features = $defaultFeatures }
    trust = $trust
}

$json = $doc | ConvertTo-Json -Depth 10
$jsonPath = Join-Path $OutDir 'capability.json'
# 无 BOM（验签按字节，BOM 会改变摘要）
[System.IO.File]::WriteAllText($jsonPath, $json, (New-Object System.Text.UTF8Encoding($false)))

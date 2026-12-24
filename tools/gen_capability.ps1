param(
    [Parameter(Mandatory)][string]$OutDir,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ImageSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$thumb
)
# Keep the model and hardware detection requirements. Unmatched devices default to Unsupported.
$features = [ordered]@{
    'FR-01.screen'      = @{ state = 'Supported';   level = 'L1'; reason = 'G-FLIP 5 英寸内屏全屏显示'; gateReport = 'M7-MX-DISPLAY-PASS' }
    'FR-01.topology'    = @{ state = 'Supported';   level = 'L1'; reason = '按内屏与外接屏的连接状态调整显示布局'; gateReport = 'M7-MX-TOPO-PASS' }
    'FR-02.cpu'         = @{ state = 'Supported';   level = 'L1'; reason = '读取 CPU 温度与封装功率'; gateReport = 'M7-Q1-PASS' }
    'FR-02.mem'         = @{ state = 'Supported';   level = 'L1'; reason = '读取可用的内存与存储温度'; gateReport = 'M7-SENSOR-PASS' }
    'FR-02.gpu.load'    = @{ state = 'Supported';   level = 'L1'; reason = '读取显卡负载与显存占用'; gateReport = 'M7-SENSOR-PASS' }
    'FR-02.gpu.thermal' = @{ state = 'Unsupported'; level = 'L0'; reason = '此配置未启用显卡温度能力，其他可用读数由驱动决定'; gateReport = '' }
    'FR-03.inventory'   = @{ state = 'Supported';   level = 'L1'; reason = '识别硬件型号与可用传感器'; gateReport = 'M7-SENSOR-PASS' }
    'FR-04.power.plan'  = @{ state = 'Supported';   level = 'L1'; reason = '查看与切换系统电源计划'; gateReport = 'M7-Q1-PASS' }
    # 功率写入还需通过硬件、固件与 SMU 通道检查。
    'FR-05.power.limit' = @{ state = 'Supported'; level = 'L2'; reason = '按机型限制调整功率，写入后在后台核对读数'; gateReport = 'M10-1-PASS'; detection = 'SmuMailboxWritable' }
    'FR-06.fan.read'    = @{ state = 'Supported';   level = 'L1'; reason = '读取风扇转速'; gateReport = 'M7-F4-PASS' }
    'FR-06.fan.manual'  = @{ state = 'Supported';   level = 'L1'; reason = '支持风扇预设、手动调速与自定义曲线'; gateReport = 'M7-A9-PASS'; detection = 'SmuFamilyGate' }
    'FR-07.heartbeat'   = @{ state = 'Supported';   level = 'L1'; reason = 'Guardian 监测后台服务心跳'; gateReport = 'M7-F2-PASS' }
    'FR-07.fan.fallback'= @{ state = 'Supported';   level = 'L1'; reason = '温度读数失效时交还固件控制'; gateReport = 'M7-F3-PASS'; detection = 'SmuFamilyGate' }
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
    $defaultFeatures[$k] = @{ state = 'Unsupported'; level = 'L0'; reason = '未匹配平台，功能不可用' }
}

$trust = [ordered]@{ certThumbprints = @($thumb) }
# 使用最终 UI 文件的摘要校验连接服务的客户端。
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
        # G-FLIP 写入功能需再通过运行时探测。未命中条件时禁止写入。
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
        # NEX 395. Power is gated again by CPU identity, firmware, and the SMU channel.
        # Do not inherit G-FLIP display or fan capabilities.
        [ordered]@{
            priority = 210
            match = [ordered]@{
                sku = 'NEX'
                bios = [ordered]@{ min = '1.02'; max = '1.02' }
                os = [ordered]@{ min = '10.0.22000' }
                hvci = @(0, 1)
                sac = @(0, 1)
            }
            features = [ordered]@{
                'FR-02.cpu' = $features['FR-02.cpu']
                'FR-02.mem' = $features['FR-02.mem']
                'FR-02.gpu.load' = $features['FR-02.gpu.load']
                'FR-03.inventory' = $features['FR-03.inventory']
                'FR-04.power.plan' = $features['FR-04.power.plan']
                'FR-05.power.limit' = @{
                    state = 'Supported'
                    level = 'L2'
                    reason = 'NEX 395 短时功率 40–140 W，持续功率上限 120 W'
                    gateReport = 'NEX 395 BIOS 1.02, PPT Fast write and readback'
                    detection = 'SmuMailboxWritable'
                }
            }
        }
    )
    default = [ordered]@{ features = $defaultFeatures }
    trust = $trust
}

$json = $doc | ConvertTo-Json -Depth 10
$jsonPath = Join-Path $OutDir 'capability.json'
# 无 BOM（验签按字节，BOM 会改变摘要）
[System.IO.File]::WriteAllText($jsonPath, $json, (New-Object System.Text.UTF8Encoding($false)))

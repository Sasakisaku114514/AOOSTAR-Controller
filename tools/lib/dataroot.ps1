# AOOSTARController 数据根快照与比较（N20：安装器"用户数据有没有被碰"的唯一判据）
#
# 为什么要有这份库：旧判据只数文件数与字节数，且只判"before 有 → after 无"。
# 三种真实丢失都能从它眼皮下溜过去：
#   ① 子目录被清空（目录还在、文件数也可能没变）
#   ② 关键文件消失（power-write.pending 没了 = 上一笔半程写事务的封印记录没了）
#   ③ 注册表整键被删（卸载项没了 = 应用和功能里再也找不到这个产品）
#
# 为什么必须是**纯函数**：install_aoostar.ps1 dot-source 它，AOOSTAR.Tools.Tests 也 dot-source
# 同一份（起 powershell 进程、构造临时目录真跑）。两份判据迟早漂移，所以只留一份；
# 也正因如此，这里不允许读调用方的全局变量（$DataRoot/$InstallRoot 一律走参数）。
#
# "回到安装前状态"在这份文件里落成可比较的形状：
#   子目录清单  —— DataRoot 下所有子目录（相对路径，排除我们自己的 rollback\）
#   关键文件    —— 只判存在性，不判内容：升级期间服务会正常追加审计、刷新心跳
#   注册表键    —— 卸载项（整键存在性，必须存在）
# 只判"减少"：新增文件、新增子目录、字节数变化都可能是合法写入（日志滚动、审计追加）。
#
# 审计头（HKLM\SOFTWARE\AOOSTARController\AuditHead）的判据（2026-11-13 B6，2026-11-16 复核纠正口径）：
# 每条链一个子键，值是单个 40 字节 REG_BINARY（seq int64 + hash 32 字节）。**头丢了就是真丢失**：
#   B7 起 AuditWriter 在「头读不到但该链日志已有记录」时直接抛 AuditUnavailable（拒绝写入，
#   理由串 audit-head-missing-but-log-present:{chain}:seq={n}），**不再回 genesis 首写**。
#   但危险窗口仍在升级过程里：头丢了之后，下一次"真首写"判断依赖日志是否为空——
#   日志被一起清掉时链就会以 seq=1 重新诞生。所以"审计头是派生数据、能按日志重建"是**错的**：
#   真能重建就等于删头即可洗证据，安全设计上也不该允许。判据因此是"必须存在且不倒退"。
#   基线里有的链，after 必须还在、head 必须仍是 40 字节、seq 只能前进；seq 持平还要求 hash
#   也一致（同 seq 不同 hash = 链被按 genesis 重写后又写了一条，见 Get-AOOSTARControllerAuditHeadState）。
#   键缺失 / 子键缺失 / 长度不符一律判 lost（见 Wait-AOOSTARControllerAuditHeadNotRegressed，服务启动后验）。
#
# 采样位置仍然是关键（这才是 370 假红的来源）：after 快照排在服务启动之后时，任何"服务会改写
# 这个键"的实现都会把正常行为读成丢失。主判据因此排在服务段之前，服务段之后只做本条"不倒退"。

function Get-AOOSTARControllerDataRootSnapshot {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        # 默认值就是生产路径；测试可以传临时字符串（不存在 → False），不需要写注册表。
        [string]$UninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController',
        [string]$AuditHeadKey = 'HKLM:\SOFTWARE\AOOSTARController\AuditHead'
    )

    $present = Test-Path -LiteralPath $Root
    $subdirs = New-Object 'System.Collections.Generic.List[string]'
    # 三个名字都必须是**真实存在**的（2026-11-13 B3 复核）：
    #   power-write.pending —— DataRoot 下的半程写事务封印记录
    #   settings.json       —— 机器级设置（HostPaths.MachineSettings）
    #   audit\*-*.log       —— 审计卷（{chain}-YYYYMM.log，如 svc-202611.log）
    # 探针写成没有写入方的名字，等于这条判据永不命中：旧表里的 prefs.json（真实文件是
    # %LOCALAPPDATA%\AOOSTARController\ui-prefs.json，不在 DataRoot）与 audit\head.*（head 是注册表值名，
    # 磁盘上没有这种文件）都属此类。
    # 刻意不探 heartbeat.bin：它每次心跳都重写，快照会踩到"瞬时不存在"而误报丢失。
    $probeNames = @('power-write.pending', 'settings.json', 'audit\*-*.log')
    $probes = [ordered]@{}
    foreach ($n in $probeNames) { $probes[$n] = 0 }
    $fileCount = 0
    $bytes = [int64]0

    if ($present) {
        # 手写广度优先而不是 Get-ChildItem -Recurse：rollback\ 里是整份旧安装（数百 MB），
        # 递归进去会把"量一下数据目录"变成接近一次全盘读取的开销；而它恰恰不该进判据——
        # 安装过程本来就会新建快照、成功后再收敛旧快照，计进去必然误报"子目录减少"。
        $pending = New-Object 'System.Collections.Generic.Queue[string]'
        $pending.Enqueue('')
        while ($pending.Count -gt 0) {
            $rel = [string]$pending.Dequeue()
            $dir = if ($rel -eq '') { $Root } else { Join-Path -Path $Root -ChildPath $rel }
            $children = @(Get-ChildItem -LiteralPath $dir -Force -ErrorAction SilentlyContinue)
            foreach ($child in $children) {
                $childRel = if ($rel -eq '') { $child.Name } else { $rel + '\' + $child.Name }
                if ($child.PSIsContainer) {
                    if ($rel -eq '' -and $child.Name -eq 'rollback') { continue }
                    $subdirs.Add($childRel)
                    $pending.Enqueue($childRel)
                    continue
                }
                $fileCount++
                $bytes += [int64]$child.Length
                foreach ($n in $probeNames) {
                    # -like 对没有通配符的名字等价于相等；audit\*-*.log 则是通配（匹配所有链的月度卷）
                    if ($childRel -like $n) { $probes[$n] = [int]$probes[$n] + 1 }
                }
            }
        }
    }

    $subdirList = $subdirs.ToArray()
    [array]::Sort($subdirList, [System.StringComparer]::OrdinalIgnoreCase)

    # 审计头的各链 **40 字节 head** 一起拍下来（整套 seq+hash）：它是服务启动后"必须存在且不倒退"
    # 判据的基线，也是回滚"按链还原"的写入源（见 Wait-AOOSTARControllerAuditHeadNotRegressed）。
    # 只拍 seq 不够：同 seq 不同 hash 是"链被重写"，见 Get-AOOSTARControllerAuditHeadState。
    # Registry['audit-head-key'] 只用于日志对照，不参与 Compare 的 lost 判定——链级判据需要
    # 子键与 head 长度，键存在性证明不了什么。
    $auditHeads = Get-AOOSTARControllerAuditHeadState -AuditHeadKey $AuditHeadKey

    return [pscustomobject]@{
        Root      = $Root
        Present   = $present
        Subdirs   = @($subdirList)
        Files     = $fileCount
        Bytes     = $bytes
        Probes    = $probes
        Registry  = [ordered]@{
            'uninstall-key'  = (Test-Path -LiteralPath $UninstallKey)
            'audit-head-key' = (Test-Path -LiteralPath $AuditHeadKey)
        }
        AuditHeads = $auditHeads.Heads
        # 坏头（长度不符 / 值缺失）单独带出来，只为展示：它们不进 AuditHeads（没有可比的 40 字节），
        # 但必须在安装日志里露面，见 Format-AOOSTARControllerDataRootSnapshot。
        AuditHeadsBroken = $auditHeads.Broken
    }
}

# 快照的一行可读形式（进安装日志的 before/after 行）。
# 刻意不用 " root=" 这种字段名：完成页的 ParseRoot 以 " root=" 为记号、以 " files=" 为结束边界。
function Format-AOOSTARControllerDataRootSnapshot {
    param([Parameter(Mandatory = $true)]$Snapshot)

    if (-not $Snapshot.Present) { return 'absent' }

    $keyText = @()
    foreach ($k in $Snapshot.Probes.Keys) { $keyText += ($k + ':' + [int]$Snapshot.Probes[$k]) }
    $regText = @()
    foreach ($k in $Snapshot.Registry.Keys) { $regText += ($k + ':' + [string]$Snapshot.Registry[$k]) }

    # 审计头逐链补 seq + hash 前 8 字节（B7，2026-11-16）：只报"键在不在"看不出"链被重写/头被删"。
    # 370 上的形态正是键还在（guardian 子键仍存）、svc 头却没了——旧格式一行 audit-head-key:True
    # 看起来完全正常，实际 svc 链已经从头开始。seq@hash 前缀让"从头开始"在日志里直接可见。
    # 取 head 的第 9–16 字节（= hash 前 8 字节）：head 的前 8 字节是 seq 的 LE 编码，
    # 序列化出来恒为 xx00000000000000，对排障没有信息量。
    # 读不出来写 ?，不吞掉也不猜（猜一个值比缺一个值更危险）。
    if ($null -ne $Snapshot.AuditHeads) {
        foreach ($chain in @($Snapshot.AuditHeads.Keys)) {
            $seqText = '?'
            $hashText = '?'
            try {
                $blob = [byte[]]$Snapshot.AuditHeads[$chain]
                $seqText = [string](Get-AOOSTARControllerAuditHeadSeq -Blob $blob)
                if ($blob.Length -ge 16) {
                    $hashText = -join (@($blob[8..15]) | ForEach-Object { $_.ToString('x2') })
                }
            } catch {
                # 长度/解码异常：保留 ?（本函数只负责展示，判丢失在 Compare/Wait 里）。
                $seqText = '?'
                $hashText = '?'
            }
            $regText += ('audit-head:' + $chain + '=' + $seqText + '@' + $hashText)
        }
    }

    # 坏头也必须露面（B7 复核）：它们不在 AuditHeads 里，若这里不补，该链在展示行里
    # "一个 token 都不出现"——370 上会被读成"svc 少了一项"而不是"svc 头坏了"。
    if ($null -ne $Snapshot.AuditHeadsBroken) {
        foreach ($chain in @($Snapshot.AuditHeadsBroken.Keys)) {
            $regText += ('audit-head:' + $chain + '=?@?')
        }
    }

    return ('files=' + $Snapshot.Files + ';bytes=' + $Snapshot.Bytes +
        ';dirs=' + @($Snapshot.Subdirs).Count +
        ';keys=' + ($keyText -join ',') +
        ';registry=' + ($regText -join ','))
}

# 比较两次快照。返回值只有三种形态：
#   preserved              —— 没有可判定的丢失
#   lost:<原因>            —— 关键文件消失 / 子目录减少 / 注册表键消失 / 数据根整体消失
#   absent                 —— 前后都不存在（本次没有数据目录，调用方按 n/a 记）
function Compare-AOOSTARControllerDataRootSnapshot {
    param(
        [Parameter(Mandatory = $true)]$Before,
        [Parameter(Mandatory = $true)]$After
    )

    if (-not $Before.Present -and -not $After.Present) { return 'absent' }
    if ($Before.Present -and -not $After.Present) { return 'lost:data-root-missing' }

    # 关键文件：只在"装前有、装后没有"时判丢失。装前没有的（新机、尚未产生 pending）不算丢失。
    foreach ($name in $Before.Probes.Keys) {
        if ([int]$Before.Probes[$name] -gt 0 -and [int]$After.Probes[$name] -le 0) {
            return ('lost:key-file:' + $name)
        }
    }

    # 子目录：按名字比对（Windows 路径大小写不敏感），少一个就报——"目录还在但内容被清空"
    # 这种情况字节数会变，旧判据看不出来，这里用目录清单兜住。
    $afterDirs = @{}
    foreach ($d in @($After.Subdirs)) { $afterDirs[([string]$d).ToLowerInvariant()] = $true }
    foreach ($d in @($Before.Subdirs)) {
        if (-not $afterDirs.ContainsKey(([string]$d).ToLowerInvariant())) {
            return ('lost:subdir:' + $d)
        }
    }

    foreach ($k in $Before.Registry.Keys) {
        # 审计头不在这条判据里：它的"存在"不止是键，还要逐链看子键与 40 字节 head——
        # 键在而某条链丢了同样是丢失。所以它整条走 Wait-AOOSTARControllerAuditHeadNotRegressed
        # （服务启动后按链比较），这里跳过，避免两套口径。
        if ($k -eq 'audit-head-key') { continue }
        if ($Before.Registry[$k] -and -not $After.Registry[$k]) { return ('lost:registry:' + $k) }
    }

    return 'preserved'
}

# 读审计头当前状态：键在不在 + 每条链的整 40 字节 head 与 seq + 读不出来的链（Broken）。
#
# head 是单个 REG_BINARY（40 字节）：seq(int64 LE) + hash(32 字节)，见 AuditHeadBlob。
# 拆两个值读会撞上"新 seq + 旧 hash"的中间态，所以整 40 字节一起读、一起比（B6 复核二轮 MF1）。
# **只比 seq 会漏掉一整类分叉**：链被按 genesis 重写后又往前走了一条，seq 与基线相同、hash 已变；
# 370 上 guardian 的基线就是 seq=1，这条路径现实可达。
# 长度不符 / 值缺失**不能**静默丢弃：服务端的口径是判成"审计不可用"——拒绝写入、不写 genesis，
# 与"头丢了"同属必须人工处置的形态。所以这里单独记进 Broken，由调用方判 lost，而不是当它没出现过。
function Get-AOOSTARControllerAuditHeadState {
    param(
        [Parameter(Mandatory = $true)][string]$AuditHeadKey
    )

    $heads = [ordered]@{}
    $seqs = [ordered]@{}
    $broken = [ordered]@{}
    $present = Test-Path -LiteralPath $AuditHeadKey
    if ($present) {
        foreach ($child in @(Get-ChildItem -LiteralPath $AuditHeadKey -ErrorAction SilentlyContinue)) {
            $chain = Split-Path -Path $child.Name -Leaf
            $blob = $null
            try {
                $blob = (Get-ItemProperty -LiteralPath $child.PSPath -Name 'head' -ErrorAction SilentlyContinue).head
            } catch {
                # 枚举与读取之间键被删（安装器回滚/卸载并发）：按"读不出来"记，不当成 seq=0。
                $blob = $null
            }
            if ($blob -isnot [byte[]]) { $broken[$chain] = '值缺失'; continue }
            if ($blob.Length -ne 40) { $broken[$chain] = ('len=' + $blob.Length); continue }
            $heads[$chain] = [byte[]]$blob
            $seqs[$chain] = Get-AOOSTARControllerAuditHeadSeq -Blob $blob
        }
    }

    return [pscustomobject]@{ Present = $present; Heads = $heads; Seqs = $seqs; Broken = $broken }
}

# 从 40 字节 head 取 seq（前 8 字节，int64 小端）。服务端写的就是这个布局，别另解一套。
function Get-AOOSTARControllerAuditHeadSeq {
    param([Parameter(Mandatory = $true)][byte[]]$Blob)
    return [BitConverter]::ToInt64($Blob, 0)
}

# 基线归一：把"链 → 基线头"统一成 @{ Seq; Blob }（Blob = 整 40 字节，只有 seq 的旧口径为 $null）。
# 接受的取值：
#   int64           —— 只比 seq（老用例/只要"不倒退"的调用方）
#   40 字节数组     —— seq + hash 全比（快照来源）
#   base64 字符串   —— 回滚项是 [scriptblock]::Create 出来的字符串字面量，二进制只能这样带进去
function ConvertTo-AOOSTARControllerAuditHeadBaseline {
    param([Parameter(Mandatory = $true)]$Baseline)

    $result = [ordered]@{}
    foreach ($chain in @($Baseline.Keys)) {
        $value = $Baseline[$chain]
        $blob = $null
        $seq = [int64]0
        if ($value -is [byte[]]) {
            $blob = [byte[]]$value
        } elseif ($value -is [string]) {
            try { $blob = [Convert]::FromBase64String([string]$value) } catch { $blob = $null }
            # 解不出 base64 就按数字 seq 解（手工构造的基线）
            if ($null -eq $blob) { $seq = [int64]$value }
        } else {
            $seq = [int64]$value
        }
        if ($null -ne $blob) {
            if ($blob.Length -ne 40) {
                throw ('审计头基线不是 40 字节（' + $chain + '）：' + $blob.Length +
                    '。基线必须来自 Get-AOOSTARControllerAuditHeadState 的 Heads。')
            }
            $seq = Get-AOOSTARControllerAuditHeadSeq -Blob $blob
        }
        $result[[string]$chain] = [pscustomobject]@{ Seq = $seq; Blob = $blob }
    }

    return $result
}

# 单链是否被重写：true = 分叉（键/子键缺失、坏头、seq 回退、或同 seq 但 hash 变了）。
# 判定"未分叉"必须 seq 相同**且** hash 相同；seq 更大算前进；其余一律算分叉。
# 基线只带 seq 时（$Want.Blob 为 $null）退化成纯 seq 比较——那是调用方自己放弃了 hash 锚。
#
# **盲区（不要当成"完整验证"）**：seq 越过基线之后这条判据就失效了。链被按 genesis 重写、安装
# 期间又写超过基线 seq 的条数（如基线 21，重写后写到 22），这里看到的是"seq 更大 + 任意 hash"，
# 只能算前进——分叉已经发生却判不出来。要发现它必须逐条读审计日志校验 prev-hash 链，那超出安装器
# 的职责（安装器只保证"装完不比重装前更差"，不是审计完整性验证器）。所以本判据的强度是：
# **seq 持平或回退时能发现重写**，不是"全链无分叉"。
function Test-AOOSTARControllerAuditHeadForked {
    param(
        [Parameter(Mandatory = $true)][string]$Chain,
        [Parameter(Mandatory = $true)]$Want,
        [Parameter(Mandatory = $true)]$State
    )

    if (-not $State.Present) { return $true }
    if ($State.Broken.Contains($Chain)) { return $true }
    if (-not $State.Heads.Contains($Chain)) { return $true }
    $now = [byte[]]$State.Heads[$Chain]
    $nowSeq = Get-AOOSTARControllerAuditHeadSeq -Blob $now
    if ($nowSeq -lt $Want.Seq) { return $true }
    if ($nowSeq -eq $Want.Seq -and $null -ne $Want.Blob -and
        ([Convert]::ToBase64String($now) -ne [Convert]::ToBase64String([byte[]]$Want.Blob))) {
        return $true
    }

    return $false
}

# **仅供用例**：整组判"审计头在安装中是否只前进过（没分叉）"（AOOSTAR.Tools.Tests 用它把分叉判定的
# 矩阵钉住）。生产路径**不用**它：回滚必须按链判、按链写回，整组布尔会把"正常前进的链"和"被重写的
# 链"混成同一个结论（见 install_aoostar.ps1 的 Restore-AuditHead）。
# 为什么单独写一条注释：这函数以前是回滚判据，名字看起来仍像"回滚时判…"，把它接回回滚就等于
# 静默退回"整键还原/纯 seq 比较"——正是 B6 复核二轮消掉的缺陷。要新增调用方先读这段。
function Test-AOOSTARControllerAuditHeadAdvanced {
    param(
        [Parameter(Mandatory = $true)]$Baseline,
        [Parameter(Mandatory = $true)]$State
    )

    if (-not $State.Present) { return $false }
    $base = ConvertTo-AOOSTARControllerAuditHeadBaseline -Baseline $Baseline
    foreach ($chain in @($base.Keys)) {
        if (Test-AOOSTARControllerAuditHeadForked -Chain $chain -Want $base[$chain] -State $State) { return $false }
    }

    return $true
}

# 审计头"必须存在且不倒退"判据（服务启动后调用）。返回 'preserved' 或 'lost:registry:audit-head-key…'。
#
# 为什么是"不倒退"而不是"逐字节一致"：服务会正常追加审计（seq 前进），那不是丢失。
# seq 持平时还要求 hash 一致：同 seq 不同 hash 说明最后一条记录被换掉（链被重写），
# 那不是"持平"而是分叉——只比 seq 会把这类分叉读成 preserved（B6 复核二轮 MF1）。
# 为什么"缺链/长度不符"必须判丢失：头缺失时 ReadHeadLocked 返回 (false, 0, GenesisPrevHash)、
# ReconcileHeadWithTail 不从日志恢复 seq，下一条审计会写 seq=1 + genesis → 与历史重号、链永久
# 分叉、尾截断检测失效。**头不可从日志重建**（能重建就等于删头即可洗证据），所以这里没有
# "重建宽限"：只有整个键读不到时才轮询，而那只是采样撞上写入瞬间的极短竞态——服务 Running 时
# 审计一般在 StartAsync 内就写完了，正常机器第一次取样即满足。
function Wait-AOOSTARControllerAuditHeadNotRegressed {
    param(
        [Parameter(Mandatory = $true)]$Baseline,
        [Parameter(Mandatory = $true)][string]$AuditHeadKey,
        [int]$TimeoutSeconds = 30,
        [int]$PollMilliseconds = 1000,
        # 仅用例注入：模拟"极短竞态"。生产调用不传。
        [scriptblock]$PollAction
    )

    $base = ConvertTo-AOOSTARControllerAuditHeadBaseline -Baseline $Baseline
    $chains = @($base.Keys)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ($true) {
        $state = Get-AOOSTARControllerAuditHeadState -AuditHeadKey $AuditHeadKey
        if ($state.Present) {
            # 键在但一条链头都读不出：键被清空/重建成空壳，与"链头丢了"同性质。
            if ($chains.Count -gt 0 -and $state.Heads.Count -eq 0) {
                return ('lost:registry:audit-head-key（键在但读不出任何链头，baseline=' + ($chains -join ',') + '）')
            }
            foreach ($chain in $chains) {
                if ($state.Broken.Contains($chain)) {
                    return ('lost:registry:audit-head-key（' + $chain + ' head ' + [string]$state.Broken[$chain] + '）')
                }
                if (-not $state.Heads.Contains($chain)) {
                    return ('lost:registry:audit-head-key（' + $chain + ' missing）')
                }
                $want = $base[$chain]
                $now = Get-AOOSTARControllerAuditHeadSeq -Blob ([byte[]]$state.Heads[$chain])
                if ($now -lt $want.Seq) {
                    return ('lost:registry:audit-head-key（' + $chain + ' seq ' + $want.Seq + '->' + $now + '）')
                }
                # seq 持平还要求 hash 一致：同 seq 不同 hash = 最后一条记录被换掉（链被重写），
                # 那不是"持平"而是分叉。基线只带 seq 时没有 hash 锚，退化成纯 seq 比较。
                if ($now -eq $want.Seq -and $null -ne $want.Blob -and
                    ([Convert]::ToBase64String([byte[]]$state.Heads[$chain]) -ne
                        [Convert]::ToBase64String([byte[]]$want.Blob))) {
                    return ('lost:registry:audit-head-key（' + $chain + ' seq ' + $want.Seq + ' 但 head 变了）')
                }
            }

            return 'preserved'
        }

        if ((Get-Date) -ge $deadline) { return 'lost:registry:audit-head-key' }
        Start-Sleep -Milliseconds $PollMilliseconds
        if ($null -ne $PollAction) { & $PollAction }
    }
}

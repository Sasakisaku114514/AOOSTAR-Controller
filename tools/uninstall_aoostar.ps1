# AOOSTARController 卸载器（M7 交付物 5）
#
# 顺序是判据的一部分（SDS §M7 交付物 5）：**先 RestoreAllAsync（若需要），再停服务、删文件**。
# 反过来做的话，写在 SMU 里的功耗限制会留在硬件上（#90 说"崩溃/强杀后 SMU 可能保留上次写入值"），
# 而 power-write.pending 封印标记随文件一起被删掉——下一次安装再也无法识别"上次没恢复"。
#
# 恢复入口：<InstallRoot>\service\agent\AOOSTARController.PowerGate.exe restore（gate-runner 直构 PowerLimitService，
# 过三层闸）。该 exe 由 build_release.ps1 随 agent 组件一起发布（见该脚本的 $extraPublish）。
# 注意：**只有当 power-write.pending 存在时才调用**——挡位可写之后正常退出路径已经恢复过，
# 没有标记就没有"要恢复的东西"，跑一次写通路是多余的硬件操作。
# 恢复失败不阻断卸载，但必须留痕（退出码 2），不能静默带走。
#
# 本脚本同时是控制面板"卸载"的实际执行者（安装时被复制为 <InstallRoot>\uninstall.ps1），
# 因此必须能自己被 UAC 提权：控制面板以非提升身份拉起它，不自动提权就只会失败在
# "拒绝访问"上，用户看到的是"卸载按钮点了没反应"。
param(
    [string]$InstallRoot = '',
    [string]$DataRoot = "$env:ProgramData\AOOSTARController",
    [string]$PowerGatePath = '',
    [switch]$WhatIf,
    [switch]$Silent,
    # 保留用户数据目录（审计日志文件、回滚快照）。控制面板卸载界面的复选框默认不勾 = 传本开关：
    # 审计日志是排障证据，默认删掉等于把出问题后的现场也删了。与 -Silent 正交。
    [switch]$KeepData
)

$ErrorActionPreference = 'Continue'

# 卸载日志固定落 TEMP：DataRoot 本身马上要被删，日志写在那里必然自毁。
$logFile = Join-Path $env:TEMP ('AOOSTARController-uninstall-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
$useTranscript = $false
if (-not $Silent -and -not $WhatIf) {
    try { Start-Transcript -Path $logFile -Force | Out-Null; $useTranscript = $true } catch { $useTranscript = $false }
}
# 步骤序号：T 每调一次 +1。Setup 用**序号**算进度，不靠行的到达顺序
# （cmd 管道 + PowerShell 宿主会成块刷新，370 实测首尾步骤会乱序到达）。
# 与 install_aoostar.ps1 的 T 同构：卸载界面复用同一个阶段解析器（### [n] key :: detail）。
$script:stepSeq = 0

function T { param($t, $d)
    $script:stepSeq++
    $line = '### [' + $script:stepSeq + '] ' + $t + ' :: ' + $d
    if ($useTranscript -or -not $Silent) { Write-Output $line }
    else { Add-Content -LiteralPath $logFile -Value $line -Encoding utf8 }
}

# 普通结论行（非阶段打点）：与 T 同一套静默/转录规则，只是不带 ### 前缀——
# 卸载界面把它当人话展示，解析器不会误认成阶段。
function Say([string]$text) {
    if ($useTranscript -or -not $Silent) { Write-Output $text }
    else { Add-Content -LiteralPath $logFile -Value $text -Encoding utf8 }
}

# ---------- 安装根解析：参数 > 脚本所在目录 > 注册表 > 默认 ----------
# 安装时本脚本被复制成 <InstallRoot>\uninstall.ps1，所以"脚本自己所在的目录"就是最可靠的安装根；
# 用 manifest.json 作判据，避免开发时直接跑 tools\uninstall_aoostar.ps1 被误判成"装在 tools\"。
# 注册表兜底是为了旧版（UninstallString 不带 -InstallRoot）也能按真实位置卸，而不是去删默认目录。
if (-not $InstallRoot) {
    if ($PSScriptRoot -and (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'manifest.json'))) {
        $InstallRoot = $PSScriptRoot
        T 'install-root' ($InstallRoot + '（取自脚本所在目录）')
    } else {
        $ukProbe = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController'
        $regRoot = ''
        if (Test-Path $ukProbe) {
            $regRoot = [string](Get-ItemProperty $ukProbe -Name 'InstallLocation' -ErrorAction SilentlyContinue).InstallLocation
            if (-not $regRoot) {
                $probeCmd = [string](Get-ItemProperty $ukProbe -Name 'UninstallString' -ErrorAction SilentlyContinue).UninstallString
                $m = [regex]::Match($probeCmd, '-File\s+"?([^"]+\.ps1)"?')
                if ($m.Success) { $regRoot = Split-Path -Parent $m.Groups[1].Value }
            }
        }
        if ($regRoot) {
            $InstallRoot = $regRoot
            T 'install-root' ($InstallRoot + '（取自注册表）')
        } else {
            $InstallRoot = "$env:ProgramFiles\AOOSTARController"
            T 'install-root' ($InstallRoot + '（默认）')
        }
    }
}
# 与安装器同一条规范化：尾反斜杠会让后面的 Join-Path / 残留比对出现"看起来相同却不相等"
while ($InstallRoot.Length -gt 3 -and ($InstallRoot.EndsWith('\') -or $InstallRoot.EndsWith('/'))) {
    $InstallRoot = $InstallRoot.Substring(0, $InstallRoot.Length - 1)
}

# ---------- 删除守卫（安全 P0，M9.1） ----------
# An explicit client junction must resolve to its recorded service location before
# either the manifest guard or the uninstall/cleanup sequence runs.
$locationKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController'
if (Test-Path -LiteralPath $locationKey) {
    $location = Get-ItemProperty -LiteralPath $locationKey -ErrorAction Stop
    if ($location.PSObject.Properties['ClientLocation'] -and $location.ClientLocation -eq $InstallRoot -and
        $location.InstallLocation -and $location.InstallLocation -ne $InstallRoot) {
        $InstallRoot = [string]$location.InstallLocation
    }
}
# 卸载的收尾是「递归删目录」，而 $InstallRoot 走到这里之前可能是任意字符串
# （-InstallRoot 参数 / 注册表旧值 / 默认值）。`-InstallRoot <盘符根>` 会让
# Remove-Item -Recurse 把整块盘删掉。因此删除前必须同时满足三条：
#   ① 不是盘符根；② 不在系统目录里（Windows 整棵、Program Files 根、用户目录根、ProgramData 根）；
#   ③ 目录里确实有 manifest.json —— 那是「这里确实是我们装的 AOOSTARController」的唯一凭据。
# 与 Setup 的 ValidateInstallRoot 同款口径：先便宜的格式判断，再比系统目录，最后落到事实凭据。

# PS 5.1（.NET Framework 4.x）没有 [IO.Path]::IsPathFullyQualified / TrimEndingDirectorySeparator——
# 它们是 .NET Core 2.1+ 的 API。只有系统自带 PowerShell 的机器（如 370 测试机）上，
# 卸载守卫在第一行就抛"方法不存在"，换目录安装的"先卸载旧目录"永远失败
# （2026-11-04 V0.02 部署实测：install.ps1:248 以 powershell.exe 调本脚本，5.1 必崩）。
# 用等价的 5.1 兼容实现：rooted 且不含相对段（\. 或 \..）= 完整路径；尾分隔符手工去。
function Test-PathFullyQualifiedCompat {
    param([string]$Path)
    if ([string]::IsNullOrEmpty($Path)) { return $false }
    if (-not [System.IO.Path]::IsPathRooted($Path)) { return $false }
    # "C:" 这种裸盘符相对当前目录，不是完整路径；"C:\" 与 UNC 是。
    if ($Path -match '^[A-Za-z]:$') { return $false }
    # 2026-12-04（M3）：只把「整段等于 . 或 ..」判为相对段。
    # 旧实现用 Contains("\.")，把合法路径里的点开头目录（如 D:\Apps\.aoostar）也判成
    # "不是完整路径"→ 该安装形态永远无法卸载（守卫 exit 1）。同时兼容正斜杠写法。
    $normalized = $Path.Replace('/', '\')
    foreach ($segment in $normalized.Split('\')) {
        if ($segment -eq '.' -or $segment -eq '..') { return $false }
    }
    return $true
}
function Trim-DirectorySeparatorCompat {
    param([string]$Path)
    if ([string]::IsNullOrEmpty($Path)) { return $Path }
    $t = [System.IO.Path]::DirectorySeparatorChar
    $a = [System.IO.Path]::AltDirectorySeparatorChar
    while ($Path.Length -gt 0 -and ($Path[$Path.Length - 1] -eq $t -or $Path[$Path.Length - 1] -eq $a)) {
        $Path = $Path.Substring(0, $Path.Length - 1)
    }
    return $Path
}

function Get-UnsafeDeleteReason {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) { return '路径为空' }
    if (-not (Test-PathFullyQualifiedCompat $Path)) { return ('不是完整路径：' + $Path) }

    $full = Trim-DirectorySeparatorCompat ([System.IO.Path]::GetFullPath($Path))
    $volumeRoot = [System.IO.Path]::GetPathRoot($full)
    if ($volumeRoot -and ($full -eq (Trim-DirectorySeparatorCompat $volumeRoot))) {
        return ('拒绝删除盘符根目录：' + $full)
    }

    # Windows 整棵都拒绝（系统文件 / 受保护目录）；其余系统目录只拒绝根——
    # 它们的子目录是正常安装位置（默认就是 Program Files 下的 AOOSTARController）。
    $windowsDir = [Environment]::GetFolderPath('Windows')
    if ($windowsDir) {
        $windowsDir = Trim-DirectorySeparatorCompat ([System.IO.Path]::GetFullPath($windowsDir))
        if ($full -eq $windowsDir -or $full.StartsWith($windowsDir + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            return ('拒绝删除 Windows 目录内的路径：' + $full)
        }
    }

    $systemRoots = New-Object System.Collections.Generic.List[string]
    foreach ($name in @('ProgramFiles', 'ProgramFilesX86', 'UserProfile', 'CommonProgramFiles', 'CommonProgramFilesX86')) {
        $p = [Environment]::GetFolderPath($name)
        if ($p) { $systemRoots.Add((Trim-DirectorySeparatorCompat ([System.IO.Path]::GetFullPath($p)))) }
    }
    # 用户目录集合的根（Users）与 ProgramData 根同样拒绝：它们下面装的是别人的东西。
    foreach ($extra in @($env:ProgramData, (Join-Path $env:SystemDrive 'Users'))) {
        if ($extra) { $systemRoots.Add((Trim-DirectorySeparatorCompat ([System.IO.Path]::GetFullPath($extra)))) }
    }
    foreach ($p in $systemRoots) {
        if ($full -eq $p) { return ('拒绝删除系统目录：' + $full + '（AOOSTARController 只可能装在其下的子目录）') }
    }

    return $null
}

$guardReason = Get-UnsafeDeleteReason -Path $InstallRoot
if (-not $guardReason -and (Test-Path -LiteralPath $InstallRoot)) {
    # 目录存在却没有 manifest.json：不是我们的目录（或旧包缺文件），删它没有任何依据。
    # 2026-12-03：新布局 config\manifest.json 优先，旧根 manifest 回退；两条路径都不存在才拒删。
    $newManifest = Join-Path $InstallRoot 'config\manifest.json'
    $oldManifest = Join-Path $InstallRoot 'manifest.json'
    if (-not (Test-Path -LiteralPath $newManifest) -and -not (Test-Path -LiteralPath $oldManifest)) {
        $guardReason = ('目标目录缺少 manifest.json，无法确认是 AOOSTARController 安装目录：' + $InstallRoot)
    }
}
if (-not $guardReason) {
    $dataGuard = Get-UnsafeDeleteReason -Path $DataRoot
    if ($dataGuard) { $guardReason = ('数据目录不安全：' + $dataGuard) }
}
if (-not $guardReason -and (Test-Path -LiteralPath $DataRoot)) {
    # 2026-12-04（S3）：DataRoot 也要"这是我们的目录"的凭据。
    # 旧实现只排除盘符根/系统根，随后递归删除——`-DataRoot` 是外部参数，
    # 等于把"任意非系统目录递归删除"暴露给提权后的脚本。
    # 凭据：目录名必须是 AOOSTARController，或里面有我们的特征文件
    # （settings.json / 审计目录 / 心跳文件 / 能力清单 任一）。
    $leaf = Split-Path -Leaf $DataRoot
    $hasMarker = $false
    foreach ($probe in @('settings.json', 'capability.json', 'heartbeat.bin')) {
        if (Test-Path -LiteralPath (Join-Path $DataRoot $probe)) { $hasMarker = $true; break }
    }
    if (-not $hasMarker -and (Test-Path -LiteralPath (Join-Path $DataRoot 'audit'))) { $hasMarker = $true }
    if (-not $hasMarker -and (Test-Path -LiteralPath (Join-Path $DataRoot 'logs'))) { $hasMarker = $true }
    if (-not $hasMarker -and $leaf -ne 'AOOSTARController') {
        $guardReason = ('数据目录缺少 AOOSTARController 特征（目录名/设置/审计/日志均不符），拒绝递归删除：' + $DataRoot)
    }
}
if ($guardReason) {
    $line = '### 卸载中止（安全守卫）：' + $guardReason
    Write-Output $line
    # G2d：结论行（界面取词用）。原文行保留给日志与失败页原文区。
    Write-Output '### FAILKEY uninstall-guard {}'
    try { Add-Content -LiteralPath $logFile -Value $line -Encoding utf8 } catch { }
    if ($useTranscript) { try { Stop-Transcript | Out-Null } catch { } }
    # 退出码 1 = 根本没开始卸（与 2 = 卸了但有残留区分开）：调用方不该把它当成"已完成"。
    exit 1
}

# ---------- 安装/卸载互斥（M4，2026-12-04）----------
# 安装脚本用 Global\AOOSTARController-Install 串行化自己；卸载旧版全程无锁，
# 与并发安装互相删建同一组服务/文件（脚本自己在 2026-11-20 记录过这个故障）。
# 这里取同一把锁：拿不到就明确拒绝，而不是带着竞态继续删。
$script:uninstallMutex = $null
try {
    $script:uninstallMutex = [System.Threading.Mutex]::new($false, 'Global\AOOSTARController-Install')
} catch {
    $ex = if ($_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
    if ($ex -is [System.UnauthorizedAccessException]) {
        T 'uninstall-lock' 'global-denied -> Local fallback'
        $script:uninstallMutex = [System.Threading.Mutex]::new($false, 'Local\AOOSTARController-Install')
    } else { throw }
}
$gotUninstallLock = $false
try { $gotUninstallLock = $script:uninstallMutex.WaitOne(0) }
catch [System.Threading.AbandonedMutexException] { $gotUninstallLock = $true }
if ($gotUninstallLock) {
    T 'uninstall-lock' 'acquired'
} elseif ($WhatIf) {
    T 'uninstall-lock' 'busy（WhatIf 继续演练）'
} else {
    Write-Output '### 卸载中止：另一个 AOOSTARController 安装/卸载程序正在运行，请稍后重试'
    # 复用既有的 uninstall-guard 码：语义同为"卸载被安全机制中止"，
    # 不新增失败码（冻结码表只覆盖安装脚本，新增会破坏其双侧对齐）。
    Write-Output '### FAILKEY uninstall-guard {}'
    exit 1
}

# ---------- 提权 ----------
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
T 'admin' $isAdmin
if (-not $isAdmin -and -not $WhatIf) {
    if ($Silent -and -not [Environment]::UserInteractive) {
        # 无人值守会话里弹不出 UAC：RunAs 会失败或永久等待。返回专用码 1223（ERROR_CANCELLED），
        # 让部署工具能区分"没权限"与"卸了但有残留"。
        Add-Content -LiteralPath $logFile -Value '### 需要管理员权限，且当前会话不可交互（退出码 1223）' -Encoding utf8
        Write-Output '### FAILKEY uninstall-no-admin {}'
        exit 1223
    }
    T 'elevate' ('relaunch as administrator' + $(if ($Silent) { '（silent）' } else { '' }))
    # 提权必须把 -InstallRoot 一起带过去：UAC 后的新进程拿不到父进程变量，
    # 不带的话它会按默认目录重新解析，把自定义安装卸成默认目录（或反过来）。
    $argLine = @('-NoProfile', '-ExecutionPolicy', 'RemoteSigned', '-File', ('"' + $PSCommandPath + '"'),
        '-InstallRoot', ('"' + $InstallRoot + '"'), '-DataRoot', ('"' + $DataRoot + '"'))
    if ($Silent) { $argLine += '-Silent' }
    # -KeepData 必须一起带过去：UAC 后的新进程拿不到父进程变量，丢掉它就会把"保留数据"
    # 静默改写成"删除数据"——用户勾了保留，装完发现审计日志没了。
    if ($KeepData) { $argLine += '-KeepData' }
    try {
        $proc = Start-Process -FilePath 'powershell.exe' -Verb RunAs -WindowStyle Hidden -ArgumentList $argLine -Wait -PassThru
        exit $proc.ExitCode
    } catch {
        Write-Output ('### 提权失败（用户拒绝 UAC？）: ' + $_.Exception.Message)
        Write-Output '### FAILKEY uninstall-elevate-failed {}'
        exit 1
    }
}

# 先检查能否管理仍在安装的服务。若策略拒绝启动 sc.exe，不能先做功耗恢复或部分卸载。
# BEGIN UNINSTALL TOOL PREFLIGHT
if (-not $WhatIf -and (Get-Service AOOSTARControllerGuardian, AOOSTARControllerAgentService -ErrorAction SilentlyContinue)) {
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Stop'
        $tool = Get-Command -Name 'sc.exe' -ErrorAction Stop
        if ($tool.CommandType -ne 'Application' -or $tool.Path -ne (Join-Path ([Environment]::SystemDirectory) 'sc.exe')) {
            throw 'Unexpected system tool path'
        }
        & $tool.Path query EventLog 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ('exit=' + $LASTEXITCODE) }
    } catch {
        Write-Output ('### 卸载中止：sc.exe 只读检查失败，' + $_.Exception.Message)
        Write-Output '### FAILKEY system-tool-unavailable {"tool":"sc.exe"}'
        exit 1
    } finally {
        $ErrorActionPreference = $previousPreference
    }
}
# END UNINSTALL TOOL PREFLIGHT

$problems = New-Object System.Collections.Generic.List[string]

# ---------- ① 卸载前恢复（RestoreAllAsync） ----------
# **只在确实写过功耗时才做**：power-write.pending 是唯一的判据。
# 本版本产品是只读呈现（三档只在 BIOS 改），正常运行不会产生该标记；对一台从没写过的机器
# 跑一遍写通路既没有意义，又把"卸载"变成了一次硬件写操作。
# 判据缺失时的两条跳过路径都写审计串（power-restore:skipped:*），便于事后解释"为什么没恢复"。
$gate = $PowerGatePath
if (-not $gate) { $gate = Join-Path $InstallRoot 'service\agent\AOOSTARController.PowerGate.exe' }
$pending = Join-Path $DataRoot 'power-write.pending'
$hasPending = Test-Path -LiteralPath $pending
# $keepPending：pending 没能被撤回时，这个标记必须活过本次卸载（它是"硬件上可能还留着限制"
# 的唯一记录）。否则下面"删 DataRoot"会把证据一起删掉，日志里那句"标记保留"就是假话。
$keepPending = $false
T 'pending-marker' $hasPending
if (-not $hasPending) {
    T 'power-restore' 'power-restore:skipped:no-pending（本机没有未恢复的功耗写入）'
} elseif (-not (Test-Path -LiteralPath $gate)) {
    # 包内缺这个工具时不能假装恢复过（旧版就栽在这里：查 <InstallRoot>\service\agent\AOOSTARController.PowerGate.exe
    # 永远不存在，恢复分支从不执行）。现在把它变成一条显式的跳过审计串 + 残留项。
    T 'power-restore' ('power-restore:skipped:tool-absent（找不到 ' + $gate + '）')
    $problems.Add('power-restore:skipped:tool-absent —— pending 标记存在但恢复工具缺失，无法恢复，标记保留')
    $keepPending = $true
} else {
    T 'powergate' $gate
    if (-not $WhatIf) {
        # 写门第二层（AOOSTAR_ALLOW_SMU_WRITE=1）必须显式解锁：restore 是功耗写的生产路径
        # （2026-11-04 M10-3 起服务进程内由服务身份解锁，PowerGate 等外部进程仍需环境变量）。
        # 卸载脚本从控制面板/SSH 拉起，环境里没有这个变量——不设的话 restore 永远
        # power-restore-denied:env-gate（2026-11-05 卸载自测实测 exit=1 WITH ISSUES）。
        # 型号闸仍在 provider 内生效（非白名单机型照样拒绝），防线不受损。
        $env:AOOSTAR_ALLOW_SMU_WRITE = '1'
        $out = & $gate restore 2>&1
        $code = $LASTEXITCODE
        Remove-Item Env:\AOOSTAR_ALLOW_SMU_WRITE -ErrorAction SilentlyContinue
        T 'power-restore' ('exit=' + $code + ' ' + ($out -join ' '))
        if ($code -ne 0) {
            $problems.Add('功耗恢复未成功 exit=' + $code + '（pending 标记保留，供下次安装识别）')
            $keepPending = $true
        }
    } else { T 'power-restore' 'whatif（pending 存在，会调用 restore）' }
}

# ---------- ② 停服务 / 删服务 ----------
# Guardian 必须先停：它负责拉起服务，先停服务会被立刻复活
foreach ($n in @('AOOSTARControllerGuardian', 'AOOSTARControllerAgentService')) {
    $svc = Get-Service $n -ErrorAction SilentlyContinue
    if (-not $svc) { T ($n + '-absent') 'ok'; continue }
    if (-not $WhatIf) {
        sc.exe stop $n | Out-Null
        # 停机是异步的：StartPending/StopPending 期间 delete 会失败
        $stopDeadline = (Get-Date).AddSeconds(15)
        while ((Get-Service $n -ErrorAction SilentlyContinue) -and (Get-Service $n -ErrorAction SilentlyContinue).Status -ne 'Stopped' -and (Get-Date) -lt $stopDeadline) { Start-Sleep -Milliseconds 500 }
        $r = sc.exe delete $n 2>&1
        T ($n + '-delete') ($r -join ' ')
    } else { T ($n + '-delete') 'whatif' }
}

# 服务删除是异步的（DeleteService 只做标记）：必须等 SCM 真正移除记录，
# 否则后面的残留校验会假阳性（2026-11-02 实测：delete 返回成功但服务仍在 StartPending）。
if (-not $WhatIf) {
    $delDeadline = (Get-Date).AddSeconds(25)
    while ((@(Get-Service AOOSTARControllerAgentService, AOOSTARControllerGuardian -ErrorAction SilentlyContinue).Count -gt 0) -and (Get-Date) -lt $delDeadline) { Start-Sleep -Milliseconds 500 }
}

# ---------- ③ 停同会话进程（UI 与看门狗都不是服务，不删进程就删不掉文件） ----------
foreach ($pn in @('AOOSTARController.UI', 'AOOSTAR.UI', 'AOOSTARController.DisplayWatchdog', 'AOOSTAR.DisplayWatchdog')) {
    $procs = @(Get-Process $pn -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { T ('proc-' + $pn) 'absent'; continue }
    T ('proc-' + $pn) ('stop ' + $procs.Count)
    if (-not $WhatIf) { $procs | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 500 }
}

# ---------- ④ 快捷方式（开始菜单 / 自启 / 桌面） ----------
$menuDir = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\AOOSTARController'
if (Test-Path $menuDir) {
    T 'remove-shortcuts' $menuDir
    if (-not $WhatIf) { Remove-Item -LiteralPath $menuDir -Recurse -Force -ErrorAction SilentlyContinue }
} else { T 'remove-shortcuts' 'absent' }
# Current and historic names overlap with other applications. Only remove links
# to this exact installation, without arguments, and never follow reparse points.
function Remove-AOOSTARClientLinks {
    param([string]$Folder, [string[]]$Names, [string]$Stage, [string]$Target)
    if (-not $Folder -or -not (Test-Path -LiteralPath $Folder -PathType Container)) { return }
    foreach ($name in $Names) {
        $path = Join-Path $Folder $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        $shell = $null
        $link = $null
        try {
            $file = Get-Item -LiteralPath $path -Force -ErrorAction Stop
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            $shell = New-Object -ComObject WScript.Shell -ErrorAction Stop
            $link = $shell.CreateShortcut($path)
            if ($link.Arguments -or -not [string]::Equals($link.TargetPath, $Target, [StringComparison]::OrdinalIgnoreCase)) { continue }
            $ownedLinks.Add($path)
            T $Stage $path
            if (-not $WhatIf) { Remove-Item -LiteralPath $path -Force -ErrorAction Stop }
        } catch {
            $problems.Add('shortcut: ' + $path + ' ' + $_.Exception.Message)
        } finally {
            if ($link) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($link) }
            if ($shell) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }
        }
    }
}
$ownedLinks = New-Object System.Collections.Generic.List[string]
$linkTarget = Join-Path $InstallRoot 'ui\AOOSTARController.UI.exe'
$startupPath = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup'
Remove-AOOSTARClientLinks $startupPath @('AOOSTAR Controller.lnk','AOOSTARController.lnk') 'remove-autostart' $linkTarget
foreach ($desktop in @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('CommonDesktopDirectory'))) {
    Remove-AOOSTARClientLinks $desktop @('AOOSTAR.lnk','AOOSTAR Controller.lnk') 'remove-desktop-shortcut' $linkTarget
}

# ---------- ⑤ 卸载注册表项（控制面板残留 + 信任锚） ----------
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController'
# Remove only our exact directory junction. Never recurse into the selected location.
if (Test-Path -LiteralPath $uninstallKey) {
    $registration = Get-ItemProperty -LiteralPath $uninstallKey
    if ($registration.PSObject.Properties['ClientLocation'] -and $registration.ClientLocation -and
        $registration.InstallLocation -eq $InstallRoot -and $registration.ClientLocation -ne $InstallRoot -and
        (Test-Path -LiteralPath $registration.ClientLocation)) {
        $link = Get-Item -LiteralPath $registration.ClientLocation -Force
        if ($link.LinkType -eq 'Junction' -and @($link.Target).Count -eq 1 -and
            [string]::Equals([string]@($link.Target)[0], $InstallRoot, [StringComparison]::OrdinalIgnoreCase)) {
            Write-Output ('Removed client junction ' + $link.FullName)
            if (-not $WhatIf) { [IO.Directory]::Delete($link.FullName, $false) }
        }
    }
}
# 键的删除挪到文件删完之后（2026-11-13 审核 P1-7）：键是"应用和功能"里的重试入口，
# 先删键再删文件，一旦文件被占用，用户既没有入口重试、也不知道发生了什么。

# 信任锚必须一起删：它是安装器写入的（capability.json 的交叉校验基准），
# 留着会让"零残留"不成立，也会让下次装**不同证书**的包时出现"旧锚 + 新配置"的错配窗口。
$trustKey = 'HKLM:\SOFTWARE\AOOSTARController\Trust'
if (Test-Path $trustKey) {
    T 'remove-trust-anchor' $trustKey
    if (-not $WhatIf) { Remove-Item -LiteralPath $trustKey -Recurse -Force -ErrorAction SilentlyContinue }
} else { T 'remove-trust-anchor' 'absent' }
# 机型（预留接口）：安装器写在 SOFTWARE\AOOSTARController 下的一个值。父键整键删除本来也会带走它，
# 但显式删一次能让审计日志里出现这一步——"靠父键没了而隐式成立"的事实在排障时看不见。
$machineKey = 'HKLM:\SOFTWARE\AOOSTARController'
if (Test-Path -LiteralPath $machineKey) {
    $machineValue = (Get-ItemProperty -LiteralPath $machineKey -Name 'MachineModel' -ErrorAction SilentlyContinue).MachineModel
    # CPU 型号（M14）顺带读出记进审计：父键整删本来也会带走它，但"删了什么"必须
    # 在审计日志里可见（与上面"显式删一次让事实可见"同一纪律）。
    # 日志口径 <model|->/<cpu|->，与安装侧 machine-model=<model>/<cpu> 对称；两个值都缺记 'absent'。
    $cpuValue = (Get-ItemProperty -LiteralPath $machineKey -Name 'CpuModel' -ErrorAction SilentlyContinue).CpuModel
    $machinePart = if ($null -ne $machineValue) { [string]$machineValue } else { '-' }
    $cpuPart = if ($null -ne $cpuValue) { [string]$cpuValue } else { '-' }
    if ($null -eq $machineValue -and $null -eq $cpuValue) {
        T 'remove-machine-model' 'absent'
    } else {
        T 'remove-machine-model' ($machinePart + '/' + $cpuPart)
    }
    if (-not $WhatIf) { Remove-ItemProperty -LiteralPath $machineKey -Name 'MachineModel' -Force -ErrorAction SilentlyContinue }
} else { T 'remove-machine-model' 'absent' }
# 父键 SOFTWARE\AOOSTARController 整键删除（连 AuditHead 子键与 InstallLanguage 值）。
# 为什么不能"有子键就保留"：AuditHead\{svc,guardian} 是产品自己的审计链头，
# 留着会让重装后审计自检从 seq=1 之外开始，永久报 TamperedMiddle；InstallLanguage 同理属于本产品。
# SOFTWARE\AOOSTARController 是本产品专属键，不存在"别人的子键"。
$parentKey = 'HKLM:\SOFTWARE\AOOSTARController'
if (Test-Path $parentKey) {
    $kidCount = @(Get-ChildItem $parentKey -ErrorAction SilentlyContinue).Count
    T 'remove-parent-key' ($parentKey + '（含 ' + $kidCount + ' 个子键）')
    if (-not $WhatIf) { Remove-Item -LiteralPath $parentKey -Recurse -Force -ErrorAction SilentlyContinue }
} else { T 'remove-parent-key' 'absent' }

# ---------- ⑥ 删文件 ----------
# $keepPending 为真时，DataRoot 只清掉其余内容、留下 power-write.pending：
# 标记是"硬件上可能还留着限制"的唯一记录，删了它下一次安装就没法识别"上次没恢复"。
#
# DataRoot 用 Remove-TreeSafe 而不是 Remove-Item -Recurse：DataRoot 被授予了 Users:Modify，
# 非特权用户可以在这里放 junction；PS 5.1 的递归删除会穿过重解析点删到链接目标，
# 于是"管理员卸载"变成"以管理员身份删任意目录"。safe 版本遇到重解析点只删链接本身。
function Remove-TreeSafe([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return }

    # 每个删除点单独收敛（2026-11-13 审核 P1-7）：被占用的日志/杀软扫描会让
    # Directory.Delete 抛 UnauthorizedAccessException，而 EAP=Continue 对 .NET 方法异常无效——
    # 旧实现在这里直接终止脚本，"删一半"且连结论都不打印。失败计入 $problems，
    # 末尾统一输出 UNINSTALL WITH ISSUES，调用方还能从"应用和功能"重试。
    try {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            if ($item.PSIsContainer) { [System.IO.Directory]::Delete($path, $false) }
            else { [System.IO.File]::Delete($path) }
            return
        }
        if ($item.PSIsContainer) {
            Get-ChildItem -LiteralPath $path -Force -ErrorAction SilentlyContinue |
                ForEach-Object { Remove-TreeSafe $_.FullName }
            [System.IO.Directory]::Delete($path, $false)
        } else {
            try { [System.IO.File]::SetAttributes($path, [IO.FileAttributes]::Normal) } catch { }
            [System.IO.File]::Delete($path)
        }
    }
    catch {
        $problems.Add('remove-failed:' + $path + ' -> ' + $_.Exception.GetType().Name)
    }
}

foreach ($p in @($InstallRoot, $DataRoot)) {
    if (-not (Test-Path $p)) { T ('remove-' + $p) 'absent'; continue }
    # -KeepData：整个数据目录原样留下（连 power-write.pending 的清理也不做——保留就是保留）。
    # 放在 $keepPending 分支之前：两个开关同时成立时，"不删"的语义更强。
    if ($KeepData -and $p -eq $DataRoot) {
        Say ('保留用户数据目录：' + $DataRoot)
        continue
    }
    if ($keepPending -and $p -eq $DataRoot) {
        T ('remove-' + $p) 'keep power-write.pending'
        if (-not $WhatIf) {
            Get-ChildItem -LiteralPath $DataRoot -Force -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -ne 'power-write.pending' } |
                ForEach-Object { Remove-TreeSafe $_.FullName }
        }
        continue
    }
    T ('remove-' + $p) 'yes'
    if (-not $WhatIf) {
        if ($p -eq $DataRoot) {
            # DataRoot 删除重试一次（2026-11-20 卸载取证）：install-*.log 被并发安装的
            # 写句柄占用时首次删除抛 MethodInvocationException（count=6 全是它）——
            # 500ms 后锁多半已释放；重试仍失败才进 problems 记账。
            Remove-TreeSafe $DataRoot
            if (Test-Path $DataRoot) {
                Start-Sleep -Milliseconds 500
                Remove-TreeSafe $DataRoot
            }
        }
        else {
            # 2026-12-04（S2）：InstallRoot 也走 Remove-TreeSafe。旧版用裸 Remove-Item -Recurse，
            # 会穿过安装根里的 junction 删到链接目标——与 DataRoot 同一个风险，之前只保护了 DataRoot。
            Remove-TreeSafe $p
            if (Test-Path $p) {
                Start-Sleep -Milliseconds 500
                Remove-TreeSafe $p
            }
        }
    }
}

# ---------- ⑤a 用户级数据（%LocalAppData%\AOOSTARController） ----------
# 为什么单独一段：DataRoot 是机器级的（审计/日志/能力清单），而界面偏好与界面日志落在
# 每个用户的 %LocalAppData%\AOOSTARController。此前卸载脚本完全不碰它，于是
# "AOOSTARController.Uninstall.exe -Silent --delete-data" 跑完这个目录还在（2026-11-25 真机实测）。
# -KeepData 语义是"保留用户数据"，含用户偏好——那种情况下不删。
if (-not $KeepData) {
    $userDataRoots = @()
    $usersDir = Join-Path $env:SystemDrive 'Users'
    if (Test-Path -LiteralPath $usersDir) {
        $userDataRoots += @(Get-ChildItem -LiteralPath $usersDir -Directory -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName 'AppData\Local\AOOSTARController' })
    }
    if ($env:LOCALAPPDATA) { $userDataRoots += (Join-Path $env:LOCALAPPDATA 'AOOSTARController') }

    foreach ($u in ($userDataRoots | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $u)) { continue }
        T 'remove-user-data' $u
        if (-not $WhatIf) {
            try {
                Remove-Item -LiteralPath $u -Recurse -Force -ErrorAction Stop
            }
            catch {
                # 该用户的 UI 还开着时文件被占用：记账但不算致命——机器级数据已清，下次卸载会再试。
                $problems.Add('remove-failed:' + $u + ' -> ' + $_.Exception.GetType().Name)
            }
        }
    }
}

# ---------- ⑤b 删卸载键（必须在文件删完之后） ----------
# 只要还有文件删不掉，就保留键与 UninstallString：用户还能从"应用和功能"再点一次，
# 而不是面对一个删了一半的目录和消失的条目。
$fileProblems = @($problems | Where-Object { $_ -like 'remove-failed:*' })
if (-not $WhatIf -and $fileProblems.Count -gt 0) {
    T 'remove-uninstall-key' ('keep（有 ' + $fileProblems.Count + ' 个文件删不掉，保留重试入口）')
} elseif (Test-Path $uninstallKey) {
    T 'remove-uninstall-key' $uninstallKey
    if (-not $WhatIf) {
        try { Remove-Item -LiteralPath $uninstallKey -Recurse -Force -ErrorAction Stop }
        catch { $problems.Add('remove-key-failed:' + $_.Exception.GetType().Name) }
    }
} else { T 'remove-uninstall-key' 'absent' }

# ---------- ⑦ 零残留校验（WhatIf 下跳过：dry-run 不删任何东西，判残留必然假阳性） ----------
if ($WhatIf) {
    T 'whatif' 'dry-run：未做任何修改'
    if ($useTranscript) { try { Stop-Transcript | Out-Null } catch { } }
    Write-Output '== UNINSTALL WHATIF (skip residue check)'
    exit 0
}
$leftSvc = @(Get-Service AOOSTARControllerAgentService, AOOSTARControllerGuardian -ErrorAction SilentlyContinue)
T 'residual-services' $(if ($leftSvc.Count -eq 0) { 'none' } else { ($leftSvc | ForEach-Object { $_.Name }) -join ',' })
if ($leftSvc.Count -gt 0) { $problems.Add('服务未删净') }

if (Test-Path 'HKLM:\SOFTWARE\AOOSTARController') { $problems.Add('注册表键仍存在: HKLM\SOFTWARE\AOOSTARController') }
foreach ($p in @($InstallRoot, $DataRoot)) {
    if (-not (Test-Path $p)) { continue }
    # 刻意留下的 pending 标记已在 ① 里作为问题记账，这里不再重复报"目录仍存在"
    if ($keepPending -and $p -eq $DataRoot) { continue }
    # -KeepData 是用户的显式选择，"目录还在"是预期事实而不是残留：不豁免的话
    # 每次"保留数据"的卸载都会判出问题 → exit 2 → 界面报"卸载有问题"。
    if ($KeepData -and $p -eq $DataRoot) { continue }
    $problems.Add('目录仍存在: ' + $p)
}
# -KeepData 下 pending 标记不是"刻意保留的孤证"，而是整个数据目录的一部分：
# 把它记成问题会让"保留数据"的卸载在新装过一次的机器上必然 exit 2。
if (-not $KeepData -and $keepPending -and (Test-Path $pending)) {
    $problems.Add('power-write.pending 已保留: ' + $pending + '（硬件上的功耗限制可能尚未恢复）')
}
$startup = @(Get-ChildItem "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Startup" -ErrorAction SilentlyContinue | Where-Object { $_.Name -like '*AOOSTARController*' })
T 'residual-startup' $(if ($startup.Count -eq 0) { 'none' } else { ($startup | ForEach-Object { $_.Name }) -join ',' })
if ($startup.Count -gt 0) { $problems.Add('自启项未删净') }
if (Test-Path $menuDir) { $problems.Add('开始菜单目录仍存在: ' + $menuDir) }
# 两种快捷方式都要进残留判据：只查开始菜单时，桌面那份会一直留在用户桌面上，
# 点开才发现目标已删——"零残留"就成了只对本机管理员成立的说法。
$residualLnk = @($ownedLinks | Where-Object { $_ -and (Test-Path -LiteralPath $_) })
T 'residual-shortcuts' $(if ($residualLnk.Count -eq 0) { 'none' } else { $residualLnk -join ',' })
foreach ($lnk in $residualLnk) { $problems.Add('快捷方式仍存在: ' + $lnk) }
if (Test-Path $uninstallKey) { $problems.Add('卸载注册表项仍存在: ' + $uninstallKey) }
$leftProc = @(Get-Process AOOSTARController.UI, AOOSTAR.UI, AOOSTARController.DisplayWatchdog, AOOSTAR.DisplayWatchdog -ErrorAction SilentlyContinue)
T 'residual-processes' $(if ($leftProc.Count -eq 0) { 'none' } else { ($leftProc | ForEach-Object { $_.ProcessName }) -join ',' })

if ($useTranscript) { try { Stop-Transcript | Out-Null } catch { } }

if ($problems.Count -gt 0) {
    $msg = '== UNINSTALL WITH ISSUES (' + $problems.Count + ')'
    if ($useTranscript -or -not $Silent) { Write-Output $msg } else { Add-Content -LiteralPath $logFile -Value $msg -Encoding utf8 }
    Write-Output ('### FAILKEY uninstall-residual ' + ('{"count":' + $problems.Count + '}'))
    foreach ($p in $problems) {
        $line = '   - ' + $p
        if ($useTranscript -or -not $Silent) { Write-Output $line } else { Add-Content -LiteralPath $logFile -Value $line -Encoding utf8 }
    }
    if ($useTranscript -or -not $Silent) { Write-Output ('   log=' + $logFile) }
    exit 2
}
# 结论文案要区分两种"干净"：保留数据是用户的显式选择，仍报 zero residue 就是假话
# （界面据此说"已卸载"，用户却还能看到 %ProgramData%\AOOSTARController）；验收脚本也靠它判"数据到底删没删"。
$okText = '== UNINSTALL OK (' + $(if ($KeepData) { 'data kept' } else { 'zero residue' }) + ')'
Say $okText
Say ('   log=' + $logFile)
exit 0

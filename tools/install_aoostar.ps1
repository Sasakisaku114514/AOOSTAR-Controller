# AOOSTARController 安装器（M7 交付物 5）
#
# 设计约束（每条都对应一次真实事故）：
#  1) 复制必须用 [System.IO.File]::Copy —— Program Files 下 Copy-Item/robocopy 会**静默跳过**
#     部分文件（SDS #104），装完看似成功、跑起来缺 DLL。
#  2) 逐文件校验哈希（与 dist manifest 比对），任何一个不符即回滚。
#  3) 仅在用户确认后，按需调用已验证签名和哈希的官方 PawnIO 安装程序。
#  4) 失败回滚必须回到"安装前状态"：删新服务、恢复旧服务（若有）、恢复旧安装目录、
#     删本次写入的卸载项与快捷方式。
#     注意：**不能**无条件删除 $InstallRoot。本脚本对既有安装是"覆盖同名文件"的升级语义，
#     装到一半失败时旧文件已被覆盖，直接删目录 = 旧安装也一起没了（与 INSTALL.md §3.1
#     "失败可回到安装前状态"相反）。因此复制前先把既有 $InstallRoot 快照到
#     $DataRoot\rollback\<ts>\，回滚时先删当前目录再从快照按相对路径还原；成功后保留最近 1 份
#     （= 上一版完整副本，供手工回退），更早的历史快照由 rollback-sweep 清理。
#  5) 卸载前恢复由 uninstall_aoostar.ps1 负责（**存在 power-write.pending 时**才先调用
#     service\agent\AOOSTARController.PowerGate.exe restore，再删文件；无标记则跳过并在审计里留痕）。
#  6) 服务启动类型：Guardian=Automatic（常驻看门狗）、Agent=Manual（由 Guardian 拉起）。
#     两个都是 Manual 时重启后无人启动它们，"Guardian 在需要时拉起服务"就是空话。
#
# 两种发布形态的差异（2026-11-02 定案）：
#  framework     —— 目标机自带私有运行时，服务 ImagePath = "dotnet.exe" "x.dll"（真机验证 PASS）
#  selfcontained —— 自带运行时，**服务 ImagePath 必须是 apphost 的 exe**。
#                   SCM 只能把 exe 当映像；把 dll 写进 ImagePath 时 CreateService 会成功、
#                   但 StartService 必然失败（错误 1053/1054），装完即回滚。
#
# 日志与静默：
#  -WhatIf  —— dry-run：不建目录、不写服务、不改注册表；只把"将要做什么"逐条打印。
#  -Silent  —— 无人值守：控制台不输出进度，全部落 %ProgramData%\AOOSTARController\logs\install-<ts>.log，失败只写日志。
#  非静默时用 Start-Transcript 落同一份日志文件（含外部命令输出，便于事后取证）。
param(
    # 可不传：缺省 = 脚本所在目录（install.cmd 传的是同一个值）。
    # **不要**改回 Mandatory：缺参时 PowerShell 会提示输入，而重定向 stdin 的
    # 无人值守调用没有输入源，会永久挂住且零输出（370 上已踩过）。
    [string]$SourceDir = '',
    [string]$InstallRoot = "$env:ProgramFiles\AOOSTARController",
    [string]$DataRoot = "$env:ProgramData\AOOSTARController",
    [string]$DotnetRoot = '',
    [switch]$WhatIf,
    [switch]$Silent,
    [switch]$CommunityConsent,
    # 可选：给当前用户登录时自启 UI（看门狗由 UI 拉起，故只需自启 UI 一个入口）。
    # 默认关闭：交付机是"用户点图标才出现"的工具，不默认常驻。
    [switch]$AutoStart,
    # 可选：机型（M14.1，白名单与 MachineCatalog 同步，
    # 大小写不敏感；与 Domain 的 MachineCatalog.AllMachineTokens 同源，由 tests 的 T14 用例钉住）。
    # **只记录**到 HKLM\SOFTWARE\AOOSTARController\MachineModel，不改变任何安装行为——仅用于选择档案，
    # 现在按型号分支只会得到一条没人验证过的路径。非法值按 auto 处理并留一条日志。
    [string]$MachineModel = 'auto',
    # 可选：CPU 型号（M14.1 成对校验：MachineModel != auto 时须 ∈ 该机型清单 ∪ other，
    # auto 时 ∈ 全集；与 MachineCatalog 逐机型逐项一致的白名单见下方 $machineCpus/$allCpuTokens，
    # 由 tests 的 T14 用例钉住）。校验位置与失败语义见下方"CPU 成对白名单"块（必须在 Fail 定义之后）。
    # 空串合法（= 未指定）。
    [string]$CpuModel = '',
    # 版本闸的显式放行：两边的版本号不可比较时（存量五段号 / 包缺数字版本）默认 Fail。
    # 由 Setup 的 --force-version-unknown 经 install.cmd 的 %* 转发过来；运维手工安装也可直接传。
    [switch]$ForceVersionUnknown
)

$ErrorActionPreference = 'Stop'

# -SourceDir 省略时取脚本所在目录（与 install.cmd 传的 %HERE% 相同）。
# 放在这里只做赋值：Fail/T 在文件后段才定义，此处调用会在运行期报"找不到命令"。
# 路径不对的后果由下面既有的 manifest.json 检查兜住（Fail 'bad-manifest'）。
if ([string]::IsNullOrWhiteSpace($SourceDir)) {
    $SourceDir = $PSScriptRoot
}

# The setup UI requests explicit consent before calling this script.
if (-not $WhatIf -and -not $CommunityConsent) {
    [Console]::Error.WriteLine('Installation requires confirmation in the community installer.')
    exit 1602
}
$communityPin = '__COMMUNITY_PIN__'
. (Join-Path $PSScriptRoot 'lib\community.ps1')
try { Assert-CommunityPackage -Root $SourceDir -Pin $communityPin }
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}


# -InstallRoot 统一去掉尾部分隔符。两个理由，缺一都会在"自定义目录"场景炸：
#  1) 它会被原样写进注册表 UninstallString（... -InstallRoot "D:\Apps\AOOSTARController\"），
#     而命令行里尾反斜杠会转义收尾引号 → 卸载命令拿到带引号的非法路径；
#  2) Join-Path 会容忍，但日志/回读比对会因 "D:\Apps\AOOSTARController\" 与 "D:\Apps\AOOSTARController" 不相等而误报。
# 长度 ≤3 不动："C:\" 去掉尾斜杠会变成 "C:"（当前目录语义），与盘符根完全不同。
while ($InstallRoot.Length -gt 3 -and ($InstallRoot.EndsWith('\') -or $InstallRoot.EndsWith('/'))) {
    $InstallRoot = $InstallRoot.Substring(0, $InstallRoot.Length - 1)
}

# ---------- 路径归一化与数据/安装根隔离（必须早于第一个目录或日志写入） ----------
# PS 5.1 的 .NET Framework 没有 Path.TrimEndingDirectorySeparator；盘符根 C:\ 必须保留。
function Normalize-AOOSTARControllerFullPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.Length -gt 3) { $full = $full.TrimEnd([char[]]@('\', '/')) }
    return $full
}

function Test-AOOSTARControllerPathWithin([string]$Path, [string]$Root) {
    $p = Normalize-AOOSTARControllerFullPath $Path
    $r = Normalize-AOOSTARControllerFullPath $Root
    if ($p.Equals($r, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    # 盘符根本身带分隔符，不能再拼一个；否则 C:\ 会被误判为不包含 C:\AOOSTARController。
    $prefix = if ($r.EndsWith([IO.Path]::DirectorySeparatorChar.ToString(), [StringComparison]::Ordinal)) {
        $r
    } else {
        $r + [IO.Path]::DirectorySeparatorChar
    }
    return $p.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-AOOSTARControllerDisjointDataAndInstallRoots {
    # 回滚会递归删 InstallRoot，安装器又会向 DataRoot 写日志/快照/用户数据。
    # 两者相等或任一方包含另一方都必须在任何写入前拒绝，且必须按目录边界而非字符串前缀判断。
    foreach ($pair in @(@($DataRoot, $InstallRoot), @($InstallRoot, $DataRoot))) {
        if (Test-AOOSTARControllerPathWithin -Path $pair[0] -Root $pair[1]) {
            throw ('DataRoot 与 InstallRoot 相等或互相包含，已拒绝安装（DataRoot=' +
                $DataRoot + '；InstallRoot=' + $InstallRoot + '）')
        }
    }
}

Assert-AOOSTARControllerDisjointDataAndInstallRoots

# ---------- 日志 ----------
# dry-run 不往 ProgramData 写任何东西（否则"没装却有目录"会误导排障），改落 TEMP。
$logDir = if ($WhatIf) { Join-Path $env:TEMP 'AOOSTARController-dryrun' } else { Join-Path $DataRoot 'logs' }
try {
    if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force -ErrorAction Stop | Out-Null }
} catch {
    # 非管理员/策略限制下 ProgramData 可能不可写：日志降级到 TEMP，
    # 否则"没权限装"这个最早的失败会因为写不了日志而变成一条看不懂的异常。
    $logDir = Join-Path $env:TEMP 'AOOSTARController-logs'
    if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
}
$logFile = Join-Path $logDir ('install-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
$useTranscript = $false
if (-not $Silent -and -not $WhatIf) {
    try { Start-Transcript -Path $logFile -Force | Out-Null; $useTranscript = $true } catch { $useTranscript = $false }
}

# 步骤序号：T 每调一次 +1。Setup 用它算进度——不靠行的到达顺序
# （cmd 管道 + PowerShell 宿主可能成块刷新，370 实测首尾步骤会乱序到达）。
$script:stepSeq = 0

function T { param($t, $d)
    $script:stepSeq++
    $line = '### [' + $script:stepSeq + '] ' + $t + ' :: ' + $d
    # 非静默：走控制台（transcript 会把它抄进日志）；静默：直接进日志文件。
    if ($useTranscript -or -not $Silent) { Write-Output $line }
    else { Add-Content -LiteralPath $logFile -Value $line -Encoding utf8 }
}

# 失败时：静默模式只写日志；非静默模式打印（同时被 transcript 收走）。
function Say([string]$text) {
    if ($useTranscript -or -not $Silent) { Write-Output $text }
    else { Add-Content -LiteralPath $logFile -Value $text -Encoding utf8 }
}

# 机型参数归一化（M14.1）：去掉空白并转小写，再按白名单校验。
# 为什么非法值不报错退出：这个参数当前不参与任何安装判断，为它让整个安装失败是把
# "记不下一个备注"放大成"装不上"。按 auto 记 + 留一条日志，人能从日志里看见自己传错了。
# 不用 ??（PS 5.1 没有该运算符）：卸载器与安装器都用 5.1 跑，语法必须停在 5.1。
# 白名单与 Domain 的 MachineCatalog.AllMachineTokens 同源（auto + 已注册机型），
# 集合相等由 tests 的 T14 用例钉住。
$machineModelInput = if ($null -eq $MachineModel) { '' } else { [string]$MachineModel }
$MachineModel = $machineModelInput.Trim().ToLowerInvariant()

# M14 旧机型值 hx370 的读迁移（M14.1 §2/§4，MachineModelMigration.Normalize 同语义）：
# HX370 在 M14.1 只是 G-FLIP-AMD 机型下的一颗 CPU。旧值仍接收（老脚本/文档在用），立即映射为
# aoostaramd；未给 CPU 时补 hx370（旧命令行只有机型维度，不补会让"装的是 HX370 平台"
# 丢成"未指定"）。留一条迁移日志，排障时能分清"调用方传了旧值"与"本来就传 aoostaramd"。
if ($MachineModel -eq 'hx370') {
    $MachineModel = 'aoostaramd'
    if ([string]::IsNullOrWhiteSpace($CpuModel)) { $CpuModel = 'hx370' }
    Say '### machine-model :: 旧值 hx370 迁移为 aoostaramd（HX370 现为 G-FLIP-AMD 机型下的 CPU 型号 hx370）'
}

if ($MachineModel -notin @('auto', 'gem12', 'gem12max', 'gem12plus', 'macol', 'maco', 'aoostaramd', 'aoostarintel', 'gem12intel', 'gem12pro', 'gem12promax', 'gem12pluspro', 'gem10', 'gt37', 'nex395', 'nex395s', 'work', 'gody', 'godz', 'god77', 'god78', 'god88', 'r1', 'r7', 'wtrpro', 'wtrmaxamd', 'wtrmaxintel', 'mn58', 'g5', 'ta95x3d')) {
    Say ('### machine-model :: 非法取值 "' + $machineModelInput + '"，按 auto 记录')
    $MachineModel = 'auto'
}

$rollback = New-Object System.Collections.Generic.List[string]
# 旧服务规格（名/ImagePath/启动类型）：失败回滚时在文件还原**之后**重建，见 Restore-PreInstallRoot。
$script:oldServiceSpecs = @()
$installed = New-Object System.Collections.Generic.List[string]
$script:shortcutSessionDir = ''
$script:shortcutBackupSeq = 0

function Fail([string]$code, [string]$why, [hashtable]$FailArgs = @{}) {
    # 参数名必须是 $FailArgs 而不是 $args：$args 是解释器的自动变量，声明成参数后调用会被
    # 绑定器当成"剩余参数数组 -> Hashtable"强转并抛 PSInvalidCastException，函数体一行都不执行、
    # 脚本却继续往下跑——所有失败守卫会静默失效（2026-11-19 本机 5.1 实证：THREW 后仍继续）。
    #
    # 输出协议（M11-G G2c）：原文行保留给日志与失败页原文区；FAILKEY 行给界面取词。
    # 码为空说明调用点漏传，本身是编程错误：照样打一条具名码，绝不允许"静默继续"。
    if ([string]::IsNullOrWhiteSpace($code)) { $code = 'fail-code-missing' }
    Say ('### INSTALL FAILED :: ' + $why)
    Say ('### FAILKEY ' + $code + ' ' + (ConvertTo-Json $FailArgs -Compress))
    Say '### rolling back...'
    # 必须**逆序**执行：后做的先撤。正序执行时会把刚恢复的旧服务又删掉
    # （2026-11-02 真机实测：create 旧服务 → delete 服务，机器最后无服务可用）。
    for ($i = $rollback.Count - 1; $i -ge 0; $i--) {
        $step = $rollback[$i]
        try { & ([scriptblock]::Create($step)) ; Say ('  rollback ok: ' + $step.Substring(0, [math]::Min(60, $step.Length))) }
        catch { Say ('  rollback FAILED: ' + $step + ' -> ' + $_.Exception.Message) }
    }
    if ($useTranscript) { try { Stop-Transcript | Out-Null } catch { } }
    exit 1
}

# 版本判定与 Setup 共用同一份规则（tools/lib/version.ps1，打包时复制到包的 lib\）。
# 用 $PSScriptRoot 而不是相对当前目录：install.cmd 可能从任意工作目录调起。
# **位置必须在 Fail 定义之后**：PowerShell 的函数在执行到 function 语句时才存在，
# 把这段放在文件开头时，缺库分支里的 Fail 会变成"无法识别的命令"。
$versionLib = Join-Path $PSScriptRoot 'lib\version.ps1'
if (-not (Test-Path -LiteralPath $versionLib)) {
    Fail 'package-incomplete' ('缺少版本判定库 lib\version.ps1（包不完整）：' + $versionLib)
}
. $versionLib

# 成对 CPU 白名单（M14.1 §1/§4）：机型 → 该机型的 CPU token 集（other 恒在末位、恒可选）。
# 与 Domain 的 MachineCatalog 逐机型逐项一致——本脚本只做"成对合法性"；"能不能用"的置灰
# 是 UI/目录的事，安装记录记用户意愿。集合相等由 tests 的 T14 用例钉住。
# **位置必须在 Fail 定义之后**（同 versionLib 的位置纪律）：校验用 Fail 退出，
# 早于 function 语句时 Fail 是"无法识别的命令"。
$machineCpus = @{
    gem12          = @('7840hs', '8845hs', '6900hx', '8745hs', '8945hs', 'pro8845hs', '5825u', 'other')
    gem12max       = @('6900hx', '8745hs', '8845hs', 'other')
    gem12plus      = @('8845hs', 'pro8845hs', 'pro8945hs', 'other')
    macol          = @('6850h', '7735u', 'h255', 'hx470', 'other')
    maco           = @('7735u', 'h255', 'pro8845hs', 'pro8945hs', '6850h', 'hx470', '8845hs', 'other')
    aoostaramd     = @('h255', '8745hs', '8945hs', 'pro8845hs', 'pro8945hs', 'hx370', '8845hs', 'other')
    aoostarintel   = @('125h', '155h', 'other')
    gem12intel     = @('12900hk', '13900h', 'other')
    gem12pro       = @('8845hs', 'pro8845hs', 'other')
    gem12promax    = @('8845hs', 'other')
    gem12pluspro   = @('8845hs', 'pro8845hs', 'other')
    gem10          = @('6800h', '7735h', '7735hs', '7840hs', '7940hs', 'n100', 'other')
    gt37           = @('hx370', 'other')
    nex395         = @('max395', 'other')
    nex395s        = @('max395s', 'other')
    work           = @('h255', 'hx470', '7735u', 'other')
    gody           = @('7940hx', 'other')
    godz           = @('7435hs', 'other')
    god77          = @('7735hs', 'other')
    god78          = @('7840hs', 'other')
    god88          = @('8845hs', 'other')
    r1             = @('n100', 'n150', 'other')
    r7             = @('5700u', '5825u', 'other')
    wtrpro         = @('n100', 'n150', '5825u', 'other')
    wtrmaxamd      = @('8845hs', 'pro8845hs', 'other')
    wtrmaxintel    = @('1235u', 'other')
    mn58           = @('5800u', 'other')
    g5             = @('5825u', 'other')
    ta95x3d        = @('9955hx3d', 'other')
}
# auto 没有机型归属，CPU 退而要求 ∈ 全集（MachineCatalog 全部 CPU token 聚合 + other）——
# 比"任何串都收"严，比"逐机型"松；成对校验只在机型具体时才谈得上。
$allCpuTokens = @('7840hs', '8845hs', '6900hx', '8745hs', '8945hs', 'pro8845hs', 'pro8945hs', '6850h', '7735u', 'h255', 'hx470', 'hx370', '125h', '155h', '12900hk', '13900h', '6800h', '7735hs', '7940hs', 'n100', 'max395', 'max395s', '7940hx', '7435hs', '7735h', '5700u', '5800u', '5825u', 'n150', '1235u', '9955hx3d', 'other')

# CPU 成对校验（M14.1 §4，沿用 M14 裁决）。为什么非法值 Fail 而不是像 -MachineModel 那样
# 静默回 auto：机型白名单里有"自动"这个合法意愿值，CPU 只记事实——非法值只能是调用方写错，
# 静默吞掉会让装机记录出现一条没人打算写的部署事实。空串合法（= 未指定）。
$CpuModelInput = if ($null -eq $CpuModel) { '' } else { [string]$CpuModel }
$CpuModel = $CpuModelInput.Trim().ToLowerInvariant()
if ($CpuModel -ne '') {
    $cpuAllowed = if ($MachineModel -eq 'auto') { $allCpuTokens } else { $machineCpus[$MachineModel] }
    if ($CpuModel -notin $cpuAllowed) {
        Fail 'cpu-model-invalid' ('-CpuModel 与机型 ' + $MachineModel + ' 成对非法（允许 ' + ($cpuAllowed -join '|') + '；空串=未指定）：' + $CpuModelInput)
    }
}

# 装后镜像锚校验与 build / package / harness 共用同一份实现（tools\lib\capability_anchor.ps1）。
# 位置同样必须在 Fail 定义之后：缺库分支里的 Fail 若早于 function 语句会变成"无法识别的命令"。
$capLib = Join-Path $PSScriptRoot 'lib\capability_anchor.ps1'
if (-not (Test-Path -LiteralPath $capLib)) { Fail 'package-incomplete' ('安装包缺少 lib\capability_anchor.ps1（包不完整，拒绝安装）：' + $capLib) }
. $capLib

# 兜底：任何未处理/未预期的错误都必须走回滚，而不是让脚本直接终止。
# 典型来源：目标文件只读（UnauthorizedAccessException）、ACL 拒绝、Get-FileHash 失败。
# 没有这一层时，只有显式调用 Fail 的路径会回滚，其余路径会把目录留在"半新半旧"状态——
# 升级语义下这比"装不上"严重得多（旧版本已经起不来了，新版本又没装完）。
trap {
    Fail 'unhandled' ('未处理的安装错误（' + $_.Exception.GetType().Name + '）：' + $_.Exception.Message)
}

# ---------- 目录树快照 / 还原（升级回滚用） ----------
# 逐文件 [System.IO.File]::Copy 而不是 Copy-Item：与复制组件同一理由（Program Files 下
# Copy-Item 会静默跳过部分文件），而且快照只要漏掉一个文件，还原出来的就是"半旧半新"的安装。
function Save-Tree([string]$from, [string]$to) {
    $fromLen = $from.Length
    foreach ($f in [System.IO.Directory]::EnumerateFiles($from, '*', [System.IO.SearchOption]::AllDirectories)) {
        $rel = $f.Substring($fromLen).TrimStart('\', '/')
        $dstFile = Join-Path $to $rel
        $dstDir = Split-Path -Parent $dstFile
        if (-not (Test-Path -LiteralPath $dstDir)) { New-Item -ItemType Directory -Path $dstDir -Force | Out-Null }
        [System.IO.File]::Copy($f, $dstFile, $true)
    }
}

function Restore-Tree([string]$from, [string]$to) { Save-Tree -from $from -to $to }

# 回滚的最后一步：把 $InstallRoot 恢复成安装前的样子。
# 有快照 → 删当前目录 + 从快照还原 + 删快照；无快照（首次安装）→ 只删新目录。
# 这里自己吞异常并明确写日志：它就在 Fail 的逆序回滚链里，抛出去只会变成一行
# "rollback FAILED"，用户反而不知道旧安装还在不在、快照留在哪。
function Restore-PreInstallRoot([string]$Root, [string]$Snapshot) {
    try {
        # ① 先停并删服务：它们的映像就在 $Root 下，带着运行中的进程删目录只会留下半套文件，
        #    而且删完也没人负责再把它们建回来（服务注册是机器状态，不在快照里）。
        foreach ($sn in @('AOOSTARControllerAgentService', 'AOOSTARControllerGuardian')) {
            sc.exe stop $sn 2>&1 | Out-Null
            sc.exe delete $sn 2>&1 | Out-Null
        }
        $svcDeadline = (Get-Date).AddSeconds(20)
        while ((Get-Date) -lt $svcDeadline) {
            if (@(Get-Service AOOSTARControllerAgentService, AOOSTARControllerGuardian -ErrorAction SilentlyContinue).Count -eq 0) { break }
            Start-Sleep -Milliseconds 500
        }

        # ② 还原目录（有快照 = 升级失败；无快照 = 首次安装失败，只需删新目录）
        # 纵深防御：只有"装前确认过可以删"的根才动手（装前守卫已拦掉非 AOOSTARController 的非空目录，
        # 这里再判一次，防将来有人改动前置逻辑把守卫绕过）。
        $mayDelete = (Test-Path -LiteralPath $Root) -and (
            $Snapshot -ne '' -or
            $script:rootSafeToDelete -or
            $script:isGflipRoot)
        if ((Test-Path -LiteralPath $Root) -and -not $mayDelete) {
            Say ('  ### 拒删安装根（非本次创建的目录，且不是 AOOSTARController 安装）: ' + $Root)
        }
        elseif ($mayDelete) {
            Remove-Item -LiteralPath $Root -Recurse -Force -ErrorAction Stop
        }
        if ($Snapshot) {
            # 还原旧服务映像同样属于“从安装根创建 LocalSystem 服务”，不能重新继承可写 ACL。
            Assert-AOOSTARControllerTrustedInstallLocation -Root $Root
            Initialize-AOOSTARControllerInstallRoot -Root $Root
            Restore-Tree -from $Snapshot -to $Root
            Protect-AOOSTARControllerInstallTree -Root $Root -ServiceDirectories @(
                (Join-Path $Root 'service\agent'), (Join-Path $Root 'service\guardian'))
            Say ('  ### 已还原到安装前状态（快照来源 ' + $Snapshot + '）')
            try { Remove-Item -LiteralPath $Snapshot -Recurse -Force -ErrorAction Stop }
            catch { Say ('  ### 快照已用于还原，但删除失败（可手工清理）: ' + $Snapshot) }
        } else {
            Say '  ### 已删除本次新装的目录（安装前无既有安装，无需还原）'
        }

        # ③ 目录回来之后再重建旧服务并启动。顺序反了 = 服务指向刚被删掉的新文件。
        # 首次安装失败时 oldServiceSpecs 为空，这一段自然跳过。
        foreach ($spec in @($script:oldServiceSpecs)) {
            try {
                New-Service -Name $spec.Name -BinaryPathName $spec.Bin -StartupType $spec.Start `
                    -DisplayName $spec.Name -ErrorAction Stop | Out-Null
                Start-Service $spec.Name -ErrorAction SilentlyContinue
                Say ('  ### 旧服务已恢复: ' + $spec.Name + '（' + $spec.Start + '）')

                # N17：新装路径给服务键额外写了两项，而 New-Service 只认 ImagePath/启动类型/显示名
                # ——"重建服务"得到的是一份**少了这两项**的服务：
                #   PreshutdownTimeout = 60000 —— 关机时给服务 60 s 收尾，没有它 SCM 会提前砍进程
                #   Environment = COMPlus_legacyCorruptedStateExceptionsPolicy=1 —— 原生 AV 防护的前提
                # 用 reg add 按**装前原值**写回；装前没有这个值（旧版本没写过）就什么都不写，
                # 绝不凭空造一个值（"回滚成我们以为的样子"比回滚失败更难查）。
                # AOOSTAR-SERVICE-PROPS-RESTORE
                $svcRegPath = 'HKLM\SYSTEM\CurrentControlSet\Services\' + $spec.Name
                $propWanted = 0
                $propDone = 0
                # PS 5.1 + $ErrorActionPreference='Stop' 下，原生命令的 stderr 会被当成**终止错误**：
                # 不临时降级的话，"某一项没写进去"会冒泡成"整个还原失败"，日志里看不出是哪一项，
                # 后面那一项也不会再尝试（回滚能救回来的信息越多越好）。
                $prevEap = $ErrorActionPreference
                $ErrorActionPreference = 'Continue'
                try {
                    if ($null -ne $spec.Preshutdown) {
                        $propWanted++
                        & reg.exe add $svcRegPath /v 'PreshutdownTimeout' /t REG_DWORD /d ([string]$spec.Preshutdown) /f 2>&1 | Out-Null
                        if ($LASTEXITCODE -eq 0) {
                            $propDone++
                        } else {
                            Say ('  ### 回滚写 PreshutdownTimeout 失败（' + $spec.Name + '，原值=' + $spec.Preshutdown + '）：reg exit=' + $LASTEXITCODE)
                        }
                    }
                    $envValues = @($spec.Env | Where-Object { $_ })
                    if ($envValues.Count -gt 0) {
                        $propWanted++
                        # REG_MULTI_SZ 在 reg.exe 里的分隔符是 \0（不是逗号、也不是分号）
                        & reg.exe add $svcRegPath /v 'Environment' /t REG_MULTI_SZ /d ($envValues -join '\0') /f 2>&1 | Out-Null
                        if ($LASTEXITCODE -eq 0) {
                            $propDone++
                        } else {
                            Say ('  ### 回滚写 Environment 失败（' + $spec.Name + '）：reg exit=' + $LASTEXITCODE)
                        }
                    }
                } finally {
                    $ErrorActionPreference = $prevEap
                }
                if ($propWanted -eq 0) {
                    # 装前就没有这两项（旧版本没写过）：什么都不写才是正确的回滚。
                    T 'restore-service-props' ($spec.Name + ':skip:absent')
                } elseif ($propDone -eq $propWanted) {
                    T 'restore-service-props' ($spec.Name + ':ok')
                } else {
                    # 服务重建成功、但某个值没写进去：与"装前没有"和"服务没建成"都不是一回事，
                    # 必须自己能认出来（具体哪一项失败上面已逐条 Say）。
                    T 'restore-service-props' ($spec.Name + ':skip:write-failed')
                }
            } catch {
                # New-Service / Start-Service 抛出来的：服务本身没回来，属性自然也没写。
                T 'restore-service-props' ($spec.Name + ':skip:create-failed')
                Say ('  ### 旧服务恢复失败: ' + $spec.Name + ' :: ' + $_.Exception.Message +
                    '（服务注册需要手工重建：' + $spec.Bin + '）')
            }
        }
    } catch {
        Say ('  ### 还原失败，快照保留在 ' + $Snapshot + ' :: ' + $_.Exception.Message)
    }
}

# 注册表键回滚（N18 / B6 复核）：必须是"整键还原"，不能是"把备份合并回去"。
# reg import 是**合并**语义：本次新写的 InstallMode / PreviousVersion / EstimatedSize / DisplayIcon
# 在旧键里没有，合并后它们会残留——机器号称"已回滚"，卸载项却带着新版本的信息，
# 下一次升级判定读到的就是错的值（InstallMode 甚至会把 fresh/upgrade 的结论带偏）。
# 但也不能先把键删了再导入：备份缺失或为空时先删 = 连"应用和功能"里的旧条目一起弄丢。
# 顺序因此固定为：确认备份可用（存在且非空）→ 删整键 → 导入。
# 确认不过就抛：Fail 会打 "rollback FAILED: ..." 并**保住现有键**
# （宁可多一条旧信息，不可少一个卸载入口）。
#
# 审计头（HKLM\SOFTWARE\AOOSTARController\AuditHead）**不再走这个函数**（B6 复核二轮 MF2）：整键 export/import
# 是把所有链一起倒回基线，只分叉一条链时会连"只是正常前进"的另一条一起救错（见 Restore-AuditHead）。
# 这里只管卸载项：它比审计头更不能"合并"——半新半旧的卸载项会让升级判定读到错的值。
#
# 注册表建键**只能用这个函数**（D1，2026-11-16 真机定位）。
# 为什么：`New-Item -Path <已存在的键> -Force` 不是"打开/确保存在"，而是**删掉重建**——
# 子键、值、该键自己的 SACL 全部丢弃，新键只继承父键 SD。用在本安装器里就是灾难：
#   `New-Item -Path 'HKLM:\SOFTWARE\AOOSTARController' -Force`（机型段）会把 AuditHead 与 Trust 一起抹掉，
#   表现为升级安装必失败（preserve-data-audit-head :: lost:registry:audit-head-key），
#   并让旧版服务重启时按 genesis 重写审计头（seq→1，链永久分叉）。
# 注意它**不是** fail-loud：删除发生在报错之前，即使随后写值失败，树已经没了。
# 因此判定标准只有一条：键存在时零写。
function New-AOOSTARControllerRegistryKeyIfAbsent([string]$Key) {
    if (-not (Test-Path -LiteralPath $Key)) {
        # -Force 在这一分支没有破坏性（键不存在，没有既有内容）；
        # -ErrorAction Stop 不可省：回滚段与若干段落会把 EAP 临时降级为 Continue，
        # 那时非终止错误会让调用点继续往下走，把真正的失败掩盖成另一条无关消息。
        New-Item -Path $Key -Force -ErrorAction Stop | Out-Null
    }
}

function Restore-RegistryKey([string]$Backup, [string]$Key, [string]$What) {
    if (-not (Test-Path -LiteralPath $Backup)) {
        throw ($What + '备份缺失，已保留现有键（未删除）: ' + $Backup)
    }
    $backupFile = Get-Item -LiteralPath $Backup -ErrorAction Stop
    if ($backupFile.Length -le 0) {
        throw ($What + '备份为空文件，已保留现有键（未删除）: ' + $Backup)
    }
    if (Test-Path -LiteralPath $Key) {
        Remove-Item -LiteralPath $Key -Recurse -Force -ErrorAction Stop
    }
    # 同 N17：PS 5.1 会把 reg.exe 的 stderr 变成终止错误，这里只需要退出码，
    # 降级 EAP 以免"导入失败"被包装成一条看不出原因的 NativeCommandError。
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & reg.exe import $Backup 2>&1 | Out-Null
        $importExit = $LASTEXITCODE
        if ($importExit -ne 0) {
            # 重试一次：reg import 读的是刚落盘的文件，杀软/索引器短暂占用会让它偶发失败，
            # 而这里已经是回滚的最后一步——多跑一次的代价远小于让用户去手工恢复。
            Say ('  ### reg import 失败（exit=' + $importExit + '），重试一次: ' + $Backup)
            & reg.exe import $Backup 2>&1 | Out-Null
            $importExit = $LASTEXITCODE
        }
    } finally {
        $ErrorActionPreference = $prevEap
    }
    if ($importExit -ne 0) {
        # 报错必须自带可执行动作：只说"导入失败"的话，用户面对的是"应用和功能里没有这个产品"。
        throw ('reg import 失败（exit=' + $importExit + '）：' + $What + '可能不完整。可手工恢复：reg import "' + $Backup + '"')
    }
}

function Restore-UninstallKey([string]$Backup, [string]$Key) {
    Restore-RegistryKey -Backup $Backup -Key $Key -What '卸载项'
}

# 审计头回滚（B6 复核二轮 MF2）：**按链**写回基线，不做整键 import。
# 为什么不能整键还原：回滚栈里 svc 判分叉（被按 genesis 重写）时，整键 export→import 会把
# **只是正常前进**的 guardian 也倒回基线（1），而日志里已经有 2——旧 guardian 重启后写 2，
# 于是 guardian 也重号。分叉是一条链的事，还原就必须一条链一条链做。
# 逐条链判（Test-AOOSTARControllerAuditHeadForked，与安装后校验同一份口径，只有一份在 tools/lib/dataroot.ps1）：
#   缺失 / 坏头 / seq 回退 / hash 变了 → 写回基线的 40 字节 blob；
#   正常前进（或原样未动）           → 原样保留，不动盘上的值。
# $Backup 只作取证备份（导出发生在服务段之前，值的来源是基线而不是它）；装前不存在的链不在基线里，
# 自然不会写回——installer 在那种情况下只登记"保留现状 + 人工处置"，**不删键**（见 audit-head-backup 段）。
function Restore-AuditHead([string]$Backup, [string]$Key, $Baseline) {
    $base = ConvertTo-AOOSTARControllerAuditHeadBaseline -Baseline $Baseline
    $state = Get-AOOSTARControllerAuditHeadState -AuditHeadKey $Key
    $restored = 0
    $kept = 0
    foreach ($chain in @($base.Keys)) {
        $want = $base[$chain]
        if (-not (Test-AOOSTARControllerAuditHeadForked -Chain $chain -Want $want -State $state)) {
            $kept++
            $nowText = if ($state.Heads.Contains($chain)) {
                [string](Get-AOOSTARControllerAuditHeadSeq -Blob ([byte[]]$state.Heads[$chain]))
            } else { '?' }
            # 保留现值必须说清代价：新版本写进日志的审计行不会被这次回滚撤销。
            Say ('  ### 审计链 ' + $chain + ' 在安装中只前进未分叉，保留现值不还原（seq ' +
                $want.Seq + ' -> ' + $nowText + '）；新版本写入的审计行不会被回滚撤销')
            continue
        }
        if ($null -eq $want.Blob) {
            # 只有 seq 的基线写不出头：写一个"看起来对"的值比报错更糟。
            throw ('审计链 ' + $chain + ' 的基线缺少完整 head（只有 seq），无法按链写回：' + $Key)
        }
        $chainKey = $Key + '\' + $chain
        try {
            New-AOOSTARControllerRegistryKeyIfAbsent $chainKey
            New-ItemProperty -LiteralPath $chainKey -Name 'head' -PropertyType Binary `
                -Value ([byte[]]$want.Blob) -Force -ErrorAction Stop | Out-Null
        } catch {
            # 报错必须自带可执行动作：这条链停在分叉状态时，日志审计会永久判 TamperedMiddle。
            # 手工恢复要用备份，但**只取这条分叉链的值**：整键 import 会把安装中正常前进的链
            # 一起倒回基线，那些链的日志已经领先，旧服务重启后写同一个 seq → 另一条链也重号。
            throw ('审计链 ' + $chain + ' 头写回失败（' + $_.Exception.Message +
                '）：审计链可能已分叉，先用备份手工 import: ' + $Backup +
                '（只取这条链的值——整键 import 会把正常前进的链一起倒回基线）')
        }
        $restored++
        Say ('  ### 审计链 ' + $chain + ' 已按基线写回（seq ' + $want.Seq + '）: ' + $chainKey)
    }
    Say ('  ### 审计头按链还原完成：写回 ' + $restored + ' 条、保留 ' + $kept + ' 条（取证备份 ' +
        $Backup + '）')
}

# 回滚停服务（B6 复核二轮 MF3）：sc stop 是**异步**的，而 Agent 的 PreshutdownTimeout=60000 且
# 真有写事务（M10-2：一次完整写事务约 60 s 读回），优雅停机可能远超一句固定 sleep。
# 那个窗口里"头已按基线还原、进程还活着"——下一次 Append 读到还原后的头、日志却领先，
# 正是要避免的重号。所以必须轮询到 STOPPED 才返回；原生命令非零不触发 catch，
# 退出码要落日志而不是 | Out-Null（否则回滚报告全绿、实际没停）。
function Stop-AOOSTARControllerServiceForRollback {
    param(
        [Parameter(Mandatory = $true)][string[]]$Names,
        [int]$TimeoutSeconds = 25
    )

    foreach ($name in $Names) {
        if (-not (Get-Service $name -ErrorAction SilentlyContinue)) {
            Say ('  ### 回滚停服务 ' + $name + '：服务已不存在，跳过')
            continue
        }
        # 同 N17：PS 5.1 + EAP='Stop' 下 sc.exe 的 stderr 会被当成终止错误，
        # 而"服务已在停止中（1062）"根本不该让整条回滚失败。这里只要退出码与输出文本。
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $stopOut = ((& sc.exe stop $name 2>&1) | Out-String).Trim() -replace '\s+', ' '
            $stopExit = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $prevEap
        }

        # STOPPED 才是"不会再有写入"的证据；服务对象消失（被删/正在删）同样按已停处理。
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        $status = ''
        while ((Get-Date) -lt $deadline) {
            $svcNow = Get-Service $name -ErrorAction SilentlyContinue
            $status = if ($svcNow) { [string]$svcNow.Status } else { '' }
            if ($status -eq 'Stopped' -or $status -eq '') { break }
            Start-Sleep -Milliseconds 500
        }

        if ($status -eq 'Stopped' -or $status -eq '') {
            Say ('  ### 回滚停服务 ' + $name + '：Stopped（sc exit=' + $stopExit + '）')
        } else {
            # 停不下来必须显式留痕：紧接着的按链写回头可能被这个活进程覆盖。
            Say ('  ### 回滚停服务 ' + $name + '：未确认停止（status=' + $status + '，sc exit=' +
                $stopExit + '）；审计头可能被活进程覆盖 :: ' + $stopOut)
        }
    }
}

# ---------- 安装位置与安装树 ACL（LocalSystem 服务映像不可放在用户可写目录） ----------
# 这些函数只使用 Windows ACL API，不调用 icacls。路径决策与 C# 的 InstallSecurityPolicy 同口径：
# 用户配置目录/网络路径/盘符根/Windows 目录一律拒绝；其他本地自定义目录仅在“每个已存在的祖先
# 都由特权主体拥有，且没有普通主体可删除、改名或夺取所有权的 Allow ACE”时保留。
$script:AOOSTARSystemSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
$script:AOOSTARAdministratorsSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
$script:AOOSTARUsersSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-545')
$script:AOOSTARTrustedInstallerSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
# 不用 Modify/FullControl 复合位做相交判断：它们含读/同步位，会把只读 ACE 误判为可写。
$script:AOOSTARUnsafeParentRights = [System.Security.AccessControl.FileSystemRights]::Delete -bor
    [System.Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
    [System.Security.AccessControl.FileSystemRights]::WriteAttributes -bor
    [System.Security.AccessControl.FileSystemRights]::WriteExtendedAttributes -bor
    [System.Security.AccessControl.FileSystemRights]::ChangePermissions -bor
    [System.Security.AccessControl.FileSystemRights]::TakeOwnership

function Test-AOOSTARControllerPrivilegedSid($Sid) {
    return ($null -ne $Sid) -and (
        $Sid.Value -eq $script:AOOSTARSystemSid.Value -or
        $Sid.Value -eq $script:AOOSTARAdministratorsSid.Value -or
        $Sid.Value -eq $script:AOOSTARTrustedInstallerSid.Value)
}

function Test-AOOSTARControllerFullyQualifiedPath([string]$Path) {
    # 不用 .NET Core 才有的 IsPathFullyQualified；C:foo 与单反斜杠的当前盘根路径都必须拒绝。
    return $Path -match '^[A-Za-z]:[\\/]' -or $Path.StartsWith('\\', [StringComparison]::Ordinal)
}

function Assert-AOOSTARControllerTrustedInstallLocation([string]$Root, [switch]$AllowProgramDataDefaultUsersWrite, [switch]$ClientLocation) {
    if ([string]::IsNullOrWhiteSpace($Root)) { throw '安装位置为空' }
    if ($Root.IndexOfAny([char[]]@('"', '<', '>', '|', '*', '?')) -ge 0) { throw ('安装位置含非法字符: ' + $Root) }
    if (-not (Test-AOOSTARControllerFullyQualifiedPath $Root)) { throw ('安装位置必须是本地绝对路径: ' + $Root) }
    $full = Normalize-AOOSTARControllerFullPath $Root
    if ($full.StartsWith('\\', [StringComparison]::Ordinal)) { throw ('不支持网络安装位置: ' + $full) }

    $windows = [Environment]::GetFolderPath('Windows')
    $volume = [IO.Path]::GetPathRoot($full)
    if ($volume -and $full.Equals((Normalize-AOOSTARControllerFullPath $volume), [StringComparison]::OrdinalIgnoreCase)) {
        throw ('不能装到盘符根目录: ' + $full)
    }
    if ($volume -and ([IO.DriveInfo]::new($volume)).DriveType -eq [IO.DriveType]::Network) {
        throw ('不支持映射网络盘或网络安装位置: ' + $full)
    }
    if ($windows -and (Test-AOOSTARControllerPathWithin $full $windows)) { throw ('不能装到 Windows 目录内: ' + $full) }

    $systemRoots = @(@(
        [Environment]::GetFolderPath('ProgramFiles'),
        [Environment]::GetFolderPath('ProgramFilesX86'),
        [Environment]::GetFolderPath('CommonApplicationData')
    ) | Where-Object { $_ })
    foreach ($systemRoot in $systemRoots) {
        if ($full.Equals((Normalize-AOOSTARControllerFullPath $systemRoot), [StringComparison]::OrdinalIgnoreCase)) {
            throw ('不能装到系统目录本身: ' + $full)
        }
    }

    $profileRoots = @(@(
        [Environment]::GetFolderPath('UserProfile'),
        [Environment]::GetFolderPath('ApplicationData'),
        [Environment]::GetFolderPath('LocalApplicationData'),
        $env:USERPROFILE
    ) | Where-Object { $_ })
    if ($windows) { $profileRoots += Join-Path ([IO.Path]::GetPathRoot($windows)) 'Users' }
    if ($ClientLocation) {
        if ($full.Substring(2).Contains(':') -or $full -match '[. ](\\|$)') { throw 'Invalid client directory' }
        $parent = [IO.Directory]::GetParent($full)
        while ($parent) {
            if ($parent.Exists -and ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Client directory has a redirected ancestor'
            }
            $parent = $parent.Parent
        }
        return
    }
    foreach ($profileRoot in $profileRoots) {
        if (Test-AOOSTARControllerPathWithin $full $profileRoot) { throw ('用户配置文件目录不可作为安装根: ' + $full) }
    }

    if (Test-Path -LiteralPath $full) {
        $rootItem = Get-Item -LiteralPath $full -Force -ErrorAction Stop
        if (-not $rootItem.PSIsContainer) { throw ('安装位置已是同名文件: ' + $full) }
        if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('安装位置不可为重解析点: ' + $full) }
    }

    # 从最近一个已存在的父目录一直查到盘符根。普通用户对父目录若有 Delete/Modify/WriteDac 等权限，
    # 即使安装根本身已收紧，也仍可把整棵服务目录改名、删除或改回 ACL，因此必须在复制前拒绝。
    $current = Split-Path -Parent $full
    while ($current -and -not [IO.Directory]::Exists($current)) { $current = Split-Path -Parent $current }
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('安装父目录不可为重解析点: ' + $current) }
        $acl = Get-Acl -LiteralPath $current -ErrorAction Stop
        $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier])
        if (-not (Test-AOOSTARControllerPrivilegedSid $owner)) { throw ('安装父目录所有者不是特权主体: ' + $current) }
        $rules = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
        foreach ($rule in $rules) {
            if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) { continue }
            # (IO) 只约束未来子项，不授权持有者删除或接管当前父目录；标准盘符 ACL 普遍包含它。
            if ($rule.PropagationFlags.HasFlag([System.Security.AccessControl.PropagationFlags]::InheritOnly)) { continue }
            $sid = $rule.IdentityReference -as [System.Security.Principal.SecurityIdentifier]
            if ((Test-AOOSTARControllerPrivilegedSid $sid) -or
                (([int]$rule.FileSystemRights -band [int]$script:AOOSTARUnsafeParentRights) -eq 0)) { continue }
            # A local volume root cannot be renamed. Never waive DELETE_CHILD, WRITE_DAC or WRITE_OWNER.
            $rootDanger = [System.Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
                [System.Security.AccessControl.FileSystemRights]::ChangePermissions -bor
                [System.Security.AccessControl.FileSystemRights]::TakeOwnership
            if ($item.Parent -eq $null -and ($rule.FileSystemRights -band $rootDanger) -eq 0) { continue }
            # ProgramData 默认允许 Users/Everyone 建子项；仅随机命名的受保护备份目录可承受这一默认权限。
            $programData = [Environment]::GetFolderPath('CommonApplicationData')
            if ($AllowProgramDataDefaultUsersWrite -and $programData -and
                $current.Equals((Normalize-AOOSTARControllerFullPath $programData), [StringComparison]::OrdinalIgnoreCase) -and
                $null -ne $sid -and (@($script:AOOSTARUsersSid.Value, 'S-1-1-0') -contains $sid.Value) -and
                ([int]$rule.FileSystemRights -band [int]$script:AOOSTARUnsafeParentRights) -eq
                    [int]([System.Security.AccessControl.FileSystemRights]::WriteAttributes -bor
                          [System.Security.AccessControl.FileSystemRights]::WriteExtendedAttributes)) { continue }
            throw ('普通用户可重命名、删除或接管安装父目录: ' + $current + '；ACE=' + $rule.IdentityReference)
        }
        $parent = Split-Path -Parent $current
        if ($parent -eq $current) { break }
        $current = $parent
    }
}

function New-AOOSTARControllerInstallAcl([bool]$IsDirectory) {
    $security = if ($IsDirectory) {
        New-Object System.Security.AccessControl.DirectorySecurity
    } else {
        New-Object System.Security.AccessControl.FileSecurity
    }
    $security.SetAccessRuleProtection($true, $false)
    $security.SetOwner($script:AOOSTARAdministratorsSid)
    $inheritance = if ($IsDirectory) { 'ContainerInherit,ObjectInherit' } else { 'None' }
    $full = [System.Security.AccessControl.FileSystemRights]::FullControl
    $read = [System.Security.AccessControl.FileSystemRights]::ReadAndExecute
    $none = [System.Security.AccessControl.PropagationFlags]::None
    $allow = [System.Security.AccessControl.AccessControlType]::Allow
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        $script:AOOSTARSystemSid, $full, $inheritance, $none, $allow)))
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        $script:AOOSTARAdministratorsSid, $full, $inheritance, $none, $allow)))
    # UI 以普通用户启动，必须可读/可执行；绝不给 Users 任何写权限。
    $security.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
        $script:AOOSTARUsersSid, $read, $inheritance, $none, $allow)))
    return $security
}

function Set-AOOSTARControllerPrivilegedAcl([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('拒绝为重解析点设置 ACL: ' + $Path) }
    $security = New-AOOSTARControllerInstallAcl -IsDirectory ([bool]$item.PSIsContainer)
    if ($item.PSIsContainer) { [IO.Directory]::SetAccessControl($item.FullName, $security) }
    else { [IO.File]::SetAccessControl($item.FullName, $security) }
}

function Test-AOOSTARControllerPrivilegedAcl([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('ACL 复核拒绝重解析点: ' + $Path) }
    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
    if (-not $acl.AreAccessRulesProtected) { throw ('ACL 仍继承父目录权限: ' + $Path) }
    $owner = $acl.GetOwner([System.Security.Principal.SecurityIdentifier])
    if (-not (Test-AOOSTARControllerPrivilegedSid $owner)) { throw ('ACL 所有者不是特权主体: ' + $Path) }
    $rules = @($acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier]))
    if ($rules.Count -ne 3) { throw ('ACL 必须且只能包含 SYSTEM/Administrators/Users 三条规则: ' + $Path) }
    $inheritance = if ($item.PSIsContainer) {
        [int]([System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
              [System.Security.AccessControl.InheritanceFlags]::ObjectInherit)
    } else { 0 }
    $expected = @(
        @{ Sid = $script:AOOSTARSystemSid; Rights = [System.Security.AccessControl.FileSystemRights]::FullControl; AddSynchronize = $false },
        @{ Sid = $script:AOOSTARAdministratorsSid; Rights = [System.Security.AccessControl.FileSystemRights]::FullControl; AddSynchronize = $false },
        @{ Sid = $script:AOOSTARUsersSid; Rights = [System.Security.AccessControl.FileSystemRights]::ReadAndExecute; AddSynchronize = $true }
    )
    foreach ($want in $expected) {
        $matches = @($rules | Where-Object {
            $_.AccessControlType -eq [System.Security.AccessControl.AccessControlType]::Allow -and
            $_.IdentityReference.Value -eq $want.Sid.Value
        })
        if ($matches.Count -ne 1) { throw ('ACL 缺少或重复规则: ' + $want.Sid.Value + '；' + $Path) }
        $rule = $matches[0]
        $acceptableRights = [int]$want.Rights
        if ($want.AddSynchronize) {
            $acceptableRights = $acceptableRights -bor [int][System.Security.AccessControl.FileSystemRights]::Synchronize
        }
        if ([int]$rule.FileSystemRights -ne $acceptableRights -or
            [int]$rule.InheritanceFlags -ne $inheritance -or
            [int]$rule.PropagationFlags -ne 0) {
            throw ('ACL 权限不符: ' + $want.Sid.Value + '；' + $Path)
        }
    }
}

function Initialize-AOOSTARControllerInstallRoot([string]$Root) {
    $rootExisted = Test-Path -LiteralPath $Root
    # 首装快照之后才出现的目录不是我们的产物；拒绝接管，防止可写父目录抢先放入伪 AOOSTARController 树。
    if ($rootExisted -and -not $script:installRootExistedAtSnapshot) {
        throw ('安装根在快照后被其他进程创建，拒绝接管: ' + $Root)
    }
    if ($rootExisted) {
        $rootItem = Get-Item -LiteralPath $Root -Force -ErrorAction Stop
        if (-not $rootItem.PSIsContainer) { throw ('安装根不是目录: ' + $Root) }
        Set-AOOSTARControllerPrivilegedAcl -Path $Root
    } else {
        # 在创建时带上受保护 DACL，避免“先按用户可写继承创建、稍后再收紧”的窗口。
        $security = New-AOOSTARControllerInstallAcl -IsDirectory $true
        [IO.Directory]::CreateDirectory($Root, $security) | Out-Null
        if (-not $script:installRootExistedAtSnapshot -and @(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop).Count -gt 0) {
            throw ('新建安装根中出现非本安装器文件，拒绝继续: ' + $Root)
        }
        Set-AOOSTARControllerPrivilegedAcl -Path $Root
    }
    Test-AOOSTARControllerPrivilegedAcl -Path $Root
}

function Protect-AOOSTARControllerInstallTree([string]$Root, [string[]]$ServiceDirectories) {
    $fullRoot = Normalize-AOOSTARControllerFullPath $Root
    if (-not (Test-Path -LiteralPath $fullRoot -PathType Container)) { throw ('安装根不存在: ' + $fullRoot) }
    $entries = New-Object 'System.Collections.Generic.List[object]'
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $rootItem = Get-Item -LiteralPath $fullRoot -Force -ErrorAction Stop
    if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('安装根是重解析点: ' + $fullRoot) }
    $entries.Add($rootItem)
    $pending.Push($fullRoot)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        foreach ($child in @(Get-ChildItem -LiteralPath $dir -Force -ErrorAction Stop)) {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('安装树包含重解析点: ' + $child.FullName) }
            $entries.Add($child)
            if ($child.PSIsContainer) { $pending.Push($child.FullName) }
        }
    }
    $known = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $entries) { [void]$known.Add($entry.FullName) }
    foreach ($serviceDir in $ServiceDirectories) {
        $serviceFull = Normalize-AOOSTARControllerFullPath $serviceDir
        if (-not (Test-AOOSTARControllerPathWithin $serviceFull $fullRoot) -or -not $known.Contains($serviceFull)) {
            throw ('服务可执行目录不在受保护的安装树内: ' + $serviceDir)
        }
    }
    # 根先收紧，再显式处理每个子项；最后逐项回读，Set-Acl 成功但权限被策略改写也必须失败。
    foreach ($entry in $entries) { Set-AOOSTARControllerPrivilegedAcl -Path $entry.FullName }
    foreach ($entry in $entries) { Test-AOOSTARControllerPrivilegedAcl -Path $entry.FullName }
    T 'install-acl' ('verified entries=' + $entries.Count + ' Users=ReadAndExecute SYSTEM+Administrators=FullControl')
}

# ---------- LocalSystem 运行时与镜像哈希硬门禁 ----------
# framework 服务的 SCM 映像虽是受保护的 AOOSTARController dll，真正执行的 dotnet.exe、hostfxr.dll 及
# shared/framework 文件仍可能在安装树外。-DotnetRoot 不能成为绕过安装树 ACL 的后门：
# 外部运行时必须已有受保护父链，且运行时整棵树逐项通过同一套 ACL 回读，否则直接拒绝。
function Assert-AOOSTARControllerTrustedServiceRuntime([string]$Root) {
    $fullRoot = Normalize-AOOSTARControllerFullPath $Root
    Assert-AOOSTARControllerTrustedInstallLocation -Root $fullRoot
    if (-not (Test-Path -LiteralPath $fullRoot -PathType Container)) { throw ('服务运行时目录不存在: ' + $fullRoot) }

    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $entries = New-Object 'System.Collections.Generic.List[object]'
    $hostFxrs = New-Object 'System.Collections.Generic.List[string]'
    $pending.Push($fullRoot)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        $dirItem = Get-Item -LiteralPath $dir -Force -ErrorAction Stop
        if ($dirItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('服务运行时包含重解析目录: ' + $dir) }
        $entries.Add($dirItem)
        foreach ($child in @(Get-ChildItem -LiteralPath $dir -Force -ErrorAction Stop)) {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('服务运行时包含重解析项: ' + $child.FullName) }
            $entries.Add($child)
            if ($child.PSIsContainer) { $pending.Push($child.FullName) }
            elseif ($child.Name.Equals('hostfxr.dll', [StringComparison]::OrdinalIgnoreCase)) { $hostFxrs.Add($child.FullName) }
        }
    }
    foreach ($entry in $entries) { Test-AOOSTARControllerPrivilegedAcl -Path $entry.FullName }

    $dotnet = Join-Path $fullRoot 'dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw ('服务运行时缺少 dotnet.exe: ' + $dotnet) }
    if ($hostFxrs.Count -eq 0) { throw ('服务运行时缺少 hostfxr.dll: ' + $fullRoot) }

    # 把实际会被 SCM 加载的运行时映像哈希一起纳入创建服务前的复核基线。
    $hashes = [System.Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($image in @($dotnet) + @($hostFxrs)) {
        $hashes[$image] = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    Say ('service-runtime-acl verified entries=' + $entries.Count + ' hostfxr=' + $hostFxrs.Count + ' root=' + $fullRoot)
    return $hashes
}

function Assert-AOOSTARControllerServiceImageHashes($ExpectedHashes) {
    foreach ($image in $ExpectedHashes.Keys) {
        if (-not (Test-Path -LiteralPath $image -PathType Leaf)) { throw ('服务映像缺失: ' + $image) }
        $item = Get-Item -LiteralPath $image -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('服务映像不可为重解析点: ' + $image) }
        $actual = (Get-FileHash -LiteralPath $image -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne [string]$ExpectedHashes[$image]) {
            throw ('ACL 门禁后服务映像哈希不符: ' + $image)
        }
    }
    Say ('service-image-hashes verified=' + $ExpectedHashes.Count)
}

# ---------- 快捷方式字节备份与原子回滚 ----------
# 备份放在 ProgramData 直下的本次会话唯一目录：父链 ProgramData 受信任，普通用户不能删除
# 他人的子目录；目录创建时即带受保护 ACL。绝不能放 InstallRoot——回滚删根会销毁唯一备份。
function Backup-AOOSTARControllerShortcut([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (Test-Path -LiteralPath $full) {
        $item = Get-Item -LiteralPath $full -Force -ErrorAction Stop
        if ($item.PSIsContainer) { throw ('快捷方式位置是目录: ' + $full) }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('拒绝覆盖重解析快捷方式: ' + $full) }
    }
    if (-not $script:shortcutSessionDir) {
        $programData = [Environment]::GetFolderPath('CommonApplicationData')
        if ([string]::IsNullOrWhiteSpace($programData)) { throw ('找不到 ProgramData，拒绝创建快捷方式备份: ' + $env:ProgramData) }
        # 唯一目录直接挂在 ProgramData 下，不经过可能被授予 Users:Modify 的 DataRoot\AOOSTARController。
        $script:shortcutSessionDir = Join-Path $programData (
            '.AOOSTARController-ShortcutBackup-' + $PID + '-' + [guid]::NewGuid().ToString('N'))
        Assert-AOOSTARControllerTrustedInstallLocation -Root $script:shortcutSessionDir -AllowProgramDataDefaultUsersWrite
        if (Test-Path -LiteralPath $script:shortcutSessionDir) { throw ('快捷方式备份目录名冲突: ' + $script:shortcutSessionDir) }
        $sessionAcl = New-AOOSTARControllerInstallAcl -IsDirectory $true
        [IO.Directory]::CreateDirectory($script:shortcutSessionDir, $sessionAcl) | Out-Null
        Set-AOOSTARControllerPrivilegedAcl -Path $script:shortcutSessionDir
        Test-AOOSTARControllerPrivilegedAcl -Path $script:shortcutSessionDir
        Assert-AOOSTARControllerTrustedInstallLocation -Root $script:shortcutSessionDir -AllowProgramDataDefaultUsersWrite
    }
    $result = [pscustomobject]@{
        Path = $full; Backup = ''; Existed = $false; Sha256 = ''; NewSha256 = ''
    }
    if (Test-Path -LiteralPath $full) {
        $result.Existed = $true
        $result.Backup = Join-Path $script:shortcutSessionDir ('shortcut-' + $script:shortcutBackupSeq + '.bin')
        $script:shortcutBackupSeq++
        [IO.File]::Copy($full, $result.Backup, $false)
        Set-AOOSTARControllerPrivilegedAcl -Path $result.Backup
        Test-AOOSTARControllerPrivilegedAcl -Path $result.Backup
        $result.Sha256 = (Get-FileHash -LiteralPath $result.Backup -Algorithm SHA256).Hash
        if ($result.Sha256 -ne (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash) {
            throw ('快捷方式备份哈希不一致: ' + $full)
        }
    }
    T 'shortcut-backup' ($full + ' existed=' + $result.Existed)
    return $result
}

function Restore-AOOSTARControllerShortcut($Backup) {
    $target = [IO.Path]::GetFullPath([string]$Backup.Path)
    # 回滚新写的链接；只有装前不存在原链接时才以“删掉新链接”作为回滚结果。
    if (Test-Path -LiteralPath $target) {
        $item = Get-Item -LiteralPath $target -Force -ErrorAction Stop
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('回滚拒绝重解析快捷方式: ' + $target) }
        if (-not [bool]$Backup.Existed) {
            [IO.File]::Delete($target)
        }
    }
    if (-not [bool]$Backup.Existed) { return }
    if ([string]::IsNullOrWhiteSpace([string]$Backup.Backup) -or -not (Test-Path -LiteralPath ([string]$Backup.Backup))) {
        throw ('原快捷方式备份丢失，拒绝猜测回滚: ' + $target)
    }
    $hash = (Get-FileHash -LiteralPath ([string]$Backup.Backup) -Algorithm SHA256).Hash
    if ($hash -ne [string]$Backup.Sha256) { throw ('原快捷方式备份已被改写，保留现场: ' + $target) }

    $parent = [IO.Path]::GetDirectoryName($target)
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) { throw ('快捷方式父目录不存在: ' + $parent) }
    $staged = Join-Path $parent ('.AOOSTARController-rollback-' + [guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::Copy([string]$Backup.Backup, $staged, $false)
        # PowerShell converts $null to an empty backup path for the string overload.
        if (Test-Path -LiteralPath $target) { [IO.File]::Replace($staged, $target, [NullString]::Value) }
        else { [IO.File]::Move($staged, $target) }
    } finally {
        if (Test-Path -LiteralPath $staged) { [IO.File]::Delete($staged) }
    }
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) {
        throw ('快捷方式回滚哈希不一致: ' + $target)
    }
}

function New-AOOSTARControllerShortcutRollback($Backup) {
    $json = ConvertTo-Json -InputObject $Backup -Compress
    return "Restore-AOOSTARControllerShortcut -Backup (ConvertFrom-Json '" + $json.Replace("'", "''") + "')"
}

function Clear-AOOSTARControllerShortcutBackups {
    if ($script:shortcutSessionDir -and (Test-Path -LiteralPath $script:shortcutSessionDir)) {
        try { Remove-Item -LiteralPath $script:shortcutSessionDir -Recurse -Force -ErrorAction Stop }
        catch { T 'shortcut-backup-cleanup' ('failed（备份已保留供人工检查）: ' + $_.Exception.Message) }
    }
}

# ---------- 前置 ----------
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
T 'admin' $isAdmin
if (-not $isAdmin -and -not $WhatIf) { Fail 'admin-required' '需要管理员权限（请右键"以管理员身份运行"或使用 install.cmd）' }

# 全新机器预检：在创建目录、服务或写注册表之前拒绝不支持的平台与空间不足。
# Windows 11 从 build 22000 开始；win-x64 包不能靠"进程是 64 位"放行 ARM64 模拟宿主。
$cpuArchitecture = [string]$env:PROCESSOR_ARCHITECTURE
if ($env:PROCESSOR_ARCHITEW6432) { $cpuArchitecture = [string]$env:PROCESSOR_ARCHITEW6432 }
T 'platform-os' ([Environment]::OSVersion.VersionString + ' architecture=' + $cpuArchitecture)
if ($cpuArchitecture -ne 'AMD64') {
    Fail 'platform-architecture' ('本版本仅支持 AMD64 / x64 Windows。当前架构：' + $cpuArchitecture + '。请使用 x64 版本，不要在 ARM64 上强制安装。')
}
$currentBuild = 0
try { $currentBuild = [int](Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').CurrentBuildNumber } catch { $currentBuild = 0 }
T 'platform-build' $currentBuild
if ($currentBuild -lt 22000) {
    Fail 'platform-windows' ('本版本要求 Windows 11（build 22000 或更高）。当前 build：' + $currentBuild + '。请先升级系统。')
}
foreach ($spaceTarget in @(@('安装盘', $InstallRoot), @('数据盘', $DataRoot))) {
    try {
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot([IO.Path]::GetFullPath($spaceTarget[1])))
        $free = $drive.AvailableFreeSpace
        T ('disk-' + $spaceTarget[0]) ($free.ToString() + ' bytes')
        if ($free -lt 2GB) {
            Fail 'disk-space' ($spaceTarget[0] + '剩余空间不足 2 GB（当前 ' + [math]::Round($free / 1GB, 2) + ' GB）。请清理空间后重试。')
        }
    } catch {
        Fail 'disk-space-unknown' ('无法确认' + $spaceTarget[0] + '可用空间：' + $_.Exception.Message)
    }
}

# ---------- 单实例锁 ----------
# 锁名**不带**安装路径：服务名、卸载键、SOFTWARE\AOOSTARController\Trust、开始菜单快捷方式都是全机唯一的，
# 两个不同安装路径同时装会互相删建同一组服务（2026-11-05 体检：并发安装导致文件占用、安装失败）。
# 为什么用 $script: 持有：局部变量出作用域后会被 GC 终结器关闭句柄并静默释放锁，
# 锁形同虚设；必须活到脚本结束并显式释放。
$script:installMutex = $null
try {
    $script:installMutex = [System.Threading.Mutex]::new($false, 'Global\AOOSTARController-Install')
} catch {
    # PowerShell 把 .NET 构造/方法调用统一包成 MethodInvocationException，按类型 catch 绑不上，
    # 必须取 InnerException 判型（::new() 与 New-Object 都一样被包）。
    $ex = if ($_.Exception.InnerException) { $_.Exception.InnerException } else { $_.Exception }
    if ($ex -is [System.UnauthorizedAccessException]) {
        T 'install-lock' 'global-denied -> Local fallback（覆盖面仅本会话，可能绕过其他会话的 Global 锁）'
        $script:installMutex = [System.Threading.Mutex]::new($false, 'Local\AOOSTARController-Install')
    } else { throw }
}
$gotLock = $false
try { $gotLock = $script:installMutex.WaitOne(0) }
catch [System.Threading.AbandonedMutexException] { $gotLock = $true }   # 上一实例被强杀，锁已归本进程
if ($gotLock) {
    T 'install-lock' 'acquired'
} elseif ($WhatIf) {
    T 'install-lock' 'busy（WhatIf 继续演练，不阻断）'
} else {
    Fail 'already-running' '另一个 AOOSTARController 安装程序正在运行（同一台机器）。请等待它结束后重试。'
}

# 早失败：SourceDir 里带引号字符时，后面每一次 Test-Path 都会抛"路径中具有非法字符"，
# 报错点离真相很远（2026-11-02：install.cmd 的 %~dp0 尾反斜杠转义引号，崩在下面的 Test-Path）。
# 这里把它变成一句能读懂的话。
if ($SourceDir.IndexOfAny([char[]]@('"', '<', '>', '|')) -ge 0) {
    Fail 'source-invalid' ('-SourceDir 含非法字符（值: ' + $SourceDir + '）。常见原因：从 cmd 传参时目录带尾反斜杠，使 \" 转义了引号。请从解压后的目录运行 install.cmd，或传不带尾斜杠的绝对路径')
}

# The client path is independent of the protected service path. Never grant an
# elevated service a binary path under a user-writable ancestor.
function Test-AOOSTARClientLink([string]$Path, [string]$Target) {
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    return ($item.LinkType -eq 'Junction' -and @($item.Target).Count -eq 1 -and
        [string]::Equals([string]@($item.Target)[0], $Target, [StringComparison]::OrdinalIgnoreCase))
}
function Get-AOOSTARProtectedRoot([string]$Path) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try {
        $id = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($Path.ToUpperInvariant()))).Replace('-', '').Substring(0,16)
    } finally { $hash.Dispose() }
    return Join-Path ([IO.Path]::GetPathRoot($Path)) ('AOOSTARController.Core-' + $id)
}
function Remove-AOOSTARClientLink([string]$Path, [string]$Target) {
    if ($Path -and $Target -and (Test-AOOSTARClientLink $Path $Target)) {
        [IO.Directory]::Delete($Path, $false)
    }
}
function Publish-AOOSTARClientLink([string]$Path, [string]$Target) {
    if (Test-AOOSTARClientLink $Path $Target) { return }
    $wasEmpty = [IO.Directory]::Exists($Path)
    if ($wasEmpty) { [IO.Directory]::Delete($Path, $false) }
    try {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
        [void](New-Item -ItemType Junction -Path $Path -Target $Target -ErrorAction Stop)
        if (-not (Test-AOOSTARClientLink $Path $Target)) { throw 'Client link verification failed' }
    } catch {
        Remove-AOOSTARClientLink $Path $Target
        if ($wasEmpty) { [void][IO.Directory]::CreateDirectory($Path) }
        throw
    }
}

$clientLocation = $null
$previousLocation = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController' -ErrorAction SilentlyContinue
try { Assert-AOOSTARControllerTrustedInstallLocation -Root $InstallRoot }
catch {
    try {
        Assert-AOOSTARControllerTrustedInstallLocation -Root $InstallRoot -ClientLocation
        $clientLocation = Normalize-AOOSTARControllerFullPath $InstallRoot
        $protectedRoot = Get-AOOSTARProtectedRoot $clientLocation
        Assert-AOOSTARControllerTrustedInstallLocation -Root $protectedRoot
        if ((Test-AOOSTARControllerPathWithin $clientLocation $protectedRoot) -or
            (Test-AOOSTARControllerPathWithin $protectedRoot $clientLocation) -or
            (Test-AOOSTARControllerPathWithin $protectedRoot $DataRoot) -or
            (Test-AOOSTARControllerPathWithin $DataRoot $protectedRoot)) { throw 'Directory collision' }
        if (Test-Path -LiteralPath $clientLocation) {
            if (-not (Test-AOOSTARClientLink $clientLocation $protectedRoot)) {
                $item = Get-Item -LiteralPath $clientLocation -Force -ErrorAction Stop
                if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    @(Get-ChildItem -LiteralPath $clientLocation -Force -ErrorAction Stop).Count) { throw 'Client location occupied' }
            }
        }
        $InstallRoot = $protectedRoot
        Say ('Client location ' + $clientLocation + ' -> ' + $InstallRoot)
    } catch { Fail 'root-occupied' ('不安全或不受信任的安装位置: ' + $_.Exception.Message) }
}

$manifestPath = Join-Path $SourceDir 'manifest.json'
T 'source' ($SourceDir + ' manifest=' + (Test-Path $manifestPath))
if (-not (Test-Path $manifestPath)) { Fail 'bad-manifest' '缺少 manifest.json（请用 Build-Community.ps1 产出的目录）' }
$manifest = Get-Content $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json
T 'build' ($manifest.head + ' mode=' + $manifest.mode + ' built=' + $manifest.builtAt)

if ($manifest.mode -eq 'selfcontained') {
    $requiredPayload = @(
        'app\agent\AOOSTARController.AgentService.exe', 'app\agent\AOOSTARController.PowerGate.exe',
        'app\agent\vcruntime140.dll', 'app\agent\vcruntime140_1.dll',
        'app\guardian\AOOSTARController.Guardian.exe',
        'app\guardian\vcruntime140.dll', 'app\guardian\vcruntime140_1.dll',
        'app\displaywatchdog\AOOSTARController.DisplayWatchdog.exe',
        'app\ui\AOOSTARController.Desktop.exe', 'app\ui\AOOSTARController.UI.exe.sha256.p7s',
        'LICENSE', 'THIRD-PARTY-NOTICES.md', 'licenses\bibibobo-MIT.txt',
        'app\agent\LibreHardwareMonitorLib.dll', 'PawnIO_setup.exe', 'PawnIO_setup.sha256',
        'app\ui\AOOSTARController.UI.exe', 'app\ui\coreclr.dll', 'app\ui\hostfxr.dll',
        'app\ui\PresentationCore.dll', 'app\ui\PresentationFramework.dll',
        'app\ui\wpfgfx_cor3.dll', 'app\ui\D3DCompiler_47_cor3.dll',
        'app\ui\vcruntime140.dll', 'app\ui\vcruntime140_1.dll')
    $missingPayload = @($requiredPayload | Where-Object { -not (Test-Path -LiteralPath (Join-Path $SourceDir $_)) })
    T 'selfcontained-payload' ($requiredPayload.Count - $missingPayload.Count).ToString() + '/' + $requiredPayload.Count
    if ($missingPayload.Count -gt 0 -and -not $WhatIf) {
        Fail 'package-incomplete' ('自包含安装包缺少必要运行时/组件：' + ($missingPayload -join '; ') + '。请重新下载完整安装包。')
    }
}

# 版本：α 规则（2026-11-04）下 manifest.packageVersion 是 V0.01 这种展示号，
# 而注册表 DisplayVersion 必须是不带 V 的数字版本（V0.01 一旦被 [version] 解析或将来转 MSI 会炸），
# 所以两个字段分开取：DisplayName 用展示号，DisplayVersion 用 packageVersionNumeric。
$head7 = if ($manifest.head -and $manifest.head.Length -ge 7) { $manifest.head.Substring(0, 7) } else { 'unknown' }
$builtStamp = 'unknown'
try { $builtStamp = ([datetime]$manifest.builtAt).ToString('yyyyMMdd.HHmm') } catch { $builtStamp = [string]$manifest.builtAt }
# 缺 packageVersionNumeric 时不要回退到 packageVersion——那正是带 V 的展示号，
# 写进 DisplayVersion 会被 [version] 解析失败（注释里说过会炸）。
# 也不能再写 0.0.0.<stamp>：五段号比"看起来像版本"更糟——它能被某些解析器接受，
# 却与任何真实版本都不可比，下一轮升级判定就得到"我不知道"却以为知道（N7 的病灶）。
# 统一的"未知"表示是 0.0.0.0 + 卸载键 VersionUnknown=1。
$packageVersionUnknown = ($manifest.versionUnknown -eq $true) -or (-not $manifest.packageVersionNumeric)
$displayVersion = if ($manifest.packageVersionNumeric) { [string]$manifest.packageVersionNumeric }
                  else { '0.0.0.0' }
$versionLabel = if ($manifest.packageVersion) { [string]$manifest.packageVersion } else { $head7 + '.' + $builtStamp }
$version = $displayVersion
T 'versionLabel' $versionLabel
T 'version' ($version + ' (head7=' + $head7 + ' unknown=' + $packageVersionUnknown + ')')

# ---------- 升级判定（与 Setup 的 UpgradePlan 同口径，双保险） ----------
# 为什么安装器自己再判一次：Setup 是唯一的正常入口，但 install.cmd 可以被直接调用
# （运维脚本、旧快捷方式、静默部署）。降级覆盖会用旧程序读新结构的数据——必须在真正
# 动文件之前拦住，而不是指望调用方守规矩。
$prevKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController'
$prevVersionRaw = ''
$prevRootRaw = ''
$prevVersionUnknown = $false
if (Test-Path -LiteralPath $prevKey) {
    $prevProps = Get-ItemProperty -LiteralPath $prevKey -ErrorAction SilentlyContinue
    $prevVersionRaw = [string]$prevProps.DisplayVersion
    $prevRootRaw = [string]$prevProps.InstallLocation
    # DWORD VersionUnknown：安装时写下的"当时就不知道版本"。旧版本卸载键没有这个值 → 按 0。
    if ($null -ne $prevProps.VersionUnknown -and [int]$prevProps.VersionUnknown -ne 0) { $prevVersionUnknown = $true }
}
$prevUsable = $false
$prevRootFull = ''
if ($prevRootRaw) {
    try {
        $prevRootFull = [IO.Path]::GetFullPath($prevRootRaw.TrimEnd('\', '/'))
        $prevUsable = Test-Path -LiteralPath (Join-Path $prevRootFull 'config\manifest.json')
    } catch { $prevUsable = $false }
}

# Both channels use the same service names. Never replace another channel in place.
if (Test-Path -LiteralPath $prevKey) {
    if (-not $prevUsable -or ([IO.File]::ReadAllText((Join-Path $prevRootFull 'config\manifest.json')) | ConvertFrom-Json).channel -ne 'community') {
        Fail 'root-occupied' '请先卸载已有的其他版本，再安装社区版。'
    }
}

$plan = Get-AOOSTARControllerVersionState -InstalledUsable $prevUsable -InstalledVersion $prevVersionRaw `
    -InstalledVersionUnknown $prevVersionUnknown -PackageVersion $version `
    -PackageVersionUnknown $packageVersionUnknown -Force ([bool]$ForceVersionUnknown)
$installMode = $plan.Kind
# 注意：这里刻意不写裸 " root=" —— 完成页的 ParseRoot 以 " root=" 为记号、以 " files=" 为结束边界，
# 这一行若带 root= 会被当成"安装器报告的位置"，与后续行拼成一段跨行文本（370 实测误报位置不一致）。
# installRoot= 里虽然含 "Root="，但前面是字母而不是空格，不会命中那条判据。
T 'upgrade-plan' ('mode=' + $installMode + ' from=' + $(if ($prevVersionRaw) { $prevVersionRaw } else { '-' }) +
    ' to=' + $version + ' installRoot=' + $InstallRoot + ' previousRoot=' + $(if ($prevRootRaw) { $prevRootRaw } else { '-' }) +
    ' note=' + $(if ($plan.Note) { $plan.Note } else { '-' }))

# 版本闸：不可比较时不装（除显式 force）。降级覆盖会用旧程序读新结构的数据，
# "不知道谁更新"必须按"不能装"处理——这一条与 Setup 的 UpgradePlan 完全同源。
if (-not $plan.CanInstall) {
    if ($installMode -eq 'downgrade-blocked') {
        Fail 'downgrade-blocked' ('检测到已安装更高版本 ' + $prevVersionRaw + '（' + $prevRootFull + '），拒绝降级。如需降级请先卸载。')
    }
    if ($installMode -eq 'version-unknown-installed') {
        Fail 'version-unknown' ('无法判定已安装版本（DisplayVersion=' + $prevVersionRaw + '，' + $prevRootFull + '）。' +
            '为防止覆盖更高版本，请先卸载再安装；确认无误可用 -ForceVersionUnknown 强制安装。')
    }
    Fail 'version-unknown' ('安装包缺少可比较的数字版本（packageVersionNumeric=' + $version + '）。' +
        '请使用正式发布的安装包；确认无误可用 -ForceVersionUnknown 强制安装。')
}

# ---------- 目标根守卫（2026-11-13 审核 P0-2） ----------
# 回滚在"首次安装失败"时会 Remove-Item -Recurse 整个目标根。若用户把安装位置选成一个已存在、
# 非空、又不是 AOOSTARController 安装的目录（例如 D://Apps），一次失败就会把与 AOOSTARController 无关的文件全删光。
# 卸载器一直有 Get-UnsafeDeleteReason，安装器此前一条都没有。
$script:rootExistedBeforeInstall = Test-Path -LiteralPath $InstallRoot
$script:rootWasEmpty = $false
if ($script:rootExistedBeforeInstall) {
    $script:rootWasEmpty = (@(Get-ChildItem -LiteralPath $InstallRoot -Force -ErrorAction SilentlyContinue).Count -eq 0)
}
# 判据不能只看文件名：Node/Electron 应用也常带 manifest.json。AOOSTARController 的清单必有 "head" 字段。
$script:isGflipRoot = $false
# 2026-12-03：新布局 config\manifest.json 优先，旧根回退。
$existingManifest = Join-Path $InstallRoot 'config\manifest.json'
if (-not (Test-Path -LiteralPath $existingManifest)) { $existingManifest = Join-Path $InstallRoot 'manifest.json' }
if (Test-Path -LiteralPath $existingManifest) {
    if (([IO.File]::ReadAllText($existingManifest) | ConvertFrom-Json).channel -ne 'community') {
        Fail 'root-occupied' '请先卸载已有的其他版本，再安装社区版。'
    }
    try {
        $rawManifest = [IO.File]::ReadAllText($existingManifest)
        $script:isGflipRoot = ($rawManifest -match '"head"\s*:')
    } catch { $script:isGflipRoot = $false }
}
$script:rootSafeToDelete = (-not $script:rootExistedBeforeInstall) -or $script:rootWasEmpty -or $script:isGflipRoot

if ($script:rootExistedBeforeInstall -and -not $script:rootWasEmpty -and -not $script:isGflipRoot) {
    Fail 'root-occupied' ('安装位置已存在且不是 AOOSTARController 安装（缺少 manifest.json）：' + $InstallRoot +
          '。为免覆盖或删除其中内容，安装已中止；请换一个空目录，或先手工清理该目录。')
}

# 数据基线：升级前后各测一次，证明"用户数据没被碰"。
# 判据在 tools/lib/dataroot.ps1（纯函数，Tools 用例 dot-source 同一份）：子目录清单 + 关键文件
# 存在性 + 注册表键存在性；只判"减少"、不判内容——升级期间服务会正常追加审计、刷新心跳与日志卷。
# 旧实现只数 files/bytes 且只判"before 有 → after 无"：子目录被清空、power-write.pending 消失、
# 卸载键被整键删掉，全都会报成 preserved（2026-11-13 复核 N20）。
$dataRootLib = Join-Path $PSScriptRoot 'lib\dataroot.ps1'
if (-not (Test-Path -LiteralPath $dataRootLib)) {
    Fail 'package-incomplete' ('缺少数据保留判定库 lib\dataroot.ps1（包不完整）：' + $dataRootLib)
}
. $dataRootLib

$dataBefore = Get-AOOSTARControllerDataRootSnapshot -Root $DataRoot
T 'preserve-data' ('before ' + (Format-AOOSTARControllerDataRootSnapshot $dataBefore))

# 私有运行时（framework 模式必需）
$resolvedDotnet = $DotnetRoot
if (-not $resolvedDotnet) { $resolvedDotnet = Join-Path $InstallRoot 'runtime' }
$dotnetExe = Join-Path $resolvedDotnet 'dotnet.exe'
$isFramework = ($manifest.mode -eq 'framework')
$script:serviceRuntimeBaselineHashes = $null
if ($isFramework) {
    T 'dotnet-exe' (Test-Path $dotnetExe)
    if (-not (Test-Path $dotnetExe) -and -not $WhatIf) { Fail 'runtime-missing' ('私有运行时缺失: ' + $dotnetExe + '（先部署 runtime 或用 selfcontained 包）') }
    # 显式位于安装树外的运行时必须在快照/复制前拒绝；默认 InstallRoot\runtime 由安装树 ACL 保护。
    if (-not $WhatIf -and $DotnetRoot -and -not (Test-AOOSTARControllerPathWithin -Path $resolvedDotnet -Root $InstallRoot)) {
        # 抛给既有 trap，以冻结的 unhandled 码回滚；不新增 Fail 调用点/失败码。
        $script:serviceRuntimeBaselineHashes = Assert-AOOSTARControllerTrustedServiceRuntime -Root $resolvedDotnet
    }
}

# 370：即使拿到管理员令牌，系统也可能拒绝启动 sc.exe / reg.exe。
# 服务切换和回滚都依赖这些命令。只读探测必须早于驱动安装、快照、旧进程退出与文件覆盖。
# BEGIN INSTALL TOOL PREFLIGHT
if (-not $WhatIf) {
    foreach ($toolName in @('sc.exe', 'reg.exe', 'WScript.Shell')) {
        try {
            if ($toolName -eq 'WScript.Shell') {
                # 开始菜单是必装入口。这里只激活同一组件，不创建或写入任何快捷方式。
                $probeShell = New-Object -ComObject WScript.Shell -ErrorAction Stop
                if ($null -eq $probeShell) { throw 'Shortcut component unavailable' }
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($probeShell)
                continue
            }
            $tool = Get-Command -Name $toolName -ErrorAction Stop
            $expectedTool = Join-Path ([Environment]::SystemDirectory) $toolName
            if ($tool.CommandType -ne 'Application' -or $tool.Path -ne $expectedTool) {
                throw 'Unexpected system tool path'
            }
            if ($toolName -eq 'sc.exe') {
                & $tool.Path query EventLog 2>&1 | Out-Null
            } else {
                & $tool.Path query 'HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion' /v CurrentBuildNumber 2>&1 | Out-Null
            }
            if ($LASTEXITCODE -ne 0) { throw ('exit=' + $LASTEXITCODE) }
        } catch {
            Fail 'system-tool-unavailable' ('系统工具只读检查失败：' + $toolName + ' / ' + $_.Exception.Message) @{ tool = $toolName }
        }
    }
}
# END INSTALL TOOL PREFLIGHT

# 驱动闸：PawnIO 必须就绪（服务 Running + 驱动文件 + PawnIOLib）。
# 自 2026-11-25 起按产品决策**随包内置**官方签名安装包：缺就静默装，装不上才失败，
# 用户不需要先去官网下载（GPL-2.0 再分发已在 THIRD-PARTY-NOTICES 登记）。
#
# 驱动路径不能写死 System32\drivers：PawnIO 2.x 通过 INF 装进 DriverStore，
# 服务 ImagePath 形如 \SystemRoot\System32\DriverStore\FileRepository\pawnio.inf_amd64_xxx\PawnIO.sys。
# 2026-11-25 在 204 实测：驱动 STATE=4 RUNNING，但 System32\drivers 下没有文件，
# 写死路径会把"已正确安装"误判成 pawnio-missing，用户无从修复。
function Resolve-AOOSTARControllerPawnIoDriver {
    param([string]$ImagePath)
    $fallback = Join-Path $env:SystemRoot 'System32\drivers\PawnIO.sys'
    if (-not $PSBoundParameters.ContainsKey('ImagePath')) {
        try {
            $ImagePath = [string](Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\PawnIO' -Name ImagePath -ErrorAction Stop).ImagePath
        }
        catch { return $fallback }
    }
    if ([string]::IsNullOrWhiteSpace($ImagePath)) { return $fallback }

    # 旧版 PawnIO 的服务路径可为 \??\C:\Program Files\PawnIO\PawnIO.sys。
    # 在检查文件和验签前转换为同一个本地路径，显式注册的路径缺失时不能改验其他副本。
    $image = $ImagePath.Trim().Trim('"')
    if ($image.StartsWith('\??\') -or $image.StartsWith('\\?\')) {
        $image = $image.Substring(4)
    }
    if ($image -match '^(?:\\SystemRoot|%SystemRoot%)\\(.+)$') {
        $image = $env:SystemRoot + '\' + $Matches[1]
    }
    elseif ($image -match '^System32\\') {
        $image = $env:SystemRoot + '\' + $image
    }
    if ($image -notmatch '^[a-z]:\\') { return '' }
    return $image
}

function Get-AOOSTARControllerPawnIoState {
    $svc = Get-Service PawnIO -ErrorAction SilentlyContinue
    $drv = Resolve-AOOSTARControllerPawnIoDriver
    $lib = [string]$env:PAWNIO_LIB_PATH
    if ([string]::IsNullOrWhiteSpace($lib)) { $lib = Join-Path $env:ProgramFiles 'PawnIO\PawnIOLib.dll' }
    [pscustomobject]@{
        Service       = $svc
        ServiceStatus = $(if ($svc) { $svc.Status } else { 'absent' })
        Driver        = $drv
        Library       = $lib
        Ready         = [bool]($svc -and $svc.Status -eq 'Running' -and
                               ([IO.File]::Exists($drv)) -and ([IO.File]::Exists($lib)))
    }
}

function Write-AOOSTARControllerPawnIoState {
    param($State)
    T 'pawnio' $State.ServiceStatus
    T 'pawnio-driver' ($(if ([IO.File]::Exists($State.Driver)) { 'present' } else { 'missing' }) + ' ' + $State.Driver)
    T 'pawnio-lib' ($(if ([IO.File]::Exists($State.Library)) { 'present' } else { 'missing' }) + ' ' + $State.Library)
}

$pawnioState = Get-AOOSTARControllerPawnIoState
Write-AOOSTARControllerPawnIoState $pawnioState

if (-not $WhatIf -and -not $pawnioState.Ready) {
    $pawnioSetup = Join-Path $PSScriptRoot 'PawnIO_setup.exe'
    if (Test-Path -LiteralPath $pawnioSetup) {
        Say ''
        Say '### PawnIO 未就绪：使用安装包内置的官方签名版本静默安装（-install -silent）'
        T 'pawnio-install' $pawnioSetup
        try { Assert-PawnIoSetup $pawnioSetup }
        catch { Fail 'package-incomplete' ('PawnIO verification failed. ' + $_.Exception.Message) }
        $setupSig = Get-AuthenticodeSignature -LiteralPath $pawnioSetup
        T 'pawnio-setup-signature' ($setupSig.Status.ToString() + ' / ' + $(if ($setupSig.SignerCertificate) { $setupSig.SignerCertificate.Subject } else { 'no-signer' }))
        $pawnioProc = Start-Process -FilePath $pawnioSetup -ArgumentList @('-install', '-silent') -WindowStyle Hidden -PassThru -ErrorAction SilentlyContinue
        if ($pawnioProc) {
            if ($pawnioProc.WaitForExit(180000)) { T 'pawnio-install-exit' $pawnioProc.ExitCode }
            else { T 'pawnio-install-exit' 'timeout-180s' }
        }
        else {
            T 'pawnio-install-exit' 'launch-failed'
        }
        Start-Sleep -Seconds 3
        $svcAfter = Get-Service PawnIO -ErrorAction SilentlyContinue
        if ($svcAfter -and $svcAfter.Status -ne 'Running') {
            try { Start-Service PawnIO -ErrorAction Stop } catch { T 'pawnio-service-start' 'failed' }
            Start-Sleep -Seconds 2
        }
        $pawnioState = Get-AOOSTARControllerPawnIoState
        Say '### PawnIO 安装后复检：'
        Write-AOOSTARControllerPawnIoState $pawnioState
    }
    else {
        T 'pawnio-install' 'bundled-setup-missing'
    }
}

if (-not $WhatIf -and -not $pawnioState.Ready) {
    Say ''
    Say '### PawnIO 前置条件仍未满足（内置安装未生效）'
    Say '###  1) 确认系统允许加载内核驱动：HVCI/VBS 策略、第三方安全软件拦截都会让驱动装不上'
    Say '###  2) 手动运行安装包根目录的 PawnIO_setup.exe（或：PawnIO_setup.exe -install -silent）'
    Say '###  3) 重启后确认 Get-Service PawnIO 为 Running，驱动文件与 PawnIOLib.dll 存在且签名有效'
    Say '###  4) 重新运行本安装器'
    Say ''
    Fail 'pawnio-missing' 'PawnIO 未安装、未运行或文件缺失：内置安装未能生效，请按上述步骤排查后重试'
}
if (-not $WhatIf) {
    foreach ($pawnioImage in @($pawnioState.Driver, $pawnioState.Library)) {
        $pawnioSignature = Get-AuthenticodeSignature -LiteralPath $pawnioImage
        T ('pawnio-signature:' + [IO.Path]::GetFileName($pawnioImage)) $pawnioSignature.Status
        if ($pawnioSignature.Status -ne 'Valid') {
            Fail 'pawnio-signature-invalid' ('PawnIO 文件签名无效：' + $pawnioImage + '（' + $pawnioSignature.Status + '）。请从官方来源重新安装 PawnIO。')
        }
    }
}

# ---------- 复制（File.Copy + 哈希校验） ----------
# 目标目录布局（与四进程关系一致）：
#   service\agent, service\guardian —— 两个 Windows 服务（LocalSystem）
#   ui                             —— UI 与 DisplayWatchdog **同目录**
# 看门狗必须和 UI 同目录：UI 用 AppContext.BaseDirectory 定位并拉起它（同用户同会话），
# 它不能注册成服务（显示配置按会话生效，SYSTEM 会话里改不到用户的屏幕）。
$targetRoots = @{}
foreach ($c in $manifest.components) {
    $dst = switch ($c.name) {
        'agent' { Join-Path $InstallRoot 'service\agent' }
        'guardian' { Join-Path $InstallRoot 'service\guardian' }
        'ui' { Join-Path $InstallRoot 'ui' }
        'displaywatchdog' { Join-Path $InstallRoot 'ui' }
        default { Join-Path $InstallRoot ('service\' + $c.name) }
    }
    $targetRoots[$c.name] = $dst
}

# 服务实际加载的 DLL（framework）或 apphost（selfcontained）必须都有包内哈希基线；
# framework 包若同时带 apphost，也一并记录并在 ACL 门禁后复核，避免留下未核验的可执行入口。
$requiredServiceImages = if ($isFramework) {
    @((Join-Path $InstallRoot 'service\agent\AOOSTARController.AgentService.dll'),
      (Join-Path $InstallRoot 'service\guardian\AOOSTARController.Guardian.dll'))
} else {
    @((Join-Path $InstallRoot 'service\agent\AOOSTARController.AgentService.exe'),
      (Join-Path $InstallRoot 'service\guardian\AOOSTARController.Guardian.exe'))
}
$serviceImageCandidates = @(
    (Join-Path $InstallRoot 'service\agent\AOOSTARController.AgentService.exe'),
    (Join-Path $InstallRoot 'service\guardian\AOOSTARController.Guardian.exe')) + $requiredServiceImages
$script:serviceImageHashes = [System.Collections.Hashtable]::new([StringComparer]::OrdinalIgnoreCase)

# 复制顺序固定为 agent → guardian → displaywatchdog → ui，**ui 最后写**。
# 原因：ui 与 displaywatchdog 必须同目录（UI 用 BaseDirectory 拉起看门狗），而两者各自发布时
# 都带一份运行时；同名文件里 WindowsBase / System.CodeDom / System.Security.Cryptography.Pkcs
# 三个包的内容不同（WPF 版与非 WPF 版）。让 UI 最后覆盖，保证 WPF 侧拿到它自己的完整运行时集合；
# 看门狗侧这三个程序集在它自己的依赖图里是懒加载的（不触碰 WPF 类型），用 UI 的副本不影响启动。
# 反过来（看门狗后写）会把 WPF 的 WindowsBase 换成 4.0.0.0 facade，UI 直接起不来。
$priority = @{ agent = 0; guardian = 1; displaywatchdog = 2; ui = 3 }
$ordered = @($manifest.components | Sort-Object @{ Expression = { if ($priority.ContainsKey($_.name)) { $priority[$_.name] } else { 9 } } })

# ---------- 旧安装换目录：先把旧的那份卸干净 ----------
# 为什么必须这么做（370 真机回归）：本脚本对 $InstallRoot 是"覆盖同名文件"的升级语义，
# 只认当前根。用户从 C:\Program Files\AOOSTARController 换装到 D:\Gflip 时，旧目录不会被触碰 →
# 磁盘上两份 400MB、开始菜单/桌面快捷方式指向不明、失败回滚也只会回滚新根。
# 判据与卸载守卫同款（manifest.json 确证是 AOOSTARController 安装），且**必须是不同根**才动手；
# 同根升级走下面的快照路径，不能被这里误卸。
$uninstallKeyForOld = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController'
$migrateFrom = ''   # 非空 = 本次是换目录迁移，成功后删这个旧根
if (Test-Path -LiteralPath $uninstallKeyForOld) {
    $oldLocation = (Get-ItemProperty -LiteralPath $uninstallKeyForOld -ErrorAction SilentlyContinue).InstallLocation
    if ($oldLocation -and (Test-Path -LiteralPath $oldLocation)) {
        $fullOld = [IO.Path]::GetFullPath($oldLocation.TrimEnd('\', '/'))
        $fullNew = [IO.Path]::GetFullPath($InstallRoot.TrimEnd('\', '/'))
        $isDifferent = -not $fullOld.Equals($fullNew, [StringComparison]::OrdinalIgnoreCase)
        # 2026-12-03：新布局 config\manifest.json 优先，旧根回退。
        $oldManifest = Join-Path $fullOld 'config\manifest.json'
        if (-not (Test-Path -LiteralPath $oldManifest)) { $oldManifest = Join-Path $fullOld 'manifest.json' }
        if ($isDifferent -and (Test-Path -LiteralPath $oldManifest)) {
            # 换目录迁移：**先装新版，成功后再删旧目录**。
            #
            # 为什么不再调用旧 uninstall.ps1（370 实测两次翻车）：
            # ① 它会删 $DataRoot、HKLM\SOFTWARE\AOOSTARController 与证书——正是迁移要保留的东西；
            # ② 更糟的是它在删除途中失败（安装日志就在 $DataRoot\logs 下、被本进程占用）：
            #    旧目录/服务/注册表已删、数据删到一半，机器变成"旧版没了、新版没装"。
            # 先装后删没有这个窗口：旧根在新版自检通过之前一直完好，失败回滚仍指向它。
            T 'previous-install' ('different root ' + $fullOld + ' -> install new, cleanup old after')
            $migrateFrom = $fullOld
        }
    }
}

# ---------- 升级前快照（P0-2） ----------
# 下面的复制是"覆盖同名文件"的升级语义：一旦开始写，旧安装就已经被改动了。
# 因此快照必须在**第一个文件被复制之前**完成；快照本身失败则直接中止（此时旧安装仍完好）。
# 首次安装没有 $InstallRoot，没有快照可做——那种情况下"删掉新目录"就是安装前状态。
# 快照体积 ≈ 现有安装体积，放在 $DataRoot\rollback\<ts>\；成功后由末尾的 rollback-sweep
# 收敛为"最近 1 份"（= 上一版完整副本，供手工回退），不再逐次全删也不再无限累积。
$hadInstall = Test-Path -LiteralPath $InstallRoot
$script:installRootExistedAtSnapshot = $hadInstall
$snapshotDir = ''
$rbDir = Join-Path $DataRoot 'rollback'

# rollback 目录必须在**创建快照之前**收紧 ACL：$DataRoot 本身被授予 Users:Modify，
# 若子目录继承下来，非特权用户就能在这里放 junction，提权安装器递归删除时会穿过
# 重解析点删到任意路径。先断继承，快照才能"出生即受限"。
if (-not $WhatIf) {
    try {
        if (-not (Test-Path -LiteralPath $rbDir)) { New-Item -ItemType Directory -Path $rbDir -Force | Out-Null }
        $rbAcl = Get-Acl -LiteralPath $rbDir
        $rbAcl.SetAccessRuleProtection($true, $false)
        foreach ($who in 'NT AUTHORITY\SYSTEM', 'BUILTIN\Administrators') {
            $rbAcl.SetAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule(
                $who, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
        }
        Set-Acl -LiteralPath $rbDir -AclObject $rbAcl
        # 已有子目录上的继承 ACE 需要显式传播，否则"看起来修好了、旧快照仍对 Users 可写"
        Get-ChildItem -LiteralPath $rbDir -Directory -Force -ErrorAction SilentlyContinue |
            ForEach-Object { Set-Acl -LiteralPath $_.FullName -AclObject $rbAcl -ErrorAction SilentlyContinue }
        T 'rollback-acl' 'SYSTEM+Administrators only'
    } catch {
        # 收紧失败不阻断安装（功能不受影响），但必须留痕：这是安全相关降级
        Say ('  注意：rollback 目录 ACL 收紧失败（安装继续）: ' + $_.Exception.Message)
    }
}

if ($hadInstall) {
    $snapshotDir = Join-Path $rbDir (Get-Date -Format 'yyyyMMdd-HHmmss')
    T 'preinstall' ('existing install @ ' + $InstallRoot + ' -> snapshot ' + $snapshotDir)
    if (-not $WhatIf) {
        try {
            New-Item -ItemType Directory -Path $snapshotDir -Force | Out-Null
            Save-Tree -from $InstallRoot -to $snapshotDir
            $snapCount = @([System.IO.Directory]::EnumerateFiles($snapshotDir, '*', [System.IO.SearchOption]::AllDirectories)).Count
            T 'preinstall-snapshot' ($snapCount.ToString() + ' files')
            # 快照一落盘就注册还原：复制循环可能在中途失败（目标只读/被占用），
            # 若等循环结束再注册，那条失败路径上栈里没有还原条目，回滚等于没做。
            $rbRootEarly = $InstallRoot -replace "'", "''"
            $rbSnapEarly = $snapshotDir -replace "'", "''"
            $rollback.Add("Restore-PreInstallRoot -Root '$rbRootEarly' -Snapshot '$rbSnapEarly'")
        } catch {
            $why = $_.Exception.Message
            Remove-Item -LiteralPath $snapshotDir -Recurse -Force -ErrorAction SilentlyContinue
            # 没有快照就没有"装失败也能回到原样"的保证，而复制一旦开始旧文件就保不住了。
            # 宁可这次装不上（旧安装完好），也不要装到一半把用户能用的版本毁掉。
            Say '### 升级前快照失败，已在复制任何文件之前中止；现有安装未被改动。'
            Fail 'snapshot-failed' ('升级前快照失败: ' + $why)
        }
    }
} else {
    # 首装同样要注册回滚（2026-11-13 审核复核）：复制阶段失败会留下"有文件、无 manifest"的目录，
    # 而新守卫不允许往这种目录里再装——不注册回滚，用户就被锁在失败残留上只能手工删。
    if (-not $WhatIf) {
        $rbRootNew = $InstallRoot -replace "'", "''"
        $rollback.Add("Restore-PreInstallRoot -Root '$rbRootNew' -Snapshot ''")
    }
    T 'preinstall' 'absent（首次安装：回滚删除本次新建目录）'
}

# 回滚入口已登记。先让安装根“出生即受保护”并回读确认，再创建任何子目录或复制文件。
# 否则 New-Item/File.Copy 创建的中间目录会先继承一个可写父目录的 ACL，形成可替换服务的窗口。
if (-not $WhatIf) {
    Initialize-AOOSTARControllerInstallRoot -Root $InstallRoot
    # CreateDirectory 可能一次创建多级父目录；逐级回读，确保不是“只保护了最后一层”。
    Assert-AOOSTARControllerTrustedInstallLocation -Root $InstallRoot
    T 'install-root-acl' 'verified SYSTEM+Administrators=FullControl Users=ReadAndExecute'
    # 旧子树可能带显式 Users:Modify/Write ACE；只保护根不能撤销子项显式 ACE。
    # 必须在第一次 File.Copy 前逐项切断继承并收紧，消除“复制后、整树 Protect 前”的替换窗口。
    $existingServiceDirs = @(@($targetRoots['agent'], $targetRoots['guardian']) |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container })
    Protect-AOOSTARControllerInstallTree -Root $InstallRoot -ServiceDirectories $existingServiceDirs
    Say 'precopy-install-acl existing tree protected before first File.Copy'
}

# ---------- 旧服务规格（回滚要用，必须在复制之前采集） ----------
# 复制阶段失败时服务段还没跑过；等到那里才记规格，回滚就只能删服务、无法重建
# （370 实测：失败后 svc=Stopped/Stopped）。
if (-not $WhatIf) {
    foreach ($n in @('AOOSTARControllerAgentService', 'AOOSTARControllerGuardian')) {
        $svcNow = Get-Service $n -ErrorAction SilentlyContinue
        if ($svcNow) {
            $binNow = (Get-CimInstance Win32_Service -Filter ("Name='" + $n + "'") -ErrorAction SilentlyContinue).PathName
            if ($binNow) {
                # N17：新装路径给服务键额外写了两项，New-Service 重建时带不回来，必须在这里先记下原值：
                #   PreshutdownTimeout（DWORD）  —— 关机时服务的收尾窗口
                #   Environment（REG_MULTI_SZ）  —— 服务进程的环境块（原生 AV 防护开关就藏在这里）
                # 记不到（值不存在 / 键读不了）就留空，回滚时跳过——不臆造一个"看起来对"的值。
                # AOOSTAR-SERVICE-PROPS-SNAPSHOT
                $svcKeyNow = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $n
                $propsNow = Get-ItemProperty -LiteralPath $svcKeyNow -ErrorAction SilentlyContinue
                $preshutdownNow = $null
                if ($propsNow -and $null -ne $propsNow.PreshutdownTimeout) {
                    $preshutdownNow = [int]$propsNow.PreshutdownTimeout
                }
                $envNow = @()
                if ($propsNow -and $null -ne $propsNow.Environment) {
                    $envNow = @($propsNow.Environment)
                }
                $script:oldServiceSpecs += @{
                    Name = $n
                    Bin = $binNow
                    Start = [string]$svcNow.StartType
                    Preshutdown = $preshutdownNow
                    Env = $envNow
                }
            }
        }
    }
    T 'service-snapshot' (($script:oldServiceSpecs | ForEach-Object {
        $_.Name + '=' + $_.Start + '/' + $_.Bin +
            '/preshutdown=' + $(if ($null -ne $_.Preshutdown) { [string]$_.Preshutdown } else { '-' }) +
            '/env=' + @($_.Env).Count
    }) -join ' | ')
}

# ---------- 停旧进程（必须在复制**之前**） ----------
# 安装器的执行顺序是 快照 → 复制 → 服务段。若把"停进程"放在服务段（复制之后），
# 升级安装时复制早已撞上被旧进程占用的文件——370 真机连续四次同一处失败才定位到
# 是**段落顺序**问题，不是杀进程手法问题。
#
# 两个细节都是真机踩出来的：
#  1) 服务对象消失 ≠ 进程退出，必须按进程等；且不能按 $_.Path 过滤（SYSTEM 进程的
#     Path 在 SSH/计划任务会话下为 null，过滤后一个都杀不到）。
#  2) Guardian 是看门狗，Agent 一死就被拉起 → 必须最先杀 Guardian。
if (-not $WhatIf) {
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        $busy = @(Get-Process AOOSTARController.Guardian, AOOSTAR.Guardian, AOOSTARController.AgentService, AOOSTAR.AgentService, AOOSTARController.UI, AOOSTAR.UI, AOOSTARController.DisplayWatchdog, AOOSTAR.DisplayWatchdog -ErrorAction SilentlyContinue)
        if ($busy.Count -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
    foreach ($pn in @('AOOSTARController.Guardian', 'AOOSTAR.Guardian', 'AOOSTARController.AgentService', 'AOOSTAR.AgentService', 'AOOSTARController.UI', 'AOOSTAR.UI', 'AOOSTARController.DisplayWatchdog', 'AOOSTAR.DisplayWatchdog')) {
        Get-Process $pn -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 800   # 句柄释放到"文件可覆盖"之间有一个短暂的内核延迟
    $left = @(Get-Process AOOSTARController.Guardian, AOOSTAR.Guardian, AOOSTARController.AgentService, AOOSTAR.AgentService, AOOSTARController.UI, AOOSTAR.UI, AOOSTARController.DisplayWatchdog, AOOSTAR.DisplayWatchdog -ErrorAction SilentlyContinue)
    T 'old-processes-stopped' ($(if ($left.Count -eq 0) { 'ok' } else { ('仍存活: ' + (($left | ForEach-Object { $_.ProcessName }) -join ',')) }))
    # 清不干净必须阻断：带病复制得到的是"半新半旧目录"，比显式失败难排查得多。
    if ($left.Count -gt 0) {
        Fail 'old-processes-running' ('旧版本进程未能退出（' + (($left | ForEach-Object { $_.ProcessName }) -join ', ') +
            '）。请重启机器后重新运行安装器。')
    }
} else {
    T 'old-processes-stopped' 'skipped (WhatIf)'
}

foreach ($c in $ordered) {
    # 包内组件可能不在包根，而在 app\<name>\：manifest 的 dir 字段给出相对 SourceDir 的路径。
    $srcRel = if ($c.dir) { [string]$c.dir } else { [string]$c.name }
    $src = Join-Path $SourceDir $srcRel
    $dst = $targetRoots[$c.name]
    T ('install-' + $c.name) ($src + ' -> ' + $dst)
    if (-not (Test-Path $src)) { Fail 'package-incomplete' ('组件目录缺失: ' + $src) }
    if ($WhatIf) {
        T ('files-' + $c.name) ([string]$c.fileCount)
        continue
    }
    New-Item -ItemType Directory -Path $dst -Force | Out-Null
    $bad = 0
    foreach ($f in $c.files) {
        $s = Join-Path $src $f.path
        $d = Join-Path $dst $f.path
        $dir = Split-Path -Parent $d
        if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        try {
            [System.IO.File]::Copy($s, $d, $true)
        } catch {
            # 任何复制失败都必须走 Fail 回滚：目标被占用是 IOException，目标只读是
            # UnauthorizedAccessException——只 catch 前者时，后者会让脚本直接终止、
            # 回滚一条都不执行，目录停在半新半旧（比安装失败更糟）。
            # 不静默重试：重试只会掩盖根因（370 真机 2026-11-02：旧 AgentService 占着 BlackSharp.Core.dll）。
            Fail 'overwrite-failed' ('覆盖 ' + $f.path + ' 失败（' + $_.Exception.GetType().Name + '）：' + $_.Exception.Message +
                '。通常是旧版本进程（服务/UI/看门狗）仍在运行占用文件，或目标文件为只读。')
        }
        $h = (Get-FileHash $d -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($h -ne $f.sha256) { $bad++; Say ('  hash mismatch: ' + $f.path) }
        if ($serviceImageCandidates -contains $d) { $script:serviceImageHashes[$d] = ([string]$f.sha256).ToLowerInvariant() }
        $installed.Add($d)
    }
    if ($bad -gt 0) { Fail 'hash-mismatch' ($c.name + ': ' + $bad + ' 个文件哈希不符') }
}
if (-not $WhatIf) {
    $missingServiceHashes = @($requiredServiceImages | Where-Object { -not $script:serviceImageHashes.ContainsKey($_) })
    if ($missingServiceHashes.Count -gt 0) {
        throw ('服务包缺少可复核的加载映像: ' + ($missingServiceHashes -join ', '))
    }
}
T 'ui-merge' ('ui\ = UI + DisplayWatchdog（同目录，共用一份运行时；同名文件以 ui 的副本为准）')

# ---------- 卸载入口随包安装（控制面板"卸载"要能点到本机文件） ----------
$uninstallSrc = Join-Path $SourceDir 'uninstall.ps1'
if (-not (Test-Path $uninstallSrc)) { $uninstallSrc = Join-Path $PSScriptRoot 'uninstall_aoostar.ps1' }
# 2026-12-03 新布局：卸载脚本落 scripts\，清单落 config\；旧根同名文件不再写入。
$scriptsDir = Join-Path $InstallRoot 'scripts'
$configDir = Join-Path $InstallRoot 'config'
if (-not $WhatIf) {
    New-Item -ItemType Directory -Path $scriptsDir -Force | Out-Null
    New-Item -ItemType Directory -Path $configDir -Force | Out-Null
}
$uninstallDst = Join-Path $scriptsDir 'uninstall.ps1'
T 'uninstall-script' ($uninstallSrc + ' -> ' + $uninstallDst)
if ((Test-Path $uninstallSrc) -and -not $WhatIf) {
    [System.IO.File]::Copy($uninstallSrc, $uninstallDst, $true)
    [System.IO.File]::Copy($manifestPath, (Join-Path $configDir 'manifest.json'), $true)
    foreach ($notice in @('LICENSE','THIRD-PARTY-NOTICES.md','manifest.json.p7s','docs','licenses')) {
        Copy-Item -LiteralPath (Join-Path $SourceDir $notice) -Destination $configDir -Recurse -Force
    }

    # 独立卸载器：包根有 AOOSTARController.Uninstall.exe 就一起装进安装根。
    # 它只是"卸载入口的可执行外壳"，真正的删除动作仍是 uninstall.ps1——
    # 缺了它时控制面板会回落老的脚本形态（旧包/开发包走这条回落路径）。
    $uninstallExeSrc = Join-Path $SourceDir 'AOOSTARController.Uninstall.exe'
    if (-not (Test-Path $uninstallExeSrc)) { $uninstallExeSrc = Join-Path $PSScriptRoot 'AOOSTARController.Uninstall.exe' }
    if (Test-Path $uninstallExeSrc) {
        $uninstallExeDst = Join-Path $InstallRoot 'AOOSTARController.Uninstall.exe'
        [System.IO.File]::Copy($uninstallExeSrc, $uninstallExeDst, $true)
        $installed.Add($uninstallExeDst)
        T 'uninstall-script' ($uninstallExeSrc + ' -> ' + $uninstallExeDst)
    }

    # 根目录启动器（2026-12-03）：只转去 ui\ 里的真实 UI；不是卸载入口。
    $launcherSrc = Join-Path $SourceDir 'AOOSTARController.exe'
    if (Test-Path $launcherSrc) {
        $launcherDst = Join-Path $InstallRoot 'AOOSTARController.exe'
        [System.IO.File]::Copy($launcherSrc, $launcherDst, $true)
        $installed.Add($launcherDst)
        T 'launcher' ($launcherSrc + ' -> ' + $launcherDst)
    } else {
        T 'launcher' 'absent（旧包没有启动器；快捷方式仍指向 ui\AOOSTARController.UI.exe）'
    }
} elseif (-not (Test-Path $uninstallSrc)) {
    T 'uninstall-script' 'absent（卸载项将没有可执行入口，请在包目录里运行 uninstall.ps1）'
}

# ---------- capability.json + 信任锚（两者必须一起装，否则服务拒绝加载） ----------
# 只放文件不写锚 = 交叉校验必然失败（CapabilityCatalog 要求配置的 trust 段与安装器锚集合相等），
# 服务起来后能力全 Unsupported、UI 显示"未接入"——等于装了空壳。
$capTrustKey = 'HKLM:\SOFTWARE\AOOSTARController\Trust'
$capRoot = Join-Path $SourceDir 'capability.json'
$capDst = Join-Path $configDir 'capability.json'
T 'capability' ($capRoot + ' -> ' + $capDst)
$anchors = @($communityPin)
if (-not $WhatIf) {
    [IO.File]::Copy($capRoot, $capDst, $true)
    [IO.File]::Copy($capRoot + '.p7s', $capDst + '.p7s', $true)
    T 'capability-sig' 'copied'
    $prevTrust = $null
    if (Test-Path $capTrustKey) {
        $prevTrust = (Get-ItemProperty $capTrustKey -Name 'CertThumbprints' -ErrorAction SilentlyContinue).CertThumbprints
    }
    # 回滚：有旧值则还原，无旧值则删键（不留半装的锚，否则下次装不同证书的包会被旧锚拒绝）
    if ($prevTrust) {
        $restore = @($prevTrust) -join ';'
        $rollback.Add("Set-ItemProperty -Path '$capTrustKey' -Name 'CertThumbprints' -Value @('" + ($restore -replace ';', "','") + "') -Type MultiString -Force")
    } else {
        $rollback.Add("Remove-Item -Path '$capTrustKey' -Recurse -Force -ErrorAction SilentlyContinue")
    }
    New-AOOSTARControllerRegistryKeyIfAbsent $capTrustKey
    New-ItemProperty -Path $capTrustKey -Name 'CertThumbprints' -PropertyType MultiString -Value $anchors -Force | Out-Null
    $readback = @((Get-ItemProperty $capTrustKey -Name 'CertThumbprints' -ErrorAction SilentlyContinue).CertThumbprints)
    T 'capability-anchor-readback' ($readback -join ',')
    if (($readback -join '|') -ne ($anchors -join '|')) { Fail 'trust-anchor-mismatch' '信任锚回读不一致' }
    Assert-UiImageAnchored -Root $InstallRoot -CapabilityPath $capDst
    T 'capability-image-anchor' 'ok'
}

# ---------- ACL：审计/心跳目录需要 Users 可写 ----------
if (-not $WhatIf) {
    New-Item -ItemType Directory -Path $DataRoot -Force | Out-Null
    try {
        $acl = Get-Acl $DataRoot
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
            'Users', 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.SetAccessRule($rule)
        Set-Acl -Path $DataRoot -AclObject $acl
        T 'acl' 'Users:Modify on ' + $DataRoot
    } catch { Fail 'acl-failed' ('ACL 设置失败: ' + $_.Exception.Message) }
} else { T 'acl' ('would grant Users:Modify on ' + $DataRoot) }

# ---------- 数据基线（after，主判据）：必须排在服务创建/启动**之前** ----------
# 2026-11-13 B6 真机缺陷：after 快照原先在文件末尾（服务启动 + post-install-verify 之后）。
# 位置本身就是缺陷：主判据只该覆盖安装器**自己写文件**的那一段，把服务启动之后的键也算进来，
# 等于用"服务会不会写自己的头"决定安装成败。所以取样前移到服务段之前：
# "文件复制 + capability/信任锚写入 + ACL 落盘"之后，这一段才是安装器自己写文件的范围。
# 具体根因未定（见 docs/impl/2026-11-13-b6-install-upgrade-defects.md §2；"服务首次启动会重写
# AuditHead、快照踩在旧头已删/新头未写的窗口"是**已撤回的推断**，不要在这里当事实写）。
# 卸载键的写入在服务段之后（它要读服务的最终形态），但判据只看存在性：升级路径上这个键
# 全程存在（写入是 New-Item -Force + Set-ItemProperty，从不删键），且 post-install-verify
# 会回读它的 DisplayVersion，键若消失那里会先失败。
$dataAfter = Get-AOOSTARControllerDataRootSnapshot -Root $DataRoot
T 'preserve-data' ('after ' + (Format-AOOSTARControllerDataRootSnapshot $dataAfter))
$dataVerdict = Compare-AOOSTARControllerDataRootSnapshot -Before $dataBefore -After $dataAfter
if ($dataVerdict -eq 'absent') {
    T 'preserve-data' 'verdict=n/a（本次没有数据目录）'
} elseif ($dataVerdict -eq 'preserved') {
    T 'preserve-data' ('verdict=preserved;dirs=' + @($dataBefore.Subdirs).Count + '->' + @($dataAfter.Subdirs).Count)
} else {
    # 数据根、关键文件、子目录、卸载项都属于"升级不得触碰"的东西：任何一项少了就是缺陷。
    # 打印前后两份快照——只说"丢了"而不给前后值，排障时无从判断是安装器干的还是别人干的。
    Fail 'data-lost' ('用户数据在安装中丢失：' + $dataVerdict +
        '；before=' + (Format-AOOSTARControllerDataRootSnapshot $dataBefore) +
        '；after=' + (Format-AOOSTARControllerDataRootSnapshot $dataAfter) +
        '（' + $DataRoot + '）')
}

# ---------- 审计头备份（B6 复核）：必须排在服务段之前 ----------
# 为什么要在服务段之前：服务一旦启动就会按自己的头继续写审计。若这一步之后任何环节失败，
# 回滚只还原旧二进制是不够的——新服务可能已经把链写成分叉（seq 从 1 或错误的头继续），
# 而审计头不可从日志重建（见 AuditWriter.ReadHeadLocked / ReconcileHeadWithTail），
# 装不回去就是永久分叉。所以导出整键（取证备份），并注册回滚项 Restore-AuditHead：
# 头若正常前进就保留现值，缺链/坏头/seq 回退/hash 变了才**按链**写回基线。
# 回滚栈逆序执行，这一条排在服务停止与删除之后，正好是"先停写、再改头"的顺序。
# AOOSTAR-AUDIT-HEAD-BACKUP
$auditHeadKey = 'HKLM:\SOFTWARE\AOOSTARController\AuditHead'
$auditHeadBackup = ''
$auditHeadKeyExistedBefore = [bool]$dataBefore.Registry['audit-head-key']
if (-not $WhatIf) {
    if ($auditHeadKeyExistedBefore) {
        $auditHeadBackup = Join-Path $rbDir ('audit-head-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.reg')
        $prevEapAudit = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & reg.exe export ($auditHeadKey -replace '^HKLM:\\', 'HKLM\') $auditHeadBackup /y 2>&1 | Out-Null
            $auditExportExit = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $prevEapAudit
        }
        # 同卸载键：退出码 0 也可能是只建了个空文件，非空必须一起判。
        $auditBackupOk = $false
        if ($auditExportExit -eq 0 -and (Test-Path -LiteralPath $auditHeadBackup)) {
            try { $auditBackupOk = ((Get-Item -LiteralPath $auditHeadBackup -ErrorAction Stop).Length -gt 0) }
            catch { $auditBackupOk = $false }
        }
        if ($auditBackupOk) {
            $rbAudit = $auditHeadBackup -replace "'", "''"
            $rbAuditKey = $auditHeadKey -replace "'", "''"
            # 基线要一起带进回滚项：回滚时靠它判"这条链是正常前进还是被重写"，它同时是写回的值源。
            # 值必须是整 40 字节（seq + hash）：只带 seq 既判不出"同 seq 不同 hash"，也写不出头。
            # 回滚字符串是 [scriptblock]::Create 出来的，二进制用 base64 字面量带进去，
            # 不依赖 $dataBefore 这类外层变量，回滚路径才不依赖外层状态。
            $baselinePairs = @()
            foreach ($ch in @($dataBefore.AuditHeads.Keys)) {
                $blob = [byte[]]$dataBefore.AuditHeads[$ch]
                $baselinePairs += ("'" + ([string]$ch).Replace("'", "''") + "'='" +
                    [Convert]::ToBase64String($blob) + "'")
            }
            $rbBaseline = '@{' + ($baselinePairs -join '; ') + '}'
            $rollback.Add("Restore-AuditHead -Backup '$rbAudit' -Key '$rbAuditKey' -Baseline $rbBaseline")
            T 'audit-head-backup' $auditHeadBackup
        } else {
            # 导出失败但键原本就在：绝不删键（删了等于把历史链头一起丢掉）。
            # 抛出去让 Fail 打 "rollback FAILED"，运维据此手工恢复备份。
            $auditHeadBackup = ''
            $rollback.Add("throw '审计头备份不可用，已保留现有审计头（未删除本次写入）：" + $auditHeadKey + "'")
            T 'audit-head-backup' 'failed（无可用备份：回滚将保留现有审计头，不删键）'
        }
    } else {
        # 装前没有这个键（首装/尚无审计）：**绝不删键**（B7，2026-11-16）。
        # 旧写法在回滚里 Remove-Item 整键，后果是自我强化的：一次把头读成 Missing 的误判
        # → 回滚删键 → 下一次服务启动只能靠 genesis 重建 → 历史日志与新的 seq=1 永久重号。
        # 审计头是链上唯一的、日志之外的可信锚点；删它等于替攻击者把证据擦干净。
        # 因此这里只登记一条 FAILED + 人工处置提示：保留现状，由人确认日志后再决定。
        $rollback.Add("throw '装前没有审计头键：已保留安装中产生的审计头，未删键（删头会销毁篡改证据）。请人工确认审计日志后再处置：" + $auditHeadKey + "'")
        T 'audit-head-backup' 'absent-before（回滚保留现状，不删键；需人工处置）'
    }
} else { T 'audit-head-backup' 'would export' }

# ---------- 服务 ----------
$agentExe = Join-Path $targetRoots['agent'] 'AOOSTARController.AgentService.exe'
$guardianExe = Join-Path $targetRoots['guardian'] 'AOOSTARController.Guardian.exe'
$agentDll = Join-Path $targetRoots['agent'] 'AOOSTARController.AgentService.dll'
$guardianDll = Join-Path $targetRoots['guardian'] 'AOOSTARController.Guardian.dll'
# Program Files 含空格：binPath 里 exe 与 dll 必须**各自加引号**。
# 2026-11-02 真机实测：不加引号时 sc.exe 把 "C:\Program" 当映像路径、其余当参数，
# 服务创建"成功"但启动即停（Stopped），错误在 install 最后一步才暴露。
$agentBin = if ($isFramework) { '"{0}" "{1}"' -f $dotnetExe, $agentDll } else { '"{0}"' -f $agentExe }
$guardianBin = if ($isFramework) { '"{0}" "{1}"' -f $dotnetExe, $guardianDll } else { '"{0}"' -f $guardianExe }
# 回读校验用的"映像里必须出现的文件名"：selfcontained 是 exe（apphost），framework 是 dll。
$agentImageToken = if ($isFramework) { 'AOOSTARController.AgentService.dll' } else { 'AOOSTARController.AgentService.exe' }
$guardianImageToken = if ($isFramework) { 'AOOSTARController.Guardian.dll' } else { 'AOOSTARController.Guardian.exe' }

T 'binpath-agent' $agentBin
T 'binpath-guardian' $guardianBin

# selfcontained 必须能看见 apphost：这正是 2026-11-02 之前"装完起不来"的根因（当时写的是 dll）。
if (-not $isFramework) {
    if (-not $WhatIf) {
        $missingApphosts = @(@($agentExe, $guardianExe) | Where-Object { -not (Test-Path -LiteralPath $_) })
        if ($missingApphosts.Count -gt 0) { Fail 'package-incomplete' ('selfcontained 缺少 apphost: ' + ($missingApphosts -join ', ')) }
    } else {
        T 'apphost-agent' ('would require ' + $agentExe)
        T 'apphost-guardian' ('would require ' + $guardianExe)
    }
}

if (-not $WhatIf) {
    # 在创建 LocalSystem 服务之前做最后硬门禁：重新检查父目录，并显式收紧/回读整棵安装树。
    # 复制期间若祖先目录被改名、换成 junction 或改了 ACL，这里必须立即失败，不能继续注册服务。
    try {
        Assert-AOOSTARControllerTrustedInstallLocation -Root $InstallRoot
        Protect-AOOSTARControllerInstallTree -Root $InstallRoot -ServiceDirectories @(
            $targetRoots['agent'], $targetRoots['guardian'])
        if ($isFramework) {
            $runtimeHashes = Assert-AOOSTARControllerTrustedServiceRuntime -Root $resolvedDotnet
            if ($null -ne $script:serviceRuntimeBaselineHashes) {
                foreach ($image in $script:serviceRuntimeBaselineHashes.Keys) {
                    if (-not $runtimeHashes.ContainsKey($image) -or
                        $runtimeHashes[$image] -ne $script:serviceRuntimeBaselineHashes[$image]) {
                        throw ('framework 服务运行时在安装期间被改写: ' + $image)
                    }
                }
            }
        }
        # Protect 成功不等于门禁后文件未变：此刻重新读取并比对包内哈希，再允许创建服务。
        Assert-AOOSTARControllerServiceImageHashes -ExpectedHashes $script:serviceImageHashes
    } catch { Fail 'acl-failed' ('服务创建前 ACL、路径或运行时映像校验失败: ' + $_.Exception.Message) }

    foreach ($n in @('AOOSTARControllerAgentService', 'AOOSTARControllerGuardian')) {
        $svc = Get-Service $n -ErrorAction SilentlyContinue
        if ($svc) {
            T ('existing-' + $n) ($svc.Status.ToString() + '/' + $svc.StartType)
            $binPath = (Get-CimInstance Win32_Service -Filter ("Name='" + $n + "'")).PathName
            # 旧 ImagePath **与旧启动类型**都要原样恢复：把旧 Guardian 的 Automatic 恢复成 Manual，
            # 等于"回滚成功、但重启后不再自启"——故障被挪到了用户下一次开机才出现。
            # 旧 ImagePath 原样恢复（它读回来就是注册表原文，可能已含引号）；用 New-Service 避免 sc 二次解析
            $safeBin = $binPath -replace "'", "''"
            $oldStart = [string]$svc.StartType
            # 规格已在复制之前采集（见 service-snapshot 段）；这里只停服务。
            # 不在回滚栈里直接 New-Service：逆序执行会让它排在"整目录还原"之前，
            # 先把服务指向**新文件**启动、紧接着旧文件被还原，服务随即停摆（370 实测）。
            sc.exe stop $n | Out-Null
        }
    }

    # 停旧进程已提前到"快照之后、复制之前"（见上方独立段）——升级安装时
    # 复制先于本服务段执行，留在这里永远拦不住文件占用。

    foreach ($n in @('AOOSTARControllerAgentService', 'AOOSTARControllerGuardian')) {
        if (Get-Service $n -ErrorAction SilentlyContinue) {
            sc.exe delete $n | Out-Null
            # 服务删除是异步的：立即 create 会报"标记为删除"，必须等它真的消失
            $deadline = (Get-Date).AddSeconds(20)
            while ((Get-Service $n -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
            T ('deleted-' + $n) (-not (Get-Service $n -ErrorAction SilentlyContinue))
        }
    }
    # 用 New-Service（CreateService API）而不是 sc.exe：sc.exe 会二次解析命令行，
    # 含内层引号的 binPath 会被拆散并当成非法参数（2026-11-02 真机实测：输出 sc 用法帮助）。
    # New-Service 的 -BinaryPathName 原样写入注册表 ImagePath，引号得以保留。
    #
    # 启动类型是**设计决定**（P1-7）：
    #   Guardian  = Automatic —— 常驻看门狗，开机即起；它负责在上面两个服务停掉时把它们拉回来。
    #   Agent     = Manual    —— 只由 Guardian 拉起，自己不开机自启（避免开机时两条路径抢同一个实例）。
    # 两个都给 Manual 且不装触发器时，重启后 SCM 一个都不启动，只剩 UI 与看门狗，
    # Guardian 也没机会"在需要时拉起服务"（INSTALL.md §4 承诺的行为）。触发器和 Manual 的组合
    # 在"服务被 kill 后需再次拉起"这个场景上不成立（触发器只在事件发生时触发一次），故选 Automatic。
    try {
        foreach ($pair in @(
                @('AOOSTARControllerAgentService', $agentBin, 'AOOSTAR Controller Agent', 'Manual'),
                @('AOOSTARControllerGuardian', $guardianBin, 'AOOSTAR Controller Guardian', 'Automatic'))) {
            New-Service -Name $pair[0] -BinaryPathName $pair[1] -StartupType $pair[3] -DisplayName $pair[2] -ErrorAction Stop | Out-Null
            T ('sc-' + $pair[0]) ('created/' + $pair[3])
        }
    } catch { Fail 'service-failed' ('服务创建失败: ' + $_.Exception.Message) }

    $rollback.Add('sc.exe delete AOOSTARControllerAgentService | Out-Null')
    $rollback.Add('sc.exe delete AOOSTARControllerGuardian | Out-Null')
    # 逆序执行 → 这行**最先**跑：DeleteService 只是标记删除，不会终止正在跑的进程，
    # 而审计头还原要写回同一个键——不先停，新服务会把刚还原的头又覆盖成分叉状态。
    # Guardian 先停（Automatic，会把死的 Agent 拉起来），再停 Agent。
    # 不能写成 `sc stop ... | Out-Null; Start-Sleep -Seconds 2`（B6 复核二轮 MF3）：Agent 的
    # PreshutdownTimeout=60000 且真有写事务，2 s 常常不够，而"头已还原、进程还活着"正好造重号；
    # 原生命令非零又不会触发 catch，回滚报告会全绿。停到 STOPPED 或显式报"未确认停止"由该函数负责。
    $rollback.Add("Stop-AOOSTARControllerServiceForRollback -Names @('AOOSTARControllerGuardian', 'AOOSTARControllerAgentService')")

    # 立即回读 ImagePath：引号/空格问题在这里暴露，而不是拖到 start 失败
    foreach ($pair in @(@('AOOSTARControllerAgentService', $agentImageToken), @('AOOSTARControllerGuardian', $guardianImageToken))) {
        $img = (Get-CimInstance Win32_Service -Filter ("Name='" + $pair[0] + "'") -ErrorAction SilentlyContinue).PathName
        T ($pair[0] + '-imagepath') $img
        if (-not $img -or $img -notlike ('*' + $pair[1] + '*')) { Fail 'service-failed' ($pair[0] + ' 的 ImagePath 不完整（引号/空格/apphost 处理错误）: ' + $img) }
    }

    New-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\AOOSTARControllerAgentService' -Name 'PreshutdownTimeout' -Value 60000 -PropertyType DWord -Force | Out-Null

    # 采样线程的原生 AV 防护（2026-11-11 eGPU 热拔实测根因）：nvml.dll 对失效设备句柄解引用
    # → 0xc0000005 → 服务进程直接死，Guardian 只能重启兜底（期间风扇/读数全断）。
    # LhmDeviceSession.UpdateTree 的 catch (AccessViolationException) 需要 CLR 开
    # legacyCorruptedStateExceptionsPolicy 才能接到原生 AV。该开关在 .NET 10 **只认 CLR 环境变量**
    # （runtimeconfig 的 configProperties 实测不生效——tests/AOOSTAR.Adapters.Tests/Lhm/NativeAvPolicyTests
    # 用真·原生 AV 自证过）。服务进程的环境来自 SCM，机器级变量要重启才进 SCM 的环境块；
    # **服务键下的 Environment（REG_MULTI_SZ）会按服务合并进进程环境**（2026-11-11 在 370 用
    # EnvDumpSvc 临时服务实测：REG_MULTI_SZ 写入后新启动的服务进程读得到）。
    # 所以写在这里、写在这个服务键上——进程级、下一次 sc start 即生效、随服务删除一并消失。
    New-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\AOOSTARControllerAgentService' `
        -Name 'Environment' -PropertyType MultiString `
        -Value @('COMPlus_legacyCorruptedStateExceptionsPolicy=1') -Force | Out-Null

    $cse = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\AOOSTARControllerAgentService' `
        -Name 'Environment' -ErrorAction SilentlyContinue).Environment
    T 'agent-cse-env' ([string]($cse -join ' | '))
    if (-not ($cse -contains 'COMPlus_legacyCorruptedStateExceptionsPolicy=1')) {
        Fail 'agent-cse-env' 'AOOSTARControllerAgentService 的 Environment 未写入（原生 AV 防护依赖它，写不进去必须失败而不是静默降级）'
    }

    # 回读启动类型：Automatic 写没写进去，决定了"重启后还有没有服务"。
    # 这一条只能在装完当场验，用户是下一次开机才感受到差异的。
    foreach ($pair in @(@('AOOSTARControllerAgentService', 'Manual'), @('AOOSTARControllerGuardian', 'Automatic'))) {
        $mode = [string](Get-Service $pair[0] -ErrorAction SilentlyContinue).StartType
        T ($pair[0] + '-starttype') $mode
        if ($mode -ne $pair[1]) { Fail 'service-failed' ($pair[0] + ' 启动类型不符（期望 ' + $pair[1] + '，实际 ' + $mode + '）') }
    }

    sc.exe start AOOSTARControllerGuardian | Out-Null
    Start-Sleep -Seconds 2
    sc.exe start AOOSTARControllerAgentService | Out-Null
    # 启动等待必须循环到 Running：V0.02 的服务启动含功耗自动恢复（M10-2，一次完整写事务
    # 三分量 + 1s/10s/60s 读回 ≈ 60s），固定 sleep 8 会把 StartPending 误判为"启动失败"
    # 并触发回滚删服务——2026-11-04 370 部署实测（rollback/20261104-153429）。
    # Guardian 先就绪；Agent 给 180s（60s 事务 + 冷启动余量）。
    foreach ($n in @('AOOSTARControllerGuardian', 'AOOSTARControllerAgentService')) {
        $deadline = (Get-Date).AddSeconds(180)
        $st = ''
        while ((Get-Date) -lt $deadline) {
            $st = (Get-Service $n -ErrorAction SilentlyContinue).Status
            if ($st -eq 'Running') { break }
            Start-Sleep -Seconds 2
        }
        T ($n + '-status') $st
        if ($st -ne 'Running') { Fail 'service-failed' ($n + ' 启动失败: ' + $st) }
    }
} else {
    foreach ($pair in @(@('AOOSTARControllerAgentService', $agentBin), @('AOOSTARControllerGuardian', $guardianBin))) {
        T ('sc-' + $pair[0]) ('would create with binPath ' + $pair[1])
    }
    T 'sc-starttype' 'AOOSTARControllerAgentService=Manual  AOOSTARControllerGuardian=Automatic（Guardian 常驻，负责拉起 Agent）'
}

# ---------- 开始菜单快捷方式（UI 是用户唯一入口） ----------
$uiExe = Join-Path $targetRoots['ui'] 'AOOSTARController.UI.exe'
$menuDir = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\AOOSTARController'
$lnkPath = Join-Path $menuDir 'AOOSTAR Controller.lnk'
T 'shortcut' ($lnkPath + ' -> ' + $uiExe)
if (-not $WhatIf) {
    try {
        # 目录清理先登记、链接恢复后登记：逆序回滚会先恢复/删除链接，最后才尝试删除本次新建的空目录。
        $menuDirExisted = Test-Path -LiteralPath $menuDir
        if (-not $menuDirExisted) {
            $rbMenu = $menuDir -replace "'", "''"
            $rollback.Add("if (Test-Path -LiteralPath '$rbMenu' -PathType Container) { [IO.Directory]::Delete('$rbMenu', `$false) }")
        }
        $menuBackup = Backup-AOOSTARControllerShortcut -Path $lnkPath
        # 必须在 CreateShortcut/Save 覆盖之前登记恢复；备份或后续任一步失败都可恢复原字节。
        $rollback.Add((New-AOOSTARControllerShortcutRollback -Backup $menuBackup))
        New-Item -ItemType Directory -Path $menuDir -Force | Out-Null
        $shell = New-Object -ComObject WScript.Shell
        try {
            $lnk = $shell.CreateShortcut($lnkPath)
            $lnk.TargetPath = $uiExe
            $lnk.WorkingDirectory = $targetRoots['ui']
            $lnk.Description = 'AOOSTARController'
            $lnk.IconLocation = $uiExe + ',0'
            $lnk.Save()
            # 仅按本机固件创建专用入口。用户选择的档案、CPU 名称和 GEM12 屏幕均不是机型证据。
            $bios = Get-ItemProperty -LiteralPath 'HKLM:\HARDWARE\DESCRIPTION\System\BIOS' -ErrorAction SilentlyContinue
            $isGFlip = $false
            if ($null -ne $bios) {
                foreach ($name in 'SystemProductName','BaseBoardProduct','SystemFamily') {
                    $value = $bios.PSObject.Properties[$name]
                    if ($null -eq $value) { continue }
                    $product = [string]$value.Value
                    if ($product -match '(?i)(?<![a-z0-9])G[\s_-]*FLIP(?:AMD|Intel)?(?![a-z0-9])') { $isGFlip = $true; break }
                    if ($product -match '(?i)\b(?:GEM|NEX|GT|MACO|GOD)[\s_-]*[0-9]') { break }
                }
            }
            foreach ($mode in 'Off','On') {
                $panelPath = Join-Path $menuDir ("AOOSTAR Controller - Panel $mode.lnk")
                if (!$isGFlip) { continue }
                $panelBackup = Backup-AOOSTARControllerShortcut -Path $panelPath
                $rollback.Add((New-AOOSTARControllerShortcutRollback -Backup $panelBackup))
                $panelShortcut = $shell.CreateShortcut($panelPath)
                try {
                    $panelShortcut.TargetPath = $uiExe
                    $panelShortcut.Arguments = if ($mode -eq 'Off') { '--small-screen-off' } else { '--small-screen-on' }
                    $panelShortcut.Description = if ($mode -eq 'Off') { '关闭 G-FLIP 小屏' } else { '开启 G-FLIP 小屏' }
                    $panelShortcut.WorkingDirectory = $targetRoots['ui']
                    $panelShortcut.IconLocation = $uiExe + ',0'
                    $panelShortcut.Save()
                    if (-not (Test-Path -LiteralPath $panelPath)) { throw 'Panel shortcut not created' }
                } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($panelShortcut) }
            }
        } finally {
            if ($shell) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell) }
        }
        if (-not (Test-Path -LiteralPath $lnkPath)) { throw '快捷方式创建失败（文件不存在）' }
    } catch { Fail 'shortcut-failed' ('快捷方式创建失败: ' + $_.Exception.Message) }
}

# 可选自启：只自启 UI —— 看门狗由 UI 以同 token 拉起（它不能自启成服务，见文件头）。
if ($AutoStart) {
    $startupDir = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup'
    $autoLnk = Join-Path $startupDir 'AOOSTAR Controller.lnk'
    T 'autostart' $autoLnk
    if (-not $WhatIf) {
        try {
            # Startup 是全机共享目录，绝不删除；只对本会话覆盖的 AOOSTARController.lnk 做字节级恢复或删除。
            $startupBackup = Backup-AOOSTARControllerShortcut -Path $autoLnk
            $rollback.Add((New-AOOSTARControllerShortcutRollback -Backup $startupBackup))
            New-Item -ItemType Directory -Path $startupDir -Force | Out-Null
            $shell2 = New-Object -ComObject WScript.Shell
            try {
                $lnk2 = $shell2.CreateShortcut($autoLnk)
                $lnk2.TargetPath = $uiExe
                $lnk2.WorkingDirectory = $targetRoots['ui']
                $lnk2.Description = 'AOOSTARController'
                $lnk2.Save()
            } finally {
                if ($shell2) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell2) }
            }
            if (-not (Test-Path -LiteralPath $autoLnk)) { throw '自启快捷方式创建失败（文件不存在）' }
        } catch { Fail 'shortcut-failed' ('自启快捷方式创建失败: ' + $_.Exception.Message) }
    }
}

# ---------- 卸载注册表项（控制面板可见） ----------
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\AOOSTARController'
$estimatedKb = 0
if (-not $WhatIf) {
    foreach ($f in $installed) { try { $estimatedKb += [int]([math]::Ceiling((Get-Item $f).Length / 1KB)) } catch { } }
}
$quotedUninstall = '"' + $uninstallDst + '"'
# -InstallRoot 必须进 UninstallString/QuietUninstallString：默认参数是 Program Files\AOOSTARController，
# 用户装到自定义目录时，卸载器会去删 Program Files 下那个不存在的目录 —— 控制面板显示"卸载成功"，
# 实际文件、服务、快捷方式一个没动。安装根只有安装器知道，必须写进命令里交给卸载器。
$quotedRoot = '"' + $InstallRoot + '"'
$uninstallExe = Join-Path $InstallRoot 'AOOSTARController.Uninstall.exe'
# 卸载入口优先用独立 exe：双击即可，不再让用户面对一个脚本命令行。
# exe 缺失时回落脚本形态——旧包与开发构建仍可用，也是升级路径的兼容口。
if (Test-Path $uninstallExe) {
    $quotedExe = '"' + $uninstallExe + '"'
    $uninstallCmd = $quotedExe + ' --uninstall -InstallRoot ' + $quotedRoot
    $childUninstallCmd = $quotedExe + ' --uninstall -InstallRoot ' + $quotedRoot + ' -Silent'
} else {
    $uninstallCmd = 'powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File ' + $quotedUninstall + ' -InstallRoot ' + $quotedRoot
    $childUninstallCmd = 'powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File ' + $quotedUninstall + ' -InstallRoot ' + $quotedRoot + ' -Silent'
}
T 'uninstall-key' ($uninstallKey + ' version=' + $version + ' sizeKB=' + $estimatedKb)
T 'uninstall-string' $uninstallCmd
# 升级前把旧卸载键整份导出：失败回滚时"快照还原了旧文件"还不够——
# 若键被删掉，"应用和功能"里就没有这个产品了，用户连卸载都找不到入口。
# 用 reg export/import 而不是逐个值重建：值的类型（DWord/MultiString/ExpandString）不会丢。
$uninstallKeyBackup = ''
# 装前这个键在不在，决定了"导出失败时回滚能不能删键"：装前没有 → 删键就是回到装前；
# 装前有 → 删键等于把用户的卸载入口弄丢（必须保住键，并让回滚日志报红）。
$uninstallKeyExistedBefore = Test-Path -LiteralPath $uninstallKey
if (-not $WhatIf -and $uninstallKeyExistedBefore) {
    $uninstallKeyBackup = Join-Path $rbDir ('uninstall-key-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.reg')
    # 导出失败要能走到"无备份"分支，而不是变成一个终止错误把整个安装打断：
    # PS 5.1 在 EAP=Stop 下会把 reg.exe 的 stderr 当终止错误（与回滚里的 reg add 同一个坑）。
    $prevEapExport = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & reg.exe export ($uninstallKey -replace '^HKLM:\\', 'HKLM\') $uninstallKeyBackup /y 2>&1 | Out-Null
        $exportExit = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prevEapExport
    }
    # 非空必须一起判：reg export 目标不可写时可能"退出码 0、只建了个空文件"，
    # 拿空备份去覆盖整键，回滚反而把旧卸载项清空（比不备份更糟）。
    $backupOk = $false
    if ($exportExit -eq 0 -and (Test-Path -LiteralPath $uninstallKeyBackup)) {
        try { $backupOk = ((Get-Item -LiteralPath $uninstallKeyBackup -ErrorAction Stop).Length -gt 0) }
        catch { $backupOk = $false }
    }
    if ($backupOk) {
        T 'uninstall-key-backup' $uninstallKeyBackup
    } else {
        T 'uninstall-key-backup' 'failed（无可用备份：回滚将保留现有卸载项，不删键）'
        $uninstallKeyBackup = ''
    }
}
if (-not $WhatIf) {
    try {
        New-AOOSTARControllerRegistryKeyIfAbsent $uninstallKey
        Set-ItemProperty -Path $uninstallKey -Name 'DisplayName' -Value ('AOOSTAR Controller ' + $versionLabel)
        Set-ItemProperty -Path $uninstallKey -Name 'DisplayVersion' -Value $version
        Set-ItemProperty -Path $uninstallKey -Name 'Publisher' -Value 'AOOSTARController'
        Set-ItemProperty -Path $uninstallKey -Name 'InstallLocation' -Value $InstallRoot
        Set-ItemProperty -Path $uninstallKey -Name 'ClientLocation' -Value $(if ($clientLocation) { $clientLocation } else { $InstallRoot })
        Set-ItemProperty -Path $uninstallKey -Name 'InstallDate' -Value (Get-Date -Format 'yyyyMMdd')
        Set-ItemProperty -Path $uninstallKey -Name 'UninstallString' -Value $uninstallCmd
        if (Test-Path $uninstallDst) { Set-ItemProperty -Path $uninstallKey -Name 'QuietUninstallString' -Value $childUninstallCmd }
        if (Test-Path $uiExe) { Set-ItemProperty -Path $uninstallKey -Name 'DisplayIcon' -Value ($uiExe + ',0') }
        New-ItemProperty -Path $uninstallKey -Name 'EstimatedSize' -Value $estimatedKb -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path $uninstallKey -Name 'NoModify' -Value 1 -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path $uninstallKey -Name 'NoRepair' -Value 1 -PropertyType DWord -Force | Out-Null
        # 本次是全新安装 / 升级 / 修复，留给完成页与诊断报告读（只增字段，不参与任何判断）。
        New-ItemProperty -Path $uninstallKey -Name 'InstallMode' -Value $installMode -PropertyType String -Force | Out-Null

        # 成功安装后**无条件**清位（SDS §3.1）：本次装的包要么有可比较的数字版本，
        # 要么已经被用户显式 forced 过——两种情况下"未知"这个事实都不再成立。
        # 不清位会让下一轮判定永久卡在"已装版本未知"，用户每次升级都得再 force 一次。
        # 紧邻的锚点行是给 Tools 用例定位用的：它断言写入行就是锚点的下一行，
        # 一旦有人把清位挪进 if 分支，锚点与写入之间就会插进条件行 → 用例变红。
        # AOOSTAR-VERSION-UNKNOWN-RESET
        New-ItemProperty -Path $uninstallKey -Name 'VersionUnknown' -Value 0 -PropertyType DWord -Force | Out-Null
        if ($prevVersionRaw) {
            New-ItemProperty -Path $uninstallKey -Name 'PreviousVersion' -Value $prevVersionRaw -PropertyType String -Force | Out-Null
        }
        if ($uninstallKeyBackup) {
            $rbKey = $uninstallKeyBackup -replace "'", "''"
            $rbUninstallKey = $uninstallKey -replace "'", "''"
            # 整键还原（删键 + import），不是合并——见 Restore-UninstallKey 的头注释
            $rollback.Add("Restore-UninstallKey -Backup '$rbKey' -Key '$rbUninstallKey'")
        } elseif ($uninstallKeyExistedBefore) {
            # 导出失败但键原本就在：绝不删键（删了用户的卸载入口就没了）。
            # 抛出去让 Fail 打 "rollback FAILED"，运维据此手工补备份/重建条目。
            $rollback.Add("throw '卸载键备份不可用，已保留现有卸载项（未删除本次写入的值）：" + $uninstallKey + "'")
        } else {
            $rollback.Add("Remove-Item -LiteralPath '$uninstallKey' -Recurse -Force -ErrorAction SilentlyContinue")
        }
        T 'uninstall-key' 'created'
    } catch { Fail 'uninstall-key-failed' ('卸载注册表项写入失败: ' + $_.Exception.Message) }
} else { T 'uninstall-key' 'would create' }

# ---------- 机型（预留接口）：只记录，不改变任何安装行为 ----------
# 放在 HKLM\SOFTWARE\AOOSTARController 而不是卸载键下：卸载键是"控制面板可见元数据"，会被 reg export/import
# 整份快照并参与回滚；机型是部署事实，与 Trust / AuditHead 同级。卸载器整键删父键时会一起带走，
# 它也会显式再删一次（让审计日志里能看见这一步）。
$machineKey = 'HKLM:\SOFTWARE\AOOSTARController'
# 日志口径 machine-model=<model>/<cpu>：cpu 空写 '-'（占位符，与"未写值"可区分）。
# 两个维度独立记录——MachineModel 的 auto 缺省不连带丢弃调用方明确给出的 CpuModel（SDS v1.0 §4 差异条）。
$machineModelLog = $MachineModel + '/' + $(if ($CpuModel -ne '') { $CpuModel } else { '-' })
T 'machine-model' ($machineModelLog + ' -> ' + $machineKey + '\MachineModel')
if (-not $WhatIf) {
    try {
        $prevMachine = $null
        $prevCpu = $null
        if (Test-Path -LiteralPath $machineKey) {
            $prevMachine = (Get-ItemProperty -LiteralPath $machineKey -Name 'MachineModel' -ErrorAction SilentlyContinue).MachineModel
            $prevCpu = (Get-ItemProperty -LiteralPath $machineKey -Name 'CpuModel' -ErrorAction SilentlyContinue).CpuModel
        }

        # 建键必须走 helper：裸 New-Item -Force 会删掉重建，把 AuditHead 与 Trust 一起抹掉
        # （D1 阻断根因，2026-11-16 真机定位；详见函数注释）。
        New-AOOSTARControllerRegistryKeyIfAbsent $machineKey
        New-ItemProperty -Path $machineKey -Name 'MachineModel' -Value $MachineModel -PropertyType String -Force | Out-Null
        # CPU 型号（M14）：非空才写 REG_SZ。空串 = 未指定 = 不写值——"没选"与"选了 other"
        # 是两个不同的部署事实，注册表里必须能区分。
        if ($CpuModel -ne '') {
            New-ItemProperty -Path $machineKey -Name 'CpuModel' -Value $CpuModel -PropertyType String -Force | Out-Null
        }

        # 回滚要回到"安装前状态"：旧值存在就还原，不存在则删掉本次写入的值
        # （不删父键——它可能装着 Trust/AuditHead，那些有各自的回滚步骤）。
        if ($null -ne $prevMachine) {
            $rbMachine = ([string]$prevMachine) -replace "'", "''"
            $rollback.Add("Set-ItemProperty -Path '$machineKey' -Name 'MachineModel' -Value '$rbMachine' -Force -ErrorAction SilentlyContinue")
        } else {
            $rollback.Add("Remove-ItemProperty -Path '$machineKey' -Name 'MachineModel' -Force -ErrorAction SilentlyContinue")
        }
        # CpuModel 与 MachineModel 各自独立进回滚列表：只写了 CPU 时回滚也只动 CPU 这一个值。
        if ($CpuModel -ne '') {
            if ($null -ne $prevCpu) {
                $rbCpu = ([string]$prevCpu) -replace "'", "''"
                $rollback.Add("Set-ItemProperty -Path '$machineKey' -Name 'CpuModel' -Value '$rbCpu' -Force -ErrorAction SilentlyContinue")
            } else {
                $rollback.Add("Remove-ItemProperty -Path '$machineKey' -Name 'CpuModel' -Force -ErrorAction SilentlyContinue")
            }
        }
    } catch {
        # 记不下机型/CPU 不该让安装失败：它们不是安装行为的一部分，只是一条备注。
        T 'machine-model' ('write failed: ' + $_.Exception.Message)
    }

    # 机型是备注，但"父键被重建、审计头被抹掉"必须当场炸出来：否则要等到
    # preserve-data-audit-head 的 30 s 轮询超时，日志只剩一条裸串看不出是哪一步干的。
    if ($dataBefore.Registry['audit-head-key'] -and -not (Test-Path -LiteralPath $auditHeadKey)) {
        Fail 'data-lost' ('机型写入后审计头键消失（HKLM\SOFTWARE\AOOSTARController 被重建）：' + $auditHeadKey +
            '。这不是可接受的安装结果，见 docs/impl/2026-11-16-d1-audit-head-disappears-plan_v0.3.md')
    }
} else { T 'machine-model' ('would write ' + $machineModelLog) }

# ---------- 安装成功：快照收敛为"最近 1 份" ----------
# 不删本次快照：它就是"上一版完整副本"，是"新版出问题想退回去"的唯一依据。
# 只清更早的（通常是历史失败安装刻意留下的取证副本，已无保留价值）。
# 磁盘上限 = 1 份安装体积（≈400 MB），已写入 KNOWN-LIMITATIONS。
# 清理失败只告警：它是卫生动作，不能反过来把"已装好"报成失败。
if ($hadInstall -and -not $WhatIf) {
    try {
        $stale = @(Get-ChildItem -LiteralPath $rbDir -Directory -Force -ErrorAction Stop |
            Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
            Sort-Object LastWriteTime -Descending | Select-Object -Skip 1)
        foreach ($d in $stale) {
            # 再判一次重解析点：即便 ACL 收紧失败，也不能穿过 junction 删到别处
            if ($d.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            Remove-Item -LiteralPath $d.FullName -Recurse -Force -ErrorAction Stop
        }
        T 'rollback-sweep' ('kept 1, removed ' + $stale.Count)
    } catch {
        Say ('  注意：历史快照未能清理（可手工删除 ' + $rbDir + ' 下旧目录）: ' + $_.Exception.Message)
    }
}

# ---------- 安装后自检（升级语义的关键判据） ----------
# 四项都对才算"这次安装真的落地了"：版本号、包标识、两个服务、信任材料。
# 任一不符走 Fail → 触发回滚（快照还原旧二进制 + 卸载键还原旧条目），
# 不会留下"文件是新的、注册表是旧的"这种半升级状态。
if (-not $WhatIf) {
    $verifyProblems = New-Object System.Collections.Generic.List[string]
    $dvNow = [string](Get-ItemProperty -LiteralPath $uninstallKey -ErrorAction SilentlyContinue).DisplayVersion
    if ($dvNow -ne $version) { $verifyProblems.Add('DisplayVersion=' + $dvNow + ' 期望=' + $version) }
    # 2026-12-03：新布局 config\manifest.json 优先，旧根回退。
    $mfNow = Join-Path $InstallRoot 'config\manifest.json'
    if (-not (Test-Path -LiteralPath $mfNow)) { $mfNow = Join-Path $InstallRoot 'manifest.json' }
    if (-not (Test-Path -LiteralPath $mfNow)) {
        $verifyProblems.Add('安装根缺少 manifest.json')
    } else {
        try {
            $headNow = [string](Get-Content $mfNow -Raw -Encoding utf8 | ConvertFrom-Json).head
            if ($headNow -ne [string]$manifest.head) {
                $verifyProblems.Add('manifest.head=' + $headNow + ' 期望=' + [string]$manifest.head)
            }
        } catch { $verifyProblems.Add('manifest.json 无法解析: ' + $_.Exception.Message) }
    }
    foreach ($sn in @('AOOSTARControllerAgentService', 'AOOSTARControllerGuardian')) {
        $svcNow = Get-Service $sn -ErrorAction SilentlyContinue
        if (-not $svcNow -or $svcNow.Status -ne 'Running') {
            $verifyProblems.Add($sn + '=' + $(if ($svcNow) { $svcNow.Status } else { 'absent' }))
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $configDir 'capability.json')) -or
        -not (Test-Path -LiteralPath (Join-Path $configDir 'capability.json.p7s'))) {
        $verifyProblems.Add('capability.json or its detached signature is missing')
    }
    if ($verifyProblems.Count -gt 0) {
        Fail 'post-install-verify' ('安装后自检失败：' + ($verifyProblems -join '; '))
    }

    # ---------- hello 握手（协议级判据，M12-A） ----------
    # 为什么必须做：上面几条只证明"文件在、服务 Running"。V0.4.7 事故里这些全绿，而 hello 第 6 步
    # 判 denied:image-hash-not-in-anchor，UI 一条数据读不到——安装器与日志却都显示"成功"。
    # 探针是只读的：连一次、读一次 sense.read、写 JSON 后退出，不碰硬件、不建窗口。
    # 为什么不做 Get-Process 前置检查：上面已强杀旧进程，且探针不参与单实例竞争、可与运行中
    # 的 UI 并存（这正是它被插在单实例检查之前的原因）。
    if (-not $WhatIf) {
        $hsExe = Join-Path $InstallRoot 'ui\AOOSTARController.UI.exe'
        $hsOk = $false
        $hsLastErr = ''
        for ($hsTry = 1; $hsTry -le 3 -and -not $hsOk; $hsTry++) {
            # 每次用独立文件名（带序号）：上一轮残留的 JSON 不会被当成本轮结果，
            # 也不必依赖删除钩子（本机对 Remove-Item 是 fail-closed 的）。
            $hsOut = Join-Path $env:TEMP ('aoostar-handshake-' + $PID + '-' + $hsTry + '.json')
            if (Test-Path -LiteralPath $hsOut) { [System.IO.File]::Delete($hsOut) }

            $hsProc = Start-Process -FilePath $hsExe -ArgumentList ('"handshake=' + $hsOut + '"') -PassThru -WindowStyle Hidden
            if (-not $hsProc.WaitForExit(60000)) {
                try { $hsProc.Kill() } catch { Say ('  handshake 进程未能结束且无法终止: ' + $_.Exception.Message) }
                # 超时分支先看文件：JSON 已经写了、进程只是没退干净，不能按超时算。
                if (-not (Test-Path -LiteralPath $hsOut)) {
                    $hsLastErr = 'timeout 60s'
                    Start-Sleep -Seconds 2
                    continue
                }
            }

            # 安装器必须解析 JSON：单实例让位等路径会 exit 0 但 helloOk=false（第二轮审核 #6）。
            if (-not (Test-Path -LiteralPath $hsOut)) {
                $hsLastErr = 'no-json exit=' + $hsProc.ExitCode
                Start-Sleep -Seconds 2
                continue
            }

            $hs = $null
            try {
                $hs = Get-Content -LiteralPath $hsOut -Raw -Encoding utf8 | ConvertFrom-Json
            } catch {
                # 残缺 JSON 是"这一轮没跑好"，不是安装缺陷：不接这一层的话异常会冒到 trap，
                # 报成"未处理的安装错误（JsonReaderException）"——本该重试的抖动被判了死刑。
                $hsLastErr = 'bad-json: ' + $_.Exception.Message
                Start-Sleep -Seconds 2
                continue
            }
            if ($hs.helloOk -and $hs.readOk) {
                $hsOk = $true
            } else {
                $hsLastErr = ($hs | ConvertTo-Json -Compress)
                Start-Sleep -Seconds 2   # 服务刚起来时的握手抖动不该撤掉一次成功安装
            }
        }
        if (-not $hsOk) {
            Fail 'hello-handshake' ('hello 握手失败（安装的 UI 连不上服务或读不到数据，共试 3 次）：' + $hsLastErr)
        }
        T 'hello-handshake' 'ok'
    }

    T 'post-install-verify' ('ok version=' + $version + ' services=Running')

    # ---------- 审计头：必须存在且不倒退（按链判，见 tools/lib/dataroot.ps1） ----------
    # 头不可从日志重建：B7 起服务在"头缺失但日志已有记录"时直接拒绝写并报
    # audit-head-missing-but-log-present，链从此停在分叉状态（要人工处置），所以
    # "键短暂不在"不是正常过程，缺链/长度不符一律判丢失。
    # 这里的轮询只兜极短竞态（采样撞上服务写入的那一瞬间）：服务 Running 时审计一般在
    # StartAsync 内就写完了，正常机器第一次取样即满足，30 s 是上限而非预期等待。
    # 装前就没有这个键（全新安装）时没有可比基线，跳过：首装可能一条审计都还没写。
    if ($dataBefore.Registry['audit-head-key']) {
        $auditHeadVerdict = Wait-AOOSTARControllerAuditHeadNotRegressed -Baseline $dataBefore.AuditHeads `
            -AuditHeadKey $auditHeadKey -TimeoutSeconds 30
        if ($auditHeadVerdict -ne 'preserved') {
            # 与前一份快照无关：审计头是注册表里的独立单位，这里直接打它的当前值。
            Fail 'data-lost' ('用户数据在安装中丢失：' + $auditHeadVerdict +
                '；before=' + (Format-AOOSTARControllerDataRootSnapshot $dataBefore) +
                '；当前=' + (Format-AOOSTARControllerDataRootSnapshot (Get-AOOSTARControllerDataRootSnapshot -Root $DataRoot)) +
                '（' + $DataRoot + '）')
        }
        T 'preserve-data-audit-head' ('verdict=preserved;chains=' + @($dataBefore.AuditHeads.Keys).Count)
    } else {
        T 'preserve-data-audit-head' 'verdict=n/a（装前没有审计头键，无可倒退的基线）'
    }

if ($clientLocation) {
    try { Publish-AOOSTARClientLink $clientLocation $InstallRoot }
    catch { Fail 'root-occupied' ('Client link: ' + $_.Exception.Message) }
}
if ($previousLocation -and $previousLocation.PSObject.Properties['ClientLocation'] -and
    $previousLocation.ClientLocation -and $previousLocation.ClientLocation -ne $clientLocation -and
    $previousLocation.InstallLocation -eq (Get-AOOSTARProtectedRoot $previousLocation.ClientLocation)) {
    try { Remove-AOOSTARClientLink $previousLocation.ClientLocation $previousLocation.InstallLocation }
    catch { Say ('Previous client link: ' + $_.Exception.Message) }
}
# 清零崩溃熔断计数（安全模式的自锁出口）。
# 为什么必须由安装器做：安全模式自身也算「一次失败」，连续 N 次之后每次启动都进安全模式，
# 而安全模式会把能力置为全 Unsupported → 信任锚为空 → **任何客户端 hello 都被拒**
# （image-hash-not-in-anchor），UI 永远显示"服务未连接"，用户自己没有任何恢复入口。
# 装一次新版就是那个入口：清掉计数，下一次启动重新走正常路径。
$startupCount = Join-Path $DataRoot 'startup-count.json'
try {
    $payload = '{"version":1,"consecutiveFailures":0,"updatedAt":"' + (Get-Date).ToUniversalTime().ToString('o') + '"}'
    Set-Content -LiteralPath $startupCount -Value $payload -Encoding utf8 -Force
    T 'circuit-breaker' 'reset consecutiveFailures=0'
} catch {
    Say ('  注意：熔断计数未清零（可手工删除）: ' + $startupCount + ' :: ' + $_.Exception.Message)
}
}


# 卸载键 / 审计头备份：安装已成功，这两份 .reg 不再需要（只在回滚时有意义）。
# 不删的话每次升级都会在 rollback 目录里留两个 KB 级文件，长期看是噪音。
if ($uninstallKeyBackup -and (Test-Path -LiteralPath $uninstallKeyBackup)) {
    try {
        Remove-Item -LiteralPath $uninstallKeyBackup -Force -ErrorAction Stop
        T 'uninstall-key-backup' 'cleaned'
    } catch {
        Say ('  注意：卸载键备份未删除（可手工清理）: ' + $uninstallKeyBackup)
    }
}
if ($auditHeadBackup -and (Test-Path -LiteralPath $auditHeadBackup)) {
    try {
        Remove-Item -LiteralPath $auditHeadBackup -Force -ErrorAction Stop
        T 'audit-head-backup' 'cleaned'
    } catch {
        Say ('  注意：审计头备份未删除（可手工清理）: ' + $auditHeadBackup)
    }
}

# 换目录迁移：新版自检已通过，现在才删旧根。
# 只删"目标指向旧根"的快捷方式：同名路径刚被新版重建过，无差别删除会把新的也删掉。
if ($migrateFrom -and -not $WhatIf -and (Test-Path -LiteralPath $migrateFrom) -and
    -not $migrateFrom.Equals($InstallRoot, [StringComparison]::OrdinalIgnoreCase)) {
    $oldLinks = @(
        (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\AOOSTARController\AOOSTARController.lnk'),
        (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Startup\AOOSTARController.lnk'),
        (Join-Path $env:PUBLIC 'Desktop\AOOSTARController.lnk'),
        (Join-Path $env:USERPROFILE 'Desktop\AOOSTARController.lnk')
    )
    try {
        $lnkShell = New-Object -ComObject WScript.Shell
        foreach ($lnk in $oldLinks) {
            if (-not (Test-Path -LiteralPath $lnk)) { continue }
            try {
                $target = [string]$lnkShell.CreateShortcut($lnk).TargetPath
                if ($target -and $target.StartsWith($migrateFrom, [StringComparison]::OrdinalIgnoreCase)) {
                    Remove-Item -LiteralPath $lnk -Force -ErrorAction Stop
                    T 'migrate-cleanup' ('removed stale link ' + $lnk)
                }
            } catch { }
        }
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($lnkShell)
    } catch { }

    try {
        Remove-Item -LiteralPath $migrateFrom -Recurse -Force -ErrorAction Stop
        T 'migrate-cleanup' ('removed old root ' + $migrateFrom)
    } catch {
        Say ('  注意：旧安装目录未能删除，可手工清理 ' + $migrateFrom + ' :: ' + $_.Exception.Message)
    }
}

# 只有完整安装成功后才清理会话快捷方式备份；任何 Fail 都会保留它们供人工恢复。
if (-not $WhatIf) { Clear-AOOSTARControllerShortcutBackups }

if ($useTranscript) { try { Stop-Transcript | Out-Null } catch { } }

Say '== INSTALL OK'
Say ('   version=' + $version + ' mode=' + $manifest.mode)
Say ('   root=' + $(if ($clientLocation) { $clientLocation } else { $InstallRoot }) + ' files=' + $installed.Count + ' sizeKB=' + $estimatedKb)
Say ('   services=AOOSTARControllerGuardian(自动),AOOSTARControllerAgentService(手动)  ui+watchdog=' + $targetRoots['ui'])
Say ('   shortcut=' + $lnkPath)
Say ('   log=' + $logFile)
if ($WhatIf) { Say '   (WHATIF：以上为计划，未做任何修改)' }

# 显式释放单实例锁：进程退出虽然也会释放，但显式释放能让紧随其后的重试立刻成功
if ($script:installMutex) {
    if ($gotLock) { try { $script:installMutex.ReleaseMutex() } catch { } }
    try { $script:installMutex.Dispose() } catch { }
}
exit 0

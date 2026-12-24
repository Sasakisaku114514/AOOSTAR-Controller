# AOOSTARController 版本判定（与 src/AOOSTAR.Setup/UpgradePlan.cs 同口径）
#
# 为什么要有这份库：安装器有两个入口——Setup（C#，正常路径）与 install.cmd/install.ps1
# （运维、静默部署、旧快捷方式）。两边必须给出**同一个**结论，否则同一台机器从两个入口装
# 会得到两种语义（一个说"修复"、一个说"升级"），而回滚/快照的分支正是按它走的。
# 判定规则以 C# 那份为准，这里是逐条镜像；改一边必须改另一边（Tools 测试对两侧都有用例）。

# 展示记法 -> 可比较的数字记法：V0.05 是 0.0.5，不是 0.5.0.0。
# 只剥前导 V 会把 V0.05 解析成 0.5.0.0，于是它永远大于 0.0.6——降级就永远拦不住。
#
# 数字段必须用 NumberStyles.None 解析（2026-11-16 复核 MF5）：默认的 [int]::TryParse 接受
# 前导空白与前导符号（"V0. 5" 的 " 5"、"+5" 都能过），而 C# 的 UpgradePlan.NormalizeVersionText
# 用的是 int.TryParse(..., NumberStyles.None, InvariantCulture, ...)（全部拒绝）。
# 两侧口径不一致时，同一台机器从 Setup 与从 install.cmd 装会得到相反结论
# （一个判修复、一个判降级阻断），而回滚/快照分支正是按这个结论走的。
function ConvertTo-AOOSTARControllerVersionText {
    param([AllowNull()][string]$Text)

    if ([string]::IsNullOrWhiteSpace($Text)) { return '' }
    $t = $Text.Trim()
    if ($t.Length -lt 2 -or ($t[0] -ne 'V' -and $t[0] -ne 'v')) { return $t }

    $body = $t.Substring(1).Trim()
    $parts = $body.Split('.')
    if ($parts.Length -eq 2) {
        $major = 0
        $minor = 0
        $invariant = [System.Globalization.CultureInfo]::InvariantCulture
        $strict = [System.Globalization.NumberStyles]::None
        if ([int]::TryParse($parts[0], $strict, $invariant, [ref]$major) -and
            [int]::TryParse($parts[1], $strict, $invariant, [ref]$minor)) {
            return ('0.' + $major + '.' + $minor)
        }
    }

    return $body
}

# 展示/数字记法 -> 可比较的四段版本对象；不可解析返回 $null。
# 为什么必须补零：System.Version 把"没写的段"记成 -1，而 -1 < 0。于是三段 "0.4.6" 与四段
# "0.4.6.0" 比较得到 -1，同一个版本的两种合法写法被判成"包更新"（反向则误判降级阻断）。
# manifest 写 3 段、程序集版本常写 4 段，370 上同版本升级因此打了 mode=upgrade。
function ConvertTo-AOOSTARControllerVersionObject {
    param([AllowNull()][string]$Text)

    $v = $null
    if (-not [version]::TryParse((ConvertTo-AOOSTARControllerVersionText $Text), [ref]$v)) { return $null }

    $build = if ($v.Build -lt 0) { 0 } else { $v.Build }
    $revision = if ($v.Revision -lt 0) { 0 } else { $v.Revision }
    return (New-Object System.Version($v.Major, $v.Minor, $build, $revision))
}

# 版本比较：-1 / 0 / 1；任一侧不可解析返回 $null（调用方据此判"未知"，不得当 0 用）。
function Compare-AOOSTARControllerVersion {
    param(
        [AllowNull()][string]$Left,
        [AllowNull()][string]$Right
    )

    $l = ConvertTo-AOOSTARControllerVersionObject $Left
    $r = ConvertTo-AOOSTARControllerVersionObject $Right
    if ($null -eq $l -or $null -eq $r) { return $null }

    return $l.CompareTo($r)
}

# 判定本次安装语义。返回对象：
#   Kind  = fresh | upgrade | repair | downgrade-blocked | version-unknown-installed | version-unknown-package
#   Note  = 判定依据（进日志，不给用户看）
#   CanInstall = Kind 是否允许继续
function Get-AOOSTARControllerVersionState {
    param(
        [bool]$InstalledUsable,
        [AllowNull()][string]$InstalledVersion,
        [bool]$InstalledVersionUnknown,
        [AllowNull()][string]$PackageVersion,
        [bool]$PackageVersionUnknown,
        [bool]$Force
    )

    if (-not $InstalledUsable) {
        return [pscustomobject]@{ Kind = 'fresh'; Note = $null; CanInstall = $true }
    }

    # 顺序即风险顺序（SDS §3.2）：先确认两边都能比较，再比大小。
    if ($InstalledVersionUnknown) {
        if ($Force) { return [pscustomobject]@{ Kind = 'upgrade'; Note = 'forced-version-unknown'; CanInstall = $true } }
        return [pscustomobject]@{ Kind = 'version-unknown-installed'; Note = 'installed-version-unknown'; CanInstall = $false }
    }

    if ($null -eq (Compare-AOOSTARControllerVersion $InstalledVersion $InstalledVersion)) {
        if ($Force) { return [pscustomobject]@{ Kind = 'upgrade'; Note = 'forced-version-unknown'; CanInstall = $true } }
        return [pscustomobject]@{ Kind = 'version-unknown-installed'; Note = ('installed-version-unparsable=' + $InstalledVersion); CanInstall = $false }
    }

    if ($PackageVersionUnknown) {
        if ($Force) { return [pscustomobject]@{ Kind = 'upgrade'; Note = 'forced-version-unknown'; CanInstall = $true } }
        return [pscustomobject]@{ Kind = 'version-unknown-package'; Note = 'package-version-unknown'; CanInstall = $false }
    }

    $cmp = Compare-AOOSTARControllerVersion $PackageVersion $InstalledVersion
    if ($null -eq $cmp) {
        if ($Force) { return [pscustomobject]@{ Kind = 'upgrade'; Note = 'forced-version-unknown'; CanInstall = $true } }
        return [pscustomobject]@{ Kind = 'version-unknown-package'; Note = ('package-version-unparsable=' + $PackageVersion); CanInstall = $false }
    }

    if ($cmp -gt 0) { return [pscustomobject]@{ Kind = 'upgrade'; Note = $null; CanInstall = $true } }
    if ($cmp -eq 0) { return [pscustomobject]@{ Kind = 'repair'; Note = $null; CanInstall = $true } }
    return [pscustomobject]@{ Kind = 'downgrade-blocked'; Note = ('downgrade-blocked installed=' + $InstalledVersion + ' package=' + $PackageVersion); CanInstall = $false }
}

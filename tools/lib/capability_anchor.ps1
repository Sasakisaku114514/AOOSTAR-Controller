# 能力清单镜像锚校验（M12-A）：build / package / install / harness 共用同一实现。
#
# 为什么抽库：这段判定此前是各脚本里的内联语句，而内联语句无法被反向验收调用——
# 验收只能复制粘贴一份"应该一样的逻辑"来测，测的就不是真正跑在交付链上的代码。
# 抽成库之后 tools\verify_capability_anchor.ps1 直接 dot-source 这一份并断言异常消息，
# "命中不抛 / 不命中抛"两条路径都钉在真代码上（见 SDS v1.1 §2.1、§3.4）。
#
# 判据只有一条：capability.json 的 trust.imageSha256 必须包含**本次** ui\AOOSTARController.UI.exe 的
# SHA256。错锚比缺锚更危险——缺锚是显式的"未接入"，错锚则能装、能启动、服务 Running，
# 只在 hello 第 6 步被判 denied:image-hash-not-in-anchor，界面一条数据都读不到（V0.4.7 事故）。
function Get-CapabilityImageAnchors([string]$CapabilityPath) {
    $doc = Get-Content $CapabilityPath -Raw -Encoding utf8 | ConvertFrom-Json
    return @($doc.trust.imageSha256 | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() })
}

function Get-UiImageSha256([string]$DistOrInstallRoot) {
    $exe = Join-Path $DistOrInstallRoot 'ui\AOOSTARController.UI.exe'
    return (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-UiImageAnchored([string]$Root, [string]$CapabilityPath) {
    $ui = Get-UiImageSha256 $Root
    $anchors = Get-CapabilityImageAnchors $CapabilityPath
    if ($anchors -notcontains $ui) {
        throw ('锚与本次 UI 不匹配：ui=' + $ui + ' anchors=' + ($anchors -join ',') +
            '（用 build_release -Sign 重新产包；不要用 dist\capability\ 的陈旧件）')
    }
}

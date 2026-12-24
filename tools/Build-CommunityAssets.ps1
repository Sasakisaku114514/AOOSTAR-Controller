# Rebuild the unbranded Windows resources from geometric primitives.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assets = Join-Path $PSScriptRoot '..\src\AOOSTAR.UI\Assets'
function New-GaugeResource([int]$size, [bool]$wide, [bool]$light) {
    $width = if ($wide) { [int][math]::Round($size * 6398 / 1241) } else { $size }
    $bitmap = [Drawing.Bitmap]::new($width,$size)
    $canvas = [Drawing.Graphics]::FromImage($bitmap)
    $canvas.SmoothingMode = 'AntiAlias'
    $canvas.TextRenderingHint = 'AntiAliasGridFit'
    $canvas.ScaleTransform(($size / 100.0), ($size / 100.0))
    $accent = if ($light) { '#007B79' } else { '#88E2D5' }
    $label = if ($light) { '#16334D' } else { '#E7F4FF' }
    $brush = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml($label))
    $stroke = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml($accent),10)
    $stroke.StartCap = $stroke.EndCap = 'Round'
    $face = [Drawing.Font]::new('Segoe UI',42,[Drawing.FontStyle]::Bold,[Drawing.GraphicsUnit]::Pixel)
    $stream = [IO.MemoryStream]::new()
    try {
        $canvas.DrawArc($stroke,11,17,78,78,145,250)
        $canvas.DrawLine($stroke,50,58,69,39)
        $canvas.FillEllipse($brush,41,49,18,18)
        $canvas.FillRectangle($brush,32,81,36,7)
        if ($wide) { $canvas.DrawString('CONTROLLER',$face,$brush,110,20) }
        $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
        return ,$stream.ToArray()
    } finally {
        foreach ($item in $stream,$face,$brush,$stroke,$canvas,$bitmap) { $item.Dispose() }
    }
}
foreach ($theme in 'light','dark') {
    foreach ($name in 'brand','badge') {
        $bytes = New-GaugeResource 192 ($name -eq 'brand') ($theme -eq 'light')
        [IO.File]::WriteAllBytes((Join-Path $assets "$name-$theme.png"),$bytes)
    }
}
$sizes = 16,24,32,48,64,128,256
$icons = foreach ($size in $sizes) { New-GaugeResource $size $false $false }
$iconStream = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($iconStream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Length)
    $offset = 6 + 16 * $sizes.Length
    for ($i=0; $i -lt $sizes.Length; $i++) {
        $writer.Write([byte]($sizes[$i] % 256))
        $writer.Write([byte]($sizes[$i] % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$icons[$i].Length)
        $writer.Write([uint32]$offset)
        $offset += $icons[$i].Length
    }
    foreach ($icon in $icons) { $writer.Write([byte[]]$icon) }
    [IO.File]::WriteAllBytes((Join-Path $assets 'appicon.ico'),$iconStream.ToArray())
} finally {
    $writer.Dispose()
    $iconStream.Dispose()
}

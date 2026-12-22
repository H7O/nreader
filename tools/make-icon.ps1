<#
Draws the NReader app icon at several sizes and packs them into Assets\app.ico.
Run it again only if you want to change how the icon looks:

    pwsh tools\make-icon.ps1

Pass -PreviewPath to also save the 256px image as a PNG you can look at.
#>
param([string]$PreviewPath)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-RoundedRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $path = [System.Drawing.Drawing2D.GraphicsPath]::new()
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconPng([int]$s) {
    $bmp = [System.Drawing.Bitmap]::new($s, $s, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # Background: a rounded square with a soft indigo gradient.
    $inset = [single]($s * 0.03)
    $side = [single]($s - 2 * $inset)
    $bg = New-RoundedRect $inset $inset $side $side ([single]($s * 0.23))
    $rect = [System.Drawing.RectangleF]::new(0, 0, $s, $s)
    $top = [System.Drawing.Color]::FromArgb(255, 124, 137, 255)
    $bottom = [System.Drawing.Color]::FromArgb(255, 67, 83, 224)
    $grad = [System.Drawing.Drawing2D.LinearGradientBrush]::new($rect, $top, $bottom, [single]60)
    $g.FillPath($grad, $bg)

    # Speech bubble with a tail on the lower left.
    $white = [System.Drawing.SolidBrush]::new([System.Drawing.Color]::White)
    $bubble = New-RoundedRect ([single]($s * 0.19)) ([single]($s * 0.23)) ([single]($s * 0.62)) ([single]($s * 0.43)) ([single]($s * 0.11))
    $g.FillPath($white, $bubble)
    $tail = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new($s * 0.29, $s * 0.62),
        [System.Drawing.PointF]::new($s * 0.29, $s * 0.82),
        [System.Drawing.PointF]::new($s * 0.50, $s * 0.62))
    $g.FillPolygon($white, $tail)

    # Two lines of "text" inside the bubble. They turn to mush below 24px, so the small sizes skip them.
    if ($s -ge 24) {
        $pen = [System.Drawing.Pen]::new($bottom, [single]($s * 0.065))
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawLine($pen, [single]($s * 0.32), [single]($s * 0.375), [single]($s * 0.68), [single]($s * 0.375))
        $g.DrawLine($pen, [single]($s * 0.32), [single]($s * 0.515), [single]($s * 0.56), [single]($s * 0.515))
        $pen.Dispose()
    }

    $g.Dispose()
    $ms = [System.IO.MemoryStream]::new()
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($s in $sizes) { [pscustomobject]@{ Size = $s; Bytes = (New-IconPng $s) } }

# An .ico file is a small directory followed by the images. Windows accepts PNG data for every size.
$out = [System.IO.MemoryStream]::new()
$bw = [System.IO.BinaryWriter]::new($out)
$bw.Write([uint16]0)
$bw.Write([uint16]1)
$bw.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $dim = [byte]($img.Size -band 0xFF)   # 256 is written as 0
    $bw.Write($dim)
    $bw.Write($dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]$img.Bytes.Length)
    $bw.Write([uint32]$offset)
    $offset += $img.Bytes.Length
}
foreach ($img in $images) { $bw.Write([byte[]]$img.Bytes) }
$bw.Flush()

$assets = Join-Path (Split-Path $PSScriptRoot -Parent) 'Assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$icoPath = Join-Path $assets 'app.ico'
[System.IO.File]::WriteAllBytes($icoPath, $out.ToArray())
"Wrote $icoPath ($($out.Length) bytes, sizes: $($sizes -join ', '))"

if ($PreviewPath) {
    [System.IO.File]::WriteAllBytes($PreviewPath, ($images | Where-Object Size -eq 256).Bytes)
    "Wrote preview $PreviewPath"
}

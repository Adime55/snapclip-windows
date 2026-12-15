param(
    [string]$OutputPath = "src\SnapClip.App\Assets\SnapClip.ico"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$outDir = Split-Path -Parent $OutputPath
if ($outDir -and !(Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

function New-RoundedRectPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $gp.AddArc($x, $y, $d, $d, 180, 90)
    $gp.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $gp.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $gp.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $gp.CloseFigure()
    return $gp
}

function Render-IconPng([int]$px) {
    $bmp = New-Object System.Drawing.Bitmap $px, $px, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $pad = [float]($px * 0.06)
    $w = [float]($px - $pad * 2)
    $r = [float]($w * 0.24)
    $body = New-RoundedRectPath $pad $pad $w $w $r

    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.RectangleF $pad, $pad, $w, $w),
        [System.Drawing.Color]::FromArgb(255, 240, 242, 255),
        [System.Drawing.Color]::FromArgb(255, 255, 255, 255),
        45.0
    )
    $g.FillPath($grad, $body)

    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(140, 120, 112, 245), [Math]::Max(1.0, $px * 0.025))
    $g.DrawPath($borderPen, $body)

    # 后层玻璃卡片
    $b1 = New-RoundedRectPath ($px * 0.22) ($px * 0.20) ($px * 0.46) ($px * 0.40) ($px * 0.08)
    $b1Brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(75, 125, 115, 255))
    $g.FillPath($b1Brush, $b1)

    # 前层发光蓝紫液态玻璃主卡片
    $fx = [float]($px * 0.30)
    $fy = [float]($px * 0.34)
    $fw = [float]($px * 0.50)
    $fh = [float]($px * 0.44)
    $fPath = New-RoundedRectPath $fx $fy $fw $fh ($px * 0.09)
    $fGrad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.RectangleF $fx, $fy, $fw, $fh),
        [System.Drawing.Color]::FromArgb(255, 140, 130, 255),
        [System.Drawing.Color]::FromArgb(255, 94, 82, 245),
        45.0
    )
    $g.FillPath($fGrad, $fPath)

    # 卡片内高光条
    $lineBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(230, 255, 255, 255))
    $l1 = New-RoundedRectPath ($fx + $fw * 0.16) ($fy + $fh * 0.28) ($fw * 0.68) ($fh * 0.14) ($fh * 0.07)
    $l2 = New-RoundedRectPath ($fx + $fw * 0.16) ($fy + $fh * 0.56) ($fw * 0.46) ($fh * 0.14) ($fh * 0.07)
    $g.FillPath($lineBrush, $l1)
    $g.FillPath($lineBrush, $l2)

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()

    $ms.Dispose()
    $g.Dispose()
    $bmp.Dispose()
    return $bytes
}

$sizes = @(16, 32, 48, 64, 128, 256)
$pngList = @()
foreach ($s in $sizes) {
    $pngList += ,@($s, (Render-IconPng $s))
}

$fs = [System.IO.File]::Create($OutputPath)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$pngList.Count)

$offset = 6 + (16 * $pngList.Count)
foreach ($entry in $pngList) {
    $sz = [int]$entry[0]
    $data = [byte[]]$entry[1]
    $dimByte = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
    $bw.Write($dimByte)
    $bw.Write($dimByte)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$data.Length)
    $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($entry in $pngList) {
    $bw.Write([byte[]]$entry[1])
}
$bw.Flush()
$bw.Dispose()
$fs.Dispose()
Write-Host "Generated ICO: $OutputPath"

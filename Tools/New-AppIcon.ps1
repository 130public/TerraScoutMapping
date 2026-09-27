<#
.SYNOPSIS
    Regenerates Assets\TerraScout.ico from the same Segoe Fluent Icons glyph
    that MainWindow.xaml draws in the title bar.

.DESCRIPTION
    The taskbar icon and the in-app header icon have to stay in sync, so both
    are derived from one source of truth rather than hand-drawn twice. If you
    change the FontIcon glyph in MainWindow.xaml or TerraAccentColor in
    App.xaml, update the defaults below and re-run this script.

    Each size is rendered at high resolution and downscaled, rather than drawn
    directly at the target size. Drawing a glyph straight into a 16x16 box
    leaves it wherever the font's ascent/descent happens to put it, which is
    visibly off-centre; rendering large lets us measure the actual ink bounds
    and centre on those instead.

    Sizes <= 128 are stored as BMP/DIB entries and 256 as PNG, which is the
    layout the Windows shell expects.

.EXAMPLE
    pwsh -File Tools\New-AppIcon.ps1
#>
[CmdletBinding()]
param(
    # U+E826 "OfflineMaps" - folded map with a download arrow.
    [string] $Glyph = ([char]0xE826),
    [string] $FontName = 'Segoe Fluent Icons',
    # Must match TerraAccentColor in App.xaml.
    [string] $HexColor = '#FF6B35',
    [string] $OutPath = (Join-Path $PSScriptRoot '..\Assets\TerraScout.ico'),
    [int[]]  $Sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$installed = [System.Drawing.Text.InstalledFontCollection]::new()
if ($installed.Families.Name -notcontains $FontName) {
    throw "Font '$FontName' is not installed."
}

$color = [System.Drawing.ColorTranslator]::FromHtml($HexColor)

# Render the glyph once, large, then find its ink bounds.
$master = 1024
$bmp = [System.Drawing.Bitmap]::new($master, $master, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.Clear([System.Drawing.Color]::Transparent)
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias

$font = [System.Drawing.Font]::new($FontName, [single]($master * 0.7), [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$brush = [System.Drawing.SolidBrush]::new($color)
$fmt = [System.Drawing.StringFormat]::new()
$fmt.Alignment = [System.Drawing.StringAlignment]::Center
$fmt.LineAlignment = [System.Drawing.StringAlignment]::Center
$g.DrawString($Glyph, $font, $brush, [System.Drawing.RectangleF]::new(0, 0, $master, $master), $fmt)
$g.Dispose()

# Scan the alpha channel for the tight bounding box of drawn pixels.
$rect = [System.Drawing.Rectangle]::new(0, 0, $master, $master)
$data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$bytes = [byte[]]::new($data.Stride * $master)
[System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $bytes, 0, $bytes.Length)
$bmp.UnlockBits($data)

$minX = $master; $minY = $master; $maxX = -1; $maxY = -1
for ($y = 0; $y -lt $master; $y++) {
    $row = $y * $data.Stride
    for ($x = 0; $x -lt $master; $x++) {
        # BGRA little-endian, so alpha is the 4th byte of each pixel.
        if ($bytes[$row + $x * 4 + 3] -gt 8) {
            if ($x -lt $minX) { $minX = $x }
            if ($x -gt $maxX) { $maxX = $x }
            if ($y -lt $minY) { $minY = $y }
            if ($y -gt $maxY) { $maxY = $y }
        }
    }
}
if ($maxX -lt 0) { throw "Glyph rendered empty - is it present in $FontName?" }

# Square the box off around its centre so the glyph keeps its aspect ratio.
$inkW = $maxX - $minX + 1
$inkH = $maxY - $minY + 1
$side = [Math]::Max($inkW, $inkH)
$cx = $minX + $inkW / 2.0
$cy = $minY + $inkH / 2.0

$frames = @{}
foreach ($size in $Sizes) {
    # ~6% breathing room so strokes don't touch the icon edge.
    $pad = [Math]::Max(1.0, $size * 0.06)
    $target = $size - 2 * $pad
    $scale = $target / $side

    $out = [System.Drawing.Bitmap]::new($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $og = [System.Drawing.Graphics]::FromImage($out)
    $og.Clear([System.Drawing.Color]::Transparent)
    $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    $dw = $side * $scale
    $dx = ($size - $dw) / 2.0
    $src = [System.Drawing.RectangleF]::new([single]($cx - $side / 2.0), [single]($cy - $side / 2.0), [single]$side, [single]$side)
    $dst = [System.Drawing.RectangleF]::new([single]$dx, [single]$dx, [single]$dw, [single]$dw)
    $og.DrawImage($bmp, $dst, $src, [System.Drawing.GraphicsUnit]::Pixel)
    $og.Dispose()
    $frames[$size] = $out
}
$bmp.Dispose()

# --- Assemble the .ico container ---------------------------------------------
$payloads = @{}
foreach ($size in $Sizes) {
    $img = $frames[$size]
    if ($size -ge 256) {
        $ms = [System.IO.MemoryStream]::new()
        $img.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $payloads[$size] = $ms.ToArray()
        $ms.Dispose()
        continue
    }

    # 32bpp bottom-up DIB: BITMAPINFOHEADER, BGRA pixels, then a (zeroed) AND mask.
    $stride = $size * 4
    $maskStride = [int][Math]::Ceiling($size / 32.0) * 4
    $buf = [System.IO.MemoryStream]::new()
    $bw = [System.IO.BinaryWriter]::new($buf)
    $bw.Write([uint32]40)
    $bw.Write([int32]$size)
    $bw.Write([int32]($size * 2))   # height counts XOR + AND planes
    $bw.Write([uint16]1)
    $bw.Write([uint16]32)
    $bw.Write([uint32]0)            # BI_RGB
    $bw.Write([uint32]($stride * $size + $maskStride * $size))
    $bw.Write([int32]0); $bw.Write([int32]0)
    $bw.Write([uint32]0); $bw.Write([uint32]0)

    $r = [System.Drawing.Rectangle]::new(0, 0, $size, $size)
    $d = $img.LockBits($r, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $px = [byte[]]::new($d.Stride * $size)
    [System.Runtime.InteropServices.Marshal]::Copy($d.Scan0, $px, 0, $px.Length)
    $img.UnlockBits($d)

    for ($y = $size - 1; $y -ge 0; $y--) {
        $bw.Write($px, $y * $d.Stride, $stride)
    }
    $bw.Write([byte[]]::new($maskStride * $size))
    $bw.Flush()
    $payloads[$size] = $buf.ToArray()
    $buf.Dispose()
}

$dir = Split-Path -Parent $OutPath
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

$fs = [System.IO.File]::Create($OutPath)
$w = [System.IO.BinaryWriter]::new($fs)
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$Sizes.Count)

$offset = 6 + 16 * $Sizes.Count
foreach ($size in $Sizes) {
    $dim = if ($size -ge 256) { 0 } else { $size }
    $w.Write([byte]$dim)    # width  (0 means 256)
    $w.Write([byte]$dim)    # height (0 means 256)
    $w.Write([byte]0)       # palette count
    $w.Write([byte]0)       # reserved
    $w.Write([uint16]1)     # colour planes
    $w.Write([uint16]32)    # bits per pixel
    $w.Write([uint32]$payloads[$size].Length)
    $w.Write([uint32]$offset)
    $offset += $payloads[$size].Length
}
foreach ($size in $Sizes) { $w.Write($payloads[$size]) }
$w.Flush(); $fs.Close()

foreach ($size in $Sizes) { $frames[$size].Dispose() }

$resolved = (Resolve-Path $OutPath).Path
Write-Host "Wrote $resolved ($((Get-Item $resolved).Length) bytes, $($Sizes.Count) sizes: $($Sizes -join ', '))"

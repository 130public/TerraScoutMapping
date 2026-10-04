<#
.SYNOPSIS
    Regenerates the MSIX tile and splash images in Assets\Package.

.DESCRIPTION
    Same source of truth as the taskbar icon: the Segoe Fluent Icons glyph that
    MainWindow.xaml draws in the title bar. Keep the defaults here in sync with
    Tools\New-AppIcon.ps1, otherwise the Start tile and the taskbar drift apart.

    The glyph is rendered once at high resolution and its ink bounds measured,
    then composited into each target size. Drawing straight into a small box
    leaves the glyph wherever the font's ascent and descent happen to put it,
    which is visibly off-centre.

    Images are transparent; the manifest's BackgroundColor shows through. Wide
    and splash images keep the glyph square and centred rather than stretching
    it to the frame.

.EXAMPLE
    pwsh -NoProfile -File Tools\New-PackageAssets.ps1
#>
[CmdletBinding()]
param(
    # U+E826 "OfflineMaps" - folded map with a download arrow.
    [string] $Glyph = ([char]0xE826),
    [string] $FontName = 'Segoe Fluent Icons',
    # Must match TerraAccentColor in App.xaml.
    [string] $HexColor = '#FF6B35',
    [string] $OutDir
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# $PSScriptRoot is not bound yet while param defaults are evaluated under -File.
if (-not $OutDir) { $OutDir = Join-Path $PSScriptRoot '..\Assets\Package' }
Add-Type -AssemblyName System.Drawing

$installed = [System.Drawing.Text.InstalledFontCollection]::new()
if ($installed.Families.Name -notcontains $FontName) {
    throw "Font '$FontName' is not installed."
}

# Width, height, and the fraction of the shorter side the glyph should occupy.
# Tiles carry a larger glyph than the splash screen, which reads better with
# more air around it.
$targets = @(
    @{ Name = 'Square44x44Logo.png';   W = 44;  H = 44;  Fill = 0.70 },
    @{ Name = 'Square71x71Logo.png';   W = 71;  H = 71;  Fill = 0.62 },
    @{ Name = 'Square150x150Logo.png'; W = 150; H = 150; Fill = 0.62 },
    @{ Name = 'Square310x310Logo.png'; W = 310; H = 310; Fill = 0.56 },
    @{ Name = 'Wide310x150Logo.png';   W = 310; H = 150; Fill = 0.62 },
    @{ Name = 'StoreLogo.png';         W = 50;  H = 50;  Fill = 0.70 },
    @{ Name = 'SplashScreen.png';      W = 620; H = 300; Fill = 0.46 }
)

$color = [System.Drawing.ColorTranslator]::FromHtml($HexColor)

# --- Render the glyph once, large, then find its ink bounds -------------------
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

# Square the ink box off around its centre so the glyph keeps its aspect ratio.
$inkW = $maxX - $minX + 1
$inkH = $maxY - $minY + 1
$side = [Math]::Max($inkW, $inkH)
$cx = $minX + $inkW / 2.0
$cy = $minY + $inkH / 2.0
$src = [System.Drawing.RectangleF]::new(
    [single]($cx - $side / 2.0), [single]($cy - $side / 2.0), [single]$side, [single]$side)

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }

foreach ($t in $targets) {
    $draw = [Math]::Round([Math]::Min($t.W, $t.H) * $t.Fill)

    $out = [System.Drawing.Bitmap]::new([int]$t.W, [int]$t.H, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $og = [System.Drawing.Graphics]::FromImage($out)
    $og.Clear([System.Drawing.Color]::Transparent)
    $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    $dst = [System.Drawing.RectangleF]::new(
        [single](($t.W - $draw) / 2.0), [single](($t.H - $draw) / 2.0), [single]$draw, [single]$draw)
    $og.DrawImage($bmp, $dst, $src, [System.Drawing.GraphicsUnit]::Pixel)
    $og.Dispose()

    $path = Join-Path $OutDir $t.Name
    $out.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $out.Dispose()

    Write-Host ("Wrote {0,-24} {1}x{2}" -f $t.Name, $t.W, $t.H)
}

$bmp.Dispose()
Write-Host "Package assets written to $((Resolve-Path $OutDir).Path)"

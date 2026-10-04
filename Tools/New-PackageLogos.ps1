<#
.SYNOPSIS
    Regenerates the MSIX tile and logo PNGs in Assets\Package from the same
    Segoe Fluent Icons glyph that Assets\TerraScout.ico and the title bar use.

.DESCRIPTION
    An MSIX manifest has to point at real PNGs for the Start tile, taskbar and
    Store logo, and they must match the app's identity everywhere else. Rather
    than hand-export a dozen sizes, this renders the glyph once at high
    resolution, measures its ink bounds and composites it centred into every
    required asset - the same technique Tools\New-AppIcon.ps1 uses for the .ico,
    so the two never drift apart.

    Tiles are drawn on a transparent background. The manifest's BackgroundColor
    supplies the plate behind them, which lets Windows apply its own light/dark
    and high-contrast treatment instead of baking one in.

.EXAMPLE
    pwsh -File Tools\New-PackageLogos.ps1
#>
[CmdletBinding()]
param(
    # U+E826 "OfflineMaps" - must match Tools\New-AppIcon.ps1.
    [string] $Glyph = ([char]0xE826),
    [string] $FontName = 'Segoe Fluent Icons',
    # Must match TerraAccentColor in App.xaml.
    [string] $HexColor = '#FF6B35',
    [string] $OutDir = (Join-Path $PSScriptRoot '..\Assets\Package')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# Every asset the Package.appxmanifest references, plus the scale variants
# Windows picks up by filename convention. Keep this list and the manifest in
# step: a missing file fails packaging, an unreferenced one just bloats it.
$assets = @(
    @{ Name = 'StoreLogo.png';                                  W = 50;   H = 50 }
    @{ Name = 'StoreLogo.scale-200.png';                        W = 100;  H = 100 }
    @{ Name = 'Square44x44Logo.png';                            W = 44;   H = 44 }
    @{ Name = 'Square44x44Logo.scale-200.png';                  W = 88;   H = 88 }
    @{ Name = 'Square44x44Logo.targetsize-24_altform-unplated.png'; W = 24; H = 24 }
    @{ Name = 'Square71x71Logo.png';                            W = 71;   H = 71 }
    @{ Name = 'Square71x71Logo.scale-200.png';                  W = 142;  H = 142 }
    @{ Name = 'Square150x150Logo.png';                          W = 150;  H = 150 }
    @{ Name = 'Square150x150Logo.scale-200.png';                W = 300;  H = 300 }
    @{ Name = 'Square310x310Logo.png';                          W = 310;  H = 310 }
    @{ Name = 'Wide310x150Logo.png';                            W = 310;  H = 150 }
    @{ Name = 'Wide310x150Logo.scale-200.png';                  W = 620;  H = 300 }
    @{ Name = 'SplashScreen.png';                               W = 620;  H = 300 }
    @{ Name = 'SplashScreen.scale-200.png';                     W = 1240; H = 600 }
)

$installed = [System.Drawing.Text.InstalledFontCollection]::new()
if ($installed.Families.Name -notcontains $FontName) {
    throw "Font '$FontName' is not installed."
}

$color = [System.Drawing.ColorTranslator]::FromHtml($HexColor)

# Render the glyph once, large, then find its ink bounds. Drawing straight into
# a small box leaves the glyph wherever the font's ascent/descent puts it,
# which is visibly off-centre at tile sizes.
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
$src = [System.Drawing.RectangleF]::new([single]($cx - $side / 2.0), [single]($cy - $side / 2.0), [single]$side, [single]$side)

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }

foreach ($asset in $assets) {
    $w = [int]$asset.W
    $h = [int]$asset.H

    # Windows draws its own padding around tile content, so the glyph occupies
    # a fraction of the shorter edge rather than filling the asset edge to edge.
    # Square44x44 is the taskbar/Start list icon and reads better nearly full
    # bleed; the big tiles need the breathing room the design guidance assumes.
    $fill = if ($w -eq $h -and $w -le 50) { 0.88 } else { 0.60 }
    $target = [Math]::Min($w, $h) * $fill

    $out = [System.Drawing.Bitmap]::new($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $og = [System.Drawing.Graphics]::FromImage($out)
    $og.Clear([System.Drawing.Color]::Transparent)
    $og.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $og.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

    $dst = [System.Drawing.RectangleF]::new(
        [single](($w - $target) / 2.0),
        [single](($h - $target) / 2.0),
        [single]$target,
        [single]$target)
    $og.DrawImage($bmp, $dst, $src, [System.Drawing.GraphicsUnit]::Pixel)
    $og.Dispose()

    $path = Join-Path $OutDir $asset.Name
    $out.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $out.Dispose()
}

$bmp.Dispose()
Write-Host "Wrote $($assets.Count) package logos to $((Resolve-Path $OutDir).Path)"

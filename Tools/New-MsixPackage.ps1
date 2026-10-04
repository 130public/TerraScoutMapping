<#
.SYNOPSIS
    Publishes TerraScout and packs it into a signed MSIX.

.DESCRIPTION
    There is no Visual Studio on the build machines, so the MSBuild appx targets
    are unavailable. This drives the Windows SDK tools directly instead:

      dotnet publish  -> self-contained payload in obj\msix\<rid>
      makeappx pack   -> dist\msix\TerraScout-<version>-<arch>.msix
      signtool sign   -> signed with the certificate you pass in

    Signing is optional here but mandatory for installing: an unsigned MSIX
    cannot be added to Windows. Run Tools\New-SigningCert.ps1 once to get a
    development certificate and its thumbprint.

.EXAMPLE
    pwsh -NoProfile -File Tools\New-MsixPackage.ps1 -CertThumbprint ABC123...

.EXAMPLE
    pwsh -NoProfile -File Tools\New-MsixPackage.ps1 -Rid win-x64 -Version 1.1.0.0 -PfxPath C:\keys\dev.pfx
#>
[CmdletBinding()]
param(
    [ValidateSet('win-arm64', 'win-x64')]
    [string] $Rid = 'win-arm64',

    [string] $Configuration = 'Release',

    # Identity version in the manifest. Must be four parts.
    [string] $Version = '1.0.0.0',

    [string] $OutDir,

    # Sign with a certificate already in a certificate store.
    [string] $CertThumbprint,

    # ...or with a .pfx on disk.
    [string] $PfxPath,
    [securestring] $PfxPassword,

    [string] $TimestampUrl = 'http://timestamp.digicert.com',

    # Reuse the payload from a previous run.
    [switch] $SkipPublish
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "-Version must have four parts, e.g. 1.0.0.0 (got '$Version')."
}

$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
$manifestSource = Join-Path $repo 'Package.appxmanifest'
if (-not (Test-Path $manifestSource)) { throw "Missing $manifestSource" }

if (-not $OutDir) { $OutDir = Join-Path $repo 'dist\msix' }
$staging = Join-Path $repo "obj\msix\$Rid"

# MSBuild platform name and the manifest's architecture token differ in case
# and spelling, so derive both from the runtime identifier.
switch ($Rid) {
    'win-arm64' { $platform = 'ARM64'; $arch = 'arm64' }
    'win-x64'   { $platform = 'x64';   $arch = 'x64' }
}

# --- Locate the Windows SDK tools -------------------------------------------
# Prefer binaries matching the host so they run natively; the x86 set works
# everywhere as a fallback.
$hostPref = switch ($env:PROCESSOR_ARCHITECTURE) {
    'ARM64' { @('arm64', 'x64', 'x86') }
    'AMD64' { @('x64', 'x86') }
    default { @('x86') }
}
$sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$toolDir = $null
if (Test-Path $sdkRoot) {
    $versions = Get-ChildItem $sdkRoot -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending
    foreach ($v in $versions) {
        foreach ($a in $hostPref) {
            $candidate = Join-Path $v.FullName $a
            if (Test-Path (Join-Path $candidate 'makeappx.exe')) {
                $toolDir = $candidate
                break
            }
        }
        if ($toolDir) { break }
    }
}
if (-not $toolDir) {
    throw 'Could not find makeappx.exe. Install the Windows 10/11 SDK.'
}
$makeappx = Join-Path $toolDir 'makeappx.exe'
$signtool = Join-Path $toolDir 'signtool.exe'
Write-Host "SDK tools   : $toolDir"

function Invoke-Tool {
    param([string] $Exe, [string[]] $Arguments)
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$(Split-Path -Leaf $Exe) failed with exit code $LASTEXITCODE."
    }
}

# --- Publish the payload -----------------------------------------------------
if (-not $SkipPublish) {
    # A running instance keeps a lock on the output and the resulting MSB3027
    # never mentions the app, so clear it first.
    Get-Process TerraScout -ErrorAction SilentlyContinue |
        ForEach-Object { Stop-Process -Id $_.Id -Force }

    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }

    Write-Host "Publishing  : $Configuration $Rid (this takes several minutes)"
    Invoke-Tool 'dotnet' @(
        'publish', (Join-Path $repo 'TerraScout.csproj'),
        '-c', $Configuration,
        '-r', $Rid,
        '--self-contained', 'true',
        "-p:Platform=$platform",
        '-o', $staging
    )
}
if (-not (Test-Path (Join-Path $staging 'TerraScout.exe'))) {
    throw "No payload in $staging - run without -SkipPublish."
}

# Symbols roughly double the package size and are of no use to an installed app.
Get-ChildItem $staging -Filter *.pdb -Recurse | Remove-Item -Force

# --- Manifest ----------------------------------------------------------------
# Identity carries values that only exist at packaging time, so stamp them into
# a copy rather than keeping duplicates in the checked-in template.
$xml = [xml](Get-Content $manifestSource)
$identity = $xml.Package.Identity
$identity.Version = $Version
$identity.ProcessorArchitecture = $arch
$manifestPath = Join-Path $staging 'AppxManifest.xml'
$xml.Save($manifestPath)
Write-Host "Identity    : $($identity.Name) $Version $arch, publisher $($identity.Publisher)"

# --- Resources ---------------------------------------------------------------
# The build already emits TerraScout.pri, which indexes the whole payload -
# compiled XAML, the Windows App SDK assets, and the package images. A package
# is resolved through resources.pri at its root instead, so that file simply
# becomes resources.pri.
#
# Re-indexing the folder with `makepri new` instead fails: the folder indexer
# and the PRI indexer both pick up files such as
# Microsoft.UI.Xaml\Assets\NoiseAsset_256X256_PNG.png and makepri rejects the
# duplicate (PRI175 / PRI277). The root resource map in TerraScout.pri is named
# after the assembly, which is why <Identity Name> must stay "TerraScout".
$appPri = Join-Path $staging 'TerraScout.pri'
if (-not (Test-Path $appPri)) {
    throw "TerraScout.pri is missing from the payload. EnableMsixTooling must be true in TerraScout.csproj."
}
Move-Item $appPri (Join-Path $staging 'resources.pri') -Force

# --- Pack --------------------------------------------------------------------
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }
$msix = Join-Path $OutDir "TerraScout-$Version-$arch.msix"
Invoke-Tool $makeappx @('pack', '/d', $staging, '/p', $msix, '/o')

# --- Sign --------------------------------------------------------------------
if ($CertThumbprint -or $PfxPath) {
    if (-not (Test-Path $signtool)) { throw "signtool.exe not found in $toolDir." }

    $signArgs = @('sign', '/fd', 'SHA256')
    if ($CertThumbprint) {
        $signArgs += @('/sha1', $CertThumbprint)
    }
    else {
        if (-not (Test-Path $PfxPath)) { throw "No such file: $PfxPath" }
        $signArgs += @('/f', $PfxPath)
        if ($PfxPassword) {
            $plain = [System.Net.NetworkCredential]::new('', $PfxPassword).Password
            $signArgs += @('/p', $plain)
        }
    }
    if ($TimestampUrl) { $signArgs += @('/tr', $TimestampUrl, '/td', 'SHA256') }
    $signArgs += $msix

    try {
        Invoke-Tool $signtool $signArgs
    }
    catch {
        if ($TimestampUrl) {
            # Timestamping needs network access; the package is still valid for
            # sideloading without it, it just stops being trusted once the
            # certificate expires.
            Write-Warning "Signing with a timestamp failed ($_). Retrying without one."
            $retry = $signArgs | Where-Object { $_ -notin @('/tr', $TimestampUrl, '/td', 'SHA256') }
            Invoke-Tool $signtool $retry
        }
        else { throw }
    }
    Write-Host 'Signed.'
}
else {
    Write-Warning 'Not signed - Windows cannot install this package. Pass -CertThumbprint or -PfxPath.'
}

$sizeMb = [Math]::Round((Get-Item $msix).Length / 1MB, 1)
Write-Host ''
Write-Host "Package     : $msix ($sizeMb MB)"
Write-Host "Install with: Add-AppxPackage -Path '$msix'"

<#
.SYNOPSIS
    Builds a single .msixbundle containing the x64 and ARM64 builds of
    TerraScout, and optionally signs it for sideloading.

.DESCRIPTION
    TerraScout ships unpackaged by default - TerraScout.csproj pins
    WindowsPackageType to None - so packaging is a separate, opt-in build rather
    than something `dotnet publish` does on its own. This script overrides that
    property on the command line, publishes once per architecture, and merges
    the resulting packages with MakeAppx.

    Each architecture is published self-contained, so a package carries both the
    .NET runtime and the Windows App SDK and installs on a machine with neither.
    Windows picks the matching package out of the bundle at install time, which
    is the point of bundling: one artifact to hand out, native code on both an
    x64 desktop and an ARM64 Surface.

    No Visual Studio or MSIX packaging workload is required. The packaging
    targets come from the Microsoft.Windows.SDK.BuildTools.MSIX package that the
    Windows App SDK reference already pulls in; MakeAppx and SignTool come from
    the Windows 10/11 SDK under Program Files (x86)\Windows Kits\10.

.PARAMETER Architectures
    Which architectures to put in the bundle. Both by default - a single-entry
    list still produces a valid bundle, which is useful for a quick local check.

.PARAMETER SelfSign
    Signs the bundle with a self-signed certificate created on demand in the
    current user's store, and exports the matching .cer next to it. Enough to
    install locally; not enough for anyone else to install without trusting that
    certificate first.

.PARAMETER CertificatePath
    Signs with an existing .pfx instead. Its subject must match the Publisher in
    Package.appxmanifest exactly, or Windows refuses the install.

.EXAMPLE
    pwsh -File Tools\Build-Msix.ps1

.EXAMPLE
    pwsh -File Tools\Build-Msix.ps1 -SelfSign

.EXAMPLE
    pwsh -File Tools\Build-Msix.ps1 -CertificatePath cert.pfx -CertificatePassword (Read-Host -AsSecureString)
#>
[CmdletBinding(DefaultParameterSetName = 'Unsigned')]
param(
    [ValidateSet('x64', 'arm64')]
    [string[]] $Architectures = @('x64', 'arm64'),

    [string] $Configuration = 'Release',

    [string] $OutDir = (Join-Path $PSScriptRoot '..\dist\msix'),

    [Parameter(ParameterSetName = 'SelfSigned')]
    [switch] $SelfSign,

    [Parameter(ParameterSetName = 'Signed', Mandatory = $true)]
    [string] $CertificatePath,

    [Parameter(ParameterSetName = 'Signed')]
    [securestring] $CertificatePassword
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repoRoot 'TerraScout.csproj'
$manifest = Join-Path $repoRoot 'Package.appxmanifest'

# --- Version ----------------------------------------------------------------
# The manifest is the identity Windows sees and the csproj is what the assembly
# reports, so a mismatch ships a package whose version lies about its contents.
# Catch it here rather than after the artifact is already published.
$projectVersion = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Where-Object { $_ }
if (-not $projectVersion) { throw "No <Version> found in $project." }
$manifestVersion = ([xml](Get-Content $manifest)).Package.Identity.Version

# MSIX versions are always four parts; <Version> in the csproj is normally three.
$normalized = [Version]::new($projectVersion)
$expected = '{0}.{1}.{2}.0' -f $normalized.Major, $normalized.Minor, [Math]::Max($normalized.Build, 0)
if ($manifestVersion -ne $expected) {
    throw "Version mismatch: TerraScout.csproj is $projectVersion (expects $expected in the manifest) but Package.appxmanifest is $manifestVersion. Update both."
}
$version = $manifestVersion

$publisher = ([xml](Get-Content $manifest)).Package.Identity.Publisher

# --- Windows SDK tools ------------------------------------------------------
function Get-SdkTool {
    param([Parameter(Mandatory = $true)][string] $Name)

    $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path $root)) { throw "Windows SDK not found at $root. Install the Windows 10/11 SDK." }

    # Prefer a host-architecture build, but any flavour of these tools runs fine
    # under emulation, so an x64-only SDK install on an ARM64 box still works.
    $hostArch = switch ($env:PROCESSOR_ARCHITECTURE) {
        'ARM64' { @('arm64', 'x64', 'x86') }
        'AMD64' { @('x64', 'x86') }
        default { @('x86', 'x64') }
    }

    $versions = Get-ChildItem $root -Directory |
        Where-Object { $_.Name -match '^10\.' } |
        Sort-Object { [Version]$_.Name } -Descending

    foreach ($v in $versions) {
        foreach ($arch in $hostArch) {
            $candidate = Join-Path $v.FullName "$arch\$Name"
            if (Test-Path $candidate) { return $candidate }
        }
    }

    throw "$Name not found under $root. Install the Windows SDK's 'Windows SDK Signing Tools' component."
}

$makeappx = Get-SdkTool 'makeappx.exe'

# --- Publish each architecture ----------------------------------------------
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

$packagesDir = Join-Path $OutDir 'packages'
$stageDir = Join-Path $OutDir 'bundle-stage'
New-Item -ItemType Directory -Force -Path $packagesDir, $stageDir | Out-Null

foreach ($arch in $Architectures) {
    Write-Host "==> Publishing $arch package" -ForegroundColor Cyan

    # Platform has to be passed alongside the RID: it is what the packaging
    # targets read to stamp ProcessorArchitecture into the package identity,
    # and getting it wrong produces two packages that collide in the bundle.
    $platform = if ($arch -eq 'arm64') { 'ARM64' } else { 'x64' }

    $publishArgs = @(
        'publish', $project
        '-c', $Configuration
        '-r', "win-$arch"
        '--self-contained', 'true'
        "-p:Platform=$platform"
        '-p:WindowsPackageType=MSIX'
        '-p:PublishAppxPackage=true'
        '-p:UapAppxPackageBuildMode=SideloadOnly'
        # Signing happens once over the finished bundle, so the per-architecture
        # packages are left unsigned; the bundle signature covers them.
        '-p:AppxPackageSigningEnabled=false'
        # Never: the bundle is assembled below from both architectures. Letting
        # the targets bundle would produce one single-architecture bundle per
        # publish, which is the opposite of what this script is for.
        '-p:AppxBundle=Never'
        "-p:AppxPackageDir=$packagesDir\"
    )

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for win-$arch." }
}

$built = @(Get-ChildItem $packagesDir -Recurse -Filter '*.msix')
if ($built.Count -ne $Architectures.Count) {
    throw "Expected $($Architectures.Count) package(s) but found $($built.Count) under $packagesDir."
}
$built | Copy-Item -Destination $stageDir -Force

# --- Bundle -----------------------------------------------------------------
Write-Host "==> Bundling $($built.Count) package(s)" -ForegroundColor Cyan
$bundle = Join-Path $OutDir "TerraScout_$version.msixbundle"
& $makeappx bundle /d $stageDir /p $bundle /bv $version /o
if ($LASTEXITCODE -ne 0) { throw 'MakeAppx bundle failed.' }

Remove-Item $stageDir -Recurse -Force
$built | Copy-Item -Destination $OutDir -Force

# --- Sign -------------------------------------------------------------------
if ($SelfSign -or $CertificatePath) {
    $signtool = Get-SdkTool 'signtool.exe'
    # SHA256 throughout: the appx/msix signature format rejects SHA1 digests on
    # anything Windows 10 will install.
    $signArgs = @('sign', '/fd', 'SHA256')

    if ($SelfSign) {
        # The certificate subject is part of package identity, so it has to be
        # the manifest's Publisher string verbatim.
        $existing = Get-ChildItem Cert:\CurrentUser\My |
            Where-Object { $_.Subject -eq $publisher -and $_.NotAfter -gt (Get-Date) } |
            Sort-Object NotAfter -Descending |
            Select-Object -First 1

        if (-not $existing) {
            Write-Host "==> Creating self-signed certificate for $publisher" -ForegroundColor Cyan
            $existing = New-SelfSignedCertificate -Type CodeSigningCert -Subject $publisher `
                -CertStoreLocation Cert:\CurrentUser\My -KeyUsage DigitalSignature `
                -FriendlyName 'TerraScout sideloading (self-signed)' -NotAfter (Get-Date).AddYears(3) `
                -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        }

        $cerPath = Join-Path $OutDir 'TerraScout.cer'
        Export-Certificate -Cert $existing -FilePath $cerPath -Force | Out-Null
        $signArgs += @('/sha1', $existing.Thumbprint)
    }
    else {
        if (-not (Test-Path $CertificatePath)) { throw "Certificate not found: $CertificatePath" }
        $signArgs += @('/f', (Resolve-Path $CertificatePath).Path)
        if ($CertificatePassword) {
            $plain = [System.Net.NetworkCredential]::new('', $CertificatePassword).Password
            $signArgs += @('/p', $plain)
        }
    }

    Write-Host '==> Signing bundle' -ForegroundColor Cyan
    & $signtool @signArgs $bundle
    if ($LASTEXITCODE -ne 0) { throw 'SignTool failed.' }
}

$size = [Math]::Round((Get-Item $bundle).Length / 1MB, 1)
Write-Host ''
Write-Host "Bundle: $bundle ($size MB)" -ForegroundColor Green
foreach ($p in Get-ChildItem $OutDir -Filter '*.msix') {
    Write-Host "  contains $($p.Name) ($([Math]::Round($p.Length / 1MB, 1)) MB)"
}
if ($SelfSign) {
    Write-Host ''
    Write-Host 'Self-signed. Before installing, trust the certificate once, from an elevated prompt:'
    Write-Host "  Import-Certificate -FilePath '$(Join-Path $OutDir 'TerraScout.cer')' -CertStoreLocation Cert:\LocalMachine\TrustedPeople"
}
elseif (-not $CertificatePath) {
    Write-Host ''
    Write-Host 'Unsigned - Windows will not install it as-is. Re-run with -SelfSign, or sign with a real certificate.' -ForegroundColor Yellow
}

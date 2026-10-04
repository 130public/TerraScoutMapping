<#
.SYNOPSIS
    Creates a self-signed code-signing certificate for sideloading the MSIX.

.DESCRIPTION
    Windows will not install an MSIX unless it is signed, and the certificate's
    subject must match the Publisher in Package.appxmanifest exactly.

    This produces a development certificate only - it is not trusted by anyone
    else's machine. For distribution beyond your own devices, use a real code
    signing certificate and set -Subject to match it, then update the Publisher
    attribute in Package.appxmanifest to the same string.

    The .pfx holds the private key. It is written outside the repo by default
    and .gitignore excludes *.pfx and *.cer regardless - never commit either.

.EXAMPLE
    pwsh -NoProfile -File Tools\New-SigningCert.ps1
    # then, from an elevated prompt:
    Import-Certificate -FilePath $HOME\.terrascout\TerraScoutDev.cer `
        -CertStoreLocation Cert:\LocalMachine\TrustedPeople
#>
[CmdletBinding()]
param(
    # Must match <Identity Publisher="..."> in Package.appxmanifest.
    [string] $Subject = 'CN=TerraScout Dev',
    [string] $OutDir,
    [int] $ValidYears = 3,
    [securestring] $Password
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $OutDir) { $OutDir = Join-Path $HOME '.terrascout' }
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }

$cert = New-SelfSignedCertificate `
    -Type CodeSigningCert `
    -Subject $Subject `
    -KeyUsage DigitalSignature `
    -FriendlyName 'TerraScout MSIX signing (development)' `
    -CertStoreLocation 'Cert:\CurrentUser\My' `
    -NotAfter (Get-Date).AddYears($ValidYears) `
    -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}Subject Type:End Entity')

$cerPath = Join-Path $OutDir 'TerraScoutDev.cer'
$pfxPath = Join-Path $OutDir 'TerraScoutDev.pfx'

Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null

if (-not $Password) {
    $Password = Read-Host -AsSecureString 'Password to protect the .pfx (press Enter to skip the .pfx)'
}
if ($Password.Length -gt 0) {
    Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $Password | Out-Null
    Write-Host "Private key : $pfxPath"
}

Write-Host "Thumbprint  : $($cert.Thumbprint)"
Write-Host "Public cert : $cerPath"
Write-Host ''
Write-Host 'Trust it once, from an ELEVATED PowerShell prompt:'
Write-Host "  Import-Certificate -FilePath '$cerPath' -CertStoreLocation Cert:\LocalMachine\TrustedPeople"
Write-Host ''
Write-Host 'Then build a signed package with:'
Write-Host "  pwsh -NoProfile -File Tools\New-MsixPackage.ps1 -CertThumbprint $($cert.Thumbprint)"

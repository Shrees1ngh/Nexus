# Creates a self-signed development certificate matching AppxManifest.xml Publisher ("CN=Nexus Development").
# Outputs PFX and CER files under dist/windows/msix/ (ignored by Git).
# Does NOT install the certificate into the Windows Trusted People store automatically.

param(
    [string]$Subject = "CN=Nexus Development",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $repoRoot "dist\windows\msix"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$pfxPath = Join-Path $OutDir "NexusDev.pfx"
$cerPath = Join-Path $OutDir "NexusDev.cer"
$password = ConvertTo-SecureString -String "nexus-dev-local" -Force -AsPlainText

$cert = New-SelfSignedCertificate `
    -Type Custom `
    -Subject $Subject `
    -KeyUsage DigitalSignature `
    -FriendlyName "Nexus Local Dev MSIX" `
    -CertStoreLocation "Cert:\CurrentUser\My" `
    -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")

Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $password | Out-Null
Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null

Write-Host "Created development certificate:"
Write-Host "  PFX: $pfxPath"
Write-Host "  CER: $cerPath"
Write-Host ""
Write-Host "To trust this cert on your PC before sideloading the MSIX, run in an elevated PowerShell:"
Write-Host "  Import-Certificate -FilePath `"$cerPath`" -CertStoreLocation Cert:\LocalMachine\TrustedPeople"

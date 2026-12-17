param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "dist\windows\publish\Nexus.Desktop-$Runtime"
}

if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}

Write-Host "Publishing Nexus.Desktop ($Configuration, $Runtime, self-contained)..."
dotnet publish (Join-Path $repoRoot "windows\src\Nexus.Desktop\Nexus.Desktop.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:PublishTrimmed=false `
    -o $OutputDir

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exePath = Join-Path $OutputDir "Nexus.Desktop.exe"
if (-not (Test-Path $exePath)) {
    throw "Expected published executable not found: $exePath"
}

$vcamReleaseDir = Join-Path $repoRoot "windows\src\Nexus.VirtualCamera\build\Release"
foreach ($nativeFile in @("Nexus.VirtualCamera.dll", "Nexus.H264Decoder.dll", "Nexus.VirtualCamera.Control.exe")) {
    $srcNative = Join-Path $vcamReleaseDir $nativeFile
    if (Test-Path $srcNative) {
        Copy-Item -Path $srcNative -Destination (Join-Path $OutputDir $nativeFile) -Force
    }
}

$exeInfo = Get-Item $exePath
$exeHash = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash
$totalBytes = (Get-ChildItem -Path $OutputDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
$totalMb = [Math]::Round($totalBytes / 1MB, 2)

$sumsPath = Join-Path $OutputDir "SHA256SUMS.txt"
Get-ChildItem -Path $OutputDir -File | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash
    "$h  $($_.Name)"
} | Set-Content -Path $sumsPath -Encoding UTF8

Write-Host "Published directory: $OutputDir"
Write-Host "Total published size: $totalBytes bytes ($totalMb MB)"
Write-Host "Nexus.Desktop.exe size: $($exeInfo.Length) bytes"
Write-Host "Nexus.Desktop.exe SHA-256: $exeHash"
Write-Host "Checksums written to: $sumsPath"

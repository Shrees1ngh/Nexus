param(
    [ValidateSet("Android", "Windows", "All")]
    [string]$Platform = "All",

    [string]$Version = "0.7.0"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$distRoot = Join-Path $repoRoot "dist"
$distAndroid = Join-Path $distRoot "android"
$distWindows = Join-Path $distRoot "windows"

function Find-InnoSetupCompiler {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }

    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    throw "Inno Setup 6 compiler (ISCC.exe) not found."
}

function Invoke-WindowsPackage {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Required tool 'dotnet' was not found on PATH."
    }
    $iscc = Find-InnoSetupCompiler

    New-Item -ItemType Directory -Force -Path $distWindows | Out-Null
    Get-ChildItem -Path $distWindows -Filter "*.exe" -File -ErrorAction SilentlyContinue | Remove-Item -Force

    $publishScript = Join-Path $repoRoot "windows\installer\publish-desktop.ps1"
    & $publishScript -Configuration Release -Runtime win-x64
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $issPath = Join-Path $repoRoot "windows\installer\Nexus.Desktop.iss"
    Write-Host "Compiling Windows installer: $issPath"
    & $iscc $issPath
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $expectedExe = Join-Path $distWindows "Nexus-Windows-v$Version-x64-Setup.exe"
    if (-not (Test-Path $expectedExe)) {
        throw "Expected installer was not produced: $expectedExe"
    }
}

function Invoke-AndroidPackage {
    & (Join-Path $PSScriptRoot "build.ps1") -Platform Android
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $gradleApk = Join-Path $repoRoot "android\app\build\outputs\apk\debug\app-debug.apk"
    if (-not (Test-Path $gradleApk)) {
        throw "Expected Gradle APK not found: $gradleApk"
    }

    New-Item -ItemType Directory -Force -Path $distAndroid | Out-Null
    Get-ChildItem -Path $distAndroid -Filter "*.apk" -File -ErrorAction SilentlyContinue | Remove-Item -Force

    $targetApk = Join-Path $distAndroid "Nexus-Android-v$Version-debug.apk"
    Copy-Item -Path $gradleApk -Destination $targetApk -Force
    Write-Host "Copied Android debug APK to: $targetApk"
}

if ($Platform -in @("Windows", "All")) {
    Invoke-WindowsPackage
}
if ($Platform -in @("Android", "All")) {
    Invoke-AndroidPackage
}

# Remove stale top-level dist files from pre-restructure layout
Get-ChildItem -Path $distRoot -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ne "SHA256SUMS.txt" } |
    Remove-Item -Force -ErrorAction SilentlyContinue
$oldInstallerDir = Join-Path $distRoot "installer"
if (Test-Path $oldInstallerDir) { Remove-Item -Path $oldInstallerDir -Recurse -Force }
$oldPublishDir = Join-Path $distRoot "Nexus.Desktop-win-x64"
if (Test-Path $oldPublishDir) { Remove-Item -Path $oldPublishDir -Recurse -Force }

# Write SHA256SUMS.txt for final distributable artifacts
$sumEntries = @()
$apkFile = Join-Path $distAndroid "Nexus-Android-v$Version-debug.apk"
if (Test-Path $apkFile) {
    $h = (Get-FileHash -Path $apkFile -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumEntries += "$h  android/Nexus-Android-v$Version-debug.apk"
}
$exeFile = Join-Path $distWindows "Nexus-Windows-v$Version-x64-Setup.exe"
if (Test-Path $exeFile) {
    $h = (Get-FileHash -Path $exeFile -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumEntries += "$h  windows/Nexus-Windows-v$Version-x64-Setup.exe"
}

$sumsPath = Join-Path $distRoot "SHA256SUMS.txt"
$sumEntries | Set-Content -Path $sumsPath -Encoding UTF8
Write-Host "Checksums written to: $sumsPath"
$sumEntries | ForEach-Object { Write-Host $_ }

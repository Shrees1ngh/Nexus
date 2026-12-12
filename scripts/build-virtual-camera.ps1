param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [switch]$RunTests
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $repoRoot "windows\src\Nexus.VirtualCamera"
$buildDir = Join-Path $srcDir "build"

function Find-Cmake {
    $cmd = Get-Command cmake.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @(
        "C:\Program Files\CMake\bin\cmake.exe",
        "${env:ProgramFiles(x86)}\CMake\bin\cmake.exe"
    )
    return ($candidates | Where-Object { Test-Path $_ } | Select-Object -First 1)
}

function Find-VsBuildTools {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (Test-Path $vswhere) {
        $path = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        if ($path) { return $path }
    }
    return $null
}

$osBuild = [System.Environment]::OSVersion.Version.Build
if ($osBuild -lt 22000) {
    Write-Warning "Current Windows build ($osBuild) is older than 22000. MFCreateVirtualCamera requires Windows 11 (build 22000+)."
}

$vsPath = Find-VsBuildTools
$cmake = Find-Cmake
$winSdkInclude = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\Include" -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match "^10\.0\.(\d+)\." -and [int]$Matches[1] -ge 22000 } |
    Sort-Object Name -Descending |
    Select-Object -First 1

if (-not $vsPath -or -not $winSdkInclude -or -not $cmake) {
    Write-Host ""
    Write-Host "Missing native build prerequisites for Nexus.VirtualCamera.dll:" -ForegroundColor Yellow
    if (-not $vsPath) { Write-Host "  - Visual Studio Build Tools with C++ x64 workload (MSVC)" }
    if (-not $winSdkInclude) { Write-Host "  - Windows 11 SDK (10.0.22000.0 or later, for mfvirtualcamera.h)" }
    if (-not $cmake) { Write-Host "  - CMake 3.22+" }
    Write-Host ""
    Write-Host "Install using winget:"
    Write-Host '  winget install Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"'
    Write-Host '  winget install Kitware.CMake'
    Write-Host ""
    exit 1
}

Write-Host "Configuring Nexus.VirtualCamera ($Configuration) using SDK $($winSdkInclude.Name)..."
& $cmake -S $srcDir -B $buildDir -A x64
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Building Nexus.VirtualCamera ($Configuration)..."
& $cmake --build $buildDir --config $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($RunTests) {
    $testExe = Join-Path $buildDir "$Configuration\Nexus.VirtualCamera.Tests.exe"
    if (Test-Path $testExe) {
        Write-Host "Running $testExe..."
        & $testExe
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

$dllPath = Join-Path $buildDir "$Configuration\Nexus.VirtualCamera.dll"
Write-Host "Build completed: $dllPath"

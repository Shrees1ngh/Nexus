# Builds and optionally signs a sideloadable MSIX package for Nexus.Desktop.
# Requires Windows 10/11 SDK tools (makeappx.exe, signtool.exe) and an existing Release publish or builds it automatically.

param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [switch]$SkipPublish,
    [string]$CertPfxPath = "",
    [string]$CertPassword = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$projectPath = Join-Path $repoRoot "windows\src\Nexus.Desktop\Nexus.Desktop.csproj"
$manifestPath = Join-Path $PSScriptRoot "AppxManifest.xml"
$logoSource = Join-Path $repoRoot "windows\src\Nexus.Desktop\Assets\nexus_logo.png"

$outRoot = Join-Path $repoRoot "dist\windows\msix"
$stageDir = Join-Path $outRoot "stage"
$imagesDir = Join-Path $stageDir "Images"
$msixPath = Join-Path $outRoot "Nexus.Desktop.msix"

function Find-SdkTool([string]$toolName) {
    $kitsRoot = "C:\Program Files (x86)\Windows Kits\10\bin"
    if (-not (Test-Path $kitsRoot)) {
        throw "Windows SDK bin directory not found at $kitsRoot."
    }
    $found = Get-ChildItem -Path $kitsRoot -Recurse -Filter $toolName -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $found) {
        throw "$toolName (x64) not found under $kitsRoot."
    }
    return $found.FullName
}

function New-ResizedPng([string]$sourcePath, [string]$destPath, [int]$size) {
    Add-Type -AssemblyName System.Drawing
    $src = [System.Drawing.Image]::FromFile($sourcePath)
    try {
        $bmp = New-Object System.Drawing.Bitmap($size, $size)
        try {
            $g = [System.Drawing.Graphics]::FromImage($bmp)
            try {
                $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $g.DrawImage($src, 0, 0, $size, $size)
            } finally {
                $g.Dispose()
            }
            $bmp.Save($destPath, [System.Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $bmp.Dispose()
        }
    } finally {
        $src.Dispose()
    }
}

$makeappx = Find-SdkTool "makeappx.exe"
$signtool = Find-SdkTool "signtool.exe"

if (Test-Path $stageDir) {
    Remove-Item -Recurse -Force $stageDir
}
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null
New-Item -ItemType Directory -Force -Path $imagesDir | Out-Null

if (-not $SkipPublish) {
    Write-Host "Publishing Nexus.Desktop ($Configuration, $Runtime)..."
    dotnet publish $projectPath -c $Configuration -r $Runtime --self-contained false -o $stageDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
} else {
    $publishDir = Join-Path $repoRoot "windows\src\Nexus.Desktop\bin\$Configuration\net11.0-windows10.0.19041.0\$Runtime\publish"
    if (-not (Test-Path $publishDir)) {
        throw "Publish folder not found at $publishDir. Re-run without -SkipPublish."
    }
    Copy-Item -Path (Join-Path $publishDir "*") -Destination $stageDir -Recurse -Force
}

Copy-Item -Path $manifestPath -Destination (Join-Path $stageDir "AppxManifest.xml") -Force

if (-not (Test-Path $logoSource)) {
    throw "Logo source not found at $logoSource."
}
New-ResizedPng $logoSource (Join-Path $imagesDir "StoreLogo.png") 50
New-ResizedPng $logoSource (Join-Path $imagesDir "Square44x44Logo.png") 44
New-ResizedPng $logoSource (Join-Path $imagesDir "Square150x150Logo.png") 150

if (Test-Path $msixPath) {
    Remove-Item -Force $msixPath
}

Write-Host "Packing MSIX..."
& $makeappx pack /d $stageDir /p $msixPath /o
if ($LASTEXITCODE -ne 0) {
    throw "makeappx pack failed with exit code $LASTEXITCODE."
}

if ([string]::IsNullOrWhiteSpace($CertPfxPath)) {
    $defaultPfx = Join-Path $outRoot "NexusDev.pfx"
    if (Test-Path $defaultPfx) {
        $CertPfxPath = $defaultPfx
        if ([string]::IsNullOrWhiteSpace($CertPassword)) {
            $CertPassword = "nexus-dev-local"
        }
    }
}

if (-not [string]::IsNullOrWhiteSpace($CertPfxPath) -and (Test-Path $CertPfxPath)) {
    Write-Host "Signing MSIX with $CertPfxPath..."
    & $signtool sign /fd SHA256 /a /f $CertPfxPath /p $CertPassword $msixPath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool sign failed with exit code $LASTEXITCODE."
    }
    Write-Host "Signed MSIX ready: $msixPath"
} else {
    Write-Host "Unsigned MSIX created at: $msixPath"
    Write-Host "Run windows/packaging/New-DevCert.ps1 to create a dev certificate for signing."
}

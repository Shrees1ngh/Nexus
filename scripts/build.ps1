param(
    [ValidateSet("Android", "Windows", "All")]
    [string]$Platform = "All",

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

function Invoke-WindowsBuild {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Required tool 'dotnet' was not found on PATH."
    }
    $slnPath = Join-Path $repoRoot "windows\Nexus.slnx"
    Write-Host "Building Windows solution ($Configuration): $slnPath"
    dotnet build $slnPath -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

function Invoke-AndroidBuild {
    $androidDir = Join-Path $repoRoot "android"
    $gradlew = Join-Path $androidDir "gradlew.bat"
    if (-not (Test-Path $gradlew)) {
        throw "Gradle wrapper not found: $gradlew"
    }

    if ([string]::IsNullOrWhiteSpace($env:JAVA_HOME)) {
        $studioJbr = "C:\Program Files\Android\Android Studio\jbr"
        if (Test-Path $studioJbr) {
            $env:JAVA_HOME = $studioJbr
        }
    }
    if ([string]::IsNullOrWhiteSpace($env:JAVA_HOME) -and -not (Get-Command java -ErrorAction SilentlyContinue)) {
        throw "Java JDK not found. Set JAVA_HOME or install Android Studio JBR."
    }

    Write-Host "Building Android debug APK..."
    Push-Location $androidDir
    try {
        & $gradlew assembleDebug
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    finally {
        Pop-Location
    }
}

if ($Platform -in @("Windows", "All")) {
    Invoke-WindowsBuild
}
if ($Platform -in @("Android", "All")) {
    Invoke-AndroidBuild
}

Write-Host "Build completed successfully ($Platform)."

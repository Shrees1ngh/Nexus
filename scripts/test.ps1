param(
    [ValidateSet("Android", "Windows", "All")]
    [string]$Platform = "All"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

function Invoke-WindowsTests {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Required tool 'dotnet' was not found on PATH."
    }

    $suites = @(
        "windows\tests\Nexus.Core.Tests\Nexus.Core.Tests.csproj",
        "windows\tests\Nexus.Pairing.Tests\Nexus.Pairing.Tests.csproj",
        "windows\tests\Nexus.Desktop.Tests\Nexus.Desktop.Tests.csproj",
        "windows\tests\Nexus.TlsClient.Tests\Nexus.TlsClient.Tests.csproj"
    )

    foreach ($rel in $suites) {
        $proj = Join-Path $repoRoot $rel
        Write-Host "Running $rel..."
        dotnet run --project $proj
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

function Invoke-AndroidTests {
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

    Write-Host "Running Android JVM unit tests..."
    Push-Location $androidDir
    try {
        & $gradlew testDebugUnitTest
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    finally {
        Pop-Location
    }
}

if ($Platform -in @("Windows", "All")) {
    Invoke-WindowsTests
}
if ($Platform -in @("Android", "All")) {
    Invoke-AndroidTests
}

Write-Host "All requested test suites passed ($Platform)."

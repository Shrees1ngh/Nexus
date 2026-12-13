param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Register", "Unregister", "Status", "Repair", "DiagOn", "DiagOff", "SmokeTest")]
    [string]$Action,

    [string]$DllPath = "",

    [switch]$ExpectDiagnostic
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$clsid = "{11873CA2-6D74-49EB-9AFB-51400DB2E86F}"

function Find-Binary {
    param([string]$FileName, [string]$Override = "")
    if (-not [string]::IsNullOrWhiteSpace($Override) -and (Test-Path $Override)) { return $Override }
    $candidates = @(
        (Join-Path $repoRoot "windows\src\Nexus.VirtualCamera\build\Release\$FileName"),
        (Join-Path $repoRoot "windows\src\Nexus.VirtualCamera\build\Debug\$FileName"),
        (Join-Path $env:ProgramFiles "Nexus\VirtualCamera\$FileName"),
        (Join-Path $env:LOCALAPPDATA "Programs\Nexus\$FileName")
    )
    return ($candidates | Where-Object { Test-Path $_ } | Select-Object -First 1)
}

function Get-ComRegistrationPath {
    param([string]$Hive)
    $regPath = "${Hive}:\Software\Classes\CLSID\$clsid\InprocServer32"
    if (Test-Path $regPath) {
        return (Get-ItemProperty -Path $regPath).'(default)'
    }
    return $null
}

$DllPath = Find-Binary -FileName "Nexus.VirtualCamera.dll" -Override $DllPath
$ControlExe = Find-Binary -FileName "Nexus.VirtualCamera.Control.exe"
$SmokeTestExe = Find-Binary -FileName "Nexus.VirtualCamera.SmokeTest.exe"

switch ($Action) {
    "Status" {
        $osBuild = [System.Environment]::OSVersion.Version.Build
        $hklm = Get-ComRegistrationPath -Hive "HKLM"
        $hkcu = Get-ComRegistrationPath -Hive "HKCU"
        Write-Host "OS Build: $osBuild (supported: $($osBuild -ge 22000))"
        Write-Host "DLL Path: $(if ($DllPath) { $DllPath } else { '<not found>' })"
        Write-Host "Control CLI: $(if ($ControlExe) { $ControlExe } else { '<not found>' })"
        Write-Host "HKLM COM Registration: $(if ($hklm) { $hklm } else { '<none>' })"
        if ($hkcu) {
            Write-Warning "Legacy HKCU COM registration found ($hkcu). Frame Server requires HKLM."
        } else {
            Write-Host "HKCU COM Registration: <none>"
        }
        if ($ControlExe) {
            & $ControlExe status
        }
    }
    "Register" {
        if (-not $DllPath) { throw "Nexus.VirtualCamera.dll not found. Build with scripts/build-virtual-camera.ps1." }
        if (-not $ControlExe) { throw "Nexus.VirtualCamera.Control.exe not found. Build with scripts/build-virtual-camera.ps1." }

        Write-Host "Registering COM server in HKLM (requires Administrator)..."
        $proc = Start-Process -FilePath "regsvr32.exe" -ArgumentList "/s `"$DllPath`"" -Wait -PassThru
        if ($proc.ExitCode -ne 0) {
            throw "regsvr32 failed with exit code $($proc.ExitCode). Run PowerShell as Administrator."
        }

        Write-Host "Creating and starting Media Foundation virtual camera (System lifetime, AllUsers access)..."
        & $ControlExe register
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "Unregister" {
        $failed = $false
        if ($ControlExe) {
            Write-Host "Removing Media Foundation virtual camera..."
            & $ControlExe remove
            if ($LASTEXITCODE -ne 0) {
                Write-Warning "Nexus.VirtualCamera.Control.exe remove exited with code $LASTEXITCODE."
                $failed = $true
            }
        }
        if ($DllPath) {
            $proc = Start-Process -FilePath "regsvr32.exe" -ArgumentList "/u /s `"$DllPath`"" -Wait -PassThru
            if ($proc.ExitCode -ne 0) {
                Write-Warning "regsvr32 /u exited with code $($proc.ExitCode)."
                $failed = $true
            }
        }
        if ($failed) {
            exit 1
        }
        Write-Host "Unregistered Nexus Virtual Camera."
    }
    "Repair" {
        & $PSCommandPath -Action Unregister -DllPath $DllPath
        & $PSCommandPath -Action Register -DllPath $DllPath
    }
    "DiagOn" {
        if (-not $ControlExe) { throw "Nexus.VirtualCamera.Control.exe not found." }
        & $ControlExe diag-on
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "DiagOff" {
        if (-not $ControlExe) { throw "Nexus.VirtualCamera.Control.exe not found." }
        & $ControlExe diag-off
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    "SmokeTest" {
        if (-not $SmokeTestExe) { throw "Nexus.VirtualCamera.SmokeTest.exe not found. Build with scripts/build-virtual-camera.ps1." }
        $argsList = @()
        if ($ExpectDiagnostic) { $argsList += "--expect-diagnostic" }
        & $SmokeTestExe @argsList
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}

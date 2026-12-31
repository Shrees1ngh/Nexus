<#
.SYNOPSIS
Creates scoped Windows Defender Firewall inbound rules for Project Nexus.
Restricts inbound traffic to TCP 5443 and UDP 5353, LocalSubnet only, with EdgeTraversal blocked.
Requires an elevated (Administrator) PowerShell prompt.
#>
[CmdletBinding()]
param(
    [string]$ExePath = "",
    [switch]$IncludePublic,
    [switch]$Remove
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($ExePath)) {
    $installedExe = Join-Path $env:LOCALAPPDATA "Programs\Nexus\Nexus.Desktop.exe"
    $repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
    $publishedExe = Join-Path $repoRoot "dist\windows\publish\Nexus.Desktop-win-x64\Nexus.Desktop.exe"
    $ExePath = if (Test-Path $installedExe) { $installedExe } else { $publishedExe }
}

$ruleNames = @(
    "Project Nexus (TCP 5443 - Private)",
    "Project Nexus (UDP 5353 - Private)",
    "Project Nexus (TCP 5443 - Public)",
    "Project Nexus (UDP 5353 - Public)"
)

foreach ($name in $ruleNames) {
    Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
}

if ($Remove) {
    Write-Host "Removed Project Nexus firewall rules."
    exit 0
}

if (-not (Test-Path -LiteralPath $ExePath)) {
    throw "Executable not found: $ExePath"
}

# Remove older auto-generated unrestricted rules for the same executable path
Get-NetFirewallApplicationFilter |
    Where-Object { $_.Program -eq $ExePath } |
    ForEach-Object { $_ | Get-NetFirewallRule | Where-Object { $_.DisplayName -like "Project Nexus (*)" } | Remove-NetFirewallRule }

New-NetFirewallRule `
    -DisplayName "Project Nexus (TCP 5443 - Private)" `
    -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5443 `
    -RemoteAddress LocalSubnet -EdgeTraversalPolicy Block `
    -Profile Private -Program $ExePath | Out-Null

New-NetFirewallRule `
    -DisplayName "Project Nexus (UDP 5353 - Private)" `
    -Direction Inbound -Action Allow -Protocol UDP -LocalPort 5353 `
    -RemoteAddress LocalSubnet -EdgeTraversalPolicy Block `
    -Profile Private -Program $ExePath | Out-Null

if ($IncludePublic) {
    New-NetFirewallRule `
        -DisplayName "Project Nexus (TCP 5443 - Public)" `
        -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5443 `
        -RemoteAddress LocalSubnet -EdgeTraversalPolicy Block `
        -Profile Public -Program $ExePath | Out-Null

    New-NetFirewallRule `
        -DisplayName "Project Nexus (UDP 5353 - Public)" `
        -Direction Inbound -Action Allow -Protocol UDP -LocalPort 5353 `
        -RemoteAddress LocalSubnet -EdgeTraversalPolicy Block `
        -Profile Public -Program $ExePath | Out-Null
}

Get-NetFirewallRule -DisplayName "Project Nexus (*)" |
    ForEach-Object {
        $af = $_ | Get-NetFirewallAddressFilter
        $pf = $_ | Get-NetFirewallPortFilter
        [pscustomobject]@{
            Name = $_.DisplayName
            Profile = $_.Profile
            Protocol = $pf.Protocol
            LocalPort = $pf.LocalPort
            RemoteAddress = $af.RemoteAddress
            Edge = $_.EdgeTraversalPolicy
        }
    } | Format-Table -AutoSize

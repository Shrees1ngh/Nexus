<#
.SYNOPSIS
    Reusable Phase 1 smoke test for the Project Nexus ASP.NET Core prototype.
.DESCRIPTION
    Builds Nexus.Prototype.csproj, starts the server on localhost, captures the
    generated 192-bit (48-char hex) temporary access token, verifies all API
    endpoints, input/body-size limits, 100-message cap, and server restart
    token invalidation. Uses only built-in PowerShell cmdlets (no external deps).
#>
[CmdletBinding()]
param(
    [int]$Port = 5099
)

$ErrorActionPreference = "Stop"
$projectPath = Join-Path $PSScriptRoot "Nexus.Prototype.csproj"
$baseUrl = "http://localhost:$Port"

function Start-NexusServer {
    param([string]$Proj, [string]$Url, [string]$OutLog, [string]$ErrLog)

    Remove-Item $OutLog, $ErrLog -ErrorAction SilentlyContinue
    $proc = Start-Process -FilePath "dotnet" `
        -ArgumentList "run --no-build --project `"$Proj`" --urls `"$Url`"" `
        -RedirectStandardOutput $OutLog `
        -RedirectStandardError $ErrLog `
        -PassThru `
        -NoNewWindow

    $token = $null
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) {
            throw "Server exited prematurely with code $($proc.ExitCode)."
        }
        if (Test-Path $OutLog) {
            $content = Get-Content $OutLog -Raw -ErrorAction SilentlyContinue
            if ($content -match "Access Token\s*:\s*([A-Fa-f0-9]{48})") {
                $token = $Matches[1]
                break
            }
        }
        Start-Sleep -Milliseconds 200
    }

    if (-not $token) {
        throw "Timed out waiting for server startup and 48-char Access Token."
    }

    return @{ Process = $proc; Token = $token }
}

function Stop-NexusServer {
    param($Process, [string]$OutLog, [string]$ErrLog)
    if ($Process -and -not $Process.HasExited) {
        Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue
        $Process.WaitForExit(3000) | Out-Null
    }
    Remove-Item $OutLog, $ErrLog -ErrorAction SilentlyContinue
}

function Assert-HttpStatus {
    param(
        [string]$Name,
        [string]$Method,
        [string]$Url,
        [hashtable]$Headers = @{},
        $Body = $null,
        [int]$ExpectedStatus
    )

    try {
        if ($PSBoundParameters.ContainsKey("Body") -and $null -ne $Body) {
            $resp = Invoke-WebRequest -Uri $Url -Method $Method -Headers $Headers -Body $Body -ContentType "application/json" -UseBasicParsing
        } else {
            $resp = Invoke-WebRequest -Uri $Url -Method $Method -Headers $Headers -UseBasicParsing
        }
        $actual = [int]$resp.StatusCode
    } catch {
        if ($null -eq $_.Exception.Response) {
            throw "[$Name] Request failed without HTTP response: $($_.Exception.Message)"
        }
        $actual = [int]$_.Exception.Response.StatusCode
    }

    if ($actual -ne $ExpectedStatus) {
        throw "[$Name] Expected HTTP $ExpectedStatus, got $actual."
    }
    Write-Output "PASS: $Name (HTTP $actual)"
}

Write-Output "Building $projectPath..."
dotnet build $projectPath --nologo -v quiet
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed."
}
Write-Output "PASS: Build succeeded."

$out1 = Join-Path $env:TEMP "nexus_smoke_out1.log"
$err1 = Join-Path $env:TEMP "nexus_smoke_err1.log"
$out2 = Join-Path $env:TEMP "nexus_smoke_out2.log"
$err2 = Join-Path $env:TEMP "nexus_smoke_err2.log"

$srv1 = $null
$srv2 = $null

try {
    # --- Instance 1 ---
    $srv1 = Start-NexusServer -Proj $projectPath -Url $baseUrl -OutLog $out1 -ErrLog $err1
    $token1 = $srv1.Token
    Write-Output "PASS: Server instance 1 started on $baseUrl (48-char hex token generated)."

    # 1. Minimal unauthenticated /api/status
    $st = Invoke-RestMethod -Uri "$baseUrl/api/status" -Method Get
    $keys = ($st.PSObject.Properties.Name | Sort-Object) -join ","
    if ($keys -ne "service,status" -or $st.status -ne "running") {
        throw "Unexpected /api/status payload: $keys"
    }
    Write-Output "PASS: GET /api/status minimal payload ($keys)"

    # 2. Unauthorized / invalid token checks
    Assert-HttpStatus -Name "Unauth /api/status/details" -Method "Get" -Url "$baseUrl/api/status/details" -ExpectedStatus 401
    Assert-HttpStatus -Name "Wrong token GET /api/messages" -Method "Get" -Url "$baseUrl/api/messages" -Headers @{ "X-Nexus-Token" = "invalid" } -ExpectedStatus 401
    Assert-HttpStatus -Name "Wrong token POST /api/messages" -Method "Post" -Url "$baseUrl/api/messages" -Headers @{ "X-Nexus-Token" = "invalid" } -Body '{"sender":"PC","text":"hi"}' -ExpectedStatus 401

    $auth1 = @{ "X-Nexus-Token" = $token1 }

    # 3. Authenticated details
    $det = Invoke-RestMethod -Uri "$baseUrl/api/status/details" -Method Get -Headers $auth1
    if ($det.maxMessages -ne 100 -or $det.messageCount -ne 0) {
        throw "Unexpected /api/status/details values."
    }
    Write-Output "PASS: GET /api/status/details authenticated (count=0, max=100)"

    # 4. Input validation (400) & body size limit (413)
    Assert-HttpStatus -Name "Empty sender" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body '{"sender":"","text":"hi"}' -ExpectedStatus 400
    Assert-HttpStatus -Name "Oversized sender (51)" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body (@{ sender = ("a" * 51); text = "hi" } | ConvertTo-Json) -ExpectedStatus 400
    Assert-HttpStatus -Name "Empty text" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body '{"sender":"PC","text":"   "}' -ExpectedStatus 400
    Assert-HttpStatus -Name "Oversized text (2001)" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body (@{ sender = "PC"; text = ("b" * 2001) } | ConvertTo-Json) -ExpectedStatus 400
    Assert-HttpStatus -Name "Malformed JSON" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body '{bad json' -ExpectedStatus 400

    $oversizedBody = (@{ sender = "PC"; text = ("x" * 20000) } | ConvertTo-Json)
    Assert-HttpStatus -Name "Oversized request body (>16KB)" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body $oversizedBody -ExpectedStatus 413

    # 5. Send & retrieve messages + HTML-like content
    $xss = "<script>alert('xss')</script><img src=x onerror=alert(1)>"
    Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Post -Headers $auth1 -Body (@{ sender = "Windows PC"; text = "Hello" } | ConvertTo-Json) -ContentType "application/json" | Out-Null
    Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Post -Headers $auth1 -Body (@{ sender = "Android"; text = $xss } | ConvertTo-Json) -ContentType "application/json" | Out-Null
    $msgs = (Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Get -Headers $auth1).messages
    if ($msgs.Count -ne 2 -or $msgs[1].text -ne $xss) {
        throw "Message retrieval or HTML preservation failed."
    }
    Write-Output "PASS: Message send/receive and raw HTML-like text preserved."

    # 6. 100-message cap (send 103 more => 105 total => 100 retained, id 6..105)
    for ($i = 3; $i -le 105; $i++) {
        Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Post -Headers $auth1 -Body (@{ sender = "Tester"; text = "Msg $i" } | ConvertTo-Json) -ContentType "application/json" | Out-Null
    }
    $msgsCap = (Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Get -Headers $auth1).messages
    if ($msgsCap.Count -ne 100 -or $msgsCap[0].id -ne 6 -or $msgsCap[-1].id -ne 105) {
        throw "100-message cap check failed (count=$($msgsCap.Count), first=$($msgsCap[0].id), last=$($msgsCap[-1].id))."
    }
    Write-Output "PASS: 100-message cap enforced (ids 6..105 retained)."

    # 7. UI check (textContent used, no innerHTML)
    $html = (Invoke-WebRequest -Uri "$baseUrl/" -UseBasicParsing).Content
    if ($html -match "innerHTML" -or -not ($html -match "textContent")) {
        throw "UI safety check failed: innerHTML found or textContent missing."
    }
    Write-Output "PASS: UI served and uses textContent without innerHTML."

    # --- Server Restart Test ---
    Stop-NexusServer -Process $srv1.Process -OutLog $out1 -ErrLog $err1
    $srv1 = $null

    # Verify unreachable while stopped
    $unreachable = $false
    try {
        Invoke-WebRequest -Uri "$baseUrl/api/status" -TimeoutSec 2 -UseBasicParsing | Out-Null
    } catch {
        $unreachable = $true
    }
    if (-not $unreachable) {
        throw "Server still reachable after stop."
    }
    Write-Output "PASS: Server unreachable after stop."

    $srv2 = Start-NexusServer -Proj $projectPath -Url $baseUrl -OutLog $out2 -ErrLog $err2
    $token2 = $srv2.Token
    if ($token2 -eq $token1) {
        throw "Server generated identical token after restart."
    }
    Write-Output "PASS: Server restarted with a new 48-char token."

    # Old token must be rejected with 401
    Assert-HttpStatus -Name "Old token rejected after restart" -Method "Get" -Url "$baseUrl/api/messages" -Headers $auth1 -ExpectedStatus 401

    # New token must succeed and show empty message store
    $auth2 = @{ "X-Nexus-Token" = $token2 }
    $det2 = Invoke-RestMethod -Uri "$baseUrl/api/status/details" -Method Get -Headers $auth2
    if ($det2.messageCount -ne 0) {
        throw "Expected empty message store after restart, got $($det2.messageCount)."
    }
    Write-Output "PASS: New token accepted after restart and in-memory store cleared."
}
finally {
    if ($srv1) { Stop-NexusServer -Process $srv1.Process -OutLog $out1 -ErrLog $err1 }
    if ($srv2) { Stop-NexusServer -Process $srv2.Process -OutLog $out2 -ErrLog $err2 }
}

Write-Output "ALL SMOKE TESTS PASSED."

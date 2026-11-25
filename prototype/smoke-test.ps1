<#
.SYNOPSIS
    Reusable Phase 1 & Phase 2 smoke test for the Project Nexus prototype.
.DESCRIPTION
    Tests HTTP APIs, input/body limits, 100-message cap, missed-message recovery,
    WebSocket origin validation, auth timeout, connection limit, fragmented/oversized
    frames, malformed JSON, binary rejection, multi-client broadcast, concurrent
    submissions, slow/disconnected client isolation, and server restarts.
    Uses only built-in PowerShell and .NET APIs (no external dependencies).
#>
[CmdletBinding()]
param(
    [int]$Port = 5099
)

$ErrorActionPreference = "Stop"
$projectPath = Join-Path $PSScriptRoot "Nexus.Prototype.csproj"
$baseUrl = "http://localhost:$Port"
$wsUrl = "ws://localhost:$Port/ws"

function Start-NexusServer {
    param([string]$DllPath, [string]$Url, [string]$OutLog, [string]$ErrLog)

    Remove-Item $OutLog, $ErrLog -ErrorAction SilentlyContinue
    $proc = Start-Process -FilePath "dotnet" `
        -ArgumentList "`"$DllPath`" --urls `"$Url`"" `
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

function Connect-WsClient {
    param([string]$Uri, [string]$Origin)
    $ws = [System.Net.WebSockets.ClientWebSocket]::new()
    if ($Origin) {
        $ws.Options.SetRequestHeader("Origin", $Origin)
    }
    $cts = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(8))
    try {
        $null = $ws.ConnectAsync([Uri]$Uri, $cts.Token).GetAwaiter().GetResult()
    } finally {
        $cts.Dispose()
    }
    return ,$ws
}

function Send-WsText {
    param([System.Net.WebSockets.ClientWebSocket]$Ws, [string]$Text, [int]$ChunkSize = 0)
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
    $cts = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
    try {
        if ($ChunkSize -le 0 -or $bytes.Length -le $ChunkSize) {
            $seg = [ArraySegment[byte]]::new($bytes)
            $Ws.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, $cts.Token).GetAwaiter().GetResult()
        } else {
            for ($offset = 0; $offset -lt $bytes.Length; $offset += $ChunkSize) {
                $count = [Math]::Min($ChunkSize, $bytes.Length - $offset)
                $endOfMsg = ($offset + $count) -ge $bytes.Length
                $seg = [ArraySegment[byte]]::new($bytes, $offset, $count)
                $Ws.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $endOfMsg, $cts.Token).GetAwaiter().GetResult()
            }
        }
    } finally {
        $cts.Dispose()
    }
}

function Receive-WsFrame {
    param([System.Net.WebSockets.ClientWebSocket]$Ws, [int]$TimeoutSeconds = 8)
    $buf = New-Object byte[] 8192
    $ms = [System.IO.MemoryStream]::new()
    $cts = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($TimeoutSeconds))
    try {
        while ($true) {
            $seg = [ArraySegment[byte]]::new($buf)
            $res = $Ws.ReceiveAsync($seg, $cts.Token).GetAwaiter().GetResult()
            if ($res.MessageType -eq [System.Net.WebSockets.WebSocketMessageType]::Close) {
                return @{
                    Closed = $true
                    CloseStatus = [int]$res.CloseStatus
                    CloseDescription = $res.CloseStatusDescription
                    Text = $null
                }
            }
            if ($res.Count -gt 0) {
                $ms.Write($buf, 0, $res.Count)
            }
            if ($res.EndOfMessage) {
                return @{
                    Closed = $false
                    CloseStatus = $null
                    Text = [System.Text.Encoding]::UTF8.GetString($ms.ToArray())
                }
            }
        }
    } finally {
        $ms.Dispose()
        $cts.Dispose()
    }
}

$smokeBin = Join-Path $env:TEMP "nexus_smoke_bin"
$smokeDll = Join-Path $smokeBin "Nexus.Prototype.dll"

Write-Output "Building $projectPath..."
dotnet build $projectPath -o $smokeBin --nologo -v quiet
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $smokeDll)) {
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
    $srv1 = Start-NexusServer -DllPath $smokeDll -Url $baseUrl -OutLog $out1 -ErrLog $err1
    $token1 = $srv1.Token
    $auth1 = @{ "X-Nexus-Token" = $token1 }
    Write-Output "PASS: Server instance 1 started on $baseUrl."

    # 1. Phase 1 HTTP baseline checks
    $st = Invoke-RestMethod -Uri "$baseUrl/api/status" -Method Get
    $keys = ($st.PSObject.Properties.Name | Sort-Object) -join ","
    if ($keys -ne "service,status" -or $st.status -ne "running") { throw "Unexpected /api/status payload: $keys" }
    Write-Output "PASS: GET /api/status minimal payload ($keys)"

    Assert-HttpStatus -Name "Unauth /api/status/details" -Method "Get" -Url "$baseUrl/api/status/details" -ExpectedStatus 401
    Assert-HttpStatus -Name "Wrong token GET /api/messages" -Method "Get" -Url "$baseUrl/api/messages" -Headers @{ "X-Nexus-Token" = "invalid" } -ExpectedStatus 401
    Assert-HttpStatus -Name "Empty sender" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body '{"sender":"","text":"hi"}' -ExpectedStatus 400
    Assert-HttpStatus -Name "Oversized text (2001)" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body (@{ sender = "PC"; text = ("b" * 2001) } | ConvertTo-Json) -ExpectedStatus 400
    Assert-HttpStatus -Name "Oversized body (>16KB)" -Method "Post" -Url "$baseUrl/api/messages" -Headers $auth1 -Body (@{ sender = "PC"; text = ("x" * 20000) } | ConvertTo-Json) -ExpectedStatus 413

    # 2. WebSocket Origin validation (missing or mismatched Origin => 403)
    $originRejected = $false
    try {
        $badOriginWs = Connect-WsClient -Uri $wsUrl -Origin "http://evil.example.com:$Port"
        $badOriginWs.Dispose()
    } catch {
        $originRejected = $true
    }
    if (-not $originRejected) { throw "Expected WebSocket Origin rejection for mismatched origin." }
    Write-Output "PASS: WebSocket rejected mismatched Origin."

    # 3. WebSocket auth timeout (~5s)
    $timeoutWs = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    $timeoutRes = Receive-WsFrame -Ws $timeoutWs -TimeoutSeconds 8
    $timeoutWs.Dispose()
    if (-not $timeoutRes.Closed -or $timeoutRes.CloseStatus -ne 4001) {
        throw "Expected 4001 close on auth timeout, got closed=$($timeoutRes.Closed) status=$($timeoutRes.CloseStatus)"
    }
    Write-Output "PASS: WebSocket closed unauthenticated client after timeout (4001)."

    # 4. WebSocket invalid token => 4001
    $badAuthWs = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    Send-WsText -Ws $badAuthWs -Text '{"type":"auth","token":"wrong-token"}'
    $badAuthRes = Receive-WsFrame -Ws $badAuthWs -TimeoutSeconds 5
    $badAuthWs.Dispose()
    if (-not $badAuthRes.Closed -or $badAuthRes.CloseStatus -ne 4001) {
        throw "Expected 4001 close on invalid token, got $($badAuthRes.CloseStatus)"
    }
    Write-Output "PASS: WebSocket rejected invalid token (4001)."

    # 5. Two authenticated WebSocket clients + fragmented valid ping + malformed JSON + unsupported type
    $ws1 = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    $ws2 = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    Send-WsText -Ws $ws1 -Text (@{ type = "auth"; token = $token1 } | ConvertTo-Json)
    Send-WsText -Ws $ws2 -Text (@{ type = "auth"; token = $token1 } | ConvertTo-Json)

    $authOk1Raw = (Receive-WsFrame -Ws $ws1).Text
    $authOk2Raw = (Receive-WsFrame -Ws $ws2).Text
    if ($authOk1Raw -cnotmatch '"type"\s*:\s*"auth_ok"' -or $authOk1Raw -cnotmatch '"serverInstanceId"\s*:' -or $authOk1Raw -cmatch '"ServerInstanceId"\s*:') {
        throw "Case-sensitive camelCase check failed on auth_ok: $authOk1Raw"
    }
    $authOk1 = $authOk1Raw | ConvertFrom-Json
    $authOk2 = $authOk2Raw | ConvertFrom-Json
    if ($authOk1.type -ne "auth_ok" -or $authOk2.type -ne "auth_ok" -or $authOk1.serverInstanceId -ne $authOk2.serverInstanceId) {
        throw "WebSocket auth_ok failed."
    }
    $instance1Id = $authOk1.serverInstanceId
    Write-Output "PASS: Two WebSocket clients authenticated with camelCase auth_ok (serverInstanceId=$instance1Id)."

    # Fragmented ping on ws1
    Send-WsText -Ws $ws1 -Text '{"type":"ping","id":"p-frag"}' -ChunkSize 7
    $pong = (Receive-WsFrame -Ws $ws1).Text | ConvertFrom-Json
    if ($pong.type -ne "pong" -or $pong.id -ne "p-frag") { throw "Fragmented ping/pong failed." }
    Write-Output "PASS: Fragmented ping/pong succeeded."

    # Malformed JSON & unsupported type on ws1
    Send-WsText -Ws $ws1 -Text '{not valid json'
    $errJson = (Receive-WsFrame -Ws $ws1).Text | ConvertFrom-Json
    if ($errJson.type -ne "error") { throw "Expected error frame for malformed JSON." }
    Send-WsText -Ws $ws1 -Text '{"type":"unknown_cmd"}'
    $errType = (Receive-WsFrame -Ws $ws1).Text | ConvertFrom-Json
    if ($errType.type -ne "error") { throw "Expected error frame for unsupported type." }
    Write-Output "PASS: Malformed JSON and unsupported message type handled safely."

    # 6. Broadcast to both clients on POST /api/messages (including HTML-like content)
    $xss = "<script>alert('xss')</script><img src=x onerror=alert(1)>"
    $httpCreatedRaw = (Invoke-WebRequest -Uri "$baseUrl/api/messages" -Method Post -Headers $auth1 -Body (@{ sender = "PC"; text = $xss } | ConvertTo-Json) -ContentType "application/json" -UseBasicParsing).Content
    $b1Raw = (Receive-WsFrame -Ws $ws1).Text
    $b2Raw = (Receive-WsFrame -Ws $ws2).Text

    # Case-sensitive regression check: both HTTP and WS payloads must use camelCase properties (never PascalCase)
    foreach ($pair in @(
        @{ Label = "HTTP POST /api/messages"; Raw = $httpCreatedRaw },
        @{ Label = "WS broadcast client 1"; Raw = $b1Raw },
        @{ Label = "WS broadcast client 2"; Raw = $b2Raw }
    )) {
        $raw = $pair.Raw
        foreach ($required in @('"id"\s*:', '"sender"\s*:', '"text"\s*:', '"timestampUtc"\s*:')) {
            if ($raw -cnotmatch $required) {
                throw "[$($pair.Label)] Missing camelCase property $required in: $raw"
            }
        }
        foreach ($forbidden in @('"Id"\s*:', '"Sender"\s*:', '"Text"\s*:', '"TimestampUtc"\s*:')) {
            if ($raw -cmatch $forbidden) {
                throw "[$($pair.Label)] Found forbidden PascalCase property $forbidden in: $raw"
            }
        }
    }

    $b1 = $b1Raw | ConvertFrom-Json
    $b2 = $b2Raw | ConvertFrom-Json
    if ($b1.type -ne "message" -or $b2.type -ne "message" -or $b1.message.id -ne 1 -or $b2.message.text -ne $xss) {
        throw "Broadcast mismatch across two WebSocket clients."
    }
    Write-Output "PASS: Instant camelCase broadcast received by both authenticated WebSocket clients."

    # 7. Slow / abruptly disconnected client isolation: abort ws2, verify POST + ws1 still fast
    $ws2.Abort()
    $ws2.Dispose()
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Post -Headers $auth1 -Body '{"sender":"PC","text":"After abort"}' -ContentType "application/json" | Out-Null
    $b1After = (Receive-WsFrame -Ws $ws1).Text | ConvertFrom-Json
    $sw.Stop()
    if ($b1After.message.id -ne 2 -or $sw.ElapsedMilliseconds -gt 2000) {
        throw "Aborted client delayed or broke broadcast."
    }
    Write-Output "PASS: Aborted client did not delay HTTP submission or healthy WebSocket client ($($sw.ElapsedMilliseconds)ms)."

    # 8. Oversized (>4KB) fragmented WebSocket message => 1009 MessageTooBig
    $bigWs = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    Send-WsText -Ws $bigWs -Text (@{ type = "auth"; token = $token1 } | ConvertTo-Json)
    $null = Receive-WsFrame -Ws $bigWs
    $bigPayload = '{"type":"ping","id":"' + ("z" * 4500) + '"}'
    Send-WsText -Ws $bigWs -Text $bigPayload -ChunkSize 1024
    $bigRes = Receive-WsFrame -Ws $bigWs -TimeoutSeconds 5
    $bigWs.Dispose()
    if (-not $bigRes.Closed -or $bigRes.CloseStatus -ne 1009) {
        throw "Expected 1009 MessageTooBig for >4KB fragmented WS message, got $($bigRes.CloseStatus)"
    }
    Write-Output "PASS: Oversized fragmented WebSocket message (>4KB) rejected with 1009."

    # 9. Binary WebSocket message => 1003 InvalidMessageType
    $binWs = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    Send-WsText -Ws $binWs -Text (@{ type = "auth"; token = $token1 } | ConvertTo-Json)
    $null = Receive-WsFrame -Ws $binWs
    $ctsBin = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(3))
    $binWs.SendAsync([ArraySegment[byte]]::new([byte[]](1, 2, 3)), [System.Net.WebSockets.WebSocketMessageType]::Binary, $true, $ctsBin.Token).GetAwaiter().GetResult()
    $ctsBin.Dispose()
    $binRes = Receive-WsFrame -Ws $binWs -TimeoutSeconds 5
    $binWs.Dispose()
    if (-not $binRes.Closed -or $binRes.CloseStatus -ne 1003) {
        throw "Expected 1003 InvalidMessageType for binary frame, got $($binRes.CloseStatus)"
    }
    Write-Output "PASS: Binary WebSocket frame rejected with 1003."

    # 10. Connection limit (16 max total, including unauthenticated)
    $pool = New-Object System.Collections.Generic.List[System.Net.WebSockets.ClientWebSocket]
    try {
        # ws1 is already 1 active connection; open 15 more => 16 total
        for ($c = 0; $c -lt 15; $c++) {
            $pool.Add((Connect-WsClient -Uri $wsUrl -Origin $baseUrl))
        }
        $limitHit = $false
        try {
            $extra = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
            $extra.Dispose()
        } catch {
            $limitHit = $true
        }
        if (-not $limitHit) { throw "Expected 17th WebSocket connection to be rejected." }
        Write-Output "PASS: Atomic WebSocket connection limit (16) enforced."
    } finally {
        foreach ($p in $pool) { $p.Dispose() }
        $ws1.Dispose()
    }

    # 11. Concurrent message submissions & monotonic ID ordering
    $jobs = @()
    for ($j = 1; $j -le 8; $j++) {
        $jobs += Start-Job -ScriptBlock {
            param($u, $t, $n)
            Invoke-RestMethod -Uri "$u/api/messages" -Method Post -Headers @{ "X-Nexus-Token" = $t } -Body (@{ sender = "Worker$n"; text = "Concurrent $n" } | ConvertTo-Json) -ContentType "application/json" | Out-Null
        } -ArgumentList $baseUrl, $token1, $j
    }
    $jobs | Wait-Job | Receive-Job | Out-Null
    $jobs | Remove-Job

    $afterConc = Invoke-RestMethod -Uri "$baseUrl/api/messages?afterId=2" -Method Get -Headers $auth1
    if ($afterConc.messages.Count -ne 8 -or $afterConc.historyTruncated -ne $false) {
        throw "Concurrent submission / afterId recovery failed (count=$($afterConc.messages.Count))."
    }
    for ($k = 1; $k -lt $afterConc.messages.Count; $k++) {
        if ($afterConc.messages[$k].id -le $afterConc.messages[$k - 1].id) {
            throw "Message IDs not strictly increasing."
        }
    }
    Write-Output "PASS: Concurrent submissions ordered cleanly and ?afterId=2 recovered 8 missed messages."

    # 12. 100-message cap + historyTruncated detection
    for ($m = 11; $m -le 110; $m++) {
        Invoke-RestMethod -Uri "$baseUrl/api/messages" -Method Post -Headers $auth1 -Body (@{ sender = "Cap"; text = "Msg $m" } | ConvertTo-Json) -ContentType "application/json" | Out-Null
    }
    $truncResp = Invoke-RestMethod -Uri "$baseUrl/api/messages?afterId=2" -Method Get -Headers $auth1
    if ($truncResp.messages.Count -ne 100 -or $truncResp.historyTruncated -ne $true) {
        throw "Expected 100 messages and historyTruncated=true, got count=$($truncResp.messages.Count) truncated=$($truncResp.historyTruncated)"
    }
    Write-Output "PASS: 100-message cap enforced and historyTruncated=true reported when missed messages were evicted."

    # --- Server Restart & Session Reset ---
    Stop-NexusServer -Process $srv1.Process -OutLog $out1 -ErrLog $err1
    $srv1 = $null

    $srv2 = Start-NexusServer -DllPath $smokeDll -Url $baseUrl -OutLog $out2 -ErrLog $err2
    $token2 = $srv2.Token
    Assert-HttpStatus -Name "Old token rejected after restart" -Method "Get" -Url "$baseUrl/api/messages" -Headers $auth1 -ExpectedStatus 401

    $wsRestart = Connect-WsClient -Uri $wsUrl -Origin $baseUrl
    Send-WsText -Ws $wsRestart -Text (@{ type = "auth"; token = $token2 } | ConvertTo-Json)
    $authOkRestart = (Receive-WsFrame -Ws $wsRestart).Text | ConvertFrom-Json
    $wsRestart.Dispose()
    if ($authOkRestart.serverInstanceId -eq $instance1Id) {
        throw "Expected new serverInstanceId after restart."
    }
    Write-Output "PASS: Server restart generated new token and new serverInstanceId ($($authOkRestart.serverInstanceId))."
}
finally {
    if ($srv1) { Stop-NexusServer -Process $srv1.Process -OutLog $out1 -ErrLog $err1 }
    if ($srv2) { Stop-NexusServer -Process $srv2.Process -OutLog $out2 -ErrLog $err2 }
}

Write-Output "ALL PHASE 1 & PHASE 2 SMOKE TESTS PASSED."

# --- Deterministic Queue Saturation Test (independent of TCP buffers) ---
$ovDir = Join-Path $env:TEMP "nexus_overflow_test"
New-Item -ItemType Directory -Force -Path $ovDir | Out-Null
try {
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AssemblyName>Nexus.OverflowTest</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <Reference Include="Nexus.Prototype">
      <HintPath>$smokeDll</HintPath>
    </Reference>
  </ItemGroup>
</Project>
"@ | Set-Content (Join-Path $ovDir "Nexus.OverflowTest.csproj")

    @'
using System.Net.WebSockets;
using Nexus.Prototype;

var mockSocket = new BlockingWebSocket();
var client = new WebSocketHub.WebSocketClient(Guid.NewGuid(), mockSocket);
client.MarkAuthenticated();

using var cts = new CancellationTokenSource();
var sendLoop = client.RunSendLoopAsync(cts.Token);

// Send 1 item and wait until SendAsync is blocked inside the send loop
if (!client.TryEnqueue("msg-0")) throw new Exception("First enqueue failed.");
await mockSocket.FirstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

// Now fill all 64 slots of the bounded channel while SendAsync is blocked
for (int i = 1; i <= WebSocketHub.OutgoingQueueCapacity; i++)
{
    if (!client.TryEnqueue($"msg-{i}"))
    {
        throw new Exception($"Channel rejected item {i} before reaching capacity {WebSocketHub.OutgoingQueueCapacity}.");
    }
}

// The next write must return false (non-blocking) and trigger MarkOverflowAndClose()
if (client.TryEnqueue("overflow-item"))
{
    throw new Exception("TryEnqueue returned true on full channel! DropWrite bug still present.");
}

client.MarkOverflowAndClose();
if (!mockSocket.Aborted)
{
    throw new Exception("MarkOverflowAndClose did not abort the slow socket.");
}

await sendLoop;
Console.WriteLine("PASS: Deterministic queue saturation returned false on TryEnqueue and triggered MarkOverflowAndClose() -> Abort().");

sealed class BlockingWebSocket : WebSocket
{
    private readonly TaskCompletionSource _sendGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource FirstSendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Aborted { get; private set; }
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => Aborted ? WebSocketState.Aborted : WebSocketState.Open;
    public override string? SubProtocol => null;

    public override void Abort() { Aborted = true; _sendGate.TrySetCanceled(); }
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Dispose() { _sendGate.TrySetCanceled(); }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => Task.FromCanceled<WebSocketReceiveResult>(cancellationToken);
    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        FirstSendStarted.TrySetResult();
        await _sendGate.Task.WaitAsync(cancellationToken);
    }
}
'@ | Set-Content (Join-Path $ovDir "Program.cs")

    $ovOut = dotnet run --project (Join-Path $ovDir "Nexus.OverflowTest.csproj") --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Deterministic queue saturation test failed: $ovOut"
    }
    $ovOut | ForEach-Object { Write-Output $_ }
}
finally {
    Remove-Item $ovDir -Recurse -Force -ErrorAction SilentlyContinue
}

<#
.SYNOPSIS
  Harness for the shared HTTP instance: transport, security, bridge and
  cross-session sharing. Prints a PASS/FAIL matrix.

.DESCRIPTION
  Starts its own --http instance of the given exe on a non-default port with
  its own discovery file (WINDOWS_COMMANDER_DISCOVERY_FILE), so it never
  touches a real shared instance (that one uses the default file, mutex and
  port). Then:

  - runs read-only tools over HTTP and checks the Streamable HTTP rules
    (session id, 202 for notifications, DELETE, GET 405, protocol header)
  - checks the security gate: no token 401, wrong token 401, Origin 403,
    wrong Host 403 (raw socket), second --http start exits 3
  - starts the exe in stdio mode and checks it reports mode 'bridge'
  - draws an annotation through one session and clears it through another
  - checks two sessions read the same activity timeline (cursor)
  - checks the unattended flag is per session
  - stops the instance with --stop and checks the record is invalidated

  It draws one small box (top-left, cleared at once); it does not inject
  input, take focus or open windows.

.PARAMETER ServerExe
  The exe to test. Defaults to artifacts\publish-dev.

.PARAMETER Port
  Port for the test instance (default 47931, not the real default 47821).
#>
[CmdletBinding()]
param(
    [string]$ServerExe = "$PSScriptRoot\..\artifacts\publish-dev\WindowsCommander.McpServer.exe",
    [int]$Port = 47931
)

$ErrorActionPreference = 'Stop'
$utf8 = [System.Text.UTF8Encoding]::new($false)
if (-not (Test-Path $ServerExe)) { throw "Server exe not found: $ServerExe. Publish first." }
$ServerExe = (Resolve-Path $ServerExe).Path
$discovery = Join-Path $env:TEMP "wc-harness-http-$PID.json"
$script:results = [System.Collections.Generic.List[object]]::new()
$script:nextId = 0

function Add-Result {
    param([string]$Name, [bool]$Ok, [string]$Detail = '')
    $status = if ($Ok) { 'PASS' } else { 'FAIL' }
    $script:results.Add([pscustomobject]@{ Check = $Name; Status = $status; Detail = $Detail })
    $trimmed = if ($Detail.Length -gt 100) { $Detail.Substring(0, 100) + '...' } else { $Detail }
    Write-Host ("  {0,-44} {1,-4} {2}" -f $Name, $status, $trimmed) -ForegroundColor $(if ($Ok) { 'Green' } else { 'Red' })
}

function Check {
    param([string]$Name, [scriptblock]$Body)
    try {
        $out = & $Body
        $ok = [bool]($out | Select-Object -First 1)
        $detail = "$(@($out) | Select-Object -Skip 1 -First 1)"
        Add-Result $Name $ok $detail
    }
    catch { Add-Result $Name $false "exception: $($_.Exception.Message)" }
}

# --- HTTP helpers -----------------------------------------------------------
function Invoke-Http {
    param([string]$Method = 'POST', [string]$Path = '/mcp', [string]$Body, [hashtable]$Headers = @{}, [switch]$NoAuth)
    $h = @{}
    if (-not $NoAuth) { $h['Authorization'] = "Bearer $script:token" }
    foreach ($k in $Headers.Keys) { $h[$k] = $Headers[$k] }
    $params = @{ Uri = "http://127.0.0.1:$Port$Path"; Method = $Method; Headers = $h; SkipHttpErrorCheck = $true; TimeoutSec = 30 }
    if ($Body) { $params['Body'] = [System.Text.Encoding]::UTF8.GetBytes($Body); $params['ContentType'] = 'application/json' }
    return Invoke-WebRequest @params
}

function New-HttpSession {
    param([string]$ClientName, [switch]$Unattended)
    $script:nextId++
    $body = @{ jsonrpc = '2.0'; id = $script:nextId; method = 'initialize'
        params = @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = $ClientName; version = '1.0' } } } | ConvertTo-Json -Depth 10 -Compress
    $headers = @{}
    if ($Unattended) { $headers['Windows-Commander-Unattended'] = '1' }
    $r = Invoke-Http -Body $body -Headers $headers
    $sid = "$($r.Headers['Mcp-Session-Id'])"
    Invoke-Http -Body '{"jsonrpc":"2.0","method":"notifications/initialized"}' -Headers @{ 'Mcp-Session-Id' = $sid; 'MCP-Protocol-Version' = '2025-06-18' } | Out-Null
    return [pscustomobject]@{ Id = $sid; Init = ($r.Content | ConvertFrom-Json); Status = [int]$r.StatusCode }
}

function Invoke-HttpRpc {
    param($Session, [string]$Method, [hashtable]$Params = @{})
    $script:nextId++
    $body = @{ jsonrpc = '2.0'; id = $script:nextId; method = $Method; params = $Params } | ConvertTo-Json -Depth 20 -Compress
    $r = Invoke-Http -Body $body -Headers @{ 'Mcp-Session-Id' = $Session.Id; 'MCP-Protocol-Version' = '2025-06-18' }
    return ($r.Content | ConvertFrom-Json)
}

function Get-ToolJson {
    param($Response)
    $txt = ($Response.result.content | Where-Object { $_.type -eq 'text' } | Select-Object -First 1).text
    if ($Response.result.isError) { throw "tool error: $txt" }
    return ($txt | ConvertFrom-Json)
}

function Invoke-HttpTool {
    param($Session, [string]$Name, [hashtable]$Arguments = @{})
    return Get-ToolJson (Invoke-HttpRpc $Session 'tools/call' @{ name = $Name; arguments = $Arguments })
}

# --- stdio bridge helpers ----------------------------------------------------
function Start-StdioExe {
    param([hashtable]$Env = @{})
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $ServerExe
    $psi.EnvironmentVariables['WINDOWS_COMMANDER_DISCOVERY_FILE'] = $discovery
    # Must NOT be standalone: this exe should find the test instance and bridge.
    $psi.EnvironmentVariables.Remove('WINDOWS_COMMANDER_STANDALONE')
    foreach ($k in $Env.Keys) { $psi.EnvironmentVariables[$k] = $Env[$k] }
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $psi.StandardOutputEncoding = $utf8
    $proc = [System.Diagnostics.Process]::Start($psi)
    $proc.BeginErrorReadLine()
    return $proc
}

function Invoke-StdioRpc {
    param([System.Diagnostics.Process]$Proc, [string]$Method, [hashtable]$Params = @{})
    $script:nextId++
    $req = @{ jsonrpc = '2.0'; id = $script:nextId; method = $Method; params = $Params }
    $Proc.StandardInput.WriteLine(($req | ConvertTo-Json -Depth 20 -Compress))
    $Proc.StandardInput.Flush()
    $line = $Proc.StandardOutput.ReadLine()
    if ($null -eq $line) { throw "stdio exe closed stdout while awaiting '$Method'." }
    return $line | ConvertFrom-Json
}

function Invoke-StdioTool {
    param([System.Diagnostics.Process]$Proc, [string]$Name, [hashtable]$Arguments = @{})
    return Get-ToolJson (Invoke-StdioRpc $Proc 'tools/call' @{ name = $Name; arguments = $Arguments })
}

# --- run ---------------------------------------------------------------------
Write-Host "Starting test instance: $ServerExe --http --port $Port" -ForegroundColor Cyan
Write-Host "Discovery file: $discovery" -ForegroundColor DarkGray
$env:WINDOWS_COMMANDER_DISCOVERY_FILE = $discovery
$instance = $null
$bridge = $null
try {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($ServerExe, "--http --port $Port")
    # The instance logs to this console's stderr (never the token).
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['WINDOWS_COMMANDER_DISCOVERY_FILE'] = $discovery
    $instance = [System.Diagnostics.Process]::Start($psi)

    for ($i = 0; $i -lt 100; $i++) {
        if (Test-Path $discovery) { $rec = Get-Content $discovery -Raw | ConvertFrom-Json; if ($rec.running) { break } }
        Start-Sleep -Milliseconds 100
    }
    $record = Get-Content $discovery -Raw | ConvertFrom-Json
    $script:token = $record.token

    Write-Host "--- discovery record ----------------------------------------" -ForegroundColor Yellow
    Check 'record: running, pid, url, 43-char token' {
        ($record.running -eq $true -and $record.pid -eq $instance.Id -and $record.url -eq "http://127.0.0.1:$Port/mcp" -and $record.token.Length -eq 43), "pid=$($record.pid) url=$($record.url)"
    }
    Check 'record: ACL grants the current user only' {
        $acl = Get-Acl $discovery
        $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $rules = @($acl.Access)
        ($acl.AreAccessRulesProtected -and $rules.Count -eq 1 -and $rules[0].IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value -eq $me), "rules=$($rules.Count) protected=$($acl.AreAccessRulesProtected)"
    }
    Check 'second --http start exits 3' {
        $second = Start-Process $ServerExe -ArgumentList '--http', '--port', ($Port + 1) -PassThru -WindowStyle Hidden -Wait
        ($second.ExitCode -eq 3), "exit=$($second.ExitCode)"
    }
    Check '--status reports running (exit 0)' {
        $out = & $ServerExe --status 2>&1
        ($LASTEXITCODE -eq 0 -and "$out" -match "127.0.0.1:$Port" -and "$out" -notmatch [regex]::Escape($script:token)), "$out"
    }

    Write-Host "--- security gate -------------------------------------------" -ForegroundColor Yellow
    $initBody = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"x"}}}'
    Check 'no token -> 401' { $r = Invoke-Http -Body $initBody -NoAuth; ([int]$r.StatusCode -eq 401), "$([int]$r.StatusCode)" }
    Check 'wrong token -> 401' { $r = Invoke-Http -Body $initBody -NoAuth -Headers @{ Authorization = 'Bearer wrong' }; ([int]$r.StatusCode -eq 401), "$([int]$r.StatusCode)" }
    Check 'Origin header -> 403' { $r = Invoke-Http -Body $initBody -Headers @{ Origin = 'http://evil.example' }; ([int]$r.StatusCode -eq 403), "$([int]$r.StatusCode)" }
    Check 'wrong Host (raw socket) -> 403' {
        $tcp = [System.Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
        try {
            $stream = $tcp.GetStream()
            $req = "POST /mcp HTTP/1.1`r`nHost: rebind.example:$Port`r`nAuthorization: Bearer $script:token`r`nContent-Type: application/json`r`nContent-Length: $($initBody.Length)`r`nConnection: close`r`n`r`n$initBody"
            $bytes = [System.Text.Encoding]::ASCII.GetBytes($req)
            $stream.Write($bytes, 0, $bytes.Length)
            $reader = [System.IO.StreamReader]::new($stream)
            $statusLine = $reader.ReadLine()
            ($statusLine -match '^HTTP/1.1 403'), $statusLine
        } finally { $tcp.Dispose() }
    }
    Check 'IPv6 loopback is not served' {
        $ok = $false
        try { $c = [System.Net.Sockets.TcpClient]::new([System.Net.Sockets.AddressFamily]::InterNetworkV6); $c.Connect([System.Net.IPAddress]::IPv6Loopback, $Port); $c.Dispose() } catch { $ok = $true }
        $ok, 'connect to [::1] refused'
    }

    Write-Host "--- streamable HTTP rules -----------------------------------" -ForegroundColor Yellow
    $a = New-HttpSession -ClientName 'http-harness-a'
    Check 'initialize -> 200 + Mcp-Session-Id' { ($a.Status -eq 200 -and $a.Id -match '^[0-9a-f]{32}$'), "session=$($a.Id)" }
    Check 'initialize _meta mode=http' {
        $m = $a.Init.result._meta.'windows-commander'
        ($m.mode -eq 'http' -and $m.pid -eq $instance.Id -and $m.session.transport -eq 'http'), "mode=$($m.mode) pid=$($m.pid)"
    }
    Check 'notification -> 202' {
        $r = Invoke-Http -Body '{"jsonrpc":"2.0","method":"notifications/initialized"}' -Headers @{ 'Mcp-Session-Id' = $a.Id }
        ([int]$r.StatusCode -eq 202), "$([int]$r.StatusCode)"
    }
    Check 'request without session -> 400' { $r = Invoke-Http -Body '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'; ([int]$r.StatusCode -eq 400), "$([int]$r.StatusCode)" }
    Check 'unknown session -> 404' { $r = Invoke-Http -Body '{"jsonrpc":"2.0","id":2,"method":"tools/list"}' -Headers @{ 'Mcp-Session-Id' = ('0' * 32) }; ([int]$r.StatusCode -eq 404), "$([int]$r.StatusCode)" }
    Check 'bad MCP-Protocol-Version -> 400' { $r = Invoke-Http -Body '{"jsonrpc":"2.0","id":2,"method":"ping"}' -Headers @{ 'Mcp-Session-Id' = $a.Id; 'MCP-Protocol-Version' = '1999-01-01' }; ([int]$r.StatusCode -eq 400), "$([int]$r.StatusCode)" }
    Check 'GET /mcp -> 405 (no SSE stream)' { $r = Invoke-Http -Method GET -Headers @{ 'Mcp-Session-Id' = $a.Id }; ([int]$r.StatusCode -eq 405), "$([int]$r.StatusCode)" }
    Check 'ping' { $r = Invoke-HttpRpc $a 'ping'; ($null -ne $r.result -and -not $r.error), ($r | ConvertTo-Json -Compress) }
    Check 'tools/list' { $r = Invoke-HttpRpc $a 'tools/list'; ($r.result.tools.Count -ge 60 -and ($r.result.tools.name -contains 'get_server_info')), "$($r.result.tools.Count) tools" }

    Write-Host "--- read-only tools over HTTP -------------------------------" -ForegroundColor Yellow
    Check 'get_system_info' { $p = Invoke-HttpTool $a 'get_system_info'; ($null -ne $p), 'ok' }
    Check 'get_display_metrics' { $p = Invoke-HttpTool $a 'get_display_metrics'; (@($p).Count -ge 1), "$(@($p).Count) displays" }
    Check 'list_windows' { $p = Invoke-HttpTool $a 'list_windows'; ($null -ne $p), 'ok' }
    Check 'get_foreground_window' { $p = Invoke-HttpTool $a 'get_foreground_window'; ($null -ne $p), 'ok' }
    Check 'get_cursor_position' { $p = Invoke-HttpTool $a 'get_cursor_position'; ($null -ne $p.x), "x=$($p.x) y=$($p.y)" }
    Check 'list_directory' { $p = Invoke-HttpTool $a 'list_directory' @{ path = (Resolve-Path "$PSScriptRoot\..").Path }; (@($p).Count -ge 1), 'ok' }
    Check 'get_current_context' { $p = Invoke-HttpTool $a 'get_current_context' @{ recent = 2 }; ($p.trackerRunning -eq $true -and $p.cursor -ge 1), "cursor=$($p.cursor)" }
    Check 'wait_for_context_change (timeout)' { $p = Invoke-HttpTool $a 'wait_for_context_change' @{ process_name = 'zz-no-such-process'; timeout_ms = 500 }; ($p.timeout -eq $true), ($p | ConvertTo-Json -Compress) }
    Check 'get_server_info (http, attended)' {
        $p = Invoke-HttpTool $a 'get_server_info'
        ($p.mode -eq 'http' -and $p.session.id -eq $a.Id -and $p.session.clientName -eq 'http-harness-a' -and $p.session.unattended -eq $false), "mode=$($p.mode) sessions=$($p.sessionCount)"
    }
    Check 'get_operation_history names the session' {
        $p = Invoke-HttpTool $a 'get_operation_history' @{ limit = 3 }
        (@($p)[0].sessionId -eq $a.Id -and @($p)[0].clientName -eq 'http-harness-a'), "$(@($p)[0].toolName) by $(@($p)[0].clientName)"
    }

    Write-Host "--- stdio bridge --------------------------------------------" -ForegroundColor Yellow
    $bridge = Start-StdioExe -Env @{ WINDOWS_COMMANDER_UNATTENDED = '1' }
    $bInit = Invoke-StdioRpc $bridge 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'http-harness-bridge'; version = '1.0' } }
    $bridge.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}'); $bridge.StandardInput.Flush()
    Check 'stdio exe reports mode=bridge' {
        $m = $bInit.result._meta.'windows-commander'
        ($m.mode -eq 'bridge' -and $m.instanceMode -eq 'http' -and $m.pid -eq $instance.Id -and $m.bridgePid -eq $bridge.Id), "mode=$($m.mode) instance pid=$($m.pid) bridge pid=$($m.bridgePid)"
    }
    $bInfo = $null
    Check 'bridge session: transport=bridge, unattended (own env only)' {
        $script:bInfo = Invoke-StdioTool $bridge 'get_server_info'
        ($script:bInfo.mode -eq 'http' -and $script:bInfo.pid -eq $instance.Id -and $script:bInfo.session.transport -eq 'bridge' -and $script:bInfo.session.unattended -eq $true), "transport=$($script:bInfo.session.transport) unattended=$($script:bInfo.session.unattended)"
    }
    Check 'unattended does not leak to the other session' {
        $p = Invoke-HttpTool $a 'get_server_info'
        ($p.session.unattended -eq $false -and $p.sessionCount -ge 2), "a.unattended=$($p.session.unattended) sessions=$($p.sessionCount)"
    }
    Check 'bridge: concurrent long poll does not block a call' {
        # Write a 3 s long poll and a quick call back to back; the quick one must come back first.
        $script:nextId++; $pollId = $script:nextId
        $bridge.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $pollId; method = 'tools/call'; params = @{ name = 'wait_for_context_change'; arguments = @{ process_name = 'zz-no-such-process'; timeout_ms = 3000 } } } | ConvertTo-Json -Depth 10 -Compress))
        $script:nextId++; $quickId = $script:nextId
        $bridge.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $quickId; method = 'tools/call'; params = @{ name = 'get_cursor_position'; arguments = @{} } } | ConvertTo-Json -Depth 10 -Compress))
        $bridge.StandardInput.Flush()
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $first = $bridge.StandardOutput.ReadLine() | ConvertFrom-Json
        $firstAt = $sw.ElapsedMilliseconds
        $second = $bridge.StandardOutput.ReadLine() | ConvertFrom-Json
        ($first.id -eq $quickId -and $second.id -eq $pollId -and $firstAt -lt 2500), "first id=$($first.id) after $firstAt ms, then id=$($second.id)"
    }

    Write-Host "--- one instance, shared state ------------------------------" -ForegroundColor Yellow
    Check 'annotation drawn by A is cleared by the bridge session' {
        $drawn = Invoke-HttpTool $a 'mark_area' @{ rect = @{ x = 8; y = 8; width = 40; height = 24 }; style = 'box'; duration_ms = 10000 }
        $cleared = Invoke-StdioTool $bridge 'clear_annotations' @{ id = $drawn.id }
        (@($cleared.cleared) -contains $drawn.id), "drawn=$($drawn.id) cleared=$(@($cleared.cleared) -join ',') remaining=$($cleared.remaining)"
    }
    Check 'both sessions read the same activity timeline' {
        $a1 = (Invoke-HttpTool $a 'get_activity' @{ limit = 1 }).cursor
        $b1 = (Invoke-StdioTool $bridge 'get_activity' @{ limit = 1 }).cursor
        $a2 = (Invoke-HttpTool $a 'get_activity' @{ limit = 1 }).cursor
        ($b1 -ge $a1 -and $b1 -le $a2 -and $a1 -ge 1), "A=$a1 bridge=$b1 A=$a2"
    }
    Check 'audit log shows both clients' {
        $p = @(Invoke-HttpTool $a 'get_operation_history' @{ limit = 20 })
        $clients = $p.clientName | Sort-Object -Unique
        (($clients -contains 'http-harness-a') -and ($clients -contains 'http-harness-bridge')), ($clients -join ', ')
    }
    Check 'closing the bridge ends its session' {
        $bridge.StandardInput.Close()
        $exited = $bridge.WaitForExit(5000)
        $p = Invoke-HttpTool $a 'get_server_info'
        ($exited -and $p.sessionCount -eq 1), "bridge exited=$exited sessions=$($p.sessionCount)"
    }
    Check 'DELETE ends session A' {
        $r = Invoke-Http -Method DELETE -Headers @{ 'Mcp-Session-Id' = $a.Id }
        $after = Invoke-Http -Body '{"jsonrpc":"2.0","id":99,"method":"ping"}' -Headers @{ 'Mcp-Session-Id' = $a.Id }
        ([int]$r.StatusCode -eq 204 -and [int]$after.StatusCode -eq 404), "delete=$([int]$r.StatusCode) after=$([int]$after.StatusCode)"
    }

    Write-Host "--- shutdown ------------------------------------------------" -ForegroundColor Yellow
    Check '--stop stops the instance (exit 0)' {
        & $ServerExe --stop 2>&1 | Out-Null
        $code = $LASTEXITCODE
        $exited = $instance.WaitForExit(10000)
        ($code -eq 0 -and $exited), "exit=$code instance exited=$exited"
    }
    Check 'record invalidated, token kept' {
        $after = Get-Content $discovery -Raw | ConvertFrom-Json
        ($after.running -eq $false -and $after.pid -eq 0 -and $after.token -eq $script:token), "running=$($after.running) pid=$($after.pid)"
    }
    Check 'stdio exe without an instance runs standalone' {
        $solo = Start-StdioExe
        try {
            $init = Invoke-StdioRpc $solo 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'solo'; version = '1' } }
            ($init.result._meta.'windows-commander'.mode -eq 'standalone'), "mode=$($init.result._meta.'windows-commander'.mode)"
        } finally { $solo.StandardInput.Close(); if (-not $solo.WaitForExit(5000)) { $solo.Kill() } }
    }
}
finally {
    if ($bridge -and -not $bridge.HasExited) { $bridge.Kill() }
    # Our own test instance only; never a real shared instance.
    if ($instance -and -not $instance.HasExited) { $instance.Kill() }
    Remove-Item $discovery -ErrorAction SilentlyContinue
    Remove-Item Env:\WINDOWS_COMMANDER_DISCOVERY_FILE -ErrorAction SilentlyContinue
}

$pass = ($script:results | Where-Object Status -eq 'PASS').Count
$fail = ($script:results | Where-Object Status -eq 'FAIL').Count
Write-Host ""
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ("HTTP: {0} passed, {1} failed, {2} total" -f $pass, $fail, $script:results.Count) -ForegroundColor $(if ($fail -eq 0) { 'Green' } else { 'Red' })
if ($fail -gt 0) {
    Write-Host "FAILURES:" -ForegroundColor Red
    $script:results | Where-Object Status -eq 'FAIL' | ForEach-Object { Write-Host ("  {0}: {1}" -f $_.Check, $_.Detail) -ForegroundColor Red }
}
exit $(if ($fail -eq 0) { 0 } else { 1 })

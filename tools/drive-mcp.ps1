<#
.SYNOPSIS
  Drives the windows-commander MCP server directly over stdio JSON-RPC, with no
  dependency on Claude Code's MCP client. Lets a full computer-use scenario be
  exercised in one shot: edit -> publish -> run this -> read results.

.DESCRIPTION
  Spawns the published server exe, performs the initialize handshake, then runs
  the typing test scenario:
    1. close any stray Notepad windows, launch a fresh one
    2. find_window  -> resolve the Notepad handle
    3. focus_window -> bring it to the foreground
    4. type_text    -> inject the test string
    5. capture_screen -> save a PNG of the result for visual inspection
  then the annotation scenario (point_at / mark_area / highlight_element on
  the same Notepad, point_at on a secondary monitor, clear_annotations, and a
  no-draw error path), each shot saved as artifacts/annotate-*.png.

  Every JSON-RPC response is printed. The screenshot is written to disk so the
  caller can open it. Exit code is 0 only if every step's result is non-error.

.PARAMETER Text
  The string to type. Defaults to a Unicode/em-dash torture-test line.

.PARAMETER ServerExe
  Path to the published server exe. Defaults to the Release win-x64 publish dir.

.PARAMETER ShotPath
  Where to write the verification screenshot PNG.
#>
[CmdletBinding()]
param(
    [string]$Text = "windows-commander typing test - em-dash there & 'quotes' + symbols (){}[] ~ done.",
    [string]$ServerExe = "$PSScriptRoot\..\src\WindowsCommander.McpServer\bin\Release\net10.0-windows10.0.19041.0\win-x64\publish\WindowsCommander.McpServer.exe",
    [string]$ShotPath = "$PSScriptRoot\..\artifacts\typing-test.png",
    [string]$ShotFullPath = "$PSScriptRoot\..\artifacts\typing-test-full.png"
)

$ErrorActionPreference = 'Stop'
$utf8 = [System.Text.UTF8Encoding]::new($false)
$script:nextId = 0

function Start-Server {
    param([string]$Exe)
    $psi = [System.Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $Exe
    # Harness cannot answer the high-risk confirmation dialog: run unattended.
    $psi.EnvironmentVariables["WINDOWS_COMMANDER_UNATTENDED"] = "1"
    # Test this exe, never a shared --http instance it could bridge to.
    $psi.EnvironmentVariables["WINDOWS_COMMANDER_STANDALONE"] = "1"
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    # Stderr is left attached to the console: redirecting it would require
    # draining it on a thread, and a PowerShell event handler cannot run on the
    # threadpool callback thread. Server log lines simply interleave here.
    $psi.RedirectStandardError = $false
    $psi.UseShellExecute = $false
    $psi.StandardOutputEncoding = $utf8
    return [System.Diagnostics.Process]::Start($psi)
}

function Invoke-Rpc {
    # Sends one request and returns the parsed response object.
    param([System.Diagnostics.Process]$Proc, [string]$Method, [hashtable]$Params)
    $script:nextId++
    $id = $script:nextId
    $req = @{ jsonrpc = '2.0'; id = $id; method = $Method; params = $Params }
    $Proc.StandardInput.WriteLine(($req | ConvertTo-Json -Depth 20 -Compress))
    $Proc.StandardInput.Flush()
    $line = $Proc.StandardOutput.ReadLine()
    if ($null -eq $line) { throw "Server closed stdout while awaiting response to '$Method'." }
    return $line | ConvertFrom-Json
}

function Send-Notification {
    param([System.Diagnostics.Process]$Proc, [string]$Method)
    $req = @{ jsonrpc = '2.0'; method = $Method; params = @{} }
    $Proc.StandardInput.WriteLine(($req | ConvertTo-Json -Depth 5 -Compress))
    $Proc.StandardInput.Flush()
}

function Invoke-Tool {
    # Calls a tool and returns the inner tool result, throwing on isError.
    param([System.Diagnostics.Process]$Proc, [string]$Name, [hashtable]$Arguments)
    $resp = Invoke-Rpc -Proc $Proc -Method 'tools/call' -Params @{ name = $Name; arguments = $Arguments }
    if ($resp.error) { throw "$Name -> JSON-RPC error: $($resp.error | ConvertTo-Json -Compress)" }
    $result = $resp.result
    if ($result.isError) { throw "$Name -> tool error: $($result.content | ConvertTo-Json -Depth 10 -Compress)" }
    return $result
}

function Get-TextContent {
    param($Result)
    return ($Result.content | Where-Object { $_.type -eq 'text' } | Select-Object -First 1).text
}

# --- scenario -------------------------------------------------------------
if (-not (Test-Path $ServerExe)) { throw "Server exe not found: $ServerExe. Publish first." }
New-Item -ItemType Directory -Force -Path (Split-Path $ShotPath) | Out-Null

Write-Host "1. Resetting Notepad..." -ForegroundColor Cyan
. "$PSScriptRoot\notepad-session.ps1"
# Closes Notepad and saves the user's session store; restored in finally.
Save-NotepadSession
# Launch by explicit path: 'notepad' on PATH may resolve to a Git/MSYS shim or
# an App Execution Alias, neither of which produces a class 'Notepad' window.
# Open a harness-owned file: modern Notepad restores the user's previous tabs,
# and Ctrl+A / Delete / typing must only ever hit the harness tab, never one of
# the user's. The window is resolved by this file name in its title.
$harnessFile = Join-Path $env:TEMP 'wc-harness-drive.txt'
Set-Content -Path $harnessFile -Value '' -NoNewline
Start-Process "$env:SystemRoot\System32\notepad.exe" -ArgumentList "`"$harnessFile`""

$proc = Start-Server -Exe $ServerExe
try {
    Write-Host "2. initialize handshake..." -ForegroundColor Cyan
    $init = Invoke-Rpc -Proc $proc -Method 'initialize' -Params @{
        protocolVersion = '2024-11-05'
        capabilities    = @{}
        clientInfo      = @{ name = 'drive-mcp'; version = '1.0' }
    }
    Write-Host "   protocolVersion: $($init.result.protocolVersion)"
    Send-Notification -Proc $proc -Method 'notifications/initialized'

    Write-Host "3. wait_for_window (class 'Notepad' = Microsoft Notepad, not Notepad++)..." -ForegroundColor Cyan
    $wait = Invoke-Tool -Proc $proc -Name 'wait_for_window' -Arguments @{ class_name = 'Notepad'; title_contains = 'wc-harness-drive'; timeout_ms = 12000 }
    $window = Get-TextContent $wait | ConvertFrom-Json
    Write-Host "   $(Get-TextContent $wait)"
    $hwnd = $window.hwnd
    if (-not $hwnd) { throw "No Microsoft Notepad window found." }
    Write-Host "   handle: $hwnd"

    Write-Host "4. focus_window..." -ForegroundColor Cyan
    $focus = Invoke-Tool -Proc $proc -Name 'focus_window' -Arguments @{ window_handle = $hwnd }
    Write-Host "   $(Get-TextContent $focus)"
    # A foreground Notepad can still have keyboard focus on its tab strip
    # (e.g. right after it opened a file into a new tab), where typing lands
    # nowhere. Put focus in the text area explicitly.
    $docFocus = (Get-TextContent (Invoke-Tool -Proc $proc -Name 'find_ui_element' -Arguments @{ hwnd = $hwnd; control_type = 'Document' }) | ConvertFrom-Json) | Select-Object -First 1
    if ($docFocus) { Invoke-Tool -Proc $proc -Name 'invoke_ui_element' -Arguments @{ element_ref = $docFocus.elementRef; action = 'focus' } | Out-Null }

    Write-Host "5. clearing document (Ctrl+A, Delete)..." -ForegroundColor Cyan
    # Modern Notepad restores its previous session, so a relaunched window is
    # not blank. Clear it for an unambiguous verification.
    Invoke-Tool -Proc $proc -Name 'send_hotkey' -Arguments @{ modifiers = @('ctrl'); key = 'a' } | Out-Null
    Invoke-Tool -Proc $proc -Name 'keyboard_action' -Arguments @{ action = 'tap'; key = 'delete' } | Out-Null

    Write-Host "6. type_text..." -ForegroundColor Cyan
    $type = Invoke-Tool -Proc $proc -Name 'type_text' -Arguments @{ text = $Text }
    Write-Host "   $(Get-TextContent $type)"

    Start-Sleep -Milliseconds 400
    Write-Host "7. capture_screen (Notepad window)..." -ForegroundColor Cyan
    $shot = Invoke-Tool -Proc $proc -Name 'capture_screen' -Arguments @{ target = 'window'; hwnd = $hwnd; format = 'png' }
    $img = $shot.content | Where-Object { $_.type -eq 'image' } | Select-Object -First 1
    if (-not $img) { throw "capture_screen returned no image content." }
    [System.IO.File]::WriteAllBytes($ShotPath, [Convert]::FromBase64String($img.data))
    Write-Host "   screenshot saved: $ShotPath ($((Get-Item $ShotPath).Length) bytes)" -ForegroundColor Green

    Write-Host "7b. ocr_screen (read the typed text back via real OCR)..." -ForegroundColor Cyan
    $ocr = Invoke-Tool -Proc $proc -Name 'ocr_screen' -Arguments @{ target = 'window'; hwnd = $hwnd }
    $ocrText = (Get-TextContent $ocr | ConvertFrom-Json).combinedText
    Write-Host "   OCR read: $($ocrText -replace '\s+', ' ')"
    if ($ocrText -notmatch 'typing test') {
        throw "OCR did not read the typed text back (expected to contain 'typing test')."
    }
    Write-Host "   OCR verified the typed text." -ForegroundColor Green

    # capture_screen_region is itself a computer-use tool, so this call
    # re-signals activity and the screen-edge glow is lit when captured. A
    # corner region at native resolution shows the glow clearly (a downscaled
    # full virtual-screen shot shrinks the 22px glow to a couple of pixels).
    Write-Host "8. capture_screen_region (virtual-screen corner, to verify activity glow)..." -ForegroundColor Cyan
    $metrics = Invoke-Tool -Proc $proc -Name 'get_display_metrics' -Arguments @{}
    $screens = Get-TextContent $metrics | ConvertFrom-Json
    $allBounds = @($screens) | ForEach-Object { $_.virtualCoordinates }
    $minX = [int](($allBounds.x | Measure-Object -Minimum).Minimum)
    $minY = [int](($allBounds.y | Measure-Object -Minimum).Minimum)
    Write-Host "   virtual top-left corner: ($minX, $minY)"
    # Let the overlay's WPF render thread catch up so the verification shot
    # shows the accumulated activity-chip queue rather than a half-rendered
    # frame. (A live human watching the screen sees the chips immediately;
    # this delay only matters for a screenshot taken microseconds later.)
    Start-Sleep -Milliseconds 700
    $region = Invoke-Tool -Proc $proc -Name 'capture_screen_region' -Arguments @{
        format = 'png'
        x = $minX; y = $minY; width = 760; height = 240
    }
    $regionImg = $region.content | Where-Object { $_.type -eq 'image' } | Select-Object -First 1
    if (-not $regionImg) { throw "capture_screen_region returned no image content." }
    [System.IO.File]::WriteAllBytes($ShotFullPath, [Convert]::FromBase64String($regionImg.data))
    Write-Host "   screenshot saved: $ShotFullPath ($((Get-Item $ShotFullPath).Length) bytes)" -ForegroundColor Green

    # --- annotation scenario ------------------------------------------------
    # The agent points at things on the user's screen. Annotations are
    # separate click-through overlay windows, so the shots below are screen
    # scrapes (capture_screen_region / screen-N): a window capture via
    # PrintWindow would show only Notepad's own pixels, without the overlays.
    Write-Host "9. annotations on Notepad (point_at text + mark_area text)..." -ForegroundColor Cyan
    Invoke-Tool -Proc $proc -Name 'move_resize_window' -Arguments @{ window_handle = $hwnd; x = 200; y = 160; width = 980; height = 560 } | Out-Null
    Invoke-Tool -Proc $proc -Name 'focus_window' -Arguments @{ window_handle = $hwnd } | Out-Null
    # This text only sets the stage for the annotations (typing itself is
    # verified strictly in step 7b), so a lost paste is retried rather than
    # failing the annotation scenario.
    foreach ($attempt in 1..3) {
        Invoke-Tool -Proc $proc -Name 'send_hotkey' -Arguments @{ modifiers = @('ctrl'); key = 'a' } | Out-Null
        Invoke-Tool -Proc $proc -Name 'type_text' -Arguments @{ text = "Annotate this line.`nThe arrow must point at Pinpoint here." } | Out-Null
        Start-Sleep -Milliseconds 600
        $staged = (Get-TextContent (Invoke-Tool -Proc $proc -Name 'ocr_screen' -Arguments @{ target = 'window'; hwnd = $hwnd }) | ConvertFrom-Json).combinedText
        if ($staged -match 'Pinpoint') { break }
        Write-Host "   paste did not land (attempt $attempt), retrying..." -ForegroundColor Yellow
    }
    $nb = (Get-TextContent (Invoke-Tool -Proc $proc -Name 'find_window' -Arguments @{ class_name = 'Notepad' }) | ConvertFrom-Json) |
        Where-Object { [int64]$_.hwnd -eq [int64]$hwnd } | Select-Object -First 1
    $wr = $nb.boundingRect

    try {
        $pa = Get-TextContent (Invoke-Tool -Proc $proc -Name 'point_at' -Arguments @{ text = 'Pinpoint'; window = $hwnd; label = 'point_at: text "Pinpoint"' }) | ConvertFrom-Json
    } catch {
        # Show what OCR saw, so a failure here is diagnosable.
        $seen = (Get-TextContent (Invoke-Tool -Proc $proc -Name 'ocr_screen' -Arguments @{ target = 'window'; hwnd = $hwnd }) | ConvertFrom-Json).combinedText
        Write-Host "   OCR saw: $($seen -replace '\s+', ' ')" -ForegroundColor Yellow
        throw
    }
    Write-Host "   point_at  -> id $($pa.id) rect $($pa.rect | ConvertTo-Json -Compress) arrow $($pa.arrow.direction) match '$($pa.textMatch.matchedText)'"
    $inWindow = $pa.rect.x -ge $wr.x -and $pa.rect.y -ge $wr.y -and ($pa.rect.x + $pa.rect.width) -le ($wr.x + $wr.width) -and ($pa.rect.y + $pa.rect.height) -le ($wr.y + $wr.height)
    if (-not $inWindow) { throw "point_at resolved 'Pinpoint' outside the Notepad window." }
    $ma = Get-TextContent (Invoke-Tool -Proc $proc -Name 'mark_area' -Arguments @{ text = 'Annotate'; window = $hwnd; label = 'mark_area: box'; color = 'Orange' }) | ConvertFrom-Json
    Write-Host "   mark_area -> id $($ma.id) rect $($ma.rect | ConvertTo-Json -Compress) style $($ma.style)"
    Start-Sleep -Milliseconds 700
    $shotA = Invoke-Tool -Proc $proc -Name 'capture_screen_region' -Arguments @{ format = 'png'; x = [math]::Max(0, $wr.x - 60); y = [math]::Max(0, $wr.y - 60); width = $wr.width + 260; height = $wr.height + 200 }
    $pathA = Join-Path (Split-Path $ShotPath) 'annotate-notepad.png'
    [System.IO.File]::WriteAllBytes($pathA, [Convert]::FromBase64String(($shotA.content | Where-Object type -eq 'image' | Select-Object -First 1).data))
    Write-Host "   screenshot saved: $pathA" -ForegroundColor Green

    Write-Host "10. highlight_element (spotlight on Notepad's Document)..." -ForegroundColor Cyan
    $cleared = Get-TextContent (Invoke-Tool -Proc $proc -Name 'clear_annotations' -Arguments @{}) | ConvertFrom-Json
    if (@($cleared.cleared).Count -ne 2) { throw "clear_annotations should have cleared 2, cleared: $($cleared.cleared -join ',')" }
    $doc = (Get-TextContent (Invoke-Tool -Proc $proc -Name 'find_ui_element' -Arguments @{ hwnd = $hwnd; control_type = 'Document' }) | ConvertFrom-Json) | Select-Object -First 1
    $he = Get-TextContent (Invoke-Tool -Proc $proc -Name 'highlight_element' -Arguments @{ element = $doc.elementRef; style = 'spotlight'; label = 'highlight_element: spotlight' }) | ConvertFrom-Json
    Write-Host "   highlight_element -> id $($he.id) rect $($he.rect | ConvertTo-Json -Compress)"
    Start-Sleep -Milliseconds 600
    $shotB = Invoke-Tool -Proc $proc -Name 'capture_screen_region' -Arguments @{ format = 'png'; x = [math]::Max(0, $wr.x - 60); y = [math]::Max(0, $wr.y - 60); width = $wr.width + 260; height = $wr.height + 200 }
    $pathB = Join-Path (Split-Path $ShotPath) 'annotate-spotlight.png'
    [System.IO.File]::WriteAllBytes($pathB, [Convert]::FromBase64String(($shotB.content | Where-Object type -eq 'image' | Select-Object -First 1).data))
    Write-Host "   screenshot saved: $pathB" -ForegroundColor Green
    Invoke-Tool -Proc $proc -Name 'clear_annotations' -Arguments @{ id = $he.id } | Out-Null

    Write-Host "11. point_at x/y on a secondary monitor..." -ForegroundColor Cyan
    $secondary = @($screens) | Where-Object { $_.virtualCoordinates.x -ne 0 -or $_.virtualCoordinates.y -ne 0 } | Select-Object -First 1
    if ($secondary) {
        $vc = $secondary.virtualCoordinates
        $px = [int]($vc.x + $vc.width / 2); $py = [int]($vc.y + $vc.height / 2)
        $pp = Get-TextContent (Invoke-Tool -Proc $proc -Name 'point_at' -Arguments @{ x = $px; y = $py; label = "point_at: ($px, $py) on $($secondary.monitorId)"; duration_ms = 0 }) | ConvertFrom-Json
        Write-Host "   point_at -> id $($pp.id) monitor $($pp.monitorId) arrow $($pp.arrow | ConvertTo-Json -Compress)"
        if ($pp.monitorId -ne $secondary.monitorId) { throw "point_at drew on $($pp.monitorId), expected $($secondary.monitorId)." }
        Start-Sleep -Milliseconds 700
        $shotC = Invoke-Tool -Proc $proc -Name 'capture_screen_region' -Arguments @{ format = 'png'; x = $px - 300; y = $py - 300; width = 600; height = 600 }
        $pathC = Join-Path (Split-Path $ShotPath) 'annotate-secondary.png'
        [System.IO.File]::WriteAllBytes($pathC, [Convert]::FromBase64String(($shotC.content | Where-Object type -eq 'image' | Select-Object -First 1).data))
        Write-Host "   screenshot saved: $pathC (target at the image centre, 300,300)" -ForegroundColor Green
    } else {
        Write-Host "   SKIP: single monitor" -ForegroundColor DarkGray
    }

    Write-Host "12. clear_annotations + unresolvable target draws nothing..." -ForegroundColor Cyan
    Invoke-Tool -Proc $proc -Name 'clear_annotations' -Arguments @{} | Out-Null
    $bad = Invoke-Rpc -Proc $proc -Method 'tools/call' -Params @{ name = 'point_at'; arguments = @{ text = 'zzqx-not-on-screen-zzqx'; window = $hwnd } }
    if (-not $bad.result.isError) { throw "point_at on missing text should be an error." }
    Write-Host "   $((Get-TextContent $bad.result))"
    $left = Get-TextContent (Invoke-Tool -Proc $proc -Name 'clear_annotations' -Arguments @{}) | ConvertFrom-Json
    if (@($left.cleared).Count -ne 0 -or $left.remaining -ne 0) { throw "a failed point_at must not leave an annotation behind." }
    Write-Host "   nothing drawn, nothing left over." -ForegroundColor Green

    Write-Host "13. get_pointer_context over Notepad (crop PNG, element_ref chain, click-through)..." -ForegroundColor Cyan
    $dr = $he.rect
    $cx = [int]($dr.x + $dr.width / 2); $cy = [int]($dr.y + $dr.height / 2)
    Invoke-Tool -Proc $proc -Name 'set_cursor_position' -Arguments @{ x = $cx; y = $cy } | Out-Null
    $pc = Invoke-Tool -Proc $proc -Name 'get_pointer_context' -Arguments @{ include_image = $true; radius = 150 }
    $ptr = Get-TextContent $pc | ConvertFrom-Json
    Write-Host "   cursor ($($ptr.x),$($ptr.y)) on $($ptr.monitor.monitorId) window=$($ptr.window.hwnd) element=$($ptr.element.controlType) '$($ptr.element.name)' imageRegion=$($ptr.imageRegion | ConvertTo-Json -Compress)"
    if ([int64]$ptr.window.hwnd -ne [int64]$hwnd -or $ptr.element.controlType -ne 'Document') { throw "get_pointer_context did not resolve Notepad's Document under the cursor." }
    $crop = $pc.content | Where-Object type -eq 'image' | Select-Object -First 1
    if (-not $crop) { throw "get_pointer_context include_image returned no image." }
    $pathD = Join-Path (Split-Path $ShotPath) 'pointer-crop.png'
    [System.IO.File]::WriteAllBytes($pathD, [Convert]::FromBase64String($crop.data))
    Write-Host "   screenshot saved: $pathD (cursor crosshair at the centre, 150,150)" -ForegroundColor Green

    # The element_ref from get_pointer_context must work with the annotation tools.
    $chain = Get-TextContent (Invoke-Tool -Proc $proc -Name 'highlight_element' -Arguments @{ element = $ptr.element.elementRef; style = 'underline'; label = 'from get_pointer_context' }) | ConvertFrom-Json
    Write-Host "   highlight_element(ref from pointer) -> $($chain.id) rect $($chain.rect | ConvertTo-Json -Compress)"

    # A spotlight dims every pixel under the cursor; hit testing must still
    # go through the click-through overlay to Notepad.
    $spot = Get-TextContent (Invoke-Tool -Proc $proc -Name 'mark_area' -Arguments @{ rect = @{ x = $wr.x + 20; y = $wr.y + 10; width = 60; height = 30 }; style = 'spotlight' }) | ConvertFrom-Json
    Start-Sleep -Milliseconds 400
    $through = Get-TextContent (Invoke-Tool -Proc $proc -Name 'get_pointer_context' -Arguments @{}) | ConvertFrom-Json
    if ([int64]$through.window.hwnd -ne [int64]$hwnd -or $through.element.controlType -ne 'Document') {
        throw "Under a spotlight the pointer resolved '$($through.window.title)' / $($through.element.controlType), not Notepad: the overlay is not click-through."
    }
    Write-Host "   under spotlight $($spot.id): still Notepad / Document (overlay is click-through)." -ForegroundColor Green
    Invoke-Tool -Proc $proc -Name 'clear_annotations' -Arguments @{} | Out-Null

    Write-Host ""
    Write-Host "EXPECTED: $Text" -ForegroundColor Yellow
    Write-Host "DONE - inspect the screenshots to verify the typed text and the annotations." -ForegroundColor Green
}
finally {
    if (-not $proc.HasExited) {
        $proc.StandardInput.Close()
        if (-not $proc.WaitForExit(3000)) { $proc.Kill() }
    }
    Restore-NotepadSession
}

<#
.SYNOPSIS
  Protects the user's Notepad session while a harness drives Notepad.

.DESCRIPTION
  Dot-sourced by smoke-mcp.ps1, mutate-mcp.ps1 and drive-mcp.ps1.

  Modern Notepad stores its open tabs and windows in
  %LOCALAPPDATA%\Packages\Microsoft.WindowsNotepad_8wekyb3d8bbwe\LocalState
  (TabState, WindowState) and restores them on the next launch. A harness
  that closes, relaunches and kills Notepad replaces that stored session with
  its own harness tabs, so the user's open tabs (and unsaved buffers) are
  gone afterwards. Save-NotepadSession copies the store aside after closing
  Notepad; Restore-NotepadSession closes the harness Notepad and puts the
  user's store back exactly as it was.
#>

$script:NotepadStateRoot = Join-Path $env:LOCALAPPDATA 'Packages\Microsoft.WindowsNotepad_8wekyb3d8bbwe\LocalState'
$script:NotepadStateDirs = @('TabState', 'WindowState')
$script:NotepadBackup = $null

function Stop-AllNotepad {
    # Ask politely first, so Notepad flushes its session store; then force.
    $running = @(Get-Process -Name 'Notepad' -ErrorAction SilentlyContinue)
    foreach ($p in $running) { try { [void]$p.CloseMainWindow() } catch { } }
    foreach ($p in $running) { try { if (-not $p.WaitForExit(3000)) { $p.Kill() } } catch { } }
    Get-Process -Name 'Notepad' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}

function Save-NotepadSession {
    Stop-AllNotepad
    $script:NotepadBackup = Join-Path $env:TEMP ("wc-harness-notepad-session-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $script:NotepadBackup -Force | Out-Null
    foreach ($dir in $script:NotepadStateDirs) {
        $source = Join-Path $script:NotepadStateRoot $dir
        if (Test-Path $source) { Copy-Item -Path $source -Destination $script:NotepadBackup -Recurse -Force }
    }
    Write-Host "Saved the Notepad session to $script:NotepadBackup (restored when the harness ends)." -ForegroundColor DarkGray
}

function Restore-NotepadSession {
    if (-not $script:NotepadBackup -or -not (Test-Path $script:NotepadBackup)) { return }
    Stop-AllNotepad
    foreach ($dir in $script:NotepadStateDirs) {
        $target = Join-Path $script:NotepadStateRoot $dir
        $saved = Join-Path $script:NotepadBackup $dir
        if (Test-Path $target) { Remove-Item -Path $target -Recurse -Force -ErrorAction SilentlyContinue }
        if (Test-Path $saved) { Copy-Item -Path $saved -Destination $script:NotepadStateRoot -Recurse -Force }
    }
    Remove-Item -Path $script:NotepadBackup -Recurse -Force -ErrorAction SilentlyContinue
    $script:NotepadBackup = $null
    Write-Host "Restored the user's Notepad session." -ForegroundColor DarkGray
}

# windows-commander-mcp — development guide

A Model Context Protocol (MCP) server that gives an MCP client (Claude Code,
Claude Desktop) hands-on control of a Windows desktop: windows, input, screen
capture, UI Automation, processes, registry, services, files, clipboard.

This file is the pick-up point for continuing development — especially on a
Windows VM, where the agent can drive the VM's desktop while the developer
works on the host.

## Prerequisites (set up once on the VM)

- Windows 10/11.
- **.NET 10 SDK** (the projects target `net10.0-windows10.0.19041.0`; WPF +
  WinForms are used, so the .NET 10 *Desktop* runtime is required — the SDK
  includes it. The Windows 10 SDK version on the TFM unlocks the WinRT APIs,
  e.g. `Windows.Media.Ocr` for `ocr_screen`). `global.json` pins the build to
  the SDK 10.x band.
- **PowerShell 7+** (`pwsh`) — used by the test harness.
- Claude Code.
- Clone the repo to a stable path and update `.mcp.json` (see below) if the
  path differs from `C:\PROGRAMMING\MCP_Servers\windows-commander-mcp`.

## Solution layout

`WindowsCommander.slnx` — six projects:

| Project | Role |
|---|---|
| `WindowsCommander.Core` | Models + service interfaces (no platform code) |
| `WindowsCommander.Safety` | Risk classification (`RiskPolicyService`) |
| `WindowsCommander.Vision` | Screen capture, OCR, visual detection |
| `WindowsCommander.Windows` | Windows service implementations (P/Invoke, WPF/WinForms) |
| `WindowsCommander.McpServer` | The MCP server (stdio, `--http` shared instance, stdio bridge); `ToolDispatcher` maps ~60 tools |
| `tests/WindowsCommander.Tests` | xUnit tests |

## Build, test, publish

```pwsh
dotnet build WindowsCommander.slnx -c Release          # compile everything
dotnet test  WindowsCommander.slnx -c Release          # run xUnit tests
dotnet publish src/WindowsCommander.McpServer/WindowsCommander.McpServer.csproj -c Release -r win-x64
```

Published server exe (this is what `.mcp.json` launches):

```
src/WindowsCommander.McpServer/bin/Release/net10.0-windows10.0.19041.0/win-x64/publish/WindowsCommander.McpServer.exe
```

## The connection workflow — important

`.mcp.json` (repo root, not committed) points Claude Code at the published exe.

**The running server locks its own DLLs**, so `dotnet publish` fails while
Claude Code has the server connected. To deploy a change:

1. Disconnect `windows-commander` via `/mcp` in Claude Code.
2. `dotnet publish ...` (command above).
3. Reconnect via `/mcp`.

## The test harness — preferred way to iterate

Three scripts drive the **published exe directly** over stdio JSON-RPC, with
no Claude Code MCP client involved. Each spawns its own server instance and
shuts it down each run, so none holds the file lock — you do **not** need to
disconnect Claude Code to use them. If a *stray* server process is holding the
publish lock, kill it: `Get-Process WindowsCommander.McpServer | Stop-Process`.

```pwsh
pwsh tools/smoke-mcp.ps1    # fast: which tools are broken right now? (read-only)
pwsh tools/mutate-mcp.ps1   # the side-effecting tools, self-cleaning
pwsh tools/drive-mcp.ps1    # deep: the end-to-end typing scenario
pwsh tools/http-mcp.ps1     # shared instance: HTTP rules, security, bridge, shared state
```

The stdio harnesses set `WINDOWS_COMMANDER_STANDALONE=1` on the server they
spawn: without it the exe would bridge to a running shared instance and the
harness would test that instance instead of the new build. Keep it in any
new stdio harness. `http-mcp.ps1` (default exe: `artifacts\publish-dev`)
starts its own `--http` instance on port 47931 with its own discovery file
and mutex, so it never collides with a real shared instance. It is read-only
apart from one small box it draws and clears; run it with smoke.

- **`smoke-mcp.ps1`** — runs every *read-only* tool once (35 checks) and prints
  a PASS/FAIL matrix plus a one-line summary. Best first check after any
  change. Does **not** exercise destructive tools. Exit code 0 only if all pass.
- **`mutate-mcp.ps1`** — exercises the *mutating* tools (window state, input
  injection, UI Automation actions, file writes, env vars, process control).
  Every mutation is scoped to a throwaway target and reverted/cleaned up
  (temp dir removed, test env var deleted, spawned Notepads killed).
- **`drive-mcp.ps1`** — the full scenario: reset Notepad → `wait_for_window` →
  `focus_window` → clear → `type_text` → `capture_screen` →
  `capture_screen_region`. Screenshots land in `artifacts/`.

Iterate with: **edit → build → xUnit (+ smoke) → read the matrix**.

**Run the desktop harnesses in batches, not after every change.** The user
works on this machine while you test. `mutate-mcp.ps1` and `drive-mcp.ps1`
open Notepad windows, steal focus, inject input and draw overlays, which
interrupts the user and makes their typing go into the wrong window.

1. While you iterate, use `dotnet test` and `smoke-mcp.ps1` only. They are
   read-only and do not take focus.
2. Run `mutate-mcp.ps1` and `drive-mcp.ps1` once, at the end of a step,
   after the step builds and its xUnit tests pass. Collect all the fixes for
   that step first, then run them together.
3. If a desktop harness fails, fix all the failures you can see, then run it
   again. Do not run it again for each single fix.
4. Run a single harness scenario only when you cannot find the cause of a
   failure without it.

**Publish to a separate folder while MCP clients run.** Live Claude Code /
AiDesktopCompanion sessions lock the default `publish/` folder - do not kill
their servers. Publish elsewhere and pass `-ServerExe` (every harness takes it):

```pwsh
dotnet publish src/WindowsCommander.McpServer/WindowsCommander.McpServer.csproj -c Release -r win-x64 -o artifacts\publish-dev
pwsh tools/smoke-mcp.ps1 -ServerExe artifacts\publish-dev\WindowsCommander.McpServer.exe
```

**Never type into a user's Notepad tab.** Modern Notepad restores the previous
session's tabs, so a bare relaunch makes one of the *user's* files the active
tab. The harnesses therefore open their own file (`%TEMP%\wc-harness-<name>.txt`)
and resolve the window with `title_contains = 'wc-harness-<name>'`. Keep that
pattern in any new scenario. They also dot-source `tools/notepad-session.ps1`:
`Save-NotepadSession` closes Notepad and copies its session store
(`LocalState\TabState`, `WindowState`) aside, `Restore-NotepadSession` (in `finally`)
puts it back. Without this, a harness run replaced the user's stored tabs with
harness tabs (this happened once on 10.11.2026; the user's two tabs were lost).
Extend whichever harness covers the tool you are working on.

**Notepad-launch gotcha**: the harnesses launch Microsoft Notepad by explicit
path (`%SystemRoot%\System32\notepad.exe`). Bare `notepad` on PATH can resolve
to a Git/MSYS shim or an App Execution Alias — neither produces a window with
class `Notepad`. Resolve the window by `class_name` (`find_window`/
`wait_for_window` match `class_name` *exactly*); `process_name` is a substring
match, so `process_name: "Notepad"` also matches `notepad++`.

## Platform gotchas (already handled — don't regress these)

- **stdio encoding**: stdin/stdout are wrapped in UTF-8 streams in
  `Program.cs`. Without this the host's OEM code page corrupts non-ASCII text.
- **`nint`/`IntPtr` serialization**: window/process handles serialize via
  `NativeIntJsonConverter` (`Mcp/JsonOptions.cs`). `System.Text.Json` cannot
  serialize `IntPtr` natively.
- **Concurrent requests**: `Program.cs` does NOT await a `tools/call` before
  reading the next line. Each call runs on its own task and writes its response
  (tagged with its id) under a write lock, so responses can come back out of
  order. `ToolCallScheduler` keeps every desktop-driving tool in one serial lane
  (strict arrival order); only the tools in `DefaultConcurrentTools` (read-only,
  annotations, long polls) bypass it. `ask_user` / confirmations stay serial on
  purpose: input tools queue behind an open dialog. A new tool is serial unless
  you add it to that set. Harness note: `Invoke-Rpc` reads *the next line*, so it
  is only correct with one request in flight; for a deliberate overlap, write the
  raw request and read its line later (see mutate's activity section).
- **MCP protocol**: id-less requests are notifications and must get no reply;
  `protocolVersion` echoes the client's; tool failures return
  `{content,isError:true}`, never a JSON-RPC error.
- **`focus_window`**: Windows 11 reverts background-initiated activation.
  `WindowService.ForceForeground` clears the foreground-lock timeout, attaches
  thread input, and retries. `GetForegroundWindow()` is the only trusted check
  (`SetForegroundWindow`'s bool lies).
- **`type_text`**: pastes via the clipboard (set text → Ctrl+V → restore).
  Synthetic keystroke injection (`SendInput`) drops/repeats characters past
  ~12 events and is *not* used. `PasteText` snapshots **all** clipboard formats
  (images, file lists) and restores them; it waits 400 ms before restoring so
  the target consumes the paste first.
- **Computer-use feedback**: `ToolDispatcher` fires a sound
  (`ComputerUseNotifier`) and a pulsing screen-edge glow
  (`ControlIndicatorService.SignalActivity`) for every computer-use tool. The
  glow frames **one window per monitor** (each screen sized to its own
  resolution); a capture tool instead frames **just what it captures** — the
  captured screen, or the captured window's border (`SignalActivity`'s
  `bounds`, resolved by `IVisionService.ResolveCaptureGlowBounds` /
  `ResolveGlowBounds`). A `full_screen` capture, or any unresolvable target,
  falls back to framing every monitor. It never activates
  (`ShowActivated = false`) so it cannot steal focus. It settles to a faint idle
  border 2 s after the last call and hides after a further 3 s idle (see
  *Activity-chip queue* in Status).
- **WPF/WinForms threading**: clipboard and UI overlays need STA threads;
  see `RunOnStaThread`. Every WPF overlay (glow and annotations) lives on
  the one shared `OverlayThread.Shared` dispatcher (`OverlayInfrastructure.cs`).
- **DPI**: `Program.cs` calls `DpiAwareness.EnablePerMonitorV2()` before any
  window or screen API, so GetCursorPos, UIA bounds, GetWindowRect, capture and
  overlays all speak physical pixels on every monitor. Overlay windows are placed
  with `OverlayWindows.PlacePhysical` (SetWindowPos, applied twice because WPF
  resizes on WM_DPICHANGED), never with WPF `Left/Top` (DIPs). Annotation
  canvases are scaled by 1/DPI so one canvas unit is one screen pixel.
- **Click-through overlays**: `OverlayWindows.MakeClickThrough` adds
  `WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`.
  WPF `IsHitTestVisible = false` alone does not stop a layered window from
  taking clicks on its drawn pixels (a spotlight dims every pixel).

## Status — done this far

- MCP protocol correctness, UTF-8 streams, `IntPtr` converter.
- Full JSON input schemas for all ~60 tools.
- `capture_screen` returns an MCP `image` content type, downscaled.
- Captures are JPEG (quality 95) by default; `format: "png"` is lossless. GDI+'s
  PNG encoder was the largest part of a warm capture (60-130 ms, JPEG 3-5 ms).
- `--http` warms up the glow window, encoder and OCR in the background at start
  (`ServerComposition.WarmUpAsync`): the first WPF window alone costs over 1 s.
  stdio processes do not warm up.
- `focus_window` robust foreground activation (verified).
- `type_text` via clipboard paste, all-formats clipboard preservation (verified).
- Computer-use sound + per-monitor glowing border indicator; capture tools
  frame only the captured screen / window.
- **Risk gating**: `RiskPolicyService` is wired into `ToolDispatcher`. High-risk
  tools (process kills, file writes/deletes, env changes, script execution)
  require a local confirmation dialog before they run; the audit log records
  the risk level and any blocked attempt. See *Safety / unattended mode* below.
  The dialog shows the agent's optional `reason` argument and the exact action
  (command, paths, pid) built by `Mcp/ConfirmationPrompt.cs` (unit-tested).
- **Indicator phases**: the activity glow shows a bright pulse during an
  action, settles to a faint persistent border for 3 s (session still
  connected), then hides. High-risk actions glow orange with a "⚠" label.
- **Activity-chip queue**: recent actions render as a horizontal queue of
  labelled chips ("⚡ typing text") along the glow's top edge, newest
  highlighted, capped at 5. Because each action is its own chip, a screenshot
  caught mid-render shows fewer chips rather than one label misattributed to
  the wrong action.
- `smoke-mcp.ps1`: 54 read-only checks verified against a live desktop (incl.
  annotation error paths, the activity timeline and pointer context).
- Screen presence: annotations (`point_at`, `mark_area`, `highlight_element`,
  `clear_annotations`), the activity timeline (`get_current_context`,
  `get_activity`, `wait_for_context_change`) and `get_pointer_context`. Concurrent
  `tools/call` handling. Per-monitor DPI awareness (V2).
- Shared instance: Streamable HTTP transport (`--http`), single instance,
  discovery record, stdio bridge, per-session unattended and audit client.
  `http-mcp.ps1`: 40 checks verified (10.11.2026).
- `mutate-mcp.ps1`: 47 mutating checks verified (window state, input
  injection, UI Automation actions, file writes, env vars, process control),
  plus a capture *bring-to-front* check: a minimized target is raised before a
  default `capture_screen`, and stays minimized under `bring_to_front: false`.

## Safety / unattended mode

High-risk tools are gated behind a local Win32 confirmation dialog. The
dialog blocks the tool call until the local user answers (or it times out,
which counts as denied).

Automated runs cannot answer a dialog, so the server reads
`WINDOWS_COMMANDER_UNATTENDED` — set it to `1`/`true` to disable gating. All
three stdio harnesses set it on the server process they spawn. A real
Claude Code session runs **gated** unless you add the variable to `.mcp.json`'s
`env` block.

The bypass is **per client session** (`ToolCallContext.Unattended`, checked by
`ConfirmationGate.IsRequired`), never per process: a bridged stdio exe sends
its own env value as `Windows-Commander-Unattended` with `initialize`; an HTTP
client sends that header itself. The `--http` instance ignores the variable
in its own environment. Do not add any process-wide bypass to the shared
instance. Details: docs/safety.md.

## Shared instance (HTTP) and stdio bridge

- `--http [--port N] [--rotate-token]` (`HttpHost`): one long-running instance
  on `http://127.0.0.1:N/mcp` (default 47821). `--status` and `--stop` talk to
  it. Exit codes in `CommandLine.cs` (`ExitCodes`).
- Transport: `Http/HttpTransportServer.cs` on a `TcpListener` bound to
  `IPAddress.Loopback` with a small HTTP/1.1 parser (`Http/HttpWire.cs`).
  Not Kestrel (adds the 28,5 MB ASP.NET Core framework to the self-contained
  publish), not HttpListener (http.sys listens on every address and filters
  only by Host). Keep the parser strict; do not add a permissive path.
- `Http/RequestGate.cs` runs before routing: Host exactly `127.0.0.1:<port>`,
  no `Origin`, bearer token (constant time). Never log header values.
- `McpRequestHandler` answers every MCP method for stdio and HTTP alike;
  one `ToolCallScheduler` serves all sessions. A transport only moves bytes.
- Discovery record `http.json` (`Http/DiscoveryFile.cs`, override
  `WINDOWS_COMMANDER_DISCOVERY_FILE`): current-user-only ACL, atomic write,
  `running:false, pid:0` on clean shutdown (token kept). Single instance:
  `Http/SingleInstanceLock.cs` (`Local\` mutex named from the discovery path,
  held on its own thread).
- Bridge (`Bridge/StdioHttpBridge.cs`): in stdio mode, if
  `SharedInstanceClient.FindLiveAsync` finds a live instance and
  `WINDOWS_COMMANDER_STANDALONE` is not set, the exe proxies stdin/stdout to
  it and builds no services. Each line is posted on its own task (no
  head-of-line blocking); bodies pass through, ids untouched. On 404 or
  connection refused it replays the client's initialize against the
  rediscovered instance and retries once.
- `get_server_info` / `initialize._meta["windows-commander"]`: `mode` is
  `standalone`, `http`, or `bridge` (rewritten by the bridge).
- Live MCP clients run the exe from the default publish folder. While you
  develop, publish to `artifacts\publish-dev` and test with
  `http-mcp.ps1`; never stop a real shared instance or its clients.

## Next to test / verify

`smoke-mcp.ps1` + `mutate-mcp.ps1` cover the tool surface non-error against a
live desktop. Still worth deeper verification:

- **Visual correctness** — the harnesses assert results are non-error and
  shape-correct, but most do not pixel-verify. Open `artifacts/*.png` for
  `type_text`; spot-check `move_resize_window`, `set_window_state`, OCR.
- **Risk-gating dialog** — the *attended* path (a real high-risk call popping
  the confirmation dialog) cannot be harness-tested; verify it manually. The
  classification table is unit-tested and the unattended bypass is covered.
- **`launch_app`** non-path identifiers: `shell_uri`, `aumid`, `shortcut_name`
  (only `path` is exercised).
- **`open_path`** and `show_in_explorer` (intrusive — open windows; not in the
  harnesses).

## Known schema / agent-ergonomics notes

These were tightened to reduce wasted agent round-trips; they are regression-
covered by `smoke-mcp.ps1`'s "agent-efficiency features" section:

- `find_ui_element` / `read_ui_tree`: `control_type` is matched **exactly**
  against UIA programmatic names and is a schema `enum`. Notepad and most
  multi-line editors expose their text surface as `Document`, not `Edit`.
- `read_ui_tree` takes an optional `max_depth` (1–20, default 5) and returns
  `{ elements, truncated, maxDepth, elementCount }` — `truncated` tells the
  caller the tree was cut so it can re-request deeper. `find_ui_element` also
  accepts `max_depth`. To shrink the payload, `read_ui_tree` also takes
  `control_types` (keep only listed control types) and `interactable_only`
  (keep only elements with an actionable pattern); `truncated` is still
  computed over the full tree.
- `ocr_screen` runs real on-device OCR (`Windows.Media.Ocr`) over the captured
  pixels — it reads text drawn on screen, not just UIA metadata. One block per
  recognised line, bounds in virtual-screen coordinates.
- `find_window` / `wait_for_window`: `class_name` is matched exactly;
  `process_name` is a **substring** match by default (`"Notepad"` also matches
  `notepad++`) — pass `process_name_exact: true` for a whole-string match.
- `capture_screen` `target`: a multi-monitor `full_screen` capture downscales
  to an unreadable blur. Use `primary_screen` or `screen-N` (1-based, matches
  the `monitorId` scheme) to capture one monitor, or `cursor_screen` for the
  monitor under the mouse cursor (one call, no `get_pointer_context` first);
  `active_window` resolves the real foreground window.
- `capture_screen` / `ocr_screen` **window-target capture uses `PrintWindow`**:
  when the target names a *specific window* (a numeric `target` or an explicit
  `hwnd`), `VisionService.TryCaptureWindowBitmap` asks the window to paint its
  own pixels into a bitmap (`PrintWindow` + `PW_RENDERFULLCONTENT`). This reads
  the window correctly even when it is **occluded, off-screen, or behind the
  foreground window**, and — crucially — **without raising it or moving focus**.
  It falls back to a `CopyFromScreen` screen-scrape of the window's rect when
  `PrintWindow` returns a blank frame (some GPU/DWM-composited windows do; see
  `IsBlank`). *Why this exists:* a screen-scrape can only show an un-occluded
  window if that window is physically on top, and a background process can only
  put it on top by stealing focus. The earlier `FocusWindow` raise stole focus
  ("the terminal grabs focus"); its `SetWindowPos`/`SWP_NOACTIVATE` replacement
  preserved focus but **could not lift a window above the foreground window**, so
  it still photographed the occluder. `PrintWindow` sidesteps both problems.
- `capture_screen` / `ocr_screen` `bring_to_front` (default `true`): with
  `PrintWindow` doing the real work, this now only matters for a **minimized**
  target — `PrintWindow` cannot render a window with no laid-out surface, so the
  dispatcher (`MaybeBringCaptureTargetToFrontAsync` →
  `WindowService.RaiseWindowForCapture`) restores it first with a non-activating
  raise (`SW_SHOWNOACTIVATE`, then `SetWindowPos HWND_TOP | SWP_NOACTIVATE`),
  which does **not** steal focus. No effect for screen targets or `active_window`
  (`TryResolveCaptureWindowHandle` returns null for those). Pass
  `bring_to_front: false` to leave a minimized/background window untouched.
  `mutate-mcp.ps1` covers both paths (note it asserts *an image came back* and
  the window's minimized state, but does **not** pixel-verify un-occlusion —
  that gap is why the earlier raise regression went unnoticed; verify occlusion
  manually).

## Screen presence: annotations

- `point_at` (target: x/y, `element`, or `text`), `mark_area` (target: `rect`,
  `element`, or `text`; `style` box / spotlight / underline),
  `highlight_element` (`element`), `clear_annotations` (`id` or all).
  `AnnotationTarget.Create` (Core) validates *exactly one* target.
- `element` is the same `element_ref` every UIA tool uses (base64 runtime id,
  cached in `UiAutomationService`); resolved via `IUiAutomationService.GetUiElement`.
- `text` is located by `VisionService.LocateTextAsync`: word-level OCR over a
  *screen scrape* (what the user sees, not PrintWindow), one monitor at a time
  (one virtual-desktop image would be downscaled past legibility), then
  `TextMatchSelector` picks exact > partial > fuzzy, top-to-bottom. Labels of
  annotations already on screen are excluded so the agent does not point at
  its own label.
- Arrow direction and label placement are pure geometry in
  `Core/Annotations/ArrowGeometry.cs` (unit-tested): the tail never covers the
  target and stays inside the monitor's work area.
- Annotations are LOW risk and are **not** in `ComputerUseTools`: no chime, no
  glow, no chip (`ToolDispatcher.TriggersComputerUseCue`). Audit log still records them.
- To photograph them, use a screen scrape (`capture_screen_region` / `screen-N`):
  a window capture (PrintWindow) shows only the window's own pixels.

## Screen presence: activity timeline

- `ActivityTracker` (Windows) starts in `Program.cs`: three out-of-context
  `SetWinEventHook`s (foreground, focus, name change of the foreground window
  only) on a thread with a `GetMessage` loop; the callback only enqueues. A worker
  thread runs `ContextDebouncer` (Core, pure, unit-tested) and appends accepted
  changes to `ActivityRingBuffer` (Core: cursor paging, `missed`, `reset`, and
  long-poll waiters woken on append). Keep the WinEvent delegate in a field.
- Enrichment at commit time: focused element (identity only) and, for
  msedge / chrome / firefox, the address-bar URL (`BrowserUrlReader`: first Edit
  in tree order, cached per hwnd). Every UIA read is time-boxed (400 ms).
- `PrivacyBlockList` (Core) is applied in `ContextProbe.Snapshot` *before* any
  title/URL/element is read into an entry. Env vars: see docs/safety.md.
- Tools: `get_current_context` (live), `get_activity` (cursor / since / limit),
  `wait_for_context_change` (process_name, title_regex, cursor, timeout_ms <= 120 s).
  Per server process: each MCP client has its own timeline.
- Harness: mutate starts its server with `WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST=process:charmap`,
  so Character Map stands in for a password manager.

## Screen presence: pointer context

- `get_pointer_context` (`PointerContextService`): GetCursorPos, the monitor (id,
  bounds, work area, real DPI scale), `WindowFromPoint` -> GA_ROOT window, then UIA
  `AutomationElement.FromPoint` registered via `UiAutomationService.GetElementAtPoint`,
  so its `elementRef` works with point_at / highlight_element / invoke_ui_element.
  Password-field values are dropped, long values truncated (500 chars).
- `include_image`: `VisionService.CapturePointerCrop` (square of `radius`, clipped
  to the virtual screen, crosshair drawn at the cursor), returned as MCP image
  content; the JSON never carries the pixels (`Image` is `[JsonIgnore]`).
- Block list from the activity options: a blocked window yields
  `{blocked:true, window:{processName}}`, no element, no image.
- Click-through overlays are skipped by `WindowFromPoint`, so pointing works under a
  spotlight (drive step 13 checks this).

## type_text and background UIA reads

- `InputQuietGate`: `PasteText` holds it; every tracker / pointer UIA read
  (`ContextProbe.WithTimeout`) waits for it, and a paste waits up to 600 ms for reads
  already in flight. Keeps a UIA call into the target app from overlapping its
  clipboard read.
- Known open issue (pre-existing, reproduced with the pre-branch exe on 10.11.2026):
  on a busy desktop `type_text` sometimes pastes nothing (about 3 of 6 in a token
  probe). A longer restore delay (1500 ms) did not help, no other process wrote the
  clipboard while idle, and Ctrl+A / Delete via `send_hotkey` / `keyboard_action` do
  land. Drive step 7b fails when it happens; step 9 retries its setup paste.
  Probable cause, from the user: they were typing on the same machine while
  the harness ran, which moves focus and interleaves keystrokes with the
  paste. Retest this with no user input before you treat it as a server bug.

## Focus and user prompts

- `get_foreground_window`: the window that currently receives keyboard input
  (`GetForegroundWindow`), as a `WindowDetails`; `{ "window": null }` when
  there is none. While the session is locked it reports `LockApp`'s
  "Windows Default Lock Screen" window.
- `get_focused_ui_element`: UIA `AutomationElement.FocusedElement` with an
  `element_ref`, its process, and the top-level window (nearest ancestor with
  an HWND, then `GetAncestor(GA_ROOT)`). Use it before `type_text` to check
  where the text lands.
- `ask_user`: a WinForms dialog (`UserPromptForm`) with up to 6 option buttons
  and an optional text field. Returns `decision` (`answered` / `cancelled` /
  `timeout`), `choice` and `text`. The form closes itself when the timeout
  elapses. Not risk-gated.
- `request_user_confirmation` and the risk-gating dialog use the same form
  with "Allow (Enter)" / "Deny (Esc)". The server is a background process, so
  the form calls `WindowService.ForceForeground` on Shown; without it Windows
  only flashes the taskbar and the keys go to the previous window. Enter or
  Space approves, Esc or the close box denies. `mutate-mcp.ps1` checks the
  dialog is the foreground window and answers it with a bare key tap for
  each of Enter, Space and Esc. `mutate-mcp.ps1` covers the timeout
  path (and checks the dialog is gone) and the answered path, where a second
  server instance types into the field and clicks a button via UIA.

## Conventions

- C# top-level statements, records, nullable enabled. Match surrounding style.
- Keep platform P/Invoke in `WindowsCommander.Windows/Native/NativeMethods.cs`.
- New tools: implement the service + interface, add a case and a full JSON
  schema in `ToolDispatcher`, and add it to `ComputerUseTools` if it drives
  the desktop.
- Git branch: `main`. Commit/push only when asked.

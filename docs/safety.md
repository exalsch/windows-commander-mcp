# Safety and Permissions

Windows Commander MCP is intended to automate a real Windows desktop, so safety is a first-class design concern.

## Current Safety Features

### Audit Logging

Each tool call dispatched through the MCP server records:

- Operation ID
- Tool name
- Start time
- End time
- Status (`success`, `error`, or `blocked:<decision>`)
- Redacted arguments
- Error summary, when applicable
- Risk level
- Session id and client name (`initialize.params.clientInfo.name`) of the
  client that made the call. On the shared instance one log holds the calls
  of every client; a standalone stdio server records `stdio-<id>`.

Audit history is in-memory and available through `get_operation_history`.
Every tool is recorded, including the low-risk screen-presence tools below.

### Sensitive Argument Redaction

When sensitive arguments are hidden, keys containing these terms are redacted:

- `password`
- `token`
- `secret`
- `key`

### Risk Classification

The `RiskPolicyService` classifies every tool as low, medium, or high risk.

High-risk tools include:

- `manage_process`
- `write_file`
- `copy_move_delete_path`
- `set_environment_variable`
- `execute_powershell`
- `execute_process`

Medium-risk tools include computer-control, UI automation, screen capture,
shell launch, and window mutation actions.

### Confirmation Dialog

High-risk tools block on a local confirmation dialog (Enter or Space allows,
Esc or the close box denies, a timeout denies) before they run. The dialog
names the client that asks, the reason the agent gave (the optional `reason`
argument every gated tool takes) and the exact action in a read-only box:
the PowerShell command, the executable and its arguments, the paths, the
process name and pid, or the variable and value (`ConfirmationPrompt`, long
text cut at 4.000 characters). Set `WINDOWS_COMMANDER_UNATTENDED=1` to bypass
it for automated hosts.

The bypass is a property of **one client session**, never of the process
(`ConfirmationGate.IsRequired`, decided per call from the session):

| How the client connects | How it asks for unattended | Scope |
|---|---|---|
| stdio, standalone | `WINDOWS_COMMANDER_UNATTENDED=1` in its env | its own server process |
| stdio, bridged to the shared instance | `WINDOWS_COMMANDER_UNATTENDED=1` in its env; the bridge sends it as `Windows-Commander-Unattended: 1` with `initialize` | that session only |
| HTTP | header `Windows-Commander-Unattended: 1`, or `initialize.params._meta["windows-commander/unattended"]: true` | that session only |

The default is attended. The shared instance ignores
`WINDOWS_COMMANDER_UNATTENDED` in its own environment (it warns on stderr),
so whichever client or launcher started it cannot switch the gate off for
everyone. `get_server_info` shows the calling session's `unattended` value.

Any holder of the bearer token can open an unattended session. That gives no
more power than the token already does: anyone who can read the token (the
same Windows user) can also start the exe standalone with the variable set.

### Visual and Audio Cues

Every computer-use tool (input, window changes, capture, UI actions, app
launch) plays a short chime and pulses a screen-edge glow with a chip that
names the action. High-risk actions glow orange with a "⚠" marker. The glow
is click-through and never activates, so it cannot steal focus.

## Screen Presence Tools (low risk)

These tools let an assistant show the user something on screen. They are
classified **low risk** explicitly (`RiskPolicyService.LowRiskScreenTools`),
are never confirmation-gated, and **do not** trigger the chime, the glow, or
an activity chip: an arrow on the screen is not the agent taking control.
They are still recorded in the audit log.

- `point_at`, `mark_area`, `highlight_element`, `clear_annotations`
- `get_current_context`, `get_activity`, `wait_for_context_change`, `get_pointer_context` (read-only)

Why they are low risk:

- The overlays are click-through (`WS_EX_TRANSPARENT`), non-activating
  (`WS_EX_NOACTIVATE`, `ShowActivated = false`) and have no taskbar entry
  (`WS_EX_TOOLWINDOW`). They never take focus and never block a click or a
  key press; a spotlight dims the screen but clicks still go through.
- They inject no input and change no window state.
- Every annotation expires (default 8 s, at most 1 hour) unless the caller
  asks for `duration_ms: 0`; `clear_annotations` removes them at any time,
  and all of them disappear when the server process exits.
- A target that cannot be resolved (unknown element, text not found, point
  off every screen) returns an error and draws nothing.

A `text` target is located with on-device OCR over a screen scrape of the
monitor(s) or the scoped window. The pixels are read in memory only; no image
is stored or returned.

## Activity Timeline and Privacy

`get_current_context`, `get_activity` and `wait_for_context_change` are
read-only and low risk (also in `LowRiskScreenTools`). They read the
timeline of a background tracker that starts with the server.

What the tracker records, per debounced context change (the user stays on a
window for about 1,5 s; quick Alt-Tab hops are dropped):

- UTC timestamp, window handle, process id and name, window title
- for Edge, Chrome and Firefox: the address-bar URL (via UI Automation)
- the focused element's name, control type and automation id (never its
  value or text)
- dwell time, once the user moves on

What it never does:

- It never takes a screenshot and never reads pixels.
- It keeps everything in memory only (a ring buffer of 200 entries by
  default). Nothing is written to disk; the timeline ends with the process.
- It does not record anything for **blocked** windows except
  `{ blocked: true, processName }` plus timing. No title, URL, handle or
  focused element is read into the entry, and a title change inside a blocked
  window is not a new entry.

### Block list

Default block list:

- Processes: KeePass, KeePassXC, 1Password, Bitwarden, LastPass, Dashlane,
  Enpass, RoboForm, NordPass, Keeper, ProtonPass, pwsafe, CredentialUIBroker
  (the Windows credential prompt).
- Window titles (case-insensitive regex): `InPrivate`, `Incognito`,
  `Inkognito`, `Private Browsing`, `Privater Modus`, and the names KeePass,
  1Password and Bitwarden (for their web vaults in a browser).

Configure with environment variables (for example in the `env` block of
`.mcp.json`):

| Variable | Effect |
|---|---|
| `WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST` | Extra entries, separated by `;`: `process:<name>` (exact, `.exe` optional), `title:<regex>`, or a bare process name. Example: `process:Signal;title:^Payroll` |
| `WINDOWS_COMMANDER_ACTIVITY_BLOCKLIST_DEFAULTS` | `0` drops the default list (only your entries apply). |
| `WINDOWS_COMMANDER_ACTIVITY` | `0` turns the tracker off: no hooks run; `get_activity` and `wait_for_context_change` return an error, `get_current_context` still answers live. |
| `WINDOWS_COMMANDER_ACTIVITY_DEBOUNCE_MS` | How long the user must stay before a switch counts (default 1500, 0 to 60000). |
| `WINDOWS_COMMANDER_ACTIVITY_CAPACITY` | Ring buffer size (default 200, 10 to 5000). |

An invalid `title:` regex is skipped and reported on stderr; the server still
starts.

Limits of title matching: a private window is recognised by its title. Edge
InPrivate and Firefox private windows mark every title; Chrome marks only
some Incognito pages. Add `title:` entries for anything else that must stay
private.

`get_pointer_context` (read-only, low risk) applies the same block list: over a
blocked window it returns `{ blocked: true, window: { processName } }` only,
with no element and no image, even when `include_image` is set. The value of
a password field under the cursor is never returned.

The timeline is **per server process**: each standalone stdio server has its
own tracker and timeline. All clients of the shared instance (HTTP or
bridged stdio) read the one timeline of that instance.

## Shared HTTP Instance

`WindowsCommander.McpServer.exe --http` runs one instance that every client
shares. It owns the desktop services (activity tracker, overlays, audit log,
confirmation dialog, control indicators); a bridged stdio exe runs none of
them. Its security model:

- **Loopback only.** It binds `127.0.0.1` (IPv4 loopback) with exclusive
  address use. It never binds `0.0.0.0` or `::`; `localhost` is not used
  because it can resolve to `::1`. A connection from a non-loopback address
  is dropped.
- **Host check (DNS rebinding).** The `Host` header must be exactly
  `127.0.0.1:<port>`, otherwise 403. A rebinding attack points an attacker's
  domain at 127.0.0.1, so its requests carry that domain as `Host`.
- **No browsers.** Any `Origin` header (even `null`), or a `Sec-Fetch-Site`
  other than `none`, is refused with 403. MCP clients send neither.
- **Bearer token.** Every request needs `Authorization: Bearer <token>`,
  compared in constant time; otherwise 401. The token (256 random bits,
  base64url) is created at first start and kept in the discovery record,
  so clients configured with it keep working across restarts.
  `--rotate-token` makes a new one. The token is never logged; `--status`
  does not print it.
- **Discovery record.** `%LOCALAPPDATA%\WindowsCommander\http.json` (override:
  `WINDOWS_COMMANDER_DISCOVERY_FILE`) holds url, port, pid, token, version,
  startedAt, instanceId and running. It is written atomically with a
  protected ACL that grants the current user only (no inherited entries).
  Clean shutdown sets `running: false` and `pid: 0` and keeps the token.
  A client treats a record as stale unless it says running, its pid is alive
  and was not reused, and `/health` answers with that pid for the token.
- **Single instance.** A `Local\` named mutex (per logon session, derived
  from the discovery file path) allows one `--http` instance; a second start
  exits with code 3.
- **Sessions.** `Mcp-Session-Id` values are 128 random bits. A session ends
  on `DELETE`, when the bridge's client disconnects, at shutdown, or when
  more than 256 sessions exist (least recently used first). Ending a session
  cancels its long polls.
- **One serial lane for all clients.** Desktop-driving tools from different
  clients run one at a time in arrival order (`ToolCallScheduler`), so two
  clients' input never interleaves.
- **Headless, interactive session.** It must run in the logged-on user's
  session (it draws overlays and shows the confirmation dialog). It is not a
  Windows service: services run in session 0 and cannot draw on the desktop.

## Pending Safety Features

These planned safety features are not implemented yet:

- Persistent audit history
- Policy configuration from file
- Per-tool/action/path confirmation rules

## Recommended Operating Practices

- Run the MCP server as a normal user unless elevation is explicitly required.
- Avoid running against elevated target apps from a non-elevated server; Windows may block access.
- Treat `execute_powershell`, `execute_process`, `write_file`, and `copy_move_delete_path` as high-impact tools.
- Prefer read-only discovery tools before mutation tools.
- Review `get_operation_history` when debugging or auditing behavior.

## Policy Pipeline

Each `tools/call` runs through:

1. Classify operation risk.
2. Apply the confirmation policy (high risk, unless the calling session is unattended).
3. Show visual/acoustic control indicators for computer-use tools.
4. Validate arguments and execute the operation.
5. Normalize result/errors (`isError` results, never protocol errors).
6. Record an audit entry.

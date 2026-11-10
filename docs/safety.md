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
Esc or the close box denies, a timeout denies) before they run. Set
`WINDOWS_COMMANDER_UNATTENDED=1` to bypass it for automated hosts.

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
2. Apply the confirmation policy (high risk, unless unattended).
3. Show visual/acoustic control indicators for computer-use tools.
4. Validate arguments and execute the operation.
5. Normalize result/errors (`isError` results, never protocol errors).
6. Record an audit entry.

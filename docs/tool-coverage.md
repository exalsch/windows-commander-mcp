# Tool Coverage

This document tracks implementation status against `specs/initial_definition.md`.

## Implemented

### Process & Window Orchestration

- `list_processes`
- `get_process_details`
- `manage_process`
- `list_windows`
- `find_window`
- `get_foreground_window`
- `focus_window`
- `move_resize_window`
- `set_window_state`
- `wait_for_window`
- `enumerate_child_windows`

### Hardware Simulation

- `mouse_action`
- `type_text`
- `send_hotkey`
- `keyboard_action`
- `mouse_wheel`
- `get_cursor_position`
- `set_cursor_position`
- `input_sequence`

### Vision & Context Extraction

- `capture_screen` of the monitor under the mouse cursor (`cursor_screen`), one monitor, all monitors, or a window
- `capture_screen_region` (both: `format` `jpeg` (default) or `png`)
- `read_ui_tree`
- `find_ui_element`
- `invoke_ui_element`
- `set_ui_value`
- `get_ui_element_details`
- `get_focused_ui_element`
- `ocr_screen` via on-device OCR (`Windows.Media.Ocr`) over the captured pixels
- `detect_visual_elements` via local window/UI metadata candidates

### Screen Presence (pointing at the user's screen)

- `point_at` - arrow with optional label at x/y, a UIA element, or OCR-located text
- `mark_area` - box, spotlight or underline at a rect, a UIA element, or OCR-located text
- `highlight_element` - `mark_area` on a UIA element
- `clear_annotations` - remove one annotation by id, or all
- `get_current_context` - live foreground window, focused element, browser URL, plus the last N context changes
- `get_activity` - the debounced activity timeline, paged by cursor or timestamp
- `wait_for_context_change` - long poll for the next (optionally filtered) context change
- `get_pointer_context` - cursor, monitor, window/process and UIA element under the cursor (with an element_ref), optional PNG crop

### System State & Execution

- `execute_powershell`
- `execute_process`
- `clipboard_access` for text only
- `get_screen_details`
- `get_screen_at_point`
- `get_display_metrics`
- `get_window_screen_info`
- `identify_screens`
- `show_notification`
- `get_system_info`
- `get_environment_variable`
- `set_environment_variable`

### File System & Shell Integration

- `list_directory`
- `read_file`
- `write_file`
- `copy_move_delete_path` for `copy`, `move`, and permanent `delete`
- `get_file_properties` with file metadata, version info, and optional `SHA256`, `SHA1`, or `MD5` hashes
- `open_path`
- `show_in_explorer`
- `search_files`

### Windows Services, Registry & Scheduled Tasks

- `list_services`
- `read_registry`

### Applications, Packages & Shortcuts

- `list_installed_apps`
- `launch_app`

### Safety, Permissions & Session Control

- `get_operation_history`
- `show_control_indicator`
- `hide_control_indicator`
- `configure_control_indicators`
- `get_control_indicator_status`
- `request_user_confirmation`
- `ask_user`
- Risk classification service
- In-memory audit log
- Sensitive argument redaction

## Partially Implemented

- `clipboard_access`
  - Implemented: `text`
  - Pending: `html`, `file_drop_list`, `image`

- `copy_move_delete_path`
  - Implemented: `copy`, `move`, `delete`
  - Pending: `recycle`

- `get_file_properties`
  - Implemented: metadata, version info, hashes
  - Pending: alternate data streams and security descriptor summary

## Implementation Notes

- Every tool has a full JSON input schema in `ToolDispatcher`.
- Control indicators use a persistent topmost WPF border overlay window plus the configured audio cue.
- `ocr_screen` is local-only: it runs the on-device `Windows.Media.Ocr` engine over the captured pixels (it reads what is drawn, not UIA metadata). No cloud OCR.
- Annotations (`point_at`, `mark_area`, `highlight_element`) are click-through, topmost, non-activating WPF windows, one per monitor they touch, placed in physical pixels. Text targets are found with the same OCR engine at word level, over a screen scrape (what the user sees), one monitor at a time.
- The activity timeline (`ActivityTracker`) is a background `SetWinEventHook` listener (foreground, focus, foreground-title changes) with a 1,5 s debounce and a 200-entry in-memory ring buffer. It is **per server process**: every MCP client that launches its own server has its own timeline, until a shared single-instance transport exists. Browser URLs are read from the address bar via UI Automation for Edge, Chrome and Firefox (verified on Chrome).
- `tools/call` requests are processed concurrently and answered by id, so a long poll never blocks other calls; desktop-driving tools still run one at a time in arrival order (`ToolCallScheduler`).
- Current implementation targets Windows interactive desktop use and `.NET 10`.

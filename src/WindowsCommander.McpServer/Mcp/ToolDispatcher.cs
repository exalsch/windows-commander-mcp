using System.Globalization;
using System.Text.Json;
using WindowsCommander.Core.Annotations;
using WindowsCommander.Core.Models;
using WindowsCommander.Core.Safety;
using WindowsCommander.Core.Services;

namespace WindowsCommander.McpServer.Mcp;

public sealed class ToolDispatcher
{
    private readonly IProcessService processService;
    private readonly IWindowService windowService;
    private readonly IScreenService screenService;
    private readonly ISystemInfoService systemInfoService;
    private readonly IExecutionService executionService;
    private readonly IEnvironmentService environmentService;
    private readonly IClipboardService clipboardService;
    private readonly IFileSystemService fileSystemService;
    private readonly IShellService shellService;
    private readonly IWindowsServiceDiscoveryService windowsServiceDiscoveryService;
    private readonly IRegistryService registryService;
    private readonly IApplicationService applicationService;
    private readonly IInputService inputService;
    private readonly IVisionService visionService;
    private readonly IUiAutomationService uiAutomationService;
    private readonly IControlIndicatorService controlIndicatorService;
    private readonly IAnnotationService annotationService;
    private readonly IActivityTracker activityTracker;
    private readonly IPointerContextService pointerContextService;
    private readonly IAuditLog auditLog;
    private readonly IRiskPolicyService riskPolicy;
    // When true, high-risk tools are gated behind a local confirmation dialog.
    // Disabled (unattended mode) for automated harness/CI runs. A calling
    // session can also opt out for itself (ToolCallContext.Unattended).
    private readonly bool requireConfirmation;
    // Describes this server instance and the calling session for
    // get_server_info; supplied by the transport layer.
    private readonly Func<ToolCallContext?, object>? serverInfoProvider;
    private readonly ComputerUseNotifier notifier = new();

    // Pause after raising a capture target to the foreground so the desktop
    // compositor paints it before the capture reads the screen pixels.
    private const int CaptureForegroundSettleMs = 150;

    // Tools that actively drive the desktop (mouse, keyboard, windows, UI,
    // screen capture). A call to one of these plays the computer-use chime.
    private static readonly HashSet<string> ComputerUseTools = new(StringComparer.Ordinal)
    {
        "manage_process",
        "focus_window", "move_resize_window", "set_window_state",
        "mouse_action", "type_text", "send_hotkey", "keyboard_action", "mouse_wheel",
        "set_cursor_position", "input_sequence",
        "capture_screen", "capture_screen_region",
        "invoke_ui_element", "set_ui_value",
        "launch_app", "open_path", "show_in_explorer"
    };

    // True when a call to the tool plays the computer-use chime and pulses the
    // activity glow. Annotation and read-only presence tools never do: an
    // arrow on the screen is not the agent taking control.
    public static bool TriggersComputerUseCue(string toolName)
    {
        return ComputerUseTools.Contains(toolName);
    }

    public ToolDispatcher(
        IProcessService processService,
        IWindowService windowService,
        IScreenService screenService,
        ISystemInfoService systemInfoService,
        IExecutionService executionService,
        IEnvironmentService environmentService,
        IClipboardService clipboardService,
        IFileSystemService fileSystemService,
        IShellService shellService,
        IWindowsServiceDiscoveryService windowsServiceDiscoveryService,
        IRegistryService registryService,
        IApplicationService applicationService,
        IInputService inputService,
        IVisionService visionService,
        IUiAutomationService uiAutomationService,
        IControlIndicatorService controlIndicatorService,
        IAnnotationService annotationService,
        IActivityTracker activityTracker,
        IPointerContextService pointerContextService,
        IAuditLog auditLog,
        IRiskPolicyService riskPolicy,
        bool requireConfirmation,
        Func<ToolCallContext?, object>? serverInfoProvider = null)
    {
        this.processService = processService;
        this.windowService = windowService;
        this.screenService = screenService;
        this.systemInfoService = systemInfoService;
        this.executionService = executionService;
        this.environmentService = environmentService;
        this.clipboardService = clipboardService;
        this.fileSystemService = fileSystemService;
        this.shellService = shellService;
        this.windowsServiceDiscoveryService = windowsServiceDiscoveryService;
        this.registryService = registryService;
        this.applicationService = applicationService;
        this.inputService = inputService;
        this.visionService = visionService;
        this.uiAutomationService = uiAutomationService;
        this.controlIndicatorService = controlIndicatorService;
        this.annotationService = annotationService;
        this.activityTracker = activityTracker;
        this.pointerContextService = pointerContextService;
        this.auditLog = auditLog;
        this.riskPolicy = riskPolicy;
        this.requireConfirmation = requireConfirmation;
        this.serverInfoProvider = serverInfoProvider;
    }

    public object ListTools()
    {
        return new
        {
            tools = new[]
            {
                Tool("list_processes", "Retrieves a list of currently running processes.",
                    Str("filter_name", "Case-insensitive substring to match against process names."),
                    Bool("sort_by_memory", "Sort by working-set memory descending when true.")),
                Tool("get_process_details", "Fetches deep system information for a specific process.",
                    Int("pid", "Process id to inspect.", required: true)),
                Tool("manage_process", "Terminates or closes a process.",
                    Int("pid", "Process id to act on.", required: true),
                    Str("action", "How to stop the process.", true, "terminate", "kill", "kill_tree", "close_main_window"),
                    Str("reason", "Why you need this action, in one sentence. Shown to the user in the confirmation dialog next to the exact action.")),
                Tool("list_windows", "Returns a hierarchical list of active, visible windows."),
                Tool("find_window", "Locates windows by title, class name, executable name, process ID, or visibility state.",
                    Str("title_contains", "Case-insensitive substring to match against window titles."),
                    Str("class_name", "Exact Win32 window class name to match."),
                    Str("process_name", "Owning executable name to match (with or without .exe). Matched as a case-insensitive substring unless process_name_exact is true."),
                    Bool("process_name_exact", "Match process_name as a whole, case-insensitively, instead of a substring (default false). Set true to avoid e.g. 'notepad' also matching 'notepad++'."),
                    Int("pid", "Owning process id to match."),
                    Bool("visible_only", "Restrict results to visible windows when true.")),
                Tool("get_foreground_window", "Returns the window that currently has the foreground (the one receiving keyboard input): handle, title, class, process and bounds. Returns null when no window is in the foreground. Use get_focused_ui_element for the exact control inside it."),
                Tool("focus_window", "Brings a window to the foreground.",
                    Int("window_handle", "Native window handle (HWND) to focus.", required: true)),
                Tool("move_resize_window", "Moves and resizes a window.",
                    Int("window_handle", "Native window handle (HWND) to move.", required: true),
                    Int("x", "New left position in virtual-screen pixels."),
                    Int("y", "New top position in virtual-screen pixels."),
                    Int("width", "New width in pixels."),
                    Int("height", "New height in pixels.")),
                Tool("set_window_state", "Changes a window state.",
                    Int("window_handle", "Native window handle (HWND) to update.", required: true),
                    Str("state", "Target window state.", true, "hide", "normal", "restore", "minimize", "maximize")),
                Tool("wait_for_window", "Waits until a matching window appears.",
                    Str("title_contains", "Case-insensitive substring to match against window titles."),
                    Str("class_name", "Exact Win32 window class name to match."),
                    Str("process_name", "Owning executable name to match. Matched as a case-insensitive substring unless process_name_exact is true."),
                    Bool("process_name_exact", "Match process_name as a whole, case-insensitively, instead of a substring (default false). Set true to avoid e.g. 'notepad' also matching 'notepad++'."),
                    Int("pid", "Owning process id to match."),
                    Int("timeout_ms", "Maximum time to wait in milliseconds (default 30000).")),
                Tool("enumerate_child_windows", "Enumerates child windows for a parent window.",
                    Int("window_handle", "Parent native window handle (HWND).", required: true)),
                Tool("mouse_action", "Performs mouse movements and clicks.",
                    Str("action", "Mouse action to perform.", true, "move", "click", "double_click", "drag"),
                    Str("button", "Mouse button to use.", false, "left", "right", "middle"),
                    Int("x", "Target X coordinate in virtual-screen pixels."),
                    Int("y", "Target Y coordinate in virtual-screen pixels."),
                    Int("target_hwnd", "Optional window handle to resolve coordinates against.")),
                Tool("type_text", "Injects a stream of keystrokes into the focused window.",
                    Str("text", "Text to type into the currently focused control.", required: true),
                    Int("speed_ms", "Delay between keystrokes in milliseconds.")),
                Tool("send_hotkey", "Executes keyboard shortcuts.",
                    StrArray("modifiers", "Modifier keys held down, e.g. ctrl, alt, shift, win.", required: true),
                    Str("key", "Primary key pressed while the modifiers are held.", required: true)),
                Tool("keyboard_action", "Sends low-level key press, release, or tap events.",
                    Str("action", "Key event to send.", true, "press", "release", "tap"),
                    Str("key", "Key name to act on.", required: true),
                    Int("repeat", "Number of times to repeat the action."),
                    Int("delay_ms", "Delay between repeats in milliseconds.")),
                Tool("mouse_wheel", "Scrolls at the current cursor location or target.",
                    Str("direction", "Scroll direction.", true, "up", "down", "left", "right"),
                    Int("amount", "Number of scroll increments.", required: true),
                    Int("target_hwnd", "Optional window handle to scroll over."),
                    Int("x", "Optional X coordinate to scroll over."),
                    Int("y", "Optional Y coordinate to scroll over.")),
                Tool("get_cursor_position", "Returns the current cursor position."),
                Tool("set_cursor_position", "Moves the cursor to a virtual-screen coordinate.",
                    Int("x", "Target X coordinate in virtual-screen pixels.", required: true),
                    Int("y", "Target Y coordinate in virtual-screen pixels.", required: true),
                    Int("duration_ms", "Animation duration for the move in milliseconds.")),
                Tool("input_sequence", "Executes a sequence of input actions.",
                    StepsParam("steps", "Ordered input steps to execute.", required: true),
                    Bool("abort_on_error", "Stop the sequence on the first failing step (default true).")),
                Tool("capture_screen", "Captures pixels from the screen and returns an image.",
                    Str("target", "What to capture: 'cursor_screen' (the monitor under the mouse cursor), 'primary_screen', 'screen-N' (one monitor, 1-based), 'active_window', a numeric window handle, or 'full_screen' (all monitors in one image; text is unreadable on multi-monitor setups).", required: true),
                    Int("hwnd", "Explicit window handle to capture (overrides target)."),
                    Int("max_dimension", "Cap the longest image side in pixels; the capture is downscaled to fit (default 1400)."),
                    Str("format", "Image format: 'jpeg' (default; fast and small, text stays readable) or 'png' (lossless, slower and larger; use it for exact pixels or colours)."),
                    Bool("bring_to_front", "When the target is a specific window (hwnd or a numeric target), its own pixels are captured directly (via PrintWindow), so an occluded, off-screen, or background window is captured correctly without stealing focus or bringing it in front of what the user is working in. bring_to_front (default true) only restores the target first if it is minimized so it can be rendered. No effect for screen or active_window targets. Pass false to leave a minimized/background window untouched.")),
                Tool("capture_screen_region", "Captures a rectangular screen region as an image.",
                    Int("x", "Region left position in virtual-screen pixels.", required: true),
                    Int("y", "Region top position in virtual-screen pixels.", required: true),
                    Int("width", "Region width in pixels.", required: true),
                    Int("height", "Region height in pixels.", required: true),
                    Str("monitor_id", "Optional monitor identifier the region belongs to."),
                    Int("max_dimension", "Cap the longest image side in pixels (default 1400)."),
                    Str("format", "Image format: 'jpeg' (default; fast and small, text stays readable) or 'png' (lossless, slower and larger; use it for exact pixels or colours).")),
                Tool("read_ui_tree", "Reads the UI Automation tree for a window. Returns a result object with the flattened 'elements' list plus 'truncated' (true when elements deeper than max_depth were dropped), 'maxDepth', and 'elementCount'. Use control_types / interactable_only to shrink the payload to the elements you care about.",
                    Int("hwnd", "Native window handle (HWND) whose UI tree to read.", required: true),
                    Int("max_depth", "Maximum tree depth to descend, clamped to 1..20 (default 5). Increase if the result reports truncated=true."),
                    StrArray("control_types", "Optional: keep only elements whose UI Automation control type is in this list (e.g. [\"Button\",\"Edit\",\"MenuItem\"]). Omit to return every control type. Truncation is still computed over the full tree."),
                    Bool("interactable_only", "Optional: keep only elements that expose an actionable pattern (Invoke, Toggle, SelectionItem, ExpandCollapse or Value), dropping structural noise like panes and static text.")),
                Tool("find_ui_element", "Searches UI Automation elements.",
                    Int("hwnd", "Native window handle (HWND) to search within.", required: true),
                    Int("max_depth", "Maximum tree depth to search, clamped to 1..20 (default 5). Increase if a deeply nested element is not found."),
                    Str("name_contains", "Case-insensitive substring to match against element names."),
                    Str("automation_id", "Exact AutomationId to match."),
                    Str("control_type", "UI Automation control type to match (matched exactly). Note: most multi-line text editors, including Notepad, expose their editing surface as 'Document', not 'Edit'.", false,
                        "Button", "Calendar", "CheckBox", "ComboBox", "Edit", "Hyperlink", "Image", "ListItem",
                        "List", "Menu", "MenuBar", "MenuItem", "ProgressBar", "RadioButton", "ScrollBar", "Slider",
                        "Spinner", "StatusBar", "Tab", "TabItem", "Text", "ToolBar", "ToolTip", "Tree", "TreeItem",
                        "Custom", "Group", "Thumb", "DataGrid", "DataItem", "Document", "SplitButton", "Window",
                        "Pane", "Header", "HeaderItem", "Table", "TitleBar", "Separator", "SemanticZoom", "AppBar"),
                    Str("class_name", "Element class name to match."),
                    Bool("enabled_only", "Restrict results to enabled elements when true.")),
                Tool("invoke_ui_element", "Invokes a UI Automation element action.",
                    Str("element_ref", "Element reference returned by find_ui_element or read_ui_tree.", required: true),
                    Str("action", "Action to invoke on the element.", true, "invoke", "select", "expand", "collapse", "toggle", "focus")),
                Tool("set_ui_value", "Sets an editable UI Automation value.",
                    Str("element_ref", "Element reference for an editable control.", required: true),
                    Str("value", "New value to set.", required: true)),
                Tool("get_ui_element_details", "Gets detailed UI Automation element information.",
                    Str("element_ref", "Element reference to inspect.", required: true)),
                Tool("get_focused_ui_element", "Returns the UI Automation element that currently has keyboard focus, system-wide, with its element_ref (usable with invoke_ui_element / set_ui_value), owning process, and top-level window handle and title. Check this before type_text to confirm where the text will land."),
                Tool("ocr_screen", "Extracts local visible text metadata from a screen/window region.",
                    Str("target", "What to read: 'cursor_screen' (the monitor under the mouse cursor), 'primary_screen', 'screen-N' (one monitor, 1-based), 'active_window', a numeric window handle, or 'full_screen' (all monitors in one image; text is unreadable on multi-monitor setups).", required: true),
                    Int("hwnd", "Explicit window handle to read."),
                    RectParam("region", "Optional sub-region to limit the read."),
                    Bool("bring_to_front", "When the target is a specific window (hwnd or a numeric target), its own pixels are read directly (via PrintWindow), so an occluded, off-screen, or background window is read correctly without stealing focus or bringing it in front of what the user is working in. bring_to_front (default true) only restores the target first if it is minimized so it can be rendered. No effect for screen or active_window targets. Pass false to leave a minimized/background window untouched.")),
                Tool("detect_visual_elements", "Detects local visual candidates from windows/UI metadata.",
                    Str("target", "What to scan: 'cursor_screen' (the monitor under the mouse cursor), 'primary_screen', 'screen-N' (one monitor, 1-based), 'active_window', a numeric window handle, or 'full_screen' (all monitors in one image; text is unreadable on multi-monitor setups).", required: true),
                    Int("hwnd", "Explicit window handle to scan."),
                    RectParam("region", "Optional sub-region to limit the scan."),
                    StrArray("element_types", "Element categories to detect, e.g. window.")),
                Tool("get_screen_details", "Retrieves detailed information about every attached screen."),
                Tool("get_screen_at_point", "Resolves which screen contains a specific virtual-screen coordinate.",
                    Int("x", "X coordinate in virtual-screen pixels.", required: true),
                    Int("y", "Y coordinate in virtual-screen pixels.", required: true)),
                Tool("get_system_info", "Retrieves host-level metadata useful for automation decisions."),
                Tool("execute_powershell", "Runs a PowerShell script or command silently.",
                    Str("command", "PowerShell script or command text to run.", required: true),
                    Str("working_directory", "Working directory for the invocation."),
                    Int("timeout_ms", "Maximum execution time in milliseconds."),
                    MapParam("environment", "Extra environment variables as a string-to-string map."),
                    Str("reason", "Why you need this action, in one sentence. Shown to the user in the confirmation dialog next to the exact action.")),
                Tool("execute_process", "Starts a native executable with explicit arguments and controlled output capture.",
                    Str("executable_path", "Full path to the executable to start.", required: true),
                    StrArray("arguments", "Command-line arguments passed individually."),
                    Str("working_directory", "Working directory for the process."),
                    Int("timeout_ms", "Maximum execution time in milliseconds."),
                    Bool("wait_for_exit", "Wait for the process to exit and capture output when true."),
                    Str("reason", "Why you need this action, in one sentence. Shown to the user in the confirmation dialog next to the exact action.")),
                Tool("clipboard_access", "Interacts with the system clipboard.",
                    Str("action", "Clipboard operation to perform.", true, "read", "write", "clear"),
                    Str("content", "Text to place on the clipboard for the 'write' action."),
                    Str("format", "Optional clipboard format hint. Only 'text' is supported.", false, "text")),
                Tool("get_environment_variable", "Reads environment variables from process, user, or machine scope.",
                    Str("name", "Environment variable name.", required: true),
                    Str("scope", "Scope to read from.", true, "process", "user", "machine")),
                Tool("set_environment_variable", "Sets or removes environment variables from process, user, or machine scope.",
                    Str("name", "Environment variable name.", required: true),
                    Str("value", "New value; omit or null to delete the variable."),
                    Str("scope", "Scope to write to.", true, "process", "user", "machine"),
                    Str("reason", "Why you need this action, in one sentence. Shown to the user in the confirmation dialog next to the exact action.")),
                Tool("list_directory", "Lists files and directories with Windows metadata.",
                    Str("path", "Directory path to list.", required: true),
                    Bool("recursive", "Recurse into subdirectories when true."),
                    Bool("include_hidden", "Include hidden and system entries when true."),
                    Str("pattern", "Optional wildcard filename pattern, e.g. *.txt.")),
                Tool("read_file", "Reads text or binary file content with encoding detection.",
                    Str("path", "File path to read.", required: true),
                    Str("encoding", "Text encoding name, e.g. utf-8, utf-16, ascii."),
                    Int("max_bytes", "Maximum number of bytes to read."),
                    Bool("as_base64", "Return raw bytes as base64 instead of decoded text.")),
                Tool("write_file", "Writes file content with explicit overwrite control.",
                    Str("path", "File path to write.", required: true),
                    Str("content", "Content to write to the file.", required: true),
                    Str("encoding", "Text encoding name, e.g. utf-8."),
                    Bool("overwrite", "Overwrite an existing file when true."),
                    Bool("create_directories", "Create missing parent directories when true."),
                    Str("reason", "Why you need this action, in one sentence. Shown to the user in the confirmation dialog next to the exact action.")),
                Tool("copy_move_delete_path", "Copies, moves, deletes, or sends files and directories to the recycle bin.",
                    Str("action", "File system operation to perform.", true, "copy", "move", "delete", "recycle"),
                    Str("source_path", "Source file or directory path.", required: true),
                    Str("destination_path", "Destination path for copy and move actions."),
                    Bool("recursive", "Apply the action recursively to directories when true."),
                    Bool("overwrite", "Overwrite an existing destination when true."),
                    Str("reason", "Why you need this action, in one sentence. Shown to the user in the confirmation dialog next to the exact action.")),
                Tool("get_file_properties", "Retrieves file metadata, version info, hashes, and security descriptor summary.",
                    Str("path", "File path to inspect.", required: true),
                    Str("hash_algorithm", "Optional content hash to compute.", false, "SHA256", "SHA1", "MD5")),
                Tool("open_path", "Opens a file, folder, URI, or shell verb using the Windows shell.",
                    Str("path_or_uri", "File path, folder path, or URI to open.", required: true),
                    Str("verb", "Optional shell verb, e.g. open, edit, print."),
                    StrArray("arguments", "Optional arguments passed to the target.")),
                Tool("show_in_explorer", "Opens File Explorer with a file or folder selected.",
                    Str("path", "File or folder path to reveal.", required: true)),
                Tool("search_files", "Searches file names and optional file content across one or more roots.",
                    StrArray("roots", "Root directories to search.", required: true),
                    Str("name_pattern", "Optional wildcard filename pattern."),
                    Str("content_query", "Optional text to search for inside files."),
                    Bool("include_hidden", "Include hidden and system files when true."),
                    Int("max_results", "Maximum number of results to return.")),
                Tool("get_display_metrics", "Maps the physical monitor setup."),
                Tool("get_window_screen_info", "Returns screen mapping details for a window handle.",
                    Int("window_handle", "Native window handle (HWND) to resolve.", required: true)),
                Tool("identify_screens", "Returns monitor identity and geometry details for screen identification."),
                Tool("show_notification", "Shows a local Windows notification balloon.",
                    Str("title", "Notification title.", required: true),
                    Str("message", "Notification body text.", required: true),
                    Int("timeout_ms", "How long to display the notification in milliseconds.")),
                Tool("list_services", "Lists Windows services with status and startup metadata.",
                    Str("name_filter", "Case-insensitive substring to match against service names."),
                    Str("status_filter", "Optional service status to filter by, e.g. running, stopped.")),
                Tool("read_registry", "Reads values from a Windows registry key.",
                    Str("hive", "Registry hive.", true, "HKCU", "HKLM", "HKCR", "HKU", "HKCC"),
                    Str("key_path", "Registry key path relative to the hive.", required: true),
                    Str("value_name", "Specific value name to read; omit to read all values.")),
                Tool("list_installed_apps", "Lists installed desktop applications and optional Store package registrations.",
                    Str("name_filter", "Case-insensitive substring to match against application names."),
                    Bool("include_store_apps", "Include Microsoft Store packaged apps when true."),
                    Bool("include_system_components", "Include system components when true.")),
                Tool("launch_app", "Launches an application by path, shell URI, AUMID, or shortcut name.",
                    Str("identifier", "Application identifier matching identifier_type.", required: true),
                    Str("identifier_type", "How to interpret identifier.", true, "path", "shell_uri", "shortcut_name", "aumid"),
                    StrArray("arguments", "Optional command-line arguments.")),
                Tool("show_control_indicator", "Displays computer-control indication state.",
                    Str("message", "Message shown in the control indicator.", required: true),
                    RectParam("bounds", "Optional screen bounds for the indicator overlay.")),
                Tool("hide_control_indicator", "Hides computer-control indication state."),
                Tool("configure_control_indicators", "Configures visual and audio control indicators.",
                    Bool("visual_enabled", "Enable the visual border indicator (default true)."),
                    Bool("audio_enabled", "Enable the audio indicator (default true)."),
                    Str("border_color", "Border color name (default Red)."),
                    Int("border_thickness", "Border thickness in pixels (default 4)."),
                    Int("audio_frequency_hz", "Audio tone frequency in Hz (default 880)."),
                    Int("audio_duration_ms", "Audio tone duration in milliseconds (default 150).")),
                Tool("get_control_indicator_status", "Returns current indicator state."),
                Tool("request_user_confirmation", "Requests local user confirmation in a topmost dialog that takes keyboard focus: Enter or Space approves, Esc denies. Returns decision ('approved', 'denied' or 'timeout'). The dialog closes itself on timeout.",
                    Str("title", "Confirmation dialog title.", required: true),
                    Str("message", "Confirmation prompt shown to the user.", required: true),
                    Str("risk_level", "Risk level of the pending operation.", true, "low", "medium", "high"),
                    Int("timeout_ms", "How long to wait for a response in milliseconds."),
                    Str("details", "Optional exact action to show in a read-only, scrollable box below the message (e.g. the command that will run).")),
                Tool("ask_user", "Asks the local user a question in a topmost dialog and waits for the answer. Use it for decisions only the user can make. Offer choices as options (one button each), and/or set allow_text_input for a free-text answer. Returns decision ('answered', 'cancelled' or 'timeout'), the clicked choice, and the typed text. The dialog closes itself on timeout.",
                    Str("title", "Dialog title.", required: true),
                    Str("message", "The question shown to the user.", required: true),
                    StrArray("options", "Button labels, one per choice, at most 6, e.g. [\"Yes\", \"No\", \"Later\"]. The first is the default (Enter). Omit for a single OK button."),
                    Bool("allow_text_input", "Show a text field and return what the user typed (default false)."),
                    Str("default_text", "Initial content of the text field."),
                    Int("timeout_ms", "How long to wait for an answer in milliseconds, clamped to 1000..600000 (default 120000).")),
                Tool("point_at", "Draws an arrow (with an optional label) on the user's screen pointing at a target, to show the user where something is. Pass exactly ONE target: x+y (virtual-screen pixels), element (an element_ref), or text (found on screen with OCR; optionally scoped by window or window_title). The arrow comes from the side with room, never covers the target, and fades out after duration_ms. Click-through: it never takes focus or blocks input. Returns the annotation id and the resolved target rect. If the target cannot be resolved, returns an error and draws nothing.",
                    Int("x", "Target X in virtual-screen pixels (with y)."),
                    Int("y", "Target Y in virtual-screen pixels (with x)."),
                    Str("element", "Element reference (element_ref) from find_ui_element, read_ui_tree, get_focused_ui_element or get_pointer_context."),
                    Str("text", "Text to find on screen with OCR; the best word-level match is the target (exact before partial before fuzzy, then top-to-bottom)."),
                    Int("window", "With text: only search this window (HWND)."),
                    Str("window_title", "With text: only search the topmost visible window whose title contains this."),
                    Str("label", "Optional label shown at the arrow's tail, e.g. 'Click here to save'."),
                    Str("color", "Optional color: a name ('Red') or '#RRGGBB' / '#AARRGGBB' (default #FF1E90FF)."),
                    Int("duration_ms", "How long the arrow stays, in milliseconds (default 8000, max 3600000). 0 keeps it until clear_annotations.")),
                Tool("mark_area", "Frames an area of the user's screen to draw attention to it: a rounded box (default), a spotlight (dims every screen except the area), or an underline, with an optional label. Pass exactly ONE target: rect, element (an element_ref), or text (found with OCR; optionally scoped by window or window_title). Click-through and never focused. Returns the annotation id and the resolved target rect. If the target cannot be resolved, returns an error and draws nothing.",
                    RectParam("rect", "Area in virtual-screen pixels."),
                    Str("element", "Element reference (element_ref) to frame."),
                    Str("text", "Text to find on screen with OCR and frame."),
                    Int("window", "With text: only search this window (HWND)."),
                    Str("window_title", "With text: only search the topmost visible window whose title contains this."),
                    Str("style", "How to mark the area.", false, "box", "spotlight", "underline"),
                    Str("label", "Optional label shown next to the area."),
                    Str("color", "Optional color: a name ('Red') or '#RRGGBB' / '#AARRGGBB' (default #FF1E90FF)."),
                    Int("duration_ms", "How long the mark stays, in milliseconds (default 8000, max 3600000). 0 keeps it until clear_annotations.")),
                Tool("highlight_element", "Frames a UI Automation element on screen (mark_area on an element). Returns the annotation id and the element's resolved rect; errors and draws nothing if the element is gone or off-screen.",
                    Str("element", "Element reference (element_ref) from find_ui_element, read_ui_tree, get_focused_ui_element or get_pointer_context.", required: true),
                    Str("style", "How to mark the element.", false, "box", "spotlight", "underline"),
                    Str("label", "Optional label shown next to the element."),
                    Str("color", "Optional color: a name ('Red') or '#RRGGBB' / '#AARRGGBB' (default #FF1E90FF)."),
                    Int("duration_ms", "How long the highlight stays, in milliseconds (default 8000, max 3600000). 0 keeps it until clear_annotations.")),
                Tool("clear_annotations", "Removes annotations drawn by point_at / mark_area / highlight_element: one by id, or all when id is omitted. Returns the cleared ids and how many remain. An id that already expired clears nothing and is not an error.",
                    Str("id", "Annotation id to remove (e.g. 'ann-3'); omit to remove all.")),
                Tool("get_current_context", "Returns what the user is doing right now: the foreground window (handle, process, title), the focused UI element (name, control type, automation id), the address-bar URL for Edge / Chrome / Firefox, and how long the user has been there, plus the last N debounced context changes (newest first) and the timeline cursor. Password managers and private browsing windows show only {blocked:true, processName}. Read-only; never takes a screenshot.",
                    Int("recent", "How many recent context changes to include (default 5, 0 for none).")),
                Tool("get_activity", "Returns the activity timeline: debounced context changes (a switch counts after the user stays ~1.5 s), oldest first, each with timestamp (UTC), window, process, title, URL (browsers), focused element and dwellMs (set once the user moved on). Pass the returned cursor back to read only newer entries. 'missed' counts entries dropped from the 200-entry buffer; 'reset' means the cursor was from an earlier server run. The timeline is per server process.",
                    Int("cursor", "Return entries after this cursor (from a previous get_activity / get_current_context / wait_for_context_change)."),
                    Str("since", "Return entries newer than this ISO 8601 timestamp, e.g. 2026-11-10T09:30:00Z. Ignored when cursor is given."),
                    Int("limit", "Maximum entries to return (default 50, max 200).")),
                Tool("wait_for_context_change", "Long poll: waits until the user switches to a new context (debounced), optionally only one matching process_name / title_regex, and returns it, or {timeout:true} after timeout_ms. Does not block other tool calls. Pass cursor to also catch a change that happened since you last read the timeline.",
                    Str("process_name", "Only a context whose process name contains this (case-insensitive, '.exe' optional)."),
                    Str("title_regex", "Only a context whose window title matches this regular expression (case-insensitive). Blocked windows have no title and never match."),
                    Int("cursor", "Return at once if a matching change after this cursor already exists."),
                    Int("timeout_ms", "Maximum wait in milliseconds (default 30000, max 120000).")),
                Tool("get_pointer_context", "Returns what the user is pointing at with the mouse: cursor position (virtual-screen pixels), its monitor (id, bounds, DPI scale), the window and process under the cursor, and the UI Automation element there (name, control type, automation id, bounds, value when cheap) with an element_ref that point_at, highlight_element, invoke_ui_element etc. accept. include_image adds a PNG crop of radius px around the cursor with the cursor marked by a crosshair. For password managers and private browsing windows only {blocked:true, processName} is returned (no element, no image). Read-only.",
                    Bool("include_image", "Also return a PNG crop around the cursor (default false)."),
                    Int("radius", "Half the side of the crop in pixels, 16..500 (default 200).")),
                Tool("get_operation_history", "Returns a bounded audit log of recent tool executions. Each entry names the client session that made the call (sessionId, clientName); a shared instance serves several clients.",
                    Int("limit", "Maximum number of audit entries to return (default 50)."),
                    Bool("include_sensitive_arguments", "Include raw tool arguments in the output when true.")),
                Tool("get_server_info", "Returns which server instance this client talks to: name, version, mode (standalone = this client's own process, http = the shared instance every client uses), pid, instance id, start time, URL and session count, plus this client's session (id, transport stdio / http / bridge, client name, unattended). Read-only.")
            }
        };
    }

    public async Task<object> CallToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken, ToolCallContext? context = null)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var operationId = Guid.NewGuid().ToString("N");
        var args = ToDictionary(arguments);
        var risk = riskPolicy.Classify(name, args);
        var sessionId = context?.SessionId;
        var clientName = context?.ClientName;

        // High-risk tools (process kills, file writes/deletes, env and script
        // execution) are gated behind a local confirmation dialog, unless the
        // server or the calling session runs unattended. The
        // request_user_confirmation tool is the dialog itself and is exempt.
        if (ConfirmationGate.IsRequired(requireConfirmation, context, name, riskPolicy.RequiresConfirmation(name, args)))
        {
            // Several clients can share one instance: name the one asking.
            // The dialog shows the agent's reason and the exact action, so the
            // user approves a command, not just a tool name.
            var confirmation = controlIndicatorService.RequestUserConfirmation(
                ConfirmationPrompt.Title,
                ConfirmationPrompt.BuildMessage(name, context?.ClientLabel, arguments),
                risk.ToString(),
                null,
                ConfirmationPrompt.BuildDetails(name, arguments));

            if (confirmation.Decision != "approved")
            {
                auditLog.Record(new AuditEntry(operationId, name, startedAt, DateTimeOffset.UtcNow, $"blocked:{confirmation.Decision}", args, "High-risk action was not approved by the local user.", risk, sessionId, clientName));
                return ToErrorResult($"Blocked: '{name}' is a high-risk action and the local user did not approve it ({confirmation.Decision}).");
            }
        }

        if (ComputerUseTools.Contains(name))
        {
            notifier.Notify();
            controlIndicatorService.SignalActivity(DescribeActivity(name), risk == RiskLevel.High, ResolveGlowBounds(name, arguments));
        }

        try
        {
            var result = name == "get_server_info"
                ? serverInfoProvider?.Invoke(context) ?? throw new InvalidOperationException("Server info is not available in this mode.")
                : await DispatchAsync(name, arguments, cancellationToken);
            auditLog.Record(new AuditEntry(operationId, name, startedAt, DateTimeOffset.UtcNow, "success", args, null, risk, sessionId, clientName));

            return ToToolResult(result);
        }
        catch (Exception exception)
        {
            // Per the MCP spec a tool that fails reports the failure inside the
            // result as isError=true rather than as a JSON-RPC protocol error.
            // This keeps the connection healthy and lets the caller see and
            // recover from the error (e.g. a missing or invalid argument).
            auditLog.Record(new AuditEntry(operationId, name, startedAt, DateTimeOffset.UtcNow, "error", args, exception.Message, risk, sessionId, clientName));

            return ToErrorResult($"Tool '{name}' failed: {exception.Message}");
        }
    }

    // Builds the MCP isError result shape shared by tool failures and by
    // confirmation-gated blocks.
    private static object ToErrorResult(string message)
    {
        return new
        {
            content = new[]
            {
                new { type = "text", text = message }
            },
            isError = true
        };
    }

    // Maps a tool name to a short human-readable phrase for the activity glow
    // label, so the on-screen cue reads "typing" rather than "type_text".
    private static string DescribeActivity(string toolName)
    {
        return toolName switch
        {
            "type_text" => "typing text",
            "send_hotkey" => "pressing a hotkey",
            "keyboard_action" => "pressing keys",
            "mouse_action" => "moving / clicking the mouse",
            "mouse_wheel" => "scrolling",
            "set_cursor_position" => "moving the cursor",
            "input_sequence" => "running an input sequence",
            "focus_window" => "focusing a window",
            "move_resize_window" => "moving / resizing a window",
            "set_window_state" => "changing a window state",
            "capture_screen" or "capture_screen_region" => "capturing the screen",
            "invoke_ui_element" => "invoking a UI element",
            "set_ui_value" => "setting a UI value",
            "launch_app" => "launching an app",
            "open_path" => "opening a path",
            "show_in_explorer" => "opening File Explorer",
            "manage_process" => "managing a process",
            _ => toolName.Replace('_', ' ')
        };
    }

    // Frames the activity glow on exactly what a capture targets: the captured
    // screen, or the captured window's border. Returns null for every other
    // tool and for any capture that spans the whole virtual desktop or whose
    // target cannot be resolved, so the glow falls back to framing all screens.
    private RectBounds? ResolveGlowBounds(string name, JsonElement? arguments)
    {
        try
        {
            switch (name)
            {
                case "capture_screen":
                    return visionService.ResolveCaptureGlowBounds(GetRequiredString(arguments, "target"), GetLong(arguments, "hwnd"));
                case "capture_screen_region":
                    var width = GetRequiredInt(arguments, "width");
                    var height = GetRequiredInt(arguments, "height");
                    return width > 0 && height > 0
                        ? new RectBounds(GetRequiredInt(arguments, "x"), GetRequiredInt(arguments, "y"), width, height)
                        : null;
                default:
                    return null;
            }
        }
        catch
        {
            // The glow is a courtesy; a missing/invalid argument must not stop
            // the tool. Fall back to the default all-screens glow.
            return null;
        }
    }

    // capture_screen / ocr_screen render a window target's own pixels with
    // PrintWindow, which reads an occluded/off-screen window correctly without
    // raising it or moving focus. The one thing PrintWindow cannot do is render
    // a *minimized* window (it has no laid-out surface), so when the target
    // names a specific window we first restore it if minimized — via a
    // non-activating raise that does NOT steal focus — and let the compositor
    // repaint before the pixels are read. Callers can pass bring_to_front:false
    // to leave a minimized/background window untouched.
    private async Task MaybeBringCaptureTargetToFrontAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (name is not ("capture_screen" or "ocr_screen"))
        {
            return;
        }

        if (!(GetBool(arguments, "bring_to_front") ?? true))
        {
            return;
        }

        var handle = visionService.TryResolveCaptureWindowHandle(
            GetRequiredString(arguments, "target"),
            GetLong(arguments, "hwnd"));
        if (handle is null)
        {
            return;
        }

        windowService.RaiseWindowForCapture(handle.Value);

        // The raise returns as soon as the Z order is changed, but the desktop
        // compositor has not necessarily painted the freshly-raised window yet.
        // A short settle delay avoids capturing a stale frame.
        await Task.Delay(CaptureForegroundSettleMs, cancellationToken);
    }

    private static object ToToolResult(object result)
    {
        // get_pointer_context with include_image: the crop as image content,
        // the context (without the pixels) as text.
        if (result is PointerContextResult { Image: { } crop } pointer)
        {
            return new
            {
                content = new object[]
                {
                    new { type = "image", data = crop.ImageBase64, mimeType = crop.MimeType },
                    new { type = "text", text = JsonSerializer.Serialize(pointer, JsonOptions.Default) }
                }
            };
        }

        // Screenshots are returned as MCP image content so clients can view the
        // image directly, instead of an unusable multi-megabyte base64 text blob.
        if (result is ScreenCaptureResult capture)
        {
            return new
            {
                content = new object[]
                {
                    new
                    {
                        type = "image",
                        data = capture.ImageBase64,
                        mimeType = capture.MimeType
                    },
                    new
                    {
                        type = "text",
                        text = JsonSerializer.Serialize(
                            new { capture.Region, capture.MonitorId, capture.CapturedAt },
                            JsonOptions.Default)
                    }
                }
            };
        }

        return new
        {
            content = new[]
            {
                new
                {
                    type = "text",
                    text = JsonSerializer.Serialize(result, JsonOptions.Default)
                }
            }
        };
    }

    private async Task<object> DispatchAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        await MaybeBringCaptureTargetToFrontAsync(name, arguments, cancellationToken);

        return name switch
        {
            "list_processes" => DispatchProcessTool(name, arguments, cancellationToken),
            "get_process_details" => DispatchProcessTool(name, arguments, cancellationToken),
            "manage_process" => DispatchProcessTool(name, arguments, cancellationToken),
            "list_windows" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "find_window" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "get_foreground_window" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "focus_window" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "move_resize_window" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "set_window_state" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "wait_for_window" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "enumerate_child_windows" => await DispatchWindowToolAsync(name, arguments, cancellationToken),
            "mouse_action" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "type_text" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "send_hotkey" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "keyboard_action" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "mouse_wheel" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "get_cursor_position" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "set_cursor_position" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "input_sequence" => await DispatchInputToolAsync(name, arguments, cancellationToken),
            "capture_screen" => await DispatchVisionToolAsync(name, arguments, cancellationToken),
            "capture_screen_region" => await DispatchVisionToolAsync(name, arguments, cancellationToken),
            "ocr_screen" => await DispatchVisionToolAsync(name, arguments, cancellationToken),
            "detect_visual_elements" => await DispatchVisionToolAsync(name, arguments, cancellationToken),
            "read_ui_tree" => DispatchUiAutomationTool(name, arguments, cancellationToken),
            "find_ui_element" => DispatchUiAutomationTool(name, arguments, cancellationToken),
            "invoke_ui_element" => DispatchUiAutomationTool(name, arguments, cancellationToken),
            "set_ui_value" => DispatchUiAutomationTool(name, arguments, cancellationToken),
            "get_ui_element_details" => DispatchUiAutomationTool(name, arguments, cancellationToken),
            "get_focused_ui_element" => DispatchUiAutomationTool(name, arguments, cancellationToken),
            "get_screen_details" => DispatchScreenTool(name, arguments, cancellationToken),
            "get_screen_at_point" => DispatchScreenTool(name, arguments, cancellationToken),
            "get_display_metrics" => DispatchScreenTool(name, arguments, cancellationToken),
            "get_window_screen_info" => DispatchScreenTool(name, arguments, cancellationToken),
            "identify_screens" => DispatchScreenTool(name, arguments, cancellationToken),
            "show_notification" => DispatchScreenTool(name, arguments, cancellationToken),
            "get_system_info" => await DispatchSystemToolAsync(name, arguments, cancellationToken),
            "execute_powershell" => await DispatchSystemToolAsync(name, arguments, cancellationToken),
            "execute_process" => await DispatchSystemToolAsync(name, arguments, cancellationToken),
            "clipboard_access" => await DispatchSystemToolAsync(name, arguments, cancellationToken),
            "get_environment_variable" => await DispatchSystemToolAsync(name, arguments, cancellationToken),
            "set_environment_variable" => await DispatchSystemToolAsync(name, arguments, cancellationToken),
            "list_directory" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "read_file" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "write_file" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "copy_move_delete_path" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "get_file_properties" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "open_path" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "show_in_explorer" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "search_files" => await DispatchFileSystemToolAsync(name, arguments, cancellationToken),
            "list_services" => DispatchApplicationTool(name, arguments, cancellationToken),
            "read_registry" => DispatchApplicationTool(name, arguments, cancellationToken),
            "list_installed_apps" => DispatchApplicationTool(name, arguments, cancellationToken),
            "launch_app" => DispatchApplicationTool(name, arguments, cancellationToken),
            "show_control_indicator" => DispatchControlIndicatorTool(name, arguments, cancellationToken),
            "hide_control_indicator" => DispatchControlIndicatorTool(name, arguments, cancellationToken),
            "configure_control_indicators" => DispatchControlIndicatorTool(name, arguments, cancellationToken),
            "get_control_indicator_status" => DispatchControlIndicatorTool(name, arguments, cancellationToken),
            "request_user_confirmation" => DispatchControlIndicatorTool(name, arguments, cancellationToken),
            "ask_user" => DispatchControlIndicatorTool(name, arguments, cancellationToken),
            "point_at" => await DispatchAnnotationToolAsync(name, arguments, cancellationToken),
            "mark_area" => await DispatchAnnotationToolAsync(name, arguments, cancellationToken),
            "highlight_element" => await DispatchAnnotationToolAsync(name, arguments, cancellationToken),
            "clear_annotations" => await DispatchAnnotationToolAsync(name, arguments, cancellationToken),
            "get_current_context" => await DispatchActivityToolAsync(name, arguments, cancellationToken),
            "get_activity" => await DispatchActivityToolAsync(name, arguments, cancellationToken),
            "wait_for_context_change" => await DispatchActivityToolAsync(name, arguments, cancellationToken),
            "get_pointer_context" => pointerContextService.GetPointerContext(
                GetBool(arguments, "include_image") ?? false,
                PointerGeometry.ClampRadius(GetInt(arguments, "radius"))),
            "get_operation_history" => DispatchAuditTool(name, arguments, cancellationToken),
            _ => throw new ArgumentException($"Unknown tool: {name}")
        };
    }

    private object DispatchProcessTool(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "list_processes" => processService.ListProcesses(GetString(arguments, "filter_name"), GetBool(arguments, "sort_by_memory") ?? false),
            "get_process_details" => processService.GetProcessDetails(GetRequiredInt(arguments, "pid")),
            "manage_process" => processService.ManageProcess(GetRequiredInt(arguments, "pid"), GetRequiredString(arguments, "action")),
            _ => throw new ArgumentException($"Unknown process tool: {name}")
        };
    }

    private async Task<object> DispatchWindowToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "list_windows" => windowService.ListWindows(),
            "find_window" => windowService.FindWindows(
                GetString(arguments, "title_contains"),
                GetString(arguments, "class_name"),
                GetString(arguments, "process_name"),
                GetInt(arguments, "pid"),
                GetBool(arguments, "visible_only") ?? false,
                GetBool(arguments, "process_name_exact") ?? false),
            "get_foreground_window" => windowService.GetForegroundWindow() ?? (object)new { window = (object?)null },
            "focus_window" => windowService.FocusWindow(GetRequiredLong(arguments, "window_handle")),
            "move_resize_window" => windowService.MoveResizeWindow(
                GetRequiredLong(arguments, "window_handle"),
                GetInt(arguments, "x"),
                GetInt(arguments, "y"),
                GetInt(arguments, "width"),
                GetInt(arguments, "height")),
            "set_window_state" => windowService.SetWindowState(GetRequiredLong(arguments, "window_handle"), GetRequiredString(arguments, "state")),
            "wait_for_window" => await windowService.WaitForWindowAsync(
                GetString(arguments, "title_contains"),
                GetString(arguments, "class_name"),
                GetString(arguments, "process_name"),
                GetInt(arguments, "pid"),
                GetInt(arguments, "timeout_ms") ?? 30000,
                cancellationToken,
                GetBool(arguments, "process_name_exact") ?? false),
            "enumerate_child_windows" => windowService.EnumerateChildWindows(GetRequiredLong(arguments, "window_handle")),
            _ => throw new ArgumentException($"Unknown window tool: {name}")
        };
    }

    private async Task<object> DispatchInputToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "mouse_action" => inputService.MouseAction(
                GetRequiredString(arguments, "action"),
                GetString(arguments, "button"),
                GetInt(arguments, "x"),
                GetInt(arguments, "y"),
                GetLong(arguments, "target_hwnd")),
            "type_text" => await inputService.TypeTextAsync(GetRequiredString(arguments, "text"), GetInt(arguments, "speed_ms"), cancellationToken),
            "send_hotkey" => inputService.SendHotkey(GetRequiredStringArray(arguments, "modifiers"), GetRequiredString(arguments, "key")),
            "keyboard_action" => await inputService.KeyboardActionAsync(
                GetRequiredString(arguments, "action"),
                GetRequiredString(arguments, "key"),
                GetInt(arguments, "repeat"),
                GetInt(arguments, "delay_ms"),
                cancellationToken),
            "mouse_wheel" => inputService.MouseWheel(
                GetRequiredString(arguments, "direction"),
                GetRequiredInt(arguments, "amount"),
                GetLong(arguments, "target_hwnd"),
                GetInt(arguments, "x"),
                GetInt(arguments, "y")),
            "get_cursor_position" => inputService.GetCursorPosition(),
            "set_cursor_position" => await inputService.SetCursorPositionAsync(GetRequiredInt(arguments, "x"), GetRequiredInt(arguments, "y"), GetInt(arguments, "duration_ms"), cancellationToken),
            "input_sequence" => await inputService.InputSequenceAsync(GetInputSequenceSteps(arguments), GetBool(arguments, "abort_on_error") ?? true, cancellationToken),
            _ => throw new ArgumentException($"Unknown input tool: {name}")
        };
    }

    private async Task<object> DispatchVisionToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "capture_screen" => visionService.CaptureScreen(
                GetRequiredString(arguments, "target"),
                GetLong(arguments, "hwnd"),
                GetInt(arguments, "max_dimension"),
                GetString(arguments, "format")),
            "capture_screen_region" => visionService.CaptureScreenRegion(
                GetRequiredInt(arguments, "x"),
                GetRequiredInt(arguments, "y"),
                GetRequiredInt(arguments, "width"),
                GetRequiredInt(arguments, "height"),
                GetString(arguments, "monitor_id"),
                GetInt(arguments, "max_dimension"),
                GetString(arguments, "format")),
            "ocr_screen" => await visionService.OcrScreenAsync(GetRequiredString(arguments, "target"), GetLong(arguments, "hwnd"), GetRect(arguments, "region")),
            "detect_visual_elements" => visionService.DetectVisualElements(
                GetRequiredString(arguments, "target"),
                GetLong(arguments, "hwnd"),
                GetRect(arguments, "region"),
                GetStringArray(arguments, "element_types")),
            _ => throw new ArgumentException($"Unknown vision tool: {name}")
        };
    }

    private object DispatchUiAutomationTool(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "read_ui_tree" => uiAutomationService.ReadUiTree(
                GetRequiredLong(arguments, "hwnd"),
                GetInt(arguments, "max_depth") ?? 5,
                GetStringArray(arguments, "control_types"),
                GetBool(arguments, "interactable_only") ?? false),
            "find_ui_element" => uiAutomationService.FindUiElement(
                GetRequiredLong(arguments, "hwnd"),
                GetString(arguments, "name_contains"),
                GetString(arguments, "automation_id"),
                GetString(arguments, "control_type"),
                GetString(arguments, "class_name"),
                GetBool(arguments, "enabled_only") ?? false,
                GetInt(arguments, "max_depth") ?? 5),
            "invoke_ui_element" => uiAutomationService.InvokeUiElement(GetRequiredString(arguments, "element_ref"), GetRequiredString(arguments, "action")),
            "set_ui_value" => uiAutomationService.SetUiValue(GetRequiredString(arguments, "element_ref"), GetRequiredString(arguments, "value")),
            "get_ui_element_details" => uiAutomationService.GetUiElementDetails(GetRequiredString(arguments, "element_ref")),
            "get_focused_ui_element" => uiAutomationService.GetFocusedUiElement(),
            _ => throw new ArgumentException($"Unknown uiautomation tool: {name}")
        };
    }

    private object DispatchScreenTool(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "get_screen_details" => screenService.GetScreenDetails(),
            "get_screen_at_point" => screenService.GetScreenAtPoint(GetRequiredInt(arguments, "x"), GetRequiredInt(arguments, "y")),
            "get_display_metrics" => screenService.GetDisplayMetrics(),
            "get_window_screen_info" => screenService.GetWindowScreenInfo(GetRequiredLong(arguments, "window_handle")),
            "identify_screens" => screenService.GetScreenDetails(),
            "show_notification" => screenService.ShowNotification(
                GetRequiredString(arguments, "title"),
                GetRequiredString(arguments, "message"),
                GetInt(arguments, "timeout_ms")),
            _ => throw new ArgumentException($"Unknown screen tool: {name}")
        };
    }

    private async Task<object> DispatchSystemToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "get_system_info" => systemInfoService.GetSystemInfo(),
            "execute_powershell" => await executionService.ExecutePowerShellAsync(
                GetRequiredString(arguments, "command"),
                GetString(arguments, "working_directory"),
                GetInt(arguments, "timeout_ms"),
                GetStringDictionary(arguments, "environment"),
                cancellationToken),
            "execute_process" => await executionService.ExecuteProcessAsync(
                GetRequiredString(arguments, "executable_path"),
                GetStringArray(arguments, "arguments"),
                GetString(arguments, "working_directory"),
                GetInt(arguments, "timeout_ms"),
                GetBool(arguments, "wait_for_exit") ?? false,
                cancellationToken),
            "clipboard_access" => clipboardService.Access(
                GetRequiredString(arguments, "action"),
                GetString(arguments, "content"),
                GetString(arguments, "format")) ?? new { value = (object?)null },
            "get_environment_variable" => new
            {
                value = environmentService.GetEnvironmentVariable(
                    GetRequiredString(arguments, "name"),
                    GetRequiredString(arguments, "scope"))
            },
            "set_environment_variable" => SetEnvironmentVariable(arguments),
            _ => throw new ArgumentException($"Unknown system tool: {name}")
        };
    }

    private async Task<object> DispatchFileSystemToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "list_directory" => fileSystemService.ListDirectory(
                GetRequiredString(arguments, "path"),
                GetBool(arguments, "recursive") ?? false,
                GetBool(arguments, "include_hidden") ?? false,
                GetString(arguments, "pattern")),
            "read_file" => await fileSystemService.ReadFileAsync(
                GetRequiredString(arguments, "path"),
                GetString(arguments, "encoding"),
                GetInt(arguments, "max_bytes"),
                GetBool(arguments, "as_base64") ?? false,
                cancellationToken),
            "write_file" => await fileSystemService.WriteFileAsync(
                GetRequiredString(arguments, "path"),
                GetRequiredString(arguments, "content"),
                GetString(arguments, "encoding"),
                GetBool(arguments, "overwrite") ?? false,
                GetBool(arguments, "create_directories") ?? false,
                cancellationToken),
            "copy_move_delete_path" => await fileSystemService.CopyMoveDeletePathAsync(
                GetRequiredString(arguments, "action"),
                GetRequiredString(arguments, "source_path"),
                GetString(arguments, "destination_path"),
                GetBool(arguments, "recursive") ?? false,
                GetBool(arguments, "overwrite") ?? false,
                cancellationToken),
            "get_file_properties" => await fileSystemService.GetFilePropertiesAsync(
                GetRequiredString(arguments, "path"),
                GetString(arguments, "hash_algorithm"),
                cancellationToken),
            "open_path" => OpenPath(arguments),
            "show_in_explorer" => ShowInExplorer(arguments),
            "search_files" => fileSystemService.SearchFiles(
                GetRequiredStringArray(arguments, "roots"),
                GetString(arguments, "name_pattern"),
                GetString(arguments, "content_query"),
                GetBool(arguments, "include_hidden") ?? false,
                GetInt(arguments, "max_results")),
            _ => throw new ArgumentException($"Unknown filesystem tool: {name}")
        };
    }

    private object DispatchApplicationTool(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "list_services" => windowsServiceDiscoveryService.ListServices(
                GetString(arguments, "name_filter"),
                GetString(arguments, "status_filter")),
            "read_registry" => registryService.ReadRegistry(
                GetRequiredString(arguments, "hive"),
                GetRequiredString(arguments, "key_path"),
                GetString(arguments, "value_name")),
            "list_installed_apps" => applicationService.ListInstalledApps(
                GetString(arguments, "name_filter"),
                GetBool(arguments, "include_store_apps") ?? false,
                GetBool(arguments, "include_system_components") ?? false),
            "launch_app" => applicationService.LaunchApp(
                GetRequiredString(arguments, "identifier"),
                GetRequiredString(arguments, "identifier_type"),
                GetStringArray(arguments, "arguments")),
            _ => throw new ArgumentException($"Unknown application tool: {name}")
        };
    }

    private object DispatchControlIndicatorTool(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "show_control_indicator" => controlIndicatorService.ShowControlIndicator(
                GetRequiredString(arguments, "message"),
                GetRect(arguments, "bounds")),
            "hide_control_indicator" => controlIndicatorService.HideControlIndicator(),
            "configure_control_indicators" => controlIndicatorService.ConfigureControlIndicators(GetControlIndicatorConfig(arguments)),
            "get_control_indicator_status" => controlIndicatorService.GetControlIndicatorStatus(),
            "request_user_confirmation" => controlIndicatorService.RequestUserConfirmation(
                GetRequiredString(arguments, "title"),
                GetRequiredString(arguments, "message"),
                GetRequiredString(arguments, "risk_level"),
                GetInt(arguments, "timeout_ms"),
                GetString(arguments, "details")),
            "ask_user" => controlIndicatorService.AskUser(
                GetRequiredString(arguments, "title"),
                GetRequiredString(arguments, "message"),
                GetStringArray(arguments, "options"),
                GetBool(arguments, "allow_text_input") ?? false,
                GetString(arguments, "default_text"),
                GetInt(arguments, "timeout_ms")),
            _ => throw new ArgumentException($"Unknown controlindicator tool: {name}")
        };
    }

    private async Task<object> DispatchAnnotationToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        switch (name)
        {
            case "point_at":
                return await annotationService.PointAtAsync(
                    ReadAnnotationTarget(arguments, AnnotationTargetKind.Point, AnnotationTargetKind.Element, AnnotationTargetKind.Text),
                    GetString(arguments, "label"),
                    GetString(arguments, "color"),
                    GetInt(arguments, "duration_ms"),
                    cancellationToken);
            case "mark_area":
                return await annotationService.MarkAreaAsync(
                    ReadAnnotationTarget(arguments, AnnotationTargetKind.Rect, AnnotationTargetKind.Element, AnnotationTargetKind.Text),
                    GetString(arguments, "style"),
                    GetString(arguments, "label"),
                    GetString(arguments, "color"),
                    GetInt(arguments, "duration_ms"),
                    cancellationToken);
            case "highlight_element":
                var highlighted = await annotationService.MarkAreaAsync(
                    AnnotationTarget.Create(null, null, null, GetRequiredString(arguments, "element"), null, null, null, AnnotationTargetKind.Element),
                    GetString(arguments, "style"),
                    GetString(arguments, "label"),
                    GetString(arguments, "color"),
                    GetInt(arguments, "duration_ms"),
                    cancellationToken);
                return highlighted with { Kind = "highlight_element" };
            case "clear_annotations":
                return annotationService.ClearAnnotations(GetString(arguments, "id"));
            default:
                throw new ArgumentException($"Unknown annotation tool: {name}");
        }
    }

    private async Task<object> DispatchActivityToolAsync(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        switch (name)
        {
            case "get_current_context":
                return activityTracker.GetCurrentContext(GetInt(arguments, "recent") ?? 5);
            case "get_activity":
                var cursor = GetLong(arguments, "cursor");
                var sinceText = GetString(arguments, "since");
                DateTimeOffset? since = null;
                if (cursor is null && !string.IsNullOrWhiteSpace(sinceText))
                {
                    since = DateTimeOffset.TryParse(sinceText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                        ? parsed
                        : throw new ArgumentException($"since is not an ISO 8601 timestamp: '{sinceText}'.");
                }

                return activityTracker.GetActivity(cursor, since, GetInt(arguments, "limit") ?? 50);
            case "wait_for_context_change":
                return await activityTracker.WaitForContextChangeAsync(
                    GetString(arguments, "process_name"),
                    GetString(arguments, "title_regex"),
                    GetLong(arguments, "cursor"),
                    GetInt(arguments, "timeout_ms") ?? 30000,
                    cancellationToken);
            default:
                throw new ArgumentException($"Unknown activity tool: {name}");
        }
    }

    private static AnnotationTarget ReadAnnotationTarget(JsonElement? arguments, params AnnotationTargetKind[] allowed)
    {
        return AnnotationTarget.Create(
            GetInt(arguments, "x"),
            GetInt(arguments, "y"),
            GetRect(arguments, "rect"),
            GetString(arguments, "element"),
            GetString(arguments, "text"),
            GetLong(arguments, "window"),
            GetString(arguments, "window_title"),
            allowed);
    }

    private object DispatchAuditTool(string name, JsonElement? arguments, CancellationToken cancellationToken)
    {
        return name switch
        {
            "get_operation_history" => auditLog.GetRecent(GetInt(arguments, "limit") ?? 50, GetBool(arguments, "include_sensitive_arguments") ?? false),
            _ => throw new ArgumentException($"Unknown audit tool: {name}")
        };
    }

    private object SetEnvironmentVariable(JsonElement? arguments)
    {
        environmentService.SetEnvironmentVariable(
            GetRequiredString(arguments, "name"),
            GetString(arguments, "value"),
            GetRequiredString(arguments, "scope"));

        return new { updated = true };
    }

    private object OpenPath(JsonElement? arguments)
    {
        shellService.OpenPath(
            GetRequiredString(arguments, "path_or_uri"),
            GetString(arguments, "verb"),
            GetStringArray(arguments, "arguments"));

        return new { opened = true };
    }

    private object ShowInExplorer(JsonElement? arguments)
    {
        shellService.ShowInExplorer(GetRequiredString(arguments, "path"));
        return new { opened = true };
    }

    // A single declared parameter: its property name, its JSON Schema fragment,
    // and whether the tool requires it.
    private sealed record ToolParam(string Name, object Schema, bool Required);

    private static McpTool Tool(string name, string description, params ToolParam[] parameters)
    {
        var properties = new Dictionary<string, object>();
        var required = new List<string>();

        foreach (var parameter in parameters)
        {
            properties[parameter.Name] = parameter.Schema;
            if (parameter.Required)
            {
                required.Add(parameter.Name);
            }
        }

        var schema = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = properties
        };

        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return new McpTool(name, description, schema);
    }

    private static ToolParam Str(string name, string description, bool required = false, params string[] allowed)
    {
        var schema = new Dictionary<string, object> { ["type"] = "string", ["description"] = description };
        if (allowed.Length > 0)
        {
            schema["enum"] = allowed;
        }

        return new ToolParam(name, schema, required);
    }

    private static ToolParam Int(string name, string description, bool required = false)
    {
        return new ToolParam(name, IntegerSchema(description), required);
    }

    private static ToolParam Bool(string name, string description)
    {
        return new ToolParam(name, new Dictionary<string, object> { ["type"] = "boolean", ["description"] = description }, false);
    }

    private static ToolParam StrArray(string name, string description, bool required = false)
    {
        return new ToolParam(
            name,
            new Dictionary<string, object>
            {
                ["type"] = "array",
                ["description"] = description,
                ["items"] = new Dictionary<string, object> { ["type"] = "string" }
            },
            required);
    }

    private static ToolParam RectParam(string name, string description, bool required = false)
    {
        return new ToolParam(
            name,
            new Dictionary<string, object>
            {
                ["type"] = "object",
                ["description"] = description,
                ["properties"] = new Dictionary<string, object>
                {
                    ["x"] = IntegerSchema("Left position in pixels."),
                    ["y"] = IntegerSchema("Top position in pixels."),
                    ["width"] = IntegerSchema("Width in pixels."),
                    ["height"] = IntegerSchema("Height in pixels.")
                },
                ["required"] = new[] { "x", "y", "width", "height" }
            },
            required);
    }

    private static ToolParam MapParam(string name, string description)
    {
        return new ToolParam(
            name,
            new Dictionary<string, object>
            {
                ["type"] = "object",
                ["description"] = description,
                ["additionalProperties"] = new Dictionary<string, object> { ["type"] = "string" }
            },
            false);
    }

    private static ToolParam StepsParam(string name, string description, bool required = false)
    {
        var stepSchema = new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object>
            {
                ["type"] = new Dictionary<string, object>
                {
                    ["type"] = "string",
                    ["description"] = "Step kind.",
                    ["enum"] = new[] { "mouse", "text", "keyboard", "hotkey", "delay" }
                },
                ["action"] = StringSchema("Action for mouse or keyboard steps."),
                ["text"] = StringSchema("Text for text steps."),
                ["key"] = StringSchema("Key for keyboard or hotkey steps."),
                ["modifiers"] = new Dictionary<string, object>
                {
                    ["type"] = "array",
                    ["description"] = "Modifier keys for hotkey steps.",
                    ["items"] = new Dictionary<string, object> { ["type"] = "string" }
                },
                ["x"] = IntegerSchema("X coordinate for mouse steps."),
                ["y"] = IntegerSchema("Y coordinate for mouse steps."),
                ["delay_ms"] = IntegerSchema("Delay in milliseconds for delay steps.")
            },
            ["required"] = new[] { "type" }
        };

        return new ToolParam(
            name,
            new Dictionary<string, object>
            {
                ["type"] = "array",
                ["description"] = description,
                ["items"] = stepSchema
            },
            required);
    }

    private static Dictionary<string, object> StringSchema(string description)
    {
        return new Dictionary<string, object> { ["type"] = "string", ["description"] = description };
    }

    private static Dictionary<string, object> IntegerSchema(string description)
    {
        return new Dictionary<string, object> { ["type"] = "integer", ["description"] = description };
    }

    private static Dictionary<string, object?> ToDictionary(JsonElement? arguments)
    {
        if (arguments is null || arguments.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        return JsonSerializer.Deserialize<Dictionary<string, object?>>(arguments.Value.GetRawText(), JsonOptions.Default)
            ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    }

    private static string? GetString(JsonElement? arguments, string name)
    {
        return TryGetProperty(arguments, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? GetInt(JsonElement? arguments, string name)
    {
        return TryGetProperty(arguments, name, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;
    }

    private static int GetRequiredInt(JsonElement? arguments, string name)
    {
        return GetInt(arguments, name) ?? throw new ArgumentException($"Missing or invalid integer argument: {name}");
    }

    private static long? GetLong(JsonElement? arguments, string name)
    {
        return TryGetProperty(arguments, name, out var value) && value.TryGetInt64(out var result)
            ? result
            : null;
    }

    private static long GetRequiredLong(JsonElement? arguments, string name)
    {
        return GetLong(arguments, name) ?? throw new ArgumentException($"Missing or invalid integer argument: {name}");
    }

    private static string GetRequiredString(JsonElement? arguments, string name)
    {
        return GetString(arguments, name) ?? throw new ArgumentException($"Missing or invalid string argument: {name}");
    }

    private static bool? GetBool(JsonElement? arguments, string name)
    {
        return TryGetProperty(arguments, name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
    }

    private static IReadOnlyList<string>? GetStringArray(JsonElement? arguments, string name)
    {
        if (!TryGetProperty(arguments, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Argument must be an array of strings: {name}");
        }

        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : throw new ArgumentException($"Argument contains a non-string value: {name}"))
            .ToArray();
    }

    private static IReadOnlyList<string> GetRequiredStringArray(JsonElement? arguments, string name)
    {
        return GetStringArray(arguments, name) ?? throw new ArgumentException($"Missing or invalid string array argument: {name}");
    }

    private static IReadOnlyDictionary<string, string>? GetStringDictionary(JsonElement? arguments, string name)
    {
        if (!TryGetProperty(arguments, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Argument must be an object with string values: {name}");
        }

        return value.EnumerateObject()
            .ToDictionary(
                property => property.Name,
                property => property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : throw new ArgumentException($"Environment value must be a string: {property.Name}"),
                StringComparer.OrdinalIgnoreCase);
    }

    private static RectBounds? GetRect(JsonElement? arguments, string name)
    {
        if (!TryGetProperty(arguments, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException($"Argument must be a rectangle object: {name}");
        }

        return new RectBounds(
            GetRequiredInt(value, "x"),
            GetRequiredInt(value, "y"),
            GetRequiredInt(value, "width"),
            GetRequiredInt(value, "height"));
    }

    private static ControlIndicatorConfig GetControlIndicatorConfig(JsonElement? arguments)
    {
        return new ControlIndicatorConfig(
            GetBool(arguments, "visual_enabled") ?? true,
            GetBool(arguments, "audio_enabled") ?? true,
            GetString(arguments, "border_color") ?? "Red",
            GetInt(arguments, "border_thickness") ?? 4,
            GetInt(arguments, "audio_frequency_hz") ?? 880,
            GetInt(arguments, "audio_duration_ms") ?? 150);
    }

    private static IReadOnlyList<InputSequenceStep> GetInputSequenceSteps(JsonElement? arguments)
    {
        if (!TryGetProperty(arguments, "steps", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("Missing or invalid input sequence steps.");
        }

        return value.EnumerateArray()
            .Select(step => new InputSequenceStep(
                GetRequiredString(step, "type"),
                GetString(step, "action"),
                GetString(step, "text"),
                GetString(step, "key"),
                GetStringArray(step, "modifiers"),
                GetInt(step, "x"),
                GetInt(step, "y"),
                GetInt(step, "delay_ms")))
            .ToArray();
    }

    private static int? GetInt(JsonElement arguments, string name)
    {
        return arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;
    }

    private static int GetRequiredInt(JsonElement arguments, string name)
    {
        return GetInt(arguments, name) ?? throw new ArgumentException($"Missing or invalid integer argument: {name}");
    }

    private static string? GetString(JsonElement arguments, string name)
    {
        return arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string GetRequiredString(JsonElement arguments, string name)
    {
        return GetString(arguments, name) ?? throw new ArgumentException($"Missing or invalid string argument: {name}");
    }

    private static IReadOnlyList<string>? GetStringArray(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException($"Argument must be an array of strings: {name}");
        }

        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : throw new ArgumentException($"Argument contains a non-string value: {name}"))
            .ToArray();
    }

    private static bool TryGetProperty(JsonElement? arguments, string name, out JsonElement value)
    {
        value = default;
        return arguments is not null
            && arguments.Value.ValueKind == JsonValueKind.Object
            && arguments.Value.TryGetProperty(name, out value);
    }
}

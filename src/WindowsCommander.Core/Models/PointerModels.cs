using System.Text.Json.Serialization;

namespace WindowsCommander.Core.Models;

// The monitor under the cursor: id (screen-N), bounds, work area, DPI
// scale, and the cursor position relative to the monitor's top-left.
public sealed record PointerMonitorInfo(string MonitorId, RectBounds Bounds, RectBounds WorkingArea, double DpiScale, int LocalX, int LocalY);

// The top-level window under the cursor. A blocked window reports only its
// process name (no handle, title or bounds).
public sealed record PointerWindowInfo(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Hwnd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Pid,
    string ProcessName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClassName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RectBounds? Bounds);

/// <summary>
/// What the user is pointing at: cursor position (virtual-screen pixels),
/// its monitor, the window and process under it, and the UI Automation
/// element under it with an element_ref usable by point_at,
/// highlight_element, invoke_ui_element and friends. For a blocked window
/// (see the activity block list) Element and Image are always null.
/// The optional Image is returned as MCP image content, not in this JSON.
/// </summary>
public sealed record PointerContextResult(
    int X,
    int Y,
    PointerMonitorInfo Monitor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PointerWindowInfo? Window,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Blocked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UiElementInfo? Element,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RectBounds? ImageRegion,
    [property: JsonIgnore] ScreenCaptureResult? Image);

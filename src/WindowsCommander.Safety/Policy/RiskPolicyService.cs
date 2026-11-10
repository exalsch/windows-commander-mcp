using WindowsCommander.Core.Safety;

namespace WindowsCommander.Safety.Policy;

public sealed class RiskPolicyService : IRiskPolicyService
{
    private static readonly HashSet<string> HighRiskTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "manage_process",
        "write_file",
        "copy_move_delete_path",
        "set_environment_variable",
        "execute_powershell",
        "execute_process",
        "request_user_confirmation"
    };

    private static readonly HashSet<string> MediumRiskTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "open_path",
        "launch_app",
        "mouse_action",
        "type_text",
        "send_hotkey",
        "keyboard_action",
        "mouse_wheel",
        "set_cursor_position",
        "input_sequence",
        "invoke_ui_element",
        "set_ui_value",
        "focus_window",
        "move_resize_window",
        "set_window_state",
        "capture_screen",
        "capture_screen_region",
        "ocr_screen",
        "detect_visual_elements",
        "show_control_indicator",
        "hide_control_indicator",
        "configure_control_indicators"
    };

    // Tools that are deliberately low risk although they touch the screen:
    // annotations only draw click-through, non-activating overlays (no input,
    // no focus change), and the activity / pointer tools are read-only. Listed
    // explicitly so a later default change cannot raise them by accident.
    public static readonly IReadOnlySet<string> LowRiskScreenTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "point_at",
        "mark_area",
        "highlight_element",
        "clear_annotations",
        "get_current_context",
        "get_activity",
        "wait_for_context_change",
        "get_pointer_context"
    };

    public RiskLevel Classify(string toolName, IReadOnlyDictionary<string, object?> arguments)
    {
        if (LowRiskScreenTools.Contains(toolName))
        {
            return RiskLevel.Low;
        }

        if (HighRiskTools.Contains(toolName))
        {
            return RiskLevel.High;
        }

        if (MediumRiskTools.Contains(toolName))
        {
            return RiskLevel.Medium;
        }

        return RiskLevel.Low;
    }

    public bool RequiresConfirmation(string toolName, IReadOnlyDictionary<string, object?> arguments)
    {
        return Classify(toolName, arguments) == RiskLevel.High;
    }
}

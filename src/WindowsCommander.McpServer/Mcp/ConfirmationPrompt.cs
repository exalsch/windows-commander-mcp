using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace WindowsCommander.McpServer.Mcp;

/// <summary>
/// Builds the text of the high-risk confirmation dialog: who asks, why (the
/// optional <c>reason</c> argument the agent gives) and exactly what will run
/// (the command, the paths, the process). The user cannot judge "Allow the
/// 'execute_powershell' tool?" without seeing the command.
/// </summary>
public static class ConfirmationPrompt
{
    /// <summary>The optional argument every gated tool takes so the agent can say why it needs the call.</summary>
    public const string ReasonArgument = "reason";

    public const string Title = "windows-commander - confirm high-risk action";

    // Keeps the dialog on screen for a huge script or file body.
    public const int MaxDetailsLength = 4000;
    public const int MaxContentPreview = 600;

    /// <summary>The message line: who asks for which tool, and the reason.</summary>
    public static string BuildMessage(string toolName, string? clientLabel, JsonElement? arguments)
    {
        var who = clientLabel is null ? "The MCP client" : $"'{clientLabel}'";
        var reason = GetString(arguments, ReasonArgument);
        var builder = new StringBuilder();
        builder.Append($"{who} wants to run '{toolName}' ({DescribeTool(toolName)}).");
        builder.Append("\n\nReason: ");
        builder.Append(string.IsNullOrWhiteSpace(reason) ? "(none given)" : reason.Trim());
        return builder.ToString();
    }

    /// <summary>The action itself, as the user should read it before approving.</summary>
    public static string BuildDetails(string toolName, JsonElement? arguments)
    {
        var details = toolName switch
        {
            "execute_powershell" => Lines(
                ("Working directory", GetString(arguments, "working_directory")),
                ("Timeout (ms)", GetRaw(arguments, "timeout_ms")),
                ("Environment", GetRaw(arguments, "environment")))
                + "Command:\r\n" + Normalize(GetString(arguments, "command") ?? "(missing)"),
            "execute_process" => Lines(
                ("Executable", GetString(arguments, "executable_path") ?? "(missing)"),
                ("Arguments", FormatArguments(arguments)),
                ("Working directory", GetString(arguments, "working_directory")),
                ("Wait for exit", GetRaw(arguments, "wait_for_exit"))),
            "manage_process" => Lines(
                ("Action", GetString(arguments, "action") ?? "(missing)"),
                ("Process", DescribeProcess(arguments))),
            "write_file" => Lines(
                ("Path", GetString(arguments, "path") ?? "(missing)"),
                ("Overwrite", GetRaw(arguments, "overwrite") ?? "false"),
                ("Create directories", GetRaw(arguments, "create_directories")),
                ("Content length", GetString(arguments, "content") is { } content ? $"{content.Length} characters" : null))
                + "Content:\r\n" + Preview(GetString(arguments, "content")),
            "copy_move_delete_path" => Lines(
                ("Action", GetString(arguments, "action") ?? "(missing)"),
                ("Source", GetString(arguments, "source_path") ?? "(missing)"),
                ("Destination", GetString(arguments, "destination_path")),
                ("Recursive", GetRaw(arguments, "recursive")),
                ("Overwrite", GetRaw(arguments, "overwrite"))),
            "set_environment_variable" => Lines(
                ("Scope", GetString(arguments, "scope") ?? "(missing)"),
                ("Name", GetString(arguments, "name") ?? "(missing)"),
                ("Value", GetString(arguments, "value") ?? "(delete the variable)")),
            _ => RawArguments(arguments)
        };

        details = details.TrimEnd();
        return details.Length <= MaxDetailsLength
            ? details
            : details[..MaxDetailsLength] + $"\r\n... ({details.Length - MaxDetailsLength} more characters not shown)";
    }

    private static string DescribeTool(string toolName) => toolName switch
    {
        "execute_powershell" => "run a PowerShell command",
        "execute_process" => "start a program",
        "manage_process" => "stop a process",
        "write_file" => "write a file",
        "copy_move_delete_path" => "copy, move or delete files",
        "set_environment_variable" => "change an environment variable",
        _ => "high-risk action"
    };

    private static string Lines(params (string Label, string? Value)[] lines)
    {
        var builder = new StringBuilder();
        foreach (var (label, value) in lines)
        {
            if (!string.IsNullOrEmpty(value))
            {
                builder.Append(label).Append(": ").Append(value).Append("\r\n");
            }
        }

        return builder.ToString();
    }

    private static string? FormatArguments(JsonElement? arguments)
    {
        if (!TryGet(arguments, "arguments", out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parts = value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.GetRawText())
            .Select(item => item.Length == 0 || item.Any(char.IsWhiteSpace) || item.Contains('"') ? $"\"{item.Replace("\"", "\\\"")}\"" : item);
        return string.Join(" ", parts);
    }

    private static string DescribeProcess(JsonElement? arguments)
    {
        if (!TryGet(arguments, "pid", out var value) || !value.TryGetInt32(out var pid))
        {
            return "(missing pid)";
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return $"{process.ProcessName} (pid {pid})";
        }
        catch
        {
            return $"pid {pid} (not running)";
        }
    }

    private static string Preview(string? content)
    {
        if (content is null)
        {
            return "(missing)";
        }

        var text = Normalize(content);
        return text.Length <= MaxContentPreview
            ? text
            : text[..MaxContentPreview] + $"\r\n... ({text.Length - MaxContentPreview} more characters)";
    }

    private static string RawArguments(JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } element)
        {
            return "(no arguments)";
        }

        var builder = new StringBuilder();
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals(ReasonArgument))
            {
                continue;
            }

            var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value.GetRawText();
            builder.Append(property.Name).Append(": ").Append(Normalize(value ?? string.Empty)).Append("\r\n");
        }

        return builder.Length == 0 ? "(no arguments)" : builder.ToString();
    }

    // A WinForms TextBox needs CRLF to break lines.
    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static string? GetString(JsonElement? arguments, string name) =>
        TryGet(arguments, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? GetRaw(JsonElement? arguments, string name) =>
        TryGet(arguments, name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? (value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText())
            : null;

    private static bool TryGet(JsonElement? arguments, string name, out JsonElement value)
    {
        value = default;
        return arguments is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out value);
    }
}

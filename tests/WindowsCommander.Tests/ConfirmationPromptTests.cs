using System.Text.Json;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.Tests;

public class ConfirmationPromptTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Message_NamesClientToolAndReason()
    {
        var message = ConfirmationPrompt.BuildMessage("execute_powershell", "claude-code",
            Args("""{"command":"Get-Date","reason":"Check the clock skew."}"""));

        Assert.Contains("'claude-code'", message);
        Assert.Contains("'execute_powershell'", message);
        Assert.Contains("Reason: Check the clock skew.", message);
    }

    [Fact]
    public void Message_WithoutReason_SaysNoneGiven()
    {
        var message = ConfirmationPrompt.BuildMessage("write_file", null, Args("""{"path":"C:/x.txt","content":"a"}"""));

        Assert.Contains("The MCP client", message);
        Assert.Contains("Reason: (none given)", message);
    }

    [Fact]
    public void PowerShellDetails_ShowTheWholeCommandWithCrlf()
    {
        var details = ConfirmationPrompt.BuildDetails("execute_powershell",
            Args("""{"command":"Remove-Item C:/temp/a\nGet-ChildItem","working_directory":"C:/temp"}"""));

        Assert.Contains("Working directory: C:/temp", details);
        Assert.Contains("Remove-Item C:/temp/a\r\nGet-ChildItem", details);
    }

    [Fact]
    public void ProcessDetails_QuoteArgumentsWithSpaces()
    {
        var details = ConfirmationPrompt.BuildDetails("execute_process",
            Args("""{"executable_path":"C:/git/git.exe","arguments":["commit","-m","a message"]}"""));

        Assert.Contains("Executable: C:/git/git.exe", details);
        Assert.Contains("Arguments: commit -m \"a message\"", details);
    }

    [Fact]
    public void DeleteDetails_ShowActionAndSource()
    {
        var details = ConfirmationPrompt.BuildDetails("copy_move_delete_path",
            Args("""{"action":"delete","source_path":"C:/data","recursive":true}"""));

        Assert.Contains("Action: delete", details);
        Assert.Contains("Source: C:/data", details);
        Assert.Contains("Recursive: true", details);
        Assert.DoesNotContain("Destination", details);
    }

    [Fact]
    public void EnvDetails_WithoutValue_SayDelete()
    {
        var details = ConfirmationPrompt.BuildDetails("set_environment_variable",
            Args("""{"name":"FOO","scope":"user"}"""));

        Assert.Contains("Value: (delete the variable)", details);
    }

    [Fact]
    public void LongDetails_AreCut()
    {
        var command = new string('x', ConfirmationPrompt.MaxDetailsLength + 500);
        var details = ConfirmationPrompt.BuildDetails("execute_powershell", Args($$"""{"command":"{{command}}"}"""));

        Assert.True(details.Length < ConfirmationPrompt.MaxDetailsLength + 100);
        Assert.Contains("more characters not shown", details);
    }

    [Fact]
    public void UnknownTool_ListsArgumentsButNotReason()
    {
        var details = ConfirmationPrompt.BuildDetails("some_tool", Args("""{"a":1,"reason":"why"}"""));

        Assert.Contains("a: 1", details);
        Assert.DoesNotContain("why", details);
    }
}

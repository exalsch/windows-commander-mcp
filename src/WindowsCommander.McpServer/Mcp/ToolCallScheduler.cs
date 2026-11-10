namespace WindowsCommander.McpServer.Mcp;

/// <summary>
/// Decides how concurrent tools/call requests run. Requests are read and
/// started without waiting for earlier ones, so a long poll
/// (wait_for_context_change) never blocks the connection. Tools that drive or
/// change the desktop still run one at a time, in arrival order, in a single
/// serial lane: two input sequences must never interleave, and while
/// ask_user or a confirmation dialog waits, input tools queue behind it.
/// Read-only and annotation tools bypass the lane and run at once.
/// </summary>
public sealed class ToolCallScheduler
{
    // Tools that never inject input and never change window, process, file
    // or clipboard state, so they are safe to run beside anything.
    public static readonly IReadOnlySet<string> DefaultConcurrentTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "wait_for_context_change",
        "get_current_context",
        "get_activity",
        "get_pointer_context",
        "point_at",
        "mark_area",
        "highlight_element",
        "clear_annotations",
        "wait_for_window",
        "get_foreground_window",
        "get_cursor_position",
        "get_operation_history",
        "get_control_indicator_status",
        "get_server_info"
    };

    private readonly IReadOnlySet<string> concurrentTools;
    private readonly object gate = new();
    private Task tail = Task.CompletedTask;

    public ToolCallScheduler(IReadOnlySet<string>? concurrentTools = null)
    {
        this.concurrentTools = concurrentTools ?? DefaultConcurrentTools;
    }

    public bool RunsConcurrently(string toolName) => concurrentTools.Contains(toolName);

    public async Task<T> RunAsync<T>(string toolName, Func<Task<T>> work)
    {
        if (RunsConcurrently(toolName))
        {
            return await work().ConfigureAwait(false);
        }

        // Chain onto the lane: each serial call waits for the one before it,
        // which gives strict arrival order (a SemaphoreSlim does not).
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (gate)
        {
            previous = tail;
            tail = done.Task;
        }

        try
        {
            await previous.ConfigureAwait(false);
            return await work().ConfigureAwait(false);
        }
        finally
        {
            done.SetResult();
        }
    }
}

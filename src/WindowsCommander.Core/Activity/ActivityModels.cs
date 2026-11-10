using System.Text.Json.Serialization;

namespace WindowsCommander.Core.Activity;

/// <summary>
/// What the foreground window looked like at one moment. A blocked window
/// (password manager, private browsing) keeps only its handle, pid and
/// process name: its title is never read into the snapshot.
/// </summary>
public sealed record WindowSnapshot(long Hwnd, int Pid, string ProcessName, string Title, bool Blocked)
{
    // Two snapshots are the same context when this key matches. A title
    // change of the same window (a new browser tab, another document) is a
    // new context; a blocked window is one context whatever its title.
    public string Key => Blocked ? $"{Hwnd}|blocked" : $"{Hwnd}|{Title}";

    public static WindowSnapshot BlockedWindow(long hwnd, int pid, string processName)
    {
        return new WindowSnapshot(hwnd, pid, processName, string.Empty, Blocked: true);
    }
}

// The UI Automation element that had keyboard focus: identity only, never
// its value or text.
public sealed record FocusedElementSummary(string Name, string ControlType, string AutomationId);

/// <summary>
/// One debounced context change in the activity timeline. Sequence numbers
/// rise by one per entry and are the cursor of get_activity. DwellMs is set
/// once the next change happens. A blocked entry carries only
/// sequence, timestamp, processName, blocked and dwellMs.
/// </summary>
public sealed record ActivityEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Hwnd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Pid,
    string ProcessName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FocusedElementSummary? FocusedElement,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Blocked,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DwellMs)
{
    // Builds the entry for a committed snapshot; a blocked snapshot drops
    // everything but the process name, whatever enrichment was passed in.
    public static ActivityEntry From(WindowSnapshot snapshot, DateTimeOffset timestamp, string? url, FocusedElementSummary? focused)
    {
        return snapshot.Blocked
            ? new ActivityEntry(0, timestamp, null, null, snapshot.ProcessName, null, null, null, true, null)
            : new ActivityEntry(0, timestamp, snapshot.Hwnd, snapshot.Pid, snapshot.ProcessName, snapshot.Title, url, focused, false, null);
    }
}

/// <summary>
/// A page of get_activity. Cursor is the sequence of the last entry returned
/// (pass it back to continue). Missed counts entries that were dropped from
/// the ring buffer before they could be read. Reset is true when the cursor
/// was ahead of this server's timeline (e.g. after a server restart), in which
/// case the page starts from the oldest entry.
/// </summary>
public sealed record ActivityPage(IReadOnlyList<ActivityEntry> Entries, long Cursor, bool HasMore, long Missed, bool Reset);

/// <summary>
/// The live context (read now, not debounced) plus the most recent context
/// changes, newest first.
/// </summary>
public sealed record CurrentContext(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ActivityEntry? Current,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? CurrentForMs,
    IReadOnlyList<ActivityEntry> Recent,
    long Cursor,
    bool TrackerRunning);

// Outcome of wait_for_context_change.
public sealed record ContextChangeResult(
    bool Timeout,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ActivityEntry? Context,
    long Cursor);

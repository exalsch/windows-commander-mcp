using System.Collections.Concurrent;
using System.Windows.Automation;
using WindowsCommander.Core.Activity;
using WindowsCommander.Core.Services;
using WindowsCommander.Windows.Native;

namespace WindowsCommander.Windows.Services;

/// <summary>
/// Watches the user's context in the background: SetWinEventHook
/// (out-of-context) for foreground switches, focus moves and title changes of
/// the foreground window, on its own thread with a message loop. A worker
/// thread debounces the raw events (<see cref="ContextDebouncer"/>), enriches
/// each accepted change with the focused element and, for Edge / Chrome /
/// Firefox, the address-bar URL, and appends it to the ring buffer. Blocked
/// windows are recorded as process name only. It never takes screenshots.
/// </summary>
public sealed class ActivityTracker : IActivityTracker, IDisposable
{
    // UIA reads of another process can hang when that process does; never
    // let one stall the timeline.
    private const int UiaTimeoutMs = 400;

    private readonly ActivityOptions options;
    private readonly ActivityRingBuffer buffer;
    private readonly ContextDebouncer debouncer;
    private readonly BlockingCollection<RawEvent> events = new(boundedCapacity: 4096);
    private readonly BrowserUrlReader urlReader = new();
    private readonly object startGate = new();

    // Kept in a field: the native hook holds only a function pointer, and a
    // collected delegate would crash the process on the next event.
    private NativeMethods.WinEventProc? callback;
    private Thread? hookThread;
    private Thread? workerThread;
    private uint hookThreadId;
    private nint lastForeground;
    private volatile bool running;

    public ActivityTracker(ActivityOptions options)
    {
        this.options = options;
        buffer = new ActivityRingBuffer(options.Capacity);
        debouncer = new ContextDebouncer(options.Debounce);
    }

    public bool IsRunning => running;

    public PrivacyBlockList BlockList => options.BlockList;

    public void Start()
    {
        lock (startGate)
        {
            if (running || !options.Enabled)
            {
                return;
            }

            running = true;
            var hooksReady = new ManualResetEventSlim();
            hookThread = new Thread(() => HookLoop(hooksReady)) { IsBackground = true, Name = "windows-commander-activity-hooks" };
            hookThread.Start();
            hooksReady.Wait(TimeSpan.FromSeconds(5));

            workerThread = new Thread(WorkerLoop) { IsBackground = true, Name = "windows-commander-activity-worker" };
            workerThread.Start();
        }
    }

    public CurrentContext GetCurrentContext(int recentCount)
    {
        var now = DateTimeOffset.UtcNow;
        var recent = buffer.Recent(Math.Clamp(recentCount, 0, options.Capacity));
        var latest = buffer.Latest();

        var snapshot = ContextProbe.Snapshot(NativeMethods.GetForegroundWindow(), options.BlockList);
        ActivityEntry? current = null;
        long? currentFor = null;
        if (snapshot is not null)
        {
            // Same context as the newest timeline entry: report it with its
            // sequence and arrival time, so "how long has the user been here"
            // is answered. Otherwise the user only just arrived (debounce
            // still pending) and the live entry has no sequence yet.
            var sameAsLatest = latest is not null
                && latest.ProcessName == snapshot.ProcessName
                && (snapshot.Blocked ? latest.Blocked : latest.Hwnd == snapshot.Hwnd && latest.Title == snapshot.Title);
            var since = sameAsLatest ? latest!.Timestamp : now;
            current = Enrich(snapshot, since) with { Sequence = sameAsLatest ? latest!.Sequence : 0 };
            currentFor = (long)(now - since).TotalMilliseconds;
        }

        return new CurrentContext(current, currentFor, recent, buffer.LatestSequence, running);
    }

    public ActivityPage GetActivity(long? cursor, DateTimeOffset? since, int limit)
    {
        EnsureRunning();
        return buffer.GetSince(cursor, since, Math.Clamp(limit, 1, options.Capacity));
    }

    public async Task<ContextChangeResult> WaitForContextChangeAsync(string? processName, string? titlePattern, long? afterCursor, int timeoutMs, CancellationToken cancellationToken)
    {
        EnsureRunning();
        var filter = ContextChangeFilter.Create(processName, titlePattern);
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 0, MaxWaitMs));
        var entry = await buffer.WaitForNextAsync(filter, afterCursor, timeout, cancellationToken);
        return new ContextChangeResult(entry is null, entry, entry?.Sequence ?? buffer.LatestSequence);
    }

    public const int MaxWaitMs = 120000;

    public void Dispose()
    {
        running = false;
        if (hookThreadId != 0)
        {
            NativeMethods.PostThreadMessage(hookThreadId, NativeMethods.WmQuit, nint.Zero, nint.Zero);
        }

        events.CompleteAdding();
    }

    private void EnsureRunning()
    {
        if (!running)
        {
            throw new InvalidOperationException(options.Enabled
                ? "The activity tracker is not running."
                : "Activity tracking is disabled (WINDOWS_COMMANDER_ACTIVITY=0).");
        }
    }

    // --- hook thread ----------------------------------------------------------

    private void HookLoop(ManualResetEventSlim ready)
    {
        hookThreadId = NativeMethods.GetCurrentThreadId();
        callback = OnWinEvent;
        const uint flags = NativeMethods.WinEventOutOfContext | NativeMethods.WinEventSkipOwnProcess;
        var hooks = new[]
        {
            NativeMethods.SetWinEventHook(NativeMethods.EventSystemForeground, NativeMethods.EventSystemForeground, nint.Zero, callback, 0, 0, flags),
            NativeMethods.SetWinEventHook(NativeMethods.EventObjectFocus, NativeMethods.EventObjectFocus, nint.Zero, callback, 0, 0, flags),
            NativeMethods.SetWinEventHook(NativeMethods.EventObjectNameChange, NativeMethods.EventObjectNameChange, nint.Zero, callback, 0, 0, flags)
        };
        ready.Set();

        try
        {
            // Out-of-context WinEvents are delivered to this thread while it
            // pumps messages; GetMessage returns 0 on WM_QUIT, -1 on error.
            while (NativeMethods.GetMessage(out var message, nint.Zero, 0, 0) > 0)
            {
                NativeMethods.TranslateMessage(in message);
                NativeMethods.DispatchMessage(in message);
            }
        }
        finally
        {
            foreach (var hook in hooks.Where(hook => hook != nint.Zero))
            {
                NativeMethods.UnhookWinEvent(hook);
            }
        }
    }

    // Runs on the hook thread for every event system-wide: keep it cheap and
    // hand the real work to the worker.
    private void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            switch (eventType)
            {
                case NativeMethods.EventSystemForeground:
                    Enqueue(hwnd == nint.Zero ? NativeMethods.GetForegroundWindow() : hwnd);
                    break;
                case NativeMethods.EventObjectNameChange:
                    // Only the foreground window's own title, not the name of
                    // every control in every app.
                    if (idObject == NativeMethods.ObjIdWindow && idChild == NativeMethods.ChildIdSelf && hwnd == NativeMethods.GetForegroundWindow())
                    {
                        Enqueue(hwnd);
                    }

                    break;
                case NativeMethods.EventObjectFocus:
                    // Focus moving inside the same window is not a context
                    // change; it only catches a foreground switch for which no
                    // EVENT_SYSTEM_FOREGROUND arrived (some hosted UWP apps).
                    var foreground = NativeMethods.GetForegroundWindow();
                    if (foreground != lastForeground)
                    {
                        Enqueue(foreground);
                    }

                    break;
            }
        }
        catch
        {
            // Never let an exception escape into the native callback.
        }
    }

    private void Enqueue(nint hwnd)
    {
        if (hwnd == nint.Zero || events.IsAddingCompleted)
        {
            return;
        }

        const uint gaRoot = 2;
        var root = NativeMethods.GetAncestor(hwnd, gaRoot);
        var target = root == nint.Zero ? hwnd : root;
        lastForeground = target;
        events.TryAdd(new RawEvent(target, DateTimeOffset.UtcNow));
    }

    // --- worker thread ----------------------------------------------------------

    private void WorkerLoop()
    {
        try
        {
            var initial = ContextProbe.Snapshot(NativeMethods.GetForegroundWindow(), options.BlockList);
            if (initial is not null)
            {
                var commit = debouncer.Initialize(initial, DateTimeOffset.UtcNow);
                buffer.Append(Enrich(commit.Snapshot, commit.Since));
            }

            while (running && !events.IsCompleted)
            {
                var due = debouncer.DueAt;
                var wait = due is null ? Timeout.Infinite : (int)Math.Clamp((due.Value - DateTimeOffset.UtcNow).TotalMilliseconds, 0, int.MaxValue);
                if (events.TryTake(out var raw, wait))
                {
                    debouncer.Observe(ContextProbe.Snapshot(raw.Hwnd, options.BlockList), raw.At);
                }

                var accepted = debouncer.Tick(DateTimeOffset.UtcNow);
                if (accepted is not null)
                {
                    buffer.Append(Enrich(accepted.Snapshot, accepted.Since));
                }
            }
        }
        catch (InvalidOperationException) when (events.IsAddingCompleted)
        {
            // Disposed while waiting.
        }
        catch (Exception exception)
        {
            running = false;
            Console.Error.WriteLine($"windows-commander: activity tracker stopped: {exception.Message}");
        }
    }

    // Adds the focused element and the browser URL (never for a blocked window).
    private ActivityEntry Enrich(WindowSnapshot snapshot, DateTimeOffset since)
    {
        if (snapshot.Blocked)
        {
            return ActivityEntry.From(snapshot, since, null, null);
        }

        var focused = ContextProbe.WithTimeout(() => ContextProbe.ReadFocusedElement(snapshot.Pid), UiaTimeoutMs);
        var url = BrowserUrlReader.IsBrowser(snapshot.ProcessName)
            ? ContextProbe.WithTimeout(() => urlReader.Read(snapshot.Hwnd, snapshot.ProcessName), UiaTimeoutMs)
            : null;
        return ActivityEntry.From(snapshot, since, url, focused);
    }

    private readonly record struct RawEvent(nint Hwnd, DateTimeOffset At);
}

/// <summary>
/// Cheap reads of "what is this window" shared by the activity tracker and
/// get_pointer_context, with the privacy block list applied up front.
/// </summary>
internal static class ContextProbe
{
    public static WindowSnapshot? Snapshot(nint hwnd, PrivacyBlockList blockList)
    {
        if (hwnd == nint.Zero)
        {
            return null;
        }

        var window = WindowService.DescribeWindow(hwnd);
        if (window.OwningPID == 0)
        {
            return null;
        }

        return blockList.IsBlocked(window.ProcessName, window.Title)
            ? WindowSnapshot.BlockedWindow(hwnd, window.OwningPID, window.ProcessName)
            : new WindowSnapshot(hwnd, window.OwningPID, window.ProcessName, window.Title, false);
    }

    // The focused UIA element, if it belongs to the given process.
    public static FocusedElementSummary? ReadFocusedElement(int processId)
    {
        var element = AutomationElement.FocusedElement;
        if (element is null || element.Current.ProcessId != processId)
        {
            return null;
        }

        var current = element.Current;
        return new FocusedElementSummary(
            Truncate(current.Name ?? string.Empty, 200),
            current.ControlType.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.OrdinalIgnoreCase),
            current.AutomationId ?? string.Empty);
    }

    // Runs a UIA read with a time limit; null on timeout or failure. A read
    // that times out keeps running in the background and is abandoned. The
    // read waits while type_text pastes (InputQuietGate), so it cannot make
    // the target miss the clipboard; that wait does not count against the
    // time limit.
    public static T? WithTimeout<T>(Func<T?> read, int timeoutMs) where T : class
    {
        try
        {
            InputQuietGate.WaitUntilQuiet();
            var task = Task.Run(() => InputQuietGate.Read(read));
            return task.Wait(timeoutMs) ? task.Result : null;
        }
        catch
        {
            return null;
        }
    }

    public static string Truncate(string value, int max)
    {
        return value.Length <= max ? value : value[..max] + "…";
    }
}

/// <summary>
/// Reads the address-bar URL of Edge, Chrome and Firefox via UI Automation.
/// The address-bar element is found once per window (the first Edit in tree
/// order, which in Chromium is the omnibox; Firefox's has AutomationId
/// "urlbar-input") and cached, so later reads are a single ValuePattern call.
/// </summary>
internal sealed class BrowserUrlReader
{
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase) { "msedge", "chrome", "firefox" };

    private readonly ConcurrentDictionary<long, AutomationElement> addressBars = new();

    public static bool IsBrowser(string processName) => Browsers.Contains(processName);

    public string? Read(long hwnd, string processName)
    {
        if (!IsBrowser(processName))
        {
            return null;
        }

        try
        {
            if (addressBars.TryGetValue(hwnd, out var cached))
            {
                var value = ReadValue(cached);
                if (value is not null)
                {
                    return value;
                }

                addressBars.TryRemove(hwnd, out _);
            }

            var root = AutomationElement.FromHandle(new IntPtr(hwnd));
            Condition condition = processName.Equals("firefox", StringComparison.OrdinalIgnoreCase)
                ? new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "urlbar-input"))
                : new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
            var bar = root?.FindFirst(TreeScope.Descendants, condition);
            if (bar is null)
            {
                return null;
            }

            if (addressBars.Count > 64)
            {
                addressBars.Clear();
            }

            addressBars[hwnd] = bar;
            return ReadValue(bar);
        }
        catch
        {
            return null;
        }
    }

    // The bar's value when it looks like an address; null while the user is
    // typing a search into it.
    private static string? ReadValue(AutomationElement bar)
    {
        if (!bar.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
        {
            return null;
        }

        var value = ((ValuePattern)pattern).Current.Value?.Trim();
        if (string.IsNullOrEmpty(value) || value.Contains(' '))
        {
            return null;
        }

        return value.Contains('.') || value.Contains(':') ? ContextProbe.Truncate(value, 2048) : null;
    }
}

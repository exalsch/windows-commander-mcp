using WindowsCommander.Core.Activity;
using WindowsCommander.McpServer.Mcp;

namespace WindowsCommander.Tests;

public class ContextDebouncerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly WindowSnapshot Editor = new(1, 10, "Code", "main.cs - Code", false);
    private static readonly WindowSnapshot Browser = new(2, 20, "msedge", "Docs - Edge", false);
    private static readonly WindowSnapshot Mail = new(3, 30, "OUTLOOK", "Inbox", false);

    private static DateTimeOffset At(int ms) => T0.AddMilliseconds(ms);

    [Fact]
    public void ASwitchCommitsOnlyAfterTheStablePeriod()
    {
        var debouncer = new ContextDebouncer(TimeSpan.FromMilliseconds(1500));
        debouncer.Initialize(Editor, At(0));

        debouncer.Observe(Browser, At(1000));

        Assert.Null(debouncer.Tick(At(2400)));
        var commit = debouncer.Tick(At(2500));
        Assert.NotNull(commit);
        Assert.Equal(Browser, commit!.Snapshot);
        // The change is dated when the user arrived, not when it was accepted.
        Assert.Equal(At(1000), commit.Since);
    }

    [Fact]
    public void QuickHopsAreDroppedAndOnlyTheLandingCounts()
    {
        var debouncer = new ContextDebouncer(TimeSpan.FromMilliseconds(1500));
        debouncer.Initialize(Editor, At(0));

        // Alt-Tab past the browser, land on mail.
        debouncer.Observe(Browser, At(1000));
        debouncer.Observe(Mail, At(1300));

        Assert.Null(debouncer.Tick(At(2600)));
        var commit = debouncer.Tick(At(2800));
        Assert.Equal(Mail, commit!.Snapshot);
        Assert.Equal(At(1300), commit.Since);
    }

    [Fact]
    public void AHopThatComesBackCancelsItself()
    {
        var debouncer = new ContextDebouncer(TimeSpan.FromMilliseconds(1500));
        debouncer.Initialize(Editor, At(0));

        debouncer.Observe(Browser, At(1000));
        debouncer.Observe(Editor, At(1400));

        Assert.False(debouncer.HasPending);
        Assert.Null(debouncer.Tick(At(10000)));
        Assert.Equal(Editor, debouncer.Committed!.Snapshot);
    }

    [Fact]
    public void ATickingTitleOnTheCurrentWindowNeverSettles()
    {
        var debouncer = new ContextDebouncer(TimeSpan.FromMilliseconds(1500));
        debouncer.Initialize(Editor, At(0));

        for (var second = 1; second <= 10; second++)
        {
            debouncer.Observe(Editor with { Title = $"Building {second * 10}%" }, At(second * 1000));
            Assert.Null(debouncer.Tick(At(second * 1000 + 999)));
        }
    }

    [Fact]
    public void ASwitchToAWindowWithATickingTitleStillCounts()
    {
        var debouncer = new ContextDebouncer(TimeSpan.FromMilliseconds(1500));
        debouncer.Initialize(Editor, At(0));

        debouncer.Observe(Browser with { Title = "Loading 10%" }, At(1000));
        debouncer.Observe(Browser with { Title = "Loading 60%" }, At(1800));
        var commit = debouncer.Tick(At(2500));

        Assert.NotNull(commit);
        Assert.Equal("Loading 60%", commit!.Snapshot.Title);
        Assert.Equal(At(1000), commit.Since);
    }

    [Fact]
    public void ABlockedWindowIsOneContextWhateverItsTitle()
    {
        var debouncer = new ContextDebouncer(TimeSpan.FromMilliseconds(1500));
        var vault = WindowSnapshot.BlockedWindow(9, 90, "KeePass");
        debouncer.Initialize(vault, At(0));

        debouncer.Observe(WindowSnapshot.BlockedWindow(9, 90, "KeePass"), At(1000));

        Assert.False(debouncer.HasPending);
    }

    [Fact]
    public void ZeroDebounceCommitsAtOnce()
    {
        var debouncer = new ContextDebouncer(TimeSpan.Zero);
        debouncer.Initialize(Editor, At(0));

        debouncer.Observe(Browser, At(5));

        Assert.Equal(Browser, debouncer.Tick(At(5))!.Snapshot);
    }
}

public class ActivityRingBufferTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);

    private static ActivityEntry Entry(int second, string process = "Code", string? title = "t")
    {
        return new ActivityEntry(0, T0.AddSeconds(second), 1, 10, process, title, null, null, false, null);
    }

    [Fact]
    public void Append_AssignsSequencesAndClosesThePreviousDwell()
    {
        var buffer = new ActivityRingBuffer(10);

        var first = buffer.Append(Entry(0));
        var second = buffer.Append(Entry(7));

        Assert.Equal(1, first.Sequence);
        Assert.Equal(2, second.Sequence);
        var recent = buffer.Recent(2);
        Assert.Equal(2, recent[0].Sequence);
        Assert.Null(recent[0].DwellMs);
        Assert.Equal(7000, recent[1].DwellMs);
    }

    [Fact]
    public void GetSince_PagesForwardWithTheCursor()
    {
        var buffer = new ActivityRingBuffer(10);
        for (var i = 0; i < 5; i++)
        {
            buffer.Append(Entry(i));
        }

        var page1 = buffer.GetSince(0, null, 2);
        var page2 = buffer.GetSince(page1.Cursor, null, 2);
        var page3 = buffer.GetSince(page2.Cursor, null, 2);
        var empty = buffer.GetSince(page3.Cursor, null, 2);

        Assert.Equal(new long[] { 1, 2 }, page1.Entries.Select(e => e.Sequence));
        Assert.True(page1.HasMore);
        Assert.Equal(new long[] { 3, 4 }, page2.Entries.Select(e => e.Sequence));
        Assert.Equal(new long[] { 5 }, page3.Entries.Select(e => e.Sequence));
        Assert.False(page3.HasMore);
        Assert.Empty(empty.Entries);
        Assert.Equal(5, empty.Cursor);
    }

    [Fact]
    public void GetSince_ReportsEntriesLostToTheRing()
    {
        var buffer = new ActivityRingBuffer(3);
        for (var i = 0; i < 6; i++)
        {
            buffer.Append(Entry(i));
        }

        var page = buffer.GetSince(1, null, 10);

        // Sequences 2 and 3 were overwritten; 4..6 remain.
        Assert.Equal(new long[] { 4, 5, 6 }, page.Entries.Select(e => e.Sequence));
        Assert.Equal(2, page.Missed);
    }

    [Fact]
    public void GetSince_ResetsACursorFromAnotherServerRun()
    {
        var buffer = new ActivityRingBuffer(10);
        buffer.Append(Entry(0));
        buffer.Append(Entry(1));

        var page = buffer.GetSince(999, null, 10);

        Assert.True(page.Reset);
        Assert.Equal(2, page.Entries.Count);
    }

    [Fact]
    public void GetSince_FiltersByTimestampAndDefaultsToTheNewest()
    {
        var buffer = new ActivityRingBuffer(10);
        for (var i = 0; i < 5; i++)
        {
            buffer.Append(Entry(i * 10));
        }

        var since = buffer.GetSince(null, T0.AddSeconds(25), 10);
        var newest = buffer.GetSince(null, null, 2);

        Assert.Equal(new long[] { 4, 5 }, since.Entries.Select(e => e.Sequence));
        Assert.Equal(new long[] { 4, 5 }, newest.Entries.Select(e => e.Sequence));
        Assert.Equal(5, newest.Cursor);
    }

    [Fact]
    public async Task WaitForNext_WakesOnTheNextMatchingAppend()
    {
        var buffer = new ActivityRingBuffer(10);
        buffer.Append(Entry(0, "Code"));

        var waiting = buffer.WaitForNextAsync(entry => entry.ProcessName == "msedge", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        buffer.Append(Entry(1, "OUTLOOK"));
        Assert.False(waiting.IsCompleted);
        buffer.Append(Entry(2, "msedge"));

        var result = await waiting;
        Assert.Equal("msedge", result!.ProcessName);
        Assert.Equal(0, buffer.WaiterCount);
    }

    [Fact]
    public async Task WaitForNext_TimesOutWithNullAndCleansUp()
    {
        var buffer = new ActivityRingBuffer(10);

        var result = await buffer.WaitForNextAsync(_ => true, null, TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, buffer.WaiterCount);
    }

    [Fact]
    public async Task WaitForNext_ReturnsAnExistingChangeAfterTheCursorAtOnce()
    {
        var buffer = new ActivityRingBuffer(10);
        buffer.Append(Entry(0, "Code"));
        buffer.Append(Entry(1, "msedge"));

        var result = await buffer.WaitForNextAsync(entry => entry.ProcessName == "msedge", 1, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(2, result!.Sequence);
    }
}

public class PrivacyBlockListTests
{
    [Theory]
    [InlineData("KeePass", "Database.kdbx - KeePass", true)]
    [InlineData("keepassxc.exe", "anything", true)]
    [InlineData("1Password", "1Password", true)]
    [InlineData("Bitwarden", "Bitwarden", true)]
    [InlineData("msedge", "New InPrivate tab - Microsoft Edge", true)]
    [InlineData("chrome", "New Incognito Tab - Google Chrome", true)]
    [InlineData("firefox", "Mozilla Firefox Private Browsing", true)]
    [InlineData("firefox", "Neuer Tab — Mozilla Firefox (Privater Modus)", true)]
    [InlineData("chrome", "Bitwarden Web Vault - Google Chrome", true)]
    [InlineData("msedge", "Private equity - Wikipedia - Microsoft Edge", false)]
    [InlineData("Code", "main.cs - Visual Studio Code", false)]
    [InlineData("Notepad", "notes.txt - Notepad", false)]
    public void Defaults_BlockPasswordManagersAndPrivateWindows(string process, string title, bool blocked)
    {
        Assert.Equal(blocked, PrivacyBlockList.Defaults.IsBlocked(process, title));
    }

    [Fact]
    public void FromSettings_AddsProcessAndTitleEntries()
    {
        var list = PrivacyBlockList.FromSettings("process:Signal; title:^Payroll ; Teams.exe", null, out var problems);

        Assert.Empty(problems);
        Assert.True(list.IsBlocked("Signal", "Signal"));
        Assert.True(list.IsBlocked("Teams", "Chat"));
        Assert.True(list.IsBlocked("EXCEL", "Payroll 2026.xlsx - Excel"));
        Assert.False(list.IsBlocked("EXCEL", "Budget.xlsx - Excel"));
        Assert.True(list.IsBlocked("KeePass", "x"));
    }

    [Fact]
    public void FromSettings_CanDropTheDefaults()
    {
        var list = PrivacyBlockList.FromSettings("process:Signal", "0", out _);

        Assert.False(list.IsBlocked("KeePass", "x"));
        Assert.True(list.IsBlocked("Signal", "x"));
    }

    [Fact]
    public void FromSettings_SkipsAnInvalidRegexAndReportsIt()
    {
        var list = PrivacyBlockList.FromSettings("title:([unclosed", null, out var problems);

        Assert.Single(problems);
        Assert.False(list.IsBlocked("Code", "([unclosed"));
    }
}

public class ActivityOptionsTests
{
    [Fact]
    public void FromEnvironment_UsesDefaultsWhenNothingIsSet()
    {
        var options = ActivityOptions.FromEnvironment(_ => null);

        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), options.Debounce);
        Assert.Equal(200, options.Capacity);
        Assert.Empty(options.Problems);
    }

    [Fact]
    public void FromEnvironment_ReadsAndClampsValues()
    {
        var env = new Dictionary<string, string>
        {
            ["WINDOWS_COMMANDER_ACTIVITY"] = "0",
            ["WINDOWS_COMMANDER_ACTIVITY_DEBOUNCE_MS"] = "250",
            ["WINDOWS_COMMANDER_ACTIVITY_CAPACITY"] = "999999"
        };

        var options = ActivityOptions.FromEnvironment(name => env.GetValueOrDefault(name));

        Assert.False(options.Enabled);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.Debounce);
        Assert.Equal(5000, options.Capacity);
    }

    [Fact]
    public void FromEnvironment_ReportsANonNumber()
    {
        var options = ActivityOptions.FromEnvironment(name => name == "WINDOWS_COMMANDER_ACTIVITY_DEBOUNCE_MS" ? "fast" : null);

        Assert.Equal(TimeSpan.FromMilliseconds(1500), options.Debounce);
        Assert.Single(options.Problems);
    }
}

public class ContextChangeFilterTests
{
    private static ActivityEntry Entry(string process, string? title, bool blocked = false)
    {
        return new ActivityEntry(1, DateTimeOffset.UtcNow, 1, 1, process, title, null, null, blocked, null);
    }

    [Fact]
    public void MatchesProcessSubstringAndTitleRegex()
    {
        var filter = ContextChangeFilter.Create("msedge.exe", "github");

        Assert.True(filter(Entry("msedge", "exalsch/windows-commander - GitHub")));
        Assert.False(filter(Entry("msedge", "Inbox")));
        Assert.False(filter(Entry("chrome", "GitHub")));
    }

    [Fact]
    public void ATitleFilterNeverMatchesABlockedEntry()
    {
        var filter = ContextChangeFilter.Create(null, ".*");

        Assert.False(filter(Entry("KeePass", null, blocked: true)));
        Assert.True(ContextChangeFilter.Create("KeePass", null)(Entry("KeePass", null, blocked: true)));
    }

    [Fact]
    public void RejectsAnInvalidRegex()
    {
        Assert.Throws<ArgumentException>(() => ContextChangeFilter.Create(null, "(["));
    }
}

public class ToolCallSchedulerTests
{
    [Fact]
    public async Task SerialToolsRunOneAtATimeInArrivalOrder()
    {
        var scheduler = new ToolCallScheduler();
        var order = new List<string>();
        var running = 0;
        var maxRunning = 0;

        async Task<int> Work(string label, int delayMs)
        {
            var now = Interlocked.Increment(ref running);
            lock (order)
            {
                maxRunning = Math.Max(maxRunning, now);
                order.Add(label);
            }

            await Task.Delay(delayMs);
            Interlocked.Decrement(ref running);
            return 0;
        }

        var first = scheduler.RunAsync("type_text", () => Work("a", 80));
        var second = scheduler.RunAsync("mouse_action", () => Work("b", 10));
        var third = scheduler.RunAsync("send_hotkey", () => Work("c", 10));
        await Task.WhenAll(first, second, third);

        Assert.Equal(new[] { "a", "b", "c" }, order);
        Assert.Equal(1, maxRunning);
    }

    [Fact]
    public async Task ALongPollDoesNotBlockOtherCallsAndASerialCallDoesNotBlockIt()
    {
        var scheduler = new ToolCallScheduler();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var longPoll = scheduler.RunAsync("wait_for_context_change", () => release.Task);
        var serialBlocked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serial = scheduler.RunAsync("ask_user", () => serialBlocked.Task);

        // Both of these finish while the long poll and the dialog still wait.
        var readOnly = await scheduler.RunAsync("get_cursor_position", () => Task.FromResult(42));
        var annotation = await scheduler.RunAsync("point_at", () => Task.FromResult(7));

        Assert.Equal(42, readOnly);
        Assert.Equal(7, annotation);
        Assert.False(longPoll.IsCompleted);
        Assert.False(serial.IsCompleted);

        release.SetResult(1);
        serialBlocked.SetResult(2);
        Assert.Equal(1, await longPoll);
        Assert.Equal(2, await serial);
    }

    [Fact]
    public async Task AFailingSerialCallDoesNotJamTheLane()
    {
        var scheduler = new ToolCallScheduler();

        var failing = scheduler.RunAsync<int>("type_text", () => throw new InvalidOperationException("boom"));
        var next = scheduler.RunAsync("type_text", () => Task.FromResult(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        Assert.Equal(5, await next);
    }
}

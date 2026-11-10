namespace WindowsCommander.Core.Activity;

// A context the debouncer accepted: the snapshot and the moment the user
// arrived there (not the moment the debounce elapsed), so dwell times are true.
public sealed record ContextCommit(WindowSnapshot Snapshot, DateTimeOffset Since);

/// <summary>
/// Turns raw foreground/title observations into context changes. A new
/// context only counts once the user has stayed on it for the stable period;
/// quick hops (an Alt-Tab past three windows) are dropped, and a hop that
/// comes back to the current context cancels itself. Pure: the caller passes
/// the time in, so it is fully unit-testable.
/// </summary>
public sealed class ContextDebouncer
{
    private readonly TimeSpan stableFor;
    private ContextCommit? pending;

    public ContextDebouncer(TimeSpan stableFor)
    {
        this.stableFor = stableFor < TimeSpan.Zero ? TimeSpan.Zero : stableFor;
    }

    public ContextCommit? Committed { get; private set; }

    // When the pending context becomes a commit, if nothing else happens.
    public DateTimeOffset? DueAt => pending is null ? null : pending.Since + stableFor;

    public bool HasPending => pending is not null;

    // The first context is taken as-is: there is nothing to debounce against.
    public ContextCommit Initialize(WindowSnapshot snapshot, DateTimeOffset now)
    {
        pending = null;
        Committed = new ContextCommit(snapshot, now);
        return Committed;
    }

    public void Observe(WindowSnapshot? snapshot, DateTimeOffset now)
    {
        if (snapshot is null)
        {
            return;
        }

        if (Committed is not null && snapshot.Key == Committed.Snapshot.Key)
        {
            // Back where we were: the hop away never counted.
            pending = null;
            return;
        }

        if (pending is not null && snapshot.Key == pending.Snapshot.Key)
        {
            // Still on the pending context; keep its arrival time.
            return;
        }

        if (pending is not null
            && snapshot.Hwnd == pending.Snapshot.Hwnd
            && (Committed is null || pending.Snapshot.Hwnd != Committed.Snapshot.Hwnd))
        {
            // The user switched to another window whose title keeps changing
            // (a progress counter, a loading page): the switch still counts
            // from when they arrived, with the latest title. A changing title
            // of the CURRENT window, by contrast, must settle on its own
            // (the next branch), so a ticking title does not flood the log.
            pending = pending with { Snapshot = snapshot };
            return;
        }

        pending = new ContextCommit(snapshot, now);
    }

    // Commits the pending context once it has been stable long enough.
    public ContextCommit? Tick(DateTimeOffset now)
    {
        if (pending is null || now < pending.Since + stableFor)
        {
            return null;
        }

        Committed = pending;
        pending = null;
        return Committed;
    }
}

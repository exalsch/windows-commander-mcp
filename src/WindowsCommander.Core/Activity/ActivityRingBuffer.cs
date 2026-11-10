namespace WindowsCommander.Core.Activity;

/// <summary>
/// The in-memory activity timeline: a fixed-capacity ring of context
/// changes with rising sequence numbers, cursor paging, and long-poll
/// waiters woken by the next matching append. Thread-safe.
/// </summary>
public sealed class ActivityRingBuffer
{
    private readonly object gate = new();
    private readonly ActivityEntry?[] slots;
    private readonly List<Waiter> waiters = new();
    private long nextSequence = 1;
    private int count;
    private int head;

    public ActivityRingBuffer(int capacity)
    {
        slots = new ActivityEntry?[Math.Max(1, capacity)];
    }

    public int Capacity => slots.Length;

    // Sequence of the newest entry, 0 while empty.
    public long LatestSequence
    {
        get
        {
            lock (gate)
            {
                return nextSequence - 1;
            }
        }
    }

    /// <summary>
    /// Stores a context change (its Sequence is assigned here), closes the
    /// previous entry's dwell time, and wakes every waiter whose filter
    /// matches. Returns the stored entry.
    /// </summary>
    public ActivityEntry Append(ActivityEntry entry)
    {
        ActivityEntry stored;
        List<Waiter> woken;
        lock (gate)
        {
            if (count > 0)
            {
                var lastIndex = (head + count - 1) % slots.Length;
                var last = slots[lastIndex]!;
                var dwell = (long)Math.Max(0, (entry.Timestamp - last.Timestamp).TotalMilliseconds);
                slots[lastIndex] = last with { DwellMs = dwell };
            }

            stored = entry with { Sequence = nextSequence++, DwellMs = null };
            if (count < slots.Length)
            {
                slots[(head + count) % slots.Length] = stored;
                count++;
            }
            else
            {
                slots[head] = stored;
                head = (head + 1) % slots.Length;
            }

            woken = waiters.Where(waiter => waiter.Filter(stored)).ToList();
            foreach (var waiter in woken)
            {
                waiters.Remove(waiter);
            }
        }

        foreach (var waiter in woken)
        {
            waiter.Completion.TrySetResult(stored);
        }

        return stored;
    }

    // The newest entries, newest first.
    public IReadOnlyList<ActivityEntry> Recent(int take)
    {
        lock (gate)
        {
            return Snapshot().Reverse().Take(Math.Max(0, take)).ToArray();
        }
    }

    public ActivityEntry? Latest()
    {
        lock (gate)
        {
            return count == 0 ? null : slots[(head + count - 1) % slots.Length];
        }
    }

    /// <summary>
    /// Entries after <paramref name="cursor"/> (a sequence number), or newer
    /// than <paramref name="since"/>, oldest first, at most
    /// <paramref name="limit"/>. With neither, the newest
    /// <paramref name="limit"/> entries.
    /// </summary>
    public ActivityPage GetSince(long? cursor, DateTimeOffset? since, int limit)
    {
        var take = Math.Max(1, limit);
        lock (gate)
        {
            var all = Snapshot().ToArray();
            var latest = nextSequence - 1;
            var oldest = all.Length == 0 ? latest + 1 : all[0].Sequence;
            var reset = false;
            long missed = 0;
            IEnumerable<ActivityEntry> candidates;

            if (cursor is not null)
            {
                var from = cursor.Value;
                if (from > latest)
                {
                    // A cursor from another server lifetime: start over.
                    reset = true;
                    from = 0;
                }

                missed = Math.Max(0, oldest - 1 - from);
                candidates = all.Where(entry => entry.Sequence > from);
            }
            else if (since is not null)
            {
                candidates = all.Where(entry => entry.Timestamp > since.Value);
            }
            else
            {
                candidates = all.Skip(Math.Max(0, all.Length - take));
            }

            var matching = candidates.ToArray();
            var page = matching.Take(take).ToArray();
            var nextCursor = page.Length > 0 ? page[^1].Sequence : cursor is not null && !reset ? cursor.Value : latest;
            return new ActivityPage(page, nextCursor, matching.Length > page.Length, missed, reset);
        }
    }

    /// <summary>
    /// Waits for the next entry that matches <paramref name="filter"/>. When
    /// <paramref name="afterSequence"/> is given and a matching entry after it
    /// already exists, that entry returns at once, so a caller that read up to
    /// a cursor never misses a change that happened between its calls.
    /// Returns null on timeout.
    /// </summary>
    public async Task<ActivityEntry?> WaitForNextAsync(Func<ActivityEntry, bool> filter, long? afterSequence, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waiter = new Waiter(filter);
        lock (gate)
        {
            if (afterSequence is not null)
            {
                var existing = Snapshot().FirstOrDefault(entry => entry.Sequence > afterSequence.Value && filter(entry));
                if (existing is not null)
                {
                    return existing;
                }
            }

            waiters.Add(waiter);
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        using var registration = timeoutSource.Token.Register(() => waiter.Completion.TrySetResult(null));
        try
        {
            var result = await waiter.Completion.Task.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            lock (gate)
            {
                waiters.Remove(waiter);
            }
        }
    }

    public int WaiterCount
    {
        get
        {
            lock (gate)
            {
                return waiters.Count;
            }
        }
    }

    // Oldest first. Must be called holding the gate.
    private IEnumerable<ActivityEntry> Snapshot()
    {
        for (var i = 0; i < count; i++)
        {
            yield return slots[(head + i) % slots.Length]!;
        }
    }

    private sealed class Waiter
    {
        public Waiter(Func<ActivityEntry, bool> filter)
        {
            Filter = filter;
        }

        public Func<ActivityEntry, bool> Filter { get; }

        public TaskCompletionSource<ActivityEntry?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

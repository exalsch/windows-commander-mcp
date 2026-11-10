namespace WindowsCommander.Windows.Services;

/// <summary>
/// Keeps background UI Automation reads out of the way of a clipboard paste.
/// type_text pastes via the clipboard and the target app reads it
/// asynchronously on its UI thread. A UIA call into the same app at that
/// moment (the activity tracker committing the switch to it, a concurrent
/// get_current_context / get_pointer_context) delays that read past the
/// clipboard restore, and the paste then inserts nothing. The paste holds this
/// gate; the readers wait for it, bounded, before they touch another process.
/// </summary>
internal static class InputQuietGate
{
    // Quiet time after a paste ends, for the target to finish consuming it.
    private const int TrailingQuietMs = 500;

    // How long a paste waits for UIA reads already in flight to finish.
    private const int ReaderDrainMs = 600;

    private static int active;
    private static int readers;
    private static long quietAfterTicks;

    // Held for the duration of a paste: using (InputQuietGate.Hold()) { ... }
    // New background reads wait from here on; reads already running get a
    // short moment to finish first.
    public static IDisposable Hold()
    {
        Interlocked.Increment(ref active);
        var deadline = Environment.TickCount64 + ReaderDrainMs;
        while (Volatile.Read(ref readers) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
        }

        return new Release();
    }

    // Wraps one background UIA read: waits for quiet, then marks the read as
    // in flight so a paste that starts meanwhile lets it finish.
    public static T? Read<T>(Func<T?> read) where T : class
    {
        WaitUntilQuiet();
        Interlocked.Increment(ref readers);
        try
        {
            return read();
        }
        finally
        {
            Interlocked.Decrement(ref readers);
        }
    }

    public static bool IsQuiet => Volatile.Read(ref active) == 0 && Environment.TickCount64 >= Interlocked.Read(ref quietAfterTicks);

    // Blocks the calling (background) thread until no paste is running, or
    // until maxWaitMs passes. Returns false when it gave up waiting.
    public static bool WaitUntilQuiet(int maxWaitMs = 3000)
    {
        var deadline = Environment.TickCount64 + maxWaitMs;
        while (!IsQuiet)
        {
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            Thread.Sleep(25);
        }

        return true;
    }

    private sealed class Release : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }

            Interlocked.Exchange(ref quietAfterTicks, Environment.TickCount64 + TrailingQuietMs);
            Interlocked.Decrement(ref active);
        }
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace WindowsCommander.McpServer.Http;

/// <summary>
/// Makes sure only one <c>--http</c> instance runs per user session and
/// discovery file. Holds a named <c>Local\</c> mutex (per logon session) on a
/// dedicated thread, because a mutex belongs to the thread that acquired it
/// and async code hops threads. If the process dies without releasing it,
/// Windows marks the mutex abandoned and the next start takes it over.
/// </summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly ManualResetEventSlim release;
    private readonly Thread owner;

    private SingleInstanceLock(ManualResetEventSlim release, Thread owner)
    {
        this.release = release;
        this.owner = owner;
    }

    /// <summary>
    /// The mutex name for a discovery file. The default file gives the one
    /// well-known name; a test with its own file gets its own mutex, so it
    /// never collides with a real shared instance.
    /// </summary>
    public static string MutexNameFor(string discoveryPath)
    {
        var normalized = Path.GetFullPath(discoveryPath).ToUpperInvariant();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return @"Local\WindowsCommander.Http." + hash[..24];
    }

    /// <summary>Returns the lock, or null when another instance holds it.</summary>
    public static SingleInstanceLock? TryAcquire(string mutexName)
    {
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            Mutex mutex;
            try
            {
                mutex = new Mutex(initiallyOwned: false, mutexName);
            }
            catch (Exception exception)
            {
                acquired.SetException(exception);
                return;
            }

            using (mutex)
            {
                bool owned;
                try
                {
                    owned = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    // The previous holder died without releasing: ours now.
                    owned = true;
                }

                acquired.SetResult(owned);
                if (!owned)
                {
                    return;
                }

                release.Wait();
                mutex.ReleaseMutex();
            }
        })
        {
            IsBackground = true,
            Name = "windows-commander single instance"
        };
        thread.Start();

        if (acquired.Task.GetAwaiter().GetResult())
        {
            return new SingleInstanceLock(release, thread);
        }

        release.Dispose();
        return null;
    }

    public void Dispose()
    {
        release.Set();
        owner.Join(TimeSpan.FromSeconds(2));
    }
}

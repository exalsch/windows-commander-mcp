using WindowsCommander.McpServer.Http;

namespace WindowsCommander.Tests;

public class SingleInstanceLockTests
{
    private static string UniqueName() => SingleInstanceLock.MutexNameFor(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "http.json"));

    [Fact]
    public void SecondAcquire_Fails_UntilTheFirstIsReleased()
    {
        var name = UniqueName();

        using (var first = SingleInstanceLock.TryAcquire(name))
        {
            Assert.NotNull(first);
            Assert.Null(SingleInstanceLock.TryAcquire(name));
        }

        using var again = SingleInstanceLock.TryAcquire(name);
        Assert.NotNull(again);
    }

    [Fact]
    public void AbandonedMutex_IsTakenOver()
    {
        var name = UniqueName();
        // A holder that ends without releasing, like a crashed instance.
        var crashed = new Thread(() =>
        {
            var mutex = new Mutex(false, name);
            mutex.WaitOne();
            GC.KeepAlive(mutex);
        });
        crashed.Start();
        crashed.Join();

        using var taken = SingleInstanceLock.TryAcquire(name);
        Assert.NotNull(taken);
    }

    [Fact]
    public void MutexName_IsPerDiscoveryFile_AndCaseInsensitive()
    {
        var a = SingleInstanceLock.MutexNameFor(@"C:\Temp\A\http.json");

        Assert.Equal(a, SingleInstanceLock.MutexNameFor(@"c:\temp\a\HTTP.JSON"));
        Assert.NotEqual(a, SingleInstanceLock.MutexNameFor(@"C:\Temp\B\http.json"));
        Assert.StartsWith(@"Local\WindowsCommander.Http.", a);
    }
}

public class SharedInstanceDiscoveryTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "wc-shared-test-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(directory, "http.json");

    [Fact]
    public async Task FindLive_FindsARunningInstance_AndRejectsStaleRecords()
    {
        var token = DiscoveryFile.NewToken();
        var listener = HttpTransportServer.Bind(0);
        var port = HttpTransportServer.BoundPort(listener);
        await using var server = new HttpTransportServer(listener, port, token, new FakeMcpHandler(), new SessionStore(),
            () => new { pid = Environment.ProcessId });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = server.RunAsync(cts.Token);

        var record = new DiscoveryRecord
        {
            Url = server.Url,
            Port = port,
            Pid = Environment.ProcessId,
            Token = token,
            Version = "test",
            StartedAt = DateTimeOffset.UtcNow,
            InstanceId = "test",
            Running = true
        };
        var timeout = TimeSpan.FromSeconds(3);

        DiscoveryFile.Write(FilePath, record);
        Assert.NotNull(await SharedInstanceClient.FindLiveAsync(FilePath, timeout));

        // Marked stopped (clean shutdown): stale.
        DiscoveryFile.Write(FilePath, record with { Running = false });
        Assert.Null(await SharedInstanceClient.FindLiveAsync(FilePath, timeout));

        // A dead pid: stale.
        DiscoveryFile.Write(FilePath, record with { Pid = int.MaxValue - 7 });
        Assert.Null(await SharedInstanceClient.FindLiveAsync(FilePath, timeout));

        // The pid is alive but the instance does not accept the token
        // (token rotated, or another program on that port): not ours.
        DiscoveryFile.Write(FilePath, record with { Token = DiscoveryFile.NewToken() });
        Assert.Null(await SharedInstanceClient.FindLiveAsync(FilePath, timeout));

        cts.Cancel();
        await run;

        // Nothing listens any more: stale even though the pid (this test) lives.
        DiscoveryFile.Write(FilePath, record);
        Assert.Null(await SharedInstanceClient.FindLiveAsync(FilePath, timeout));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

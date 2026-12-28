using WindowsCommander.Core.Activity;
using WindowsCommander.McpServer.Mcp;
using WindowsCommander.Safety.Audit;
using WindowsCommander.Safety.Policy;
using WindowsCommander.Windows.Services;

namespace WindowsCommander.McpServer;

/// <summary>
/// The desktop services one server process owns: one activity tracker, one
/// overlay set, one audit log. A standalone stdio server and the shared HTTP
/// instance build them here; a bridge builds none.
/// </summary>
internal sealed class ServerComposition : IDisposable
{
    private readonly ControlIndicatorService controlIndicator;
    private readonly VisionService vision;

    private ServerComposition(ToolDispatcher dispatcher, ActivityTracker activityTracker, ControlIndicatorService controlIndicator, VisionService vision)
    {
        this.controlIndicator = controlIndicator;
        this.vision = vision;
        Dispatcher = dispatcher;
        ActivityTracker = activityTracker;
    }

    public ToolDispatcher Dispatcher { get; }

    public ActivityTracker ActivityTracker { get; }

    public static ServerComposition Create(ServerRuntime runtime, bool requireConfirmation)
    {
        // Per-monitor DPI awareness before any window or screen API is touched,
        // so every coordinate the server reports or accepts is a physical pixel
        // on every monitor, whatever its scaling.
        DpiAwareness.EnablePerMonitorV2();

        var windowService = new WindowService();
        var visionService = new VisionService();
        var uiAutomationService = new UiAutomationService();
        var controlIndicatorService = new ControlIndicatorService();

        // The activity timeline starts with the server: it hooks foreground,
        // focus and title events on its own thread. WINDOWS_COMMANDER_ACTIVITY=0
        // turns it off. Diagnostics go to stderr; stdout carries only JSON-RPC.
        var activityOptions = ActivityOptions.FromEnvironment(Environment.GetEnvironmentVariable);
        foreach (var problem in activityOptions.Problems)
        {
            Console.Error.WriteLine($"windows-commander: {problem}");
        }

        var activityTracker = new ActivityTracker(activityOptions);
        activityTracker.Start();

        var dispatcher = new ToolDispatcher(
            new ProcessService(),
            windowService,
            new ScreenService(),
            new SystemInfoService(),
            new ExecutionService(),
            new EnvironmentService(),
            new ClipboardService(),
            new FileSystemService(),
            new ShellService(),
            new WindowsServiceDiscoveryService(),
            new RegistryService(),
            new ApplicationService(),
            new InputService(),
            visionService,
            uiAutomationService,
            controlIndicatorService,
            new AnnotationOverlayService(uiAutomationService, visionService, windowService),
            activityTracker,
            new PointerContextService(uiAutomationService, visionService, activityOptions.BlockList),
            new InMemoryAuditLog(),
            new RiskPolicyService(),
            requireConfirmation,
            runtime.Describe);

        return new ServerComposition(dispatcher, activityTracker, controlIndicatorService, visionService);
    }

    /// <summary>
    /// Pays the one-time cost of the first capture and OCR call in the
    /// background. A failure only means the first call is slow again.
    /// </summary>
    public Task WarmUpAsync()
    {
        return Task.WhenAll(
            Task.Run(() => TryWarmUpAsync("glow", () =>
            {
                controlIndicator.WarmUp();
                return Task.CompletedTask;
            })),
            Task.Run(() => TryWarmUpAsync("capture and OCR", vision.WarmUpAsync)));
    }

    private static async Task TryWarmUpAsync(string part, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"windows-commander: warm-up of {part} failed: {exception.Message}");
        }
    }

    public void Dispose()
    {
        ActivityTracker.Dispose();
    }
}

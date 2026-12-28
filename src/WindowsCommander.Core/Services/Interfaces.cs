using WindowsCommander.Core.Models;

namespace WindowsCommander.Core.Services;

public interface IProcessService
{
    IReadOnlyList<ProcessSummary> ListProcesses(string? filterName, bool sortByMemory);

    ProcessDetails GetProcessDetails(int pid);

    ProcessActionResult ManageProcess(int pid, string action);
}

public interface IWindowService
{
    IReadOnlyList<WindowSummary> ListWindows();

    IReadOnlyList<WindowDetails> FindWindows(string? titleContains, string? className, string? processName, int? pid, bool visibleOnly, bool processNameExact = false);

    // The window that currently has the foreground (receives keyboard input),
    // or null when no window is in the foreground (e.g. the desktop is locked).
    WindowDetails? GetForegroundWindow();

    WindowActionResult FocusWindow(long windowHandle);

    // Raises a window to the top of the Z order so its pixels are no longer
    // occluded, WITHOUT activating it or moving the foreground/keyboard focus.
    // capture_screen / ocr_screen use this to un-occlude a target while leaving
    // the user's focus where it is, unlike FocusWindow which steals foreground.
    WindowActionResult RaiseWindowForCapture(long windowHandle);

    WindowActionResult MoveResizeWindow(long windowHandle, int? x, int? y, int? width, int? height);

    WindowActionResult SetWindowState(long windowHandle, string state);

    Task<WindowDetails> WaitForWindowAsync(string? titleContains, string? className, string? processName, int? pid, int timeoutMs, CancellationToken cancellationToken, bool processNameExact = false);

    IReadOnlyList<WindowDetails> EnumerateChildWindows(long windowHandle);
}

public interface IScreenService
{
    IReadOnlyList<ScreenDetails> GetScreenDetails();

    ScreenAtPoint GetScreenAtPoint(int x, int y);

    IReadOnlyList<DisplayMetric> GetDisplayMetrics();

    WindowScreenInfo GetWindowScreenInfo(long windowHandle);

    NotificationResult ShowNotification(string title, string message, int? timeoutMs);
}

public interface ISystemInfoService
{
    SystemInfo GetSystemInfo();
}

public interface IExecutionService
{
    Task<CommandExecutionResult> ExecutePowerShellAsync(
        string command,
        string? workingDirectory,
        int? timeoutMs,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken);

    Task<ProcessStartResult> ExecuteProcessAsync(
        string executablePath,
        IReadOnlyList<string>? arguments,
        string? workingDirectory,
        int? timeoutMs,
        bool waitForExit,
        CancellationToken cancellationToken);
}

public interface IEnvironmentService
{
    string? GetEnvironmentVariable(string name, string scope);

    void SetEnvironmentVariable(string name, string? value, string scope);
}

public interface IClipboardService
{
    object? Access(string action, string? content, string? format);
}

public interface IFileSystemService
{
    IReadOnlyList<DirectoryEntry> ListDirectory(string path, bool recursive, bool includeHidden, string? pattern);

    Task<FileReadResult> ReadFileAsync(string path, string? encoding, int? maxBytes, bool asBase64, CancellationToken cancellationToken);

    Task<FileWriteResult> WriteFileAsync(string path, string content, string? encoding, bool overwrite, bool createDirectories, CancellationToken cancellationToken);

    Task<PathOperationResult> CopyMoveDeletePathAsync(
        string action,
        string sourcePath,
        string? destinationPath,
        bool recursive,
        bool overwrite,
        CancellationToken cancellationToken);

    Task<FileProperties> GetFilePropertiesAsync(string path, string? hashAlgorithm, CancellationToken cancellationToken);

    IReadOnlyList<FileSearchResult> SearchFiles(
        IReadOnlyList<string> roots,
        string? namePattern,
        string? contentQuery,
        bool includeHidden,
        int? maxResults);
}

public interface IShellService
{
    void OpenPath(string pathOrUri, string? verb, IReadOnlyList<string>? arguments);

    void ShowInExplorer(string path);
}

public interface IWindowsServiceDiscoveryService
{
    IReadOnlyList<WindowsServiceInfo> ListServices(string? nameFilter, string? statusFilter);
}

public interface IRegistryService
{
    IReadOnlyList<RegistryValueInfo> ReadRegistry(string hive, string keyPath, string? valueName);
}

public interface IApplicationService
{
    IReadOnlyList<InstalledAppInfo> ListInstalledApps(string? nameFilter, bool includeStoreApps, bool includeSystemComponents);

    AppLaunchResult LaunchApp(string identifier, string identifierType, IReadOnlyList<string>? arguments);
}

public interface IInputService
{
    InputActionResult MouseAction(string action, string? button, int? x, int? y, long? targetWindowHandle);

    Task<InputActionResult> TypeTextAsync(string text, int? speedMs, CancellationToken cancellationToken);

    InputActionResult SendHotkey(IReadOnlyList<string> modifiers, string key);

    Task<InputActionResult> KeyboardActionAsync(string action, string key, int? repeat, int? delayMs, CancellationToken cancellationToken);

    InputActionResult MouseWheel(string direction, int amount, long? targetWindowHandle, int? x, int? y);

    CursorPositionInfo GetCursorPosition();

    Task<InputActionResult> SetCursorPositionAsync(int x, int y, int? durationMs, CancellationToken cancellationToken);

    Task<InputActionResult> InputSequenceAsync(IReadOnlyList<InputSequenceStep> steps, bool abortOnError, CancellationToken cancellationToken);
}

public sealed record InputSequenceStep(string Type, string? Action, string? Text, string? Key, IReadOnlyList<string>? Modifiers, int? X, int? Y, int? DelayMs);

public interface IVisionService
{
    /// <summary><paramref name="format"/>: <c>jpeg</c> (default) or <c>png</c> (lossless).</summary>
    ScreenCaptureResult CaptureScreen(string target, long? windowHandle, int? maxDimension, string? format = null);

    /// <summary><paramref name="format"/>: <c>jpeg</c> (default) or <c>png</c> (lossless).</summary>
    ScreenCaptureResult CaptureScreenRegion(int x, int y, int width, int height, string? monitorId, int? maxDimension, string? format = null);

    /// <summary>
    /// Loads and compiles the scale, encode and OCR code on a synthetic image,
    /// so the first real call does not pay for it. Keeps no screen content.
    /// </summary>
    Task WarmUpAsync();

    Task<OcrResult> OcrScreenAsync(string target, long? windowHandle, RectBounds? region);

    VisualDetectionResult DetectVisualElements(string target, long? windowHandle, RectBounds? region, IReadOnlyList<string>? elementTypes);

    /// <summary>
    /// The rectangle a <c>capture_screen</c> call covers, used to frame the
    /// activity glow on exactly what is captured. Returns the window's border
    /// for a window/active_window target and the screen bounds for a single
    /// monitor; returns null when the capture spans the whole virtual desktop
    /// (full_screen, or an active_window that could not be resolved) so the
    /// caller frames every monitor instead of one oversized rectangle.
    /// </summary>
    RectBounds? ResolveCaptureGlowBounds(string target, long? windowHandle);

    /// <summary>
    /// The native window handle a capture/OCR call grabs pixels from, when the
    /// target names a specific window: an explicit <paramref name="windowHandle"/>
    /// (which wins, matching the capture itself) or a numeric <paramref name="target"/>.
    /// Returns null for screen targets (full_screen, primary_screen, screen-N)
    /// and for active_window (already the foreground), i.e. the cases where there
    /// is no occluded window worth raising. Used to bring the target to the
    /// foreground before capture so an occluded window is not photographed
    /// behind whatever sits on top of it.
    /// </summary>
    long? TryResolveCaptureWindowHandle(string target, long? windowHandle);

    /// <summary>
    /// Finds <paramref name="query"/> on screen with on-device OCR and returns
    /// the best word-level match. Reads the pixels the user actually sees
    /// (a screen scrape, not PrintWindow), because an annotation is drawn on
    /// screen. <paramref name="windowHandle"/> limits the search to that
    /// window's rectangle; without it every monitor is read separately.
    /// Matches whose centre falls inside an <paramref name="exclude"/>
    /// rectangle (e.g. labels of annotations already on screen) are skipped.
    /// </summary>
    Task<TextLocateResult> LocateTextAsync(string query, long? windowHandle, IReadOnlyList<RectBounds>? exclude);

    /// <summary>
    /// A square screen crop of <paramref name="radius"/> pixels around a
    /// point (clipped to the virtual screen) with a small crosshair drawn at
    /// the point, PNG-encoded like the other capture results.
    /// </summary>
    ScreenCaptureResult CapturePointerCrop(int x, int y, int radius);
}

/// <summary>
/// get_pointer_context: what the user is pointing at with the mouse.
/// </summary>
public interface IPointerContextService
{
    PointerContextResult GetPointerContext(bool includeImage, int radius);
}

/// <summary>
/// The activity timeline: a background tracker of the user's context
/// changes (foreground window, its title, the focused element, the browser
/// URL), debounced and kept in an in-memory ring buffer. Pull with
/// GetActivity, long-poll with WaitForContextChangeAsync. Per server process.
/// </summary>
public interface IActivityTracker
{
    bool IsRunning { get; }

    Activity.PrivacyBlockList BlockList { get; }

    // Starts the hook and worker threads; no-op when already running or disabled.
    void Start();

    // The live context (read now) plus the most recent recentCount changes.
    Activity.CurrentContext GetCurrentContext(int recentCount);

    Activity.ActivityPage GetActivity(long? cursor, DateTimeOffset? since, int limit);

    Task<Activity.ContextChangeResult> WaitForContextChangeAsync(string? processName, string? titlePattern, long? afterCursor, int timeoutMs, CancellationToken cancellationToken);
}

/// <summary>
/// On-screen annotations the agent draws to show the user something: an
/// arrow, a frame, a spotlight. Click-through, topmost, never focused. These
/// are not computer-use actions and do not trigger the activity glow.
/// </summary>
public interface IAnnotationService
{
    Task<AnnotationResult> PointAtAsync(Annotations.AnnotationTarget target, string? label, string? color, int? durationMs, CancellationToken cancellationToken);

    Task<AnnotationResult> MarkAreaAsync(Annotations.AnnotationTarget target, string? style, string? label, string? color, int? durationMs, CancellationToken cancellationToken);

    // Removes one annotation by id, or every annotation when id is null.
    ClearAnnotationsResult ClearAnnotations(string? id);
}

public interface IUiAutomationService
{
    UiTreeResult ReadUiTree(long windowHandle, int maxDepth = 5, IReadOnlyList<string>? controlTypes = null, bool interactableOnly = false);

    IReadOnlyList<UiElementInfo> FindUiElement(long windowHandle, string? nameContains, string? automationId, string? controlType, string? className, bool enabledOnly, int maxDepth = 5);

    UiActionResult InvokeUiElement(string elementRef, string action);

    UiActionResult SetUiValue(string elementRef, string value);

    UiElementDetails GetUiElementDetails(string elementRef);

    // The element behind an element_ref with its current bounds, without the
    // child walk GetUiElementDetails does. Throws for an unknown reference.
    UiElementInfo GetUiElement(string elementRef);

    // The element at a virtual-screen point (IUIAutomation::ElementFromPoint),
    // registered so its ElementRef works with every other UIA tool. Its value
    // is dropped for password fields and truncated when long. Null when no
    // element is there.
    UiElementInfo? GetElementAtPoint(int x, int y);

    // The element that currently has keyboard focus, system-wide. Its
    // ElementRef can be passed to invoke_ui_element / set_ui_value.
    FocusedUiElementInfo GetFocusedUiElement();
}

public interface IControlIndicatorService
{
    ControlIndicatorStatus ShowControlIndicator(string message, RectBounds? bounds);

    ControlIndicatorStatus HideControlIndicator();

    ControlIndicatorStatus ConfigureControlIndicators(ControlIndicatorConfig config);

    ControlIndicatorStatus GetControlIndicatorStatus();

    /// <summary>
    /// Drives the screen-edge activity glow. Called automatically whenever a
    /// computer-use tool runs so the user has a visible cue that automation is
    /// driving their desktop. The glow shows a bright pulse for the action,
    /// then settles to a faint persistent border (the session is still live)
    /// and only fully hides after a longer idle. <paramref name="elevated"/>
    /// switches the glow to a warning colour for high-risk actions.
    /// <paramref name="bounds"/> frames a specific rectangle (e.g. the screen
    /// or window a capture targets); a null bounds frames every monitor.
    /// </summary>
    void SignalActivity(string message, bool elevated, RectBounds? bounds = null);

    /// <summary>
    /// Shows the Allow / Deny dialog. <paramref name="details"/> is the exact
    /// action (a command, a path) shown in a read-only box below the message.
    /// </summary>
    ConfirmationResult RequestUserConfirmation(string title, string message, string riskLevel, int? timeoutMs, string? details = null);

    /// <summary>
    /// Asks the local user a question in a topmost dialog and blocks until
    /// they answer, cancel, or <paramref name="timeoutMs"/> elapses (the
    /// dialog is closed on timeout). <paramref name="options"/> become one
    /// button each; with none, a single OK button is shown.
    /// <paramref name="allowTextInput"/> adds a text field whose content is
    /// returned with the clicked button.
    /// </summary>
    UserPromptResult AskUser(string title, string message, IReadOnlyList<string>? options, bool allowTextInput, string? defaultText, int? timeoutMs);
}

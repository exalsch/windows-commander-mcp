using WindowsCommander.Core.Activity;
using WindowsCommander.Core.Models;
using WindowsCommander.Core.Services;
using WindowsCommander.Windows.Native;

namespace WindowsCommander.Windows.Services;

/// <summary>
/// Resolves what the user is pointing at: cursor position, monitor, the
/// top-level window and process under the cursor, the UI Automation element
/// there (ElementFromPoint) and, on request, a crop of the screen around the
/// cursor. The privacy block list of the activity tracker applies: for a
/// blocked window only the process name is returned.
/// </summary>
public sealed class PointerContextService : IPointerContextService
{
    private readonly IUiAutomationService uiAutomationService;
    private readonly IVisionService visionService;
    private readonly PrivacyBlockList blockList;

    public PointerContextService(IUiAutomationService uiAutomationService, IVisionService visionService, PrivacyBlockList blockList)
    {
        this.uiAutomationService = uiAutomationService;
        this.visionService = visionService;
        this.blockList = blockList;
    }

    public PointerContextResult GetPointerContext(bool includeImage, int radius)
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            throw new InvalidOperationException("The cursor position is not available (is the session locked or disconnected?).");
        }

        var x = cursor.X;
        var y = cursor.Y;
        var (screen, index) = OverlayWindows.ScreenAt(x, y);
        var monitor = new PointerMonitorInfo(
            $"screen-{index + 1}",
            OverlayWindows.ToBounds(screen.Bounds),
            OverlayWindows.ToBounds(screen.WorkingArea),
            DpiAwareness.ScaleAt(x, y),
            x - screen.Bounds.X,
            y - screen.Bounds.Y);

        // The top-level window under the cursor. Click-through overlays (the
        // glow, annotations) are skipped by hit testing, so this is what the
        // user sees and would click.
        const uint gaRoot = 2;
        var under = NativeMethods.WindowFromPoint(cursor);
        var root = under == nint.Zero ? nint.Zero : NativeMethods.GetAncestor(under, gaRoot);
        var snapshot = ContextProbe.Snapshot(root == nint.Zero ? under : root, blockList);

        if (snapshot is { Blocked: true })
        {
            return new PointerContextResult(x, y, monitor, new PointerWindowInfo(null, null, snapshot.ProcessName, null, null, null), true, null, null, null);
        }

        PointerWindowInfo? window = null;
        if (snapshot is not null)
        {
            var details = WindowService.DescribeWindow((nint)snapshot.Hwnd);
            window = new PointerWindowInfo(snapshot.Hwnd, snapshot.Pid, snapshot.ProcessName, snapshot.Title, details.ClassName, details.BoundingRect);
        }

        var element = ContextProbe.WithTimeout(() => uiAutomationService.GetElementAtPoint(x, y), 1500);

        ScreenCaptureResult? image = null;
        if (includeImage)
        {
            image = visionService.CapturePointerCrop(x, y, PointerGeometry.ClampRadius(radius));
        }

        return new PointerContextResult(x, y, monitor, window, false, element, image?.Region, image);
    }
}

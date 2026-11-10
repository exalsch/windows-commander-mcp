using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using WindowsCommander.Core.Models;
using WindowsCommander.Windows.Native;
using Forms = System.Windows.Forms;

namespace WindowsCommander.Windows.Services;

/// <summary>
/// Process DPI setup. The server reports and accepts virtual-screen
/// coordinates in physical pixels on every monitor (GetCursorPos, UIA bounds,
/// GetWindowRect, screen capture, overlays). That only holds when the process
/// is per-monitor DPI aware; a system-aware process gets scaled, virtualised
/// coordinates on a monitor whose scaling differs from the primary one.
/// </summary>
public static class DpiAwareness
{
    private static readonly nint PerMonitorAwareV2 = new(-4);

    // Call once at startup, before any window, WinForms or WPF object exists.
    // Returns false when the awareness was already fixed (e.g. by a manifest).
    public static bool EnablePerMonitorV2()
    {
        try
        {
            return NativeMethods.SetProcessDpiAwarenessContext(PerMonitorAwareV2);
        }
        catch (EntryPointNotFoundException)
        {
            // Older than Windows 10 1703: nothing to do.
            return false;
        }
    }

    // Scale factor (1.0 = 96 DPI) of the monitor nearest to a point.
    internal static double ScaleAt(int x, int y)
    {
        const uint monitorDefaultToNearest = 2;
        try
        {
            var monitor = NativeMethods.MonitorFromPoint(new NativePoint(x, y), monitorDefaultToNearest);
            return monitor != nint.Zero && NativeMethods.GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX > 0
                ? dpiX / 96.0
                : 1.0;
        }
        catch (DllNotFoundException)
        {
            return 1.0;
        }
    }
}

/// <summary>
/// The single STA thread that owns every WPF overlay window of the server
/// (the activity glow and the annotations), with its dispatcher loop.
/// Started on first use.
/// </summary>
internal sealed class OverlayThread
{
    public static readonly OverlayThread Shared = new();

    private readonly object syncRoot = new();
    private Thread? thread;
    private Dispatcher? dispatcher;

    private OverlayThread()
    {
    }

    // Runs work on the overlay thread, starting it first if needed.
    public void Invoke(Action work)
    {
        EnsureStarted()?.Invoke(work);
    }

    public T Invoke<T>(Func<T> work)
    {
        var current = EnsureStarted() ?? throw new InvalidOperationException("The overlay thread could not be started.");
        return current.Invoke(work);
    }

    // Runs work only when the thread already runs (e.g. hiding windows that
    // can only exist if it was started). No-op otherwise.
    public void InvokeIfStarted(Action work)
    {
        Dispatcher? current;
        lock (syncRoot)
        {
            current = thread?.IsAlive == true ? dispatcher : null;
        }

        current?.Invoke(work);
    }

    private Dispatcher? EnsureStarted()
    {
        lock (syncRoot)
        {
            if (dispatcher is not null && thread?.IsAlive == true)
            {
                return dispatcher;
            }

            var ready = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "windows-commander-overlay"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait(TimeSpan.FromSeconds(5));
            return dispatcher;
        }
    }
}

/// <summary>
/// Win32 plumbing shared by overlay windows: make them click-through and
/// non-activating, and place them in physical virtual-screen pixels (WPF's
/// own Left/Top are device-independent units, which only equal pixels at
/// 100% scaling).
/// </summary>
internal static class OverlayWindows
{
    // Creates the HWND and adds WS_EX_TRANSPARENT | WS_EX_LAYERED |
    // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: mouse input passes through to the
    // window below, the overlay can never be activated, and it has no taskbar
    // or Alt-Tab entry.
    public static nint MakeClickThrough(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        var style = (long)NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle);
        style |= NativeMethods.WsExTransparent | NativeMethods.WsExLayered | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow | NativeMethods.WsExTopmost;
        NativeMethods.SetWindowLongPtr(handle, NativeMethods.GwlExStyle, (nint)style);
        return handle;
    }

    // Moves and sizes the window to a physical-pixel rectangle, topmost,
    // without activating it. Applied twice: when the move crosses into a
    // monitor with another DPI, WPF answers WM_DPICHANGED by resizing the
    // window to its suggested rectangle, and the second call restores ours.
    public static void PlacePhysical(Window window, RectBounds bounds)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        const uint flags = NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder;
        var width = Math.Max(1, bounds.Width);
        var height = Math.Max(1, bounds.Height);
        NativeMethods.SetWindowPos(handle, NativeMethods.HwndTopmost, bounds.X, bounds.Y, width, height, flags);
        NativeMethods.SetWindowPos(handle, NativeMethods.HwndTopmost, bounds.X, bounds.Y, width, height, flags);
    }

    // DPI scale (1.0 = 96 DPI) the window currently renders at.
    public static double ScaleOf(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var dpi = handle == nint.Zero ? 0u : NativeMethods.GetDpiForWindow(handle);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    // The monitor containing a point (nearest one when the point is off every
    // screen), as WinForms reports it: physical pixels in a per-monitor-aware
    // process.
    public static (Forms.Screen Screen, int Index) ScreenAt(int x, int y)
    {
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point(x, y));
        var index = Array.IndexOf(Forms.Screen.AllScreens, screen);
        return (screen, index < 0 ? 0 : index);
    }

    public static RectBounds ToBounds(System.Drawing.Rectangle rectangle)
    {
        return new RectBounds(rectangle.X, rectangle.Y, rectangle.Width, rectangle.Height);
    }
}

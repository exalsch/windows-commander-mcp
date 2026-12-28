using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Forms;
using Windows.Graphics.Imaging;
using WindowsCommander.Core.Annotations;
using WindowsCommander.Core.Models;
using WindowsCommander.Core.Services;
using WindowsCommander.Windows.Native;
using WinRtOcr = Windows.Media.Ocr;

namespace WindowsCommander.Windows.Services;

public sealed class VisionService : IVisionService
{
    // Caps the longest side of a returned capture so payloads stay small enough
    // to be usable; an explicit max_dimension argument can override this.
    private const int DefaultMaxDimension = 1400;

    // At 90, small text that was scaled down loses some legibility (OCR recall
    // 78% against 81% for PNG); at 95 it does not. The encoder is more than
    // ten times faster than GDI+'s PNG encoder with a much smaller payload.
    private const long JpegQuality = 95;

    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);

    // PrintWindow flag: render the window's full content, including
    // DirectComposition / hardware-accelerated surfaces, so modern
    // (WinUI/Chromium) windows are not captured as an empty frame.
    private const uint PwRenderFullContent = 0x00000002;

    // Grid resolution for the PrintWindow blank-frame check (roughly this many
    // samples per axis).
    private const int BlankSampleSteps = 12;

    // The Windows on-device OCR engine, created lazily from the user's
    // installed languages and reused across calls.
    private WinRtOcr.OcrEngine? ocrEngine;

    public ScreenCaptureResult CaptureScreen(string target, long? windowHandle, int? maxDimension, string? format = null)
    {
        var imageFormat = ParseFormat(format);

        // For a specific-window target, render the window's own pixels with
        // PrintWindow first. Unlike a screen scrape it reads the window even
        // when it sits behind the foreground window or off-screen, WITHOUT
        // raising it or stealing focus, so an occluded window is captured
        // correctly rather than photographing whatever covers it. Fall back to
        // a screen scrape when PrintWindow cannot (some GPU-composited windows
        // return a blank frame).
        var handle = TryResolveCaptureWindowHandle(target, windowHandle);
        if (handle is not null)
        {
            using var windowBitmap = TryCaptureWindowBitmap(handle.Value);
            if (windowBitmap is not null)
            {
                return EncodeBitmap(windowBitmap, ResolveCaptureRegion(target, windowHandle), null, maxDimension, imageFormat);
            }
        }

        var region = ResolveCaptureRegion(target, windowHandle);
        return CaptureRegion(region, null, maxDimension, imageFormat);
    }

    public ScreenCaptureResult CaptureScreenRegion(int x, int y, int width, int height, string? monitorId, int? maxDimension, string? format = null)
    {
        var imageFormat = ParseFormat(format);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("Capture width and height must be greater than zero.");
        }

        return CaptureRegion(new RectBounds(x, y, width, height), monitorId, maxDimension, imageFormat);
    }

    public async Task<OcrResult> OcrScreenAsync(string target, long? windowHandle, RectBounds? region)
    {
        var resolvedRegion = region ?? ResolveCaptureRegion(target, windowHandle);
        if (resolvedRegion.Width <= 0 || resolvedRegion.Height <= 0)
        {
            throw new ArgumentException("OCR region width and height must be greater than zero.");
        }

        var engine = GetOcrEngine();

        // Capture the region's pixels. For a whole-window target (no explicit
        // sub-region), PrintWindow reads the window's own pixels even when it is
        // occluded or behind the foreground, without raising it; fall back to a
        // screen scrape otherwise. The PrintWindow bitmap is the window's rect,
        // which equals resolvedRegion here, so the OCR->screen coordinate
        // mapping below is unaffected.
        System.Drawing.Bitmap? windowBitmap = null;
        if (region is null)
        {
            var handle = TryResolveCaptureWindowHandle(target, windowHandle);
            if (handle is not null)
            {
                windowBitmap = TryCaptureWindowBitmap(handle.Value);
            }
        }

        using var bitmap = windowBitmap ?? CaptureRegionBitmap(resolvedRegion);
        var (lines, combinedText) = await RecognizeAsync(engine, bitmap, resolvedRegion);
        var blocks = lines
            .Select(line => new OcrTextBlock(line.Text, 1.0, TextMatchSelector.Union(line.Words.Select(word => word.Bounds))))
            .ToArray();

        // Windows.Media.Ocr does not expose a per-line confidence score.
        return new OcrResult(blocks, combinedText, resolvedRegion, DateTimeOffset.UtcNow);
    }

    public async Task<TextLocateResult> LocateTextAsync(string query, long? windowHandle, IReadOnlyList<RectBounds>? exclude)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Text to locate must not be empty.");
        }

        var engine = GetOcrEngine();

        // What the user sees: a screen scrape. A window scope reads only that
        // window's rectangle; otherwise each monitor is read on its own, since
        // one virtual-desktop image would be downscaled past legibility.
        IReadOnlyList<RectBounds> regions;
        if (windowHandle is not null)
        {
            var handle = new IntPtr(windowHandle.Value);
            if (!NativeMethods.GetWindowRect(handle, out var rect))
            {
                throw new ArgumentException($"Window handle was not found: {windowHandle}");
            }

            if (NativeMethods.IsIconic(handle))
            {
                throw new ArgumentException($"Window {windowHandle} is minimized, so its text is not on screen.");
            }

            var windowRegion = ClipToVirtualScreen(new RectBounds(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top));
            if (windowRegion is null)
            {
                throw new ArgumentException($"Window {windowHandle} is not on any screen.");
            }

            regions = new[] { windowRegion };
        }
        else
        {
            regions = Screen.AllScreens
                .Select(screen => new RectBounds(screen.Bounds.X, screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height))
                .ToArray();
        }

        var allLines = new List<OcrLineBox>();
        foreach (var region in regions)
        {
            using var bitmap = CaptureRegionBitmap(region);
            var (lines, _) = await RecognizeAsync(engine, bitmap, region);
            allLines.AddRange(lines);
        }

        var match = TextMatchSelector.Select(allLines, query, exclude);
        return new TextLocateResult(match, allLines.Count, regions);
    }

    public ScreenCaptureResult CapturePointerCrop(int x, int y, int radius)
    {
        var virtualScreen = SystemInformation.VirtualScreen;
        var region = PointerGeometry.CropRegion(x, y, radius, new RectBounds(virtualScreen.X, virtualScreen.Y, virtualScreen.Width, virtualScreen.Height))
            ?? throw new ArgumentException($"Point ({x}, {y}) is not on the virtual screen.");

        using var bitmap = CaptureRegionBitmap(region);

        // A screen scrape has no mouse cursor in it; mark where it is with a
        // small ring and crosshair (white under red, readable on any
        // background) so the image shows exactly what is pointed at.
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var cx = x - region.X;
            var cy = y - region.Y;
            using var under = new System.Drawing.Pen(System.Drawing.Color.FromArgb(220, 255, 255, 255), 4f);
            using var over = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 230, 30, 30), 2f);
            foreach (var pen in new[] { under, over })
            {
                graphics.DrawEllipse(pen, cx - 9, cy - 9, 18, 18);
                graphics.DrawLine(pen, cx - 15, cy, cx - 4, cy);
                graphics.DrawLine(pen, cx + 4, cy, cx + 15, cy);
                graphics.DrawLine(pen, cx, cy - 15, cx, cy - 4);
                graphics.DrawLine(pen, cx, cy + 4, cx, cy + 15);
            }
        }

        return EncodeBitmap(bitmap, region, null, null, ImageFormat.Png);
    }

    // Runs OCR over a captured bitmap whose top-left sits at region's origin
    // and returns its lines with word bounds in virtual-screen coordinates.
    private static async Task<(IReadOnlyList<OcrLineBox> Lines, string Text)> RecognizeAsync(WinRtOcr.OcrEngine engine, System.Drawing.Bitmap bitmap, RectBounds region)
    {
        // OcrEngine rejects images longer than MaxImageDimension on a side.
        // Scale down to fit and divide the result rects back up by the factor.
        var maxDimension = (int)WinRtOcr.OcrEngine.MaxImageDimension;
        var longestSide = Math.Max(bitmap.Width, bitmap.Height);
        var scale = longestSide > maxDimension ? (double)maxDimension / longestSide : 1.0;

        var softwareBitmap = ToSoftwareBitmap(bitmap, scale);
        try
        {
            var recognized = await engine.RecognizeAsync(softwareBitmap);
            var lines = recognized.Lines
                .Where(line => line.Words.Count > 0)
                .Select(line => new OcrLineBox(
                    line.Text,
                    line.Words.Select(word => new OcrWordBox(word.Text, ToScreen(word.BoundingRect, region, scale))).ToArray()))
                .ToArray();
            return (lines, recognized.Text ?? string.Empty);
        }
        finally
        {
            softwareBitmap.Dispose();
        }
    }

    // Maps a bitmap-relative OCR rect back to virtual-screen coordinates: undo
    // the scale, then offset by the captured region's origin.
    private static RectBounds ToScreen(global::Windows.Foundation.Rect rect, RectBounds region, double scale)
    {
        return new RectBounds(
            region.X + (int)Math.Round(rect.X / scale),
            region.Y + (int)Math.Round(rect.Y / scale),
            (int)Math.Round(rect.Width / scale),
            (int)Math.Round(rect.Height / scale));
    }

    private static RectBounds? ClipToVirtualScreen(RectBounds region)
    {
        var virtualScreen = SystemInformation.VirtualScreen;
        var left = Math.Max(region.X, virtualScreen.Left);
        var top = Math.Max(region.Y, virtualScreen.Top);
        var right = Math.Min(region.Right, virtualScreen.Right);
        var bottom = Math.Min(region.Bottom, virtualScreen.Bottom);
        return right > left && bottom > top ? new RectBounds(left, top, right - left, bottom - top) : null;
    }

    private WinRtOcr.OcrEngine GetOcrEngine()
    {
        return ocrEngine ??= WinRtOcr.OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new InvalidOperationException(
                "No OCR language pack is available. Add one via Settings > Time & language > Language & region.");
    }

    // Renders a GDI bitmap (optionally scaled) into the BGRA8 SoftwareBitmap
    // the OCR engine expects.
    private static SoftwareBitmap ToSoftwareBitmap(System.Drawing.Bitmap bitmap, double scale)
    {
        if (scale < 1.0)
        {
            var width = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            var height = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
            using var scaled = new System.Drawing.Bitmap(bitmap, width, height);
            return ToSoftwareBitmap(scaled, 1.0);
        }

        // 32bpp rows have no padding, so the locked bits are one packed block.
        var pixels = new byte[bitmap.Width * bitmap.Height * 4];
        var data = bitmap.LockBits(
            new System.Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        // GDI leaves alpha undefined (PrintWindow often writes 0): make every
        // pixel opaque.
        foreach (ref var pixel in MemoryMarshal.Cast<byte, uint>(pixels.AsSpan()))
        {
            pixel |= 0xFF000000;
        }

        return SoftwareBitmap.CreateCopyFromBuffer(
            pixels.AsBuffer(), BitmapPixelFormat.Bgra8, bitmap.Width, bitmap.Height, BitmapAlphaMode.Premultiplied);
    }

    public VisualDetectionResult DetectVisualElements(string target, long? windowHandle, RectBounds? region, IReadOnlyList<string>? elementTypes)
    {
        var resolvedRegion = region ?? ResolveCaptureRegion(target, windowHandle);
        var requestedTypes = elementTypes is null || elementTypes.Count == 0
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "window" }
            : new HashSet<string>(elementTypes, StringComparer.OrdinalIgnoreCase);

        var candidates = WindowService.EnumerateWindows(visibleOnly: true)
            .Where(window => requestedTypes.Contains("window") && Intersects(window.BoundingRect, resolvedRegion))
            .Select(window => new VisualElementCandidate("window", window.Title, 0.80, window.BoundingRect))
            .ToArray();

        return new VisualDetectionResult(candidates, resolvedRegion, DateTimeOffset.UtcNow);
    }

    public RectBounds? ResolveCaptureGlowBounds(string target, long? windowHandle)
    {
        // full_screen grabs the whole virtual desktop; let the caller frame
        // each monitor individually rather than one oversized rectangle.
        if (target.Equals("full_screen", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var region = ResolveCaptureRegion(target, windowHandle);

        // active_window falls back to full_screen when the foreground window
        // cannot be resolved; treat that virtual-desktop-sized result as null
        // too so the glow does not stretch across every screen as one rect.
        var virtualScreen = SystemInformation.VirtualScreen;
        if (region.X == virtualScreen.X && region.Y == virtualScreen.Y
            && region.Width == virtualScreen.Width && region.Height == virtualScreen.Height)
        {
            return null;
        }

        return region;
    }

    public long? TryResolveCaptureWindowHandle(string target, long? windowHandle)
    {
        // An explicit hwnd wins, exactly as ResolveCaptureRegion resolves the
        // pixels we are about to grab; a bare numeric target names a window too.
        if (windowHandle is not null)
        {
            return windowHandle;
        }

        if (long.TryParse(target, out var parsed))
        {
            return parsed;
        }

        // full_screen / primary_screen / cursor_screen / screen-N name no single window, and
        // active_window is already the foreground — nothing to raise.
        return null;
    }

    private static ScreenCaptureResult CaptureRegion(RectBounds region, string? monitorId, int? maxDimension, ImageFormat imageFormat)
    {
        using var bitmap = CaptureRegionBitmap(region);
        return EncodeBitmap(bitmap, region, monitorId, maxDimension, imageFormat);
    }

    // Screen-scrapes a virtual-screen rectangle into a GDI bitmap. Reads
    // whatever pixels currently sit at that rectangle, so a covered window is
    // photographed behind whatever covers it — window-handle captures prefer
    // TryCaptureWindowBitmap, which does not have that limitation.
    private static System.Drawing.Bitmap CaptureRegionBitmap(RectBounds region)
    {
        var bitmap = new System.Drawing.Bitmap(region.Width, region.Height);
        using var graphics = System.Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(region.X, region.Y, 0, 0, new System.Drawing.Size(region.Width, region.Height));
        return bitmap;
    }

    // Asks a window to paint its own pixels into a bitmap via PrintWindow, which
    // works regardless of z-order, occlusion, or on-screen position and never
    // raises the window or moves focus. Returns null when the handle is invalid,
    // the window has no drawable area (e.g. still minimized), PrintWindow fails,
    // or the frame comes back blank (some GPU-composited windows do) — the
    // caller then falls back to a screen scrape.
    private static System.Drawing.Bitmap? TryCaptureWindowBitmap(long windowHandle)
    {
        var handle = new IntPtr(windowHandle);
        if (!NativeMethods.GetWindowRect(handle, out var rect))
        {
            return null;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        var bitmap = new System.Drawing.Bitmap(width, height);
        try
        {
            bool printed;
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                var hdc = graphics.GetHdc();
                try
                {
                    printed = NativeMethods.PrintWindow(handle, hdc, PwRenderFullContent);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }

            if (!printed || IsBlank(bitmap))
            {
                bitmap.Dispose();
                return null;
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            return null;
        }
    }

    // A PrintWindow result that is a single flat colour across a sparse grid is
    // treated as blank (the empty/black frame some GPU-composited windows
    // return), so the caller can fall back to a screen scrape. A genuinely
    // uniform window reads the same either way, so a false positive is harmless.
    private static bool IsBlank(System.Drawing.Bitmap bitmap)
    {
        var stepX = Math.Max(1, bitmap.Width / BlankSampleSteps);
        var stepY = Math.Max(1, bitmap.Height / BlankSampleSteps);
        var first = bitmap.GetPixel(0, 0);

        for (var y = 0; y < bitmap.Height; y += stepY)
        {
            for (var x = 0; x < bitmap.Width; x += stepX)
            {
                if (bitmap.GetPixel(x, y) != first)
                {
                    return false;
                }
            }
        }

        return true;
    }

    // Downscales past the cap and encodes a captured bitmap into the MCP
    // result shape. Shared by the screen-scrape and PrintWindow paths.
    private static ScreenCaptureResult EncodeBitmap(System.Drawing.Bitmap bitmap, RectBounds region, string? monitorId, int? maxDimension, ImageFormat imageFormat)
    {
        var cap = maxDimension is > 0 ? maxDimension.Value : DefaultMaxDimension;
        var longestSide = Math.Max(bitmap.Width, bitmap.Height);

        using var stream = new MemoryStream();
        if (longestSide > cap)
        {
            var scale = (double)cap / longestSide;
            var scaledWidth = Math.Max(1, (int)Math.Round(bitmap.Width * scale));
            var scaledHeight = Math.Max(1, (int)Math.Round(bitmap.Height * scale));
            using var scaled = new System.Drawing.Bitmap(bitmap, scaledWidth, scaledHeight);
            Save(scaled, stream, imageFormat);
        }
        else
        {
            Save(bitmap, stream, imageFormat);
        }

        var mimeType = imageFormat.Guid == ImageFormat.Jpeg.Guid ? "image/jpeg" : "image/png";
        return new ScreenCaptureResult(
            Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length), mimeType, region, monitorId, DateTimeOffset.UtcNow);
    }

    private static void Save(System.Drawing.Bitmap bitmap, Stream stream, ImageFormat imageFormat)
    {
        if (imageFormat.Guid != ImageFormat.Jpeg.Guid)
        {
            bitmap.Save(stream, imageFormat);
            return;
        }

        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
        bitmap.Save(stream, JpegCodec, parameters);
    }

    internal static ImageFormat ParseFormat(string? format)
    {
        return format?.ToLowerInvariant() switch
        {
            null or "" or "jpeg" or "jpg" => ImageFormat.Jpeg,
            "png" => ImageFormat.Png,
            _ => throw new ArgumentException($"Unsupported image format: '{format}'. Use 'jpeg' or 'png'.")
        };
    }

    public async Task WarmUpAsync()
    {
        using var bitmap = new System.Drawing.Bitmap(1920, 1080);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        using (var font = new System.Drawing.Font("Segoe UI", 20f))
        {
            // One pixel: loads the screen-scrape path without reading content.
            graphics.CopyFromScreen(0, 0, 0, 0, new System.Drawing.Size(1, 1));
            graphics.Clear(System.Drawing.Color.White);
            graphics.DrawString("Windows Commander warm up", font, System.Drawing.Brushes.Black, 40, 40);
        }

        var region = new RectBounds(0, 0, bitmap.Width, bitmap.Height);
        EncodeBitmap(bitmap, region, null, null, ImageFormat.Jpeg);
        await RecognizeAsync(GetOcrEngine(), bitmap, region);
    }

    private static RectBounds ResolveCaptureRegion(string target, long? windowHandle)
    {
        if (target.Equals("full_screen", StringComparison.OrdinalIgnoreCase))
        {
            var bounds = SystemInformation.VirtualScreen;
            return new RectBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        // Per-monitor capture options exist because "full_screen" grabs the
        // whole virtual screen — on multi-monitor setups that can be ~8000px
        // wide, and downscaling it to fit the payload cap renders all text
        // unreadable. Capturing a single monitor keeps the result legible.
        if (target.Equals("primary_screen", StringComparison.OrdinalIgnoreCase))
        {
            var primary = Screen.PrimaryScreen ?? throw new ArgumentException("No primary screen is available.");
            var bounds = primary.Bounds;
            return new RectBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        // The monitor the user is working on, resolved in the same call, so a
        // client does not need a get_pointer_context round trip first.
        if (target.Equals("cursor_screen", StringComparison.OrdinalIgnoreCase))
        {
            if (!NativeMethods.GetCursorPos(out var cursor))
            {
                throw new InvalidOperationException("The cursor position is not available (is the session locked or disconnected?).");
            }

            return OverlayWindows.ToBounds(OverlayWindows.ScreenAt(cursor.X, cursor.Y).Screen.Bounds);
        }

        if (target.StartsWith("screen-", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(target["screen-".Length..], out var screenNumber))
        {
            var screens = Screen.AllScreens;
            if (screenNumber < 1 || screenNumber > screens.Length)
            {
                throw new ArgumentException($"Screen index out of range: '{target}'. Valid range is screen-1 to screen-{screens.Length}.");
            }

            var bounds = screens[screenNumber - 1].Bounds;
            return new RectBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        }

        if (target.Equals("active_window", StringComparison.OrdinalIgnoreCase))
        {
            // The real foreground window — not just the first title-bearing
            // window in z-order. Falls back to full_screen if it cannot be
            // determined.
            var foreground = NativeMethods.GetForegroundWindow();
            if (foreground != IntPtr.Zero && NativeMethods.GetWindowRect(foreground, out var rect))
            {
                return new RectBounds(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            }

            return ResolveCaptureRegion("full_screen", null);
        }

        if (windowHandle is null && long.TryParse(target, out var parsedHandle))
        {
            windowHandle = parsedHandle;
        }

        if (windowHandle is not null)
        {
            if (!NativeMethods.GetWindowRect(new IntPtr(windowHandle.Value), out var rect))
            {
                throw new ArgumentException($"Window handle was not found: {windowHandle}");
            }

            return new RectBounds(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        }

        throw new ArgumentException($"Unsupported capture target: {target}");
    }

    private static bool Intersects(RectBounds left, RectBounds right)
    {
        return left.X < right.X + right.Width
            && left.X + left.Width > right.X
            && left.Y < right.Y + right.Height
            && left.Y + left.Height > right.Y;
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using WindowsCommander.Core.Annotations;
using WindowsCommander.Core.Models;
using WindowsCommander.Core.Services;
using Forms = System.Windows.Forms;

namespace WindowsCommander.Windows.Services;

/// <summary>
/// Draws the agent's on-screen annotations (point_at arrows, mark_area frames,
/// spotlights, underlines) as click-through, topmost, non-activating WPF
/// windows on the shared overlay thread. Each annotation gets one window per
/// monitor it touches, placed in physical pixels and drawn at that monitor's
/// DPI, so it lands exactly on its target on every screen.
/// </summary>
public sealed class AnnotationOverlayService : IAnnotationService
{
    public const int DefaultDurationMs = 8000;
    public const int MaxDurationMs = 3_600_000;
    public const string DefaultColor = "#FF1E90FF";

    private static readonly Duration FadeIn = new(TimeSpan.FromMilliseconds(150));
    private static readonly Duration FadeOut = new(TimeSpan.FromMilliseconds(400));
    private static readonly Duration ClearFade = new(TimeSpan.FromMilliseconds(150));

    private static readonly string[] Styles = { "box", "spotlight", "underline" };

    private readonly IUiAutomationService uiAutomationService;
    private readonly IVisionService visionService;
    private readonly IWindowService windowService;

    private readonly object gate = new();
    private readonly Dictionary<string, ActiveAnnotation> active = new(StringComparer.Ordinal);
    private int nextId;

    public AnnotationOverlayService(IUiAutomationService uiAutomationService, IVisionService visionService, IWindowService windowService)
    {
        this.uiAutomationService = uiAutomationService;
        this.visionService = visionService;
        this.windowService = windowService;
    }

    public async Task<AnnotationResult> PointAtAsync(AnnotationTarget target, string? label, string? color, int? durationMs, CancellationToken cancellationToken)
    {
        var duration = NormalizeDuration(durationMs);
        var (colorText, wpfColor) = ParseColor(color);
        var (rect, match) = await ResolveAsync(target, cancellationToken);

        var monitor = MonitorFor(rect);
        var scale = DpiAwareness.ScaleAt(monitor.CenterX, monitor.CenterY);
        var plan = ArrowGeometry.Plan(rect, monitor.Area, length: 120 * scale, gap: 6 * scale, margin: (string.IsNullOrWhiteSpace(label) ? 16 : 44) * scale);

        var id = NextId();
        var annotation = OverlayThread.Shared.Invoke(() =>
        {
            var window = new AnnotationWindow(monitor.Bounds);
            var s = window.Scale;
            window.DrawArrow(plan, wpfColor, s);
            var labelRects = new List<RectBounds>();
            if (!string.IsNullOrWhiteSpace(label))
            {
                var chip = CreateLabel(label!, wpfColor, s);
                var size = Measure(chip);
                var topLeft = ArrowGeometry.PlaceLabel(plan, size, monitor.Area, 6 * s);
                window.Place(chip, topLeft);
                labelRects.Add(ToBounds(topLeft, size));
            }

            window.ShowFaded();
            return new ActiveAnnotation(id, new[] { (Window)window }, labelRects);
        });

        Register(annotation, duration);
        return new AnnotationResult(
            id, "point_at", "arrow", TargetKindName(target.Kind), rect, monitor.Id, duration, label, colorText,
            new AnnotationArrow(Round(plan.Tail), Round(plan.Head), plan.Direction.ToString()), match);
    }

    public async Task<AnnotationResult> MarkAreaAsync(AnnotationTarget target, string? style, string? label, string? color, int? durationMs, CancellationToken cancellationToken)
    {
        var resolvedStyle = (style ?? "box").Trim().ToLowerInvariant();
        if (!Styles.Contains(resolvedStyle))
        {
            throw new ArgumentException($"Unsupported style '{style}'. Use one of: {string.Join(", ", Styles)}.");
        }

        var duration = NormalizeDuration(durationMs);
        var (colorText, wpfColor) = ParseColor(color);
        var (rect, match) = await ResolveAsync(target, cancellationToken);
        var monitor = MonitorFor(rect);

        var id = NextId();
        var annotation = OverlayThread.Shared.Invoke(() =>
        {
            var windows = new List<Window>();
            var labelRects = new List<RectBounds>();

            // The spotlight dims every monitor, so the area stands out even
            // when the user looks at another screen; box and underline only
            // need the target's monitor.
            var screens = resolvedStyle == "spotlight"
                ? Forms.Screen.AllScreens.Select(screen => OverlayWindows.ToBounds(screen.Bounds)).ToArray()
                : new[] { monitor.Bounds };

            AnnotationWindow? primary = null;
            foreach (var screenBounds in screens)
            {
                var window = new AnnotationWindow(screenBounds);
                if (resolvedStyle == "spotlight")
                {
                    window.DrawSpotlight(rect, window.Scale);
                }

                if (screenBounds == monitor.Bounds)
                {
                    primary = window;
                }

                windows.Add(window);
            }

            primary ??= (AnnotationWindow)windows[0];
            var s = primary.Scale;
            var framed = resolvedStyle switch
            {
                "underline" => primary.DrawUnderline(rect, wpfColor, s),
                _ => primary.DrawFrame(rect, wpfColor, s)
            };

            if (!string.IsNullOrWhiteSpace(label))
            {
                var chip = CreateLabel(label!, wpfColor, s);
                var size = Measure(chip);
                var topLeft = ArrowGeometry.PlaceAreaLabel(framed, size, monitor.Area, 6 * s);
                primary.Place(chip, topLeft);
                labelRects.Add(ToBounds(topLeft, size));
            }

            foreach (var window in windows)
            {
                ((AnnotationWindow)window).ShowFaded();
            }

            return new ActiveAnnotation(id, windows, labelRects);
        });

        Register(annotation, duration);
        return new AnnotationResult(id, "mark_area", resolvedStyle, TargetKindName(target.Kind), rect, monitor.Id, duration, label, colorText, null, match);
    }

    public ClearAnnotationsResult ClearAnnotations(string? id)
    {
        List<ActiveAnnotation> removed;
        int remaining;
        lock (gate)
        {
            removed = id is null
                ? active.Values.ToList()
                : active.TryGetValue(id, out var single) ? new List<ActiveAnnotation> { single } : new List<ActiveAnnotation>();
            foreach (var annotation in removed)
            {
                active.Remove(annotation.Id);
            }

            remaining = active.Count;
        }

        if (removed.Count > 0)
        {
            OverlayThread.Shared.InvokeIfStarted(() =>
            {
                foreach (var annotation in removed)
                {
                    FadeAndClose(annotation, ClearFade);
                }
            });
        }

        return new ClearAnnotationsResult(removed.Select(annotation => annotation.Id).ToArray(), remaining);
    }

    // --- target resolution -------------------------------------------------

    private async Task<(RectBounds Rect, TextMatch? Match)> ResolveAsync(AnnotationTarget target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (target.Kind)
        {
            case AnnotationTargetKind.Point:
                if (!Forms.Screen.AllScreens.Any(screen => screen.Bounds.Contains(target.X, target.Y)))
                {
                    throw new ArgumentException($"Point ({target.X}, {target.Y}) is not on any screen. Nothing was drawn.");
                }

                return (new RectBounds(target.X, target.Y, 1, 1), null);

            case AnnotationTargetKind.Rect:
                var rect = target.Rect!;
                if (!Forms.Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(new System.Drawing.Rectangle(rect.X, rect.Y, rect.Width, rect.Height))))
                {
                    throw new ArgumentException($"rect ({rect.X}, {rect.Y}, {rect.Width}x{rect.Height}) is not on any screen. Nothing was drawn.");
                }

                return (rect, null);

            case AnnotationTargetKind.Element:
                var element = uiAutomationService.GetUiElement(target.ElementRef!);
                if (element.Bounds.Width <= 0 || element.Bounds.Height <= 0)
                {
                    throw new ArgumentException($"UI element '{element.Name}' ({element.ControlType}) has no on-screen bounds; it may be collapsed or hidden. Nothing was drawn.");
                }

                if (element.IsOffscreen)
                {
                    throw new ArgumentException($"UI element '{element.Name}' ({element.ControlType}) is off-screen (scrolled out of view or in a minimized window). Nothing was drawn.");
                }

                return (element.Bounds, null);

            case AnnotationTargetKind.Text:
                var windowHandle = target.WindowHandle ?? (target.WindowTitle is null ? null : FindWindowByTitle(target.WindowTitle));
                var located = await visionService.LocateTextAsync(target.Text!, windowHandle, CurrentLabelRects());
                if (located.Match is null)
                {
                    var scope = windowHandle is null ? "on any screen" : $"in window {windowHandle}";
                    throw new ArgumentException($"Text '{target.Text}' was not found {scope} (OCR read {located.LinesRead} lines). Nothing was drawn.");
                }

                return (located.Match.Bounds, located.Match);

            default:
                throw new ArgumentException($"Unsupported target kind: {target.Kind}");
        }
    }

    private long FindWindowByTitle(string title)
    {
        // EnumWindows runs in Z order, so the first visible, non-minimized
        // match is the one the user most likely sees.
        var window = windowService.FindWindows(title, null, null, null, visibleOnly: true)
            .FirstOrDefault(candidate => !candidate.IsMinimized && candidate.BoundingRect.Width > 0 && candidate.BoundingRect.Height > 0);
        return window?.HWND ?? throw new ArgumentException($"No visible window title contains '{title}'. Nothing was drawn.");
    }

    // Labels of annotations already on screen, so a text search does not
    // point at our own label ("Click Save") instead of the real "Save".
    private IReadOnlyList<RectBounds> CurrentLabelRects()
    {
        lock (gate)
        {
            return active.Values.SelectMany(annotation => annotation.LabelRects).ToArray();
        }
    }

    // --- lifecycle ------------------------------------------------------------

    private string NextId()
    {
        return $"ann-{Interlocked.Increment(ref nextId)}";
    }

    private void Register(ActiveAnnotation annotation, int durationMs)
    {
        lock (gate)
        {
            active[annotation.Id] = annotation;
        }

        if (durationMs <= 0)
        {
            return;
        }

        OverlayThread.Shared.Invoke(() =>
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(durationMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                bool removed;
                lock (gate)
                {
                    removed = active.Remove(annotation.Id);
                }

                if (removed)
                {
                    FadeAndClose(annotation, FadeOut);
                }
            };
            annotation.Timer = timer;
            timer.Start();
        });
    }

    // Runs on the overlay thread.
    private static void FadeAndClose(ActiveAnnotation annotation, Duration fade)
    {
        annotation.Timer?.Stop();
        foreach (var window in annotation.Windows)
        {
            var animation = new DoubleAnimation { To = 0, Duration = fade };
            animation.Completed += (_, _) => window.Close();
            window.BeginAnimation(UIElement.OpacityProperty, animation);
        }
    }

    public static int NormalizeDuration(int? durationMs)
    {
        if (durationMs is < 0)
        {
            throw new ArgumentException("duration_ms must be 0 (until cleared) or a positive number of milliseconds.");
        }

        return Math.Min(durationMs ?? DefaultDurationMs, MaxDurationMs);
    }

    private static (string Text, System.Windows.Media.Color Color) ParseColor(string? color)
    {
        var text = string.IsNullOrWhiteSpace(color) ? DefaultColor : color.Trim();
        try
        {
            return (text, (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(text));
        }
        catch (FormatException)
        {
            throw new ArgumentException($"Unsupported color '{color}'. Use a name (e.g. 'Red') or '#RRGGBB' / '#AARRGGBB'.");
        }
    }

    private static string TargetKindName(AnnotationTargetKind kind)
    {
        return kind.ToString().ToLowerInvariant();
    }

    private static MonitorInfo MonitorFor(RectBounds rect)
    {
        var centerX = rect.X + rect.Width / 2;
        var centerY = rect.Y + rect.Height / 2;
        var (screen, index) = OverlayWindows.ScreenAt(centerX, centerY);
        var bounds = OverlayWindows.ToBounds(screen.Bounds);
        var work = OverlayWindows.ToBounds(screen.WorkingArea);

        // Keep arrows and labels off the taskbar, unless the target is on it.
        var area = screen.WorkingArea.Contains(centerX, centerY) ? work : bounds;
        return new MonitorInfo($"screen-{index + 1}", bounds, area, centerX, centerY);
    }

    // --- drawing helpers (overlay thread) ------------------------------------

    private static Border CreateLabel(string text, System.Windows.Media.Color color, double scale)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(5 * scale),
            Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(160, 0, 0, 0)),
            BorderThickness = new Thickness(1 * scale),
            Padding = new Thickness(9 * scale, 4 * scale, 9 * scale, 5 * scale),
            Effect = new DropShadowEffect { ShadowDepth = 2 * scale, BlurRadius = 8 * scale, Opacity = 0.55, Color = Colors.Black },
            Child = new TextBlock
            {
                Text = text,
                FontSize = 15 * scale,
                FontWeight = FontWeights.SemiBold,
                Foreground = IsLight(color) ? System.Windows.Media.Brushes.Black : System.Windows.Media.Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 420 * scale
            }
        };
    }

    private static SizeD Measure(FrameworkElement element)
    {
        element.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        return new SizeD(element.DesiredSize.Width, element.DesiredSize.Height);
    }

    private static bool IsLight(System.Windows.Media.Color color)
    {
        return (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) > 160;
    }

    private static RectBounds ToBounds(PointD topLeft, SizeD size)
    {
        return new RectBounds((int)Math.Round(topLeft.X), (int)Math.Round(topLeft.Y), (int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
    }

    private static PointD Round(PointD point)
    {
        return new PointD(Math.Round(point.X), Math.Round(point.Y));
    }

    private sealed record MonitorInfo(string Id, RectBounds Bounds, RectBounds Area, int CenterX, int CenterY);

    private sealed class ActiveAnnotation
    {
        public ActiveAnnotation(string id, IReadOnlyList<Window> windows, IReadOnlyList<RectBounds> labelRects)
        {
            Id = id;
            Windows = windows;
            LabelRects = labelRects;
        }

        public string Id { get; }

        public IReadOnlyList<Window> Windows { get; }

        public IReadOnlyList<RectBounds> LabelRects { get; }

        public DispatcherTimer? Timer { get; set; }
    }

    /// <summary>
    /// One click-through overlay window covering one monitor. Its canvas is
    /// scaled so one canvas unit is one physical pixel, and every Draw/Place
    /// call takes virtual-screen pixel coordinates.
    /// </summary>
    private sealed class AnnotationWindow : Window
    {
        private readonly Canvas canvas;
        private readonly RectBounds monitor;

        public AnnotationWindow(RectBounds monitor)
        {
            this.monitor = monitor;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            Title = "windows-commander annotation";

            canvas = new Canvas { Width = monitor.Width, Height = monitor.Height, IsHitTestVisible = false };
            Content = canvas;

            OverlayWindows.MakeClickThrough(this);
            OverlayWindows.PlacePhysical(this, monitor);

            // Draw in physical pixels: undo the DPI scale WPF applies to this
            // monitor, so canvas unit == screen pixel.
            Scale = OverlayWindows.ScaleOf(this);
            canvas.LayoutTransform = new ScaleTransform(1 / Scale, 1 / Scale);
        }

        // DPI scale of the monitor this window is on (1.0 = 100%).
        public double Scale { get; }

        public void ShowFaded()
        {
            Opacity = 0;
            Show();
            OverlayWindows.PlacePhysical(this, monitor);
            BeginAnimation(OpacityProperty, new DoubleAnimation { From = 0, To = 1, Duration = FadeIn });
        }

        public void Place(FrameworkElement element, PointD screenTopLeft)
        {
            Canvas.SetLeft(element, screenTopLeft.X - monitor.X);
            Canvas.SetTop(element, screenTopLeft.Y - monitor.Y);
            canvas.Children.Add(element);
        }

        public void DrawArrow(ArrowPlan plan, System.Windows.Media.Color color, double s)
        {
            var tail = Local(plan.Tail);
            var head = Local(plan.Head);
            var dx = head.X - tail.X;
            var dy = head.Y - tail.Y;
            var length = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            var ux = dx / length;
            var uy = dy / length;

            var headLength = Math.Min(26 * s, length * 0.6);
            var halfWidth = 13 * s;
            var baseX = head.X - ux * headLength;
            var baseY = head.Y - uy * headLength;
            var nx = -uy;
            var ny = ux;

            var group = new Canvas { IsHitTestVisible = false };
            var outline = new SolidColorBrush(System.Windows.Media.Color.FromArgb(170, 0, 0, 0));
            var fill = new SolidColorBrush(color);

            // A dark outline first, then the coloured arrow on top: readable
            // on light and dark backgrounds alike.
            group.Children.Add(Shaft(tail, baseX, baseY, ux, uy, outline, 10 * s));
            group.Children.Add(Head(head, baseX, baseY, nx, ny, halfWidth, outline, null, 3.5 * s));
            group.Children.Add(Shaft(tail, baseX, baseY, ux, uy, fill, 6 * s));
            group.Children.Add(Head(head, baseX, baseY, nx, ny, halfWidth, null, fill, 0));

            // A short nudge away from and back to the target draws the eye,
            // then the arrow rests with its tip on the target.
            var nudge = new TranslateTransform();
            group.RenderTransform = nudge;
            var cycle = new Duration(TimeSpan.FromMilliseconds(450));
            var behavior = new RepeatBehavior(3);
            nudge.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation { From = 0, To = -ux * 10 * s, Duration = cycle, AutoReverse = true, RepeatBehavior = behavior });
            nudge.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation { From = 0, To = -uy * 10 * s, Duration = cycle, AutoReverse = true, RepeatBehavior = behavior });

            canvas.Children.Add(group);
        }

        // Rounded frame just outside the target. Returns the framed rectangle
        // in virtual-screen pixels (for label placement).
        public RectBounds DrawFrame(RectBounds target, System.Windows.Media.Color color, double s)
        {
            var stroke = 3 * s;
            var pad = 3 * s + stroke;
            var framed = Inflate(target, pad);
            AddRect(Inflate(target, pad + 1.5 * s), stroke: new SolidColorBrush(System.Windows.Media.Color.FromArgb(150, 0, 0, 0)), thickness: stroke + 3 * s, radius: 7 * s);
            AddRect(framed, stroke: new SolidColorBrush(color), thickness: stroke, radius: 6 * s);
            return framed;
        }

        public RectBounds DrawUnderline(RectBounds target, System.Windows.Media.Color color, double s)
        {
            var thickness = 4 * s;
            var top = target.Bottom + 3 * s;
            var line = new RectBounds(target.X, (int)Math.Round(top), target.Width, (int)Math.Ceiling(thickness));
            AddFilled(Inflate(line, 1.5 * s), new SolidColorBrush(System.Windows.Media.Color.FromArgb(150, 0, 0, 0)), 3 * s);
            AddFilled(line, new SolidColorBrush(color), 2 * s);
            return new RectBounds(target.X, target.Y, target.Width, line.Bottom - target.Y);
        }

        // Dims this monitor except for the hole around the target.
        public void DrawSpotlight(RectBounds target, double s)
        {
            var whole = new RectangleGeometry(new Rect(0, 0, monitor.Width, monitor.Height));
            var hole = Inflate(target, 6 * s);
            var holeGeometry = new RectangleGeometry(new Rect(hole.X - monitor.X, hole.Y - monitor.Y, hole.Width, hole.Height), 8 * s, 8 * s);
            canvas.Children.Add(new Path
            {
                Data = new CombinedGeometry(GeometryCombineMode.Exclude, whole, holeGeometry),
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, 0, 0, 0)),
                IsHitTestVisible = false
            });
        }

        private void AddRect(RectBounds rect, System.Windows.Media.Brush stroke, double thickness, double radius)
        {
            var shape = new System.Windows.Shapes.Rectangle
            {
                Width = rect.Width,
                Height = rect.Height,
                Stroke = stroke,
                StrokeThickness = thickness,
                RadiusX = radius,
                RadiusY = radius,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(shape, rect.X - monitor.X);
            Canvas.SetTop(shape, rect.Y - monitor.Y);
            canvas.Children.Add(shape);
        }

        private void AddFilled(RectBounds rect, System.Windows.Media.Brush fill, double radius)
        {
            var shape = new System.Windows.Shapes.Rectangle
            {
                Width = rect.Width,
                Height = rect.Height,
                Fill = fill,
                RadiusX = radius,
                RadiusY = radius,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(shape, rect.X - monitor.X);
            Canvas.SetTop(shape, rect.Y - monitor.Y);
            canvas.Children.Add(shape);
        }

        private System.Windows.Point Local(PointD point)
        {
            return new System.Windows.Point(point.X - monitor.X, point.Y - monitor.Y);
        }

        private static Line Shaft(System.Windows.Point tail, double baseX, double baseY, double ux, double uy, System.Windows.Media.Brush brush, double thickness)
        {
            // Run the shaft slightly into the head so no seam shows.
            return new Line
            {
                X1 = tail.X,
                Y1 = tail.Y,
                X2 = baseX + ux * 2,
                Y2 = baseY + uy * 2,
                Stroke = brush,
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Flat,
                IsHitTestVisible = false
            };
        }

        private static Polygon Head(System.Windows.Point tip, double baseX, double baseY, double nx, double ny, double halfWidth, System.Windows.Media.Brush? stroke, System.Windows.Media.Brush? fill, double strokeThickness)
        {
            return new Polygon
            {
                Points = new PointCollection
                {
                    tip,
                    new System.Windows.Point(baseX + nx * halfWidth, baseY + ny * halfWidth),
                    new System.Windows.Point(baseX - nx * halfWidth, baseY - ny * halfWidth)
                },
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = strokeThickness,
                StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false
            };
        }

        private static RectBounds Inflate(RectBounds rect, double by)
        {
            var pad = (int)Math.Round(by);
            return new RectBounds(rect.X - pad, rect.Y - pad, rect.Width + 2 * pad, rect.Height + 2 * pad);
        }
    }
}

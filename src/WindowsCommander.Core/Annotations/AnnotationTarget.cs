using WindowsCommander.Core.Models;

namespace WindowsCommander.Core.Annotations;

// What an annotation points at or frames. Exactly one kind per call.
public enum AnnotationTargetKind
{
    Point,
    Rect,
    Element,
    Text
}

/// <summary>
/// The validated target of an annotation tool call (point_at, mark_area,
/// highlight_element). <see cref="Create"/> turns the raw, all-optional tool
/// arguments into exactly one target kind, or throws an
/// <see cref="ArgumentException"/> that names the problem, so a malformed call
/// is rejected before anything is resolved or drawn.
/// </summary>
public sealed record AnnotationTarget(
    AnnotationTargetKind Kind,
    int X = 0,
    int Y = 0,
    RectBounds? Rect = null,
    string? ElementRef = null,
    string? Text = null,
    long? WindowHandle = null,
    string? WindowTitle = null)
{
    public static AnnotationTarget Create(
        int? x,
        int? y,
        RectBounds? rect,
        string? elementRef,
        string? text,
        long? windowHandle,
        string? windowTitle,
        params AnnotationTargetKind[] allowed)
    {
        if (x.HasValue != y.HasValue)
        {
            throw new ArgumentException("x and y must be given together.");
        }

        if (elementRef is not null && string.IsNullOrWhiteSpace(elementRef))
        {
            throw new ArgumentException("element must not be empty.");
        }

        if (text is not null && string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("text must not be empty.");
        }

        var given = new List<AnnotationTargetKind>();
        if (x.HasValue)
        {
            given.Add(AnnotationTargetKind.Point);
        }

        if (rect is not null)
        {
            given.Add(AnnotationTargetKind.Rect);
        }

        if (elementRef is not null)
        {
            given.Add(AnnotationTargetKind.Element);
        }

        if (text is not null)
        {
            given.Add(AnnotationTargetKind.Text);
        }

        var allowedNames = string.Join(", ", allowed.Select(ArgumentNameOf));
        if (given.Count == 0)
        {
            throw new ArgumentException($"No target given. Pass exactly one of: {allowedNames}.");
        }

        if (given.Count > 1)
        {
            throw new ArgumentException($"More than one target given ({string.Join(", ", given.Select(ArgumentNameOf))}). Pass exactly one of: {allowedNames}.");
        }

        var kind = given[0];
        if (!allowed.Contains(kind))
        {
            throw new ArgumentException($"Target '{ArgumentNameOf(kind)}' is not supported by this tool. Pass exactly one of: {allowedNames}.");
        }

        if ((windowHandle is not null || windowTitle is not null) && kind != AnnotationTargetKind.Text)
        {
            throw new ArgumentException("window / window_title only scope a text target.");
        }

        if (windowHandle is not null && windowTitle is not null)
        {
            throw new ArgumentException("Pass window or window_title, not both.");
        }

        if (rect is not null && (rect.Width <= 0 || rect.Height <= 0))
        {
            throw new ArgumentException("rect width and height must be greater than zero.");
        }

        return new AnnotationTarget(kind, x ?? 0, y ?? 0, rect, elementRef, text?.Trim(), windowHandle, windowTitle);
    }

    // The tool argument name(s) a target kind comes from, for error messages.
    public static string ArgumentNameOf(AnnotationTargetKind kind)
    {
        return kind switch
        {
            AnnotationTargetKind.Point => "x/y",
            AnnotationTargetKind.Rect => "rect",
            AnnotationTargetKind.Element => "element",
            AnnotationTargetKind.Text => "text",
            _ => kind.ToString()
        };
    }
}

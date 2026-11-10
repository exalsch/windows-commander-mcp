using System.Text.Json.Serialization;
using WindowsCommander.Core.Annotations;

namespace WindowsCommander.Core.Models;

// The arrow drawn by point_at: tail and tip in virtual-screen pixels and the
// side it comes from (e.g. "FromLowerRight").
public sealed record AnnotationArrow(PointD From, PointD To, string Direction);

/// <summary>
/// Result of point_at / mark_area / highlight_element. <see cref="Rect"/> is
/// the resolved virtual-screen rectangle of the target the annotation was
/// drawn at (a point target reports a 1x1 rectangle at the point).
/// </summary>
public sealed record AnnotationResult(
    string Id,
    string Kind,
    string Style,
    string TargetKind,
    RectBounds Rect,
    string MonitorId,
    int DurationMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Color,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AnnotationArrow? Arrow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TextMatch? TextMatch);

// Result of clear_annotations: the ids that were removed and how many remain.
// Clearing an id that already expired removes nothing and is not an error.
public sealed record ClearAnnotationsResult(IReadOnlyList<string> Cleared, int Remaining);

// Result of locating a text target with OCR: the match (null when none was
// good enough), how many lines OCR read, and the regions searched.
public sealed record TextLocateResult(TextMatch? Match, int LinesRead, IReadOnlyList<RectBounds> Regions);

using WindowsCommander.Core.Models;

namespace WindowsCommander.Core.Annotations;

// Where the arrow's tail sits relative to its target ("from the lower right"
// means the arrow starts below-right of the target and points up-left at it).
public enum ArrowDirection
{
    FromLowerRight,
    FromLowerLeft,
    FromUpperRight,
    FromUpperLeft,
    FromRight,
    FromLeft,
    FromBelow,
    FromAbove
}

public readonly record struct PointD(double X, double Y);

public readonly record struct SizeD(double Width, double Height);

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;

    public bool Contains(PointD point) => point.X >= X && point.X <= Right && point.Y >= Y && point.Y <= Bottom;

    public bool Intersects(RectD other) => X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;

    public static RectD From(RectBounds bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
}

// The planned arrow: the tail (where the label sits) and the head (the tip,
// touching the target), in the same coordinate space as the inputs.
public sealed record ArrowPlan(ArrowDirection Direction, PointD Tail, PointD Head);

/// <summary>
/// Pure geometry for point_at: picks the direction an arrow comes from so it
/// never covers its target, stays on the target's monitor, and leaves room for
/// a label at its tail. All values are virtual-screen pixels.
/// </summary>
public static class ArrowGeometry
{
    // Shortest arrow drawn when the target sits in a corner with no room for
    // the full length.
    private const double MinimumLength = 24;

    // Wide targets (a text line, a toolbar) read better with an arrow pointing
    // at their middle from below/above than at a far corner.
    private static readonly ArrowDirection[] WidePreference =
    {
        ArrowDirection.FromBelow, ArrowDirection.FromAbove,
        ArrowDirection.FromLowerRight, ArrowDirection.FromLowerLeft,
        ArrowDirection.FromUpperRight, ArrowDirection.FromUpperLeft,
        ArrowDirection.FromRight, ArrowDirection.FromLeft
    };

    // Compact targets (a button, a point) read best with a diagonal arrow,
    // the classic "look here" pointer.
    private static readonly ArrowDirection[] CompactPreference =
    {
        ArrowDirection.FromLowerRight, ArrowDirection.FromLowerLeft,
        ArrowDirection.FromUpperRight, ArrowDirection.FromUpperLeft,
        ArrowDirection.FromRight, ArrowDirection.FromLeft,
        ArrowDirection.FromBelow, ArrowDirection.FromAbove
    };

    /// <summary>
    /// Plans an arrow at <paramref name="target"/> inside <paramref name="area"/>
    /// (normally the work area of the target's monitor).
    /// </summary>
    /// <param name="length">Preferred arrow length.</param>
    /// <param name="gap">Space left between the arrow tip and a rectangle target.</param>
    /// <param name="margin">Room the tail needs from the area edge (for the label).</param>
    public static ArrowPlan Plan(RectBounds target, RectBounds area, double length, double gap, double margin)
    {
        var isPoint = target.Width <= 1 && target.Height <= 1;
        var preference = !isPoint && target.Width >= 4 * target.Height ? WidePreference : CompactPreference;
        var inner = new RectD(area.X + margin, area.Y + margin, Math.Max(0, area.Width - 2 * margin), Math.Max(0, area.Height - 2 * margin));

        // First preferred direction whose tail fits with full margin wins.
        foreach (var direction in preference)
        {
            var candidate = Build(direction, target, isPoint, length, gap);
            if (inner.Contains(candidate.Tail))
            {
                return candidate;
            }
        }

        // Cramped: take the direction with the most clearance, then shorten the
        // arrow until its tail is at least inside the area.
        var outer = RectD.From(area);
        var best = preference
            .Select(direction => Build(direction, target, isPoint, length, gap))
            .OrderByDescending(plan => Clearance(plan.Tail, outer))
            .First();

        var shortened = length;
        while (!outer.Contains(best.Tail) && shortened > MinimumLength)
        {
            shortened = Math.Max(MinimumLength, shortened * 0.8);
            best = Build(best.Direction, target, isPoint, shortened, gap);
        }

        return best with { Tail = Clamp(best.Tail, outer) };
    }

    /// <summary>
    /// Top-left corner for a label of <paramref name="label"/> size at the tail
    /// of <paramref name="plan"/>, extending away from the target and clamped
    /// inside <paramref name="area"/>.
    /// </summary>
    public static PointD PlaceLabel(ArrowPlan plan, SizeD label, RectBounds area, double gap)
    {
        var (dx, dy) = Vector(plan.Direction);
        var tail = plan.Tail;

        // Horizontal: extend the label away from the target along x; centred
        // when the arrow is vertical.
        var x = dx > 0 ? tail.X + gap
            : dx < 0 ? tail.X - gap - label.Width
            : tail.X - label.Width / 2;
        var y = dy > 0 ? tail.Y + gap
            : dy < 0 ? tail.Y - gap - label.Height
            : tail.Y - label.Height / 2;

        return ClampRect(new PointD(x, y), label, RectD.From(area));
    }

    /// <summary>
    /// Top-left corner for a label of a framed area (mark_area): above the
    /// area's left edge when there is room, otherwise below, otherwise inside
    /// its top-left corner; always clamped inside <paramref name="area"/>.
    /// </summary>
    public static PointD PlaceAreaLabel(RectBounds framed, SizeD label, RectBounds area, double gap)
    {
        var bounds = RectD.From(area);
        double y;
        if (framed.Y - gap - label.Height >= bounds.Y)
        {
            y = framed.Y - gap - label.Height;
        }
        else if (framed.Bottom + gap + label.Height <= bounds.Bottom)
        {
            y = framed.Bottom + gap;
        }
        else
        {
            y = framed.Y + gap;
        }

        return ClampRect(new PointD(framed.X, y), label, bounds);
    }

    // Unit-ish direction from the target towards the tail.
    public static (double Dx, double Dy) Vector(ArrowDirection direction)
    {
        const double diagonal = 0.70710678118654752;
        return direction switch
        {
            ArrowDirection.FromLowerRight => (diagonal, diagonal),
            ArrowDirection.FromLowerLeft => (-diagonal, diagonal),
            ArrowDirection.FromUpperRight => (diagonal, -diagonal),
            ArrowDirection.FromUpperLeft => (-diagonal, -diagonal),
            ArrowDirection.FromRight => (1, 0),
            ArrowDirection.FromLeft => (-1, 0),
            ArrowDirection.FromBelow => (0, 1),
            ArrowDirection.FromAbove => (0, -1),
            _ => (1, 1)
        };
    }

    private static ArrowPlan Build(ArrowDirection direction, RectBounds target, bool isPoint, double length, double gap)
    {
        var (dx, dy) = Vector(direction);
        PointD head;
        if (isPoint)
        {
            // A point target: the tip touches the point itself.
            head = new PointD(target.X, target.Y);
        }
        else
        {
            // The tip sits just outside the edge or corner that faces the
            // tail, so the arrow never overlaps the target.
            var anchorX = dx > 0 ? target.Right : dx < 0 ? target.X : target.X + target.Width / 2.0;
            var anchorY = dy > 0 ? target.Bottom : dy < 0 ? target.Y : target.Y + target.Height / 2.0;
            head = new PointD(anchorX + dx * gap, anchorY + dy * gap);
        }

        var tail = new PointD(head.X + dx * length, head.Y + dy * length);
        return new ArrowPlan(direction, tail, head);
    }

    // Distance from a point to the nearest edge of a rectangle; negative when
    // the point lies outside it.
    private static double Clearance(PointD point, RectD area)
    {
        return Math.Min(
            Math.Min(point.X - area.X, area.Right - point.X),
            Math.Min(point.Y - area.Y, area.Bottom - point.Y));
    }

    private static PointD Clamp(PointD point, RectD area)
    {
        return new PointD(Math.Clamp(point.X, area.X, area.Right), Math.Clamp(point.Y, area.Y, area.Bottom));
    }

    private static PointD ClampRect(PointD topLeft, SizeD size, RectD area)
    {
        var x = Math.Clamp(topLeft.X, area.X, Math.Max(area.X, area.Right - size.Width));
        var y = Math.Clamp(topLeft.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height));
        return new PointD(x, y);
    }
}

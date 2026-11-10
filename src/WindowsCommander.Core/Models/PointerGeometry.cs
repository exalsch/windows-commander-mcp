namespace WindowsCommander.Core.Models;

/// <summary>
/// Pure geometry of the get_pointer_context image crop.
/// </summary>
public static class PointerGeometry
{
    public const int DefaultRadius = 200;
    public const int MinRadius = 16;
    public const int MaxRadius = 500;

    public static int ClampRadius(int? radius)
    {
        return Math.Clamp(radius ?? DefaultRadius, MinRadius, MaxRadius);
    }

    /// <summary>
    /// The square of <paramref name="radius"/> around (x, y), clipped to the
    /// virtual screen, so a cursor near a screen edge still yields a valid
    /// (smaller) crop that contains the cursor. Null when the point is off
    /// the virtual screen entirely.
    /// </summary>
    public static RectBounds? CropRegion(int x, int y, int radius, RectBounds virtualScreen)
    {
        var left = Math.Max(x - radius, virtualScreen.X);
        var top = Math.Max(y - radius, virtualScreen.Y);
        var right = Math.Min(x + radius, virtualScreen.Right);
        var bottom = Math.Min(y + radius, virtualScreen.Bottom);
        return right > left && bottom > top ? new RectBounds(left, top, right - left, bottom - top) : null;
    }
}

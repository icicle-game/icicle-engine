namespace Icicle.UI;

/// <summary>
/// Scroll container interpolation state moving from <c>(FromX, FromY)</c> to <c>(ToX, ToY)</c>
/// with exponential damping covering 95% of the distance in <c>T95</c> ms after <c>T0</c>.
/// </summary>
public readonly record struct UiScrollState(
    double FromX,
    double FromY,
    double ToX,
    double ToY,
    double T0,
    double T95);

/// <summary>Overlay scrollbar thumb rectangle and travel distance along its track.</summary>
public readonly record struct ScrollThumbGeometry(LayoutRect Rect, double Travel);

/// <summary>Overlay scrollbar dimensions in logical pixels and linger time in ms.</summary>
public static class ScrollbarMetrics
{
    public const double Hit = 8.0;
    public const double Thumb = 4.0;
    public const double HoverThumb = 6.0;
    public const double Inset = 2.0;
    public const double MinThumb = 20.0;
    public const double Linger = 1000.0;
}

/// <summary>Closed-form smooth scrolling and overlay scrollbar geometry helpers.</summary>
public static class UiScroll
{
    /// <summary>Evaluates the scroll position at <paramref name="now"/> ms independent of frame rate.</summary>
    public static (double X, double Y) ScrollAt(UiScrollState? state, double now)
    {
        if (state is not { } s)
        {
            return (0.0, 0.0);
        }
        if (s.T95 <= 0.0)
        {
            return (s.ToX, s.ToY);
        }
        var k = Math.Exp(-3.0 * Math.Max(0.0, now - s.T0) / s.T95);
        var x = s.ToX + (s.FromX - s.ToX) * k;
        var y = s.ToY + (s.FromY - s.ToY) * k;
        return Math.Abs(x - s.ToX) < 0.01 && Math.Abs(y - s.ToY) < 0.01 ? (s.ToX, s.ToY) : (x, y);
    }

    /// <summary>Maximum scroll offset on each axis; 0 on non-scrolling axes.</summary>
    public static (double X, double Y) ScrollRange(ComputedLayout box)
    {
        ArgumentNullException.ThrowIfNull(box);
        var style = box.Node.Style;
        if (style?.Overflow != OverflowMode.Scroll)
        {
            return (0.0, 0.0);
        }
        var axis = style.ScrollAxis ?? ScrollAxis.Y;
        return (
            axis == ScrollAxis.Y ? 0.0 : Math.Max(0.0, box.ScrollWidth - box.Width),
            axis == ScrollAxis.X ? 0.0 : Math.Max(0.0, box.ScrollHeight - box.Height));
    }

    /// <summary>
    /// Computes the thumb rect and travel along <paramref name="axis"/> (0 = X, 1 = Y) at <paramref name="pos"/>,
    /// returning <see langword="null"/> when the box does not scroll along that axis.
    /// </summary>
    public static ScrollThumbGeometry? ScrollThumb(ComputedLayout box, int axis, double pos, double width)
    {
        ValidateAxis(axis);
        var (rx, ry) = ScrollRange(box);
        var own = axis == 1 ? ry : rx;
        if (own <= 0.0)
        {
            return null;
        }
        var other = axis == 1 ? rx : ry;
        var corner = other > 0.0 ? ScrollbarMetrics.Hit : 0.0;
        var view = axis == 1 ? box.Height : box.Width;
        var content = axis == 1 ? box.ScrollHeight : box.ScrollWidth;
        var track = Math.Max(0.0, view - 2.0 * ScrollbarMetrics.Inset - corner);
        var length = Math.Min(track, Math.Max(ScrollbarMetrics.MinThumb, track * view / content));
        var travel = track - length;
        var along = (axis == 1 ? box.Y : box.X) + ScrollbarMetrics.Inset + travel * pos / own;
        var across = (axis == 1 ? box.X + box.Width : box.Y + box.Height) - (ScrollbarMetrics.Hit + width) * 0.5;
        var rect = axis == 1
            ? new LayoutRect(across, along, width, length)
            : new LayoutRect(along, across, length, width);
        return new ScrollThumbGeometry(rect, travel);
    }

    /// <summary>Whether <c>(x, y)</c> lies in the scrollbar pointer strip along <paramref name="axis"/> (0 = X, 1 = Y).</summary>
    public static bool OnScrollbar(ComputedLayout box, int axis, double x, double y)
    {
        ValidateAxis(axis);
        var (rx, ry) = ScrollRange(box);
        if ((axis == 1 ? ry : rx) <= 0.0)
        {
            return false;
        }
        var inBox = x >= box.X && x < box.X + box.Width && y >= box.Y && y < box.Y + box.Height;
        return inBox && (axis == 1
            ? x >= box.X + box.Width - ScrollbarMetrics.Hit
            : y >= box.Y + box.Height - ScrollbarMetrics.Hit);
    }

    /// <summary>Clamps <c>(x, y)</c> into the box's valid scroll range.</summary>
    public static (double X, double Y) ClampScroll(ComputedLayout box, double x, double y)
    {
        var (mx, my) = ScrollRange(box);
        return (Math.Clamp(x, 0.0, mx), Math.Clamp(y, 0.0, my));
    }

    private static void ValidateAxis(int axis)
    {
        if (axis is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(axis), axis, "Axis must be 0 (X) or 1 (Y).");
        }
    }
}

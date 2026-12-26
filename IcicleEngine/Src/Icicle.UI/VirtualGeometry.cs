namespace Icicle.UI;

/// <summary>
/// Where the items of a virtual list or grid are in a box with this much room, built or not: how many share a row,
/// which rows are near a scroll position, where a key leads and what brings an item into view.
/// </summary>
internal readonly record struct VirtualGeometry(UiVirtual Items, double Width, double Height)
{
    private bool IsGrid => Items.CellWidth.HasValue;
    private double Gap => IsGrid ? Items.Gap ?? 0.0 : 0.0;

    /// <summary>From the left edge of one column to the next.</summary>
    public double ColumnPitch => (Items.CellWidth ?? 0.0) + Gap;

    /// <summary>From the top of one row to the next.</summary>
    public double RowPitch => Math.Max(1e-6, Items.RowHeight + Gap);

    public int Columns => IsGrid ? Math.Max(1, (int)Math.Floor((Width + Gap) / ColumnPitch)) : 1;

    private int Rows => (int)Math.Ceiling((double)Items.Count / Columns);

    /// <summary>The size of all items together; a list is as wide as its box.</summary>
    public (double Width, double Height) Extent =>
        (IsGrid ? Columns * ColumnPitch - Gap : 0.0, Math.Max(0.0, Rows * RowPitch - Gap));

    /// <summary>The rows to build at this scroll position, or at the last one there is when the items end before it.</summary>
    public (int First, int End) RowsAt(double scroll)
    {
        scroll = Math.Min(scroll, Math.Max(0.0, Extent.Height - Height));
        var overscan = Items.Overscan ?? (IsGrid ? 2 : 6);
        return (
            Math.Max(0, (int)Math.Floor(scroll / RowPitch) - overscan),
            Math.Min(Rows, (int)Math.Ceiling((scroll + Height) / RowPitch) + overscan));
    }

    /// <summary>
    /// The item an arrow, Home, End or a paging key leads to from <paramref name="from"/>, <see langword="null"/> when
    /// no item has the focus yet. Answers <see langword="null"/> for a key that leads nowhere.
    /// </summary>
    public int? Step(string key, int? from)
    {
        var last = Items.Count - 1;
        var page = Math.Max(1, (int)Math.Floor(Height / RowPitch) - 1) * Columns;
        int? by = key switch
        {
            "Home" => -last,
            "End" => last,
            "PageUp" => -page,
            "PageDown" => page,
            "ArrowUp" => -Columns,
            "ArrowDown" => Columns,
            "ArrowLeft" when IsGrid => -1,
            "ArrowRight" when IsGrid => 1,
            _ => null,
        };
        if (by is null || last < 0) return null;
        return from is { } at ? Math.Clamp(at + by.Value, 0, last) : key == "End" ? last : 0;
    }

    /// <summary>The scroll position that shows item <paramref name="index"/>: this one while all of it is in view.</summary>
    public double Reveal(int index, double scroll, UiScrollAlign align)
    {
        var top = index / Columns * RowPitch;
        var bottom = top + Items.RowHeight;
        if (top >= scroll && bottom <= scroll + Height) return scroll;
        if (align == UiScrollAlign.Center) return (top + bottom - Height) / 2.0;
        return top < scroll ? top : bottom - Height;
    }
}

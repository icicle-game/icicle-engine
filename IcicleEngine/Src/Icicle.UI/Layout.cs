using System.Buffers;
using System.Runtime.CompilerServices;

namespace Icicle.UI;

public enum DimensionKind : byte
{
    Auto,
    Pixels,
    Percent,
    MinContent,
    MaxContent,
    FitContent,
}

/// <summary>A width, height or place: pixels, a share of the parent, or as large as the content; a plain number means pixels.</summary>
public readonly record struct DimensionValue(DimensionKind Kind, double Value = 0.0)
{
    public static readonly DimensionValue Auto = new(DimensionKind.Auto);
    public static readonly DimensionValue MinContent = new(DimensionKind.MinContent);
    public static readonly DimensionValue MaxContent = new(DimensionKind.MaxContent);
    public static readonly DimensionValue FitContent = new(DimensionKind.FitContent);

    /// <summary>This many logical pixels, which are larger than those of the screen when the system scales its windows.</summary>
    public static DimensionValue Px(double pixels) => new(DimensionKind.Pixels, pixels);

    /// <summary>A share of the size of the parent: 100 for all of it.</summary>
    public static DimensionValue Percent(double percent) => new(DimensionKind.Percent, percent);

    public static implicit operator DimensionValue(double pixels) => Px(pixels);

    public bool IsIntrinsicKeyword =>
        Kind is DimensionKind.MinContent or DimensionKind.MaxContent or DimensionKind.FitContent;
}

/// <summary>Four-side spacing: top, right, bottom, left.</summary>
public readonly record struct Edges(double Top, double Right, double Bottom, double Left)
{
    public static readonly Edges Zero = new(0.0, 0.0, 0.0, 0.0);

    /// <summary>The same on all four sides, in logical pixels; a plain number means the same.</summary>
    public static Edges All(double value) => new(value, value, value, value);

    public static Edges Symmetric(double vertical, double horizontal) =>
        new(vertical, horizontal, vertical, horizontal);

    public static implicit operator Edges(double all) => All(all);
}

/// <summary>Spacing between rows and columns in a flex container.</summary>
public readonly record struct Gap(double Row, double Column)
{
    public static readonly Gap Zero = new(0.0, 0.0);

    /// <summary>The same between rows and between columns, in logical pixels; a plain number means the same.</summary>
    public static Gap All(double value) => new(value, value);

    public static implicit operator Gap(double all) => All(all);
}

/// <summary>How the children of a node follow each other.</summary>
public enum FlexDirection : byte
{
    /// <summary>From left to right, which is the default.</summary>
    Row,
    /// <summary>From top to bottom.</summary>
    Column,
}

/// <summary>Where the children of a node go along the direction in which they follow each other, when there is room left.</summary>
public enum JustifyContent : byte
{
    /// <summary>At the beginning, which is the default.</summary>
    Start,
    /// <summary>In the middle.</summary>
    Center,
    /// <summary>At the end.</summary>
    End,
    /// <summary>The room goes between them, none at the ends.</summary>
    SpaceBetween,
    /// <summary>The room goes around each of them, so the ends get half of what is between two.</summary>
    SpaceAround,
    /// <summary>The room goes between them and at the ends in equal parts.</summary>
    SpaceEvenly,
}

/// <summary>
/// Where the children of a node go across the direction in which they follow each other: up and down in a row, left and right in
/// a column.
/// </summary>
public enum AlignItems : byte
{
    /// <summary>At the top or left.</summary>
    Start,
    /// <summary>In the middle.</summary>
    Center,
    /// <summary>At the bottom or right.</summary>
    End,
    /// <summary>They fill the node when they have no size of their own, which is the default.</summary>
    Stretch,
}

public enum AlignSelf : byte
{
    Auto,
    Start,
    Center,
    End,
    Stretch,
}

/// <summary>Whether a node stands in line with its siblings.</summary>
public enum PositionMode : byte
{
    /// <summary>In line with its siblings, which is the default; Left, Top, Right and Bottom move it from there, while its siblings stay.</summary>
    Relative,
    /// <summary>Where Left, Top, Right and Bottom put it in its parent; its siblings leave no room for it.</summary>
    Absolute,
}

/// <summary><see cref="Scroll"/> clips like <see cref="Clip"/> and scrolls along <see cref="LayoutStyle.ScrollAxis"/>.</summary>
public enum OverflowMode : byte
{
    Visible,
    Clip,
    Scroll,
}

public enum ScrollAxis : byte
{
    X,
    Y,
    Both,
}

public enum FlexWrap : byte
{
    Nowrap,
    Wrap,
}

public enum AlignContent : byte
{
    Start,
    Center,
    End,
    Stretch,
    SpaceBetween,
}

/// <summary>How a measured leaf node may use the width passed to its measure callback.</summary>
public enum MeasureMode : byte
{
    Exact,
    AtMost,
    MinContent,
    MaxContent,
}

public sealed record LayoutStyle
{
    public static readonly LayoutStyle Empty = new();

    public FlexDirection? FlexDirection { get; init; }
    public DimensionValue? Width { get; init; }
    public DimensionValue? Height { get; init; }
    public DimensionValue? MinWidth { get; init; }
    public DimensionValue? MaxWidth { get; init; }
    public DimensionValue? MinHeight { get; init; }
    public DimensionValue? MaxHeight { get; init; }
    public double? FlexGrow { get; init; }
    public double? FlexShrink { get; init; }
    public DimensionValue? FlexBasis { get; init; }
    public JustifyContent? JustifyContent { get; init; }
    public AlignItems? AlignItems { get; init; }
    public AlignSelf? AlignSelf { get; init; }
    public FlexWrap? FlexWrap { get; init; }
    public AlignContent? AlignContent { get; init; }
    public Edges? Padding { get; init; }
    public Edges? Margin { get; init; }
    public Gap? Gap { get; init; }
    public PositionMode? Position { get; init; }
    public DimensionValue? Top { get; init; }
    public DimensionValue? Right { get; init; }
    public DimensionValue? Bottom { get; init; }
    public DimensionValue? Left { get; init; }
    public OverflowMode? Overflow { get; init; }
    public ScrollAxis? ScrollAxis { get; init; }
}

/// <summary>Returns intrinsic <c>(Width, Height)</c> for a node when a dimension is auto or intrinsic.</summary>
public delegate (double Width, double Height) LayoutMeasure(double? availableWidth, MeasureMode mode);

/// <summary>Input node for <see cref="Layout.ComputeLayout"/>; cached inline per node instance.</summary>
public sealed class LayoutNode
{
    public string? Id { get; init; }
    public LayoutStyle? Style { get; init; }
    public LayoutMeasure? Measure { get; init; }
    public IReadOnlyList<LayoutNode>? Children { get; init; }
    public bool Visible { get; init; } = true;

    internal Layout.InlineMeasureCache MeasureCache;
    internal bool? HoldsWrap;
    internal LayoutRect? LastParentClip;
    internal ComputedLayout? LastComputed;
}

public readonly record struct LayoutRect(double X, double Y, double Width, double Height);

/// <summary>Computed border box, content box, scroll extents, clip rect, and child boxes for a <see cref="LayoutNode"/>.</summary>
public sealed class ComputedLayout
{
    public required LayoutNode Node { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
    public required double ContentX { get; init; }
    public required double ContentY { get; init; }
    public required double ContentWidth { get; init; }
    public required double ContentHeight { get; init; }
    public required double ScrollWidth { get; init; }
    public required double ScrollHeight { get; init; }
    public required LayoutRect? ClipRect { get; init; }
    public required IReadOnlyList<ComputedLayout> Children { get; init; }
}

/// <summary>Deterministic Flexbox and absolute-positioning layout engine with identity-keyed caching.</summary>
public static class Layout
{
    private const double Epsilon = 1e-9;

    internal enum SizingMode : byte
    {
        Fit,
        MinContent,
        MaxContent,
    }

    internal readonly record struct ContentCacheKey(
        double? InnerWidth,
        double? InnerHeight,
        SizingMode Mode,
        bool Exact);

    internal struct ContentCacheSlot
    {
        public ContentCacheKey Key;
        public (double Width, double Height) Value;
    }

    [InlineArray(InlineCacheCapacity)]
    internal struct ContentCacheSlots
    {
        private ContentCacheSlot _element0;
    }

    internal const int InlineCacheCapacity = 4;

    internal struct InlineMeasureCache
    {
        private ContentCacheSlots _slots;
        private byte _count;

        public bool TryGet(in ContentCacheKey key, out (double Width, double Height) value)
        {
            for (var i = 0; i < _count; i++)
            {
                if (_slots[i].Key.Equals(key))
                {
                    var entry = _slots[i];
                    if (i > 0)
                    {
                        for (var j = i; j > 0; j--)
                        {
                            _slots[j] = _slots[j - 1];
                        }
                        _slots[0] = entry;
                    }
                    value = entry.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        public void Put(in ContentCacheKey key, (double Width, double Height) value)
        {
            var limit = _count;
            for (var i = 0; i < limit; i++)
            {
                if (_slots[i].Key.Equals(key))
                {
                    for (var j = i; j > 0; j--)
                    {
                        _slots[j] = _slots[j - 1];
                    }
                    _slots[0] = new ContentCacheSlot { Key = key, Value = value };
                    return;
                }
            }

            var shiftEnd = limit < InlineCacheCapacity ? limit : InlineCacheCapacity - 1;
            for (var j = shiftEnd; j > 0; j--)
            {
                _slots[j] = _slots[j - 1];
            }
            _slots[0] = new ContentCacheSlot { Key = key, Value = value };
            if (limit < InlineCacheCapacity)
            {
                _count = (byte)(limit + 1);
            }
        }
    }

    private struct FlexItem
    {
        public LayoutNode Child;
        public int Index;
        public Edges Margin;
        public double Basis;
        public double? MinMain;
        public double? MaxMain;
        public double Grow;
        public double Shrink;
        public AlignItems Align;
        public double MainSize;
        /// <summary>The width that <see cref="CrossSize"/> was measured with.</summary>
        public double Measured;
        public bool Frozen;
        public bool Stretch;
        public double CrossSize;
        public double? MinCross;
        public double? MaxCross;
    }

    public static Edges ResolveEdges(Edges? edges) => edges ?? Edges.Zero;

    /// <summary>Intersects two axis-aligned rectangles, clamping dimensions to non-negative values.</summary>
    public static LayoutRect IntersectRects(LayoutRect? a, LayoutRect b)
    {
        if (a is not { } rect)
        {
            return b;
        }
        var x0 = Math.Max(rect.X, b.X);
        var y0 = Math.Max(rect.Y, b.Y);
        var x1 = Math.Min(rect.X + rect.Width, b.X + b.Width);
        var y1 = Math.Min(rect.Y + rect.Height, b.Y + b.Height);
        return new LayoutRect(x0, y0, Math.Max(0.0, x1 - x0), Math.Max(0.0, y1 - y0));
    }

    /// <summary>Computes a deterministic Flexbox layout tree for <paramref name="root"/> inside the viewport.</summary>
    public static ComputedLayout ComputeLayout(LayoutNode root, double viewportWidth, double viewportHeight)
    {
        ArgumentNullException.ThrowIfNull(root);
        var style = root.Style ?? LayoutStyle.Empty;
        var minW = WidthOf(root, style.MinWidth, viewportWidth);
        var maxW = WidthOf(root, style.MaxWidth, viewportWidth);
        var explicitW = WidthOf(root, style.Width, viewportWidth);
        var width = ClampSize(explicitW ?? viewportWidth, minW, maxW);
        var minH = HeightOf(root, style.MinHeight, viewportHeight, width);
        var maxH = HeightOf(root, style.MaxHeight, viewportHeight, width);
        var explicitH = HeightOf(root, style.Height, viewportHeight, width);
        var height = ClampSize(explicitH ?? viewportHeight, minH, maxH);
        return LayoutNodeCached(root, 0.0, 0.0, width, height, parentClip: null);
    }

    private static double? ResolveDimension(DimensionValue? value, double? reference)
    {
        if (value is not { } dim)
        {
            return null;
        }
        return dim.Kind switch
        {
            DimensionKind.Pixels => dim.Value,
            DimensionKind.Percent => reference.HasValue ? dim.Value * 0.01 * reference.Value : null,
            _ => null,
        };
    }

    private static double ClampSize(double value, double? minVal, double? maxVal)
    {
        var result = value;
        if (maxVal.HasValue && result > maxVal.Value)
        {
            result = maxVal.Value;
        }
        if (minVal.HasValue && result < minVal.Value)
        {
            result = minVal.Value;
        }
        return Math.Max(0.0, result);
    }

    private static bool IsKeyword(DimensionValue? value) => value is { IsIntrinsicKeyword: true };

    private static double? InnerExtent(double? outer, double a, double b) =>
        outer.HasValue ? Math.Max(0.0, outer.Value - a - b) : null;

    private static (double Width, double Height) ContentSize(
        LayoutNode node,
        double? innerWidth,
        double? innerHeight,
        SizingMode mode,
        bool exact)
    {
        var key = new ContentCacheKey(innerWidth, innerHeight, mode, exact);
        if (node.MeasureCache.TryGet(in key, out var hit))
        {
            return hit;
        }

        var style = node.Style ?? LayoutStyle.Empty;
        var pad = style.Padding ?? Edges.Zero;
        (double Width, double Height) size;

        if (node.Measure is not null)
        {
            var measureMode = mode switch
            {
                SizingMode.MinContent => MeasureMode.MinContent,
                SizingMode.MaxContent => MeasureMode.MaxContent,
                _ => !innerWidth.HasValue
                    ? MeasureMode.MaxContent
                    : exact
                        ? MeasureMode.Exact
                        : MeasureMode.AtMost,
            };
            var (mw, mh) = node.Measure(mode == SizingMode.Fit ? innerWidth : null, measureMode);
            size = (mw + pad.Left + pad.Right, mh + pad.Top + pad.Bottom);
        }
        else
        {
            var rawChildren = node.Children;
            var isRow = (style.FlexDirection ?? FlexDirection.Row) == FlexDirection.Row;
            var gap = style.Gap ?? Gap.Zero;
            var mainGap = isRow ? gap.Column : gap.Row;
            var crossGap = isRow ? gap.Row : gap.Column;
            // shortcut: only rows wrap when measured; a wrapping column measures as one line.
            var lineLimit = !isRow || style.FlexWrap != FlexWrap.Wrap || mode == SizingMode.MaxContent
                ? double.PositiveInfinity
                : mode == SizingMode.MinContent
                    ? 0.0
                    : innerWidth ?? double.PositiveInfinity;

            var mainMax = 0.0;
            var crossSum = 0.0;
            var lineMain = 0.0;
            var lineBreak = 0.0;
            var lineCross = 0.0;
            var lineCount = 0;
            var rowWidth = isRow && mode == SizingMode.Fit ? innerWidth : null;
            var scrolls = style.Overflow == OverflowMode.Scroll && (style.ScrollAxis ?? ScrollAxis.Y) != ScrollAxis.Y;
            var line = rowWidth.HasValue && rawChildren is { Count: > 0 } ? ArrayPool<FlexItem>.Shared.Rent(rawChildren.Count) : null;
            var held = 0;
            var most = 0;

            double EndLine()
            {
                var cross = line is null ? lineCross : HeightOfLine(line.AsSpan(0, held), rowWidth!.Value, mainGap, innerHeight);
                held = 0;
                return cross;
            }

            if (rawChildren is not null)
            {
                for (var i = 0; i < rawChildren.Count; i++)
                {
                    var child = rawChildren[i];
                    if (!child.Visible || child.Style?.Position == PositionMode.Absolute)
                    {
                        continue;
                    }
                    var margin = child.Style?.Margin ?? Edges.Zero;
                    var (cw, ch) = MeasureIntrinsic(child, innerWidth, innerHeight, mode);
                    var outerMain = isRow ? cw + margin.Left + margin.Right : ch + margin.Top + margin.Bottom;
                    var outerCross = isRow ? ch + margin.Top + margin.Bottom : cw + margin.Left + margin.Right;
                    var item = isRow ? RowItem(child, margin, cw, ch, innerWidth, scrolls) : default;
                    var breakMain = double.IsFinite(lineLimit) ? item.MainSize + margin.Left + margin.Right : outerMain;

                    // Without a limit everything is in one line.
                    if (lineCount > 0 && lineBreak + mainGap + breakMain <= lineLimit + Epsilon)
                    {
                        lineMain += mainGap + outerMain;
                        lineBreak += mainGap + breakMain;
                        lineCross = Math.Max(lineCross, outerCross);
                        if (line is not null) line[held++] = item;
                        most = Math.Max(most, held);
                        continue;
                    }
                    if (lineCount > 0)
                    {
                        crossSum += EndLine() + crossGap;
                    }
                    if (line is not null) line[held++] = item;
                    most = Math.Max(most, held);
                    mainMax = Math.Max(mainMax, lineMain);
                    lineMain = outerMain;
                    lineBreak = breakMain;
                    lineCross = outerCross;
                    lineCount++;
                }
            }

            mainMax = Math.Max(mainMax, lineMain);
            crossSum += EndLine();
            if (line is not null)
            {
                Array.Clear(line, 0, most);
                ArrayPool<FlexItem>.Shared.Return(line);
            }
            size = (
                (isRow ? mainMax : crossSum) + pad.Left + pad.Right,
                (isRow ? crossSum : mainMax) + pad.Top + pad.Bottom);
        }

        node.MeasureCache.Put(in key, size);
        return size;
    }

    /// <summary>A child of a row as it is before the row shares out its width.</summary>
    private static FlexItem RowItem(LayoutNode child, Edges margin, double width, double height, double? reference, bool scrolls)
    {
        var cs = child.Style ?? LayoutStyle.Empty;
        var set = cs.FlexBasis is { Kind: not DimensionKind.Auto } basisDim
            ? WidthOf(child, basisDim, reference)
            : WidthOf(child, cs.Width, reference);
        var basis = set ?? ((cs.FlexGrow ?? 0.0) > 0.0 && cs.FlexBasis is null ? 0.0 : width);
        var (min, max) = (WidthOf(child, cs.MinWidth, reference), WidthOf(child, cs.MaxWidth, reference));
        return new FlexItem
        {
            Child = child,
            Margin = margin,
            Basis = basis,
            MinMain = min,
            MaxMain = max,
            Grow = cs.FlexGrow ?? 0.0,
            Shrink = scrolls ? 0.0 : cs.FlexShrink ?? 1.0,
            MainSize = ClampSize(basis, min, max),
            Measured = width,
            CrossSize = height,
        };
    }

    /// <summary>How high a line of a row is once its width is shared out: text that gets less than the whole takes more lines.</summary>
    private static double HeightOfLine(Span<FlexItem> line, double width, double gap, double? availHeight)
    {
        ResolveLine(line, width, gap, isRow: true);
        var highest = 0.0;
        foreach (ref readonly var item in line)
        {
            // A row that wraps breaks by what its children ask for, which may be more than they hold.
            var again = item.MainSize < item.Measured - Epsilon || (item.MainSize < width - Epsilon && HoldsWrap(item.Child));
            var height = again ? HeightAt(item.Child, item.MainSize, availHeight) : item.CrossSize;
            highest = Math.Max(highest, height + item.Margin.Top + item.Margin.Bottom);
        }
        return highest;
    }

    private static bool HoldsWrap(LayoutNode node)
    {
        if (node.HoldsWrap is { } known) return known;
        var holds = node.Style?.FlexWrap == FlexWrap.Wrap;
        for (var i = 0; !holds && i < (node.Children?.Count ?? 0); i++) holds = HoldsWrap(node.Children![i]);
        node.HoldsWrap = holds;
        return holds;
    }

    /// <summary>The height of a node whose width is settled, whatever its style asks for.</summary>
    private static double HeightAt(LayoutNode node, double width, double? availHeight)
    {
        if (!node.Visible) return 0.0;
        var style = node.Style ?? LayoutStyle.Empty;
        var pad = style.Padding ?? Edges.Zero;
        var set = HeightOf(node, style.Height, availHeight, width);
        var height = set ?? ContentSize(node, InnerExtent(width, pad.Left, pad.Right), InnerExtent(availHeight, pad.Top, pad.Bottom), SizingMode.Fit, exact: true).Height;
        return ClampSize(height, HeightOf(node, style.MinHeight, availHeight, width), HeightOf(node, style.MaxHeight, availHeight, width));
    }

    private static double? WidthOf(
        LayoutNode node,
        DimensionValue? value,
        double? reference,
        SizingMode mode = SizingMode.Fit)
    {
        if (value is not { IsIntrinsicKeyword: true } dim)
        {
            return ResolveDimension(value, reference);
        }

        double Min() => ContentSize(node, null, null, SizingMode.MinContent, exact: false).Width;
        double Max() => ContentSize(node, null, null, SizingMode.MaxContent, exact: false).Width;

        return dim.Kind switch
        {
            DimensionKind.MinContent => Min(),
            DimensionKind.MaxContent => Max(),
            _ => mode == SizingMode.MinContent
                ? Min()
                : !reference.HasValue || mode == SizingMode.MaxContent
                    ? Max()
                    : Math.Min(Max(), Math.Max(Min(), reference.Value)),
        };
    }

    private static double? HeightOf(
        LayoutNode node,
        DimensionValue? value,
        double? reference,
        double? width)
    {
        if (!IsKeyword(value))
        {
            return ResolveDimension(value, reference);
        }
        var pad = node.Style?.Padding ?? Edges.Zero;
        var inner = InnerExtent(width, pad.Left, pad.Right);
        return ContentSize(node, inner, null, SizingMode.Fit, exact: inner.HasValue).Height;
    }

    private static (double Width, double Height) MeasureIntrinsic(
        LayoutNode node,
        double? availWidth,
        double? availHeight,
        SizingMode mode = SizingMode.Fit)
    {
        if (!node.Visible)
        {
            return (0.0, 0.0);
        }
        var style = node.Style ?? LayoutStyle.Empty;
        var explicitW = WidthOf(node, style.Width, availWidth, mode);
        var minW = WidthOf(node, style.MinWidth, availWidth, mode);
        var maxW = WidthOf(node, style.MaxWidth, availWidth, mode);
        var explicitH = IsKeyword(style.Height) ? null : ResolveDimension(style.Height, availHeight);
        var minH = IsKeyword(style.MinHeight) ? null : ResolveDimension(style.MinHeight, availHeight);
        var maxH = IsKeyword(style.MaxHeight) ? null : ResolveDimension(style.MaxHeight, availHeight);
        var contentBoundsH = IsKeyword(style.MinHeight) || IsKeyword(style.MaxHeight);

        if (explicitW.HasValue && explicitH.HasValue && !contentBoundsH)
        {
            return (ClampSize(explicitW.Value, minW, maxW), ClampSize(explicitH.Value, minH, maxH));
        }

        var pad = style.Padding ?? Edges.Zero;
        var innerH = InnerExtent(explicitH ?? availHeight, pad.Top, pad.Bottom);
        var ownMode = explicitW.HasValue ? SizingMode.Fit : mode;
        var innerW = ownMode == SizingMode.Fit ? InnerExtent(explicitW ?? availWidth, pad.Left, pad.Right) : null;
        var (width, height) = ContentSize(node, innerW, innerH, ownMode, exact: explicitW.HasValue);
        if (explicitW.HasValue)
        {
            width = explicitW.Value;
        }
        var clamped = ClampSize(width, minW, maxW);
        if (clamped != width)
        {
            height = ContentSize(node, InnerExtent(clamped, pad.Left, pad.Right), innerH, SizingMode.Fit, exact: true).Height;
        }
        var contentHeight = height;
        if (explicitH.HasValue)
        {
            height = explicitH.Value;
        }
        return (
            clamped,
            ClampSize(
                height,
                IsKeyword(style.MinHeight) ? contentHeight : minH,
                IsKeyword(style.MaxHeight) ? contentHeight : maxH));
    }

    private static ComputedLayout LayoutNodeCached(
        LayoutNode node,
        double x,
        double y,
        double width,
        double height,
        LayoutRect? parentClip)
    {
        var last = node.LastComputed;
        if (last is not null &&
            last.X == x &&
            last.Y == y &&
            last.Width == width &&
            last.Height == height &&
            Nullable.Equals(node.LastParentClip, parentClip))
        {
            return last;
        }

        var computed = LayoutFresh(node, x, y, width, height, parentClip);
        node.LastParentClip = parentClip;
        node.LastComputed = computed;
        return computed;
    }

    private static ComputedLayout LayoutFresh(
        LayoutNode node,
        double x,
        double y,
        double width,
        double height,
        LayoutRect? parentClip)
    {
        var style = node.Style ?? LayoutStyle.Empty;
        var pad = style.Padding ?? Edges.Zero;
        var contentX = x + pad.Left;
        var contentY = y + pad.Top;
        var contentWidth = Math.Max(0.0, width - pad.Left - pad.Right);
        var contentHeight = Math.Max(0.0, height - pad.Top - pad.Bottom);
        var selfRect = new LayoutRect(x, y, width, height);
        var overflow = style.Overflow ?? OverflowMode.Visible;
        var clipRect = overflow == OverflowMode.Visible ? parentClip : IntersectRects(parentClip, selfRect);

        var rawChildren = node.Children;
        if (rawChildren is null || rawChildren.Count == 0)
        {
            return new ComputedLayout
            {
                Node = node,
                X = x,
                Y = y,
                Width = width,
                Height = height,
                ContentX = contentX,
                ContentY = contentY,
                ContentWidth = contentWidth,
                ContentHeight = contentHeight,
                ScrollWidth = width,
                ScrollHeight = height,
                ClipRect = clipRect,
                Children = [],
            };
        }

        var isRow = (style.FlexDirection ?? FlexDirection.Row) == FlexDirection.Row;
        var gap = style.Gap ?? Gap.Zero;
        var mainGap = isRow ? gap.Column : gap.Row;
        var containerMain = isRow ? contentWidth : contentHeight;
        var containerCross = isRow ? contentHeight : contentWidth;
        var alignItems = style.AlignItems ?? AlignItems.Stretch;
        var justifyContent = style.JustifyContent ?? JustifyContent.Start;
        var scrollAxis = style.ScrollAxis ?? ScrollAxis.Y;
        var isScrollAxis = overflow == OverflowMode.Scroll &&
            (scrollAxis == ScrollAxis.Both || scrollAxis == (isRow ? ScrollAxis.X : ScrollAxis.Y));

        var results = new ComputedLayout[rawChildren.Count];
        FlexItem[]? flexItems = null;
        var flexCount = 0;
        List<int>? absIndices = null;
        (int Start, int Count)[]? rentedLines = null;
        double[]? rentedLineCross = null;

        try
        {
            for (var i = 0; i < rawChildren.Count; i++)
            {
                var child = rawChildren[i];
                if (!child.Visible)
                {
                    results[i] = new ComputedLayout
                    {
                        Node = child,
                        X = contentX,
                        Y = contentY,
                        Width = 0.0,
                        Height = 0.0,
                        ContentX = contentX,
                        ContentY = contentY,
                        ContentWidth = 0.0,
                        ContentHeight = 0.0,
                        ScrollWidth = 0.0,
                        ScrollHeight = 0.0,
                        ClipRect = clipRect,
                        Children = [],
                    };
                    continue;
                }

                var cs = child.Style ?? LayoutStyle.Empty;
                if (cs.Position == PositionMode.Absolute)
                {
                    (absIndices ??= []).Add(i);
                    continue;
                }

                var margin = cs.Margin ?? Edges.Zero;
                double? columnWidth = isRow
                    ? null
                    : WidthOf(child, cs.Width, containerCross) ?? Math.Max(0.0, containerCross - margin.Right - margin.Left);

                double? MainOf(DimensionValue? v) =>
                    isRow ? WidthOf(child, v, containerMain) : HeightOf(child, v, containerMain, columnWidth);

                var minMain = MainOf(isRow ? cs.MinWidth : cs.MinHeight);
                var maxMain = MainOf(isRow ? cs.MaxWidth : cs.MaxHeight);
                var basisVal = cs.FlexBasis is { Kind: not DimensionKind.Auto } fb
                    ? MainOf(fb)
                    : MainOf(isRow ? cs.Width : cs.Height);

                double basis;
                if (basisVal.HasValue)
                {
                    basis = basisVal.Value;
                }
                else if ((cs.FlexGrow ?? 0.0) > 0.0 && cs.FlexBasis is null)
                {
                    basis = 0.0;
                }
                else
                {
                    var (iw, ih) = MeasureIntrinsic(child, contentWidth, contentHeight);
                    basis = isRow ? iw : ih;
                }

                var align = cs.AlignSelf switch
                {
                    AlignSelf.Start => AlignItems.Start,
                    AlignSelf.Center => AlignItems.Center,
                    AlignSelf.End => AlignItems.End,
                    AlignSelf.Stretch => AlignItems.Stretch,
                    _ => alignItems,
                };

                flexItems ??= ArrayPool<FlexItem>.Shared.Rent(rawChildren.Count);
                flexItems[flexCount++] = new FlexItem
                {
                    Child = child,
                    Index = i,
                    Margin = margin,
                    Basis = basis,
                    MinMain = minMain,
                    MaxMain = maxMain,
                    Grow = cs.FlexGrow ?? 0.0,
                    // Scroll containers never compress children along the scrollable axis.
                    Shrink = isScrollAxis ? 0.0 : cs.FlexShrink ?? 1.0,
                    MainSize = ClampSize(basis, minMain, maxMain),
                    Align = align,
                };
            }

            if (flexCount > 0)
            {
                double MainMargins(in FlexItem item) =>
                    isRow ? item.Margin.Left + item.Margin.Right : item.Margin.Top + item.Margin.Bottom;
                double CrossMargins(in FlexItem item) =>
                    isRow ? item.Margin.Top + item.Margin.Bottom : item.Margin.Left + item.Margin.Right;

                var flexSpan = flexItems!.AsSpan(0, flexCount);
                var wraps = style.FlexWrap == FlexWrap.Wrap;
                var maxLines = wraps ? flexCount : 1;
                if (maxLines > 8)
                {
                    rentedLines = ArrayPool<(int Start, int Count)>.Shared.Rent(maxLines);
                    rentedLineCross = ArrayPool<double>.Shared.Rent(maxLines);
                }
                Span<(int Start, int Count)> lines = rentedLines is not null
                    ? rentedLines.AsSpan(0, maxLines)
                    : stackalloc (int Start, int Count)[maxLines];
                Span<double> lineCross = rentedLineCross is not null
                    ? rentedLineCross.AsSpan(0, maxLines)
                    : stackalloc double[maxLines];

                int lineCount;
                if (!wraps)
                {
                    lines[0] = (0, flexCount);
                    lineCount = 1;
                }
                else
                {
                    lineCount = 0;
                    var lineMain = 0.0;
                    for (var i = 0; i < flexCount; i++)
                    {
                        var outer = flexSpan[i].MainSize + MainMargins(in flexSpan[i]);
                        if (lineCount > 0 && lineMain + mainGap + outer <= containerMain + Epsilon)
                        {
                            ref var cur = ref lines[lineCount - 1];
                            cur = (cur.Start, cur.Count + 1);
                            lineMain += mainGap + outer;
                        }
                        else
                        {
                            lines[lineCount++] = (i, 1);
                            lineMain = outer;
                        }
                    }
                }

                for (var li = 0; li < lineCount; li++)
                {
                    var (start, count) = lines[li];
                    var line = flexSpan.Slice(start, count);
                    ResolveLine(line, containerMain, mainGap, isRow);
                    var cross = 0.0;
                    for (var i = 0; i < line.Length; i++)
                    {
                        ref var item = ref line[i];
                        SizeCross(ref item, containerCross, isRow, wraps);
                        cross = Math.Max(cross, item.CrossSize + CrossMargins(in item));
                    }
                    lineCross[li] = wraps ? cross : containerCross;
                }

                var crossCursor = 0.0;
                var crossStep = isRow ? gap.Row : gap.Column;
                if (wraps && lineCount > 0)
                {
                    var used = crossStep * (lineCount - 1);
                    for (var i = 0; i < lineCount; i++)
                    {
                        used += lineCross[i];
                    }
                    var free = Math.Max(0.0, containerCross - used);
                    switch (style.AlignContent ?? AlignContent.Stretch)
                    {
                        case AlignContent.Center:
                            crossCursor = free * 0.5;
                            break;
                        case AlignContent.End:
                            crossCursor = free;
                            break;
                        case AlignContent.SpaceBetween:
                            if (lineCount > 1)
                            {
                                crossStep += free / (lineCount - 1);
                            }
                            break;
                        case AlignContent.Stretch:
                            var extra = free / lineCount;
                            for (var i = 0; i < lineCount; i++)
                            {
                                lineCross[i] += extra;
                            }
                            break;
                        case AlignContent.Start:
                            break;
                    }
                }

                for (var li = 0; li < lineCount; li++)
                {
                    var (start, count) = lines[li];
                    var line = flexSpan.Slice(start, count);
                    var lineSize = lineCross[li];
                    var totalUsedMain = mainGap * (count - 1);
                    for (var i = 0; i < count; i++)
                    {
                        ref readonly var item = ref line[i];
                        totalUsedMain += item.MainSize + MainMargins(in item);
                    }
                    var leftover = Math.Max(0.0, containerMain - totalUsedMain);
                    var cursor = 0.0;
                    var stepGap = mainGap;
                    switch (justifyContent)
                    {
                        case JustifyContent.Center:
                            cursor = leftover * 0.5;
                            break;
                        case JustifyContent.End:
                            cursor = leftover;
                            break;
                        case JustifyContent.SpaceBetween:
                            if (count > 1)
                            {
                                stepGap = mainGap + leftover / (count - 1);
                            }
                            break;
                        case JustifyContent.SpaceAround:
                            stepGap = mainGap + leftover / count;
                            cursor = leftover / (count * 2);
                            break;
                        case JustifyContent.SpaceEvenly:
                            stepGap = mainGap + leftover / (count + 1);
                            cursor = leftover / (count + 1);
                            break;
                        case JustifyContent.Start:
                            break;
                    }

                    for (var i = 0; i < count; i++)
                    {
                        ref readonly var item = ref line[i];
                        var m = item.Margin;
                        var mMainStart = isRow ? m.Left : m.Top;
                        var mMainEnd = isRow ? m.Right : m.Bottom;
                        var mCrossStart = isRow ? m.Top : m.Left;
                        var mCrossEnd = isRow ? m.Bottom : m.Right;
                        var crossSize = item.Stretch
                            ? ClampSize(Math.Max(0.0, lineSize - mCrossStart - mCrossEnd), item.MinCross, item.MaxCross)
                            : item.CrossSize;

                        var crossOffset = item.Align switch
                        {
                            AlignItems.Center => (lineSize - crossSize - mCrossStart - mCrossEnd) * 0.5 + mCrossStart,
                            AlignItems.End => lineSize - crossSize - mCrossEnd,
                            _ => mCrossStart,
                        };
                        crossOffset += crossCursor;

                        var mainPos = cursor + mMainStart;
                        var cx = contentX + (isRow ? mainPos : crossOffset);
                        var cy = contentY + (isRow ? crossOffset : mainPos);
                        var cw = isRow ? item.MainSize : crossSize;
                        var ch = isRow ? crossSize : item.MainSize;
                        // Offsets move the node alone: its siblings stay where they are without them.
                        var cs = item.Child.Style;
                        cx += ResolveDimension(cs?.Left, contentWidth) ?? -ResolveDimension(cs?.Right, contentWidth) ?? 0.0;
                        cy += ResolveDimension(cs?.Top, contentHeight) ?? -ResolveDimension(cs?.Bottom, contentHeight) ?? 0.0;

                        results[item.Index] = LayoutNodeCached(item.Child, cx, cy, cw, ch, clipRect);
                        cursor += mMainStart + item.MainSize + mMainEnd + stepGap;
                    }

                    crossCursor += lineSize + crossStep;
                }
            }
        }
        finally
        {
            if (rentedLines is not null)
            {
                ArrayPool<(int Start, int Count)>.Shared.Return(rentedLines, clearArray: false);
            }
            if (rentedLineCross is not null)
            {
                ArrayPool<double>.Shared.Return(rentedLineCross, clearArray: false);
            }
            if (flexItems is not null)
            {
                // Release only used Child references without clearing the entire pooled buffer.
                for (var i = 0; i < flexCount; i++)
                {
                    flexItems[i].Child = null!;
                }
                ArrayPool<FlexItem>.Shared.Return(flexItems, clearArray: false);
            }
        }

        // Absolute children are positioned relative to the parent's border box.
        if (absIndices is not null)
        {
            for (var ai = 0; ai < absIndices.Count; ai++)
            {
                var i = absIndices[ai];
                var child = rawChildren[i];
                var cs = child.Style ?? LayoutStyle.Empty;
                var m = cs.Margin ?? Edges.Zero;
                var left = ResolveDimension(cs.Left, width);
                var right = ResolveDimension(cs.Right, width);
                var top = ResolveDimension(cs.Top, height);
                var bottom = ResolveDimension(cs.Bottom, height);
                var minW = WidthOf(child, cs.MinWidth, width);
                var maxW = WidthOf(child, cs.MaxWidth, width);
                var explicitW = WidthOf(child, cs.Width, width);
                var knownW = explicitW ?? (left.HasValue && right.HasValue ? width - left.Value - right.Value - m.Left - m.Right : null);
                var minH = HeightOf(child, cs.MinHeight, height, knownW);
                var maxH = HeightOf(child, cs.MaxHeight, height, knownW);
                var explicitH = HeightOf(child, cs.Height, height, knownW);

                var (iw, ih) = !explicitW.HasValue || !explicitH.HasValue
                    ? MeasureIntrinsic(child, width, height)
                    : (0.0, 0.0);

                var cw = explicitW.HasValue
                    ? ClampSize(explicitW.Value, minW, maxW)
                    : left.HasValue && right.HasValue
                        ? ClampSize(width - left.Value - right.Value - m.Left - m.Right, minW, maxW)
                        : ClampSize(iw, minW, maxW);

                var ch = explicitH.HasValue
                    ? ClampSize(explicitH.Value, minH, maxH)
                    : top.HasValue && bottom.HasValue
                        ? ClampSize(height - top.Value - bottom.Value - m.Top - m.Bottom, minH, maxH)
                        : ClampSize(ih, minH, maxH);

                var cx = left.HasValue
                    ? x + left.Value + m.Left
                    : right.HasValue
                        ? x + width - right.Value - cw - m.Right
                        : contentX + m.Left;

                var cy = top.HasValue
                    ? y + top.Value + m.Top
                    : bottom.HasValue
                        ? y + height - bottom.Value - ch - m.Bottom
                        : contentY + m.Top;

                results[i] = LayoutNodeCached(child, cx, cy, cw, ch, clipRect);
            }
        }

        var farRight = x + width - pad.Right;
        var farBottom = y + height - pad.Bottom;
        for (var i = 0; i < rawChildren.Count; i++)
        {
            var child = rawChildren[i];
            if (!child.Visible)
            {
                continue;
            }
            var box = results[i];
            var m = child.Style?.Margin ?? Edges.Zero;
            farRight = Math.Max(farRight, box.X + box.Width + m.Right);
            farBottom = Math.Max(farBottom, box.Y + box.Height + m.Bottom);
        }

        return new ComputedLayout
        {
            Node = node,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            ContentX = contentX,
            ContentY = contentY,
            ContentWidth = contentWidth,
            ContentHeight = contentHeight,
            ScrollWidth = farRight + pad.Right - x,
            ScrollHeight = farBottom + pad.Bottom - y,
            ClipRect = clipRect,
            Children = results,
        };
    }

    private static void ResolveLine(Span<FlexItem> line, double containerMain, double mainGap, bool isRow)
    {
        var totalGaps = mainGap * (line.Length - 1);
        var totalMargins = 0.0;
        var initialMainSum = 0.0;
        for (var i = 0; i < line.Length; i++)
        {
            ref readonly var item = ref line[i];
            totalMargins += isRow ? item.Margin.Left + item.Margin.Right : item.Margin.Top + item.Margin.Bottom;
            initialMainSum += item.Basis;
        }
        var growing = initialMainSum + totalMargins + totalGaps < containerMain;

        for (var i = 0; i < line.Length; i++)
        {
            ref var item = ref line[i];
            var factor = growing ? item.Grow : item.Shrink;
            if (factor <= 0.0)
            {
                item.MainSize = ClampSize(item.Basis, item.MinMain, item.MaxMain);
                item.Frozen = true;
            }
            else
            {
                item.MainSize = item.Basis;
            }
        }

        for (var iter = 0; iter < line.Length + 1; iter++)
        {
            var used = totalMargins + totalGaps;
            var weightSum = 0.0;
            var unfrozenCount = 0;
            for (var i = 0; i < line.Length; i++)
            {
                ref readonly var item = ref line[i];
                if (item.Frozen)
                {
                    used += item.MainSize;
                }
                else
                {
                    used += item.Basis;
                    weightSum += growing ? item.Grow : item.Shrink * Math.Max(item.Basis, 0.0);
                    unfrozenCount++;
                }
            }
            if (unfrozenCount == 0)
            {
                break;
            }

            var freeSpace = containerMain - used;
            if (weightSum <= 0.0 || Math.Abs(freeSpace) < Epsilon)
            {
                for (var i = 0; i < line.Length; i++)
                {
                    ref var item = ref line[i];
                    if (!item.Frozen)
                    {
                        item.MainSize = ClampSize(item.Basis, item.MinMain, item.MaxMain);
                        item.Frozen = true;
                    }
                }
                break;
            }

            var anyClamped = false;
            for (var i = 0; i < line.Length; i++)
            {
                ref var item = ref line[i];
                if (item.Frozen)
                {
                    continue;
                }
                var weight = growing ? item.Grow : item.Shrink * Math.Max(item.Basis, 0.0);
                var target = item.Basis + freeSpace * weight / weightSum;
                var clamped = ClampSize(target, item.MinMain, item.MaxMain);
                item.MainSize = clamped;
                if (Math.Abs(clamped - target) > Epsilon)
                {
                    item.Frozen = true;
                    anyClamped = true;
                }
            }
            if (!anyClamped)
            {
                break;
            }
        }
    }

    private static void SizeCross(ref FlexItem item, double containerCross, bool isRow, bool wraps)
    {
        var child = item.Child;
        var mainSize = item.MainSize;
        var cs = child.Style ?? LayoutStyle.Empty;
        double? CrossOf(DimensionValue? v) =>
            isRow ? HeightOf(child, v, containerCross, mainSize) : WidthOf(child, v, containerCross);

        item.MinCross = CrossOf(isRow ? cs.MinHeight : cs.MinWidth);
        item.MaxCross = CrossOf(isRow ? cs.MaxHeight : cs.MaxWidth);
        var explicitCross = CrossOf(isRow ? cs.Height : cs.Width);
        item.Stretch = !explicitCross.HasValue && item.Align == AlignItems.Stretch;
        if (explicitCross.HasValue)
        {
            item.CrossSize = ClampSize(explicitCross.Value, item.MinCross, item.MaxCross);
        }
        else if (!item.Stretch || wraps)
        {
            var crossMargins = isRow ? item.Margin.Top + item.Margin.Bottom : item.Margin.Left + item.Margin.Right;
            var room = Math.Max(0.0, containerCross - crossMargins);
            item.CrossSize = isRow
                ? HeightAt(child, mainSize, room)
                : ClampSize(MeasureIntrinsic(child, room, mainSize).Width, item.MinCross, item.MaxCross);
        }
    }
}

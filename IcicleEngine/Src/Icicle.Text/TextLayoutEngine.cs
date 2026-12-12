using System.Globalization;
using System.Text;

namespace Icicle.Text;

internal sealed record LineCut(
    int HeadEnd,
    int TailStart,
    int Span,
    IReadOnlyList<ShapedGlyph> Glyphs,
    double Width);

internal sealed class LayoutLineState
{
    public required int Start { get; init; }
    public required int End { get; init; }
    public required int VisibleEnd { get; init; }
    public required bool Soft { get; init; }
    public LineCut? Cut { get; set; }
}

/// <summary>Result of shaping, wrapping, truncating, and aligning text, with caret/hit-test/selection queries.</summary>
public sealed class TextLayout
{
    private readonly int _textLength;
    private readonly bool[] _boundary;
    private readonly double[] _prefix;
    private readonly LayoutLineState[] _lineStates;
    private readonly double[] _tops;
    private readonly double[] _heights;
    private readonly double[] _xs;

    internal TextLayout(
        double width,
        double height,
        bool truncated,
        double minContentWidth,
        double maxContentWidth,
        TextLine[] lines,
        PositionedGlyph[] glyphs,
        int textLength,
        bool[] boundary,
        double[] prefix,
        LayoutLineState[] lineStates,
        double[] tops,
        double[] heights,
        double[] xs)
    {
        Width = width;
        Height = height;
        Truncated = truncated;
        MinContentWidth = minContentWidth;
        MaxContentWidth = maxContentWidth;
        Lines = lines;
        Glyphs = glyphs;
        _textLength = textLength;
        _boundary = boundary;
        _prefix = prefix;
        _lineStates = lineStates;
        _tops = tops;
        _heights = heights;
        _xs = xs;
    }

    public double Width { get; }
    public double Height { get; }
    public int LineCount => Lines.Count;
    public bool Truncated { get; }
    public double MinContentWidth { get; }
    public double MaxContentWidth { get; }
    public IReadOnlyList<TextLine> Lines { get; }
    public IReadOnlyList<PositionedGlyph> Glyphs { get; }

    /// <summary>The caret rectangle before the grapheme at <paramref name="utf16Index"/> (1 logical pixel wide).</summary>
    public TextRect CaretRect(int utf16Index)
    {
        if (_lineStates.Length == 0)
            return default;
        var i = Snap(utf16Index);
        var l = LineOf(i);
        var x = CaretX(l, i);
        return new TextRect(x, _tops[l], 1, _heights[l]);
    }

    /// <summary>The visible grapheme boundary (UTF-16 index) nearest to the point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public int HitTest(double x, double y)
    {
        if (_lineStates.Length == 0)
            return 0;
        var l = 0;
        while (l + 1 < _lineStates.Length && y >= _tops[l + 1])
            l++;

        var line = _lineStates[l];
        var stop = line.Soft ? line.VisibleEnd : line.End;
        var best = line.Start;
        var distance = double.PositiveInfinity;

        for (var i = line.Start; i <= stop; i = i < _textLength ? NextBoundary(i) : i + 1)
        {
            if (!_boundary[i])
                continue;
            if (line.Cut is { } cut && i > cut.HeadEnd && i < cut.TailStart)
                continue;

            var d = Math.Abs(CaretX(l, i) - x);
            if (d < distance)
            {
                best = i;
                distance = d;
            }
        }

        return best;
    }

    /// <summary>One selection rectangle per line intersecting the UTF-16 range [<paramref name="start"/>, <paramref name="end"/>).</summary>
    public IReadOnlyList<TextRect> SelectionRects(int start, int end)
    {
        if (_lineStates.Length == 0)
            return [];
        var a = Snap(Math.Min(start, end));
        var b = Snap(Math.Max(start, end));
        var rects = new List<TextRect>();
        for (var l = 0; l < _lineStates.Length; l++)
        {
            var line = _lineStates[l];
            var s = Math.Max(a, line.Start);
            var e = Math.Min(b, line.End);
            if (s < e)
            {
                var x0 = CaretX(l, s);
                var x1 = CaretX(l, e);
                rects.Add(new TextRect(x0, _tops[l], x1 - x0, _heights[l]));
            }
        }
        return rects;
    }

    private int NextBoundary(int i)
    {
        var j = i + 1;
        while (j < _textLength && !_boundary[j])
            j++;
        return Math.Min(j, _textLength);
    }

    private int Snap(int i)
    {
        var j = Math.Clamp(i, 0, _textLength);
        while (j > 0 && !_boundary[j])
            j--;
        return j;
    }

    /// <summary>Returns the caret's line, preferring the following line at a soft wrap, or -1 if no lines are visible.</summary>
    public int LineOf(int index)
    {
        if (_lineStates.Length == 0) return -1;
        var l = 0;
        while (l + 1 < _lineStates.Length && _lineStates[l + 1].Start <= index)
            l++;
        return l;
    }

    private double RangeWidth(int a, int b) => _prefix[b] - _prefix[a];

    private double CaretX(int l, int index)
    {
        var line = _lineStates[l];
        var i = Math.Clamp(index, line.Start, line.End);
        var x = _xs[l];
        var cut = line.Cut;
        if (cut is null || i <= cut.HeadEnd)
            return x + RangeWidth(line.Start, i);

        var head = RangeWidth(line.Start, cut.HeadEnd) + cut.Width;
        return i >= cut.TailStart ? x + head + RangeWidth(cut.TailStart, i) : x + head;
    }
}

/// <summary>Pure C# text layout engine: shaping, wrapping, ellipsis truncation, alignment, and metrics.</summary>
public static class TextLayoutEngine
{
    private const double Epsilon = 1e-6;

    private readonly record struct ScaledGlyph(
        ShapedGlyph Shaped,
        int Span,
        double Advance,
        double Dx,
        double Dy);

    public static TextLayout LayoutText(
        ITextShaper shaper,
        string content,
        TextStyle style,
        TextLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        return LayoutText(shaper, [new TextSpan(content)], style, options);
    }

    public static TextLayout LayoutText(
        ITextShaper shaper,
        IReadOnlyList<TextSpan> content,
        TextStyle style,
        TextLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(shaper);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(style);

        var opts = options ?? new TextLayoutOptions();
        IReadOnlyList<TextSpan> spans = content.Count > 0 ? content : [new TextSpan(string.Empty)];
        var styles = new TextStyle[spans.Count];
        var totalLength = 0;
        for (var i = 0; i < spans.Count; i++)
        {
            styles[i] = spans[i].Style is { } ov ? ov.ApplyTo(style) : style;
            totalLength += spans[i].Text.Length;
        }

        string text;
        if (spans.Count == 1)
        {
            text = spans[0].Text;
        }
        else
        {
            var sb = new StringBuilder(totalLength);
            for (var i = 0; i < spans.Count; i++)
                sb.Append(spans[i].Text);
            text = sb.ToString();
        }

        var n = text.Length;
        var maxWidth = opts.MaxWidth;
        var maxLines = opts.MaxLines;
        var wrap = maxWidth is null ? TextWrap.None : (opts.Wrap ?? TextWrap.None);
        var overflow = opts.Overflow;

        var upemCache = new Dictionary<int, int>();
        double Scale(int instance, double size)
        {
            if (!upemCache.TryGetValue(instance, out var u))
            {
                u = shaper.Metrics(instance).Upem;
                upemCache[instance] = u;
            }
            return size / u;
        }

        var boundary = BuildGraphemeBoundaries(text);
        int NextBoundary(int i)
        {
            var j = i + 1;
            while (j < n && !boundary[j])
                j++;
            return Math.Min(j, n);
        }

        int Snap(int i)
        {
            var j = Math.Clamp(i, 0, n);
            while (j > 0 && !boundary[j])
                j--;
            return j;
        }

        // Shape each span between line separators; distribute each cluster's advance across its graphemes.
        var spanAt = new int[n];
        var advance = new double[n];
        var glyphs = new List<ScaledGlyph>();
        var offset = 0;

        for (var s = 0; s < spans.Count; s++)
        {
            var spanText = spans[s].Text;
            var spanStyle = styles[s];
            var shapeStyle = spanStyle.ToShapeStyle();
            spanAt.AsSpan(offset, spanText.Length).Fill(s);

            var pos = 0;
            while (pos < spanText.Length)
            {
                while (pos < spanText.Length && IsSeparator(spanText[pos]))
                    pos++;
                if (pos >= spanText.Length)
                    break;

                var chunkStart = pos;
                while (pos < spanText.Length && !IsSeparator(spanText[pos]))
                    pos++;

                var chunk = spanText.Substring(chunkStart, pos - chunkStart);
                var from = offset + chunkStart;
                var to = offset + pos;
                var shaped = shaper.Shape(chunk, shapeStyle);
                if (shaped.Count == 0)
                    continue;

                var clusterAdvance = new Dictionary<int, double>();
                for (var gIdx = 0; gIdx < shaped.Count; gIdx++)
                {
                    var g = shaped[gIdx];
                    var k = Scale(g.Instance, spanStyle.Size);
                    var cluster = from + g.Cluster;
                    var adv = g.XAdvance * k;
                    glyphs.Add(new ScaledGlyph(
                        g with { Cluster = cluster },
                        s,
                        adv,
                        g.XOffset * k,
                        g.YOffset * k));
                    clusterAdvance[cluster] = clusterAdvance.GetValueOrDefault(cluster) + adv;
                }

                var starts = new int[clusterAdvance.Count];
                var idx = 0;
                foreach (var key in clusterAdvance.Keys)
                    starts[idx++] = key;
                Array.Sort(starts);

                var graphemeScratch = new List<int>(4);
                for (var c = 0; c < starts.Length; c++)
                {
                    var cStart = starts[c];
                    var cEnd = c + 1 < starts.Length ? starts[c + 1] : to;
                    graphemeScratch.Clear();
                    for (var i = cStart; i < cEnd; i++)
                    {
                        if (boundary[i])
                            graphemeScratch.Add(i);
                    }
                    if (graphemeScratch.Count == 0 && cStart < n)
                        graphemeScratch.Add(cStart);
                    if (graphemeScratch.Count == 0)
                        continue;

                    var share = clusterAdvance[cStart] / graphemeScratch.Count;
                    for (var gi = 0; gi < graphemeScratch.Count; gi++)
                        advance[graphemeScratch[gi]] += share;
                }
            }

            offset += spanText.Length;
        }

        var prefix = new double[n + 1];
        for (var i = 0; i < n; i++)
            prefix[i + 1] = prefix[i] + advance[i];

        double RangeWidth(int a, int b) => prefix[b] - prefix[a];
        int Trim(int a, int b)
        {
            var e = b;
            while (e > a && IsSpace(text[e - 1]))
                e--;
            return e;
        }

        int StopOf(LineBreak op, bool isEnd)
        {
            var b = op.Index;
            if (!op.Required || isEnd)
                return b;
            return b >= 2 && text[b - 1] == '\n' && text[b - 2] == '\r' ? b - 2 : b - 1;
        }

        var endOp = new LineBreak(n, Required: true);
        var breaks = LineBreaker.GetBreaks(text, style.Lang);
        var required = new List<LineBreak>();
        for (var i = 0; i < breaks.Count; i++)
        {
            if (breaks[i].Required)
                required.Add(breaks[i]);
        }

        var opportunities = new List<LineBreak>();
        if (wrap == TextWrap.None)
        {
            opportunities.AddRange(required);
            opportunities.Add(endOp);
        }
        else if (wrap == TextWrap.Word)
        {
            opportunities.AddRange(breaks);
            opportunities.Add(endOp);
        }
        else
        {
            var reqIdx = 0;
            for (var i = 1; i <= n; i++)
            {
                if (reqIdx < required.Count && required[reqIdx].Index == i)
                {
                    opportunities.Add(required[reqIdx++]);
                }
                else if (i < n && boundary[i] && !IsSeparator(text[i]))
                {
                    opportunities.Add(new LineBreak(i, Required: false));
                }
            }
            opportunities.Add(endOp);
        }

        // Greedy wrapping: keep the last opportunity that fits; split overlong unbreakable runs between graphemes.
        var lines = new List<LayoutLineState>();
        var limit = maxLines is { } ml ? Math.Max(0, ml) : int.MaxValue;
        var lineStart = 0;
        var fit = -1;

        for (var k = 0; k < opportunities.Count && lines.Count <= limit;)
        {
            var op = opportunities[k];
            var isEnd = k == opportunities.Count - 1;
            var stop = StopOf(op, isEnd);
            var visible = Trim(lineStart, stop);
            var fits = maxWidth is null || wrap == TextWrap.None || RangeWidth(lineStart, visible) <= maxWidth.Value + Epsilon;

            if (!fits && fit <= lineStart)
            {
                var cut = NextBoundary(lineStart);
                while (cut < visible && RangeWidth(lineStart, NextBoundary(cut)) <= maxWidth!.Value + Epsilon)
                    cut = NextBoundary(cut);

                if (cut >= visible)
                {
                    fits = true;
                }
                else
                {
                    lines.Add(new LayoutLineState { Start = lineStart, End = cut, VisibleEnd = cut, Soft = true });
                    lineStart = cut;
                    continue;
                }
            }

            if (fits)
            {
                if (op.Required)
                {
                    lines.Add(new LayoutLineState { Start = lineStart, End = stop, VisibleEnd = visible, Soft = false });
                    lineStart = op.Index;
                    fit = -1;
                }
                else
                {
                    fit = op.Index;
                }
                k++;
                continue;
            }

            lines.Add(new LayoutLineState { Start = lineStart, End = fit, VisibleEnd = Trim(lineStart, fit), Soft = true });
            lineStart = fit;
            fit = -1;
        }

        var omittedLines = lines.Count > limit;
        if (omittedLines)
            lines.RemoveRange(limit, lines.Count - limit);
        var truncated = omittedLines;

        int SpanAtOrZero(int index) => n == 0 ? 0 : spanAt[Math.Clamp(index, 0, n - 1)];

        double LineWidth(LayoutLineState line) =>
            line.Cut is { } cut
                ? RangeWidth(line.Start, cut.HeadEnd) + cut.Width + RangeWidth(cut.TailStart, line.VisibleEnd)
                : RangeWidth(line.Start, line.VisibleEnd);

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var over = maxWidth is not null && RangeWidth(line.Start, line.VisibleEnd) > maxWidth.Value + Epsilon;
            var last = omittedLines && i == lines.Count - 1;
            if (!over && !last)
                continue;

            truncated = true;
            if (overflow == TextOverflow.Clip)
                continue;

            var span = SpanAtOrZero(Math.Max(line.VisibleEnd - 1, line.Start));
            var spanStyle = styles[span];
            var ellipsis = shaper.Shape("…", spanStyle.ToShapeStyle());
            var ellipsisWidth = 0.0;
            for (var eIdx = 0; eIdx < ellipsis.Count; eIdx++)
                ellipsisWidth += ellipsis[eIdx].XAdvance * Scale(ellipsis[eIdx].Instance, spanStyle.Size);

            var budget = (maxWidth ?? double.PositiveInfinity) - ellipsisWidth + Epsilon;
            var headEnd = line.VisibleEnd;
            var tailStart = line.VisibleEnd;

            if (over && overflow == TextOverflow.EllipsisMiddle)
            {
                headEnd = line.Start;
                while (headEnd < line.VisibleEnd && RangeWidth(line.Start, NextBoundary(headEnd)) <= budget / 2.0)
                    headEnd = NextBoundary(headEnd);

                tailStart = headEnd;
                while (tailStart < line.VisibleEnd &&
                       RangeWidth(tailStart, line.VisibleEnd) > budget - RangeWidth(line.Start, headEnd))
                {
                    tailStart = NextBoundary(tailStart);
                }
            }
            else
            {
                while (headEnd > line.Start && RangeWidth(line.Start, Trim(line.Start, headEnd)) > budget)
                    headEnd = Snap(headEnd - 1);
                headEnd = Trim(line.Start, headEnd);
            }

            line.Cut = new LineCut(headEnd, tailStart, span, ellipsis, ellipsisWidth);
        }

        // Vertical metrics: the tallest span on the line determines its height and centered baseline.
        var lineCount = lines.Count;
        var tops = new double[lineCount];
        var heights = new double[lineCount];
        var ascents = new double[lineCount];
        var widths = new double[lineCount];
        var layoutWidth = 0.0;
        var y = 0.0;

        for (var l = 0; l < lineCount; l++)
        {
            var line = lines[l];
            var first = SpanAtOrZero(line.Start);
            var lastSpan = SpanAtOrZero(Math.Max(line.End - 1, line.Start));
            var h = 0.0;
            for (var s = first; s <= lastSpan; s++)
                h = Math.Max(h, styles[s].LineHeight);

            var asc = 0.0;
            for (var s = first; s <= lastSpan; s++)
            {
                var st = styles[s];
                var m = shaper.Metrics(shaper.Primary(st.ToShapeStyle()));
                var a = (m.Ascender * st.Size) / m.Upem;
                var d = (m.Descender * st.Size) / m.Upem;
                asc = Math.Max(asc, (h - (a + d)) / 2.0 + a);
            }

            tops[l] = y;
            heights[l] = h;
            ascents[l] = asc;
            y += h;

            var w = LineWidth(line);
            widths[l] = w;
            if (w > layoutWidth)
                layoutWidth = w;
        }

        var box = maxWidth ?? layoutWidth;
        var alignment = opts.Align switch
        {
            TextAlign.Center => 0.5,
            TextAlign.End => 1.0,
            _ => 0.0,
        };
        var xs = new double[lineCount];
        for (var l = 0; l < lineCount; l++)
            xs[l] = Math.Max(0.0, (box - widths[l]) * alignment);

        var outGlyphs = new List<PositionedGlyph>(glyphs.Count);
        var outLines = new TextLine[lineCount];

        for (var l = 0; l < lineCount; l++)
        {
            var line = lines[l];
            var baseline = tops[l] + ascents[l];
            var pen = xs[l];

            void Emit(ScaledGlyph g)
            {
                var size = styles[g.Span].Size;
                outGlyphs.Add(new PositionedGlyph(
                    g.Shaped.Instance,
                    g.Shaped.Glyph,
                    pen + g.Dx,
                    baseline - g.Dy,
                    size,
                    l,
                    g.Span));
                pen += g.Advance;
            }

            void EmitRange(int a, int b)
            {
                for (var gi = 0; gi < glyphs.Count; gi++)
                {
                    var g = glyphs[gi];
                    if (g.Shaped.Cluster >= a && g.Shaped.Cluster < b)
                        Emit(g);
                }
            }

            var cut = line.Cut;
            EmitRange(line.Start, cut?.HeadEnd ?? line.VisibleEnd);
            if (cut is not null)
            {
                var cutSize = styles[cut.Span].Size;
                for (var gi = 0; gi < cut.Glyphs.Count; gi++)
                {
                    var eg = cut.Glyphs[gi];
                    var k = Scale(eg.Instance, cutSize);
                    Emit(new ScaledGlyph(eg, cut.Span, eg.XAdvance * k, eg.XOffset * k, eg.YOffset * k));
                }
                EmitRange(cut.TailStart, line.VisibleEnd);
            }

            outLines[l] = new TextLine(baseline, widths[l], line.Start, line.End);
        }

        // Intrinsic widths honor the caller's requested wrap mode even when maxWidth is omitted.
        double WidestPiece(IReadOnlyList<LineBreak> ops)
        {
            var widest = 0.0;
            var from = 0;
            for (var i = 0; i < ops.Count; i++)
            {
                var stop = StopOf(ops[i], isEnd: false);
                widest = Math.Max(widest, RangeWidth(from, Trim(from, stop)));
                from = ops[i].Index;
            }
            widest = Math.Max(widest, RangeWidth(from, Trim(from, n)));
            return widest;
        }

        var maxContentWidth = WidestPiece(required);
        double minContentWidth;
        if (opts.Wrap == TextWrap.Anywhere)
        {
            minContentWidth = 0.0;
            for (var i = 0; i < advance.Length; i++)
            {
                if (advance[i] > minContentWidth)
                    minContentWidth = advance[i];
            }
        }
        else if (opts.Wrap == TextWrap.Word)
        {
            minContentWidth = WidestPiece(breaks);
        }
        else
        {
            minContentWidth = maxContentWidth;
        }

        return new TextLayout(
            layoutWidth,
            y,
            truncated,
            minContentWidth,
            maxContentWidth,
            outLines,
            [.. outGlyphs],
            n,
            boundary,
            prefix,
            [.. lines],
            tops,
            heights,
            xs);
    }

    internal static bool[] BuildGraphemeBoundaries(string text)
    {
        var boundary = new bool[text.Length + 1];
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            boundary[enumerator.ElementIndex] = true;
        boundary[text.Length] = true;
        return boundary;
    }

    private static bool IsSpace(char c) => c is ' ' or '\t';
    private static bool IsSeparator(char c) => c is '\n' or '\r' or '\u2028';
}

using System.Text;

namespace Icicle.Text.Tests;

public sealed class TextLayoutTests
{
    private sealed class StubShaper : ITextShaper
    {
        private static bool IsWide(uint cp) => cp >= 0x2E80;
        private static bool IsMark(uint cp) => cp is >= 0x0300 and <= 0x036F;

        public IReadOnlyList<ShapedGlyph> Shape(string text, ShapeStyle style)
        {
            var glyphs = new List<ShapedGlyph>(text.Length);
            for (var at = 0; at < text.Length;)
            {
                var c = text[at];
                uint cp;
                int step;
                if (char.IsHighSurrogate(c) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]))
                {
                    cp = (uint)char.ConvertToUtf32(c, text[at + 1]);
                    step = 2;
                }
                else
                {
                    cp = c;
                    step = 1;
                }

                glyphs.Add(new ShapedGlyph(
                    Instance: IsWide(cp) ? 2 : 1,
                    Glyph: (int)cp,
                    Cluster: at,
                    XAdvance: IsWide(cp) ? 1000 : IsMark(cp) ? 0 : 500,
                    XOffset: 0,
                    YOffset: IsMark(cp) ? 100 : 0));
                at += step;
            }
            return glyphs;
        }

        public FontMetrics Metrics(int instance) => new(
            Upem: 1000,
            Ascender: 800,
            Descender: 200,
            LineGap: 0,
            XHeight: 500,
            CapHeight: 700);

        public int Primary(ShapeStyle style) => 1;
    }

    private static readonly StubShaper Stub = new();
    private static readonly TextStyle BaseStyle = new("ui", Size: 10, LineHeight: 16);

    private static TextLayout Layout(string text, TextLayoutOptions? options = null) =>
        TextLayoutEngine.LayoutText(Stub, text, BaseStyle, options);

    private static TextLayoutOptions Word(double maxWidth, int? maxLines = null, TextOverflow overflow = TextOverflow.Ellipsis) =>
        new(MaxWidth: maxWidth, Wrap: TextWrap.Word, MaxLines: maxLines, Overflow: overflow);

    private static string[] Drawn(TextLayout layout)
    {
        var result = new string[layout.LineCount];
        for (var line = 0; line < layout.LineCount; line++)
        {
            var sb = new StringBuilder();
            foreach (var g in layout.Glyphs)
            {
                if (g.Line == line)
                    sb.Append(char.ConvertFromUtf32(g.Glyph));
            }
            result[line] = sb.ToString();
        }
        return result;
    }

    [Fact]
    public void UnwrappedTextIsOneLineAsWideAsAdvances()
    {
        var l = Layout("Hello 中文");
        Assert.Equal(["Hello 中文"], Drawn(l));
        Assert.Equal(50, l.Width);
        Assert.Equal(16, l.Height);
        Assert.Equal(1, l.LineCount);
        Assert.False(l.Truncated);
        Assert.Equal([new TextLine(11, 50, 0, 8)], l.Lines);
        Assert.Equal(new PositionedGlyph(1, 0x48, 0, 11, 10, 0, 0), l.Glyphs[0]);
        Assert.Equal(new PositionedGlyph(1, 0x65, 5, 11, 10, 0, 0), l.Glyphs[1]);
    }

    [Fact]
    public void WordWrapBreaksAfterSpacesAndHangsTrailingSpaces()
    {
        var l = Layout("Hello world foo", Word(30));
        Assert.Equal(["Hello", "world", "foo"], Drawn(l));
        Assert.Equal(
            [
                new TextLine(11, 25, 0, 6),
                new TextLine(27, 25, 6, 12),
                new TextLine(43, 15, 12, 15),
            ],
            l.Lines);
        Assert.Equal(25, l.Width);
        Assert.Equal(48, l.Height);
    }

    [Fact]
    public void OverlongWordBreaksBetweenGraphemes()
    {
        Assert.Equal(["a", "verylo", "ngword", "b"], Drawn(Layout("a verylongword b", Word(30))));
    }

    [Fact]
    public void ChineseWrapsBetweenCharsRespectingClosingPunctuation()
    {
        Assert.Equal(["中文排", "版，测", "试。"], Drawn(Layout("中文排版，测试。", Word(30))));
        Assert.Equal(["中文", "排", "版，", "测", "试。"], Drawn(Layout("中文排版，测试。", Word(20))));
    }

    [Fact]
    public void MixedTextWrapsBetweenChineseAndLatinWords()
    {
        Assert.Equal(["打开", "Scene面", "板"], Drawn(Layout("打开Scene面板", Word(40))));
    }

    [Fact]
    public void AnywhereWrapsAtAnyGrapheme()
    {
        Assert.Equal(["ab c", "def"], Drawn(Layout("ab cdef", new TextLayoutOptions(MaxWidth: 20, Wrap: TextWrap.Anywhere))));
    }

    [Fact]
    public void HardLineBreaksAndEmptyContentProduceExpectedLines()
    {
        var l = Layout("ab\ncd\r\n");
        Assert.Equal(["ab", "cd", ""], Drawn(l));
        Assert.Equal(
            [(0, 2), (3, 5), (7, 7)],
            l.Lines.Select(line => (line.Start, line.End)).ToArray());

        var empty = Layout("");
        Assert.Equal([new TextLine(11, 0, 0, 0)], empty.Lines);
        Assert.Equal(empty.Lines, TextLayoutEngine.LayoutText(Stub, Array.Empty<TextSpan>(), BaseStyle).Lines);
    }

    [Fact]
    public void EllipsisAndEllipsisMiddleTruncateProperly()
    {
        var l = Layout("Hello world", new TextLayoutOptions(MaxWidth: 30));
        Assert.Equal(["Hello…"], Drawn(l));
        Assert.Equal(30, l.Width);
        Assert.True(l.Truncated);

        Assert.Equal(["Hello wor…"], Drawn(Layout("Hello world", new TextLayoutOptions(MaxWidth: 52))));
        Assert.Equal(["Hello…"], Drawn(Layout("Hello world", new TextLayoutOptions(MaxWidth: 37))));
        Assert.Equal(["中文…"], Drawn(Layout("中文排版测试", new TextLayoutOptions(MaxWidth: 32))));

        var exact = Layout("Hello", new TextLayoutOptions(MaxWidth: 25));
        Assert.Equal(["Hello"], Drawn(exact));
        Assert.False(exact.Truncated);

        var mid = Layout("assets/textures/wood.png", new TextLayoutOptions(MaxWidth: 60, Overflow: TextOverflow.EllipsisMiddle));
        Assert.Equal(["asset…od.png"], Drawn(mid));
        Assert.Equal(60, mid.Width);
        Assert.True(mid.Truncated);
    }

    [Fact]
    public void OverflowingAnEarlierLineDoesNotEllipsizeAFittingLastLine()
    {
        var layout = Layout("abcdef\nx", new TextLayoutOptions(MaxWidth: 15));
        Assert.True(layout.Truncated);
        Assert.Equal(["ab…", "x"], Drawn(layout));
    }

    [Fact]
    public void MaxLinesAndClipOverflowBehaveCorrectly()
    {
        var l = Layout("one two three four", Word(40, maxLines: 2));
        Assert.Equal(["one two", "three…"], Drawn(l));
        Assert.Equal(2, l.LineCount);
        Assert.Equal(32, l.Height);
        Assert.True(l.Truncated);

        Assert.Equal(["one", "two…"], Drawn(Layout("one two three four", Word(30, maxLines: 2))));

        var fits = Layout("one two three", Word(40, maxLines: 2));
        Assert.Equal(["one two", "three"], Drawn(fits));
        Assert.False(fits.Truncated);

        var clipped = Layout("one two three four", Word(40, maxLines: 2, overflow: TextOverflow.Clip));
        Assert.Equal(["one two", "three"], Drawn(clipped));
        Assert.True(clipped.Truncated);

        var wideClip = Layout("Hello world", new TextLayoutOptions(MaxWidth: 30, Overflow: TextOverflow.Clip));
        Assert.Equal(["Hello world"], Drawn(wideClip));
        Assert.Equal(55, wideClip.Width);
        Assert.True(wideClip.Truncated);
    }

    [Fact]
    public void MinAndMaxContentWidthsMatchWrapMode()
    {
        const string text = "Hello wonderful world\nok";
        var word = Layout(text, new TextLayoutOptions(Wrap: TextWrap.Word));
        Assert.Equal(45, word.MinContentWidth);
        Assert.Equal(105, word.MaxContentWidth);

        Assert.Equal(5, Layout(text, new TextLayoutOptions(Wrap: TextWrap.Anywhere)).MinContentWidth);
        Assert.Equal(105, Layout(text).MinContentWidth);
        Assert.Equal(20, Layout("中文排版，", new TextLayoutOptions(Wrap: TextWrap.Word)).MinContentWidth);
    }

    [Fact]
    public void CaretHitTestAndSelectionHandleWrappingGraphemesAndEmojiSurrogates()
    {
        var wrapped = Layout("Hello world", Word(30));
        Assert.Equal(new TextRect(0, 0, 1, 16), wrapped.CaretRect(0));
        Assert.Equal(new TextRect(15, 0, 1, 16), wrapped.CaretRect(3));
        Assert.Equal(new TextRect(0, 16, 1, 16), wrapped.CaretRect(6));
        Assert.Equal(new TextRect(25, 16, 1, 16), wrapped.CaretRect(11));
        Assert.Equal(wrapped.CaretRect(11), wrapped.CaretRect(99));

        Assert.Equal(2, wrapped.HitTest(12, 4));
        Assert.Equal(3, wrapped.HitTest(13, 4));
        Assert.Equal(0, wrapped.HitTest(-5, -5));
        Assert.Equal(5, wrapped.HitTest(100, 4));
        Assert.Equal(6, wrapped.HitTest(1, 20));
        Assert.Equal(11, wrapped.HitTest(100, 100));

        var sel = wrapped.SelectionRects(3, 8);
        Assert.Equal([new TextRect(15, 0, 15, 16), new TextRect(0, 16, 10, 16)], sel);
        Assert.Equal(sel, wrapped.SelectionRects(8, 3));
        Assert.Empty(wrapped.SelectionRects(4, 4));

        // Combining acute (e + U+0301) and surrogate-pair emoji with skin-tone modifier (👍🏽 = 4 UTF-16 code units).
        var complex = Layout("e\u0301x👍🏽y");
        Assert.Equal(complex.CaretRect(0), complex.CaretRect(1));
        Assert.Equal(2, complex.HitTest(5, 0));
        Assert.Equal(10, complex.CaretRect(4).X);
        Assert.Equal(10, complex.CaretRect(5).X);
        Assert.Equal(3, complex.HitTest(15, 0));
        Assert.Equal(7, complex.HitTest(21, 0));
        Assert.Equal(0x0301, complex.Glyphs[1].Glyph);
        Assert.Equal(5, complex.Glyphs[1].X);
        Assert.Equal(10, complex.Glyphs[1].Y);
    }

    [Fact]
    public void CaretAndHitTestSkipMiddleEllipsisCutRegion()
    {
        var l = Layout("assets/textures/wood.png", new TextLayoutOptions(MaxWidth: 60, Overflow: TextOverflow.EllipsisMiddle));
        Assert.Equal(25, l.CaretRect(5).X);
        Assert.Equal(30, l.CaretRect(10).X);
        Assert.Equal(30, l.CaretRect(18).X);
        Assert.Equal(60, l.CaretRect(24).X);
        Assert.Equal(5, l.HitTest(27, 0));
        Assert.Equal(18, l.HitTest(31, 0));
    }

    [Fact]
    public void RichSpansShapeWithOwnStyleDecorationAndTallestLineHeight()
    {
        var spans = new[]
        {
            new TextSpan("ab", Decoration: TextDecoration.Underline),
            new TextSpan("cde", Style: new TextStyleOverride(Size: 20, LineHeight: 24), Decoration: TextDecoration.Composition),
        };
        var l = TextLayoutEngine.LayoutText(Stub, spans, BaseStyle, new TextLayoutOptions(MaxWidth: 30));

        Assert.Equal(
            [("a", 0.0, 10.0, 0), ("b", 5.0, 10.0, 0), ("c", 10.0, 20.0, 1), ("…", 20.0, 20.0, 1)],
            l.Glyphs.Select(g => (char.ConvertFromUtf32(g.Glyph), g.X, g.Size, g.Span)).ToArray());
        Assert.Equal(18, l.Lines[0].Baseline);
        Assert.Equal(24, l.Height);
        Assert.Equal(TextDecoration.Underline, spans[0].Decoration);
        Assert.Equal(TextDecoration.Composition, spans[1].Decoration);
    }

    [Fact]
    public void AlignmentPlacesEachLineInMaxWidthOrWidestLine()
    {
        Assert.Equal(42.5, Layout("abc", new TextLayoutOptions(MaxWidth: 100, Align: TextAlign.Center)).Glyphs[0].X);
        Assert.Equal(85, Layout("abc", new TextLayoutOptions(MaxWidth: 100, Align: TextAlign.End)).Glyphs[0].X);
        Assert.Equal(10, Layout("a\nabc", new TextLayoutOptions(Align: TextAlign.End)).Glyphs[0].X);
    }
}

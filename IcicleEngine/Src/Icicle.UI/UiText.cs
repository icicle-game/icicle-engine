using System.Text;
using Icicle.Text;

namespace Icicle.UI;

// Excludes private lazy-cache fields from synthesized C# record equality and hash codes.
internal struct IgnoredCacheField<T> : IEquatable<IgnoredCacheField<T>>
{
    public T? Value;
    public bool Equals(IgnoredCacheField<T> other) => true;
    public override bool Equals(object? obj) => obj is IgnoredCacheField<T>;
    public override int GetHashCode() => 0;
}

/// <summary>Text attached to a UI node: plain string or rich spans, style, and wrapping/truncation options.</summary>
public sealed record UiText
{
    private sealed class CachedLayout(
        UiText owner,
        TextEngine engine,
        int revision,
        double? maxWidth,
        string? lang,
        TextLayout layout)
    {
        public readonly UiText Owner = owner;
        public readonly WeakReference<TextEngine> Engine = new(engine);
        public readonly int Revision = revision;
        public readonly double? MaxWidth = maxWidth;
        public readonly string? Lang = lang;
        public readonly TextLayout Layout = layout;
    }

    private IgnoredCacheField<CachedLayout> _cachedLayout;

    public string? Text { get; init; }
    public IReadOnlyList<TextSpan>? Spans { get; init; }
    public TextStyle Style { get; init; }
    public bool Verbatim { get; init; }
    public TextWrap? Wrap { get; init; }
    public int? MaxLines { get; init; }
    public TextOverflow Overflow { get; init; } = TextOverflow.Ellipsis;
    public TextAlign Align { get; init; } = TextAlign.Start;

    public UiText(
        string content,
        TextStyle style,
        bool Verbatim = false,
        TextWrap? Wrap = null,
        int? MaxLines = null,
        TextOverflow Overflow = TextOverflow.Ellipsis,
        TextAlign Align = TextAlign.Start)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(style);
        Text = content;
        Style = style;
        this.Verbatim = Verbatim;
        this.Wrap = Wrap;
        this.MaxLines = MaxLines;
        this.Overflow = Overflow;
        this.Align = Align;
    }

    public UiText(
        IReadOnlyList<TextSpan> spans,
        TextStyle style,
        bool Verbatim = false,
        TextWrap? Wrap = null,
        int? MaxLines = null,
        TextOverflow Overflow = TextOverflow.Ellipsis,
        TextAlign Align = TextAlign.Start)
    {
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(style);
        Spans = spans;
        Style = style;
        this.Verbatim = Verbatim;
        this.Wrap = Wrap;
        this.MaxLines = MaxLines;
        this.Overflow = Overflow;
        this.Align = Align;
    }

    /// <summary>Concatenated plain string of <see cref="Text"/> or <see cref="Spans"/>.</summary>
    public string PlainText
    {
        get
        {
            if (Text is not null)
            {
                return Text;
            }
            if (Spans is null || Spans.Count == 0)
            {
                return string.Empty;
            }
            if (Spans.Count == 1)
            {
                return Spans[0].Text;
            }
            var sb = new StringBuilder();
            for (var i = 0; i < Spans.Count; i++)
            {
                sb.Append(Spans[i].Text);
            }
            return sb.ToString();
        }
    }

    /// <summary>Lays out <paramref name="text"/> at <paramref name="maxWidth"/>; falls back to <paramref name="locale"/> when style lacks a lang.</summary>
    public static TextLayout LayoutUiText(TextEngine engine, UiText text, double? maxWidth, string? locale = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(text);
        var lang = text.Style.Lang ?? locale;
        var revision = engine.Revision;
        var cached = Volatile.Read(ref text._cachedLayout.Value);
        if (cached is not null
            && ReferenceEquals(cached.Owner, text)
            && cached.Engine.TryGetTarget(out var cachedEngine)
            && ReferenceEquals(cachedEngine, engine)
            && cached.Revision == revision
            && SameMaxWidth(cached.MaxWidth, maxWidth)
            && string.Equals(cached.Lang, lang, StringComparison.Ordinal))
        {
            return cached.Layout;
        }
        var style = text.Style.Lang is null && locale is not null
            ? text.Style with { Lang = locale }
            : text.Style;
        var options = new TextLayoutOptions(maxWidth, text.Wrap, text.MaxLines, text.Overflow, text.Align);
        var layout = text.Spans is not null
            ? engine.Layout(text.Spans, style, options)
            : engine.Layout(text.Text ?? string.Empty, style, options);
        Volatile.Write(ref text._cachedLayout.Value, new CachedLayout(text, engine, revision, maxWidth, lang, layout));
        return layout;
    }

    private static bool SameMaxWidth(double? a, double? b) =>
        a is { } av
            ? b is { } bv && (av == bv || (double.IsNaN(av) && double.IsNaN(bv)))
            : !b.HasValue;

    /// <summary>Creates a cached <see cref="LayoutMeasure"/> delegate for a text leaf node.</summary>
    public static LayoutMeasure UiTextMeasure(TextEngine engine, UiText text, string? locale = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(text);
        TextLayout? intrinsic = null;
        return (availableWidth, mode) =>
        {
            intrinsic ??= LayoutUiText(engine, text, null, locale);
            if (mode == MeasureMode.MinContent)
            {
                var min = intrinsic.MinContentWidth;
                return (min, LayoutUiText(engine, text, min, locale).Height);
            }
            if (mode == MeasureMode.MaxContent || !availableWidth.HasValue)
            {
                return (intrinsic.MaxContentWidth, intrinsic.Height);
            }
            var laid = LayoutUiText(engine, text, availableWidth.Value, locale);
            return (mode == MeasureMode.Exact ? availableWidth.Value : Math.Min(laid.Width, availableWidth.Value), laid.Height);
        };
    }
}

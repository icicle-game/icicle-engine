using System.Text;
using Icicle.Text;

namespace Icicle.UI;

/// <summary>Text attached to a UI node: plain string or rich spans, style, and wrapping/truncation options.</summary>
public sealed record UiText
{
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
        var style = lang is null ? text.Style : text.Style with { Lang = lang };
        var options = new TextLayoutOptions(maxWidth, text.Wrap, text.MaxLines, text.Overflow, text.Align);
        return text.Spans is not null
            ? engine.Layout(text.Spans, style, options)
            : engine.Layout(text.Text ?? string.Empty, style, options);
    }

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

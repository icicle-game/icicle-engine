using Icicle.Core;

namespace Icicle.Text;

/// <summary><see cref="Light"/> snaps outlines vertically via the auto-hinter; <see cref="None"/> leaves outlines unhinted.</summary>
public enum Hinting
{
    None = 0,
    Light = 1,
}

/// <summary>Where a loaded font face came from.</summary>
public enum FaceSource
{
    Bundled,
    System,
    Project,
}

/// <summary>Outcome of probing an untrusted font file before adding it to a family chain.</summary>
public enum ProbeVerdict
{
    Ok,
    Uncovered,
    Broken,
}

/// <summary>Where a line that is too long goes on in the next one.</summary>
public enum TextWrap
{
    None,
    /// <summary>Between two words.</summary>
    Word,
    /// <summary>At any letter.</summary>
    Anywhere,
}

public enum TextOverflow
{
    Clip,
    Ellipsis,
    EllipsisMiddle,
}

/// <summary>Where the lines of a text go in the width that they have.</summary>
public enum TextAlign
{
    /// <summary>At the left, also for a script that reads from right to left.</summary>
    Start,
    /// <summary>In the middle.</summary>
    Center,
    /// <summary>At the right.</summary>
    End,
}

public enum TextDecoration
{
    None,
    Underline,
    Composition,
}

/// <summary>Variation axis range in user units from an OpenType <c>fvar</c> table.</summary>
public readonly record struct FontAxisRange(double Min, double Default, double Max);

/// <summary>Parameters for shaping a run of text; sizes are logical pixels.</summary>
public sealed record ShapeStyle(
    string Family,
    double Size,
    double? Weight = null,
    IReadOnlyList<string>? Features = null,
    string? Lang = null);

/// <summary>One shaped glyph; advances and offsets are in font units of its instance's <c>Upem</c>.</summary>
public readonly record struct ShapedGlyph(
    int Instance,
    int Glyph,
    int Cluster,
    int XAdvance,
    int XOffset,
    int YOffset);

/// <summary>Vertical metrics in font units; <see cref="Descender"/> is positive below the baseline.</summary>
public readonly record struct FontMetrics(
    int Upem,
    int Ascender,
    int Descender,
    int LineGap,
    int XHeight,
    int CapHeight);

/// <summary>An 8-bit grayscale coverage bitmap relative to the pen position, in device pixels.</summary>
public sealed record RasterizedGlyph(
    int Width,
    int Height,
    int Left,
    int Top,
    byte[] Coverage);

/// <summary>A single loaded face as reported by <see cref="TextEngine.Report"/>.</summary>
public sealed record FaceReport(
    string Family,
    string Name,
    FaceSource Source,
    string? Path,
    string Sha256,
    IReadOnlyDictionary<string, FontAxisRange> Axes);

/// <summary>Underlying rasterizer/shaper library versions and binary digest.</summary>
public sealed record TextEngineVersionInfo(
    string Freetype,
    string Harfbuzz,
    string BackendSha256);

/// <summary>Diagnostic snapshot of the text engine, loaded faces, instance count, and missing code points.</summary>
public sealed record TextEngineReport(
    TextEngineVersionInfo Engine,
    IReadOnlyList<FaceReport> Faces,
    int Instances,
    IReadOnlyList<uint> Missing);

/// <summary>Host system font fallback lookup callback.</summary>
public delegate Task<HostFontFile?> FontFallback(uint codePoint);

/// <summary>How text is shaped and how tall its lines are; sizes are logical pixels.</summary>
public sealed record TextStyle(
    string Family,
    double Size,
    double LineHeight,
    double? Weight = null,
    IReadOnlyList<string>? Features = null,
    string? Lang = null)
{
    public ShapeStyle ToShapeStyle() => new(Family, Size, Weight, Features, Lang);
}

/// <summary>Per-span partial override applied on top of a layout's base <see cref="TextStyle"/>.</summary>
public sealed record TextStyleOverride(
    string? Family = null,
    double? Size = null,
    double? LineHeight = null,
    double? Weight = null,
    IReadOnlyList<string>? Features = null,
    string? Lang = null)
{
    public TextStyle ApplyTo(TextStyle baseStyle) => new(
        Family ?? baseStyle.Family,
        Size ?? baseStyle.Size,
        LineHeight ?? baseStyle.LineHeight,
        Weight ?? baseStyle.Weight,
        Features ?? baseStyle.Features,
        Lang ?? baseStyle.Lang);
}

/// <summary>A run of text with optional style override and decoration.</summary>
public sealed record TextSpan(
    string Text,
    TextStyleOverride? Style = null,
    TextDecoration Decoration = TextDecoration.None);

/// <summary>Wrapping, truncation, and alignment options for text layout.</summary>
public readonly record struct TextLayoutOptions(
    double? MaxWidth = null,
    TextWrap? Wrap = null,
    int? MaxLines = null,
    TextOverflow Overflow = TextOverflow.Ellipsis,
    TextAlign Align = TextAlign.Start)
{
    public TextLayoutOptions()
        : this(null, null, null, TextOverflow.Ellipsis, TextAlign.Start)
    {
    }
}

/// <summary>Axis-aligned rectangle in logical pixels.</summary>
public readonly record struct TextRect(double X, double Y, double Width, double Height);

/// <summary>A laid-out line; <see cref="Start"/> and <see cref="End"/> are UTF-16 indices before any line separator.</summary>
public readonly record struct TextLine(double Baseline, double Width, int Start, int End);

/// <summary>A glyph positioned in logical pixels relative to the layout's top-left corner.</summary>
public readonly record struct PositionedGlyph(
    int Instance,
    int Glyph,
    double X,
    double Y,
    double Size,
    int Line,
    int Span);

/// <summary>Minimal shaper surface required by <see cref="TextLayoutEngine"/>.</summary>
public interface ITextShaper
{
    IReadOnlyList<ShapedGlyph> Shape(string text, ShapeStyle style);
    FontMetrics Metrics(int instance);
    int Primary(ShapeStyle style);
}

/// <summary>Raised by a raster backend when a font triggers an isolated runtime trap and needs eviction/rebuild.</summary>
public sealed class TextBackendTrapException : Exception
{
    public TextBackendTrapException(string message) : base(message) { }
    public TextBackendTrapException(string message, Exception innerException) : base(message, innerException) { }
}

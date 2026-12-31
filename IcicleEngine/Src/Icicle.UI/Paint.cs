using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.UI.Tokens;

namespace Icicle.UI;

/// <summary>Rectangle in device pixels: <c>(X, Y, Width, Height)</c>.</summary>
public readonly record struct DeviceRect(double X, double Y, double Width, double Height);

/// <summary>Point in device pixels.</summary>
public readonly record struct DevicePoint(double X, double Y);

/// <summary>Corner radii: top-left, top-right, bottom-right, bottom-left.</summary>
public readonly record struct Radii(double TopLeft, double TopRight, double BottomRight, double BottomLeft)
{
    public static readonly Radii Zero = new(0.0, 0.0, 0.0, 0.0);

    /// <summary>The same at all four corners, in logical pixels; a plain number means the same.</summary>
    public static Radii All(double value) => new(value, value, value, value);

    public static implicit operator Radii(double all) => All(all);

    public bool IsZero => TopLeft == 0.0 && TopRight == 0.0 && BottomRight == 0.0 && BottomLeft == 0.0;
}

/// <summary>Four-component tuple: side widths <c>(Top, Right, Bottom, Left)</c> or UV rect <c>(U0, V0, U1, V1)</c>.</summary>
public readonly record struct Sides(double Top, double Right, double Bottom, double Left)
{
    public static readonly Sides Zero = new(0.0, 0.0, 0.0, 0.0);
    public static readonly Sides UnitUv = new(0.0, 0.0, 1.0, 1.0);

    public double U0 => Top;
    public double V0 => Right;
    public double U1 => Bottom;
    public double V1 => Left;

    public static Sides All(double value) => new(value, value, value, value);

    public static implicit operator Sides(double all) => All(all);

    public bool HasAnyPositive => Top > 0.0 || Right > 0.0 || Bottom > 0.0 || Left > 0.0;
}

/// <summary>Clip region in device pixels: axis-aligned rectangle and corner radii.</summary>
public readonly record struct UiClip(DeviceRect Rect, Radii Radii);

/// <summary>Inside border widths and color.</summary>
public readonly record struct UiBorder(Sides Widths, UiColor Color);

/// <summary>Outer focus/highlight ring drawn <see cref="Offset"/> outside a node's box.</summary>
public readonly record struct UiOutline(double Width, double Offset, UiColor Color);

/// <summary>Gradient color stop with <see cref="Offset"/> in <c>[0, 1]</c>.</summary>
public readonly record struct UiColorStop(double Offset, UiColor Color);

public enum UiGradientKind : byte
{
    Linear,
    Radial,
}

public enum UiGradientSpace : byte
{
    Oklab,
    Srgb,
}

/// <summary>
/// Gradient fill interpolated in Oklab unless <see cref="Space"/> is <see cref="UiGradientSpace.Srgb"/>.
/// Linear angles are CSS degrees (0 up, 90 right); radial center and radius are box fractions.
/// </summary>
public sealed record UiGradient(
    UiGradientKind Kind,
    double Angle,
    (double X, double Y) Center,
    (double X, double Y) Radius,
    IReadOnlyList<UiColorStop> Stops,
    UiGradientSpace Space = UiGradientSpace.Oklab)
{
    /// <summary>
    /// Colors that change along a line; <paramref name="angle"/> is where it goes in degrees, 0 up and 90 to the right, and each
    /// stop says from 0 to 1 where on it a color is reached.
    /// </summary>
    public static UiGradient Linear(
        double angle,
        IReadOnlyList<UiColorStop> stops,
        UiGradientSpace space = UiGradientSpace.Oklab)
    {
        ArgumentNullException.ThrowIfNull(stops);
        return new UiGradient(UiGradientKind.Linear, angle, (0.0, 0.0), (0.0, 0.0), stops, space);
    }

    public static UiGradient Radial(
        (double X, double Y) center,
        (double X, double Y) radius,
        IReadOnlyList<UiColorStop> stops,
        UiGradientSpace space = UiGradientSpace.Oklab)
    {
        ArgumentNullException.ThrowIfNull(stops);
        return new UiGradient(UiGradientKind.Radial, 0.0, center, radius, stops, space);
    }
}

/// <summary>A solid <see cref="UiColor"/> or <see cref="UiGradient"/> fill.</summary>
public readonly record struct UiFill
{
    public UiColor Color { get; }
    public UiGradient? Gradient { get; }
    public bool IsGradient => Gradient is not null;

    public UiFill(UiColor color)
    {
        Color = color;
        Gradient = null;
    }

    public UiFill(UiGradient gradient)
    {
        ArgumentNullException.ThrowIfNull(gradient);
        Color = UiColor.Transparent;
        Gradient = gradient;
    }

    public static implicit operator UiFill(UiColor color) => new(color);
    public static implicit operator UiFill(UiGradient gradient) => new(gradient);
}

/// <summary>Box-shadow layer snapped to device pixels.</summary>
public readonly record struct DeviceShadow(
    double X,
    double Y,
    double Blur,
    double Spread,
    UiColor Color,
    bool Inset);

/// <summary>Shader primitive kind packed in the low byte of instance slot <c>f.x</c>.</summary>
public enum UiPrimitive : byte
{
    Rect = 0,
    Glyph = 1,
    Image = 2,
    Shadow = 3,
    Segment = 4,
    Bezier = 5,
    Backdrop = 6,
}

/// <summary>Bit flags for <see cref="UiPrimitive.Image"/> instances.</summary>
[Flags]
public enum UiImageFlag : uint
{
    None = 0,
    Nearest = 1,
    Opaque = 2,
    NineSlice = 4,
}

/// <summary>Union of a list's backdrop boxes, its largest blur radius, and its first backdrop index.</summary>
public readonly record struct UiBackdropArea(int First, DeviceRect Rect, double Radius);

/// <summary>Region of a view copied for backdrop blur and the dual-filter pyramid depth.</summary>
public readonly record struct UiBackdropCapture(DeviceRect Rect, int Levels);

/// <summary>Contiguous run of instances issued in one draw call sharing an optional image texture.</summary>
public sealed class UiBatch(int first, int count, IGpuTexture? texture)
{
    public int First { get; } = first;
    public int Count { get; set; } = count;
    public IGpuTexture? Texture { get; set; } = texture;
}

/// <summary>Optional parameters when appending an image instance.</summary>
public readonly record struct UiImageInstance(
    Radii? Radii = null,
    Sides? Uv = null,
    UiColor? Tint = null,
    int Clip = 0,
    UiImageFlag Flags = UiImageFlag.None,
    Sides? NineSlice = null,
    (double Width, double Height)? Size = null);

/// <summary>Reference to another App's offscreen Window Texture.</summary>
public readonly record struct UiWindowTextureRef(string App, string Window);

/// <summary>What an image node shows: an explicit texture, a Window Texture, or uploaded RGBA pixels.</summary>
public sealed record UiImageSource
{
    public IGpuTexture? Texture { get; }
    public UiWindowTextureRef? WindowTexture { get; }
    public RgbaImage? Pixels { get; }
    public string? CacheKey { get; }

    private UiImageSource(IGpuTexture? texture, UiWindowTextureRef? windowTexture, RgbaImage? pixels, string? cacheKey)
    {
        Texture = texture;
        WindowTexture = windowTexture;
        Pixels = pixels;
        CacheKey = cacheKey;
    }

    public static UiImageSource FromTexture(IGpuTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return new UiImageSource(texture, null, null, null);
    }

    public static UiImageSource FromWindowTexture(string app, string window)
    {
        ArgumentException.ThrowIfNullOrEmpty(app);
        ArgumentException.ThrowIfNullOrEmpty(window);
        return new UiImageSource(null, new UiWindowTextureRef(app, window), null, null);
    }

    /// <summary>
    /// A picture that the game made; <paramref name="cacheKey"/> is its name, and other pixels need another name, because a
    /// picture that is on the screen is not read again.
    /// </summary>
    public static UiImageSource FromPixels(RgbaImage pixels, string cacheKey)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);
        return new UiImageSource(null, null, pixels, cacheKey);
    }
}

/// <summary>How a picture fills a node of another shape.</summary>
public enum UiImageFit : byte
{
    /// <summary>It is stretched to the size of the node.</summary>
    Fill,
    /// <summary>All of it is visible, with room left on two sides.</summary>
    Contain,
    /// <summary>It fills the node, and what sticks out is cut off.</summary>
    Cover,
    /// <summary>It keeps its own size, in the middle.</summary>
    None,
}

/// <summary>How a picture looks when it is not drawn at its own size.</summary>
public enum UiImageSampling : byte
{
    /// <summary>Sharp where its pixels meet those of the screen exactly, smooth elsewhere.</summary>
    Auto,
    /// <summary>Smooth.</summary>
    Linear,
    /// <summary>With hard pixels, for pixel art.</summary>
    Nearest,
}

/// <summary>Nine-slice border insets in texels relative to the source texture.</summary>
public readonly record struct UiNineSlice(
    double Left,
    double Top,
    double Right,
    double Bottom,
    double? TexWidth = null,
    double? TexHeight = null);

/// <summary>Image painted inside a node's box over its background.</summary>
public sealed record UiImage(
    UiImageSource Source,
    UiImageFit Fit = UiImageFit.Fill,
    UiImageSampling Sampling = UiImageSampling.Auto,
    bool Opaque = false,
    UiColor? Tint = null,
    UiNineSlice? NineSlice = null);

/// <summary>Resolves an <see cref="UiImageSource"/> to a GPU texture for the current frame.</summary>
public interface IUiImageResolver
{
    IGpuTexture? Resolve(UiImageSource source);
}

/// <summary>Result of fitting a texture of texel dimensions into a device-pixel box.</summary>
public readonly record struct FittedImage(DeviceRect Rect, Sides Uv, bool TexelExact);

/// <summary>Device-pixel snapping, corner-radius fitting, rounded-clip intersection, and backdrop capture math.</summary>
public static class UiPaint
{
    public const int InstanceBytes = 128;
    public const int MaxStops = 16;

    // Matches JS Math.round (half toward +infinity), avoiding -0.0.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static double JsRound(double v)
    {
        var r = Math.Floor(v + 0.5);
        return r == 0.0 ? 0.0 : r;
    }

    /// <summary>Rounds each edge independently so adjacent boxes share device edges; positive sizes stay &gt;= 1 px.</summary>
    public static DeviceRect SnapRect(double x, double y, double w, double h, double scale)
    {
        var x0 = JsRound(x * scale);
        var y0 = JsRound(y * scale);
        var dw = JsRound((x + w) * scale) - x0;
        var dh = JsRound((y + h) * scale) - y0;
        return new DeviceRect(x0, y0, w > 0.0 ? Math.Max(1.0, dw) : 0.0, h > 0.0 ? Math.Max(1.0, dh) : 0.0);
    }

    /// <summary>Snaps stroke width to whole device pixels, rounding halves toward zero, minimum 1 when non-zero.</summary>
    public static double SnapStroke(double w, double scale) =>
        w == 0.0 ? 0.0 : Math.Max(1.0, Math.Ceiling(w * scale - 0.5));

    /// <summary>Snaps axis-aligned lines to pixel centers for odd stroke widths and pixel edges for even widths.</summary>
    public static (DevicePoint P0, DevicePoint P1) SnapLine(DevicePoint p0, DevicePoint p1, double width, double scale)
    {
        double Across(double v) =>
            width % 2.0 == 1.0 ? JsRound(v * scale - 0.5) + 0.5 : JsRound(v * scale);

        if (p0.Y == p1.Y)
        {
            var y = Across(p0.Y);
            return (new DevicePoint(JsRound(p0.X * scale), y), new DevicePoint(JsRound(p1.X * scale), y));
        }
        if (p0.X == p1.X)
        {
            var x = Across(p0.X);
            return (new DevicePoint(x, JsRound(p0.Y * scale)), new DevicePoint(x, JsRound(p1.Y * scale)));
        }
        return (new DevicePoint(p0.X * scale, p0.Y * scale), new DevicePoint(p1.X * scale, p1.Y * scale));
    }

    /// <summary>Uniformly shrinks overlapping radii along any side (CSS rule), then caps each at half the shorter side.</summary>
    public static Radii FitRadii(Radii radii, double w, double h)
    {
        static double Fit(double side, double a, double b) => a + b > side ? side / (a + b) : 1.0;

        var f = Math.Min(
            Math.Min(Fit(w, radii.TopLeft, radii.TopRight), Fit(w, radii.BottomLeft, radii.BottomRight)),
            Math.Min(Fit(h, radii.TopLeft, radii.BottomLeft), Fit(h, radii.TopRight, radii.BottomRight)));
        var cap = Math.Min(w, h) * 0.5;
        return new Radii(
            Math.Min(radii.TopLeft * f, cap),
            Math.Min(radii.TopRight * f, cap),
            Math.Min(radii.BottomRight * f, cap),
            Math.Min(radii.BottomLeft * f, cap));
    }

    /// <summary>
    /// Intersects <paramref name="rect"/> with <paramref name="parent"/>; each resulting corner keeps the
    /// largest radius from the clips whose corresponding corner lies within 0.5 device pixels.
    /// </summary>
    public static UiClip IntersectClip(UiClip? parent, DeviceRect rect, Radii radii)
    {
        if (parent is not { } p)
        {
            return new UiClip(rect, radii);
        }
        var ax0 = p.Rect.X;
        var ay0 = p.Rect.Y;
        var ax1 = ax0 + p.Rect.Width;
        var ay1 = ay0 + p.Rect.Height;
        var bx0 = rect.X;
        var by0 = rect.Y;
        var bx1 = bx0 + rect.Width;
        var by1 = by0 + rect.Height;
        var x0 = Math.Max(ax0, bx0);
        var y0 = Math.Max(ay0, by0);
        var x1 = Math.Min(ax1, bx1);
        var y1 = Math.Min(ay1, by1);

        static bool On(double cx, double cy, double ex, double ey) =>
            Math.Abs(cx - ex) <= 0.5 && Math.Abs(cy - ey) <= 0.5;

        var tl = Math.Max(On(ax0, ay0, x0, y0) ? p.Radii.TopLeft : 0.0, On(bx0, by0, x0, y0) ? radii.TopLeft : 0.0);
        var tr = Math.Max(On(ax1, ay0, x1, y0) ? p.Radii.TopRight : 0.0, On(bx1, by0, x1, y0) ? radii.TopRight : 0.0);
        var br = Math.Max(On(ax1, ay1, x1, y1) ? p.Radii.BottomRight : 0.0, On(bx1, by1, x1, y1) ? radii.BottomRight : 0.0);
        var bl = Math.Max(On(ax0, ay1, x0, y1) ? p.Radii.BottomLeft : 0.0, On(bx0, by1, x0, y1) ? radii.BottomLeft : 0.0);

        return new UiClip(
            new DeviceRect(x0, y0, Math.Max(0.0, x1 - x0), Math.Max(0.0, y1 - y0)),
            new Radii(tl, tr, br, bl));
    }

    /// <summary>Box occupied by an outer ring of <paramref name="width"/> offset outside <paramref name="rect"/>.</summary>
    public static UiClip OutlineRect(DeviceRect rect, Radii radii, double width, double offset)
    {
        var d = offset + width;
        return new UiClip(
            new DeviceRect(rect.X - d, rect.Y - d, rect.Width + 2.0 * d, rect.Height + 2.0 * d),
            new Radii(Grow(radii.TopLeft, d), Grow(radii.TopRight, d), Grow(radii.BottomRight, d), Grow(radii.BottomLeft, d)));
    }

    /// <summary>Snaps shadow offset and spread to whole device pixels while scaling blur smoothly.</summary>
    public static DeviceShadow SnapShadow(UiShadow shadow, double scale) => new(
        JsRound(shadow.X * scale),
        JsRound(shadow.Y * scale),
        shadow.Blur * scale,
        JsRound(shadow.Spread * scale),
        shadow.Color,
        shadow.Inset);

    /// <summary>Snapshot region expanded by 3 sigma (<c>1.5 * radius</c>) and dual-filter pyramid depth <c>[1, 6]</c>.</summary>
    public static UiBackdropCapture BackdropCapture(UiBackdropArea area, double width, double height)
    {
        var reach = 1.5 * area.Radius;
        var x0 = Math.Max(0.0, Math.Floor(area.Rect.X - reach));
        var y0 = Math.Max(0.0, Math.Floor(area.Rect.Y - reach));
        var x1 = Math.Min(width, Math.Ceiling(area.Rect.X + area.Rect.Width + reach));
        var y1 = Math.Min(height, Math.Ceiling(area.Rect.Y + area.Rect.Height + reach));
        var levels = Math.Clamp((int)Math.Ceiling(Math.Log2(area.Radius * 0.5)), 1, 6);
        return new UiBackdropCapture(new DeviceRect(x0, y0, Math.Max(0.0, x1 - x0), Math.Max(0.0, y1 - y0)), levels);
    }

    internal static double Grow(double r, double d) => r > 0.0 ? Math.Max(0.0, r + d) : 0.0;
    internal static double Shrink(double r, double d) => Math.Max(0.0, r - d);
}

/// <summary>Packed clip buffer (8 floats per clip); entry 0 is reserved for "no clip".</summary>
public sealed class UiClipList
{
    public const int FloatsPerClip = 8;

    private float[] _buffer = new float[FloatsPerClip * 16];

    public int Count { get; private set; } = 1;

    public ReadOnlySpan<float> Values => _buffer.AsSpan(0, Count * FloatsPerClip);

    public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(Values);

    public void Reset() => Count = 1;

    public int Add(UiClip clip)
    {
        var needed = (Count + 1) * FloatsPerClip;
        if (needed > _buffer.Length)
        {
            Array.Resize(ref _buffer, _buffer.Length * 2);
        }
        var o = Count * FloatsPerClip;
        var r = clip.Rect;
        var rad = clip.Radii;
        _buffer[o] = (float)r.X;
        _buffer[o + 1] = (float)r.Y;
        _buffer[o + 2] = (float)(r.X + r.Width);
        _buffer[o + 3] = (float)(r.Y + r.Height);
        _buffer[o + 4] = (float)rad.TopLeft;
        _buffer[o + 5] = (float)rad.TopRight;
        _buffer[o + 6] = (float)rad.BottomRight;
        _buffer[o + 7] = (float)rad.BottomLeft;
        return Count++;
    }
}

/// <summary>
/// Device-pixel UI instance stream packed strictly at 128 bytes (<c>8 × vec4f</c>) per instance,
/// with clip buffer, gradient stop buffer, and draw batches split only on image texture change or first backdrop.
/// </summary>
public sealed class UiInstanceList
{
    public const int InstanceBytes = UiPaint.InstanceBytes;
    public const int FloatsPerInstance = InstanceBytes / sizeof(float);
    public const int FloatsPerStop = 8;
    public const int MaxStops = UiPaint.MaxStops;

    private readonly List<UiBatch> _batches = [];
    private readonly HashSet<int> _glyphPages = [];
    private float[] _instances = new float[FloatsPerInstance * 64];
    private float[] _stops = new float[FloatsPerStop * 16];

    public UiClipList ClipList { get; } = new();
    public int Count { get; private set; }
    public int ClipCount => ClipList.Count;
    public int StopCount { get; private set; }
    public IReadOnlyList<UiBatch> Batches => _batches;
    public UiBackdropArea? BackdropArea { get; private set; }

    /// <summary>Glyph atlas pages sampled by the glyph instances in this list.</summary>
    internal HashSet<int> GlyphPages => _glyphPages;

    // A tree knows the device viewport while it paints. Standalone lists are unbounded.
    internal (double Width, double Height)? Viewport { get; set; }

    private bool OutsideViewport(in DeviceRect box) =>
        Viewport is { } bounds && (box.X >= bounds.Width || box.Y >= bounds.Height ||
            box.X + box.Width <= 0 || box.Y + box.Height <= 0);

    public ReadOnlySpan<float> Instances => _instances.AsSpan(0, Count * FloatsPerInstance);
    public ReadOnlySpan<byte> InstanceBytesSpan => MemoryMarshal.AsBytes(Instances);
    public ReadOnlySpan<float> Clips => ClipList.Values;
    public ReadOnlySpan<float> Stops => _stops.AsSpan(0, StopCount * FloatsPerStop);
    public ReadOnlySpan<byte> StopBytesSpan => MemoryMarshal.AsBytes(Stops);

    public void Reset()
    {
        BackdropArea = null;
        Count = 0;
        ClipList.Reset();
        StopCount = 0;
        _batches.Clear();
        _glyphPages.Clear();
    }

    public int Clip(UiClip clip) => ClipList.Add(clip);

    public void Rect(
        DeviceRect box,
        Radii radii,
        UiFill fill,
        int clip = 0,
        UiBorder? border = null)
    {
        if (OutsideViewport(box)) return;
        var gradient = fill.Gradient;
        uint flags = gradient is null
            ? 0u
            : (gradient.Kind == UiGradientKind.Linear ? 1u : 2u)
              | (gradient.Space == UiGradientSpace.Srgb ? 4u : 0u)
              | 8u;
        var i = Push(UiPrimitive.Rect, flags, clip, null);
        SetSlot(i, 0, box.X, box.Y, box.Width, box.Height);
        SetSlot(i, 1, radii.TopLeft, radii.TopRight, radii.BottomRight, radii.BottomLeft);
        if (gradient is not null)
        {
            var start = (uint)StopCount;
            var count = (uint)AddStops(gradient);
            SetUInt(i, 22, start);
            SetUInt(i, 23, count);
            var geom = GradientGeometry(box, gradient);
            SetSlot(i, 6, geom.Top, geom.Right, geom.Bottom, geom.Left);
        }
        else
        {
            SetColor(i, 2, fill.Color);
        }
        if (border is { } b)
        {
            SetColor(i, 3, b.Color);
            SetSlot(i, 4, b.Widths.Top, b.Widths.Right, b.Widths.Bottom, b.Widths.Left);
        }
    }

    public void Glyph(DeviceRect box, Sides uv, UiColor color, int clip = 0, int page = 0)
    {
        if (OutsideViewport(box)) return;
        var i = Push(UiPrimitive.Glyph, 0u, clip, null);
        SetSlot(i, 0, box.X, box.Y, box.Width, box.Height);
        SetColor(i, 2, color);
        SetUInt(i, 22, (uint)page);
        SetSlot(i, 6, uv.Top, uv.Right, uv.Bottom, uv.Left);
        _glyphPages.Add(page);
    }

    public void Image(DeviceRect box, IGpuTexture texture, UiImageInstance options = default)
    {
        ArgumentNullException.ThrowIfNull(texture);
        var radii = options.Radii ?? Radii.Zero;
        var uv = options.Uv ?? Sides.UnitUv;
        var tint = options.Tint ?? UiColor.White;
        var nineSlice = options.NineSlice ?? Sides.Zero;
        var size = options.Size ?? (texture.Width, texture.Height);
        var i = Push(UiPrimitive.Image, (uint)options.Flags, options.Clip, texture);
        SetSlot(i, 0, box.X, box.Y, box.Width, box.Height);
        SetSlot(i, 1, radii.TopLeft, radii.TopRight, radii.BottomRight, radii.BottomLeft);
        SetColor(i, 2, tint);
        SetSlot(i, 4, nineSlice.Top, nineSlice.Right, nineSlice.Bottom, nineSlice.Left);
        SetSlot(i, 6, uv.Top, uv.Right, uv.Bottom, uv.Left);
        SetSlot(i, 7, size.Width, size.Height, 0.0, 0.0);
    }

    public void Segment(DevicePoint p0, DevicePoint p1, double width, UiColor color, int clip = 0, bool round = true)
    {
        var i = Push(UiPrimitive.Segment, round ? 1u : 0u, clip, null);
        SetSlot(i, 0, p0.X, p0.Y, p1.X, p1.Y);
        SetColor(i, 2, color);
        SetSlot(i, 6, width, 0.0, 0.0, 0.0);
    }

    public void Bezier(DevicePoint p0, DevicePoint p1, DevicePoint p2, double width, UiColor color, int clip = 0)
    {
        var i = Push(UiPrimitive.Bezier, 0u, clip, null);
        SetSlot(i, 0, p0.X, p0.Y, p2.X, p2.Y);
        SetSlot(i, 1, p1.X, p1.Y, 0.0, 0.0);
        SetColor(i, 2, color);
        SetSlot(i, 6, width, 0.0, 0.0, 0.0);
    }

    public void Shadow(DeviceRect box, Radii radii, DeviceShadow shadow, int clip = 0)
    {
        var d = shadow.Inset ? -shadow.Spread : shadow.Spread;
        var moved = new DeviceRect(
            box.X - d + shadow.X,
            box.Y - d + shadow.Y,
            Math.Max(0.0, box.Width + 2.0 * d),
            Math.Max(0.0, box.Height + 2.0 * d));
        var movedRadii = shadow.Inset
            ? new Radii(
                UiPaint.Shrink(radii.TopLeft, shadow.Spread),
                UiPaint.Shrink(radii.TopRight, shadow.Spread),
                UiPaint.Shrink(radii.BottomRight, shadow.Spread),
                UiPaint.Shrink(radii.BottomLeft, shadow.Spread))
            : new Radii(
                UiPaint.Grow(radii.TopLeft, shadow.Spread),
                UiPaint.Grow(radii.TopRight, shadow.Spread),
                UiPaint.Grow(radii.BottomRight, shadow.Spread),
                UiPaint.Grow(radii.BottomLeft, shadow.Spread));
        var sigma = shadow.Blur * 0.5;
        var i = Push(UiPrimitive.Shadow, shadow.Inset ? 1u : 0u, clip, null);
        var ab = shadow.Inset ? box : moved;
        var ar = shadow.Inset ? radii : movedRadii;
        var eb = shadow.Inset ? moved : box;
        var gr = shadow.Inset ? movedRadii : radii;
        SetSlot(i, 0, ab.X, ab.Y, ab.Width, ab.Height);
        SetSlot(i, 1, ar.TopLeft, ar.TopRight, ar.BottomRight, ar.BottomLeft);
        SetColor(i, 2, shadow.Color);
        if (shadow.Inset)
        {
            SetSlot(i, 3, box.X, box.Y, box.Width, box.Height);
        }
        else
        {
            SetSlot(i, 3, moved.X - 3.0 * sigma, moved.Y - 3.0 * sigma, moved.Width + 6.0 * sigma, moved.Height + 6.0 * sigma);
        }
        SetSlot(i, 4, eb.X, eb.Y, eb.Width, eb.Height);
        SetSlot(i, 6, gr.TopLeft, gr.TopRight, gr.BottomRight, gr.BottomLeft);
        SetSlot(i, 7, sigma, 0.0, 0.0, 0.0);
    }

    public void Backdrop(DeviceRect box, Radii radii, double radius, int clip = 0, double opacity = 1.0)
    {
        if (BackdropArea is not { } area)
        {
            BackdropArea = new UiBackdropArea(Count, box, radius);
        }
        else
        {
            var x = Math.Min(area.Rect.X, box.X);
            var y = Math.Min(area.Rect.Y, box.Y);
            var right = Math.Max(area.Rect.X + area.Rect.Width, box.X + box.Width);
            var bottom = Math.Max(area.Rect.Y + area.Rect.Height, box.Y + box.Height);
            BackdropArea = new UiBackdropArea(
                area.First,
                new DeviceRect(x, y, right - x, bottom - y),
                Math.Max(area.Radius, radius));
        }
        var i = Push(UiPrimitive.Backdrop, 0u, clip, null);
        SetSlot(i, 0, box.X, box.Y, box.Width, box.Height);
        SetSlot(i, 1, radii.TopLeft, radii.TopRight, radii.BottomRight, radii.BottomLeft);
        SetSlot(i, 2, 0.0, 0.0, 0.0, opacity);
    }

    private int AddStops(UiGradient gradient)
    {
        var stops = gradient.Stops;
        if (stops.Count > MaxStops)
        {
            throw new ArgumentException($"a gradient takes at most {MaxStops} stops", nameof(gradient));
        }
        var end = (StopCount + stops.Count) * FloatsPerStop;
        if (end > _stops.Length)
        {
            Array.Resize(ref _stops, Math.Max(end, _stops.Length * 2));
        }
        var srgb = gradient.Space == UiGradientSpace.Srgb;
        for (var k = 0; k < stops.Count; k++)
        {
            var stop = stops[k];
            double x, y, z, a;
            if (srgb)
            {
                (x, y, z, a) = stop.Color;
            }
            else
            {
                var lab = ColorMath.ToOklab(stop.Color);
                (x, y, z, a) = (lab.L, lab.A, lab.B, lab.Alpha);
            }
            var o = StopCount * FloatsPerStop;
            _stops[o] = (float)(x * a);
            _stops[o + 1] = (float)(y * a);
            _stops[o + 2] = (float)(z * a);
            _stops[o + 3] = (float)a;
            _stops[o + 4] = (float)stop.Offset;
            _stops[o + 5] = 0f;
            _stops[o + 6] = 0f;
            _stops[o + 7] = 0f;
            StopCount++;
        }
        return stops.Count;
    }

    private static Sides GradientGeometry(DeviceRect box, UiGradient gradient)
    {
        if (gradient.Kind == UiGradientKind.Radial)
        {
            return new Sides(
                box.X + gradient.Center.X * box.Width,
                box.Y + gradient.Center.Y * box.Height,
                gradient.Radius.X * box.Width,
                gradient.Radius.Y * box.Height);
        }
        var a = gradient.Angle * Math.PI / 180.0;
        var dx = Math.Sin(a);
        var dy = -Math.Cos(a);
        var half = (Math.Abs(box.Width * dx) + Math.Abs(box.Height * dy)) * 0.5;
        var cx = box.X + box.Width * 0.5;
        var cy = box.Y + box.Height * 0.5;
        return new Sides(cx - dx * half, cy - dy * half, cx + dx * half, cy + dy * half);
    }

    private int Push(UiPrimitive kind, uint flags, int clip, IGpuTexture? texture)
    {
        var i = Count++;
        if (Count * FloatsPerInstance > _instances.Length)
        {
            Array.Resize(ref _instances, _instances.Length * 2);
        }
        var baseOffset = i * FloatsPerInstance;
        _instances.AsSpan(baseOffset, FloatsPerInstance).Clear();
        SetUInt(i, 20, (uint)kind | (flags << 8));
        SetUInt(i, 21, (uint)clip);
        var last = _batches.Count > 0 ? _batches[^1] : null;
        if (last is not null &&
            i != BackdropArea?.First &&
            (texture is null || last.Texture is null || ReferenceEquals(last.Texture, texture)))
        {
            last.Count++;
            last.Texture ??= texture;
        }
        else
        {
            _batches.Add(new UiBatch(i, 1, texture));
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetSlot(int index, int slot, double a, double b, double c, double d)
    {
        var o = index * FloatsPerInstance + slot * 4;
        _instances[o] = (float)a;
        _instances[o + 1] = (float)b;
        _instances[o + 2] = (float)c;
        _instances[o + 3] = (float)d;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetColor(int index, int slot, UiColor color) =>
        SetSlot(index, slot, color.R, color.G, color.B, color.A);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetUInt(int index, int floatOffset, uint value) =>
        _instances[index * FloatsPerInstance + floatOffset] = BitConverter.UInt32BitsToSingle(value);
}

/// <summary>
/// Resolves explicit textures, Window Textures, and cached RGBA pixel uploads; uploads unused for
/// 120 frames are destroyed during <see cref="EndFrame"/>.
/// </summary>
public sealed class UiImageCache : IUiImageResolver, IDisposable
{
    public const int KeepFrames = 120;

    private sealed class UploadEntry(IGpuTexture texture, int drawn)
    {
        public IGpuTexture Texture { get; } = texture;
        public int Drawn { get; set; } = drawn;
    }

    private readonly IGpuDevice _device;
    private readonly Func<string, string, IGpuTexture?>? _windowTextures;
    private readonly Dictionary<string, UploadEntry> _uploads = new(StringComparer.Ordinal);
    private int _frame;

    public UiImageCache(IGpuDevice device, Func<string, string, IGpuTexture?>? windowTextures = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
        _windowTextures = windowTextures;
    }

    public int UploadCount => _uploads.Count;

    public IGpuTexture? Resolve(UiImageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Texture is not null)
        {
            return source.Texture;
        }
        if (source.WindowTexture is { } win)
        {
            return _windowTextures?.Invoke(win.App, win.Window);
        }
        var key = source.CacheKey!;
        if (!_uploads.TryGetValue(key, out var upload))
        {
            var pixels = source.Pixels!;
            var w = (uint)pixels.Width;
            var h = (uint)pixels.Height;
            var texture = _device.CreateTexture(new GpuTextureDescriptor
            {
                Label = $"icicle.ui.image:{key}",
                Size = new GpuExtent3D(w, h, 1),
                Format = GpuTextureFormat.Rgba8Unorm,
                Usage = GpuTextureUsage.TextureBinding | GpuTextureUsage.CopyDst,
            });
            _device.Queue.WriteTexture(
                new GpuTexelCopyTextureInfo { Texture = texture },
                pixels.Pixels,
                new GpuTexelCopyBufferLayout { BytesPerRow = w * 4 },
                new GpuExtent3D(w, h, 1));
            upload = new UploadEntry(texture, _frame);
            _uploads[key] = upload;
        }
        upload.Drawn = _frame;
        return upload.Texture;
    }

    /// <summary>Ends a frame, releasing uploads that have gone 120 frames without being drawn.</summary>
    public void EndFrame()
    {
        List<string>? expired = null;
        foreach (var (key, entry) in _uploads)
        {
            if (_frame - entry.Drawn >= KeepFrames)
            {
                entry.Texture.Destroy();
                entry.Texture.Dispose();
                expired ??= [];
                expired.Add(key);
            }
        }
        if (expired is not null)
        {
            foreach (var key in expired)
            {
                _uploads.Remove(key);
            }
        }
        _frame++;
    }

    public void Destroy()
    {
        foreach (var entry in _uploads.Values)
        {
            entry.Texture.Destroy();
            entry.Texture.Dispose();
        }
        _uploads.Clear();
    }

    public void Dispose() => Destroy();

    /// <summary>Computes the device-pixel destination rect, UV crop, and 1:1 texel alignment for <paramref name="fit"/>.</summary>
    public static FittedImage FitImage(DeviceRect box, double texWidth, double texHeight, UiImageFit fit)
    {
        var sx = box.Width / texWidth;
        var sy = box.Height / texHeight;
        switch (fit)
        {
            case UiImageFit.Contain:
                sx = sy = Math.Min(sx, sy);
                break;
            case UiImageFit.Cover:
                sx = sy = Math.Max(sx, sy);
                break;
            case UiImageFit.None:
                sx = sy = 1.0;
                break;
        }
        var x0 = UiPaint.JsRound(box.X + (box.Width - texWidth * sx) * 0.5);
        var y0 = UiPaint.JsRound(box.Y + (box.Height - texHeight * sy) * 0.5);
        var dw = UiPaint.JsRound(box.X + (box.Width + texWidth * sx) * 0.5) - x0;
        var dh = UiPaint.JsRound(box.Y + (box.Height + texHeight * sy) * 0.5) - y0;
        var left = Math.Max(box.X, x0);
        var top = Math.Max(box.Y, y0);
        var right = Math.Min(box.X + box.Width, x0 + dw);
        var bottom = Math.Min(box.Y + box.Height, y0 + dh);
        return new FittedImage(
            new DeviceRect(left, top, right - left, bottom - top),
            new Sides((left - x0) / dw, (top - y0) / dh, (right - x0) / dw, (bottom - y0) / dh),
            dw == texWidth && dh == texHeight);
    }
}

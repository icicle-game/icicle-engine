using System.Globalization;
using System.Text.RegularExpressions;

namespace Icicle.UI.Tokens;

/// <summary>OKLCH lightness <c>[0, 1]</c>, chroma, hue in degrees, and straight alpha.</summary>
public readonly record struct Oklch(double L, double C, double H, double A);

/// <summary>Oklab L, a, b coordinates and straight alpha.</summary>
public readonly record struct Oklab(double L, double A, double B, double Alpha);

/// <summary>OKLCH/Oklab conversion, color parsing/formatting, sRGB compositing, and WCAG 2 contrast.</summary>
public static partial class ColorMath
{
    private const double GamutEpsilon = 1e-7;

    [GeneratedRegex("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexPattern();

    [GeneratedRegex(
        @"^oklch\(\s*([+-]?(?:\d+\.?\d*|\.\d+))(%?)\s+([+-]?(?:\d+\.?\d*|\.\d+))\s+([+-]?(?:\d+\.?\d*|\.\d+))\s*(?:/\s*([+-]?(?:\d+\.?\d*|\.\d+))\s*)?\)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OklchPattern();

    private static (double R, double G, double B) OklchToLinear(double l, double c, double h)
    {
        var rad = h * Math.PI / 180.0;
        return OklabToLinear(l, c * Math.Cos(rad), c * Math.Sin(rad));
    }

    private static (double R, double G, double B) OklabToLinear(double l, double a, double b)
    {
        var lRoot = l + 0.3963377774 * a + 0.2158037573 * b;
        var mRoot = l - 0.1055613458 * a - 0.0638541728 * b;
        var sRoot = l - 0.0894841775 * a - 1.291485548 * b;
        var l3 = lRoot * lRoot * lRoot;
        var m3 = mRoot * mRoot * mRoot;
        var s3 = sRoot * sRoot * sRoot;
        return (
            4.0767416621 * l3 - 3.3077115913 * m3 + 0.2309699292 * s3,
            -1.2684380046 * l3 + 2.6097574011 * m3 - 0.3413193965 * s3,
            -0.0041960863 * l3 - 0.7034186147 * m3 + 1.707614701 * s3);
    }

    private static bool InGamut((double R, double G, double B) rgb) =>
        rgb.R >= -GamutEpsilon && rgb.R <= 1.0 + GamutEpsilon &&
        rgb.G >= -GamutEpsilon && rgb.G <= 1.0 + GamutEpsilon &&
        rgb.B >= -GamutEpsilon && rgb.B <= 1.0 + GamutEpsilon;

    private static double Encode(double v)
    {
        var x = Math.Clamp(v, 0.0, 1.0);
        return x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1.0 / 2.4) - 0.055;
    }

    private static double Decode(double v) =>
        v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    /// <summary>sRGB color for an OKLCH value; out-of-gamut colors keep L and H and bisect chroma down.</summary>
    public static UiColor FromOklch(double l, double c, double h, double alpha = 1.0)
    {
        var lightness = Math.Clamp(l, 0.0, 1.0);
        var rgb = OklchToLinear(lightness, c, h);
        if (!InGamut(rgb))
        {
            var lo = 0.0;
            var hi = c;
            rgb = OklchToLinear(lightness, 0.0, h);
            for (var i = 0; i < 32; i++)
            {
                var mid = (lo + hi) * 0.5;
                var candidate = OklchToLinear(lightness, mid, h);
                if (InGamut(candidate))
                {
                    lo = mid;
                    rgb = candidate;
                }
                else
                {
                    hi = mid;
                }
            }
        }
        return new UiColor(Encode(rgb.R), Encode(rgb.G), Encode(rgb.B), alpha);
    }

    /// <summary>Oklab coordinates of an sRGB color, preserving straight alpha.</summary>
    public static Oklab ToOklab(UiColor color)
    {
        var r = Decode(color.R);
        var g = Decode(color.G);
        var b = Decode(color.B);
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return new Oklab(
            0.2104542553 * l + 0.793617785 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.428592205 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.808675766 * s,
            color.A);
    }

    /// <summary>sRGB color for Oklab L, a, b with straight alpha, clamped per channel.</summary>
    public static UiColor FromOklab(double l, double a, double b, double alpha)
    {
        var (r, g, bl) = OklabToLinear(l, a, b);
        return new UiColor(Encode(r), Encode(g), Encode(bl), alpha);
    }

    /// <summary>OKLCH of an sRGB color (hue 0 for achromatic colors).</summary>
    public static Oklch ToOklch(UiColor color)
    {
        var (l, a, b, alpha) = ToOklab(color);
        var c = double.Hypot(a, b);
        var h = c < 1e-9 ? 0.0 : (Math.Atan2(b, a) * 180.0 / Math.PI + 360.0) % 360.0;
        return new Oklch(l, c, h, alpha);
    }

    /// <summary>Parses <c>#rgb</c>, <c>#rrggbb</c>, <c>#rrggbbaa</c>, <c>oklch(L C H)</c>, and <c>oklch(L C H / A)</c>.</summary>
    public static UiColor? ParseColor(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var s = text.Trim();
        var hexMatch = HexPattern().Match(s);
        if (hexMatch.Success)
        {
            var hex = hexMatch.Groups[1].Value;
            if (hex.Length == 3)
            {
                return new UiColor(
                    HexNibble(hex[0]) * 17 / 255.0,
                    HexNibble(hex[1]) * 17 / 255.0,
                    HexNibble(hex[2]) * 17 / 255.0,
                    1.0);
            }
            return new UiColor(
                HexByte(hex, 0) / 255.0,
                HexByte(hex, 2) / 255.0,
                HexByte(hex, 4) / 255.0,
                hex.Length == 8 ? HexByte(hex, 6) / 255.0 : 1.0);
        }

        var oklchMatch = OklchPattern().Match(s);
        if (!oklchMatch.Success)
        {
            return null;
        }

        var l = double.Parse(oklchMatch.Groups[1].ValueSpan, CultureInfo.InvariantCulture)
            / (oklchMatch.Groups[2].Length > 0 ? 100.0 : 1.0);
        var c = double.Parse(oklchMatch.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
        var h = double.Parse(oklchMatch.Groups[4].ValueSpan, CultureInfo.InvariantCulture);
        var a = oklchMatch.Groups[5].Success
            ? double.Parse(oklchMatch.Groups[5].ValueSpan, CultureInfo.InvariantCulture)
            : 1.0;
        return FromOklch(l, c, h, a);
    }

    /// <summary>Lowercase <c>#rrggbbaa</c> representation of an sRGB color.</summary>
    public static string ColorText(UiColor color) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"#{ToByte(color.R):x2}{ToByte(color.G):x2}{ToByte(color.B):x2}{ToByte(color.A):x2}");

    /// <summary>
    /// Formats <c>oklch(L C H)</c> (with <c>/ A</c> when translucent) using the fewest decimals
    /// (at least two for L and C, two fewer for H) that round-trip within <c>5e-5</c> per channel.
    /// </summary>
    public static string OklchText(UiColor color)
    {
        var (l, c, h, a) = ToOklch(color);
        var alpha = a < 1.0
            ? $" / {NormalizeZero(Math.Floor(a * 1000.0 + 0.5) / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)}"
            : string.Empty;
        var text = string.Empty;
        for (var p = 2; p <= 6; p++)
        {
            var fmt = $"F{p}";
            var hFmt = $"F{p - 2}";
            text = $"oklch({NormalizeZero(l).ToString(fmt, CultureInfo.InvariantCulture)} {NormalizeZero(c).ToString(fmt, CultureInfo.InvariantCulture)} {NormalizeZero(h).ToString(hFmt, CultureInfo.InvariantCulture)}{alpha})";
            var back = ParseColor(text);
            if (back is { } b &&
                Math.Abs(b.R - color.R) <= 5e-5 &&
                Math.Abs(b.G - color.G) <= 5e-5 &&
                Math.Abs(b.B - color.B) <= 5e-5 &&
                Math.Abs(b.A - color.A) <= 5e-5)
            {
                break;
            }
        }
        return text;
    }

    /// <summary>Decodes an sRGB color to linear RGB, preserving alpha.</summary>
    public static UiColor LinearColor(UiColor color) =>
        new(Decode(color.R), Decode(color.G), Decode(color.B), color.A);

    /// <summary>Returns the same color with a replaced straight alpha.</summary>
    public static UiColor WithAlpha(UiColor color, double alpha) => color with { A = alpha };

    /// <summary>Composites <paramref name="fg"/> (straight alpha) over <paramref name="bg"/> in sRGB space.</summary>
    public static UiColor Composite(UiColor fg, UiColor bg)
    {
        var a = fg.A;
        var outAlpha = a + bg.A * (1.0 - a);
        if (outAlpha <= 0.0)
        {
            return UiColor.Transparent;
        }
        var bgWeight = bg.A * (1.0 - a);
        return new UiColor(
            (fg.R * a + bg.R * bgWeight) / outAlpha,
            (fg.G * a + bg.G * bgWeight) / outAlpha,
            (fg.B * a + bg.B * bgWeight) / outAlpha,
            outAlpha);
    }

    /// <summary>WCAG 2 contrast ratio of <paramref name="fg"/> composited over opaque <paramref name="bg"/>.</summary>
    public static double ContrastRatio(UiColor fg, UiColor bg)
    {
        var a = RelativeLuminance(Composite(fg, bg));
        var b = RelativeLuminance(bg);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double RelativeLuminance(UiColor c) =>
        0.2126 * Decode(c.R) + 0.7152 * Decode(c.G) + 0.0722 * Decode(c.B);

    private static int ToByte(double v) => (int)Math.Floor(Math.Clamp(v, 0.0, 1.0) * 255.0 + 0.5);

    private static double NormalizeZero(double v) => v == 0.0 ? 0.0 : v;

    private static int HexNibble(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => throw new ArgumentOutOfRangeException(nameof(ch)),
    };

    private static int HexByte(string hex, int offset) =>
        (HexNibble(hex[offset]) << 4) | HexNibble(hex[offset + 1]);
}

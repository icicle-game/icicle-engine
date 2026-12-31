using System.Globalization;
using Icicle.Core;
using Icicle.UI;

namespace Icicle.Editor.Fields;

/// <summary>Formatting, stepping, clamping, and scrub parameters for a numeric field.</summary>
/// <param name="NoLimit">The value that stands for no limit at all: its box says so, and an emptied box sets it.</param>
public sealed record NumberSpec(
    bool Integer = false,
    string? Unit = null,
    double? Min = null,
    double? Max = null,
    double? SoftMin = null,
    double? SoftMax = null,
    double? Step = null,
    int? Decimals = null,
    double? NoLimit = null)
{
    public static readonly NumberSpec Default = new();
}

/// <summary>Scrub speed, modifier scaling, clamping, expression evaluation, and formatting for numeric fields.</summary>
public static class NumberFieldMath
{
    /// <summary>Evaluates a numeric field expression (delegating to <see cref="NumberExpressionEvaluator"/>).</summary>
    public static NumberExpressionResult Evaluate(string source, double? current = null, string? unit = null) =>
        NumberExpressionEvaluator.Evaluate(source, current, unit);

    /// <summary>How far one logical pixel of scrub moves a value starting at <paramref name="start"/> inside <paramref name="width"/> px.</summary>
    public static double ScrubSpeed(NumberSpec spec, double width, double start)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.SoftMin.HasValue && spec.SoftMax.HasValue)
            return (spec.SoftMax.Value - spec.SoftMin.Value) / Math.Max(width, 120.0);
        if (spec.Step.HasValue) return spec.Step.Value;
        if (spec.Unit is "°" or "°/s") return 1.0;
        if (spec.Integer) return 0.25;
        return 0.01 * Math.Max(1.0, Math.Abs(start));
    }

    /// <summary>Shift accelerates 10x; Ctrl refines to 0.1x.</summary>
    public static double ModifierFactor(InputModifier modifiers) =>
        ((modifiers & InputModifier.Shift) != 0 ? 10.0 : 1.0) *
        ((modifiers & InputModifier.Control) != 0 ? 0.1 : 1.0);

    /// <summary>Computes the settled value during a pointer scrub drag (clamped to soft and hard bounds).</summary>
    public static double ScrubValue(NumberSpec spec, double start, double delta, double speed)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return Settle(spec, Clamp(start + delta, spec.SoftMin, spec.SoftMax), speed);
    }

    /// <summary>Computes the settled value after typing (ignores soft bounds, enforces hard bounds and 32-bit float round-trip).</summary>
    public static double TypedValue(NumberSpec spec, double value)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var rounded = spec.Integer ? Math.Round(value, MidpointRounding.AwayFromZero) : value;
        return ValueCodec.ShortestF32((float)Clamp(rounded, spec.Min, spec.Max));
    }

    /// <summary>
    /// Steps <paramref name="value"/> by one Up (+1) or Down (-1) increment at the 120 px floor speed, an integer by at least 1.
    /// shortcut: keys step as the narrowest field scrubs; pass field width once key handlers measure it.
    /// </summary>
    public static double StepValue(NumberSpec spec, double value, int direction, InputModifier modifiers)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var sign = direction >= 0 ? 1.0 : -1.0;
        var speed = ScrubSpeed(spec, 120.0, value);
        if (spec.Integer) speed = Math.Max(1.0, speed);
        speed *= ModifierFactor(modifiers);
        if (spec.Integer) speed = Math.Max(1.0, speed);
        return Settle(spec, value + sign * speed, speed);
    }

    /// <summary>Formats <paramref name="value"/> for display: fixed decimals if configured, else 1..3 decimals for floats.</summary>
    public static string FormatNumber(double value, NumberSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Integer)
        {
            var r = Math.Round(value, MidpointRounding.AwayFromZero);
            return (r == 0.0 ? 0.0 : r).ToString("0", CultureInfo.InvariantCulture);
        }
        if (spec.Decimals is { } dec)
        {
            var fixedText = value.ToString($"F{dec}", CultureInfo.InvariantCulture);
            var parsed = double.Parse(fixedText, CultureInfo.InvariantCulture);
            return parsed == 0.0 ? 0.0.ToString($"F{dec}", CultureInfo.InvariantCulture) : fixedText;
        }
        var s = value.ToString("F3", CultureInfo.InvariantCulture);
        if (double.Parse(s, CultureInfo.InvariantCulture) == 0.0) return "0.0";
        if (s.EndsWith("00", StringComparison.Ordinal)) return s[..^2];
        if (s.EndsWith('0')) return s[..^1];
        return s;
    }

    /// <summary>Formats <paramref name="value"/> as initial editing text (shortest exact 32-bit float round-trip).</summary>
    public static string EditText(double value, NumberSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Integer)
        {
            var r = Math.Round(value, MidpointRounding.AwayFromZero);
            return (r == 0.0 ? 0.0 : r).ToString("0", CultureInfo.InvariantCulture);
        }
        var shortest = ValueCodec.ShortestF32((float)value);
        return (shortest == 0.0 ? 0.0 : shortest).ToString("G", CultureInfo.InvariantCulture);
    }

    private static double Clamp(double v, double? min, double? max) =>
        Math.Min(max ?? double.PositiveInfinity, Math.Max(min ?? double.NegativeInfinity, v));

    private static double Settle(NumberSpec spec, double value, double speed)
    {
        var digits = speed > 0.0 && double.IsFinite(speed)
            ? Math.Clamp(-(int)Math.Floor(Math.Log10(speed)), 0, 12)
            : 3;
        var v = Math.Round(value, digits, MidpointRounding.AwayFromZero);
        if (spec.Step is { } step && step > 0.0)
            v = Math.Round(v / step, MidpointRounding.AwayFromZero) * step;
        if (spec.Integer)
            v = Math.Round(v, MidpointRounding.AwayFromZero);
        return ValueCodec.ShortestF32((float)Clamp(v, spec.Min, spec.Max));
    }
}

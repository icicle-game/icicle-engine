using System.Globalization;

namespace Icicle.Editor.I18n;

/// <summary>Unit symbols written identically across locales.</summary>
public static class LocaleUnits
{
    public const string Milliseconds = "ms";
    public const string Seconds = "s";
    public const string Fps = "fps";
    public const string Meters = "m";
    public const string Pixels = "px";
    public const string Kilobytes = "KB";
    public const string Megabytes = "MB";
    public const string Gigabytes = "GB";
    public const string Degrees = "°";
    public const string Percent = "%";
}

/// <summary>CLDR plural forms where <c>#</c> stands for the formatted count.</summary>
public sealed record PluralForms(
    string Other,
    string? One = null,
    string? Zero = null,
    string? Two = null,
    string? Few = null,
    string? Many = null);

/// <summary>Locale-aware number, quantity, plural, clock, and relative-time formatters.</summary>
public sealed class LocaleFormatters
{
    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;
    private const long DayMs = 86_400_000L;
    private const long WeekMs = 7L * DayMs;

    private static readonly CultureInfo EnUsCulture = CultureInfo.GetCultureInfo("en-US");
    private static readonly LocaleFormatters EnUsInstance = new(EditorLocales.EnUs);
    private static readonly LocaleFormatters ZhCnInstance = new(EditorLocales.ZhCn);
    private static readonly LocaleFormatters EnXaInstance = new(EditorLocales.EnXa);

    private readonly bool _isZh;

    public string Locale { get; }

    private LocaleFormatters(string locale)
    {
        Locale = locale;
        _isZh = string.Equals(locale, EditorLocales.ZhCn, StringComparison.OrdinalIgnoreCase);
    }

    public static LocaleFormatters For(string locale) => locale switch
    {
        EditorLocales.ZhCn => ZhCnInstance,
        EditorLocales.EnXa => EnXaInstance,
        _ => EnUsInstance,
    };

    /// <summary>Rounded, grouped by thousands (for example, <c>1,204</c>).</summary>
    public string Integer(double n)
    {
        var rounded = Math.Round(n, 0, MidpointRounding.AwayFromZero);
        if (rounded == 0.0) rounded = 0.0;
        return rounded.ToString("#,##0", EnUsCulture);
    }

    /// <summary>Grouped by thousands with exactly <paramref name="digits"/> fraction digits.</summary>
    public string Decimal(double n, int digits)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(digits);
        var rounded = Math.Round(n, digits, MidpointRounding.AwayFromZero);
        if (rounded == 0.0) rounded = 0.0;
        return rounded.ToString($"N{digits}", EnUsCulture);
    }

    /// <summary>A ratio formatted as a whole percentage (for example, <c>0.666 -> "67%"</c>).</summary>
    public string Percent(double ratio) => $"{Integer(ratio * 100.0)}%";

    /// <summary>The number, a space, and the unit symbol; <c>°</c> and <c>%</c> omit the space.</summary>
    public string Quantity(double n, string unit, int digits = 0)
    {
        var sep = unit is LocaleUnits.Degrees or LocaleUnits.Percent ? string.Empty : " ";
        return $"{Decimal(n, digits)}{sep}{unit}";
    }

    /// <summary>Selects the locale's CLDR plural category and replaces <c>#</c> with the formatted count.</summary>
    public string Plural(double count, PluralForms forms)
    {
        ArgumentNullException.ThrowIfNull(forms);
        var template = !_isZh && count == 1.0 && forms.One is not null
            ? forms.One
            : forms.Other;
        var formatted = Math.Truncate(count) == count
            ? count.ToString("#,##0", EnUsCulture)
            : count.ToString("#,##0.###", EnUsCulture);
        return template.Replace("#", formatted, StringComparison.Ordinal);
    }

    /// <summary>Names one after another (for example, <c>Audio, Physics</c>).</summary>
    public string List(IEnumerable<string> names) => string.Join(_isZh ? "、" : ", ", names);

    /// <summary>Seconds formatted as the Play clock <c>mm:ss.t</c>, truncated to the tenth.</summary>
    public string Clock(double seconds)
    {
        // Rounding to milliseconds first keeps 2.3 s from displaying as 00:02.2.
        var tenths = (long)Math.Floor(Math.Round(seconds * 1000.0, MidpointRounding.AwayFromZero) / 100.0);
        if (tenths < 0) tenths = 0;
        var minutes = tenths / 600;
        var secs = (tenths / 10) % 60;
        var frac = tenths % 10;
        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{secs:00}.{frac}");
    }

    /// <summary>
    /// Formats <paramref name="timeMs"/> relative to <paramref name="nowMs"/> (epoch milliseconds):
    /// short relative time within seven days (at least one minute), otherwise a medium date.
    /// </summary>
    public string Ago(long timeMs, long nowMs)
    {
        var since = nowMs - timeMs;
        if (since >= WeekMs)
        {
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(timeMs).UtcDateTime;
            return _isZh
                ? dt.ToString("yyyy年M月d日", CultureInfo.InvariantCulture)
                : dt.ToString("MMM d, yyyy", EnUsCulture);
        }

        if (since >= DayMs)
        {
            var days = Math.Max(1L, since / DayMs);
            return _isZh
                ? string.Create(CultureInfo.InvariantCulture, $"{days}天前")
                : string.Create(CultureInfo.InvariantCulture, $"{days}d ago");
        }

        if (since >= HourMs)
        {
            var hours = Math.Max(1L, since / HourMs);
            return _isZh
                ? string.Create(CultureInfo.InvariantCulture, $"{hours}小时前")
                : string.Create(CultureInfo.InvariantCulture, $"{hours}h ago");
        }

        var minutes = Math.Max(1L, since / MinuteMs);
        return _isZh
            ? string.Create(CultureInfo.InvariantCulture, $"{minutes}分钟前")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}m ago");
    }
}

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Icicle.Editor.I18n;

/// <summary>Supported Editor locale tags and self-names.</summary>
public static class EditorLocales
{
    public const string System = "system";
    public const string EnUs = "en-US";
    public const string ZhCn = "zh-CN";
    public const string EnXa = "en-XA";

    public static readonly ImmutableArray<string> All = [EnUs, ZhCn, EnXa];

    public static readonly ImmutableArray<string> Published = [EnUs, ZhCn];

    public static readonly FrozenDictionary<string, string> LanguageNames =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EnUs] = "English (US)",
            [ZhCn] = "简体中文",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static bool IsKnown(string? tag) =>
        tag is EnUs or ZhCn or EnXa;

    public static bool IsPublished(string? tag) =>
        tag is EnUs or ZhCn;
}

/// <summary>Matches BCP 47 language tags to Editor locales by exact tag or maximized language-script.</summary>
public static partial class LocaleResolver
{
    [GeneratedRegex(
        @"^[A-Za-z]{2,3}(?:-[A-Za-z]{4})?(?:-(?:[A-Za-z]{2}|[0-9]{3}))?(?:-(?:[A-Za-z0-9]{5,8}|[0-9][A-Za-z0-9]{3}))*(?:-[A-Za-z0-9](?:-[A-Za-z0-9]{2,8})+)*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Bcp47Regex();

    private static readonly (string Locale, string Language, string Script)[] PublishedScripts =
    [
        (EditorLocales.EnUs, "en", "Latn"),
        (EditorLocales.ZhCn, "zh", "Hans"),
    ];

    /// <summary>
    /// Returns the first tag matching a locale exactly (case-insensitive) or sharing a published
    /// locale's maximized language and script; falls back to <c>en-US</c>.
    /// <c>en-XA</c> is only matched by its exact tag.
    /// </summary>
    public static string MatchLocale(IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        foreach (var tag in tags)
        {
            if (string.IsNullOrEmpty(tag)) continue;
            foreach (var known in EditorLocales.All)
            {
                if (string.Equals(known, tag, StringComparison.OrdinalIgnoreCase))
                    return known;
            }

            if (!TryMaximizeLanguageAndScript(tag, out var lang, out var script))
                continue;

            foreach (var (locale, pubLang, pubScript) in PublishedScripts)
            {
                if (string.Equals(lang, pubLang, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(script, pubScript, StringComparison.OrdinalIgnoreCase))
                {
                    return locale;
                }
            }
        }
        return EditorLocales.EnUs;
    }

    /// <summary>Resolves a stored preference (<c>system</c> or a locale tag) using system tags when needed.</summary>
    public static string ResolvePreference(string? preference, IEnumerable<string>? systemTags = null)
    {
        if (!string.IsNullOrEmpty(preference) &&
            !string.Equals(preference, EditorLocales.System, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var known in EditorLocales.All)
            {
                if (string.Equals(known, preference, StringComparison.OrdinalIgnoreCase))
                    return known;
            }
        }

        var tags = systemTags ?? [CultureInfo.CurrentUICulture.Name];
        return MatchLocale(tags);
    }

    private static bool TryMaximizeLanguageAndScript(string tag, out string language, out string script)
    {
        language = string.Empty;
        script = string.Empty;
        if (!Bcp47Regex().IsMatch(tag)) return false;

        var parts = tag.Split('-');
        language = parts[0].ToLowerInvariant();
        string? explicitScript = null;
        string? region = null;

        var idx = 1;
        if (idx < parts.Length && parts[idx].Length == 4 && IsAllAsciiLetters(parts[idx]))
        {
            explicitScript = parts[idx];
            idx++;
        }
        if (idx < parts.Length &&
            ((parts[idx].Length == 2 && IsAllAsciiLetters(parts[idx])) ||
             (parts[idx].Length == 3 && IsAllAsciiDigits(parts[idx]))))
        {
            region = parts[idx].ToUpperInvariant();
        }

        if (explicitScript is not null)
        {
            script = explicitScript;
            return true;
        }

        script = language switch
        {
            "en" => "Latn",
            "zh" => region is "TW" or "HK" or "MO" ? "Hant" : "Hans",
            _ => string.Empty,
        };
        return script.Length > 0;
    }

    private static bool IsAllAsciiLetters(string s)
    {
        foreach (var c in s)
        {
            if (!char.IsAsciiLetter(c)) return false;
        }
        return true;
    }

    private static bool IsAllAsciiDigits(string s)
    {
        foreach (var c in s)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
    }
}

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Icicle.Editor.I18n;

/// <summary>Terminology checks and English Title Case / Sentence case validators.</summary>
public static partial class TermsAndCase
{
    public static readonly ImmutableArray<string> BannedTerms =
    [
        "Studio",
        "IDE",
        "Workspace",
        "Solution",
        "Starter",
        "Boilerplate",
        "Level",
        "Map",
        "Prefab",
        "GameObject",
        "Game Object",
        "Actor",
        "Property",
        "Properties",
        "Attribute",
        "Singleton",
        "Content Folder",
        "Tool Window",
        "Pane",
        "Outliner",
        "Scene Graph",
        "Scene View",
        "Game Window",
        "Play View",
        "Details",
        "Content Browser",
        "Project Browser",
        "Output Log",
        "Dopesheet",
        "Sequencer",
        "Performance Monitor",
        "Quick Open",
        "Omnibox",
        "Hotkey",
        "Hotkeys",
        "Keybinding",
        "Skin",
        "Color Scheme",
        "Compact Mode",
        "Preferences",
        "Editor Settings",
        "Active Object",
        "PIE",
        "Play In Editor",
        "Simulate",
        "Manipulator",
        "Floor",
        "Draw Mode",
        "Shading Mode",
        "Debug View",
        "Welcome",
        "Launcher",
        "Hub",
        "Project Manager",
    ];

    private static readonly (string Term, Regex Pattern)[] BannedPatterns =
        BannedTerms.Select(static term => (
            term,
            new Regex($@"\b{Regex.Escape(term)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
        .ToArray();

    private static readonly FrozenSet<string> MinorWords =
        new[]
        {
            "a", "an", "the", "and", "but", "or", "nor", "so", "yet",
            "as", "at", "by", "for", "from", "in", "into", "of", "off",
            "on", "onto", "to", "via", "with",
        }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly string[] ProperNames =
    [
        "Animation Clip",
        "Animation Graph",
        "Animation Player",
        "Asset Browser",
        "Assets",
        "Command Palette",
        "Console",
        "Game View",
        "Game",
        "Hierarchy",
        "Inspector",
        "Profiler",
        "Settings",
        "Start Screen",
        "Theme Editor",
        "Timeline",
        "VFX Graph",
        "Viewport",
    ];

    [GeneratedRegex(@"[\s—·]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordSplitRegex();

    [GeneratedRegex(@"^[(“]+|[).,:;”…]+$", RegexOptions.CultureInvariant)]
    private static partial Regex EdgePunctRegex();

    [GeneratedRegex(@"^[A-Z0-9]{2,}s?$", RegexOptions.CultureInvariant)]
    private static partial Regex AcronymRegex();

    [GeneratedRegex(@"“[^”]*”", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedSpanRegex();

    [GeneratedRegex(@"(?<=[.?]) +", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceSplitRegex();

    /// <summary>Returns banned terms appearing as whole words (case-insensitive) in canonical order.</summary>
    public static ImmutableArray<string> FindBannedTerms(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = ImmutableArray.CreateBuilder<string>();
        foreach (var (term, pattern) in BannedPatterns)
        {
            if (pattern.IsMatch(text)) builder.Add(term);
        }
        return builder.ToImmutable();
    }

    public static bool IsTitleCase(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var words = ExtractWords(title);
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            if (IsOwnCase(word)) continue;
            if (word.Contains('-', StringComparison.Ordinal))
            {
                if (!word.Split('-').All(IsCapitalized)) return false;
                continue;
            }
            var minor = MinorWords.Contains(word.ToLowerInvariant()) && i > 0 && i < words.Count - 1;
            if (minor)
            {
                if (!string.Equals(word, word.ToLowerInvariant(), StringComparison.Ordinal)) return false;
            }
            else if (!IsCapitalized(word))
            {
                return false;
            }
        }
        return true;
    }

    public static bool IsSentenceCase(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var unquoted = QuotedSpanRegex().Replace(text, "“”");
        foreach (var sentence in SentenceSplitRegex().Split(unquoted))
        {
            if (!IsOneSentenceCase(sentence)) return false;
        }
        return true;
    }

    private static bool IsOneSentenceCase(string sentence)
    {
        var rest = sentence;
        foreach (var name in ProperNames)
            rest = rest.Replace(name, string.Empty, StringComparison.Ordinal);
        var words = ExtractWords(rest);
        var startsWithQuoteOrDigit = sentence.Length > 0 && (sentence[0] == '“' || char.IsAsciiDigit(sentence[0]));
        var startsRight = startsWithQuoteOrDigit || (words.Count > 0 && IsCapitalized(words[0]));
        if (!startsRight) return false;
        for (var i = 1; i < words.Count; i++)
        {
            if (!IsOwnCase(words[i]) && IsCapitalized(words[i])) return false;
        }
        return true;
    }

    private static List<string> ExtractWords(string text)
    {
        var result = new List<string>();
        foreach (var raw in WordSplitRegex().Split(text))
        {
            var cleaned = EdgePunctRegex().Replace(raw, string.Empty);
            if (cleaned.Length > 0 && char.IsAsciiLetter(cleaned[0]))
                result.Add(cleaned);
        }
        return result;
    }

    private static bool IsCapitalized(string word) => word.Length > 0 && char.IsAsciiLetterUpper(word[0]);

    private static bool IsOwnCase(string word) =>
        AcronymRegex().IsMatch(word) || string.Equals(word, "icicle", StringComparison.Ordinal);
}

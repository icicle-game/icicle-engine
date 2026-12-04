using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;

namespace Icicle.Editor.I18n;

/// <summary>Text leaf checked for untranslated literals during <c>en-XA</c> inspection.</summary>
public readonly record struct InspectableText(string Content, bool IsVerbatim = false);

/// <summary>Lightweight UI text tree descriptor for untranslated-text checks.</summary>
public sealed record TextInspectNode(
    InspectableText? Text = null,
    string? Placeholder = null,
    IReadOnlyList<TextInspectNode>? Children = null);

/// <summary>
/// <c>en-XA</c> pseudo-localization: accented Latin letters, full-width brackets <c>［...］</c>,
/// and 30% trailing CJK <c>U+6C49</c> padding, plus verbatim tagging and untranslated scanning.
/// </summary>
public static class PseudoLocalizer
{
    private const string Plain = "AaBbCcDdEeGgHhIiJjKkLlMmNnOoPpRrSsTtUuWwYyZz";
    private const string Accented = "ÁáƁƀÇçÐðÉéĜĝĤĥÍíĴĵĶķĻļṀɱÑñÓóƤƥŔŕŠšŢţÚúŴŵÝýŽž";
    public const char OpenBracket = '［';
    public const char CloseBracket = '］';
    public const char PadIdeograph = '\u6C49';

    private static readonly FrozenDictionary<char, char> AccentMap = BuildAccentMap();

    private static FrozenDictionary<char, char> BuildAccentMap()
    {
        var map = new Dictionary<char, char>(Plain.Length);
        for (var i = 0; i < Plain.Length; i++)
            map[Plain[i]] = Accented[i];
        return map.ToFrozenDictionary();
    }

    /// <summary>Replaces eligible ASCII letters with accented Latin equivalents.</summary>
    public static string Accent(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
            sb.Append(AccentMap.TryGetValue(ch, out var mapped) ? mapped : ch);
        return sb.ToString();
    }

    /// <summary>Wraps <paramref name="text"/> in full-width brackets with 30% <c>U+6C49</c> padding.</summary>
    public static string Wrap(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var padCount = (text.Length * 3 + 9) / 10;
        var sb = new StringBuilder(text.Length + padCount + 2);
        sb.Append(OpenBracket);
        sb.Append(text);
        sb.Append(PadIdeograph, padCount);
        sb.Append(CloseBracket);
        return sb.ToString();
    }

    /// <summary>Pseudo-localizes a plain catalog string (accented, padded, bracketed).</summary>
    public static string LocalizeString(string text) => Wrap(Accent(text));

    /// <summary>Marks data text as verbatim so <see cref="Untranslated"/> ignores it.</summary>
    public static InspectableText Verbatim(string content) => new(content, IsVerbatim: true);

    /// <summary>Marks an existing <see cref="InspectableText"/> as verbatim.</summary>
    public static InspectableText Verbatim(InspectableText text) => text with { IsVerbatim = true };

    /// <summary>
    /// Collects texts in <paramref name="root"/> that neither came from the <c>en-XA</c> catalog
    /// (starting with <c>［</c>) nor were marked verbatim.
    /// </summary>
    public static ImmutableArray<string> Untranslated(TextInspectNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var found = ImmutableArray.CreateBuilder<string>();
        Visit(root, found);
        return found.ToImmutable();
    }

    private static void Visit(TextInspectNode node, ImmutableArray<string>.Builder found)
    {
        if (node.Text is { IsVerbatim: false } text &&
            !string.IsNullOrEmpty(text.Content) &&
            text.Content[0] != OpenBracket)
        {
            found.Add(text.Content);
        }

        if (!string.IsNullOrEmpty(node.Placeholder) && node.Placeholder[0] != OpenBracket)
        {
            found.Add(node.Placeholder);
        }

        if (node.Children is null) return;
        foreach (var child in node.Children)
            Visit(child, found);
    }
}

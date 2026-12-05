using System.Collections.Frozen;
using System.Text;

namespace Icicle.Text;

/// <summary>A place a line may start: a UTF-16 index into the text, and whether the line must end there.</summary>
public readonly record struct LineBreak(int Index, bool Required);

/// <summary>
/// UAX #14 subset line-break opportunity finder covering mandatory breaks, spaces, post-letter hyphens,
/// CJK/Latin boundaries, line-start/line-end kinsoku prohibitions, and Chinese punctuation rules.
/// </summary>
public static class LineBreaker
{
    private static readonly FrozenSet<uint> NoStart = ToCodePointSet(
        "、。，．：；！？）］｝〉》」』】〕〗〙〛’”…‥ー々〻・％ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶ)]}.,:;!?%");

    private static readonly FrozenSet<uint> NoEnd = ToCodePointSet(
        "（［｛〈《「『【〔〖〘〚‘“([{");

    private static readonly FrozenSet<uint> ZhPunctuation = ToCodePointSet("“”‘’…—·");

    internal static bool IsZhPunctuation(uint codePoint) => ZhPunctuation.Contains(codePoint);

    /// <summary>Returns the break opportunities of <paramref name="text"/> in ascending UTF-16 index order.</summary>
    public static IReadOnlyList<LineBreak> GetBreaks(string text, string? lang = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
            return [];

        var zh = lang is not null && lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var points = DecodeCodePoints(text);
        var output = new List<LineBreak>();
        var at = 0;

        for (var i = 0; i < points.Count; i++)
        {
            var hasBefore = i > 0;
            var before = hasBefore ? points[i - 1] : 0u;
            var cp = points[i];
            var hasNext = i + 1 < points.Count;
            var next = hasNext ? points[i + 1] : 0u;
            at += cp > 0xFFFF ? 2 : 1;

            if (IsNewline(cp) || (cp == 0x0D && (!hasNext || next != 0x0A)))
            {
                output.Add(new LineBreak(at, Required: true));
                continue;
            }

            if (!hasNext || cp == 0x0D)
                continue;
            if (IsSpace(next) || IsNewline(next) || next == 0x0D)
                continue;
            if (NoStart.Contains(next) || NoEnd.Contains(cp))
                continue;

            var wideCp = IsCjk(cp) || (zh && ZhPunctuation.Contains(cp));
            var wideNext = IsCjk(next) || (zh && ZhPunctuation.Contains(next));

            if (IsSpace(cp) ||
                (IsHyphen(cp) && hasBefore && IsLetter(before)) ||
                (wideCp && wideNext) ||
                (IsCjk(cp) && !wideNext && IsWord(next)) ||
                (!wideCp && IsWord(cp) && IsCjk(next)))
            {
                output.Add(new LineBreak(at, Required: false));
            }
        }

        return output;
    }

    private static List<uint> DecodeCodePoints(string text)
    {
        var points = new List<uint>(text.Length);
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                points.Add((uint)char.ConvertToUtf32(c, text[i + 1]));
                i += 2;
            }
            else
            {
                points.Add(c);
                i += 1;
            }
        }
        return points;
    }

    private static FrozenSet<uint> ToCodePointSet(string s)
    {
        var set = new HashSet<uint>();
        foreach (var rune in s.EnumerateRunes())
            set.Add((uint)rune.Value);
        return set.ToFrozenSet();
    }

    private static bool IsSpace(uint cp) => cp is 0x20 or 0x09;
    private static bool IsNewline(uint cp) => cp is 0x0A or 0x2028;
    private static bool IsHyphen(uint cp) => cp is 0x2D or 0x2010;

    private static bool IsLetter(uint cp) =>
        Rune.TryCreate(cp, out var rune) && Rune.IsLetter(rune);

    private static bool IsWord(uint cp) =>
        Rune.TryCreate(cp, out var rune) && (Rune.IsLetter(rune) || Rune.IsNumber(rune));

    private static bool IsCjk(uint cp) =>
        cp is (>= 0x1100 and <= 0x11FF)
            or (>= 0x2E80 and <= 0x9FFF)
            or (>= 0xA960 and <= 0xA97F)
            or (>= 0xAC00 and <= 0xD7FF)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE30 and <= 0xFE4F)
            or (>= 0xFF00 and <= 0xFFEF)
            or (>= 0x20000 and <= 0x3FFFF);
}

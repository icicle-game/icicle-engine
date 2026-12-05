using System.Globalization;
using System.Text;

namespace Icicle.UI;

/// <summary>Text field contents and UTF-16 selection indices; <see cref="Focus"/> is the caret.</summary>
public readonly record struct UiTextEdit(string Text, int Anchor, int Focus);

public enum TextEditKind : byte
{
    Type,
    Delete,
    Other,
}

/// <summary>Grapheme-cluster and word-boundary caret/edit operations using <see cref="StringInfo"/>.</summary>
public static class TextEditHelpers
{
    private enum SegmentClass : byte
    {
        None,
        WordAlphaNum,
        WordOtherLetter,
        Whitespace,
        Other,
    }

    private readonly record struct WordSegment(int Start, int End, bool IsWordLike);

    /// <summary>Returns the ordered selected range <c>(Start, End)</c>.</summary>
    public static (int Start, int End) SelectionOf(UiTextEdit edit) =>
        (Math.Min(edit.Anchor, edit.Focus), Math.Max(edit.Anchor, edit.Focus));

    /// <summary>UTF-16 index immediately after the grapheme cluster containing <paramref name="index"/>.</summary>
    public static int NextGrapheme(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (index < 0)
        {
            index = 0;
        }
        if (index >= text.Length)
        {
            return text.Length;
        }
        var span = text.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            var len = StringInfo.GetNextTextElementLength(span[pos..]);
            var end = pos + (len > 0 ? len : 1);
            if (index < end)
            {
                return end;
            }
            pos = end;
        }
        return text.Length;
    }

    /// <summary>UTF-16 index at the start of the grapheme cluster preceding <paramref name="index"/>.</summary>
    public static int PrevGrapheme(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (index <= 0 || text.Length == 0)
        {
            return 0;
        }
        var target = Math.Min(index - 1, text.Length - 1);
        var span = text.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            var len = StringInfo.GetNextTextElementLength(span[pos..]);
            var end = pos + (len > 0 ? len : 1);
            if (target < end)
            {
                return pos;
            }
            pos = end;
        }
        return Math.Max(0, index - 1);
    }

    /// <summary>End of the word-like segment at or after <paramref name="index"/>.</summary>
    public static int NextWord(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var seg in SegmentWords(text))
        {
            if (seg.IsWordLike && seg.End > index)
            {
                return seg.End;
            }
        }
        return text.Length;
    }

    /// <summary>Start of the word-like segment before <paramref name="index"/>.</summary>
    public static int PrevWord(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = 0;
        foreach (var seg in SegmentWords(text))
        {
            if (seg.Start >= index)
            {
                break;
            }
            if (seg.IsWordLike)
            {
                start = seg.Start;
            }
        }
        return start;
    }

    /// <summary>Word (or non-word run) that <paramref name="index"/> lies inside or directly follows.</summary>
    public static (int Start, int End) WordAt(string text, int index)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return (index, index);
        }

        var segments = SegmentWords(text);
        var clamped = Math.Clamp(index, 0, text.Length - 1);
        WordSegment? inside = FindSegment(segments, clamped);
        WordSegment? before = index > 0 ? FindSegment(segments, Math.Min(index - 1, text.Length - 1)) : null;
        var chosen = (inside?.IsWordLike ?? false) || !(before?.IsWordLike ?? false) ? inside : before;
        return chosen is { } s ? (s.Start, s.End) : (index, index);
    }

    public static UiTextEdit ReplaceSelection(UiTextEdit edit, string inserted)
    {
        ArgumentNullException.ThrowIfNull(inserted);
        var (start, end) = SelectionOf(edit);
        var caret = start + inserted.Length;
        return new UiTextEdit(
            string.Concat(edit.Text.AsSpan(0, start), inserted.AsSpan(), edit.Text.AsSpan(end)),
            caret,
            caret);
    }

    /// <summary>Deletes the active selection or, when collapsed, the grapheme or word before the caret.</summary>
    public static UiTextEdit DeleteBackward(UiTextEdit edit, bool byWord)
    {
        if (edit.Anchor != edit.Focus)
        {
            return ReplaceSelection(edit, string.Empty);
        }
        var from = byWord ? PrevWord(edit.Text, edit.Focus) : PrevGrapheme(edit.Text, edit.Focus);
        return ReplaceSelection(edit with { Anchor = from }, string.Empty);
    }

    /// <summary>Deletes the active selection or, when collapsed, the grapheme or word after the caret.</summary>
    public static UiTextEdit DeleteForward(UiTextEdit edit, bool byWord)
    {
        if (edit.Anchor != edit.Focus)
        {
            return ReplaceSelection(edit, string.Empty);
        }
        var to = byWord ? NextWord(edit.Text, edit.Focus) : NextGrapheme(edit.Text, edit.Focus);
        return ReplaceSelection(edit with { Anchor = to }, string.Empty);
    }

    // shortcut: uses Unicode category runs instead of dictionary-based CJK segmentation; upgrade if ICU word-break bindings are added.
    private static List<WordSegment> SegmentWords(string text)
    {
        var result = new List<WordSegment>();
        var span = text.AsSpan();
        var pos = 0;
        var runStart = 0;
        var runClass = SegmentClass.None;

        while (pos < span.Length)
        {
            var len = StringInfo.GetNextTextElementLength(span[pos..]);
            var step = len > 0 ? len : 1;
            var cls = ClassifyGrapheme(span.Slice(pos, step));
            if (runClass == SegmentClass.None)
            {
                runStart = pos;
                runClass = cls;
            }
            else if (cls != runClass || cls == SegmentClass.Other)
            {
                result.Add(new WordSegment(runStart, pos, IsWordClass(runClass)));
                runStart = pos;
                runClass = cls;
            }
            pos += step;
        }

        if (runClass != SegmentClass.None)
        {
            result.Add(new WordSegment(runStart, span.Length, IsWordClass(runClass)));
        }
        return result;
    }

    private static bool IsWordClass(SegmentClass cls) =>
        cls is SegmentClass.WordAlphaNum or SegmentClass.WordOtherLetter;

    private static SegmentClass ClassifyGrapheme(ReadOnlySpan<char> grapheme)
    {
        if (Rune.DecodeFromUtf16(grapheme, out var rune, out _) != System.Buffers.OperationStatus.Done)
        {
            return SegmentClass.Other;
        }
        if (Rune.IsWhiteSpace(rune))
        {
            return SegmentClass.Whitespace;
        }
        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter
                or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter
                or UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.LetterNumber
                or UnicodeCategory.OtherNumber
                or UnicodeCategory.ConnectorPunctuation => SegmentClass.WordAlphaNum,
            UnicodeCategory.OtherLetter => SegmentClass.WordOtherLetter,
            _ => SegmentClass.Other,
        };
    }

    private static WordSegment? FindSegment(List<WordSegment> segments, int index)
    {
        foreach (var seg in segments)
        {
            if (index >= seg.Start && index < seg.End)
            {
                return seg;
            }
        }
        return null;
    }
}

/// <summary>Per-field undo/redo stack that merges consecutive typing bursts within 1000 ms.</summary>
public sealed class TextUndoStack
{
    public const double TypingJoinMs = 1000.0;

    private readonly Stack<UiTextEdit> _undo = new();
    private readonly Stack<UiTextEdit> _redo = new();
    private double _typedAt = double.NegativeInfinity;

    /// <summary>Records <paramref name="before"/> unless this edit joins a recent typing burst.</summary>
    public void Record(UiTextEdit before, TextEditKind kind, double now)
    {
        var joins = kind == TextEditKind.Type && now - _typedAt < TypingJoinMs;
        _typedAt = kind == TextEditKind.Type ? now : double.NegativeInfinity;
        _redo.Clear();
        if (!joins)
        {
            _undo.Push(before);
        }
    }

    public UiTextEdit? Undo(UiTextEdit current)
    {
        _typedAt = double.NegativeInfinity;
        if (!_undo.TryPop(out var step))
        {
            return null;
        }
        _redo.Push(current);
        return step;
    }

    public UiTextEdit? Redo(UiTextEdit current)
    {
        if (!_redo.TryPop(out var step))
        {
            return null;
        }
        _undo.Push(current);
        return step;
    }
}

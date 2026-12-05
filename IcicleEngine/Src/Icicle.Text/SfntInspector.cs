using System.Buffers.Binary;

namespace Icicle.Text;

/// <summary>Bounds-checked inspector for untrusted OpenType/TrueType sfnt and TTC font bytes.</summary>
public static class SfntInspector
{
    private const uint TagTtcf = 0x74746366u; // 'ttcf'
    private const uint TagTrueType = 0x00010000u;
    private const uint TagOtto = 0x4F54544Fu; // 'OTTO'
    private const uint TagTrue = 0x74727565u; // 'true'
    private const uint TagTyp1 = 0x74797031u; // 'typ1'
    private const uint TagCmap = 0x636D6170u; // 'cmap'
    private const uint TagFvar = 0x66766172u; // 'fvar'
    private const uint TagHead = 0x68656164u; // 'head'
    private const uint TagHhea = 0x68686561u; // 'hhea'
    private const uint TagMaxp = 0x6D617870u; // 'maxp'

    private readonly record struct TableSlice(int Offset, int Length);

    /// <summary>How many fonts the file holds: a TTC collection's count, or 1 for a single font; 0 when truncated or invalid.</summary>
    public static int SfntFontCount(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12)
            return 0;

        if (BinaryPrimitives.ReadUInt32BigEndian(bytes) != TagTtcf)
            return 1;

        var count = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
        if (count > int.MaxValue || 12L + (long)count * 4L > bytes.Length)
            return 0;

        return (int)count;
    }

    /// <summary>Variation axes from <c>fvar</c> by 4-character tag, in user units; empty for a static or unreadable font.</summary>
    public static IReadOnlyDictionary<string, FontAxisRange> SfntAxes(ReadOnlySpan<byte> bytes, int fontIndex = 0)
    {
        var axes = new Dictionary<string, FontAxisRange>(StringComparer.Ordinal);
        if (!TryFindTable(bytes, fontIndex, TagFvar, out var fvarSlice))
            return axes;

        var fvar = bytes.Slice(fvarSlice.Offset, fvarSlice.Length);
        if (fvar.Length < 12)
            return axes;

        var first = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(4, 2));
        var count = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(8, 2));
        var size = BinaryPrimitives.ReadUInt16BigEndian(fvar.Slice(10, 2));
        if (size < 16)
            return axes;

        for (var i = 0; i < count; i++)
        {
            var at = (long)first + (long)i * size;
            if (at + 16 > fvar.Length)
                break;

            var pos = (int)at;
            var tag = string.Create(4, (fvar[pos], fvar[pos + 1], fvar[pos + 2], fvar[pos + 3]), static (dst, t) =>
            {
                dst[0] = (char)t.Item1;
                dst[1] = (char)t.Item2;
                dst[2] = (char)t.Item3;
                dst[3] = (char)t.Item4;
            });
            var min = BinaryPrimitives.ReadInt32BigEndian(fvar.Slice(pos + 4, 4)) / 65536.0;
            var def = BinaryPrimitives.ReadInt32BigEndian(fvar.Slice(pos + 8, 4)) / 65536.0;
            var max = BinaryPrimitives.ReadInt32BigEndian(fvar.Slice(pos + 12, 4)) / 65536.0;
            axes[tag] = new FontAxisRange(min, def, max);
        }

        return axes;
    }

    /// <summary>Whether the font's Unicode <c>cmap</c> (format 4 or 12) maps <paramref name="codePoint"/> to a non-zero glyph.</summary>
    public static bool SfntCovers(ReadOnlySpan<byte> bytes, int fontIndex, uint codePoint)
    {
        if (!TryFindTable(bytes, fontIndex, TagCmap, out var cmapSlice))
            return false;

        var cmap = bytes.Slice(cmapSlice.Offset, cmapSlice.Length);
        if (cmap.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        for (var i = 0; i < count; i++)
        {
            var record = 4L + (long)i * 8L;
            if (record + 8 > cmap.Length)
                break;

            var rec = (int)record;
            var platform = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(rec, 2));
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(rec + 2, 2));
            if (!(platform == 0 || (platform == 3 && (encoding == 1 || encoding == 10))))
                continue;

            var subOffset = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(rec + 4, 4));
            if ((long)subOffset + 2 > cmap.Length)
                continue;

            var at = (int)subOffset;
            var format = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(at, 2));
            if (format == 12 && CoversFormat12(cmap, at, codePoint))
                return true;
            if (format == 4 && codePoint <= 0xFFFF && CoversFormat4(cmap, at, codePoint))
                return true;
        }

        return false;
    }

    /// <summary>Performs structural bounds checks on sfnt headers, table directory, and <c>cmap</c> format 4/12 tables.</summary>
    public static bool HasValidStructure(ReadOnlySpan<byte> bytes, uint fontIndex)
    {
        if (fontIndex > int.MaxValue || !TryGetFontOffset(bytes, (int)fontIndex, out var at))
            return false;
        if ((long)at + 12 > bytes.Length)
            return false;

        var scaler = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(at, 4));
        if (scaler is not (TagTrueType or TagOtto or TagTrue or TagTyp1))
            return false;

        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 4, 2));
        if (tableCount == 0 || (long)at + 12L + (long)tableCount * 16L > bytes.Length)
            return false;

        bool hasHead = false, hasHhea = false, hasMaxp = false;
        TableSlice? cmapSlice = null;

        for (var i = 0; i < tableCount; i++)
        {
            var record = at + 12 + i * 16;
            var tag = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(record, 4));
            var offset = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(record + 8, 4));
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(record + 12, 4));
            if ((ulong)offset + length > (ulong)bytes.Length)
                return false;

            switch (tag)
            {
                case TagHead:
                    hasHead = length >= 54;
                    break;
                case TagHhea:
                    hasHhea = length >= 36;
                    break;
                case TagMaxp:
                    hasMaxp = length >= 6;
                    break;
                case TagCmap:
                    cmapSlice = new TableSlice((int)offset, (int)length);
                    break;
            }
        }

        if (!hasHead || !hasHhea || !hasMaxp)
            return false;

        if (cmapSlice is { } slice && !IsValidCmap(bytes.Slice(slice.Offset, slice.Length)))
            return false;

        return true;
    }

    private static bool TryGetFontOffset(ReadOnlySpan<byte> bytes, int fontIndex, out int fontOffset)
    {
        fontOffset = 0;
        if (fontIndex < 0 || bytes.Length < 12)
            return false;

        if (BinaryPrimitives.ReadUInt32BigEndian(bytes) == TagTtcf)
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
            if ((uint)fontIndex >= count)
                return false;
            var entryPos = 12L + (long)fontIndex * 4L;
            if (entryPos + 4 > bytes.Length)
                return false;
            var off = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice((int)entryPos, 4));
            if (off > (uint)bytes.Length)
                return false;
            fontOffset = (int)off;
            return true;
        }

        return fontIndex == 0;
    }

    private static bool TryFindTable(ReadOnlySpan<byte> bytes, int fontIndex, uint targetTag, out TableSlice slice)
    {
        slice = default;
        if (!TryGetFontOffset(bytes, fontIndex, out var at) || (long)at + 12 > bytes.Length)
            return false;

        var count = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(at + 4, 2));
        for (var i = 0; i < count; i++)
        {
            var record = (long)at + 12L + (long)i * 16L;
            if (record + 16 > bytes.Length)
                break;

            var rec = (int)record;
            var tag = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(rec, 4));
            if (tag != targetTag)
                continue;

            var offset = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(rec + 8, 4));
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(rec + 12, 4));
            if ((ulong)offset + length <= (ulong)bytes.Length)
            {
                slice = new TableSlice((int)offset, (int)length);
                return true;
            }
            return false;
        }

        return false;
    }

    private static bool CoversFormat12(ReadOnlySpan<byte> cmap, int at, uint cp)
    {
        if ((long)at + 16 > cmap.Length)
            return false;

        var groups = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(at + 12, 4));
        for (uint g = 0; g < groups; g++)
        {
            var pos = (long)at + 16L + (long)g * 12L;
            if (pos + 12 > cmap.Length)
                return false;

            var p = (int)pos;
            var start = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(p, 4));
            var end = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(p + 4, 4));
            var glyph = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(p + 8, 4));
            if (cp >= start && cp <= end)
                return unchecked(glyph + (cp - start)) != 0;
        }

        return false;
    }

    private static bool CoversFormat4(ReadOnlySpan<byte> cmap, int at, uint cp)
    {
        if ((long)at + 14 > cmap.Length)
            return false;

        var segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(at + 6, 2));
        if (segCountX2 < 2 || (segCountX2 & 1) != 0)
            return false;

        var segments = segCountX2 / 2;
        var ends = (long)at + 14L;
        var starts = ends + segCountX2 + 2L;
        var deltas = starts + segCountX2;
        var ranges = deltas + segCountX2;
        if (ranges + segCountX2 > cmap.Length)
            return false;

        for (var s = 0; s < segments; s++)
        {
            var offset2 = s * 2;
            var end = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)(ends + offset2), 2));
            if (cp > end)
                continue;

            var start = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)(starts + offset2), 2));
            if (cp < start)
                return false;

            var delta = BinaryPrimitives.ReadInt16BigEndian(cmap.Slice((int)(deltas + offset2), 2));
            var range = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)(ranges + offset2), 2));
            if (range == 0)
                return ((cp + delta) & 0xFFFF) != 0;

            var glyphPos = ranges + offset2 + range + (long)(cp - start) * 2L;
            if (glyphPos + 2 > cmap.Length)
                return false;

            var glyph = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice((int)glyphPos, 2));
            return glyph != 0 && ((glyph + delta) & 0xFFFF) != 0;
        }

        return false;
    }

    private static bool IsValidCmap(ReadOnlySpan<byte> cmap)
    {
        if (cmap.Length < 4)
            return false;

        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(2, 2));
        if (4L + (long)count * 8L > cmap.Length)
            return false;

        for (var i = 0; i < count; i++)
        {
            var subOffset = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(8 + i * 8, 4));
            if ((long)subOffset + 2 > cmap.Length)
                return false;

            var at = (int)subOffset;
            var format = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(at, 2));
            if (format == 4)
            {
                if ((long)at + 16 > cmap.Length)
                    return false;
                var subLen = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(at + 2, 2));
                var segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(at + 6, 2));
                if (subLen < 16 || (long)at + subLen > cmap.Length)
                    return false;
                if (segCountX2 < 2 || (segCountX2 & 1) != 0 || 16L + (long)segCountX2 * 4L > subLen)
                    return false;

                var segments = segCountX2 / 2;
                var ends = at + 14;
                var starts = ends + segCountX2 + 2;
                var ranges = starts + segCountX2 * 2;
                var subEnd = (long)at + subLen;
                for (var s = 0; s < segments; s++)
                {
                    var o = s * 2;
                    var end = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(ends + o, 2));
                    var start = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(starts + o, 2));
                    var range = BinaryPrimitives.ReadUInt16BigEndian(cmap.Slice(ranges + o, 2));
                    if (end < start)
                        return false;
                    if (range != 0)
                    {
                        var lastGlyphPos = (long)ranges + o + range + (long)(end - start) * 2L + 2L;
                        if (lastGlyphPos > subEnd)
                            return false;
                    }
                }
            }
            else if (format == 12)
            {
                if ((long)at + 16 > cmap.Length)
                    return false;
                var subLen = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(at + 4, 4));
                var groups = BinaryPrimitives.ReadUInt32BigEndian(cmap.Slice(at + 12, 4));
                if (subLen < 16 || (ulong)at + subLen > (ulong)cmap.Length)
                    return false;
                if (16UL + (ulong)groups * 12UL > subLen)
                    return false;
            }
        }

        return true;
    }
}

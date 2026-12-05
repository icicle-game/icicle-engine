namespace Icicle.Text;

/// <summary>
/// Low-level FreeType + HarfBuzz shaping and rasterization backend shared by native
/// <see cref="NativeTextBackend"/> and pluggable browser WebAssembly implementations.
/// </summary>
public interface ITextRasterBackend
{
    /// <summary>Library version string, e.g. <c>"freetype 2.15.0; harfbuzz 15.1.0"</c>.</summary>
    string Version { get; }

    /// <summary>Lowercase hex SHA-256 of the backend binary, or empty when unavailable.</summary>
    string BackendSha256 => string.Empty;

    /// <summary>Whether <see cref="Rebuild"/> can reset the backend module after a font trap.</summary>
    bool CanRebuild => false;

    /// <summary>Loads an sfnt or TTC sub-font at <paramref name="index"/>; returns face id &gt;= 0 or -1 on failure.</summary>
    int LoadFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting);

    /// <summary>Unloads a previously loaded face and its variation instances so backend slots and font bytes can be reused.</summary>
    void UnloadFace(int face) { }

    /// <summary>Returns a cached variation instance id for <paramref name="face"/> clamped to its axis ranges, or -1.</summary>
    int GetInstance(int face, float wght, float opsz);

    /// <summary>Shapes a UTF-16 run with comma-separated OpenType features, ISO 15924 script tag (0 to guess), and BCP 47 lang.</summary>
    ShapedGlyph[] Shape(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang);

    /// <summary>
    /// Shapes a UTF-16 run directly into <paramref name="destination"/>, writing up to <c>destination.Length</c>
    /// glyphs and returning the total glyph count.
    /// </summary>
    int ShapeInto(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang, Span<ShapedGlyph> destination)
    {
        var shaped = Shape(inst, utf16, features, script, lang);
        shaped.AsSpan(0, Math.Min(shaped.Length, destination.Length)).CopyTo(destination);
        return shaped.Length;
    }

    /// <summary>Returns the nominal glyph id for <paramref name="codePoint"/> without shaping, or 0 when uncovered.</summary>
    int GlyphFor(int inst, uint codePoint);

    /// <summary>Returns the Unicode Script of <paramref name="codePoint"/> as an ISO 15924 tag.</summary>
    uint ScriptFor(uint codePoint);

    /// <summary>
    /// Batch-computes ISO 15924 script tags into <paramref name="scripts"/> (if non-empty) and per-instance
    /// coverage flags (<c>1</c> if covered, <c>0</c> otherwise, layout <c>cpIndex * instances.Length + instIndex</c>)
    /// into <paramref name="coverage"/> (if non-empty).
    /// </summary>
    void AnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage)
    {
        if (codePoints.IsEmpty)
            return;
        if (!scripts.IsEmpty && scripts.Length < codePoints.Length)
            throw new ArgumentException("Scripts span is shorter than codePoints.", nameof(scripts));
        if (!coverage.IsEmpty && coverage.Length < checked(codePoints.Length * instances.Length))
            throw new ArgumentException("Coverage span is shorter than codePoints * instances.", nameof(coverage));

        for (var c = 0; c < codePoints.Length; c++)
        {
            var cp = codePoints[c];
            if (!scripts.IsEmpty)
                scripts[c] = ScriptFor(cp);
            if (!coverage.IsEmpty && !instances.IsEmpty)
            {
                var row = c * instances.Length;
                for (var i = 0; i < instances.Length; i++)
                    coverage[row + i] = GlyphFor(instances[i], cp) != 0 ? (byte)1 : (byte)0;
            }
        }
    }

    /// <summary>Returns horizontal metrics in font units with positive <see cref="FontMetrics.Descender"/> below the baseline.</summary>
    FontMetrics GetMetrics(int inst);

    /// <summary>Rasterizes <paramref name="glyphId"/> at 26.6 fixed-point device pixels with horizontal subpixel bin <c>0..3</c>.</summary>
    RasterizedGlyph Rasterize(int inst, uint glyphId, uint size26_6, uint bin);

    /// <summary>Probes an untrusted font file (optionally verifying coverage and rasterization of <paramref name="testCodePoint"/>).</summary>
    ProbeVerdict ProbeFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting, uint? testCodePoint = null);

    /// <summary>Replaces a trapped backend instance so <see cref="TextEngine"/> can replay faces and instances.</summary>
    void Rebuild() => throw new NotSupportedException("This text raster backend does not support rebuilding.");
}

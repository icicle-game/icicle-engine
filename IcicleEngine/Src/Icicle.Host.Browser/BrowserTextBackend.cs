using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.Versioning;
using Icicle.Text;

namespace Icicle.Host.Browser;

/// <summary>
/// <see cref="ITextRasterBackend"/> calling the isolated <c>icicle-text.wasm</c> module through <see cref="IBrowserBridge"/>.
/// Supports temporary-instance <see cref="ProbeFace"/> and trap-isolated <see cref="Rebuild"/>.
/// </summary>
public sealed class BrowserTextBackend : ITextRasterBackend
{
    private const string TrapPrefix = "ICICLE_WASM_TRAP:";
    private const int StackShapeGlyphCap = 256;

    private readonly IBrowserBridge _bridge;

    private BrowserTextBackend(IBrowserBridge bridge, string version, string sha256)
    {
        _bridge = bridge;
        Version = version;
        BackendSha256 = sha256;
    }

    public string Version { get; }
    public string BackendSha256 { get; }
    public bool CanRebuild => true;

    public static async Task<BrowserTextBackend> LoadAsync(IBrowserBridge bridge, string wasmUrl = "./icicle-text.wasm")
    {
        ArgumentNullException.ThrowIfNull(bridge);
        var init = await bridge.TextInitAsync(wasmUrl).ConfigureAwait(false);
        return new BrowserTextBackend(bridge, init.Version, init.Sha256);
    }

    public static async Task<BrowserTextBackend> LoadFromBytesAsync(IBrowserBridge bridge, byte[] wasmBytes)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(wasmBytes);
        var init = await bridge.TextInitBytesAsync(wasmBytes).ConfigureAwait(false);
        return new BrowserTextBackend(bridge, init.Version, init.Sha256);
    }

    /// <summary>Loads <c>icicle-text.wasm</c> of the bundle at <paramref name="rootUrl"/>, which shapes all text of the page from then on.</summary>
    [SupportedOSPlatform("browser")]
    public static async Task RegisterAsync(string rootUrl)
    {
        var bridge = await BrowserInterop.CreateBridgeAsync(rootUrl).ConfigureAwait(false);
        var backend = await LoadAsync(bridge, rootUrl + "icicle-text.wasm").ConfigureAwait(false);
        TextEngine.RegisterDefaultBackendFactory(() => Task.FromResult<ITextRasterBackend>(backend));
    }

    public static void RegisterAsDefault(IBrowserBridge bridge, string wasmUrl = "./icicle-text.wasm")
    {
        ArgumentNullException.ThrowIfNull(bridge);
        TextEngine.RegisterDefaultBackendFactory(async () => await LoadAsync(bridge, wasmUrl).ConfigureAwait(false));
    }

    public int LoadFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting)
    {
        if (bytes.IsEmpty) return -1;
        try
        {
            return _bridge.TextLoadFace(bytes, unchecked((int)index), hinting == Hinting.Light ? 1 : 0);
        }
        catch (Exception ex) when (ex.Message.Contains(TrapPrefix, StringComparison.Ordinal))
        {
            throw WrapTrap(ex);
        }
    }

    public void UnloadFace(int face)
    {
        if (face < 0) return;
        RunGuarded(() =>
        {
            _bridge.TextUnloadFace(face);
            return 0;
        });
    }

    public int GetInstance(int face, float wght, float opsz) =>
        RunGuarded(() => _bridge.TextGetInstance(face, wght, opsz));

    public ShapedGlyph[] Shape(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang)
    {
        if (utf16.IsEmpty) return [];
        int[] raw;
        try
        {
            raw = _bridge.TextShape(inst, utf16, features ?? string.Empty, unchecked((int)script), lang ?? "en");
        }
        catch (Exception ex) when (ex.Message.Contains(TrapPrefix, StringComparison.Ordinal))
        {
            throw WrapTrap(ex);
        }
        var count = raw.Length / 5;
        if (count == 0) return [];
        var glyphs = new ShapedGlyph[count];
        for (var i = 0; i < count; i++)
        {
            var off = i * 5;
            glyphs[i] = new ShapedGlyph(inst, raw[off], raw[off + 1], raw[off + 2], raw[off + 3], raw[off + 4]);
        }
        return glyphs;
    }

    public int ShapeInto(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang, Span<ShapedGlyph> destination)
    {
        if (utf16.IsEmpty) return 0;
        var cap = destination.Length;
        var neededInts = checked(cap * 5);
        int[]? rented = cap > StackShapeGlyphCap ? ArrayPool<int>.Shared.Rent(neededInts) : null;
        Span<int> raw = cap == 0
            ? []
            : rented is not null ? rented.AsSpan(0, neededInts) : stackalloc int[neededInts];
        try
        {
            int count;
            try
            {
                count = _bridge.TextShapeInto(inst, utf16, features ?? string.Empty, unchecked((int)script), lang ?? "en", raw);
            }
            catch (Exception ex) when (ex.Message.Contains(TrapPrefix, StringComparison.Ordinal))
            {
                throw WrapTrap(ex);
            }
            if (count <= 0) return 0;
            var toCopy = Math.Min(count, cap);
            for (var i = 0; i < toCopy; i++)
            {
                var off = i * 5;
                destination[i] = new ShapedGlyph(inst, raw[off], raw[off + 1], raw[off + 2], raw[off + 3], raw[off + 4]);
            }
            return count;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    public int GlyphFor(int inst, uint codePoint) =>
        RunGuarded(() => _bridge.TextGlyphFor(inst, unchecked((int)codePoint)));

    public uint ScriptFor(uint codePoint) =>
        unchecked((uint)RunGuarded(() => _bridge.TextScriptFor(unchecked((int)codePoint))));

    public void AnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage)
    {
        if (codePoints.IsEmpty) return;
        if (!scripts.IsEmpty && scripts.Length < codePoints.Length)
            throw new ArgumentException("Scripts span is shorter than codePoints.", nameof(scripts));
        var covLen = checked(codePoints.Length * instances.Length);
        if (!coverage.IsEmpty && coverage.Length < covLen)
            throw new ArgumentException("Coverage span is shorter than codePoints * instances.", nameof(coverage));
        try
        {
            var rc = _bridge.TextAnalyzeCodePoints(
                codePoints,
                instances,
                scripts.IsEmpty ? default : scripts[..codePoints.Length],
                coverage.IsEmpty || covLen == 0 ? default : coverage[..covLen]);
            if (rc < 0)
                throw new InvalidOperationException($"Code point analysis failed with status {rc}.");
        }
        catch (Exception ex) when (ex.Message.Contains(TrapPrefix, StringComparison.Ordinal))
        {
            throw WrapTrap(ex);
        }
    }

    public FontMetrics GetMetrics(int inst)
    {
        var raw = RunGuarded(() => _bridge.TextMetrics(inst));
        if (raw.Length < 6)
            throw new InvalidOperationException($"Expected 6 metric values for instance {inst}, got {raw.Length}.");
        // FreeType returns negative descender; FontMetrics expects positive below baseline.
        return new FontMetrics(raw[0], raw[1], 0 - raw[2], raw[3], raw[4], raw[5]);
    }

    public RasterizedGlyph Rasterize(int inst, uint glyphId, uint size26_6, uint bin)
    {
        if (bin > 3)
            throw new ArgumentOutOfRangeException(nameof(bin), bin, "Subpixel bin must be in the range 0..3.");
        var raw = RunGuarded(() => _bridge.TextRasterize(inst, unchecked((int)glyphId), unchecked((int)size26_6), unchecked((int)bin)));
        if (raw.Length < 16)
            throw new InvalidOperationException($"Glyph {glyphId} of instance {inst} could not be rendered.");
        var span = raw.AsSpan();
        var width = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(0, 4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(4, 4));
        var left = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(8, 4));
        var top = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12, 4));
        var byteCount = checked(width * height);
        if (raw.Length < 16 + byteCount)
            throw new InvalidOperationException($"Truncated raster payload for glyph {glyphId}: expected {16 + byteCount} bytes, got {raw.Length}.");
        var coverage = byteCount == 0 ? [] : span.Slice(16, byteCount).ToArray();
        return new RasterizedGlyph(width, height, left, top, coverage);
    }

    public ProbeVerdict ProbeFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting, uint? testCodePoint = null)
    {
        if (bytes.IsEmpty) return ProbeVerdict.Broken;
        var cp = testCodePoint.HasValue ? unchecked((int)testCodePoint.Value) : -1;
        return _bridge.TextProbeFace(bytes, unchecked((int)index), hinting == Hinting.Light ? 1 : 0, cp) switch
        {
            0 => ProbeVerdict.Ok,
            1 => ProbeVerdict.Uncovered,
            _ => ProbeVerdict.Broken,
        };
    }

    /// <summary>Resets to a clean WASM instance so <see cref="TextEngine"/> can replay surviving faces and instances.</summary>
    public void Rebuild() => _bridge.TextRebuild(replay: false);

    /// <summary>Rebuilds the WASM instance and replays previously loaded faces and instances inside the JS sandbox.</summary>
    public void RebuildAndReplay() => _bridge.TextRebuild(replay: true);

    private static T RunGuarded<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception ex) when (ex.Message.Contains(TrapPrefix, StringComparison.Ordinal))
        {
            throw WrapTrap(ex);
        }
    }

    private static TextBackendTrapException WrapTrap(Exception ex)
    {
        var idx = ex.Message.IndexOf(TrapPrefix, StringComparison.Ordinal);
        return new TextBackendTrapException(ex.Message[(idx + TrapPrefix.Length)..], ex);
    }
}

using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Icicle.Native;

namespace Icicle.Text;

internal static unsafe partial class NativeTextBindings
{
    private const string LibraryName = "icicle_text";

    static NativeTextBindings()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeTextBindings).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return 0;
        return NativeLibSearch.Load(LibraryName, "ICICLE_TEXT_LIB");
    }

    internal static string ComputeLibrarySha256()
    {
        var path = NativeLibSearch.ResolvePath(LibraryName, "ICICLE_TEXT_LIB");
        if (path is null || !File.Exists(path))
            return string.Empty;
        return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    }

    [LibraryImport(LibraryName)]
    internal static partial void* itx_alloc(uint n);

    [LibraryImport(LibraryName)]
    internal static partial void itx_free(void* p);

    [LibraryImport(LibraryName)]
    internal static partial nint itx_version();

    [LibraryImport(LibraryName)]
    internal static partial int itx_face_load(byte* bytes, uint len, uint index, uint hinting);

    [LibraryImport(LibraryName)]
    internal static partial int itx_face_unload(int handle);

    [LibraryImport(LibraryName)]
    internal static partial int itx_instance(int face, float wght, float opsz);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int itx_shape_into(int inst, char* utf16, uint len, string features, uint script, string lang, int* output, uint outCap);

    [LibraryImport(LibraryName)]
    internal static partial int* itx_shape_buffer();

    [LibraryImport(LibraryName)]
    internal static partial int itx_glyph_for(int inst, uint codePoint);

    [LibraryImport(LibraryName)]
    internal static partial uint itx_script(uint codePoint);

    [LibraryImport(LibraryName)]
    internal static partial int itx_analyze_codepoints(uint* codepoints, uint cpCount, int* insts, uint instCount, uint* scriptsOut, byte* coverageOut);

    [LibraryImport(LibraryName)]
    internal static partial void itx_metrics(int inst, int* output);

    [LibraryImport(LibraryName)]
    internal static partial byte* itx_raster(int inst, uint glyphId, uint size26_6, uint bin);
}

/// <summary>
/// Thread-safe <see cref="ITextRasterBackend"/> calling the native <c>icicle_text</c> shared library
/// (FreeType + HarfBuzz compiled with <c>HB_NO_MT</c>, synchronized behind a single lock).
/// </summary>
public sealed unsafe class NativeTextBackend : ITextRasterBackend
{
    // libicicle_text stores process-global static tables and scratch buffers with HB_NO_MT.
    private static readonly Lock Sync = new();
    private static string? _cachedVersion;
    private static string? _cachedSha256;

    public string Version
    {
        get
        {
            var v = Volatile.Read(ref _cachedVersion);
            if (v is not null)
                return v;
            lock (Sync)
            {
                v = Volatile.Read(ref _cachedVersion);
                if (v is not null)
                    return v;
                v = Marshal.PtrToStringUTF8(NativeTextBindings.itx_version()) ?? string.Empty;
                Volatile.Write(ref _cachedVersion, v);
                return v;
            }
        }
    }

    public string BackendSha256 => _cachedSha256 ??= NativeTextBindings.ComputeLibrarySha256();

    public int LoadFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting)
    {
        if (bytes.IsEmpty || !SfntInspector.HasValidStructure(bytes, index))
            return -1;

        lock (Sync)
        {
            return LoadFaceLocked(bytes, index, hinting);
        }
    }

    public void UnloadFace(int face)
    {
        if (face < 0)
            return;

        lock (Sync)
        {
            NativeTextBindings.itx_face_unload(face);
        }
    }

    public int GetInstance(int face, float wght, float opsz)
    {
        lock (Sync)
        {
            return NativeTextBindings.itx_instance(face, wght, opsz);
        }
    }

    private const int StackShapeGlyphCap = 256;

    public ShapedGlyph[] Shape(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang)
    {
        if (utf16.IsEmpty)
            return [];

        var feat = features ?? string.Empty;
        var language = lang ?? "en";
        var stackCap = Math.Min(StackShapeGlyphCap, Math.Max(16, utf16.Length * 2));
        int* stackBuf = stackalloc int[stackCap * 5];

        lock (Sync)
        {
            int count;
            fixed (char* ptr = utf16)
            {
                count = NativeTextBindings.itx_shape_into(inst, ptr, (uint)utf16.Length, feat, script, language, stackBuf, (uint)stackCap);
            }

            if (count <= 0)
                return [];

            var src = count <= stackCap ? stackBuf : NativeTextBindings.itx_shape_buffer();
            if (src == null)
                return [];

            var glyphs = new ShapedGlyph[count];
            CopyShapedGlyphs(inst, src, glyphs);
            return glyphs;
        }
    }

    public int ShapeInto(int inst, ReadOnlySpan<char> utf16, string features, uint script, string lang, Span<ShapedGlyph> destination)
    {
        if (utf16.IsEmpty)
            return 0;

        var feat = features ?? string.Empty;
        var language = lang ?? "en";
        var cap = destination.Length;
        int[]? rented = cap > StackShapeGlyphCap ? ArrayPool<int>.Shared.Rent(checked(cap * 5)) : null;
        Span<int> stackBuf = rented is null && cap > 0 ? stackalloc int[cap * 5] : default;

        try
        {
            lock (Sync)
            {
                int count;
                fixed (char* utfPtr = utf16)
                fixed (int* rentedPtr = rented)
                fixed (int* stackPtr = stackBuf)
                {
                    var rawOut = cap == 0 ? null : (rented is not null ? rentedPtr : stackPtr);
                    count = NativeTextBindings.itx_shape_into(inst, utfPtr, (uint)utf16.Length, feat, script, language, rawOut, (uint)cap);
                    if (count <= 0)
                        return 0;

                    var toCopy = Math.Min(count, cap);
                    if (toCopy > 0 && rawOut != null)
                        CopyShapedGlyphs(inst, rawOut, destination[..toCopy]);
                    return count;
                }
            }
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static void CopyShapedGlyphs(int inst, int* src, Span<ShapedGlyph> dst)
    {
        for (var g = 0; g < dst.Length; g++)
        {
            var p = src + g * 5;
            dst[g] = new ShapedGlyph(inst, p[0], p[1], p[2], p[3], p[4]);
        }
    }

    public int GlyphFor(int inst, uint codePoint)
    {
        lock (Sync)
        {
            return NativeTextBindings.itx_glyph_for(inst, codePoint);
        }
    }

    public uint ScriptFor(uint codePoint)
    {
        lock (Sync)
        {
            return NativeTextBindings.itx_script(codePoint);
        }
    }

    public void AnalyzeCodePoints(ReadOnlySpan<uint> codePoints, ReadOnlySpan<int> instances, Span<uint> scripts, Span<byte> coverage)
    {
        if (codePoints.IsEmpty)
            return;
        if (!scripts.IsEmpty && scripts.Length < codePoints.Length)
            throw new ArgumentException("Scripts span is shorter than codePoints.", nameof(scripts));
        if (!coverage.IsEmpty && coverage.Length < checked(codePoints.Length * instances.Length))
            throw new ArgumentException("Coverage span is shorter than codePoints * instances.", nameof(coverage));

        lock (Sync)
        {
            fixed (uint* cpPtr = codePoints)
            fixed (int* instPtr = instances)
            fixed (uint* scriptPtr = scripts)
            fixed (byte* covPtr = coverage)
            {
                _ = NativeTextBindings.itx_analyze_codepoints(
                    cpPtr,
                    (uint)codePoints.Length,
                    instances.IsEmpty ? null : instPtr,
                    (uint)instances.Length,
                    scripts.IsEmpty ? null : scriptPtr,
                    coverage.IsEmpty ? null : covPtr);
            }
        }
    }

    public FontMetrics GetMetrics(int inst)
    {
        int* raw = stackalloc int[6];
        lock (Sync)
        {
            NativeTextBindings.itx_metrics(inst, raw);
        }
        return new FontMetrics(raw[0], raw[1], 0 - raw[2], raw[3], raw[4], raw[5]);
    }

    public RasterizedGlyph Rasterize(int inst, uint glyphId, uint size26_6, uint bin)
    {
        if (bin > 3)
            throw new ArgumentOutOfRangeException(nameof(bin), bin, "Subpixel bin must be in the range 0..3.");

        lock (Sync)
        {
            var ptr = NativeTextBindings.itx_raster(inst, glyphId, size26_6, bin);
            if (ptr == null)
                throw new InvalidOperationException($"Glyph {glyphId} of instance {inst} could not be rendered.");

            var width = Unsafe.ReadUnaligned<int>(ptr);
            var height = Unsafe.ReadUnaligned<int>(ptr + 4);
            var left = Unsafe.ReadUnaligned<int>(ptr + 8);
            var top = Unsafe.ReadUnaligned<int>(ptr + 12);
            var byteCount = checked(width * height);
            var coverage = byteCount == 0
                ? []
                : new ReadOnlySpan<byte>(ptr + 16, byteCount).ToArray();
            return new RasterizedGlyph(width, height, left, top, coverage);
        }
    }

    public ProbeVerdict ProbeFace(ReadOnlySpan<byte> bytes, uint index, Hinting hinting, uint? testCodePoint = null)
    {
        if (bytes.IsEmpty || !SfntInspector.HasValidStructure(bytes, index))
            return ProbeVerdict.Broken;

        lock (Sync)
        {
            var face = LoadFaceLocked(bytes, index, hinting);
            if (face < 0)
                return ProbeVerdict.Broken;

            try
            {
                var inst = NativeTextBindings.itx_instance(face, 400f, 14f);
                if (inst < 0)
                    return ProbeVerdict.Broken;

                var glyph = testCodePoint is { } cp ? NativeTextBindings.itx_glyph_for(inst, cp) : 0;
                if (testCodePoint.HasValue && glyph == 0)
                    return ProbeVerdict.Uncovered;

                var raster = NativeTextBindings.itx_raster(inst, (uint)glyph, 16u * 64u, 0u);
                return raster == null ? ProbeVerdict.Broken : ProbeVerdict.Ok;
            }
            finally
            {
                NativeTextBindings.itx_face_unload(face);
            }
        }
    }

    private static int LoadFaceLocked(ReadOnlySpan<byte> bytes, uint index, Hinting hinting)
    {
        var len = (uint)bytes.Length;
        var mem = (byte*)NativeTextBindings.itx_alloc(len);
        if (mem == null)
            return -1;

        bytes.CopyTo(new Span<byte>(mem, bytes.Length));
        var face = NativeTextBindings.itx_face_load(mem, len, index, hinting == Hinting.Light ? 1u : 0u);
        if (face < 0)
            NativeTextBindings.itx_free(mem);
        return face;
    }
}

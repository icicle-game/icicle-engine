using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Core;

namespace Icicle.Text;

/// <summary>
/// High-level text shaping, caching, rasterization, and fallback manager over an <see cref="ITextRasterBackend"/>.
/// </summary>
public sealed partial class TextEngine : ITextShaper, IDisposable
{
    private const int ShapeCacheCapacity = 8192;
    private const int LayoutCacheCapacity = 8192;
    private const int MissingLimit = 64;
    private const uint CjkProbe = 0x4E2D; // 中

    private static readonly uint ScriptCommon = MakeTag('Z', 'y', 'y', 'y');
    private static readonly uint ScriptInherited = MakeTag('Z', 'i', 'n', 'h');
    private static readonly uint ScriptUnknown = MakeTag('Z', 'z', 'z', 'z');

    private static readonly (string File, string Family, Hinting Hinting)[] BundledSpecs =
    [
        ("Inter.ttf", "Inter", Hinting.Light),
        ("JetBrainsMono.ttf", "JetBrains Mono", Hinting.Light),
        ("NotoSansSC-GB2312.ttf", "Noto Sans SC", Hinting.Light),
        ("icicle-icons.ttf", "Icicle Icons", Hinting.None),
    ];

    private static readonly TextLayoutOptions DefaultLayoutOptions = new();
    private static readonly Lock SingletonLock = new();
    private static Func<Task<ITextRasterBackend>>? _defaultBackendFactory;
    private static Task<TextEngine>? _singleton;

    private readonly ITextRasterBackend _backend;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Family> _families = new(StringComparer.Ordinal);
    private readonly List<uint> _missing = [];
    private readonly LruCache<ShapeCacheKey, ShapedGlyph[]> _shapeCache = new(ShapeCacheCapacity, ShapeCacheKeyComparer.Instance);
    private readonly LruCache<LayoutCacheKey, TextLayout> _layoutCache = new(LayoutCacheCapacity);
    private readonly Dictionary<int, FontMetrics> _metricsCache = [];
    private readonly HashSet<Action> _listeners = [];
    private readonly List<FaceRecord> _faceOrder = [];
    private readonly Dictionary<int, FaceRecord> _faces = [];
    private readonly List<InstanceRecord> _instanceOrder = [];
    private readonly Dictionary<int, InstanceRecord> _instances = [];
    private readonly HashSet<uint> _asked = [];
    private readonly List<int> _systemFaces = [];
    private readonly HashSet<FontFileKey> _loaded = [];
    private readonly HashSet<FontFileKey> _broken = [];
    private readonly UnlockedShaper _unlockedShaper;

    private FontFallback? _fallback;
    private Task _queue = Task.CompletedTask;
    private int _revision;
    private int? _culprit;
    private bool _disposed;

    private TextEngine(ITextRasterBackend backend)
    {
        _backend = backend;
        _unlockedShaper = new UnlockedShaper(this);
        Version = backend.Version;

        var bundledIds = new int[BundledSpecs.Length];
        for (var i = 0; i < BundledSpecs.Length; i++)
        {
            var spec = BundledSpecs[i];
            var bytes = BundledFonts.ReadBytes(spec.File);
            bundledIds[i] = LoadFaceLocked(bytes, spec.Hinting, spec.Family, spec.File, FaceSource.Bundled, path: null, index: 0, out _);
        }

        var (interFace, monoFace, cjkFace, iconFace) = (bundledIds[0], bundledIds[1], bundledIds[2], bundledIds[3]);
        _families["ui"] = new Family([interFace, cjkFace], ["tnum"], fallback: true);
        _families["mono"] = new Family([monoFace, cjkFace], [], fallback: true);
        // Icons are looked up by code point, never shaped, and unhinted so round shapes stay symmetric.
        _families["icon"] = new Family([iconFace], [], fallback: false);
    }

    /// <summary>
    /// Registers a custom default backend factory (for example, a browser WebAssembly backend).
    /// Pass <see langword="null"/> to restore <see cref="NativeTextBackend"/>.
    /// </summary>
    public static void RegisterDefaultBackendFactory(Func<Task<ITextRasterBackend>>? factory)
    {
        lock (SingletonLock)
        {
            _defaultBackendFactory = factory;
            _singleton = null;
        }
    }

    /// <summary>Returns the shared singleton <see cref="TextEngine"/>, initializing it on first call.</summary>
    public static Task<TextEngine> LoadAsync()
    {
        lock (SingletonLock)
        {
            if (_singleton is { IsFaulted: false, IsCanceled: false })
                return _singleton;

            var factory = _defaultBackendFactory;
            _singleton = factory is null
                ? Task.FromResult(Create(new NativeTextBackend()))
                : LoadWithFactoryAsync(factory);
            return _singleton;
        }
    }

    /// <summary>Creates an independent <see cref="TextEngine"/> instance over <paramref name="backend"/>.</summary>
    public static TextEngine Create(ITextRasterBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        return new TextEngine(backend);
    }

    /// <summary><c>"freetype &lt;version&gt;; harfbuzz &lt;version&gt;"</c>.</summary>
    public string Version { get; }

    /// <summary>Most recent code points no face in the queried family covered (oldest dropped past 64).</summary>
    public IReadOnlyList<uint> Missing
    {
        get
        {
            lock (_lock)
            {
                return [.. _missing];
            }
        }
    }

    /// <summary>Monotonically increases whenever loaded faces change (face added to existing family, fallback added, or trapped face isolated).</summary>
    public int Revision => Volatile.Read(ref _revision);

    /// <summary>Sets the system font fallback callback and queues any already-missing code points.</summary>
    public void UseFallback(FontFallback? fallback)
    {
        lock (_lock)
        {
            _fallback = fallback;
            if (fallback is null)
                return;
            foreach (var cp in _missing.ToArray())
                AskLocked(cp);
        }
    }

    /// <summary>Unloads every font face owned by this engine instance.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var face in _faceOrder)
                _backend.UnloadFace(face.Id);
            _faceOrder.Clear();
            _faces.Clear();
            _instanceOrder.Clear();
            _instances.Clear();
            _families.Clear();
            _systemFaces.Clear();
            _metricsCache.Clear();
            _shapeCache.Clear();
            _layoutCache.Clear();
            _listeners.Clear();
        }
    }

    /// <summary>Subscribes to face-chain changes and returns an action that removes the subscription.</summary>
    public Action OnFacesChanged(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_lock)
        {
            _listeners.Add(listener);
        }
        return () =>
        {
            lock (_lock)
            {
                _listeners.Remove(listener);
            }
        };
    }

    /// <summary>Completes once every fallback lookup queued so far has loaded its font or given up.</summary>
    public Task SettledAsync()
    {
        lock (_lock)
        {
            return _queue;
        }
    }

    /// <summary>Returns a diagnostic snapshot of the engine version, active faces, instance count, and missing code points.</summary>
    public TextEngineReport Report()
    {
        var match = VersionRegex().Match(Version);
        var freetype = match.Success ? match.Groups[1].Value : string.Empty;
        var harfbuzz = match.Success ? match.Groups[2].Value : string.Empty;
        var backendSha = _backend.BackendSha256;

        List<FaceRecord> active;
        int instanceCount;
        uint[] missingCopy;
        lock (_lock)
        {
            active = new List<FaceRecord>(_faceOrder.Count);
            foreach (var face in _faceOrder)
            {
                if (!face.Blocked)
                    active.Add(face);
            }
            instanceCount = _instances.Count;
            missingCopy = [.. _missing];
        }

        var reports = new FaceReport[active.Count];
        for (var i = 0; i < active.Count; i++)
        {
            var f = active[i];
            f.Sha256 ??= ComputeSha256Hex(f.Bytes!);
            reports[i] = new FaceReport(f.Family, f.Name, f.Source, f.Path, f.Sha256, f.Axes);
        }

        return new TextEngineReport(
            new TextEngineVersionInfo(freetype, harfbuzz, backendSha),
            reports,
            instanceCount,
            missingCopy);
    }

    /// <summary>
    /// Probes and registers a font face at the end of <paramref name="family"/> (creating it if absent).
    /// Throws <see cref="InvalidOperationException"/> if the font fails probing or loading.
    /// </summary>
    public int RegisterFace(ReadOnlySpan<byte> bytes, string family, Hinting hinting = Hinting.Light)
    {
        ArgumentException.ThrowIfNullOrEmpty(family);
        if (_backend.ProbeFace(bytes, 0, hinting) != ProbeVerdict.Ok)
            throw new InvalidOperationException("The font could not be read.");

        Action[]? notify;
        int faceId;
        lock (_lock)
        {
            faceId = LoadFaceLocked(bytes, hinting, family, family, FaceSource.Project, path: null, index: 0, out notify);
            if (_families.TryGetValue(family, out var existing))
            {
                existing.Faces.Add(faceId);
                notify = FacesChangedLocked();
            }
            else
            {
                _families[family] = new Family([faceId], [], fallback: false);
            }
        }
        Dispatch(notify);
        return faceId;
    }

    public IReadOnlyList<ShapedGlyph> Shape(string text, ShapeStyle style)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(style);
        return Guarded((text, style), static (self, s) => self.ShapeLocked(s.text, s.style));
    }

    public FontMetrics Metrics(int instance) =>
        Guarded(instance, static (self, inst) => self.MetricsLocked(inst));

    public int Primary(ShapeStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return Guarded(style, static (self, s) => self.PrimaryLocked(s));
    }

    /// <summary>Nominal glyph id for <paramref name="codePoint"/> without shaping, or 0 when absent or blocked.</summary>
    public int GlyphFor(int instance, uint codePoint) =>
        Guarded((instance, codePoint), static (self, s) => self.IsBlockedLocked(s.instance) ? 0 : self.GlyphOfLocked(s.instance, s.codePoint));

    /// <summary>Shapes, wraps, and truncates <paramref name="content"/>; caches the 8192 most recently used layouts.</summary>
    public TextLayout Layout(string content, TextStyle style, TextLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(style);
        return Guarded((content, style, options ?? DefaultLayoutOptions), static (self, s) => self.LayoutTextLocked(s.content, s.style, s.Item3));
    }

    /// <summary>Shapes, wraps, and truncates rich <paramref name="content"/> spans; caches the 8192 most recently used layouts.</summary>
    public TextLayout Layout(IReadOnlyList<TextSpan> content, TextStyle style, TextLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(style);
        return Guarded((content, style, options ?? DefaultLayoutOptions), static (self, s) => self.LayoutSpansLocked(s.content, s.style, s.Item3));
    }

    /// <summary>Rasterizes <paramref name="glyphId"/> at 26.6 fixed-point device pixels and horizontal bin <c>0..3</c>.</summary>
    public RasterizedGlyph Rasterize(int instance, uint glyphId, uint size26_6, uint bin) =>
        Guarded((instance, glyphId, size26_6, bin), static (self, s) => self.RasterizeLocked(s.instance, s.glyphId, s.size26_6, s.bin));

    private TextLayout LayoutTextLocked(string content, TextStyle style, TextLayoutOptions opts)
    {
        var key = new LayoutCacheKey(content, default, StyleKey.From(style), OptionsKey.From(opts));
        if (_layoutCache.TryGet(in key, out var hit))
            return hit;

        var laid = TextLayoutEngine.LayoutText(_unlockedShaper, content, style, opts);
        _layoutCache.Set(key.Snapshot(), laid);
        return laid;
    }

    private TextLayout LayoutSpansLocked(IReadOnlyList<TextSpan> content, TextStyle style, TextLayoutOptions opts)
    {
        var key = new LayoutCacheKey(null, new SpansKey(content), StyleKey.From(style), OptionsKey.From(opts));
        if (_layoutCache.TryGet(in key, out var hit))
            return hit;

        var laid = TextLayoutEngine.LayoutText(_unlockedShaper, content, style, opts);
        _layoutCache.Set(key.Snapshot(), laid);
        return laid;
    }

    private RasterizedGlyph RasterizeLocked(int instance, uint glyphId, uint size26_6, uint bin)
    {
        if (IsBlockedLocked(instance))
            return new RasterizedGlyph(0, 0, 0, 0, []);
        _culprit = _instances.TryGetValue(instance, out var rec) ? rec.Face : null;
        return _backend.Rasterize(instance, glyphId, size26_6, bin);
    }

    private static async Task<TextEngine> LoadWithFactoryAsync(Func<Task<ITextRasterBackend>> factory)
    {
        var backend = await factory().ConfigureAwait(false);
        return Create(backend);
    }

    private TResult Guarded<TState, TResult>(in TState state, Func<TextEngine, TState, TResult> run)
    {
        List<Action[]>? pending = null;
        try
        {
            lock (_lock)
            {
                for (;;)
                {
                    _culprit = null;
                    try
                    {
                        return run(this, state);
                    }
                    catch (TextBackendTrapException)
                    {
                        var healed = HealLocked(out var notify);
                        if (notify is not null)
                        {
                            pending ??= [];
                            pending.Add(notify);
                        }
                        if (!healed)
                            throw;
                    }
                }
            }
        }
        finally
        {
            if (pending is not null)
            {
                foreach (var listeners in pending)
                    Dispatch(listeners);
            }
        }
    }

    private int LoadFaceLocked(
        ReadOnlySpan<byte> bytes,
        Hinting hinting,
        string family,
        string name,
        FaceSource source,
        string? path,
        uint index,
        out Action[]? notify)
    {
        notify = null;
        var faceId = -1;
        try
        {
            faceId = _backend.LoadFace(bytes, index, hinting);
        }
        catch (TextBackendTrapException)
        {
            if (_backend.CanRebuild)
                notify = RebuildLocked();
        }

        if (faceId < 0)
            throw new InvalidOperationException("The font could not be read.");

        var axes = SfntInspector.SfntAxes(bytes, (int)index);
        // Only retain managed font bytes when the backend can rebuild and replay faces after a trap.
        var retain = _backend.CanRebuild;
        var record = new FaceRecord(
            faceId,
            family,
            name,
            source,
            path,
            retain ? bytes.ToArray() : null,
            index,
            hinting,
            axes,
            retain ? null : ComputeSha256Hex(bytes));
        _faceOrder.Add(record);
        _faces[faceId] = record;
        return faceId;
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    private Action[]? FacesChangedLocked()
    {
        _shapeCache.Clear();
        _layoutCache.Clear();
        Volatile.Write(ref _revision, _revision + 1);
        return _listeners.Count == 0 ? null : [.. _listeners];
    }

    private Action[]? RebuildLocked()
    {
        _backend.Rebuild();
        _faces.Clear();
        _metricsCache.Clear();

        var faceRemap = new Dictionary<int, int>(_faceOrder.Count);
        foreach (var face in _faceOrder)
        {
            var newId = _backend.LoadFace(face.Bytes!, face.Index, face.Hinting);
            faceRemap[face.Id] = newId;
            face.Id = newId;
            _faces[newId] = face;
        }

        foreach (var fam in _families.Values)
        {
            for (var i = 0; i < fam.Faces.Count; i++)
                fam.Faces[i] = faceRemap[fam.Faces[i]];
        }
        for (var i = 0; i < _systemFaces.Count; i++)
            _systemFaces[i] = faceRemap[_systemFaces[i]];

        _instances.Clear();
        foreach (var inst in _instanceOrder)
        {
            inst.Face = faceRemap[inst.Face];
            var newInstId = _backend.GetInstance(inst.Face, inst.Wght, inst.Opsz);
            inst.Id = newInstId;
            if (newInstId >= 0)
                _instances[newInstId] = inst;
        }

        return FacesChangedLocked();
    }

    private bool HealLocked(out Action[]? notify)
    {
        notify = null;
        var blocking = false;
        if (_culprit is { } blameId &&
            _faces.TryGetValue(blameId, out var blame) &&
            blame.Source != FaceSource.Bundled &&
            !blame.Blocked)
        {
            blame.Blocked = true;
            if (blame.Path is not null)
                _broken.Add(new FontFileKey(blame.Path, blame.Index));

            List<string>? emptyFamilies = null;
            foreach (var (name, family) in _families)
            {
                family.Faces.RemoveAll(f => f == blameId);
                if (family.Faces.Count == 0)
                {
                    emptyFamilies ??= [];
                    emptyFamilies.Add(name);
                }
            }
            if (emptyFamilies is not null)
            {
                foreach (var name in emptyFamilies)
                    _families.Remove(name);
            }
            blocking = true;
        }

        if (_backend.CanRebuild)
            notify = RebuildLocked();
        else if (blocking)
            notify = FacesChangedLocked();

        return blocking;
    }

    private Family FamilyOfLocked(ShapeStyle style)
    {
        if (!_families.TryGetValue(style.Family, out var family))
            throw new InvalidOperationException($"Unknown font family \"{style.Family}\".");
        return family;
    }

    private int InstanceOfLocked(int face, ShapeStyle style)
    {
        _culprit = face;
        var wght = (float)(style.Weight ?? 400.0);
        var opsz = (float)Math.Floor(style.Size + 0.5);
        var inst = _backend.GetInstance(face, wght, opsz);
        if (inst >= 0 && !_instances.ContainsKey(inst))
        {
            var rec = new InstanceRecord(inst, face, wght, opsz);
            _instances[inst] = rec;
            _instanceOrder.Add(rec);
        }
        return inst;
    }

    private int GlyphOfLocked(int inst, uint cp)
    {
        _culprit = _instances.TryGetValue(inst, out var rec) ? rec.Face : null;
        return _backend.GlyphFor(inst, cp);
    }

    private bool CoveredByFaceLocked(int face, uint cp) =>
        GlyphOfLocked(InstanceOfLocked(face, new ShapeStyle(string.Empty, 14)), cp) != 0;

    private bool IsBlockedLocked(int inst) =>
        _instances.TryGetValue(inst, out var rec) &&
        _faces.TryGetValue(rec.Face, out var face) &&
        face.Blocked;

    private int PrimaryLocked(ShapeStyle style) =>
        InstanceOfLocked(FamilyOfLocked(style).Faces[0], style);

    private FontMetrics MetricsLocked(int inst)
    {
        if (_metricsCache.TryGetValue(inst, out var hit))
            return hit;
        _culprit = _instances.TryGetValue(inst, out var rec) ? rec.Face : null;
        var m = _backend.GetMetrics(inst);
        _metricsCache[inst] = m;
        return m;
    }

    private IReadOnlyList<ShapedGlyph> ShapeLocked(string text, ShapeStyle style)
    {
        var family = FamilyOfLocked(style);
        if (text.Length == 0)
            return [];

        var chainLen = family.Faces.Count;
        var chain = chainLen <= 16 ? stackalloc int[chainLen] : new int[chainLen];
        for (var i = 0; i < chainLen; i++)
            chain[i] = InstanceOfLocked(family.Faces[i], style);

        var primary = chain[0];
        var lang = style.Lang ?? "en";
        var ownFeatures = style.Features ?? [];
        var isZh = lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var maxCps = text.Length + (isZh ? 1 : 0);
        uint[]? rentedCps = maxCps > 128 ? ArrayPool<uint>.Shared.Rent(maxCps) : null;
        int[]? rentedAt = maxCps > 128 ? ArrayPool<int>.Shared.Rent(text.Length) : null;
        uint[]? rentedScripts = maxCps > 128 ? ArrayPool<uint>.Shared.Rent(maxCps) : null;
        var maxCov = checked(maxCps * chainLen);
        byte[]? rentedCov = maxCov > 512 ? ArrayPool<byte>.Shared.Rent(maxCov) : null;

        try
        {
            var codePoints = rentedCps is not null ? rentedCps.AsSpan(0, maxCps) : stackalloc uint[maxCps];
            var offsets = rentedAt is not null ? rentedAt.AsSpan(0, text.Length) : stackalloc int[text.Length];

            var cpCount = 0;
            for (var at = 0; at < text.Length;)
            {
                var c = text[at];
                uint cp;
                int step;
                if (char.IsHighSurrogate(c) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]))
                {
                    cp = (uint)char.ConvertToUtf32(c, text[at + 1]);
                    step = 2;
                }
                else
                {
                    cp = c;
                    step = 1;
                }
                codePoints[cpCount] = cp;
                offsets[cpCount] = at;
                cpCount++;
                at += step;
            }

            var queryCount = cpCount;
            if (isZh)
                codePoints[queryCount++] = CjkProbe;

            var queryCps = codePoints[..queryCount];
            var scripts = (rentedScripts is not null ? rentedScripts.AsSpan(0, queryCount) : stackalloc uint[queryCount]);
            var covLen = queryCount * chainLen;
            var coverage = (rentedCov is not null ? rentedCov.AsSpan(0, covLen) : stackalloc byte[covLen]);

            if (!_backend.CanRebuild)
            {
                _backend.AnalyzeCodePoints(queryCps, chain, scripts, coverage);
            }
            else
            {
                for (var c = 0; c < queryCount; c++)
                {
                    var cp = queryCps[c];
                    scripts[c] = _backend.ScriptFor(cp);
                    var row = c * chainLen;
                    for (var i = 0; i < chainLen; i++)
                        coverage[row + i] = GlyphOfLocked(chain[i], cp) != 0 ? (byte)1 : (byte)0;
                }
            }

            int? cjkIdx = null;
            if (isZh)
            {
                var probeRow = cpCount * chainLen;
                for (var i = 0; i < chainLen; i++)
                {
                    if (coverage[probeRow + i] != 0)
                    {
                        cjkIdx = i;
                        break;
                    }
                }
            }

            // Weak scripts inherit from surrounding strong scripts.
            var points = new CodePointInfo[cpCount];
            uint firstStrong = 0;
            var hasStrong = false;
            for (var i = 0; i < cpCount; i++)
            {
                var script = scripts[i];
                var strong = !IsWeak(script);
                if (strong && !hasStrong)
                {
                    firstStrong = script;
                    hasStrong = true;
                }
                points[i] = new CodePointInfo(codePoints[i], offsets[i], script, script, strong);
            }

            var currentScript = firstStrong;
            for (var i = 0; i < cpCount; i++)
            {
                var p = points[i];
                if (p.Strong)
                    currentScript = p.Script;
                points[i] = p with { Script = currentScript };
            }

            var boundaries = TextLayoutEngine.BuildGraphemeBoundaries(text);
            var output = new List<ShapedGlyph>(cpCount);
            var candidates = chainLen + 1 <= 17 ? stackalloc int[chainLen + 1] : new int[chainLen + 1];
            var faceOfAll = cpCount <= 128 ? stackalloc int[cpCount] : new int[cpCount];
            var need = new List<int>(4);

            for (var start = 0; start < cpCount;)
            {
                var end = start;
                var segScript = points[start].Script;
                while (end < cpCount && points[end].Script == segScript)
                    end++;

                var segLen = end - start;
                var anyStrong = false;
                for (var i = start; i < end; i++)
                {
                    if (points[i].Strong)
                    {
                        anyStrong = true;
                        break;
                    }
                }

                var chosenIdx = 0;
                for (var ci = 0; ci < chainLen; ci++)
                {
                    var found = false;
                    for (var i = start; i < end; i++)
                    {
                        if ((!anyStrong || points[i].Strong) && coverage[i * chainLen + ci] != 0)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (found)
                    {
                        chosenIdx = ci;
                        break;
                    }
                }

                candidates[0] = chosenIdx;
                for (var ci = 0; ci < chainLen; ci++)
                    candidates[ci + 1] = ci;

                var faceOf = faceOfAll[..segLen];
                for (var c = 0; c < segLen;)
                {
                    var next = c + 1;
                    while (next < segLen && !boundaries[points[start + next].At])
                        next++;

                    need.Clear();
                    for (var i = c; i < next; i++)
                    {
                        if (points[start + i].Own != ScriptInherited)
                            need.Add(start + i);
                    }
                    if (need.Count == 0)
                    {
                        for (var i = c; i < next; i++)
                            need.Add(start + i);
                    }

                    var firstIdx = need[0];
                    var firstCp = points[firstIdx].Cp;
                    int? assignedIdx = null;
                    if (cjkIdx is { } cjk && LineBreaker.IsZhPunctuation(firstCp) && coverage[firstIdx * chainLen + cjk] != 0)
                    {
                        assignedIdx = cjk;
                    }
                    else
                    {
                        for (var k = 0; k < candidates.Length; k++)
                        {
                            var candIdx = candidates[k];
                            var coversAll = true;
                            for (var ni = 0; ni < need.Count; ni++)
                            {
                                if (coverage[need[ni] * chainLen + candIdx] == 0)
                                {
                                    coversAll = false;
                                    break;
                                }
                            }
                            if (coversAll)
                            {
                                assignedIdx = candIdx;
                                break;
                            }
                        }
                    }

                    if (assignedIdx is null)
                    {
                        for (var k = 0; k < candidates.Length; k++)
                        {
                            var candIdx = candidates[k];
                            if (coverage[firstIdx * chainLen + candIdx] != 0)
                            {
                                assignedIdx = candIdx;
                                break;
                            }
                        }
                    }

                    var instFinal = assignedIdx is { } ai ? chain[ai] : primary;
                    for (var ni = 0; ni < need.Count; ni++)
                    {
                        var pIdx = need[ni];
                        var row = pIdx * chainLen;
                        var covered = false;
                        for (var ci = 0; ci < chainLen; ci++)
                        {
                            if (coverage[row + ci] != 0)
                            {
                                covered = true;
                                break;
                            }
                        }
                        if (covered)
                            continue;

                        var cp = points[pIdx].Cp;
                        var existingIdx = _missing.IndexOf(cp);
                        if (existingIdx >= 0)
                            _missing.RemoveAt(existingIdx);
                        _missing.Add(cp);
                        if (_missing.Count > MissingLimit)
                            _missing.RemoveAt(0);
                        if (family.Fallback)
                            AskLocked(cp);
                    }

                    for (var i = c; i < next; i++)
                        faceOf[i] = instFinal;
                    c = next;
                }

                var runScript = IsWeak(segScript) ? 0u : segScript;
                for (var r = 0; r < segLen;)
                {
                    var s = r;
                    while (s < segLen && faceOf[s] == faceOf[r])
                        s++;
                    var from = points[start + r].At;
                    var to = start + s < cpCount ? points[start + s].At : text.Length;
                    var runLen = to - from;
                    var features = FeatureList(family, text.AsSpan(from, runLen), ownFeatures);
                    var shaped = ShapeRunLocked(faceOf[r], text, from, runLen, features, runScript, lang);
                    if (from == 0)
                    {
                        output.AddRange(shaped);
                    }
                    else
                    {
                        for (var gi = 0; gi < shaped.Length; gi++)
                            output.Add(shaped[gi] with { Cluster = shaped[gi].Cluster + from });
                    }
                    r = s;
                }

                start = end;
            }

            return output;
        }
        finally
        {
            if (rentedCps is not null) ArrayPool<uint>.Shared.Return(rentedCps);
            if (rentedAt is not null) ArrayPool<int>.Shared.Return(rentedAt);
            if (rentedScripts is not null) ArrayPool<uint>.Shared.Return(rentedScripts);
            if (rentedCov is not null) ArrayPool<byte>.Shared.Return(rentedCov);
        }
    }

    private ShapedGlyph[] ShapeRunLocked(int inst, string fullText, int from, int length, string features, uint script, string lang)
    {
        var runSpan = fullText.AsSpan(from, length);
        var lookup = new ShapeLookupKey(inst, features, script, lang, runSpan);
        if (_shapeCache.TryGetAlternate(lookup, out var hit))
            return hit;

        _culprit = _instances.TryGetValue(inst, out var rec) ? rec.Face : null;
        var glyphs = _backend.Shape(inst, runSpan, features, script, lang);
        var runText = from == 0 && length == fullText.Length ? fullText : runSpan.ToString();
        _shapeCache.Set(new ShapeCacheKey(inst, features, script, lang, runText), glyphs);
        return glyphs;
    }

    private void AskLocked(uint cp)
    {
        var from = _fallback;
        if (from is null || !_asked.Add(cp))
            return;

        var previous = _queue;
        _queue = RunQueuedFallbackAsync(previous, from, cp);
    }

    private async Task RunQueuedFallbackAsync(Task previous, FontFallback from, uint cp)
    {
        // Always defer out of Shape/UseFallback so synchronous fallback callbacks cannot re-enter under _lock.
        await Task.Yield();
        await previous.ConfigureAwait(false);

        try
        {
            await FallBackAsync(from, cp).ConfigureAwait(false);
        }
        catch
        {
            // Fallback lookup errors leave the missing code point rendered as .notdef.
        }
    }

    private bool IsCoveredBySystemFaceLocked(uint cp)
    {
        foreach (var f in _systemFaces)
        {
            if (_faces.TryGetValue(f, out var rec) && !rec.Blocked && CoveredByFaceLocked(f, cp))
                return true;
        }
        return false;
    }

    private async Task FallBackAsync(FontFallback from, uint cp)
    {
        var alreadyCovered = Guarded(cp, static (self, codePoint) => self.IsCoveredBySystemFaceLocked(codePoint));
        if (alreadyCovered)
            return;

        var file = await from(cp).ConfigureAwait(false);
        if (file is null || file.Index < 0)
            return;

        var key = new FontFileKey(file.Path, (uint)file.Index);
        lock (_lock)
        {
            if (_disposed || _loaded.Contains(key) || _broken.Contains(key))
                return;
        }

        var verdict = _backend.ProbeFace(file.Bytes, (uint)file.Index, Hinting.Light, cp);
        if (verdict == ProbeVerdict.Broken)
        {
            lock (_lock)
            {
                _broken.Add(key);
            }
            return;
        }
        if (verdict != ProbeVerdict.Ok)
            return;

        var sep = file.Path.LastIndexOfAny(['/', '\\']);
        var name = sep >= 0 && sep + 1 < file.Path.Length ? file.Path[(sep + 1)..] : file.Path;

        Action[]? notify = null;
        lock (_lock)
        {
            if (_disposed || _loaded.Contains(key) || _broken.Contains(key))
                return;

            int face;
            try
            {
                face = LoadFaceLocked(file.Bytes, Hinting.Light, file.Name, name, FaceSource.System, file.Path, (uint)file.Index, out notify);
            }
            catch (InvalidOperationException)
            {
                _broken.Add(key);
                goto Done;
            }

            _loaded.Add(key);
            _systemFaces.Add(face);
            foreach (var fam in _families.Values)
            {
                if (fam.Fallback)
                    fam.Faces.Add(face);
            }

            try
            {
                for (var i = _missing.Count - 1; i >= 0; i--)
                {
                    if (CoveredByFaceLocked(face, _missing[i]))
                        _missing.RemoveAt(i);
                }
            }
            catch (TextBackendTrapException)
            {
                var healed = HealLocked(out var healNotify);
                notify = healNotify ?? notify;
                if (!healed)
                    throw;
                goto Done;
            }

            notify = FacesChangedLocked();
        }

    Done:
        Dispatch(notify);
    }

    private static void Dispatch(Action[]? listeners)
    {
        if (listeners is null)
            return;
        foreach (var listener in listeners)
            listener();
    }

    private static string FeatureList(Family family, ReadOnlySpan<char> text, IReadOnlyList<string> own)
    {
        if (family.DigitFeatures.Length == 0 && own.Count == 0)
            return string.Empty;

        StringBuilder? sb = null;
        if (family.DigitFeatures.Length > 0)
        {
            foreach (var match in DigitRunRegex().EnumerateMatches(text))
            {
                sb ??= new StringBuilder();
                for (var i = 0; i < family.DigitFeatures.Length; i++)
                {
                    if (sb.Length > 0)
                        sb.Append(',');
                    sb.Append(family.DigitFeatures[i]);
                    sb.Append('[');
                    sb.Append(match.Index);
                    sb.Append(':');
                    sb.Append(match.Index + match.Length);
                    sb.Append(']');
                }
            }
        }

        if (sb is null)
        {
            if (own.Count == 0)
                return string.Empty;
            if (own.Count == 1)
                return own[0];
            sb = new StringBuilder();
        }

        for (var i = 0; i < own.Count; i++)
        {
            if (sb.Length > 0)
                sb.Append(',');
            sb.Append(own[i]);
        }

        return sb.ToString();
    }

    private static long DoubleBits(double value) =>
        double.IsNaN(value) ? BitConverter.DoubleToInt64Bits(double.NaN)
        : value == 0.0 ? 0L
        : BitConverter.DoubleToInt64Bits(value);

    private static uint MakeTag(char a, char b, char c, char d) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d;

    private static bool IsWeak(uint script) =>
        script == ScriptCommon || script == ScriptInherited || script == ScriptUnknown;

    [GeneratedRegex("[0-9](?:[.,:]?[0-9])*")]
    private static partial Regex DigitRunRegex();

    [GeneratedRegex(@"freetype (\S+); harfbuzz (\S+)")]
    private static partial Regex VersionRegex();

    private readonly record struct CodePointInfo(uint Cp, int At, uint Own, uint Script, bool Strong);

    private readonly record struct FontFileKey(string Path, uint Index);

    private readonly record struct ShapeCacheKey(int Instance, string Features, uint Script, string Lang, string Run);

    private readonly ref struct ShapeLookupKey(int instance, string features, uint script, string lang, ReadOnlySpan<char> run)
    {
        public readonly int Instance = instance;
        public readonly string Features = features;
        public readonly uint Script = script;
        public readonly string Lang = lang;
        public readonly ReadOnlySpan<char> Run = run;
    }

    private sealed class ShapeCacheKeyComparer :
        IEqualityComparer<ShapeCacheKey>,
        IAlternateEqualityComparer<ShapeLookupKey, ShapeCacheKey>
    {
        public static readonly ShapeCacheKeyComparer Instance = new();

        public bool Equals(ShapeCacheKey x, ShapeCacheKey y) =>
            x.Instance == y.Instance &&
            x.Script == y.Script &&
            string.Equals(x.Features, y.Features, StringComparison.Ordinal) &&
            string.Equals(x.Lang, y.Lang, StringComparison.Ordinal) &&
            string.Equals(x.Run, y.Run, StringComparison.Ordinal);

        public int GetHashCode(ShapeCacheKey obj) =>
            HashCode.Combine(
                obj.Instance,
                obj.Script,
                StringComparer.Ordinal.GetHashCode(obj.Features),
                StringComparer.Ordinal.GetHashCode(obj.Lang),
                string.GetHashCode(obj.Run.AsSpan(), StringComparison.Ordinal));

        public bool Equals(ShapeLookupKey alternate, ShapeCacheKey other) =>
            alternate.Instance == other.Instance &&
            alternate.Script == other.Script &&
            string.Equals(alternate.Features, other.Features, StringComparison.Ordinal) &&
            string.Equals(alternate.Lang, other.Lang, StringComparison.Ordinal) &&
            alternate.Run.SequenceEqual(other.Run.AsSpan());

        public int GetHashCode(ShapeLookupKey alternate) =>
            HashCode.Combine(
                alternate.Instance,
                alternate.Script,
                StringComparer.Ordinal.GetHashCode(alternate.Features),
                StringComparer.Ordinal.GetHashCode(alternate.Lang),
                string.GetHashCode(alternate.Run, StringComparison.Ordinal));

        public ShapeCacheKey Create(ShapeLookupKey alternate) =>
            new(alternate.Instance, alternate.Features, alternate.Script, alternate.Lang, alternate.Run.ToString());
    }

    private readonly record struct NullableDoubleKey(bool HasValue, long Bits)
    {
        public static NullableDoubleKey From(double? value) =>
            value is { } v ? new(true, DoubleBits(v)) : default;
    }

    private readonly struct FeaturesKey(IReadOnlyList<string>? items) : IEquatable<FeaturesKey>
    {
        private readonly IReadOnlyList<string>? _items = items;

        public FeaturesKey Snapshot()
        {
            if (_items is null)
                return default;
            if (_items.Count == 0)
                return new(Array.Empty<string>());
            var copy = new string[_items.Count];
            for (var i = 0; i < copy.Length; i++)
                copy[i] = _items[i];
            return new(copy);
        }

        public bool Equals(FeaturesKey other)
        {
            if (ReferenceEquals(_items, other._items))
                return true;
            if (_items is null || other._items is null)
                return false;
            var count = _items.Count;
            if (count != other._items.Count)
                return false;
            for (var i = 0; i < count; i++)
            {
                if (!string.Equals(_items[i], other._items[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is FeaturesKey other && Equals(other);

        public override int GetHashCode()
        {
            if (_items is null)
                return 0;
            var hc = new HashCode();
            hc.Add(_items.Count);
            for (var i = 0; i < _items.Count; i++)
                hc.Add(_items[i], StringComparer.Ordinal);
            return hc.ToHashCode();
        }
    }

    private readonly record struct StyleKey(
        string Family,
        long SizeBits,
        long LineHeightBits,
        NullableDoubleKey Weight,
        FeaturesKey Features,
        string? Lang)
    {
        public static StyleKey From(TextStyle style) => new(
            style.Family,
            DoubleBits(style.Size),
            DoubleBits(style.LineHeight),
            NullableDoubleKey.From(style.Weight),
            new FeaturesKey(style.Features),
            style.Lang);

        public StyleKey Snapshot() => this with { Features = Features.Snapshot() };
    }

    private readonly record struct OptionsKey(
        NullableDoubleKey MaxWidth,
        int Wrap,
        bool HasMaxLines,
        int MaxLines,
        TextOverflow Overflow,
        TextAlign Align)
    {
        public static OptionsKey From(TextLayoutOptions opts) => new(
            NullableDoubleKey.From(opts.MaxWidth),
            opts.Wrap is { } w ? (int)w : -1,
            opts.MaxLines.HasValue,
            opts.MaxLines ?? 0,
            opts.Overflow,
            opts.Align);
    }

    private readonly struct SpansKey(IReadOnlyList<TextSpan>? spans) : IEquatable<SpansKey>
    {
        private readonly IReadOnlyList<TextSpan>? _spans = spans;

        public SpansKey Snapshot()
        {
            if (_spans is null)
                return default;
            if (_spans.Count == 0)
                return new(Array.Empty<TextSpan>());
            var copy = new TextSpan[_spans.Count];
            for (var i = 0; i < copy.Length; i++)
            {
                var s = _spans[i];
                if (s.Style is { Features: { } feats } ov)
                {
                    string[] featCopy;
                    if (feats.Count == 0)
                    {
                        featCopy = [];
                    }
                    else
                    {
                        featCopy = new string[feats.Count];
                        for (var fi = 0; fi < featCopy.Length; fi++)
                            featCopy[fi] = feats[fi];
                    }
                    s = s with { Style = ov with { Features = featCopy } };
                }
                copy[i] = s;
            }
            return new(copy);
        }

        public bool Equals(SpansKey other)
        {
            if (ReferenceEquals(_spans, other._spans))
                return true;
            if (_spans is null || other._spans is null)
                return false;
            var count = _spans.Count;
            if (count != other._spans.Count)
                return false;
            for (var i = 0; i < count; i++)
            {
                if (!SpanEquals(_spans[i], other._spans[i]))
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is SpansKey other && Equals(other);

        public override int GetHashCode()
        {
            if (_spans is null)
                return 0;
            var hc = new HashCode();
            hc.Add(_spans.Count);
            for (var i = 0; i < _spans.Count; i++)
            {
                var s = _spans[i];
                hc.Add(s.Text, StringComparer.Ordinal);
                hc.Add((int)s.Decoration);
                if (s.Style is { } ov)
                {
                    hc.Add(true);
                    hc.Add(ov.Family, StringComparer.Ordinal);
                    hc.Add(NullableDoubleKey.From(ov.Size));
                    hc.Add(NullableDoubleKey.From(ov.LineHeight));
                    hc.Add(NullableDoubleKey.From(ov.Weight));
                    hc.Add(new FeaturesKey(ov.Features));
                    hc.Add(ov.Lang, StringComparer.Ordinal);
                }
                else
                {
                    hc.Add(false);
                }
            }
            return hc.ToHashCode();
        }

        private static bool SpanEquals(TextSpan a, TextSpan b)
        {
            if (ReferenceEquals(a, b))
                return true;
            if (a.Decoration != b.Decoration || !string.Equals(a.Text, b.Text, StringComparison.Ordinal))
                return false;
            if (ReferenceEquals(a.Style, b.Style))
                return true;
            if (a.Style is null || b.Style is null)
                return false;
            var sa = a.Style;
            var sb = b.Style;
            return string.Equals(sa.Family, sb.Family, StringComparison.Ordinal) &&
                   NullableDoubleKey.From(sa.Size) == NullableDoubleKey.From(sb.Size) &&
                   NullableDoubleKey.From(sa.LineHeight) == NullableDoubleKey.From(sb.LineHeight) &&
                   NullableDoubleKey.From(sa.Weight) == NullableDoubleKey.From(sb.Weight) &&
                   new FeaturesKey(sa.Features).Equals(new FeaturesKey(sb.Features)) &&
                   string.Equals(sa.Lang, sb.Lang, StringComparison.Ordinal);
        }
    }

    private readonly record struct LayoutCacheKey(string? Text, SpansKey Spans, StyleKey Style, OptionsKey Options)
    {
        public LayoutCacheKey Snapshot() => new(Text, Spans.Snapshot(), Style.Snapshot(), Options);
    }

    private sealed class Family(List<int> faces, string[] digitFeatures, bool fallback)
    {
        public List<int> Faces { get; } = faces;
        public string[] DigitFeatures { get; } = digitFeatures;
        public bool Fallback { get; } = fallback;
    }

    private sealed class FaceRecord(
        int id,
        string family,
        string name,
        FaceSource source,
        string? path,
        byte[]? bytes,
        uint index,
        Hinting hinting,
        IReadOnlyDictionary<string, FontAxisRange> axes,
        string? sha256)
    {
        public int Id { get; set; } = id;
        public string Family { get; } = family;
        public string Name { get; } = name;
        public FaceSource Source { get; } = source;
        public string? Path { get; } = path;
        public byte[]? Bytes { get; } = bytes;
        public uint Index { get; } = index;
        public Hinting Hinting { get; } = hinting;
        public IReadOnlyDictionary<string, FontAxisRange> Axes { get; } = axes;
        public bool Blocked { get; set; }
        public string? Sha256 { get; set; } = sha256;
    }

    private sealed class InstanceRecord(int id, int face, float wght, float opsz)
    {
        public int Id { get; set; } = id;
        public int Face { get; set; } = face;
        public float Wght { get; } = wght;
        public float Opsz { get; } = opsz;
    }

    private sealed class UnlockedShaper(TextEngine owner) : ITextShaper
    {
        public IReadOnlyList<ShapedGlyph> Shape(string text, ShapeStyle style) => owner.ShapeLocked(text, style);
        public FontMetrics Metrics(int instance) => owner.MetricsLocked(instance);
        public int Primary(ShapeStyle style) => owner.PrimaryLocked(style);
    }

    private sealed class LruCache<TKey, TValue>(int capacity, IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = new(capacity, comparer);
        private readonly LinkedList<(TKey Key, TValue Value)> _list = new();

        public bool TryGet(in TKey key, out TValue value)
        {
            if (_map.TryGetValue(key, out var node))
            {
                Promote(node);
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
        }

        public bool TryGetAlternate<TAlternate>(TAlternate key, out TValue value)
            where TAlternate : notnull, allows ref struct
        {
            var lookup = _map.GetAlternateLookup<TAlternate>();
            if (lookup.TryGetValue(key, out var node))
            {
                Promote(node);
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
        }

        private void Promote(LinkedListNode<(TKey Key, TValue Value)> node)
        {
            if (!ReferenceEquals(_list.First, node))
            {
                _list.Remove(node);
                _list.AddFirst(node);
            }
        }

        public void Set(TKey key, TValue value)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _list.Remove(existing);
                existing.Value = (key, value);
                _list.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(TKey, TValue)>((key, value));
            _list.AddFirst(node);
            _map[key] = node;

            if (_map.Count > capacity && _list.Last is { } tail)
            {
                _list.RemoveLast();
                _map.Remove(tail.Value.Key);
            }
        }

        public void Clear()
        {
            _map.Clear();
            _list.Clear();
        }
    }
}

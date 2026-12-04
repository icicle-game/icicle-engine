using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Core;

namespace Icicle.Text;

/// <summary>
/// High-level text shaping, caching, rasterization, and fallback manager over an <see cref="ITextRasterBackend"/>.
/// </summary>
public sealed partial class TextEngine : ITextShaper
{
    private const int ShapeCacheCapacity = 4096;
    private const int LayoutCacheCapacity = 2048;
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

    private static readonly Lock SingletonLock = new();
    private static Func<Task<ITextRasterBackend>>? _defaultBackendFactory;
    private static Task<TextEngine>? _singleton;

    private readonly ITextRasterBackend _backend;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Family> _families = new(StringComparer.Ordinal);
    private readonly List<uint> _missing = [];
    private readonly LruCache<string, ShapedGlyph[]> _shapeCache = new(ShapeCacheCapacity);
    private readonly LruCache<string, TextLayout> _layoutCache = new(LayoutCacheCapacity);
    private readonly Dictionary<int, FontMetrics> _metricsCache = [];
    private readonly HashSet<Action> _listeners = [];
    private readonly List<FaceRecord> _faceOrder = [];
    private readonly Dictionary<int, FaceRecord> _faces = [];
    private readonly List<InstanceRecord> _instanceOrder = [];
    private readonly Dictionary<int, InstanceRecord> _instances = [];
    private readonly HashSet<uint> _asked = [];
    private readonly List<int> _systemFaces = [];
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _broken = new(StringComparer.Ordinal);
    private readonly UnlockedShaper _unlockedShaper;

    private FontFallback? _fallback;
    private Task _queue = Task.CompletedTask;
    private int _revision;
    private int? _culprit;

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

    /// <summary>Monotonically increases whenever loaded faces change (fallback added or trapped face isolated).</summary>
    public int Revision
    {
        get
        {
            lock (_lock)
            {
                return _revision;
            }
        }
    }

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
            f.Sha256 ??= Convert.ToHexStringLower(SHA256.HashData(f.Bytes));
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

        var copy = bytes.ToArray();
        Action[]? notify;
        int faceId;
        lock (_lock)
        {
            faceId = LoadFaceLocked(copy, hinting, family, family, FaceSource.Project, path: null, index: 0, out notify);
            if (_families.TryGetValue(family, out var existing))
                existing.Faces.Add(faceId);
            else
                _families[family] = new Family([faceId], [], fallback: false);
        }
        Dispatch(notify);
        return faceId;
    }

    public IReadOnlyList<ShapedGlyph> Shape(string text, ShapeStyle style)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(style);
        return Guarded(() => ShapeLocked(text, style));
    }

    public FontMetrics Metrics(int instance) =>
        Guarded(() => MetricsLocked(instance));

    public int Primary(ShapeStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        return Guarded(() => PrimaryLocked(style));
    }

    /// <summary>Nominal glyph id for <paramref name="codePoint"/> without shaping, or 0 when absent or blocked.</summary>
    public int GlyphFor(int instance, uint codePoint) =>
        Guarded(() => IsBlockedLocked(instance) ? 0 : GlyphOfLocked(instance, codePoint));

    /// <summary>Shapes, wraps, and truncates <paramref name="content"/>; caches the 2048 most recently used layouts.</summary>
    public TextLayout Layout(string content, TextStyle style, TextLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(style);
        return Guarded(() =>
        {
            var opts = options ?? new TextLayoutOptions();
            var key = BuildLayoutKey(content, style, opts);
            if (_layoutCache.TryGet(key, out var hit))
                return hit;

            var laid = TextLayoutEngine.LayoutText(_unlockedShaper, content, style, opts);
            _layoutCache.Set(key, laid);
            return laid;
        });
    }

    /// <summary>Shapes, wraps, and truncates rich <paramref name="content"/> spans; caches the 2048 most recently used layouts.</summary>
    public TextLayout Layout(IReadOnlyList<TextSpan> content, TextStyle style, TextLayoutOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(style);
        return Guarded(() =>
        {
            var opts = options ?? new TextLayoutOptions();
            var key = BuildLayoutKey(content, style, opts);
            if (_layoutCache.TryGet(key, out var hit))
                return hit;

            var laid = TextLayoutEngine.LayoutText(_unlockedShaper, content, style, opts);
            _layoutCache.Set(key, laid);
            return laid;
        });
    }

    /// <summary>Rasterizes <paramref name="glyphId"/> at 26.6 fixed-point device pixels and horizontal bin <c>0..3</c>.</summary>
    public RasterizedGlyph Rasterize(int instance, uint glyphId, uint size26_6, uint bin) =>
        Guarded(() =>
        {
            if (IsBlockedLocked(instance))
                return new RasterizedGlyph(0, 0, 0, 0, []);
            _culprit = _instances.TryGetValue(instance, out var rec) ? rec.Face : null;
            return _backend.Rasterize(instance, glyphId, size26_6, bin);
        });

    private static async Task<TextEngine> LoadWithFactoryAsync(Func<Task<ITextRasterBackend>> factory)
    {
        var backend = await factory().ConfigureAwait(false);
        return Create(backend);
    }

    private T Guarded<T>(Func<T> run)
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
                        return run();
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
        byte[] bytes,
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
        var record = new FaceRecord(faceId, family, name, source, path, bytes, index, hinting, axes);
        _faceOrder.Add(record);
        _faces[faceId] = record;
        return faceId;
    }

    private Action[]? FacesChangedLocked()
    {
        _shapeCache.Clear();
        _layoutCache.Clear();
        _revision++;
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
            var newId = _backend.LoadFace(face.Bytes, face.Index, face.Hinting);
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
                _broken.Add($"{blame.Path}#{blame.Index}");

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

        var chain = new int[family.Faces.Count];
        for (var i = 0; i < family.Faces.Count; i++)
            chain[i] = InstanceOfLocked(family.Faces[i], style);

        var primary = chain[0];
        var lang = style.Lang ?? "en";
        var ownFeatures = style.Features ?? [];
        bool Covers(int inst, uint cp) => GlyphOfLocked(inst, cp) != 0;

        int? cjkInst = null;
        if (lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var inst in chain)
            {
                if (Covers(inst, CjkProbe))
                {
                    cjkInst = inst;
                    break;
                }
            }
        }

        // Decode code points with UTF-16 index and script; weak scripts inherit from surrounding strong scripts.
        var points = new List<CodePointInfo>(text.Length);
        uint firstStrong = 0;
        var hasStrong = false;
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

            var script = _backend.ScriptFor(cp);
            var strong = !IsWeak(script);
            if (strong && !hasStrong)
            {
                firstStrong = script;
                hasStrong = true;
            }
            points.Add(new CodePointInfo(cp, at, script, script, strong));
            at += step;
        }

        var currentScript = firstStrong;
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.Strong)
                currentScript = p.Script;
            points[i] = p with { Script = currentScript };
        }

        var boundaries = TextLayoutEngine.BuildGraphemeBoundaries(text);
        var output = new List<ShapedGlyph>(points.Count);
        var candidates = new int[chain.Length + 1];

        for (var start = 0; start < points.Count;)
        {
            var end = start;
            var segScript = points[start].Script;
            while (end < points.Count && points[end].Script == segScript)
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

            var chosen = primary;
            foreach (var inst in chain)
            {
                var found = false;
                for (var i = start; i < end; i++)
                {
                    if ((!anyStrong || points[i].Strong) && Covers(inst, points[i].Cp))
                    {
                        found = true;
                        break;
                    }
                }
                if (found)
                {
                    chosen = inst;
                    break;
                }
            }

            candidates[0] = chosen;
            chain.CopyTo(candidates, 1);

            var faceOf = new int[segLen];
            var need = new List<CodePointInfo>(4);
            for (var c = 0; c < segLen;)
            {
                var next = c + 1;
                while (next < segLen && !boundaries[points[start + next].At])
                    next++;

                need.Clear();
                for (var i = c; i < next; i++)
                {
                    if (points[start + i].Own != ScriptInherited)
                        need.Add(points[start + i]);
                }
                if (need.Count == 0)
                {
                    for (var i = c; i < next; i++)
                        need.Add(points[start + i]);
                }

                var first = need[0];
                int? assigned = null;
                if (cjkInst is { } cjk && LineBreaker.IsZhPunctuation(first.Cp) && Covers(cjk, first.Cp))
                {
                    assigned = cjk;
                }
                else
                {
                    foreach (var cand in candidates)
                    {
                        var coversAll = true;
                        for (var ni = 0; ni < need.Count; ni++)
                        {
                            if (!Covers(cand, need[ni].Cp))
                            {
                                coversAll = false;
                                break;
                            }
                        }
                        if (coversAll)
                        {
                            assigned = cand;
                            break;
                        }
                    }
                }

                if (assigned is null)
                {
                    foreach (var cand in candidates)
                    {
                        if (Covers(cand, first.Cp))
                        {
                            assigned = cand;
                            break;
                        }
                    }
                }

                var instFinal = assigned ?? primary;
                for (var ni = 0; ni < need.Count; ni++)
                {
                    var cp = need[ni].Cp;
                    var covered = false;
                    foreach (var inst in chain)
                    {
                        if (Covers(inst, cp))
                        {
                            covered = true;
                            break;
                        }
                    }
                    if (covered)
                        continue;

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
                var to = start + s < points.Count ? points[start + s].At : text.Length;
                var run = text.Substring(from, to - from);
                var features = FeatureList(family, run, ownFeatures);
                var shaped = ShapeRunLocked(faceOf[r], run, features, runScript, lang);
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

    private ShapedGlyph[] ShapeRunLocked(int inst, string run, string features, uint script, string lang)
    {
        var key = $"{inst}\0{features}\0{script}\0{lang}\0{run}";
        if (_shapeCache.TryGet(key, out var hit))
            return hit;

        _culprit = _instances.TryGetValue(inst, out var rec) ? rec.Face : null;
        var glyphs = _backend.Shape(inst, run.AsSpan(), features, script, lang);
        _shapeCache.Set(key, glyphs);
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

    private async Task FallBackAsync(FontFallback from, uint cp)
    {
        var alreadyCovered = Guarded(() =>
        {
            foreach (var f in _systemFaces)
            {
                if (_faces.TryGetValue(f, out var rec) && !rec.Blocked && CoveredByFaceLocked(f, cp))
                    return true;
            }
            return false;
        });
        if (alreadyCovered)
            return;

        var file = await from(cp).ConfigureAwait(false);
        if (file is null || file.Index < 0)
            return;

        var key = $"{file.Path}#{file.Index}";
        lock (_lock)
        {
            if (_loaded.Contains(key) || _broken.Contains(key))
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
            if (_loaded.Contains(key) || _broken.Contains(key))
                return;

            int face;
            try
            {
                face = LoadFaceLocked((byte[])file.Bytes.Clone(), Hinting.Light, file.Name, name, FaceSource.System, file.Path, (uint)file.Index, out notify);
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

    private static string FeatureList(Family family, string text, IReadOnlyList<string> own)
    {
        if (family.DigitFeatures.Length == 0 && own.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        if (family.DigitFeatures.Length > 0)
        {
            foreach (var match in DigitRunRegex().EnumerateMatches(text))
            {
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

        for (var i = 0; i < own.Count; i++)
        {
            if (sb.Length > 0)
                sb.Append(',');
            sb.Append(own[i]);
        }

        return sb.ToString();
    }

    private static string BuildLayoutKey(string content, TextStyle style, TextLayoutOptions opts)
    {
        var sb = new StringBuilder(content.Length + 64);
        sb.Append("S\0").Append(content);
        AppendStyle(sb, style);
        AppendOptions(sb, opts);
        return sb.ToString();
    }

    private static string BuildLayoutKey(IReadOnlyList<TextSpan> spans, TextStyle style, TextLayoutOptions opts)
    {
        var sb = new StringBuilder(128);
        sb.Append("P\0").Append(spans.Count);
        for (var i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            sb.Append('\0').Append(span.Text.Length).Append(':').Append(span.Text);
            sb.Append('\0').Append((int)span.Decoration);
            if (span.Style is { } ov)
            {
                sb.Append('\u0002');
                AppendNullableString(sb, ov.Family);
                AppendNullableDouble(sb, ov.Size);
                AppendNullableDouble(sb, ov.LineHeight);
                AppendNullableDouble(sb, ov.Weight);
                AppendFeatures(sb, ov.Features);
                AppendNullableString(sb, ov.Lang);
            }
            else
            {
                sb.Append('\u0001');
            }
        }
        AppendStyle(sb, style);
        AppendOptions(sb, opts);
        return sb.ToString();
    }

    private static void AppendStyle(StringBuilder sb, TextStyle style)
    {
        sb.Append('\0').Append(style.Family);
        sb.Append('\0').Append(style.Size.ToString("R", CultureInfo.InvariantCulture));
        sb.Append('\0').Append(style.LineHeight.ToString("R", CultureInfo.InvariantCulture));
        AppendNullableDouble(sb, style.Weight);
        AppendFeatures(sb, style.Features);
        AppendNullableString(sb, style.Lang);
    }

    private static void AppendOptions(StringBuilder sb, TextLayoutOptions opts)
    {
        AppendNullableDouble(sb, opts.MaxWidth);
        sb.Append('\0').Append(opts.Wrap is { } w ? (int)w : -1);
        sb.Append('\0').Append(opts.MaxLines is { } ml ? ml : -1);
        sb.Append('\0').Append((int)opts.Overflow);
        sb.Append('\0').Append((int)opts.Align);
    }

    private static void AppendNullableDouble(StringBuilder sb, double? value)
    {
        sb.Append('\0');
        if (value is { } v)
            sb.Append(v.ToString("R", CultureInfo.InvariantCulture));
        else
            sb.Append('\u0001');
    }

    private static void AppendNullableString(StringBuilder sb, string? value)
    {
        sb.Append('\0');
        if (value is not null)
            sb.Append(value.Length).Append(':').Append(value);
        else
            sb.Append('\u0001');
    }

    private static void AppendFeatures(StringBuilder sb, IReadOnlyList<string>? features)
    {
        sb.Append('\0');
        if (features is null)
        {
            sb.Append('\u0001');
            return;
        }
        sb.Append(features.Count);
        for (var i = 0; i < features.Count; i++)
            sb.Append('\u0003').Append(features[i]);
    }

    private static uint MakeTag(char a, char b, char c, char d) =>
        ((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d;

    private static bool IsWeak(uint script) =>
        script == ScriptCommon || script == ScriptInherited || script == ScriptUnknown;

    [GeneratedRegex("[0-9](?:[.,:]?[0-9])*")]
    private static partial Regex DigitRunRegex();

    [GeneratedRegex(@"freetype (\S+); harfbuzz (\S+)")]
    private static partial Regex VersionRegex();

    private readonly record struct CodePointInfo(uint Cp, int At, uint Own, uint Script, bool Strong);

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
        byte[] bytes,
        uint index,
        Hinting hinting,
        IReadOnlyDictionary<string, FontAxisRange> axes)
    {
        public int Id { get; set; } = id;
        public string Family { get; } = family;
        public string Name { get; } = name;
        public FaceSource Source { get; } = source;
        public string? Path { get; } = path;
        public byte[] Bytes { get; } = bytes;
        public uint Index { get; } = index;
        public Hinting Hinting { get; } = hinting;
        public IReadOnlyDictionary<string, FontAxisRange> Axes { get; } = axes;
        public bool Blocked { get; set; }
        public string? Sha256 { get; set; }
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

    private sealed class LruCache<TKey, TValue>(int capacity)
        where TKey : notnull
    {
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = new(capacity);
        private readonly LinkedList<(TKey Key, TValue Value)> _list = new();

        public bool TryGet(TKey key, out TValue value)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _list.Remove(node);
                _list.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
            value = default!;
            return false;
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

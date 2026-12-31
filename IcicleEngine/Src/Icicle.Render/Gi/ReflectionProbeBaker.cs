using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>
/// Per-world runtime store for the environment maps of local <c>icicle.ReflectionProbe</c>s that were baked for this App
/// only, and of all that are shown their
/// GPU <see cref="TexturePages"/> (<c>wrap/rgba8unorm/256</c>) slots. CPU baked data survives GPU device loss
/// (<c>state: false</c>); the slots go with their session (<see cref="DetachSession"/>) and re-upload on the next one.
/// </summary>
public sealed class ReflectionProbeRuntimeStore : IDisposable
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<ReflectionProbeRuntimeStore>("icicle.ReflectionProbeRuntime", state: false);

    private readonly record struct GpuSlot(int KeyIndex, TexturePlacement Placement);

    private readonly object _gate = new();
    private readonly Dictionary<ulong, BakedEnvMap> _bakedByEntity = [];
    private readonly Dictionary<BakedEnvMap, GpuSlot> _gpuSlots = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<int> _freeKeyIndices = new();

    private int _bakedVersion;
    private long _mutationVersion;
    private IReadOnlyList<ExtractedReflectionProbe>? _cachedProbes;
    private int _cachedBakedVersion = -1;
    private byte[]? _cachedPacked;
    private int _cachedActiveCount;

    internal StaleBakeWarning Stale { get; } = new("Reflection Probes");

    public ReflectionProbeRuntimeStore()
    {
        ResetFreeKeys();
    }

    public int BakedCount
    {
        get
        {
            lock (_gate) return _bakedByEntity.Count;
        }
    }

    /// <summary>Monotonically incremented on every explicit <see cref="SetBaked"/> or <see cref="Clear"/> mutation.</summary>
    public long MutationVersion
    {
        get
        {
            lock (_gate) return _mutationVersion;
        }
    }

    /// <summary>Forgets every GPU slot when their GPU Session ends; the session's pages go with them.</summary>
    public void DetachSession()
    {
        lock (_gate)
        {
            _gpuSlots.Clear();
            ResetFreeKeys();
            InvalidatePackCacheLocked();
        }
    }

    /// <summary>
    /// Stores the map baked for a probe. With <paramref name="ifVersion"/>, only while <see cref="MutationVersion"/> is
    /// still that, and false otherwise.
    /// </summary>
    public bool SetBaked(ulong entity, BakedEnvMap envMap, long? ifVersion = null)
    {
        ArgumentNullException.ThrowIfNull(envMap);
        lock (_gate)
        {
            if (ifVersion is { } version && version != _mutationVersion) return false;
            _bakedByEntity[entity] = envMap;
            _bakedVersion++;
            _mutationVersion++;
            InvalidatePackCacheLocked();
            return true;
        }
    }

    public BakedEnvMap? GetBaked(ulong entity)
    {
        lock (_gate)
        {
            return _bakedByEntity.TryGetValue(entity, out var env) ? env : null;
        }
    }

    /// <summary>
    /// Prunes baked probe entries for despawned entities and releases their freed GPU page slots. Done when others are baked, and not
    /// as soon as an Entity is gone: a game that goes back has it again.
    /// </summary>
    public int PruneDead(World world)
    {
        lock (_gate)
        {
            if (_bakedByEntity.Count == 0) return 0;
            List<ulong>? dead = null;
            foreach (var id in _bakedByEntity.Keys)
            {
                if (!world.Alive(new Entity(id)))
                {
                    dead ??= [];
                    dead.Add(id);
                }
            }
            if (dead is null) return 0;
            foreach (var id in dead)
            {
                if (_bakedByEntity.Remove(id, out var oldEnv) && !IsBakedReferencedLocked(oldEnv))
                    ReleaseSlotLocked(oldEnv);
            }
            _bakedVersion++;
            InvalidatePackCacheLocked();
            return dead.Count;
        }
    }

    /// <summary>Clears baked probe data for <paramref name="onlyEntity"/> (or all probes when null) and releases freed GPU slots.</summary>
    public int Clear(ulong? onlyEntity = null)
    {
        lock (_gate)
        {
            int removed;
            if (onlyEntity is { } entity)
            {
                removed = _bakedByEntity.Remove(entity, out var oldEnv) ? 1 : 0;
                if (removed > 0 && oldEnv is not null && !IsBakedReferencedLocked(oldEnv))
                    ReleaseSlotLocked(oldEnv);
            }
            else
            {
                removed = _bakedByEntity.Count;
                if (removed > 0)
                {
                    var oldMaps = _bakedByEntity.Values.ToArray();
                    _bakedByEntity.Clear();
                    foreach (var env in oldMaps)
                        ReleaseSlotLocked(env);
                }
            }
            _mutationVersion++;
            if (removed > 0)
            {
                _bakedVersion++;
                InvalidatePackCacheLocked();
            }
            return removed;
        }
    }

    /// <summary>
    /// Synchronizes active probes against <see cref="TexturePages"/> (<c>wrap/rgba8unorm/256</c>) and returns the
    /// packed 1,552-byte <c>ReflectionProbeUniforms</c> UBO when at least one probe is active.
    /// </summary>
    public (byte[]? UniformBytes, int ActiveCount) SyncAndPack(
        IReadOnlyList<ExtractedReflectionProbe> probes,
        TexturePages pages,
        TextureTable textures)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_cachedProbes, probes) && _cachedBakedVersion == _bakedVersion)
                return (_cachedPacked, _cachedActiveCount);

            if (probes.Count == 0)
            {
                ReleaseUnusedSlotsLocked(null);
                CachePackLocked(probes, null, 0);
                return (null, 0);
            }

            // Pick up to 16 probes that have a resolved BakedEnvMap (assigned, baked for this App or kept in a file) and positive intensity.
            var activeProbes = new List<(ExtractedReflectionProbe Probe, BakedEnvMap Env)>(Math.Min(probes.Count, DdgiBinding.MaxReflectionProbes));
            HashSet<BakedEnvMap>? needed = null;
            for (var i = 0; i < probes.Count && activeProbes.Count < DdgiBinding.MaxReflectionProbes; i++)
            {
                var p = probes[i];
                if (p.Intensity <= 0f) continue;
                var env = p.EnvMapHandle == 0u && _bakedByEntity.TryGetValue(p.Entity, out var baked) ? baked : p.AssetEnvMap;
                if (env is null) continue;
                activeProbes.Add((p, env));
                needed ??= new HashSet<BakedEnvMap>(ReferenceEqualityComparer.Instance);
                needed.Add(env);
            }

            // Release unused slots first so freed key indices are immediately available for new maps.
            ReleaseUnusedSlotsLocked(needed);

            if (activeProbes.Count == 0)
            {
                CachePackLocked(probes, null, 0);
                return (null, 0);
            }

            foreach (var (_, env) in activeProbes)
            {
                if (_gpuSlots.ContainsKey(env)) continue;
                if (_freeKeyIndices.Count == 0) continue;
                var keyIndex = _freeKeyIndices.Peek();
                var placement = new TexturePlacement(pages, textures, $"icicle.reflProbe:{keyIndex}");
                var placed = placement.Replace(env.ToBakedTexture());
                if (!placed.Placed)
                    throw new ArgumentOutOfRangeException(null, placed.Reason);
                _freeKeyIndices.Pop();
                _gpuSlots[env] = new GpuSlot(keyIndex, placement);
            }

            var ordered = new ExtractedReflectionProbe[activeProbes.Count];
            var handles = new (uint Handle, float MaxMip)[activeProbes.Count];
            var outCount = 0;
            for (var i = 0; i < activeProbes.Count; i++)
            {
                var (p, env) = activeProbes[i];
                if (!_gpuSlots.TryGetValue(env, out var slot) || slot.Placement.Handle == 0u) continue;
                ordered[outCount] = p;
                handles[outCount] = (slot.Placement.Handle, env.MaxRoughnessMip);
                outCount++;
            }

            if (outCount == 0)
            {
                CachePackLocked(probes, null, 0);
                return (null, 0);
            }

            var packed = PackUniforms(
                outCount == ordered.Length ? ordered : ordered[..outCount],
                handles);
            CachePackLocked(probes, packed, outCount);
            return (packed, outCount);
        }
    }

    /// <summary>Packs up to 16 reflection probes into the 1,552-byte <c>ReflectionProbeUniforms</c> UBO layout.</summary>
    public static byte[] PackUniforms(
        IReadOnlyList<ExtractedReflectionProbe> probes,
        Func<ExtractedReflectionProbe, (uint Handle, float MaxMip)> resolve)
    {
        var count = Math.Min(probes.Count, DdgiBinding.MaxReflectionProbes);
        var handles = new (uint Handle, float MaxMip)[count];
        for (var i = 0; i < count; i++)
            handles[i] = resolve(probes[i]);
        return PackUniforms(probes, handles);
    }

    private static byte[] PackUniforms(
        IReadOnlyList<ExtractedReflectionProbe> probes,
        ReadOnlySpan<(uint Handle, float MaxMip)> resolved)
    {
        var bytes = new byte[DdgiBinding.ReflectionProbeUniformBytes];
        var f32 = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(16));
        var outCount = 0;
        var limit = Math.Min(Math.Min(probes.Count, resolved.Length), DdgiBinding.MaxReflectionProbes);

        for (var i = 0; i < limit; i++)
        {
            var (handle, maxMip) = resolved[i];
            if (handle == 0u) continue;
            var p = probes[i];
            var b = outCount * 24;

            // inv_row0..2: exact 3x3 inverse of [AxisX, AxisY, AxisZ] so sheared/non-uniform transforms stay exact.
            var c0 = Vector3.Cross(p.AxisY, p.AxisZ);
            var c1 = Vector3.Cross(p.AxisZ, p.AxisX);
            var c2 = Vector3.Cross(p.AxisX, p.AxisY);
            var det = Vector3.Dot(p.AxisX, c0);
            Vector3 invRow0, invRow1, invRow2;
            if (MathF.Abs(det) > 1e-6f)
            {
                var invDet = 1f / det;
                invRow0 = c0 * invDet;
                invRow1 = c1 * invDet;
                invRow2 = c2 * invDet;
            }
            else
            {
                invRow0 = p.AxisX;
                invRow1 = p.AxisY;
                invRow2 = p.AxisZ;
            }

            f32[b + 0] = invRow0.X;
            f32[b + 1] = invRow0.Y;
            f32[b + 2] = invRow0.Z;
            f32[b + 3] = -Vector3.Dot(invRow0, p.WorldPosition);

            f32[b + 4] = invRow1.X;
            f32[b + 5] = invRow1.Y;
            f32[b + 6] = invRow1.Z;
            f32[b + 7] = -Vector3.Dot(invRow1, p.WorldPosition);

            f32[b + 8] = invRow2.X;
            f32[b + 9] = invRow2.Y;
            f32[b + 10] = invRow2.Z;
            f32[b + 11] = -Vector3.Dot(invRow2, p.WorldPosition);

            // extents_blend: xyz = halfExtents (scaled local units), w = blendDistance (>= 1e-4).
            f32[b + 12] = MathF.Max(p.HalfExtents.X, 1e-4f);
            f32[b + 13] = MathF.Max(p.HalfExtents.Y, 1e-4f);
            f32[b + 14] = MathF.Max(p.HalfExtents.Z, 1e-4f);
            f32[b + 15] = MathF.Max(p.BlendDistance, 1e-4f);

            // capture_flags: xyz = world capture origin, w = boxProjection flag.
            var worldCapture = p.WorldCapturePosition;
            f32[b + 16] = worldCapture.X;
            f32[b + 17] = worldCapture.Y;
            f32[b + 18] = worldCapture.Z;
            f32[b + 19] = p.BoxProjection ? 1f : 0f;

            // sample_params: x = bitcast<f32>(handle), y = maxMip, z = intensity, w = 0.
            f32[b + 20] = BitConverter.UInt32BitsToSingle(handle);
            f32[b + 21] = MathF.Max(maxMip, 0f);
            f32[b + 22] = MathF.Max(p.Intensity, 0f);
            f32[b + 23] = 0f;

            outCount++;
        }

        MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(0, 16))[0] = (uint)outCount;
        return bytes;
    }

    private bool IsBakedReferencedLocked(BakedEnvMap env)
    {
        foreach (var v in _bakedByEntity.Values)
        {
            if (ReferenceEquals(v, env)) return true;
        }
        return false;
    }

    private void InvalidatePackCacheLocked()
    {
        _cachedProbes = null;
        _cachedBakedVersion = -1;
        _cachedPacked = null;
        _cachedActiveCount = 0;
    }

    private void CachePackLocked(IReadOnlyList<ExtractedReflectionProbe> probes, byte[]? packed, int count)
    {
        _cachedProbes = probes;
        _cachedBakedVersion = _bakedVersion;
        _cachedPacked = packed;
        _cachedActiveCount = count;
    }

    private void ReleaseSlotLocked(BakedEnvMap env)
    {
        if (!_gpuSlots.Remove(env, out var slot)) return;
        _freeKeyIndices.Push(slot.KeyIndex);
        slot.Placement.Release(TexturePlaceholder.White);
    }

    private void ReleaseUnusedSlotsLocked(HashSet<BakedEnvMap>? needed)
    {
        if (_gpuSlots.Count == 0) return;
        List<BakedEnvMap>? stale = null;
        foreach (var env in _gpuSlots.Keys)
        {
            if (needed is null || !needed.Contains(env))
            {
                stale ??= [];
                stale.Add(env);
            }
        }
        if (stale is null) return;
        foreach (var env in stale)
            ReleaseSlotLocked(env);
    }

    private void ResetFreeKeys()
    {
        _freeKeyIndices.Clear();
        for (var i = DdgiBinding.MaxReflectionProbes - 1; i >= 0; i--)
            _freeKeyIndices.Push(i);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var env in _gpuSlots.Keys.ToArray())
                ReleaseSlotLocked(env);
            _bakedByEntity.Clear();
        }
    }
}

/// <summary>Offscreen 6-face <c>Rgba16Float</c> cubemap capture and GGX octahedral baking for local <c>icicle.ReflectionProbe</c>s.</summary>
public static class ReflectionProbeBaker
{
    public const string ProbeCopyFeatureId = "icicle.probeCopy";
    public const int DefaultFaceSize = 128;

    private static readonly string[] ForwardPlusCaptureFeatures =
    [
        "icicle.cull",
        "icicle.shadow",
        "icicle.prepass",
        "icicle.opaque",
        "icicle.sky",
        "icicle.transparent",
        ProbeCopyFeatureId,
    ];

    private static readonly string[] VisibilityBufferCaptureFeatures =
    [
        "icicle.visCull",
        "icicle.visShadow",
        "icicle.visRaster",
        "icicle.visResolve",
        "icicle.sky",
        "icicle.visTransparent",
        ProbeCopyFeatureId,
    ];

    /// <summary>Creates the internal <c>icicle.probeCopy</c> View Feature that copies HDR <c>SceneColor</c> into a cubemap face target.</summary>
    public static IViewFeature CreateProbeCopyFeature() =>
        new DelegateViewFeature(
            ProbeCopyFeatureId,
            after: ["icicle.opaque", "icicle.visResolve", "icicle.sky", "icicle.transparent", "icicle.visTransparent"],
            setup: static (graph, ctx) =>
            {
                var sceneColor = graph.TryPublished<GraphTexture>(PublishedResources.SceneColor);
                if (sceneColor is null) return;
                graph.CopyPass(
                    "probe_copy",
                    new PassDeclaration
                    {
                        Reads = [GraphAccess.Read(sceneColor.Value, GraphTextureUsage.CopySrc)],
                        Writes = [GraphAccess.Write(ctx.Target, GraphTextureUsage.CopyDst)],
                    },
                    (encoder, r) =>
                    {
                        var src = r.Texture(sceneColor.Value);
                        var dst = r.Texture(ctx.Target);
                        encoder.CopyTextureToTexture(
                            new GpuTexelCopyTextureInfo { Texture = src },
                            new GpuTexelCopyTextureInfo { Texture = dst },
                            new GpuExtent3D(Math.Min(src.Width, dst.Width), Math.Min(src.Height, dst.Height), 1));
                    });
            });

    /// <summary>
    /// Captures 6 offscreen 90-degree <c>Rgba16Float</c> cubemap faces for matching local reflection probes
    /// (suppressing reflection probes during capture to avoid self-feedback) and bakes each into a <see cref="BakedEnvMap"/>
    /// for <see cref="KeepAsync"/>.
    /// </summary>
    internal static async Task<(List<(ulong Entity, BakedEnvMap Map)> Maps, int FaceSize)> CaptureAsync(InspectionContext ctx, ulong? onlyEntity, int faceSize)
    {
        var app = ctx.App;
        var state = Renderer.StateOf(Renderer.LiveOf(app));
        var size = Math.Clamp(faceSize, 16, 1024);
        var extracted = LightingComponents.ExtractReflectionProbes(app.World);
        var targets = new List<ExtractedReflectionProbe>();
        if (onlyEntity is { } targetEntity)
        {
            foreach (var p in extracted)
            {
                if (p.Entity == targetEntity)
                {
                    if (p.EnvMapHandle != 0u)
                    {
                        throw IcicleError.InvalidParams(
                            "entity",
                            $"entity {targetEntity} already uses an assigned envMap asset; clear envMap before baking from the scene");
                    }
                    targets.Add(p);
                    break;
                }
            }
            if (targets.Count == 0)
            {
                throw IcicleError.InvalidParams(
                    "entity",
                    $"entity {targetEntity} does not have a visible icicle.ReflectionProbe component");
            }
        }
        else
        {
            targets = extracted.FindAll(static p => p.EnvMapHandle == 0u);
        }

        var maps = new List<(ulong Entity, BakedEnvMap Map)>(targets.Count);
        if (targets.Count == 0) return (maps, size);

        var capture = ProbeCapture.Of(state, targets, size)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "No 3D render path is registered for reflection probe capture.");
        while (!capture.Done)
        {
            var pixels = await CaptureService.CaptureAsync(app, state, capture.Target, face => [capture.NextFace(face)]).ConfigureAwait(false);
            if (capture.Accept(pixels) is { } map) maps.Add((capture.Next(), map));
        }
        return (maps, size);
    }

    /// <summary>
    /// Makes probes reflect what was captured for them: from the file at <paramref name="path"/>, which their
    /// <see cref="BakedReflection"/> names, or without one as long as the App lasts.
    /// </summary>
    internal static async Task<JsonObject> KeepAsync(InspectionContext ctx, IReadOnlyList<(ulong Entity, BakedEnvMap Map)> maps, int faceSize, string? path)
    {
        var (world, assets) = (ctx.App.World, ctx.App.Assets);
        BakedLighting? written = null;
        if (path is not null && maps.Count > 0)
        {
            var others = ctx.BetweenSteps(() => ShownMaps(world, entity => maps.Any(baked => baked.Entity == entity)));
            written = await SceneLightingFile.WriteAsync(assets, path, maps.Select(static baked => baked.Map), (name, part) => part is not BakedEnvMap || others.Contains(name), ctx.Connection.CancellationToken).ConfigureAwait(false);
        }
        return ctx.BetweenSteps(() =>
        {
            var store = world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)!;
            var file = written is null ? null : assets.GetInfo(SceneLightingFile.Written(assets, path!, written))!.Ref;
            var ops = new JsonArray();
            var entities = new JsonArray();
            store.PruneDead(world);
            foreach (var (id, map) in maps)
            {
                var entity = new Entity(id);
                if (!world.Alive(entity)) continue;
                entities.Add((JsonNode?)ValueCodec.EncodeEntityId(entity));
                if (file is null)
                {
                    store.SetBaked(id, map);
                    continue;
                }
                store.Clear(id);
                ops.Add((JsonNode)new JsonObject
                {
                    ["op"] = "insert",
                    ["entity"] = ValueCodec.EncodeEntityId(entity),
                    ["components"] = new JsonObject { [BakedReflection.Definition.Id] = new JsonObject { ["lighting"] = file, ["map"] = BakedLighting.NameOf(map) } },
                });
            }
            var answer = new JsonObject { ["bakedCount"] = entities.Count, ["faceSize"] = faceSize, ["entities"] = entities };
            if (file is not null)
            {
                answer["path"] = path;
                answer["inverse"] = WorldOpBatch.Apply(world, ops)["inverse"]!.DeepClone();
            }
            Redraw(world);
            return answer;
        });
    }

    /// <summary>Takes away what was baked for one probe or for all, and out of the file at <paramref name="path"/> too when there is one.</summary>
    internal static async Task<JsonObject> ClearAsync(InspectionContext ctx, ulong? onlyEntity, string? path)
    {
        var world = ctx.App.World;
        if (path is not null)
        {
            var others = ShownMaps(world, entity => onlyEntity is null || onlyEntity == entity);
            await SceneLightingFile.WriteAsync(ctx.App.Assets, path, [], (name, part) => part is not BakedEnvMap || others.Contains(name), ctx.Connection.CancellationToken).ConfigureAwait(false);
        }
        return ctx.BetweenSteps(() =>
        {
            var ops = new JsonArray();
            foreach (var (entity, _) in Query<BakedReflection>.In(world))
            {
                if (onlyEntity is null || onlyEntity == entity.Raw)
                    ops.Add((JsonNode)new JsonObject { ["op"] = "remove", ["entity"] = ValueCodec.EncodeEntityId(entity), ["components"] = RenderJson.Strings(BakedReflection.Definition.Id) });
            }
            var store = world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
            var removed = ops.Count + (store?.Clear(onlyEntity) ?? 0);
            var inverse = WorldOpBatch.Apply(world, ops)["inverse"]!.DeepClone();
            Redraw(world);
            return new JsonObject { ["cleared"] = true, ["removed"] = removed, ["inverse"] = inverse };
        });
    }

    /// <summary>The names of the maps that probes refer to, but for those of <paramref name="leftOut"/>.</summary>
    internal static HashSet<uint> ShownMaps(World world, Func<ulong, bool> leftOut)
    {
        var names = new HashSet<uint>();
        foreach (var (entity, baked) in Query<BakedReflection>.In(world))
        {
            if (!leftOut(entity.Raw)) names.Add(baked.Map);
        }
        return names;
    }

    private static void Redraw(World world)
    {
        world.GetObjectResource<RenderViews>(RenderViews.Resource)?.InputsChanged();
        world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
    }

    /// <summary>
    /// Captures probes one after another, a face at a time: draw <see cref="NextFace"/> into a <see cref="Target"/> texture
    /// and hand its pixels to <see cref="Accept"/>, which returns the probe's map after the sixth face; then go on with
    /// <see cref="Next"/>, or with <see cref="Keep"/> in or between Steps. When each step runs is up to the caller.
    /// </summary>
    private sealed class ProbeCapture(IReadOnlyList<ExtractedReflectionProbe> probes, int size, RenderPath path)
    {
        private readonly float[] _projection = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "perspective", FovY = MathF.PI * 0.5f, Near = 0.05f, Far = 500f }, size, size);
        private readonly float[][] _faces = new float[6][];
        private int _probe;
        private int _face;

        /// <summary>Null while no 3D Render Path is registered to draw the faces with.</summary>
        public static ProbeCapture? Of(RendererState state, IReadOnlyList<ExtractedReflectionProbe> probes, int size)
        {
            var features =
                state.Paths.ContainsKey(ForwardPlusRenderer.PathId) ? ForwardPlusCaptureFeatures :
                state.Paths.ContainsKey("icicle.visibilityBuffer") ? VisibilityBufferCaptureFeatures :
                null;
            return features is null ? null : new ProbeCapture(probes, size, new RenderPath(
                "icicle.probeCapture",
                features,
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["suppressReflectionProbes"] = true }));
        }

        public GpuTextureDescriptor Target { get; } = new()
        {
            Label = "icicle.probeCapture.face",
            Size = new GpuExtent3D((uint)size, (uint)size, 1),
            Format = GpuTextureFormat.Rgba16Float,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        };

        public bool Done => _probe == probes.Count;

        public RenderView NextFace(IGpuTexture target) => new CameraView
        {
            Id = $"icicle.probeCapture.f{_face}",
            Camera = Entity.None,
            Path = path,
            Target = target,
            Viewport = (0, 0, size, size),
            Projection = _projection,
            Transform = CubemapFaceTransform(probes[_probe].WorldCapturePosition, _face),
            ClearColor = [0f, 0f, 0f, 1f],
        }.ToRenderView(new GpuColor(0, 0, 0, 1));

        public BakedEnvMap? Accept(byte[] pixels)
        {
            _faces[_face++] = DecodeRgba16FloatToSanitizedRgb(pixels, size, size);
            return _face == 6 ? EnvMapCache.BakeCubemapEnvMap(_faces, size) : null;
        }

        /// <summary>Moves on to the next probe and answers the Entity of the finished one.</summary>
        public ulong Next()
        {
            _face = 0;
            return probes[_probe++].Entity;
        }

        /// <summary>
        /// Stores the finished probe's map and moves on to the next probe. Returns the probe's Entity, or null when
        /// nothing was stored: the Entity is gone, or the store is no longer at <paramref name="ifVersion"/>.
        /// </summary>
        public ulong? Keep(World world, ReflectionProbeRuntimeStore store, BakedEnvMap map, long ifVersion)
        {
            var entity = Next();
            store.PruneDead(world);
            return world.Alive(new Entity(entity)) && store.SetBaked(entity, map, ifVersion) ? entity : null;
        }
    }

    /// <summary>
    /// Registers a non-blocking one-shot post-frame hook (executed inside the render step gate) that automatically
    /// bakes all unbaked scene-captured <c>icicle.ReflectionProbe</c> entities once startup assets and GPU pipelines finish settling.
    /// </summary>
    public static IDisposable AttachStartupBake(PluginContext ctx, int faceSize = DefaultFaceSize)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var pump = new StartupBakePump(ctx.World, Math.Clamp(faceSize, 16, 1024));
        pump.Attach(RenderPlugin.AddPostFrameHook(ctx.World, pump.Tick));
        return pump;
    }

    private sealed class StartupBakePump : IDisposable
    {
        private readonly World _world;
        private readonly int _faceSize;
        private readonly Lock _gate = new();
        private IDisposable? _hook;
        private bool _done;
        private bool _disposed;
        private int _settledFrames;
        private bool _hasExpectedVersion;
        private long _expectedMutationVersion;
        private RendererState? _activeState;
        private ProbeCapture? _capture;
        private CaptureTarget? _face;
        private Task<byte[]>? _readback;

        public StartupBakePump(World world, int faceSize)
        {
            _world = world;
            _faceSize = faceSize;
            if (world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource) is { } store)
            {
                _expectedMutationVersion = store.MutationVersion;
                _hasExpectedVersion = true;
            }
        }

        public void Attach(IDisposable hook)
        {
            var disposeNow = false;
            lock (_gate)
            {
                if (_disposed || _done) disposeNow = true;
                else _hook = hook;
            }
            if (disposeNow) hook.Dispose();
        }

        public void Tick()
        {
            IDisposable? completedHook = null;
            try
            {
                lock (_gate)
                {
                    if (_done || _disposed) return;

                    var renderer = _world.GetObjectResource<Renderer>(Renderer.Resource);
                    if (renderer is null) return;
                    var state = Renderer.StateOf(renderer);
                    if (!CaptureService.IsLive(_world, state) || state.Frames < 1 || state.Session.Pipelines.HasPending)
                    {
                        if (_activeState is not null) ResetActiveLocked();
                        _settledFrames = 0;
                        return;
                    }
                    if (_activeState is not null && !ReferenceEquals(_activeState, state))
                    {
                        ResetActiveLocked();
                        _settledFrames = 0;
                    }

                    var store = _world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
                    if (store is null) return;

                    if (!_hasExpectedVersion)
                    {
                        _expectedMutationVersion = store.MutationVersion;
                        _hasExpectedVersion = true;
                    }
                    else if (store.MutationVersion != _expectedMutationVersion)
                    {
                        completedHook = CompleteLocked();
                        return;
                    }

                    if (_capture is null)
                    {
                        if (store.BakedCount > 0)
                        {
                            completedHook = CompleteLocked();
                            return;
                        }

                        var assets = AssetStore.Of(_world);
                        if (assets is { HasPendingWork: true } || state.Pages.Streamer.IsLoading)
                        {
                            _settledFrames = 0;
                            return;
                        }
                        if (_settledFrames < 1)
                        {
                            _settledFrames++;
                            _world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                            return;
                        }

                        var unbaked = LightingComponents.ExtractReflectionProbes(_world).FindAll(static p => p.EnvMapHandle == 0u && p.AssetEnvMap is null);
                        if (unbaked.Count == 0)
                        {
                            completedHook = CompleteLocked();
                            return;
                        }

                        _capture = ProbeCapture.Of(state, unbaked, _faceSize);
                        if (_capture is null) return;
                        _activeState = state;
                        _face = new CaptureTarget(_world, state, _capture.Target);
                    }

                    while (!_done && !_disposed)
                    {
                        if (store.MutationVersion != _expectedMutationVersion)
                        {
                            completedHook = CompleteLocked();
                            return;
                        }

                        if (_readback is not null)
                        {
                            if (!_readback.IsCompleted) return;
                            var task = _readback;
                            _readback = null;
                            if (!task.IsCompletedSuccessfully)
                            {
                                ResetActiveLocked();
                                _settledFrames = 0;
                                return;
                            }
                            if (_capture.Accept(task.Result) is { } map)
                            {
                                if (_capture.Keep(_world, store, map, _expectedMutationVersion) is not null) _expectedMutationVersion++;
                                if (_capture.Done)
                                {
                                    completedHook = CompleteLocked();
                                    _world.GetObjectResource<RenderViews>(RenderViews.Resource)?.InputsChanged();
                                    _world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
                                    return;
                                }
                            }
                        }

                        if (_face is not { IsLive: true })
                        {
                            ResetActiveLocked();
                            _settledFrames = 0;
                            return;
                        }

                        state.Graph.Capture([_capture.NextFace(_face.Texture)]);
                        var rb = _face.ReadAsync();
                        _readback = rb;
                        if (!rb.IsCompleted)
                        {
                            var redraw = _world.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest);
                            _ = rb.ContinueWith(
                                _ =>
                                {
                                    if (!Volatile.Read(ref _disposed))
                                        redraw?.Request();
                                },
                                CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default);
                            return;
                        }
                    }
                }
            }
            finally
            {
                completedHook?.Dispose();
            }
        }

        private IDisposable? CompleteLocked()
        {
            ResetActiveLocked();
            _done = true;
            var hook = _hook;
            _hook = null;
            return hook;
        }

        private void ResetActiveLocked()
        {
            _face?.Dispose();
            _face = null;
            _activeState = null;
            _capture = null;
            _readback = null;
        }

        public void Dispose()
        {
            IDisposable? hook;
            lock (_gate)
            {
                Volatile.Write(ref _disposed, true);
                hook = _hook;
                _hook = null;
                ResetActiveLocked();
            }
            hook?.Dispose();
        }
    }

    /// <summary>Builds the right-handed 3x4 row-major world-from-camera transform for cubemap face 0..5 matching <see cref="EnvMapCache"/>.</summary>
    public static float[] CubemapFaceTransform(Vector3 pos, int faceIndex)
    {
        var (right, up, back) = faceIndex switch
        {
            // +X: fwd=(+1,0,0), up=(0,+1,0), right=fwd×up=(0,0,+1), back=(-1,0,0)
            0 => (new Vector3(0f, 0f, 1f), new Vector3(0f, 1f, 0f), new Vector3(-1f, 0f, 0f)),
            // -X: fwd=(-1,0,0), up=(0,+1,0), right=fwd×up=(0,0,-1), back=(+1,0,0)
            1 => (new Vector3(0f, 0f, -1f), new Vector3(0f, 1f, 0f), new Vector3(1f, 0f, 0f)),
            // +Y: fwd=(0,+1,0), up=(0,0,+1), right=fwd×up=(+1,0,0), back=(0,-1,0)
            2 => (new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector3(0f, -1f, 0f)),
            // -Y: fwd=(0,-1,0), up=(0,0,-1), right=fwd×up=(+1,0,0), back=(0,+1,0)
            3 => (new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, -1f), new Vector3(0f, 1f, 0f)),
            // +Z: fwd=(0,0,+1), up=(0,+1,0), right=fwd×up=(-1,0,0), back=(0,0,-1)
            4 => (new Vector3(-1f, 0f, 0f), new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, -1f)),
            // -Z: fwd=(0,0,-1), up=(0,+1,0), right=fwd×up=(+1,0,0), back=(0,0,+1)
            _ => (new Vector3(1f, 0f, 0f), new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, 1f)),
        };
        return
        [
            right.X, up.X, back.X, pos.X,
            right.Y, up.Y, back.Y, pos.Y,
            right.Z, up.Z, back.Z, pos.Z,
        ];
    }

    private static float[] DecodeRgba16FloatToSanitizedRgb(ReadOnlySpan<byte> bytes, int width, int height)
    {
        var count = checked(width * height);
        var rgb = new float[count * 3];
        var halves = MemoryMarshal.Cast<byte, ushort>(bytes);
        for (var i = 0; i < count; i++)
        {
            var s = i * 4;
            var d = i * 3;
            rgb[d + 0] = SanitizeRadiance((float)BitConverter.UInt16BitsToHalf(halves[s + 0]));
            rgb[d + 1] = SanitizeRadiance((float)BitConverter.UInt16BitsToHalf(halves[s + 1]));
            rgb[d + 2] = SanitizeRadiance((float)BitConverter.UInt16BitsToHalf(halves[s + 2]));
        }
        return rgb;
    }

    private static float SanitizeRadiance(float v) =>
        float.IsFinite(v) && v > 0f ? MathF.Min(v, 65504f) : 0f;
}

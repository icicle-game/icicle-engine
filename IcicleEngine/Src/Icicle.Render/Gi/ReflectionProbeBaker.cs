using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>
/// Per-world runtime store for local <c>icicle.ReflectionProbe</c> baked environment maps and their
/// GPU <see cref="TexturePages"/> (<c>wrap/rgba8unorm/256</c>) slots. CPU baked data survives GPU device loss
/// (<c>state: false</c>) and re-uploads automatically on the new session without double-freeing old slots.
/// </summary>
public sealed class ReflectionProbeRuntimeStore : IDisposable
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<ReflectionProbeRuntimeStore>("icicle.ReflectionProbeRuntime", state: false);

    private readonly record struct GpuSlot(int KeyIndex, string Key, TextureTableEntry Entry, uint Handle);

    private readonly object _gate = new();
    private readonly Dictionary<ulong, BakedEnvMap> _bakedByEntity = [];
    private readonly Dictionary<BakedEnvMap, GpuSlot> _gpuSlots = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<int> _freeKeyIndices = new();

    private GpuSession? _attachedSession;
    private TexturePages? _attachedPages;
    private TextureTable? _attachedTextures;
    private volatile bool _suppressProbes;

    public ReflectionProbeRuntimeStore()
    {
        ResetFreeKeys();
    }

    /// <summary>When true, local reflection probes are omitted from the GPU UBO (used during cubemap capture to prevent feedback).</summary>
    public bool SuppressProbes
    {
        get => _suppressProbes;
        set => _suppressProbes = value;
    }

    public int BakedCount
    {
        get
        {
            lock (_gate) return _bakedByEntity.Count;
        }
    }

    /// <summary>Detaches stale slot mappings when switching to a new <see cref="GpuSession"/> (old pages are already disposed).</summary>
    public void AttachSession(GpuSession session, TexturePages pages, TextureTable textures)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_attachedSession, session)) return;
            _gpuSlots.Clear();
            ResetFreeKeys();
            _attachedSession = session;
            _attachedPages = pages;
            _attachedTextures = textures;
        }
    }

    public void SetBaked(ulong entity, BakedEnvMap envMap)
    {
        ArgumentNullException.ThrowIfNull(envMap);
        lock (_gate)
        {
            _bakedByEntity[entity] = envMap;
        }
    }

    public BakedEnvMap? GetBaked(ulong entity)
    {
        lock (_gate)
        {
            return _bakedByEntity.TryGetValue(entity, out var env) ? env : null;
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
            return removed;
        }
    }

    /// <summary>
    /// Synchronizes active probes against <see cref="TexturePages"/> (<c>wrap/rgba8unorm/256</c>) and returns the
    /// packed 1,552-byte <c>ReflectionProbeUniforms</c> UBO when at least one probe is active and unsuppressed.
    /// </summary>
    public (byte[]? UniformBytes, int ActiveCount) SyncAndPack(
        IReadOnlyList<ExtractedReflectionProbe> probes,
        GpuSession session,
        TexturePages pages,
        TextureTable textures)
    {
        if (_suppressProbes)
            return (null, 0);

        lock (_gate)
        {
            if (!ReferenceEquals(_attachedSession, session))
            {
                _gpuSlots.Clear();
                ResetFreeKeys();
                _attachedSession = session;
                _attachedPages = pages;
                _attachedTextures = textures;
            }

            if (probes.Count == 0)
            {
                ReleaseUnusedSlotsLocked(null);
                return (null, 0);
            }

            // Pick up to 16 probes that have a resolved BakedEnvMap (asset override or scene-baked) and positive intensity.
            var activeProbes = new List<(ExtractedReflectionProbe Probe, BakedEnvMap Env)>(Math.Min(probes.Count, DdgiBinding.MaxReflectionProbes));
            HashSet<BakedEnvMap>? needed = null;
            for (var i = 0; i < probes.Count && activeProbes.Count < DdgiBinding.MaxReflectionProbes; i++)
            {
                var p = probes[i];
                if (p.Intensity <= 0f) continue;
                var env = p.AssetEnvMap;
                if (env is null && _bakedByEntity.TryGetValue(p.Entity, out var baked))
                    env = baked;
                if (env is null) continue;
                activeProbes.Add((p, env));
                needed ??= new HashSet<BakedEnvMap>(ReferenceEqualityComparer.Instance);
                needed.Add(env);
            }

            // Release unused slots first so freed key indices are immediately available for new maps.
            ReleaseUnusedSlotsLocked(needed);

            if (activeProbes.Count == 0)
                return (null, 0);

            foreach (var (_, env) in activeProbes)
            {
                if (_gpuSlots.ContainsKey(env)) continue;
                if (_freeKeyIndices.Count == 0) continue;
                var entry = pages.Add(env.ToBakedTexture());
                var keyIndex = _freeKeyIndices.Peek();
                var key = $"icicle.reflProbe:{keyIndex}";
                try
                {
                    textures.Place(key, entry);
                    var handle = textures.HandleOf(key);
                    _freeKeyIndices.Pop();
                    _gpuSlots[env] = new GpuSlot(keyIndex, key, entry, handle);
                }
                catch
                {
                    pages.Remove(entry);
                    throw;
                }
            }

            var ordered = new ExtractedReflectionProbe[activeProbes.Count];
            var handles = new (uint Handle, float MaxMip)[activeProbes.Count];
            var outCount = 0;
            for (var i = 0; i < activeProbes.Count; i++)
            {
                var (p, env) = activeProbes[i];
                if (!_gpuSlots.TryGetValue(env, out var slot) || slot.Handle == 0u) continue;
                ordered[outCount] = p;
                handles[outCount] = (slot.Handle, env.MaxRoughnessMip);
                outCount++;
            }

            if (outCount == 0)
                return (null, 0);

            var packed = PackUniforms(
                outCount == ordered.Length ? ordered : ordered[..outCount],
                handles);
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

            // inv_row0..2: rigid world-to-local rows (xyz = unit axis, w = -dot(axis, worldPos)).
            f32[b + 0] = p.AxisX.X;
            f32[b + 1] = p.AxisX.Y;
            f32[b + 2] = p.AxisX.Z;
            f32[b + 3] = -Vector3.Dot(p.AxisX, p.WorldPosition);

            f32[b + 4] = p.AxisY.X;
            f32[b + 5] = p.AxisY.Y;
            f32[b + 6] = p.AxisY.Z;
            f32[b + 7] = -Vector3.Dot(p.AxisY, p.WorldPosition);

            f32[b + 8] = p.AxisZ.X;
            f32[b + 9] = p.AxisZ.Y;
            f32[b + 10] = p.AxisZ.Z;
            f32[b + 11] = -Vector3.Dot(p.AxisZ, p.WorldPosition);

            // extents_blend: xyz = halfExtents (world units), w = blendDistance (>= 1e-4).
            f32[b + 12] = MathF.Max(p.HalfExtents.X, 1e-4f);
            f32[b + 13] = MathF.Max(p.HalfExtents.Y, 1e-4f);
            f32[b + 14] = MathF.Max(p.HalfExtents.Z, 1e-4f);
            f32[b + 15] = MathF.Max(p.BlendDistance, 1e-4f);

            // capture_flags: xyz = capture offset in probe local axes, w = boxProjection flag.
            f32[b + 16] = p.CaptureOffset.X;
            f32[b + 17] = p.CaptureOffset.Y;
            f32[b + 18] = p.CaptureOffset.Z;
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

    private bool IsAttachedSessionLiveLocked() =>
        _attachedSession is not null &&
        _attachedPages is not null &&
        !_attachedSession.Device.Lost.IsCompleted &&
        _attachedSession.IsLive(_attachedPages.RenderTargetTexture);

    private void DetachSessionLocked()
    {
        _gpuSlots.Clear();
        ResetFreeKeys();
        _attachedSession = null;
        _attachedPages = null;
        _attachedTextures = null;
    }

    private void ReleaseSlotLocked(BakedEnvMap env)
    {
        if (!_gpuSlots.ContainsKey(env)) return;
        if (!IsAttachedSessionLiveLocked())
        {
            DetachSessionLocked();
            return;
        }
        if (!_gpuSlots.Remove(env, out var slot)) return;
        _freeKeyIndices.Push(slot.KeyIndex);
        _attachedPages!.Remove(slot.Entry);
        _attachedTextures?.Place(slot.Key, _attachedPages.White);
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
            if (_gpuSlots.Count > 0)
            {
                if (IsAttachedSessionLiveLocked())
                {
                    var keys = _gpuSlots.Keys.ToArray();
                    foreach (var env in keys)
                        ReleaseSlotLocked(env);
                }
                else
                {
                    DetachSessionLocked();
                }
            }
            _bakedByEntity.Clear();
            _attachedSession = null;
            _attachedPages = null;
            _attachedTextures = null;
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
    /// (suppressing reflection probes during capture to avoid self-feedback), bakes each into a <see cref="BakedEnvMap"/>,
    /// and stores them in <see cref="ReflectionProbeRuntimeStore"/>.
    /// </summary>
    public static async Task<(int BakedCount, int FaceSize, ulong[] Entities)> BakeAsync(
        App app,
        ulong? onlyEntity = null,
        int faceSize = DefaultFaceSize)
    {
        var renderer = Renderer.LiveOf(app);
        var state = Renderer.StateOf(renderer);
        if (state.IsDown) throw state.LostError();

        var store = app.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)
            ?? throw new IcicleError(IcicleErrorCodes.BadState, "Reflection probe runtime store is not initialized.");

        var size = Math.Clamp(faceSize, 16, 1024);
        var extracted = LightingComponents.ExtractReflectionProbes(app.World);
        var targets = new List<ExtractedReflectionProbe>();
        if (onlyEntity is { } targetEntity)
        {
            foreach (var p in extracted)
            {
                if (p.Entity == targetEntity)
                {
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
            foreach (var p in extracted)
            {
                if (p.EnvMapHandle == 0u)
                    targets.Add(p);
            }
        }

        if (targets.Count == 0)
            return (0, size, []);

        string[] captureFeatures;
        if (state.Paths.ContainsKey(ForwardPlusRenderer.PathId))
            captureFeatures = ForwardPlusCaptureFeatures;
        else if (state.Paths.ContainsKey("icicle.visibilityBuffer"))
            captureFeatures = VisibilityBufferCaptureFeatures;
        else
            throw new IcicleError(IcicleErrorCodes.BadState, "No 3D render path is registered for reflection probe capture.");

        var probePath = new RenderPath("icicle.probeCapture", captureFeatures);
        var proj = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "perspective", FovY = MathF.PI * 0.5f, Near = 0.05f, Far = 500f },
            size,
            size);

        var bakedEntities = new List<ulong>(targets.Count);
        var faceTex = state.Session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "icicle.probeCapture.face",
            Size = new GpuExtent3D((uint)size, (uint)size, 1),
            Format = GpuTextureFormat.Rgba16Float,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
        });

        try
        {
            store.SuppressProbes = true;
            foreach (var probe in targets)
            {
                var capturePos = probe.WorldCapturePosition;
                var faces = new float[6][];
                for (var f = 0; f < 6; f++)
                {
                    var faceIndex = f;
                    var transform = CubemapFaceTransform(capturePos, faceIndex);
                    await CaptureService.RenderSettledAsync(state.Session, () => app.BetweenSteps(() =>
                    {
                        var cv = new CameraView
                        {
                            Id = $"icicle.probeCapture.f{faceIndex}",
                            Camera = Entity.None,
                            Path = probePath,
                            Target = faceTex,
                            Viewport = (0, 0, size, size),
                            Projection = proj,
                            Transform = transform,
                            ClearColor = [0f, 0f, 0f, 1f],
                        };
                        state.Graph.Render([cv.ToRenderView(new GpuColor(0, 0, 0, 1))], new RenderFrameOptions { Advances = false });
                    })).ConfigureAwait(false);

                    var rawBytes = await state.Session.ReadTextureAsync(faceTex).ConfigureAwait(false);
                    faces[faceIndex] = DecodeRgba16FloatToSanitizedRgb(rawBytes, size, size);
                }

                var baked = EnvMapCache.BakeCubemapEnvMap(faces, size);
                store.SetBaked(probe.Entity, baked);
                bakedEntities.Add(probe.Entity);
            }
        }
        finally
        {
            store.SuppressProbes = false;
            faceTex.Destroy();
            faceTex.Dispose();
        }

        app.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.InputsChanged();
        app.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
        return (bakedEntities.Count, size, bakedEntities.ToArray());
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

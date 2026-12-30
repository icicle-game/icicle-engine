using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render;

public static class BakedLightmapFlags
{
    public const uint IncludesDirect = 1u;
}

public sealed record LightmapBakeOverrides
{
    public int? Bounces { get; init; }
    public int? Samples { get; init; }
    public float? TexelsPerUnit { get; init; }
    public int? AtlasSize { get; init; }
    public bool? BakeDirect { get; init; }
    public float? Intensity { get; init; }
    public float? ProbeSpacing { get; init; }
    public bool? Denoise { get; init; }
    public bool IncludeAllStatic { get; init; }
}

public sealed record LightmapStatus(
    bool Enabled,
    string Mode,
    bool BakeDirect,
    int Bounces,
    int Samples,
    float TexelsPerUnit,
    float Intensity,
    float ProbeSpacing,
    float MaxRange,
    int AtlasCount,
    int AtlasSize,
    int BakedEntities,
    int ProbeCount,
    int TotalTriangles,
    int BakedTexels,
    double AverageIrradiance);

/// <summary>Non-state GPU residency store for baked RGBM lightmap atlases and volumetric probes.</summary>
public sealed class LightmapRuntimeStore : IDisposable
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<LightmapRuntimeStore>("icicle.LightmapRuntime", state: false);

    private Renderer? _renderer;
    private readonly List<TexturePlacement> _placements = [];

    public IReadOnlyList<BakedLightmapAtlas> Atlases { get; private set; } = [];
    public IReadOnlyList<LightmapProbeGrid> Probes { get; private set; } = [];
    public LightmapBakeStats? LastStats { get; private set; }
    public int Version { get; private set; }

    public uint HandleOf(int atlasIndex) =>
        (uint)atlasIndex < (uint)_placements.Count ? _placements[atlasIndex].Handle : 0u;

    public void AttachRenderer(Renderer renderer)
    {
        _renderer = renderer;
        UploadTo(renderer);
        Version++;
    }

    /// <summary>Forgets the placements when their GPU Session ends; the session's pages go with them.</summary>
    public void DetachRenderer()
    {
        _renderer = null;
        _placements.Clear();
    }

    public void SetBaked(IReadOnlyList<BakedLightmapAtlas> atlases, IReadOnlyList<LightmapProbeGrid> probes, LightmapBakeStats stats)
    {
        ReleaseGpu();
        Atlases = atlases;
        Probes = probes;
        LastStats = stats;
        if (_renderer is not null) UploadTo(_renderer);
        Version++;
    }

    public bool Clear()
    {
        var had = Atlases.Count > 0 || Probes.Count > 0 || LastStats is not null;
        ReleaseGpu();
        Atlases = [];
        Probes = [];
        LastStats = null;
        Version++;
        return had;
    }

    public void Dispose()
    {
        ReleaseGpu();
        _renderer = null;
        Atlases = [];
        Probes = [];
        LastStats = null;
    }

    private void ReleaseGpu()
    {
        foreach (var placement in _placements) placement.Release(TexturePlaceholder.White);
        _placements.Clear();
    }

    private void UploadTo(Renderer renderer)
    {
        for (var i = 0; i < Atlases.Count; i++)
        {
            var placement = new TexturePlacement(renderer.Pages, renderer.Textures, $"icicle.lightmap:atlas-{i}");
            var placed = placement.Replace(Atlases[i].Texture);
            if (!placed.Placed)
                throw new ArgumentOutOfRangeException(null, placed.Reason);
            _placements.Add(placement);
        }
        if (_placements.Count > 0)
            renderer.Textures.Upload(renderer.Session);
    }
}

public enum LightmapMode
{
    /// <summary>Baked light takes the place of real-time GI.</summary>
    Baked,
    /// <summary>Half baked light and half real-time GI; baked light alone while GI is off.</summary>
    Hybrid,
    /// <summary>Baked light does not show.</summary>
    Realtime,
}

/// <summary>How lightmaps and Light Probes are baked, and how what was baked shows.</summary>
[IcicleResource("icicle.LightmapGI")]
public partial struct LightmapGI
{
    /// <summary>Shows baked light. Off, what was baked is kept but not used.</summary>
    [IcicleField(AsNumber = true)]
    public bool Enabled = true;

    /// <summary>How baked light and real-time GI go together.</summary>
    public LightmapMode Mode;

    /// <summary>Bakes the direct light of all lights too. Such surfaces then get no direct light while the Game runs, so nothing that moves casts a shadow on them.</summary>
    [IcicleField(AsNumber = true)]
    public bool BakeDirect;

    /// <summary>How many times a bake follows light from surface to surface, for lightmaps and Light Probes alike. 0 gives the light of the sky with nothing in its way, and that of glowing surfaces.</summary>
    [IcicleField(Min = 0, Max = 6)]
    public uint Bounces = 2u;

    /// <summary>Rays per texel in a bake: more take longer and leave less noise.</summary>
    [IcicleField(Min = 1, Max = 512)]
    public uint Samples = 32u;

    /// <summary>Texels per meter of surface in a bake. One Entity gets at most a whole atlas.</summary>
    [IcicleField(Min = 0.25, Max = 64)]
    public float TexelsPerUnit = 4f;

    /// <summary>Texels along each side of an atlas; a bake makes as many atlases as it needs.</summary>
    [IcicleField(Min = 16, Max = 2048)]
    public uint AtlasSize = 256u;

    /// <summary>Multiplies all baked light, without a new bake.</summary>
    [IcicleField(Min = 0, Max = 16)]
    public float Intensity = 1f;

    /// <summary>Distance between the baked Light Probes, which light what has no lightmap. A Lightmap Importance Volume can ask for another one.</summary>
    [IcicleField(Min = 0.25, Max = 64, Unit = "m")]
    public float ProbeSpacing = 2f;

    /// <summary>The brightest light a bake keeps; what is brighter is cut off. A larger value keeps bright spots and shows dark places in coarser steps.</summary>
    [IcicleField(Min = 1, Max = 64)]
    public float MaxRange = LightmapUv.DefaultRgbMMax;
}

/// <summary>Takes a mesh that does not move into the lightmap bake.</summary>
[IcicleComponent("icicle.LightmapStatic", Requires = [typeof(MeshRenderer)])]
public partial struct LightmapStatic
{
    /// <summary>Multiplies the texels per meter that this mesh gets in a bake.</summary>
    [IcicleField(Min = 0.1, Max = 16)]
    public float Scale = 1f;

    /// <summary>Whether the mesh blocks and bounces light in a bake. Glowing surfaces give off light either way.</summary>
    [IcicleField(AsNumber = true)]
    public bool CastShadow = true;

    /// <summary>Whether the mesh gets a lightmap. Off, it still affects others and is lit by Light Probes.</summary>
    [IcicleField(AsNumber = true)]
    public bool ReceiveLightmap = true;
}

/// <summary>Where the baked light of an Entity is in the atlases. The lightmap bake writes it.</summary>
[IcicleComponent("icicle.BakedLightmap", Track = true)]
public partial struct BakedLightmap
{
    /// <summary>Index of the atlas that holds the light.</summary>
    public uint Atlas;
    /// <summary>The part of the atlas that belongs to the Entity: x and y scale its second texture coordinates, z and w move them.</summary>
    public Vector4 St = new(1f, 1f, 0f, 0f);

    /// <summary>Multiplies the baked light of this Entity, on top of that of all baked light. A bake sets it back to 1.</summary>
    [IcicleField(Min = 0, Max = 16)]
    public float Intensity = 1f;

    /// <summary>1 when the atlas also holds direct light, so that lights leave this Entity out; else 0.</summary>
    public uint Flags;
}

/// <summary>Gives meshes that touch its Volume other lightmap detail, and limits Light Probes to the box around all such Volumes.</summary>
[IcicleComponent("icicle.LightmapImportanceVolume", Requires = [typeof(Volume)])]
public partial struct LightmapImportanceVolume
{
    /// <summary>Multiplies the texels per meter of meshes that touch the Volume. Where several overlap, the largest counts.</summary>
    [IcicleField(Min = 0.1, Max = 16)]
    public float TexelScale = 1f;

    /// <summary>Distance between the Light Probes in the Volume; 0 leaves it to the lightmap settings. Where several Volumes that name one overlap, the smallest counts.</summary>
    [IcicleField(Min = 0, Max = 64, Unit = "m")]
    public float ProbeSpacing;
}

/// <summary>
/// Zero-extra-binding Lightmap GI plugin reusing <see cref="GeometryPool"/> Stream 9 (<c>uv1</c>),
/// <see cref="InstancePool"/> 128 B slots (<c>lightmap_texture</c>, <c>lightmap_params</c>, <c>lightmap_st</c>),
/// and <see cref="TexturePages"/> linear <c>rgba8unorm</c> RGBM wrap pages.
/// </summary>
public static class LightmapPlugin
{
    public static ResourceDefinition<LightmapGI> LightmapGI => global::Icicle.Render.LightmapGI.Definition;

    public static ComponentDefinition<LightmapStatic> LightmapStatic => global::Icicle.Render.LightmapStatic.Definition;

    public static ComponentDefinition<BakedLightmap> BakedLightmap => global::Icicle.Render.BakedLightmap.Definition;

    public static ComponentDefinition<LightmapImportanceVolume> LightmapImportanceVolume => global::Icicle.Render.LightmapImportanceVolume.Definition;

    public static ResourceDefinition RuntimeResource => LightmapRuntimeStore.Resource;

    /// <param name="strength">What the light read from the atlas or the probe is multiplied by; for an atlas that includes its <see cref="BakedLightmapAtlas.MaxRange"/>.</param>
    private static uint PackLightmapParams(float strength, bool hasProbe, bool hybrid, bool bakedDirect)
    {
        var half = strength > 0f ? BitConverter.HalfToUInt16Bits((Half)MathF.Min(strength, 65504f)) : 0u;
        var flags = (hasProbe ? 1u : 0u) | (hybrid ? 2u : 0u) | (bakedDirect ? 4u : 0u);
        return (half << 16) | flags;
    }

    /// <summary>
    /// What the bake sees of the Scene, read by the rules that draw it: the lights, the sky no camera has a say in,
    /// and the meshes with the Material each section shows. A mesh that is not drawn is left out.
    /// </summary>
    internal static LightmapBakeInput ReadScene(App app, bool includeAllStatic = false)
    {
        var world = app.World;
        var assets = app.Assets;
        var models = RenderAssets.ShadingModelsOf(app.Registry);
        var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        var instances = new List<LightmapBakeInstance>();

        BakedTexture? TextureOf(string? reference) =>
            reference is not null && assets.Lookup(reference) is uint h && h != 0u ? assets.GetData(h) as BakedTexture : null;

        LightmapBakeMaterial MaterialOf(MaterialData data)
        {
            var s = GiSurfaceMaterial.Of(data, models.FirstOrDefault(m => m.Id == data.ShadingModel));
            return new LightmapBakeMaterial
            {
                Albedo = s.BaseColor,
                Emissive = s.Emissive,
                BaseColorTexture = TextureOf(s.BaseColorTexture),
                EmissiveTexture = TextureOf(s.EmissiveTexture),
                BaseColorUvSet = s.BaseColorUvSet,
                EmissiveUvSet = s.EmissiveUvSet,
                UvScale = s.UvScale,
                UvOffset = s.UvOffset,
                DoubleSided = data.RenderState.DoubleSided,
                Transparent = s.Transparent,
            };
        }

        LightmapBakeMaterial[]? SectionMaterials(BakedMesh mesh, uint material, MaterialOverridePairs? overrides)
        {
            var result = new LightmapBakeMaterial[mesh.BakedSections.Count];
            for (var s = 0; s < result.Length; s++)
            {
                var own = mesh.BakedSections[s].Material;
                var shown = MaterialOverridePairs.Shown(
                    material,
                    string.IsNullOrEmpty(own) ? 0u : assets.Lookup(own) ?? 0u,
                    overrides,
                    h => assets.GetData(h) is MaterialData);
                if (shown == 0u || assets.GetData(shown) is not MaterialData data) return null;
                result[s] = MaterialOf(data);
            }
            return result;
        }

        var meshTerms = includeAllStatic
            ? new[] { QueryTerm.Read(MeshRendererComponents.MeshRenderer) }
            : new[] { QueryTerm.Read(MeshRendererComponents.MeshRenderer), QueryTerm.Read(LightmapStatic) };
        world.Query(new QuerySpec(meshTerms)).ForEach((e, row) =>
        {
            if (world.TryGet<InheritedVisibility>(e, out var visible) && !VisibilityComponents.Drawn(visible.State, hidden, e)) return;
            var mr = row.Read(MeshRendererComponents.MeshRenderer)!;
            var meshH = (uint)mr["mesh"]!;
            if (meshH == 0u || assets.GetData(meshH) is not BakedMesh baked) return;
            MaterialOverridePairs? overrides = world.Get(e, MeshRendererComponents.MaterialOverrides) is { } ov
                ? new MaterialOverridePairs(MaterialOverridePairs.Materials(ov["from"]), MaterialOverridePairs.Materials(ov["to"]))
                : null;
            if (SectionMaterials(baked, (uint)mr["material"]!, overrides) is not { } materials) return;
            var ls = world.TryGet<LightmapStatic>(e, out var own) ? own : new LightmapStatic();
            instances.Add(new LightmapBakeInstance
            {
                Id = e.Raw,
                Mesh = baked,
                World = TransformMath.CurrentGlobalMatrix(world, e),
                SectionMaterials = materials,
                CastShadow = ls.CastShadow,
                ReceiveLightmap = ls.ReceiveLightmap,
                Scale = ls.Scale,
            });
        });

        var importance = new List<LightmapImportanceRegion>();
        world.Query(new QuerySpec([QueryTerm.Read(LightmapImportanceVolume), QueryTerm.Read(VolumeComponents.Volume)])).ForEach((e, row) =>
        {
            var vol = row.Get(VolumeComponents.Volume);
            if (!vol.IsEnabled || vol.IsUnbound) return;
            var iv = row.Get(LightmapImportanceVolume);
            importance.Add(new LightmapImportanceRegion(
                VolumeMath.VolumeWorldAabb(TransformMath.CurrentGlobalMatrix(world, e), in vol),
                iv.TexelScale,
                iv.ProbeSpacing));
        });

        var illumination = LightingComponents.ReadIllumination(world, viewpoint: null);
        var sky = illumination.Lighting.Sky;
        var ground = illumination.Lighting.Ground;
        return new LightmapBakeInput
        {
            Instances = instances,
            Lights = illumination.Lights,
            SkyColor = (sky[0], sky[1], sky[2]),
            GroundColor = (ground[0], ground[1], ground[2]),
            ImportanceVolumes = importance,
        };
    }

    public static LightmapStatus CurrentStats(World world)
    {
        var cfg = world.Resource<LightmapGI>();
        var store = world.GetObjectResource<LightmapRuntimeStore>(RuntimeResource);
        var s = store?.LastStats;
        return new LightmapStatus(
            Enabled: cfg.Enabled,
            Mode: cfg.Mode.ToString().ToLowerInvariant(),
            BakeDirect: s?.BakeDirect ?? cfg.BakeDirect,
            Bounces: (int)cfg.Bounces,
            Samples: (int)cfg.Samples,
            TexelsPerUnit: cfg.TexelsPerUnit,
            Intensity: cfg.Intensity,
            ProbeSpacing: cfg.ProbeSpacing,
            MaxRange: cfg.MaxRange,
            AtlasCount: s?.AtlasCount ?? 0,
            AtlasSize: s?.AtlasSize ?? (int)cfg.AtlasSize,
            BakedEntities: s?.BakedEntities ?? 0,
            ProbeCount: s?.ProbeCount ?? 0,
            TotalTriangles: s?.TotalTriangles ?? 0,
            BakedTexels: s?.BakedTexels ?? 0,
            AverageIrradiance: s?.AverageIrradiance ?? 0.0);
    }

    private static JsonObject SerializeStats(LightmapStatus s) => new()
    {
        ["enabled"] = s.Enabled,
        ["mode"] = s.Mode,
        ["bakeDirect"] = s.BakeDirect,
        ["bounces"] = s.Bounces,
        ["samples"] = s.Samples,
        ["texelsPerUnit"] = s.TexelsPerUnit,
        ["intensity"] = s.Intensity,
        ["probeSpacing"] = s.ProbeSpacing,
        ["maxRange"] = s.MaxRange,
        ["atlasCount"] = s.AtlasCount,
        ["atlasSize"] = s.AtlasSize,
        ["bakedEntities"] = s.BakedEntities,
        ["probeCount"] = s.ProbeCount,
        ["totalTriangles"] = s.TotalTriangles,
        ["bakedTexels"] = s.BakedTexels,
        ["averageIrradiance"] = s.AverageIrradiance,
    };

    /// <summary>Bakes Lightmap GI atlases and volumetric probes from eligible static <c>MeshRenderer</c> entities.</summary>
    public static LightmapStatus Bake(App app, LightmapBakeOverrides? overrides = null)
    {
        overrides ??= new LightmapBakeOverrides();
        var world = app.World;
        var cfg = world.Resource<LightmapGI>();
        var bakeDirect = overrides.BakeDirect ?? cfg.BakeDirect;
        var bounces = overrides.Bounces ?? (int)cfg.Bounces;
        var samples = overrides.Samples ?? (int)cfg.Samples;
        var texelsPerUnit = overrides.TexelsPerUnit ?? cfg.TexelsPerUnit;
        var atlasSize = overrides.AtlasSize ?? (int)cfg.AtlasSize;
        var intensity = overrides.Intensity ?? cfg.Intensity;
        var probeSpacing = overrides.ProbeSpacing ?? cfg.ProbeSpacing;
        var maxRange = cfg.MaxRange > 0f ? cfg.MaxRange : LightmapUv.DefaultRgbMMax;

        if (overrides.BakeDirect is not null || overrides.Bounces is not null || overrides.Samples is not null ||
            overrides.TexelsPerUnit is not null || overrides.AtlasSize is not null ||
            overrides.Intensity is not null || overrides.ProbeSpacing is not null)
        {
            world.SetResource(cfg with
            {
                BakeDirect = bakeDirect,
                Bounces = (uint)Math.Clamp(bounces, 0, 6),
                Samples = (uint)Math.Clamp(samples, 1, 512),
                TexelsPerUnit = Math.Clamp(texelsPerUnit, 0.25f, 64f),
                AtlasSize = (uint)Math.Clamp(atlasSize, 16, 2048),
                Intensity = Math.Clamp(intensity, 0f, 16f),
                ProbeSpacing = Math.Clamp(probeSpacing, 0.25f, 64f),
                MaxRange = Math.Clamp(maxRange, 1f, 64f),
            });
        }

        var result = LightmapBaker.Bake(ReadScene(app, overrides.IncludeAllStatic) with
        {
            Settings = new LightmapBakeSettings
            {
                AtlasSize = atlasSize,
                TexelsPerUnit = texelsPerUnit,
                Samples = samples,
                Bounces = bounces,
                BakeDirect = bakeDirect,
                ProbeSpacing = probeSpacing,
                MaxRange = maxRange,
                Denoise = overrides.Denoise ?? true,
            },
        });

        var stale = new List<Entity>();
        world.Query(new QuerySpec([QueryTerm.Read(BakedLightmap)])).ForEach((e, _) =>
        {
            if (!result.Allocations.ContainsKey(e.Raw)) stale.Add(e);
        });
        foreach (var e in stale) world.Remove(e, BakedLightmap);

        var flags = bakeDirect ? BakedLightmapFlags.IncludesDirect : 0u;
        foreach (var (rawId, alloc) in result.Allocations)
        {
            var e = new Entity(rawId);
            if (!world.Alive(e)) continue;
            world.Insert(e, BakedLightmap.Init(
                ("atlas", (uint)alloc.Atlas),
                ("st", new[] { alloc.St.ScaleU, alloc.St.ScaleV, alloc.St.OffsetU, alloc.St.OffsetV }),
                ("intensity", 1f),
                ("flags", flags)));
        }

        var store = world.GetObjectResource<LightmapRuntimeStore>(RuntimeResource);
        if (store is null)
        {
            store = new LightmapRuntimeStore();
            world.InsertObjectResource(RuntimeResource, store);
        }
        store.SetBaked(result.Atlases, result.Probes, result.Stats);
        return CurrentStats(world);
    }

    private sealed class PoolState
    {
        public bool HasNonZero;
    }

    private static readonly ConditionalWeakTable<InstancePool, PoolState> PoolStates = new();
    private static readonly ColumnField<uint> GiEnabled = LightmapGI.Schema.Column<uint>("enabled");
    private static readonly ColumnField<uint> GiMode = LightmapGI.Schema.Column<uint>("mode");
    private static readonly ColumnField<float> GiIntensity = LightmapGI.Schema.Column<float>("intensity");
    private static readonly ColumnField<uint> LmAtlas = BakedLightmap.Schema.Column<uint>("atlas");
    private static readonly ColumnField<Vector4> LmSt = BakedLightmap.Schema.Column<Vector4>("st");
    private static readonly ColumnField<float> LmIntensity = BakedLightmap.Schema.Column<float>("intensity");
    private static readonly ColumnField<uint> LmFlags = BakedLightmap.Schema.Column<uint>("flags");
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.UnmaskedOffset("matrix");

    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.lightmap.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.meshRenderer.extract"],
        pinned: true,
        paramsMap: new()
        {
            ["world"] = SystemParam.World(),
            ["renderers"] = SystemParam.Query([QueryTerm.Read(MeshRendererComponents.MeshRenderer)]),
        },
        run: static ctx =>
        {
            var world = ctx.World;
            var target = world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract);
            var store = world.GetObjectResource<LightmapRuntimeStore>(RuntimeResource);
            if (target is null || store is null) return;
            var cfgWords = world.GetResourceWords(LightmapGI);
            var enabled = GiEnabled.Read(cfgWords, 0) != 0u;
            var mode = GiMode.Read(cfgWords, 0);
            var active = enabled && mode != 2u;
            var probes = store.Probes;
            var instances = target.Instances;
            var state = PoolStates.GetOrCreateValue(instances);

            if (!active || (store.Atlases.Count == 0 && probes.Count == 0))
            {
                if (!state.HasNonZero) return;
                var clearedDirty = false;
                ctx.Query("renderers").ForEachChunk((chunk, from, to) =>
                {
                    var ents = chunk.Entities;
                    for (var r = from; r < to; r++)
                    {
                        var slots = instances.SlotsOf(ents[r].Raw);
                        if (slots is { } sl && instances.WriteLightmap(sl.First, sl.Count, 0u, 0u, 0f, 0f, 0f, 0f))
                            clearedDirty = true;
                    }
                });
                state.HasNonZero = false;
                if (clearedDirty) instances.Upload(target.Session);
                return;
            }

            var hybrid = mode == 1u;
            var globalIntensity = MathF.Max(0f, GiIntensity.Read(cfgWords, 0));
            var dirty = false;
            var wroteNonZero = false;

            ctx.Query("renderers").ForEachChunk((chunk, from, to) =>
            {
                var ents = chunk.Entities;
                chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol);
                var hasLm = chunk.TryGetColumn(BakedLightmap, out var lmCol);

                for (var r = from; r < to; r++)
                {
                    var e = ents[r];
                    var slots = instances.SlotsOf(e.Raw);
                    if (slots is not { } sl) continue;

                    if (hasLm)
                    {
                        var atlas = (int)lmCol.Get(LmAtlas, r);
                        var handle = store.HandleOf(atlas);
                        if (handle != 0u)
                        {
                            var st = lmCol.Get(LmSt, r);
                            var p = PackLightmapParams(
                                lmCol.Get(LmIntensity, r) * globalIntensity * store.Atlases[atlas].MaxRange,
                                hasProbe: false,
                                hybrid: hybrid,
                                bakedDirect: (lmCol.Get(LmFlags, r) & BakedLightmapFlags.IncludesDirect) != 0u);
                            if (instances.WriteLightmap(sl.First, sl.Count, handle, p, st.X, st.Y, st.Z, st.W))
                                dirty = true;
                            wroteNonZero = true;
                            continue;
                        }
                    }

                    if (probes.Count > 0)
                    {
                        var m = TransformMath.CurrentGlobalMatrix(world, e, gtCol.Floats.Slice(r * gtCol.StrideWords + GtMatrixOff, 12));
                        var sample = LightmapBaker.SampleProbes(probes, (m[3], m[7], m[11]));
                        var p = PackLightmapParams(globalIntensity, hasProbe: true, hybrid: hybrid, bakedDirect: false);
                        if (instances.WriteLightmap(sl.First, sl.Count, 0u, p, sample.Irradiance.R, sample.Irradiance.G, sample.Irradiance.B, 1f))
                            dirty = true;
                        wroteNonZero = true;
                        continue;
                    }

                    if (instances.WriteLightmap(sl.First, sl.Count, 0u, 0u, 0f, 0f, 0f, 0f))
                        dirty = true;
                }
            });

            state.HasNonZero = wroteNonZero;
            if (dirty) instances.Upload(target.Session);
        });

    public static InspectionMethodDefinition BakeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "lightmap.bake",
        "Deterministically raytraces multi-bounce RGBM Lightmap GI atlases and a 3D volumetric probe grid on the CPU, writes BakedLightmap components, and uploads pages into existing TexturePages.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["bounces"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 6 },
                ["samples"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 512 },
                ["texelsPerUnit"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.25, ["maximum"] = 64 },
                ["atlasSize"] = new JsonObject { ["type"] = "integer", ["minimum"] = 16, ["maximum"] = 2048 },
                ["bakeDirect"] = new JsonObject { ["type"] = "boolean" },
                ["intensity"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 16 },
                ["probeSpacing"] = new JsonObject { ["type"] = "number", ["minimum"] = 0.25, ["maximum"] = 64 },
                ["denoise"] = new JsonObject { ["type"] = "boolean" },
                ["includeAllStatic"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var ov = new LightmapBakeOverrides
            {
                Bounces = args.IntegerOrNull("bounces"),
                Samples = args.IntegerOrNull("samples"),
                TexelsPerUnit = args.FloatOrNull("texelsPerUnit"),
                AtlasSize = args.IntegerOrNull("atlasSize"),
                BakeDirect = args.BoolOrNull("bakeDirect"),
                Intensity = args.FloatOrNull("intensity"),
                ProbeSpacing = args.FloatOrNull("probeSpacing"),
                Denoise = args.BoolOrNull("denoise"),
                IncludeAllStatic = args.Bool("includeAllStatic"),
            };
            return SerializeStats(Bake(ctx.App, ov));
        });

    public static InspectionMethodDefinition StatsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "lightmap.stats",
        "Current Lightmap GI settings, baked atlas counts, probe count, and mean irradiance.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) => SerializeStats(CurrentStats(ctx.App.World)));

    public static InspectionMethodDefinition ClearMethod { get; } = InspectionMethodDefinition.DefineSync(
        "lightmap.clear",
        "Removes BakedLightmap components, clears baked volumetric probes, and frees uploaded atlas pages.",
        InspectionEffect.Write,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) =>
        {
            var world = ctx.App.World;
            var victims = new List<Entity>();
            world.Query(new QuerySpec([QueryTerm.Read(BakedLightmap)])).ForEach((e, _) => victims.Add(e));
            foreach (var e in victims) world.Remove(e, BakedLightmap);
            var hadStore = world.GetObjectResource<LightmapRuntimeStore>(RuntimeResource)?.Clear() ?? false;
            return new JsonObject
            {
                ["cleared"] = hadStore || victims.Count > 0,
                ["clearedEntities"] = victims.Count,
            };
        });

    public static InspectionMethodDefinition SampleProbeMethod { get; } = InspectionMethodDefinition.DefineSync(
        "lightmap.sample_probe",
        "Trilinearly samples the baked 3D volumetric light probe grid at a world-space point.",
        InspectionEffect.Read,
        new JsonObject
        {
            ["type"] = "object",
            ["required"] = RenderJson.Strings("position"),
            ["properties"] = new JsonObject
            {
                ["position"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "number" },
                    ["minItems"] = 3,
                    ["maxItems"] = 3,
                },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var at = args.Floats("position", 3);
            var probes = ctx.App.World.GetObjectResource<LightmapRuntimeStore>(RuntimeResource)?.Probes ?? [];
            if (probes.Count == 0)
            {
                return new JsonObject
                {
                    ["hasProbes"] = false,
                    ["insideBounds"] = false,
                    ["irradiance"] = RenderJson.Floats([0f, 0f, 0f]),
                };
            }
            var s = LightmapBaker.SampleProbes(probes, (at[0], at[1], at[2]));
            return new JsonObject
            {
                ["hasProbes"] = true,
                ["insideBounds"] = s.InsideBounds,
                ["irradiance"] = RenderJson.Floats([s.Irradiance.R, s.Irradiance.G, s.Irradiance.B]),
            };
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.lightmap",
        requires:
        [
            TransformPlugin.Instance,
            VisibilityPlugin.Plugin,
            VolumePlugin.Instance,
            RenderAssetsPlugin.Plugin,
            RenderPlugin.Plugin,
            LightingPlugin.Plugin,
            MeshRendererPlugin.Plugin,
        ],
        register:
        [
            LightmapGI,
            LightmapStatic,
            BakedLightmap,
            LightmapImportanceVolume,
            RuntimeResource,
            ExtractSystem,
            StatsMethod,
            ClearMethod,
            SampleProbeMethod,
        ],
        start: static async (ctx, _, _) =>
        {
            var store = new LightmapRuntimeStore();
            ctx.World.InsertObjectResource(RuntimeResource, store);
            var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is not null)
                await renderer.OnSession(r =>
                {
                    store.AttachRenderer(r);
                    r.Session.OnDispose(store.DetachRenderer);
                }).ConfigureAwait(false);
        },
        dispose: static (ctx, _) =>
        {
            ctx.World.GetObjectResource<LightmapRuntimeStore>(RuntimeResource)?.Dispose();
            return ValueTask.CompletedTask;
        });
}

/// <summary>Lets the Editor and other tools bake lightmaps; a Game shows baked ones with <see cref="LightmapPlugin"/> alone.</summary>
public static class LightmapBakePlugin
{
    public static PluginDefinition Plugin { get; } = new(
        "icicle.lightmapBake",
        requires: [LightmapPlugin.Plugin],
        register: [LightmapPlugin.BakeMethod]);
}

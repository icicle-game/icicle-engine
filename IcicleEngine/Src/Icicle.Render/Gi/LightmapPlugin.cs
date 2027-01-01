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

/// <summary>What the baked light of an Entity holds.</summary>
[Flags]
public enum BakedLightmapFlags : uint
{
    None = 0,
    /// <summary>Direct light as well, so that lights leave the Entity out.</summary>
    IncludesDirect = 1,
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
    int ProbeCount);

/// <summary>The baked lightmaps that meshes show now, on the GPU, each under its name in <see cref="BakedLighting"/>.</summary>
public sealed class LightmapRuntimeStore : IDisposable
{
    public static ResourceDefinition Resource { get; } =
        ResourceDefinition.DefineObject<LightmapRuntimeStore>("icicle.LightmapRuntime", state: false);

    private Renderer? _renderer;
    private readonly Dictionary<uint, TexturePlacement> _placements = [];
    private readonly HashSet<uint> _shown = [];

    internal StaleBakeWarning Stale { get; } = new("lightmaps and Light Probes");

    /// <summary>The Texture Handle of the lightmap <paramref name="name"/>; 0 while no mesh shows it.</summary>
    public uint HandleOf(uint name) => _placements.TryGetValue(name, out var placement) ? placement.Handle : 0u;

    public void AttachRenderer(Renderer renderer) => _renderer = renderer;

    /// <summary>Forgets the placements when their GPU Session ends; the session's pages go with them.</summary>
    public void DetachRenderer()
    {
        _renderer = null;
        _placements.Clear();
    }

    /// <summary>The Texture Handle of <paramref name="page"/>, which goes to the GPU when it is not there; 0 when there is no room for it.</summary>
    internal uint Show(uint name, LightmapPage page, SystemLogger log)
    {
        _shown.Add(name);
        if (_renderer is null) return 0u;
        if (!_placements.TryGetValue(name, out var placement))
        {
            _placements[name] = placement = new TexturePlacement(_renderer.Pages, _renderer.Textures, $"icicle.lightmap:{name:x8}");
            var placed = placement.Replace(page.Texture);
            if (placed.Placed) _renderer.Textures.Upload(_renderer.Session);
            else log.Error($"A baked lightmap is not shown: {placed.Reason}");
        }
        return placement.Handle;
    }

    /// <summary>Takes the lightmaps off the GPU that no mesh has shown since the last call.</summary>
    internal void ReleaseUnused()
    {
        foreach (var (name, placement) in _placements)
        {
            if (_shown.Contains(name)) continue;
            placement.Release(TexturePlaceholder.White);
            _placements.Remove(name);
        }
        _shown.Clear();
    }

    public void Dispose()
    {
        _shown.Clear();
        ReleaseUnused();
        _renderer = null;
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

    /// <summary>The file with the baked Light Probes. The lightmap bake writes it.</summary>
    [IcicleField(AssetKind = "icicle.bakedLighting")]
    public AssetHandle Lighting;

    /// <summary>The name of the Light Probes in that file; 0 without any. The lightmap bake writes it.</summary>
    public uint Probes;
}

/// <summary>Takes a mesh that does not move into the lightmap bake.</summary>
[IcicleComponent("icicle.LightmapStatic", Icon = "light-point", Requires = [typeof(MeshRenderer)])]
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

/// <summary>Where the baked light of an Entity is. The lightmap bake writes it.</summary>
[IcicleComponent("icicle.BakedLightmap", Icon = "texture", Track = true)]
public partial struct BakedLightmap
{
    /// <summary>The file that holds the light.</summary>
    [IcicleField(AssetKind = "icicle.bakedLighting")]
    public AssetHandle Lighting;
    /// <summary>The name of the atlas in that file. When the file has none of this name, it is from another bake and the Entity shows no baked light.</summary>
    public uint Atlas;
    /// <summary>The part of the atlas that belongs to the Entity: x and y scale its second texture coordinates, z and w move them.</summary>
    public Vector4 St = new(1f, 1f, 0f, 0f);

    /// <summary>Multiplies the baked light of this Entity, on top of that of all baked light. A bake sets it back to 1.</summary>
    [IcicleField(Min = 0, Max = 16)]
    public float Intensity = 1f;

    /// <summary><see cref="BakedLightmapFlags.IncludesDirect"/> when the atlas also holds direct light, so that lights leave this Entity out.</summary>
    public BakedLightmapFlags Flags;
}

/// <summary>Gives meshes that touch its Volume other lightmap detail, and limits Light Probes to the box around all such Volumes.</summary>
[IcicleComponent("icicle.LightmapImportanceVolume", Icon = "light-point", IconRank = 40, Requires = [typeof(Volume)])]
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

    /// <summary>The lightmap settings, and how much baked light the Scene shows from its file.</summary>
    public static LightmapStatus CurrentStats(World world)
    {
        var cfg = world.Resource<LightmapGI>();
        var assets = AssetStore.Of(world);
        var shown = new List<(uint, uint)>();
        foreach (BakedLightmap lm in Query<BakedLightmap>.In(world))
        {
            if (PartOf<LightmapPage>(assets, lm.Lighting, lm.Atlas) is not null) shown.Add((lm.Lighting, lm.Atlas));
        }
        return new LightmapStatus(
            Enabled: cfg.Enabled,
            Mode: cfg.Mode.ToString().ToLowerInvariant(),
            BakeDirect: cfg.BakeDirect,
            Bounces: (int)cfg.Bounces,
            Samples: (int)cfg.Samples,
            TexelsPerUnit: cfg.TexelsPerUnit,
            Intensity: cfg.Intensity,
            ProbeSpacing: cfg.ProbeSpacing,
            MaxRange: cfg.MaxRange,
            AtlasCount: shown.Distinct().Count(),
            AtlasSize: (int)cfg.AtlasSize,
            BakedEntities: shown.Count,
            ProbeCount: ProbesOf(world).Sum(static grid => grid.Irradiance.Length / 3));
    }

    private static T? PartOf<T>(AssetStore? assets, uint lighting, uint name) where T : class =>
        lighting != 0u && assets?.GetData(lighting) is BakedLighting baked ? baked.Find<T>(name) : null;

    /// <summary>Whether light that a Scene names, and that was not found, is not there at all; a file that still loads or that failed to is another matter.</summary>
    private static bool IsStale(AssetStore? assets, uint lighting, bool named) =>
        named && (lighting == 0u || assets?.GetData(lighting) is BakedLighting);

    private static LightmapProbeGrid[] ProbesOf(World world)
    {
        var cfg = world.Resource<LightmapGI>();
        return PartOf<LightmapProbeGrid[]>(AssetStore.Of(world), cfg.Lighting, cfg.Probes) ?? [];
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
    };

    /// <summary>
    /// Bakes lightmaps and Light Probes from the Scene, which shows them from the next Step on. They last as long as the
    /// App; <c>lightmap.bake</c> with the path of the Scene also keeps them in a file.
    /// </summary>
    public static LightmapBakeStats Bake(App app, LightmapBakeOverrides? overrides = null)
    {
        var (result, settings) = Compute(app, overrides ?? new LightmapBakeOverrides());
        Show(app, result, settings, SceneLightingFile.InMemory(app.Assets, PartsOf(result)));
        return result.Stats;
    }

    private static IEnumerable<object> PartsOf(LightmapBakeResult result)
    {
        IEnumerable<object> pages = result.Atlases.Select(static atlas => new LightmapPage(atlas.Texture, atlas.MaxRange));
        return result.Probes.Count > 0 ? pages.Append(result.Probes.ToArray()) : pages;
    }

    private static (LightmapBakeResult Result, LightmapGI Settings) Compute(App app, LightmapBakeOverrides overrides)
    {
        var cfg = app.World.Resource<LightmapGI>();
        var settings = cfg with
        {
            BakeDirect = overrides.BakeDirect ?? cfg.BakeDirect,
            Bounces = (uint)Math.Clamp(overrides.Bounces ?? (int)cfg.Bounces, 0, 6),
            Samples = (uint)Math.Clamp(overrides.Samples ?? (int)cfg.Samples, 1, 512),
            TexelsPerUnit = Math.Clamp(overrides.TexelsPerUnit ?? cfg.TexelsPerUnit, 0.25f, 64f),
            AtlasSize = (uint)Math.Clamp(overrides.AtlasSize ?? (int)cfg.AtlasSize, 16, 2048),
            Intensity = Math.Clamp(overrides.Intensity ?? cfg.Intensity, 0f, 16f),
            ProbeSpacing = Math.Clamp(overrides.ProbeSpacing ?? cfg.ProbeSpacing, 0.25f, 64f),
            MaxRange = Math.Clamp(cfg.MaxRange > 0f ? cfg.MaxRange : LightmapUv.DefaultRgbMMax, 1f, 64f),
        };
        var scene = ReadScene(app, overrides.IncludeAllStatic);
        var without = scene.Instances
            .Where(static instance => instance.ReceiveLightmap && instance.Mesh.Uv1 is null)
            .Select(instance => app.Assets.GetInfo(app.World.Get<MeshRenderer>(new Entity(instance.Id)).Mesh)!.Path.Split('#')[0])
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (without.Length > 0)
            app.Log.Write(LogLevel.Warn, "lightmap.bake", $"Meshes without a second UV set got no lightmap: {string.Join(", ", without)}. Add \"lightmapUvs = true\" to the .import file of the model, or make the UV set where the model is made.");
        var result = LightmapBaker.Bake(scene with
        {
            Settings = new LightmapBakeSettings
            {
                AtlasSize = (int)settings.AtlasSize,
                TexelsPerUnit = settings.TexelsPerUnit,
                Samples = (int)settings.Samples,
                Bounces = (int)settings.Bounces,
                BakeDirect = settings.BakeDirect,
                ProbeSpacing = settings.ProbeSpacing,
                MaxRange = settings.MaxRange,
                Denoise = overrides.Denoise ?? true,
            },
        });
        return (result, settings);
    }

    /// <summary>Makes the Scene show <paramref name="result"/>, kept in <paramref name="lighting"/>, and nothing of an earlier bake. Answers the ops that undo it.</summary>
    private static JsonNode Show(App app, LightmapBakeResult result, LightmapGI settings, AssetHandle lighting)
    {
        var world = app.World;
        var file = app.Assets.GetInfo(lighting)!.Ref;
        var names = result.Atlases.Select(static atlas => BakedLighting.NameOf(new LightmapPage(atlas.Texture, atlas.MaxRange))).ToArray();
        var ops = RemoveStale(world, result.Allocations.ContainsKey);
        foreach (var (id, at) in result.Allocations.OrderBy(static pair => pair.Key))
        {
            if (!world.Alive(new Entity(id))) continue;
            ops.Add((JsonNode)new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = ValueCodec.EncodeEntityId(new Entity(id)),
                ["components"] = new JsonObject
                {
                    [BakedLightmap.Id] = new JsonObject
                    {
                        ["lighting"] = file,
                        ["atlas"] = names[at.Atlas],
                        ["st"] = RenderJson.Floats([at.St.ScaleU, at.St.ScaleV, at.St.OffsetU, at.St.OffsetV]),
                        ["flags"] = settings.BakeDirect ? (uint)BakedLightmapFlags.IncludesDirect : 0u,
                    },
                },
            });
        }
        ops.Add((JsonNode)SetSettings(new JsonObject
        {
            ["bakeDirect"] = settings.BakeDirect ? 1 : 0,
            ["bounces"] = settings.Bounces,
            ["samples"] = settings.Samples,
            ["texelsPerUnit"] = settings.TexelsPerUnit,
            ["atlasSize"] = settings.AtlasSize,
            ["intensity"] = settings.Intensity,
            ["probeSpacing"] = settings.ProbeSpacing,
            ["maxRange"] = settings.MaxRange,
            ["lighting"] = file,
            ["probes"] = result.Probes.Count > 0 ? BakedLighting.NameOf(result.Probes.ToArray()) : 0u,
        }));
        return WorldOpBatch.Apply(world, ops)["inverse"]!.DeepClone();
    }

    private static JsonArray RemoveStale(World world, Func<ulong, bool> kept)
    {
        var ops = new JsonArray();
        foreach (var (entity, _) in Query<BakedLightmap>.In(world))
        {
            if (kept(entity.Raw)) continue;
            ops.Add((JsonNode)new JsonObject { ["op"] = "remove", ["entity"] = ValueCodec.EncodeEntityId(entity), ["components"] = RenderJson.Strings(BakedLightmap.Id) });
        }
        return ops;
    }

    // With "restore" the settings that are left out stay as they are.
    private static JsonObject SetSettings(JsonObject value) =>
        new() { ["op"] = "set_resource", ["resource"] = LightmapGI.Id, ["value"] = value, ["restore"] = true };

    private sealed class PoolState
    {
        public bool HasNonZero;
    }

    private static readonly ConditionalWeakTable<InstancePool, PoolState> PoolStates = new();
    private static readonly ColumnField<uint> GiEnabled = LightmapGI.Schema.Column<uint>("enabled");
    private static readonly ColumnField<uint> GiMode = LightmapGI.Schema.Column<uint>("mode");
    private static readonly ColumnField<float> GiIntensity = LightmapGI.Schema.Column<float>("intensity");
    private static readonly ColumnField<uint> LmLighting = BakedLightmap.Schema.Column<uint>("lighting");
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
            ["log"] = SystemParam.Log(),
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
            var assets = AssetStore.Of(world);
            var cfg = world.Resource<LightmapGI>();
            var probes = ProbesOf(world);
            var instances = target.Instances;
            var state = PoolStates.GetOrCreateValue(instances);

            var lightmaps = Query<BakedLightmap>.In(world).Any();
            if (!active || (probes.Length == 0 && !lightmaps))
            {
                store.Stale.Check(active && IsStale(assets, cfg.Lighting, cfg.Probes != 0u), ctx.Logger);
                if (!lightmaps) store.ReleaseUnused();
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
            var stale = probes.Length == 0 && IsStale(assets, cfg.Lighting, cfg.Probes != 0u);
            // Most meshes share an atlas with the one before.
            var last = (Lighting: 0u, Atlas: 0u, Handle: 0u, MaxRange: 0f);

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
                        var (lighting, atlas) = (lmCol.Get(LmLighting, r), lmCol.Get(LmAtlas, r));
                        if (last.Lighting != lighting || last.Atlas != atlas || last.Handle == 0u)
                        {
                            var page = PartOf<LightmapPage>(assets, lighting, atlas);
                            stale |= page is null && IsStale(assets, lighting, true);
                            last = (lighting, atlas, page is null ? 0u : store.Show(atlas, page, ctx.Logger), page?.MaxRange ?? 0f);
                        }
                        if (last.Handle != 0u)
                        {
                            var st = lmCol.Get(LmSt, r);
                            var p = PackLightmapParams(
                                lmCol.Get(LmIntensity, r) * globalIntensity * last.MaxRange,
                                hasProbe: false,
                                hybrid: hybrid,
                                bakedDirect: (lmCol.Get(LmFlags, r) & (uint)BakedLightmapFlags.IncludesDirect) != 0u);
                            if (instances.WriteLightmap(sl.First, sl.Count, last.Handle, p, st.X, st.Y, st.Z, st.W))
                                dirty = true;
                            wroteNonZero = true;
                            continue;
                        }
                    }

                    if (probes.Length > 0)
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

            store.ReleaseUnused();
            store.Stale.Check(stale, ctx.Logger);
            state.HasNonZero = wroteNonZero;
            if (dirty) instances.Upload(target.Session);
        });

    // A bake replaces all lightmaps and Light Probes; of the reflections it leaves those that a probe still shows.
    private static Func<uint, object, bool> KeptByLightmaps(World world)
    {
        var shown = ReflectionProbeBaker.ShownMaps(world, static _ => false);
        return (name, part) => part is BakedEnvMap && shown.Contains(name);
    }

    public static InspectionMethodDefinition BakeMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "lightmap.bake",
        "Deterministically raytraces multi-bounce RGBM Lightmap GI atlases and a 3D volumetric probe grid on the CPU, writes them with scene to the .lighting file beside it, and refers to them in BakedLightmap components and icicle.LightmapGI. They show from the next Step on. Returns inverse ops, which undo it in the World, but not in the file.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["scene"] = SceneLightingFile.BakedSceneParam,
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
        static async (args, ctx) =>
        {
            var app = ctx.App;
            var path = SceneLightingFile.PathFor(args);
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
            var (result, settings) = Compute(app, ov);
            BakedLighting? written = null;
            if (path is not null)
                written = await SceneLightingFile.WriteAsync(app.Assets, path, PartsOf(result), KeptByLightmaps(app.World), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return ctx.BetweenSteps(() =>
            {
                var lighting = written is null
                    ? SceneLightingFile.InMemory(app.Assets, PartsOf(result))
                    : SceneLightingFile.Written(app.Assets, path!, written);
                var inverse = Show(app, result, settings, lighting);
                var s = result.Stats;
                var answer = SerializeStats(CurrentStats(app.World) with { AtlasCount = s.AtlasCount, BakedEntities = s.BakedEntities, ProbeCount = s.ProbeCount });
                answer["totalTriangles"] = s.TotalTriangles;
                answer["bakedTexels"] = s.BakedTexels;
                answer["averageIrradiance"] = s.AverageIrradiance;
                if (path is not null) answer["path"] = path;
                answer["inverse"] = inverse;
                return answer;
            });
        });

    public static InspectionMethodDefinition StatsMethod { get; } = InspectionMethodDefinition.DefineSync(
        "lightmap.stats",
        "Current Lightmap GI settings, and how many atlases, Entities and Light Probes with baked light the Scene finds in its lighting file.",
        InspectionEffect.Read,
        new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        new JsonObject { ["type"] = "object" },
        static (_, ctx) => SerializeStats(CurrentStats(ctx.App.World)));

    public static InspectionMethodDefinition ClearMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "lightmap.clear",
        "Removes BakedLightmap components and the reference to baked Light Probes, and with scene takes both out of the .lighting file beside it. Returns inverse ops, which undo it in the World, but not in the file.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["scene"] = SceneLightingFile.ClearedSceneParam },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (args, ctx) =>
        {
            var world = ctx.App.World;
            if (SceneLightingFile.PathFor(args) is { } path)
                await SceneLightingFile.WriteAsync(ctx.App.Assets, path, [], KeptByLightmaps(world), ctx.Connection.CancellationToken).ConfigureAwait(false);
            return ctx.BetweenSteps(() =>
            {
                var ops = RemoveStale(world, static _ => false);
                var entities = ops.Count;
                var cleared = entities > 0 || world.Resource<LightmapGI>().Probes != 0u;
                ops.Add((JsonNode)SetSettings(new JsonObject { ["lighting"] = null, ["probes"] = 0u }));
                return new JsonObject { ["cleared"] = cleared, ["clearedEntities"] = entities, ["inverse"] = WorldOpBatch.Apply(world, ops)["inverse"]!.DeepClone() };
            });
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
            var probes = ProbesOf(ctx.App.World);
            if (probes.Length == 0)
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

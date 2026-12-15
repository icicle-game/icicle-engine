using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render.Extract;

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
    public LightmapProbeGrid? Probes { get; private set; }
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

    public void SetBaked(IReadOnlyList<BakedLightmapAtlas> atlases, LightmapProbeGrid? probes, LightmapBakeStats stats)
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
        var had = Atlases.Count > 0 || Probes is not null || LastStats is not null;
        ReleaseGpu();
        Atlases = [];
        Probes = null;
        LastStats = null;
        Version++;
        return had;
    }

    public void Dispose()
    {
        ReleaseGpu();
        _renderer = null;
        Atlases = [];
        Probes = null;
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

/// <summary>
/// Zero-extra-binding Lightmap GI plugin reusing <see cref="GeometryPool"/> Stream 9 (<c>uv1</c>),
/// <see cref="InstancePool"/> 128 B slots (<c>lightmap_texture</c>, <c>lightmap_params</c>, <c>lightmap_st</c>),
/// and <see cref="TexturePages"/> linear <c>rgba8unorm</c> RGBM wrap pages.
/// </summary>
public static class LightmapPlugin
{
    public static ResourceDefinition LightmapGI { get; } = ResourceDefinition.Define(
        "icicle.LightmapGI",
        ComponentSchema.Create(
            ("enabled", FieldSchema.U32.Default(1u)),
            ("mode", FieldSchema.EnumOf("baked", "hybrid", "realtime")),
            ("bakeDirect", FieldSchema.U32.Default(0u)),
            ("bounces", FieldSchema.U32.Default(2u).Bounds(0, 6)),
            ("samples", FieldSchema.U32.Default(32u).Bounds(1, 512)),
            ("texelsPerUnit", FieldSchema.F32.Default(4f).Bounds(0.25, 64)),
            ("atlasSize", FieldSchema.U32.Default(256u).Bounds(16, 2048)),
            ("intensity", FieldSchema.F32.Default(1f).Bounds(0, 16)),
            ("probeSpacing", FieldSchema.F32.Default(2f).Bounds(0.25, 64)),
            ("maxRange", FieldSchema.F32.Default(LightmapUv.DefaultRgbMMax).Bounds(1, 64))));

    public static ComponentDefinition LightmapStatic { get; } = ComponentDefinition.Define(
        "icicle.LightmapStatic",
        ComponentSchema.Create(
            ("scale", FieldSchema.F32.Default(1f).Bounds(0.1, 16)),
            ("castShadow", FieldSchema.U32.Default(1u)),
            ("receiveLightmap", FieldSchema.U32.Default(1u))),
        requires: [MeshRendererComponents.MeshRenderer]);

    public static ComponentDefinition BakedLightmap { get; } = ComponentDefinition.Define(
        "icicle.BakedLightmap",
        ComponentSchema.Create(
            ("atlas", FieldSchema.U32.Default(0u)),
            ("st", FieldSchema.Vec4f.Default(new[] { 1f, 1f, 0f, 0f })),
            ("intensity", FieldSchema.F32.Default(1f).Bounds(0, 16)),
            ("flags", FieldSchema.U32.Default(0u))),
        track: true);

    public static ComponentDefinition LightmapImportanceVolume { get; } = ComponentDefinition.Define(
        "icicle.LightmapImportanceVolume",
        ComponentSchema.Create(
            ("texelScale", FieldSchema.F32.Default(1f).Bounds(0.1, 16)),
            ("probeSpacing", FieldSchema.F32.Default(0f).Bounds(0, 64))),
        requires: [VolumeComponents.Volume]);

    public static ResourceDefinition RuntimeResource => LightmapRuntimeStore.Resource;

    public static uint PackLightmapParams(float intensity, bool hasProbe, bool hybrid, bool bakedDirect)
    {
        var q = (uint)Math.Clamp((int)Math.Round(Math.Clamp(intensity, 0f, 16f) * 4095.0, MidpointRounding.AwayFromZero), 0, 0xffff);
        var flags = (hasProbe ? 1u : 0u) | (hybrid ? 2u : 0u) | (bakedDirect ? 4u : 0u);
        return (q << 16) | flags;
    }

    private static uint ReadUInt(IReadOnlyDictionary<string, object?> rec, string key, uint fallback) =>
        rec.TryGetValue(key, out var raw) && raw is not null
            ? raw switch { uint u => u, int i => (uint)Math.Max(0, i), _ => fallback }
            : fallback;

    private static uint[]? ReadUIntArray(IReadOnlyDictionary<string, object?> rec, string key)
    {
        if (!rec.TryGetValue(key, out var raw) || raw is null) return null;
        if (raw is uint[] ua) return ua;
        if (raw is object?[] oa)
        {
            var r = new uint[oa.Length];
            for (var i = 0; i < oa.Length; i++)
                r[i] = oa[i] switch { uint u => u, int v => (uint)Math.Max(0, v), _ => 0u };
            return r;
        }
        return null;
    }

    private static (float X, float Y, float Z) Normalize3(float x, float y, float z, (float X, float Y, float Z) fallback)
    {
        var len = MathF.Sqrt(x * x + y * y + z * z);
        return len > 1e-6f ? (x / len, y / len, z / len) : fallback;
    }

    private static (float R, float G, float B) ReadRgb(IReadOnlyDictionary<string, JsonNode?> p, string key, (float, float, float) def)
    {
        if (p.TryGetValue(key, out var n) && n is JsonArray a && a.Count >= 3 &&
            a[0] is JsonValue v0 && v0.TryGetValue<double>(out var r) &&
            a[1] is JsonValue v1 && v1.TryGetValue<double>(out var g) &&
            a[2] is JsonValue v2 && v2.TryGetValue<double>(out var b))
        {
            return ((float)r, (float)g, (float)b);
        }
        return def;
    }

    private static (float X, float Y) ReadVec2(IReadOnlyDictionary<string, JsonNode?> p, string key, (float, float) def)
    {
        if (p.TryGetValue(key, out var n) && n is JsonArray a && a.Count >= 2 &&
            a[0] is JsonValue v0 && v0.TryGetValue<double>(out var x) &&
            a[1] is JsonValue v1 && v1.TryGetValue<double>(out var y))
        {
            return ((float)x, (float)y);
        }
        return def;
    }

    private static BakedTexture? ReadBakedTexture(AssetStore? assets, IReadOnlyDictionary<string, JsonNode?> p, string key)
    {
        if (assets is null || !p.TryGetValue(key, out var node) || node is not JsonValue v ||
            !v.TryGetValue<string>(out var texRef) || texRef.Length == 0)
            return null;
        return assets.Lookup(texRef) is uint h && h != 0u ? assets.GetData(h) as BakedTexture : null;
    }

    private static uint ResolveSectionMaterialHandle(
        AssetStore? assets,
        uint mrMaterial,
        string? sectionFallbackRef,
        uint[]? ovFrom,
        uint[]? ovTo)
    {
        var mh = mrMaterial;
        if (mh == 0u && assets is not null && !string.IsNullOrEmpty(sectionFallbackRef))
            mh = assets.Lookup(sectionFallbackRef) ?? 0u;
        if (ovFrom is not null && ovTo is not null)
        {
            var len = Math.Min(ovFrom.Length, ovTo.Length);
            if (mh != 0u)
            {
                for (var k = 0; k < len; k++)
                {
                    if (ovFrom[k] != 0u && ovTo[k] != 0u && ovFrom[k] == mh)
                    {
                        mh = ovTo[k];
                        break;
                    }
                }
            }
            else if (len > 0 && ovFrom[0] == 0u && ovTo[0] != 0u)
            {
                mh = ovTo[0];
            }
        }
        return mh;
    }

    private static LightmapBakeMaterial ReadBakeMaterial(AssetStore? assets, uint matHandle)
    {
        var mat = assets is not null && matHandle != 0u ? assets.GetData(matHandle) as MaterialData : null;
        if (mat is null) return new LightmapBakeMaterial();
        var p = mat.Params;
        var uvScale = ReadVec2(p, "uvScale", (1f, 1f));
        var uvOffset = ReadVec2(p, "uvOffset", (0f, 0f));
        var doubleSided = mat.RenderState.DoubleSided;

        switch (mat.ShadingModel)
        {
            case "icicle.unlit":
                return new LightmapBakeMaterial
                {
                    Albedo = (0f, 0f, 0f),
                    Emissive = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f)),
                    BaseColorTexture = null,
                    EmissiveTexture = ReadBakedTexture(assets, p, "baseColorTexture"),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                    DoubleSided = doubleSided,
                };
            case "icicle.toon":
            {
                var b = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f));
                var s = ReadRgb(p, "shadeColorFactor", (0f, 0f, 0f));
                return new LightmapBakeMaterial
                {
                    Albedo = (s.R * 0.3f + b.R * 0.7f, s.G * 0.3f + b.G * 0.7f, s.B * 0.3f + b.B * 0.7f),
                    Emissive = ReadRgb(p, "emissiveFactor", (0f, 0f, 0f)),
                    BaseColorTexture = ReadBakedTexture(assets, p, "baseColorTexture"),
                    EmissiveTexture = ReadBakedTexture(assets, p, "emissiveTexture"),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                    DoubleSided = doubleSided,
                };
            }
            default:
                return new LightmapBakeMaterial
                {
                    Albedo = ReadRgb(p, "baseColorFactor", (0.8f, 0.8f, 0.8f)),
                    Emissive = ReadRgb(p, "emissiveFactor", (0f, 0f, 0f)),
                    BaseColorTexture = ReadBakedTexture(assets, p, "baseColorTexture"),
                    EmissiveTexture = ReadBakedTexture(assets, p, "emissiveTexture"),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                    DoubleSided = doubleSided,
                };
        }
    }

    public static LightmapStatus CurrentStats(World world)
    {
        var cfg = world.GetResource(LightmapGI);
        var store = world.GetObjectResource<LightmapRuntimeStore>(RuntimeResource);
        var s = store?.LastStats;
        return new LightmapStatus(
            Enabled: GiResources.ReadBool(cfg, "enabled", true),
            Mode: cfg.TryGetValue("mode", out var mn) && mn is string ms ? ms : "baked",
            BakeDirect: s?.BakeDirect ?? GiResources.ReadBool(cfg, "bakeDirect", false),
            Bounces: (int)ReadUInt(cfg, "bounces", 2u),
            Samples: (int)ReadUInt(cfg, "samples", 32u),
            TexelsPerUnit: GiResources.ReadFloat(cfg, "texelsPerUnit", 4f),
            Intensity: GiResources.ReadFloat(cfg, "intensity", 1f),
            ProbeSpacing: GiResources.ReadFloat(cfg, "probeSpacing", 2f),
            MaxRange: GiResources.ReadFloat(cfg, "maxRange", LightmapUv.DefaultRgbMMax),
            AtlasCount: s?.AtlasCount ?? 0,
            AtlasSize: s?.AtlasSize ?? (int)ReadUInt(cfg, "atlasSize", 256u),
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
    public static LightmapStatus BakeFromWorld(World world, LightmapBakeOverrides? overrides = null)
    {
        overrides ??= new LightmapBakeOverrides();
        var cfg = world.GetResource(LightmapGI);
        var enabled = GiResources.ReadBool(cfg, "enabled", true);
        var mode = cfg.TryGetValue("mode", out var mn) && mn is string ms ? ms : "baked";
        var bakeDirect = overrides.BakeDirect ?? GiResources.ReadBool(cfg, "bakeDirect", false);
        var bounces = overrides.Bounces ?? (int)ReadUInt(cfg, "bounces", 2u);
        var samples = overrides.Samples ?? (int)ReadUInt(cfg, "samples", 32u);
        var texelsPerUnit = overrides.TexelsPerUnit ?? GiResources.ReadFloat(cfg, "texelsPerUnit", 4f);
        var atlasSize = overrides.AtlasSize ?? (int)ReadUInt(cfg, "atlasSize", 256u);
        var intensity = overrides.Intensity ?? GiResources.ReadFloat(cfg, "intensity", 1f);
        var probeSpacing = overrides.ProbeSpacing ?? GiResources.ReadFloat(cfg, "probeSpacing", 2f);
        var maxRange = GiResources.ReadFloat(cfg, "maxRange", LightmapUv.DefaultRgbMMax);
        if (maxRange <= 0f) maxRange = LightmapUv.DefaultRgbMMax;

        if (overrides.BakeDirect is not null || overrides.Bounces is not null || overrides.Samples is not null ||
            overrides.TexelsPerUnit is not null || overrides.AtlasSize is not null ||
            overrides.Intensity is not null || overrides.ProbeSpacing is not null)
        {
            world.InsertResource(
                LightmapGI,
                ("enabled", enabled ? 1u : 0u),
                ("mode", mode),
                ("bakeDirect", bakeDirect ? 1u : 0u),
                ("bounces", (uint)Math.Clamp(bounces, 0, 6)),
                ("samples", (uint)Math.Clamp(samples, 1, 512)),
                ("texelsPerUnit", Math.Clamp(texelsPerUnit, 0.25f, 64f)),
                ("atlasSize", (uint)Math.Clamp(atlasSize, 16, 2048)),
                ("intensity", Math.Clamp(intensity, 0f, 16f)),
                ("probeSpacing", Math.Clamp(probeSpacing, 0.25f, 64f)),
                ("maxRange", Math.Clamp(maxRange, 1f, 64f)));
        }

        var assets = world.GetObjectResource<AssetStore>(CoreResources.Assets);
        var hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        var instances = new List<LightmapBakeInstance>();

        var meshTerms = overrides.IncludeAllStatic
            ? new[] { QueryTerm.Read(MeshRendererComponents.MeshRenderer) }
            : new[] { QueryTerm.Read(MeshRendererComponents.MeshRenderer), QueryTerm.Read(LightmapStatic) };

        world.Query(new QuerySpec(meshTerms)).ForEach((e, row) =>
        {
            var visRec = world.Get(e, VisibilityComponents.InheritedVisibility);
            if (visRec is not null && !VisibilityComponents.Drawn((string)visRec["state"]!, hidden, e)) return;
            var mr = row.Read(MeshRendererComponents.MeshRenderer)!;
            var meshH = (uint)mr["mesh"]!;
            if (meshH == 0u || assets?.GetData(meshH) is not BakedMesh baked) return;
            var ls = world.Get(e, LightmapStatic);
            var mrMat = (uint)mr["material"]!;
            uint[]? ovFrom = null;
            uint[]? ovTo = null;
            if (world.Get(e, MeshRendererComponents.MaterialOverrides) is { } ov)
            {
                ovFrom = ReadUIntArray(ov, "from");
                ovTo = ReadUIntArray(ov, "to");
            }
            var secCount = Math.Max(1, baked.BakedSections.Count);
            var sectionMaterials = new LightmapBakeMaterial[secCount];
            for (var s = 0; s < secCount; s++)
            {
                var fallbackRef = s < baked.BakedSections.Count ? baked.BakedSections[s].Material : null;
                var mh = ResolveSectionMaterialHandle(assets, mrMat, fallbackRef, ovFrom, ovTo);
                sectionMaterials[s] = ReadBakeMaterial(assets, mh);
            }
            instances.Add(new LightmapBakeInstance
            {
                Id = e.Raw,
                Mesh = baked,
                World = VolumeMath.MatrixOf(world, e),
                Albedo = sectionMaterials[0].Albedo,
                Emissive = sectionMaterials[0].Emissive,
                SectionMaterials = sectionMaterials,
                CastShadow = ls is null || GiResources.ReadBool(ls, "castShadow", true),
                ReceiveLightmap = ls is null || GiResources.ReadBool(ls, "receiveLightmap", true),
                Scale = ls is not null ? GiResources.ReadFloat(ls, "scale", 1f) : 1f,
            });
        });

        var dirLights = new List<LightmapDirectionalLight>();
        var pointLights = new List<LightmapPointLight>();
        var spotLights = new List<LightmapSpotLight>();

        world.Query(new QuerySpec([QueryTerm.Read(LightingComponents.DirectionalLight)])).ForEach((e, row) =>
        {
            var vis = world.Get(e, VisibilityComponents.InheritedVisibility);
            if (vis is not null && !VisibilityComponents.Drawn((string)vis["state"]!, hidden, e)) return;
            var dl = row.Read(LightingComponents.DirectionalLight)!;
            var inten = GiResources.ReadFloat(dl, "intensity", 0f);
            if (inten <= 0f) return;
            var col = (float[])dl["color"]!;
            var m = VolumeMath.MatrixOf(world, e);
            dirLights.Add(new LightmapDirectionalLight(
                Normalize3(m[2], m[6], m[10], (0f, 1f, 0f)),
                (col[0] * inten, col[1] * inten, col[2] * inten),
                GiResources.ReadBool(dl, "castShadows", true)));
        });

        world.Query(new QuerySpec([QueryTerm.Read(LightingComponents.PointLight)])).ForEach((e, row) =>
        {
            var vis = world.Get(e, VisibilityComponents.InheritedVisibility);
            if (vis is not null && !VisibilityComponents.Drawn((string)vis["state"]!, hidden, e)) return;
            var pl = row.Read(LightingComponents.PointLight)!;
            var inten = GiResources.ReadFloat(pl, "intensity", 0f);
            var range = GiResources.ReadFloat(pl, "range", 0f);
            if (inten <= 0f || range <= 0f) return;
            var col = (float[])pl["color"]!;
            var m = VolumeMath.MatrixOf(world, e);
            pointLights.Add(new LightmapPointLight((m[3], m[7], m[11]), (col[0] * inten, col[1] * inten, col[2] * inten), range));
        });

        world.Query(new QuerySpec([QueryTerm.Read(LightingComponents.SpotLight)])).ForEach((e, row) =>
        {
            var vis = world.Get(e, VisibilityComponents.InheritedVisibility);
            if (vis is not null && !VisibilityComponents.Drawn((string)vis["state"]!, hidden, e)) return;
            var sl = row.Read(LightingComponents.SpotLight)!;
            var inten = GiResources.ReadFloat(sl, "intensity", 0f);
            var range = GiResources.ReadFloat(sl, "range", 0f);
            if (inten <= 0f || range <= 0f) return;
            var col = (float[])sl["color"]!;
            var inner = MathF.Min(GiResources.ReadFloat(sl, "innerAngle", 0.35f), GiResources.ReadFloat(sl, "outerAngle", 0.55f));
            var outer = MathF.Max(GiResources.ReadFloat(sl, "outerAngle", 0.55f), inner + 1e-4f);
            var m = VolumeMath.MatrixOf(world, e);
            spotLights.Add(new LightmapSpotLight(
                (m[3], m[7], m[11]),
                Normalize3(-m[2], -m[6], -m[10], (0f, -1f, 0f)),
                (col[0] * inten, col[1] * inten, col[2] * inten),
                range,
                MathF.Cos(inner),
                MathF.Cos(outer)));
        });

        var extracted = LightingComponents.ExtractFromWorld(world);
        if (dirLights.Count == 0)
        {
            var sc = extracted.Lighting.SunColor;
            if (sc[0] > 0f || sc[1] > 0f || sc[2] > 0f)
            {
                var sd = extracted.Lighting.SunDirection;
                dirLights.Add(new LightmapDirectionalLight(
                    Normalize3(sd[0], sd[1], sd[2], (0f, 1f, 0f)),
                    (sc[0], sc[1], sc[2]),
                    extracted.CastShadows));
            }
        }

        var importance = new List<LightmapImportanceRegion>();
        world.Query(new QuerySpec([QueryTerm.Read(LightmapImportanceVolume), QueryTerm.Read(VolumeComponents.Volume)])).ForEach((e, row) =>
        {
            var vol = VolumeData.FromRecord(row.Read(VolumeComponents.Volume)!);
            if (!vol.IsEnabled || vol.IsUnbound) return;
            var iv = row.Read(LightmapImportanceVolume)!;
            importance.Add(new LightmapImportanceRegion(
                VolumeMath.VolumeWorldAabb(VolumeMath.MatrixOf(world, e), in vol),
                GiResources.ReadFloat(iv, "texelScale", 1f),
                GiResources.ReadFloat(iv, "probeSpacing", 0f)));
        });

        var sky = extracted.Lighting.Sky;
        var ground = extracted.Lighting.Ground;
        var result = LightmapBaker.Bake(new LightmapBakeInput
        {
            Instances = instances,
            DirectionalLights = dirLights,
            PointLights = pointLights,
            SpotLights = spotLights,
            SkyColor = (sky[0], sky[1], sky[2]),
            GroundColor = (ground[0], ground[1], ground[2]),
            ImportanceVolumes = importance,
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
    private static readonly int GiEnabledAt = LightmapGI.Schema.GetField("enabled").WordOffset;
    private static readonly uint GiEnabledMask = LightmapGI.Schema.GetField("enabled").Field.Mask?[0] ?? 0u;
    private static readonly int GiModeAt = LightmapGI.Schema.GetField("mode").WordOffset;
    private static readonly uint GiModeMask = LightmapGI.Schema.GetField("mode").Field.Mask?[0] ?? 0u;
    private static readonly int GiIntensityAt = LightmapGI.Schema.GetField("intensity").WordOffset;
    private static readonly uint GiIntensityMask = LightmapGI.Schema.GetField("intensity").Field.Mask?[0] ?? 0u;
    private static readonly int LmAtlasAt = BakedLightmap.Schema.GetField("atlas").WordOffset;
    private static readonly uint LmAtlasMask = BakedLightmap.Schema.GetField("atlas").Field.Mask?[0] ?? 0u;
    private static readonly int LmStAt = BakedLightmap.Schema.GetField("st").WordOffset;
    private static readonly uint[] LmStMask = BakedLightmap.Schema.GetField("st").Field.Mask!;
    private static readonly int LmIntensityAt = BakedLightmap.Schema.GetField("intensity").WordOffset;
    private static readonly uint LmIntensityMask = BakedLightmap.Schema.GetField("intensity").Field.Mask?[0] ?? 0u;
    private static readonly int LmFlagsAt = BakedLightmap.Schema.GetField("flags").WordOffset;
    private static readonly uint LmFlagsMask = BakedLightmap.Schema.GetField("flags").Field.Mask?[0] ?? 0u;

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
            var enabled = (cfgWords[GiEnabledAt] ^ GiEnabledMask) != 0u;
            var mode = cfgWords[GiModeAt] ^ GiModeMask;
            var active = enabled && mode != 2u;
            var probes = active ? store.Probes : null;
            var instances = target.Instances;
            var state = PoolStates.GetOrCreateValue(instances);

            if (!active || (store.Atlases.Count == 0 && probes is null))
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
            var globalIntensity = MathF.Max(0f, BitConverter.UInt32BitsToSingle(cfgWords[GiIntensityAt] ^ GiIntensityMask));
            var dirty = false;
            var wroteNonZero = false;

            ctx.Query("renderers").ForEachChunk((chunk, from, to) =>
            {
                var ents = chunk.Entities;
                var hasLm = chunk.TryGetColumn(BakedLightmap, out var lmCol);
                ReadOnlySpan<uint> lmWords = hasLm ? lmCol.Words : default;
                var lmStride = hasLm ? lmCol.StrideWords : 0;

                for (var r = from; r < to; r++)
                {
                    var e = ents[r];
                    var slots = instances.SlotsOf(e.Raw);
                    if (slots is not { } sl) continue;

                    if (hasLm)
                    {
                        var lmBase = r * lmStride;
                        var atlas = lmWords[lmBase + LmAtlasAt] ^ LmAtlasMask;
                        var handle = store.HandleOf((int)atlas);
                        if (handle != 0u)
                        {
                            var st0 = BitConverter.UInt32BitsToSingle(lmWords[lmBase + LmStAt] ^ LmStMask[0]);
                            var st1 = BitConverter.UInt32BitsToSingle(lmWords[lmBase + LmStAt + 1] ^ LmStMask[1]);
                            var st2 = BitConverter.UInt32BitsToSingle(lmWords[lmBase + LmStAt + 2] ^ LmStMask[2]);
                            var st3 = BitConverter.UInt32BitsToSingle(lmWords[lmBase + LmStAt + 3] ^ LmStMask[3]);
                            var lmIntensity = BitConverter.UInt32BitsToSingle(lmWords[lmBase + LmIntensityAt] ^ LmIntensityMask);
                            var lmFlags = lmWords[lmBase + LmFlagsAt] ^ LmFlagsMask;
                            var p = PackLightmapParams(
                                lmIntensity * globalIntensity,
                                hasProbe: false,
                                hybrid: hybrid,
                                bakedDirect: (lmFlags & BakedLightmapFlags.IncludesDirect) != 0u);
                            if (instances.WriteLightmap(sl.First, sl.Count, handle, p, st0, st1, st2, st3))
                                dirty = true;
                            wroteNonZero = true;
                            continue;
                        }
                    }

                    if (probes is not null)
                    {
                        var m = VolumeMath.MatrixOf(world, e);
                        var sample = LightmapBaker.SampleProbeGrid(probes, (m[3], m[7], m[11]));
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
                ["includeAllStatic"] = new JsonObject { ["type"] = "boolean" },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            var ov = new LightmapBakeOverrides
            {
                Bounces = RenderJson.OptInt(args, "bounces"),
                Samples = RenderJson.OptInt(args, "samples"),
                TexelsPerUnit = RenderJson.OptFloat(args, "texelsPerUnit"),
                AtlasSize = RenderJson.OptInt(args, "atlasSize"),
                BakeDirect = RenderJson.OptBool(args, "bakeDirect"),
                Intensity = RenderJson.OptFloat(args, "intensity"),
                ProbeSpacing = RenderJson.OptFloat(args, "probeSpacing"),
                Denoise = RenderJson.OptBool(args, "denoise"),
                IncludeAllStatic = RenderJson.OptBool(args, "includeAllStatic") ?? false,
            };
            return SerializeStats(BakeFromWorld(ctx.App.World, ov));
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
            if (args["position"] is not JsonArray arr || arr.Count != 3 ||
                arr[0] is not JsonValue v0 || !v0.TryGetValue<double>(out var x) || !double.IsFinite(x) ||
                arr[1] is not JsonValue v1 || !v1.TryGetValue<double>(out var y) || !double.IsFinite(y) ||
                arr[2] is not JsonValue v2 || !v2.TryGetValue<double>(out var z) || !double.IsFinite(z))
            {
                throw IcicleError.InvalidParams("position", "must be a 3-number array [x, y, z]");
            }
            var grid = ctx.App.World.GetObjectResource<LightmapRuntimeStore>(RuntimeResource)?.Probes;
            if (grid is null)
            {
                return new JsonObject
                {
                    ["hasProbes"] = false,
                    ["insideBounds"] = false,
                    ["irradiance"] = RenderJson.Floats([0f, 0f, 0f]),
                };
            }
            var s = LightmapBaker.SampleProbeGrid(grid, ((float)x, (float)y, (float)z));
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
            BakeMethod,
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

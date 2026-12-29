using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Fog;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Extract;

/// <summary>
/// What shines in the Scene. <see cref="Lights"/> starts with the sun, the first Directional Light or else the Scene's base
/// <see cref="Extract.Lighting"/>; the other lights follow by Entity.
/// </summary>
/// <param name="FromScene">A light or sky Entity set this, not only the base Lighting.</param>
public sealed record SceneIllumination(Lighting Lighting, bool FromScene, SkySettings? Sky, IReadOnlyList<SceneLight> Lights);

/// <summary>Light, sky, and post-processing ECS components plus deterministic extraction with <see cref="VolumeMath"/> blending.</summary>
public static class LightingComponents
{
    public const int MaxDynamicLights = 256;
    public const uint KindDirectional = 0u;
    public const uint KindPoint = 1u;
    public const uint KindSpot = 2u;

    [ThreadStatic]
    private static byte[]? t_lightScratch;

    public static ComponentDefinition DirectionalLight { get; } = ComponentDefinition.Define(
        "icicle.DirectionalLight",
        ComponentSchema.Create(
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("intensity", FieldSchema.F32.Default(3f).Bounds(0, 1000).Animatable()),
            ("castShadows", FieldSchema.U32.Default(1u).Bounds(0, 1)),
            ("shadowDistance", FieldSchema.F32.Default(100f).Unit("m").Bounds(1, 1000)),
            ("shadowCascades", FieldSchema.U32.Default((uint)SunCascades.Most).Bounds(1, SunCascades.Most)),
            ("virtualShadows", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("sourceAngle", FieldSchema.F32.Default(0.0093f).Unit("rad").Bounds(0, 0.5).Animatable())),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition PointLight { get; } = ComponentDefinition.Define(
        "icicle.PointLight",
        ComponentSchema.Create(
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("intensity", FieldSchema.F32.Default(10f).Bounds(0, 10000).Animatable()),
            ("range", FieldSchema.F32.Default(10f).Bounds(0.01, 1000).Animatable()),
            ("castShadows", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("shadowBias", FieldSchema.F32.Default(0.002f).Bounds(0, 0.1)),
            ("sourceRadius", FieldSchema.F32.Default(0f).Unit("m").Bounds(0, 10).Animatable())),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition SpotLight { get; } = ComponentDefinition.Define(
        "icicle.SpotLight",
        ComponentSchema.Create(
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("intensity", FieldSchema.F32.Default(20f).Bounds(0, 10000).Animatable()),
            ("range", FieldSchema.F32.Default(15f).Bounds(0.01, 1000).Animatable()),
            ("innerAngle", FieldSchema.F32.Default(0.35f).Bounds(0, 1.55).Animatable()),
            ("outerAngle", FieldSchema.F32.Default(0.55f).Bounds(0.01, 1.56).Animatable()),
            ("castShadows", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("shadowBias", FieldSchema.F32.Default(0.002f).Bounds(0, 0.1)),
            ("sourceRadius", FieldSchema.F32.Default(0f).Unit("m").Bounds(0, 10).Animatable())),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition SkyEnvironment { get; } = ComponentDefinition.Define(
        "icicle.SkyEnvironment",
        ComponentSchema.Create(
            ("mode", FieldSchema.EnumOf("procedural", "gradient", "solid", "hdri")),
            ("zenithColor", FieldSchema.Vec3f.Color().Default(new[] { 0.16f, 0.34f, 0.72f }).Animatable()),
            ("horizonColor", FieldSchema.Vec3f.Color().Default(new[] { 0.62f, 0.76f, 0.92f }).Animatable()),
            ("groundColor", FieldSchema.Vec3f.Color().Default(new[] { 0.14f, 0.12f, 0.10f }).Animatable()),
            ("sunDiscSize", FieldSchema.F32.Default(0.02f).Bounds(0, 0.5).Animatable()),
            ("sunDiscIntensity", FieldSchema.F32.Default(20f).Bounds(0, 200).Animatable()),
            ("ambientIntensity", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable()),
            ("envMap", FieldSchema.AssetRef("icicle.envMap")),
            ("envRotation", FieldSchema.F32.Default(0f).Bounds(-6.2831855, 6.2831855).Animatable())),
        requires: [VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition PostProcess { get; } = ComponentDefinition.Define(
        "icicle.PostProcess",
        ComponentSchema.Create(
            ("tonemap", FieldSchema.EnumOf("pbrNeutral", "aces", "agx", "reinhard", "none")),
            ("exposure", FieldSchema.F32.Default(0f).Bounds(-10, 10).Animatable()),
            ("bloomEnabled", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("bloomThreshold", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable()),
            ("bloomIntensity", FieldSchema.F32.Default(0.35f).Bounds(0, 4).Animatable()),
            ("bloomKnee", FieldSchema.F32.Default(0.5f).Bounds(0, 1)),
            ("fogMode", FieldSchema.EnumOf("none", "linear", "exp2", "height")),
            ("fogColor", FieldSchema.Vec3f.Color().Default(new[] { 0.62f, 0.74f, 0.88f }).Animatable()),
            ("fogStart", FieldSchema.F32.Default(20f).Bounds(0, 5000)),
            ("fogEnd", FieldSchema.F32.Default(120f).Bounds(0.1, 10000)),
            ("fogDensity", FieldSchema.F32.Default(0.015f).Bounds(0, 1)),
            ("fogHeight", FieldSchema.F32.Default(0f).Bounds(-10000, 10000).Animatable()),
            ("fogHeightFalloff", FieldSchema.F32.Default(0.2f).Bounds(0, 10)),
            ("fogMaxOpacity", FieldSchema.F32.Default(1f).Bounds(0, 1).Animatable()),
            ("fogScattering", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable()),
            ("fogAnisotropy", FieldSchema.F32.Default(0.2f).Bounds(-0.9, 0.9)),
            ("volumetricFog", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("volumetricFogDistance", FieldSchema.F32.Default(64f).Bounds(1, 1000)),
            ("gradeTemperature", FieldSchema.F32.Default(0f).Bounds(-100, 100).Animatable()),
            ("gradeTint", FieldSchema.F32.Default(0f).Bounds(-100, 100).Animatable()),
            ("gradeContrast", FieldSchema.F32.Default(1f).Bounds(0, 4).Animatable()),
            ("gradeSaturation", FieldSchema.F32.Default(1f).Bounds(0, 4).Animatable()),
            ("gradeShadows", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("gradeMidtones", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("gradeHighlights", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("gradeLut", FieldSchema.AssetRef("icicle.colorLut")),
            ("gradeLutIntensity", FieldSchema.F32.Default(1f).Bounds(0, 1).Animatable()),
            ("vignetteIntensity", FieldSchema.F32.Default(0f).Bounds(0, 1).Animatable()),
            ("vignetteSmoothness", FieldSchema.F32.Default(0.5f).Bounds(0.01, 1)),
            ("autoExposure", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("autoExposureMinEv", FieldSchema.F32.Default(-4f).Bounds(-12, 12).Animatable()),
            ("autoExposureMaxEv", FieldSchema.F32.Default(6f).Bounds(-12, 16).Animatable()),
            ("autoExposureSpeedUp", FieldSchema.F32.Default(3f).Bounds(0.01, 20).Animatable()),
            ("autoExposureSpeedDown", FieldSchema.F32.Default(1.5f).Bounds(0.01, 20).Animatable()),
            ("aoEnabled", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("aoRadius", FieldSchema.F32.Default(0.75f).Bounds(0.05, 10).Animatable()),
            ("aoIntensity", FieldSchema.F32.Default(1f).Bounds(0, 4).Animatable()),
            ("aoPower", FieldSchema.F32.Default(1.5f).Bounds(0.25, 8).Animatable()),
            ("ssilEnabled", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("ssilIntensity", FieldSchema.F32.Default(1f).Bounds(0, 8).Animatable()),
            ("ssilRadius", FieldSchema.F32.Default(3f).Bounds(0.05, 50).Animatable()),
            ("ssrEnabled", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("ssrIntensity", FieldSchema.F32.Default(1f).Bounds(0, 1).Animatable()),
            ("ssrMaxRoughness", FieldSchema.F32.Default(0.6f).Bounds(0, 1).Animatable()),
            ("ssrThickness", FieldSchema.F32.Default(0.25f).Bounds(0.001, 10)),
            ("dofEnabled", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("dofFocusDistance", FieldSchema.F32.Default(10f).Bounds(0.01, 100000).Animatable()),
            ("dofAperture", FieldSchema.F32.Default(2.8f).Bounds(0.5, 64).Animatable()),
            ("dofBlurScale", FieldSchema.F32.Default(1f).Bounds(0, 16).Animatable()),
            ("motionBlurEnabled", FieldSchema.U32.Default(0u).Bounds(0, 1)),
            ("motionBlurShutter", FieldSchema.F32.Default(1f / 120f).Bounds(0, 0.1).Animatable())),
        requires: [VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition ReflectionProbe { get; } = ComponentDefinition.Define(
        "icicle.ReflectionProbe",
        ComponentSchema.Create(
            ("envMap", FieldSchema.AssetRef("icicle.envMap")),
            ("halfExtents", FieldSchema.Vec3f.Default(new[] { 5f, 5f, 5f })),
            ("blendDistance", FieldSchema.F32.Default(1f).Bounds(0, 100)),
            ("boxProjection", FieldSchema.U32.Default(1u).Bounds(0, 1)),
            ("intensity", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable()),
            ("priority", FieldSchema.I32.Default(0)),
            ("captureOffset", FieldSchema.Vec3f.Default(new[] { 0f, 0f, 0f }))),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition FogVolume { get; } = ComponentDefinition.Define(
        "icicle.FogVolume",
        ComponentSchema.Create(
            ("density", FieldSchema.F32.Default(0.1f).Bounds(-10, 10).Animatable()),
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable())),
        requires: [VolumeComponents.Volume, VisibilityComponents.InheritedVisibility]);

    private static readonly QuerySpec DirectionalLightQuerySpec = new(
    [
        QueryTerm.Read(DirectionalLight),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly QuerySpec PointLightQuerySpec = new(
    [
        QueryTerm.Read(PointLight),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly QuerySpec SpotLightQuerySpec = new(
    [
        QueryTerm.Read(SpotLight),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly QuerySpec ReflectionProbeQuerySpec = new(
    [
        QueryTerm.Read(ReflectionProbe),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.UnmaskedOffset("matrix");

    private static readonly ColumnField<Vector3> DirColor = DirectionalLight.Schema.Column<Vector3>("color");
    private static readonly ColumnField<float> DirIntensity = DirectionalLight.Schema.Column<float>("intensity");
    private static readonly ColumnField<uint> DirCastShadows = DirectionalLight.Schema.Column<uint>("castShadows");
    private static readonly ColumnField<float> DirShadowDistance = DirectionalLight.Schema.Column<float>("shadowDistance");
    private static readonly ColumnField<uint> DirShadowCascades = DirectionalLight.Schema.Column<uint>("shadowCascades");
    private static readonly ColumnField<uint> DirVirtualShadows = DirectionalLight.Schema.Column<uint>("virtualShadows");
    private static readonly ColumnField<float> DirSourceAngle = DirectionalLight.Schema.Column<float>("sourceAngle");

    private static readonly ColumnField<Vector3> PointColor = PointLight.Schema.Column<Vector3>("color");
    private static readonly ColumnField<float> PointIntensity = PointLight.Schema.Column<float>("intensity");
    private static readonly ColumnField<float> PointRange = PointLight.Schema.Column<float>("range");
    private static readonly ColumnField<uint> PointCastShadows = PointLight.Schema.Column<uint>("castShadows");
    private static readonly ColumnField<float> PointShadowBias = PointLight.Schema.Column<float>("shadowBias");
    private static readonly ColumnField<float> PointSourceRadius = PointLight.Schema.Column<float>("sourceRadius");

    private static readonly ColumnField<Vector3> SpotColor = SpotLight.Schema.Column<Vector3>("color");
    private static readonly ColumnField<float> SpotIntensity = SpotLight.Schema.Column<float>("intensity");
    private static readonly ColumnField<float> SpotRange = SpotLight.Schema.Column<float>("range");
    private static readonly ColumnField<float> SpotInner = SpotLight.Schema.Column<float>("innerAngle");
    private static readonly ColumnField<float> SpotOuter = SpotLight.Schema.Column<float>("outerAngle");
    private static readonly ColumnField<uint> SpotCastShadows = SpotLight.Schema.Column<uint>("castShadows");
    private static readonly ColumnField<float> SpotShadowBias = SpotLight.Schema.Column<float>("shadowBias");
    private static readonly ColumnField<float> SpotSourceRadius = SpotLight.Schema.Column<float>("sourceRadius");

    private static readonly ColumnField<uint> ProbeEnvMap = ReflectionProbe.Schema.Column<uint>("envMap");
    private static readonly ColumnField<Vector3> ProbeHalfExtents = ReflectionProbe.Schema.Column<Vector3>("halfExtents");
    private static readonly ColumnField<float> ProbeBlendDistance = ReflectionProbe.Schema.Column<float>("blendDistance");
    private static readonly ColumnField<uint> ProbeBoxProjection = ReflectionProbe.Schema.Column<uint>("boxProjection");
    private static readonly ColumnField<float> ProbeIntensity = ReflectionProbe.Schema.Column<float>("intensity");
    private static readonly ColumnField<int> ProbePriority = ReflectionProbe.Schema.Column<int>("priority");
    private static readonly ColumnField<Vector3> ProbeCaptureOffset = ReflectionProbe.Schema.Column<Vector3>("captureOffset");

    /// <summary>
    /// Settings a Scene gives once for everything, by the lowest Entity that has them and is no Volume, with those of the Volumes
    /// blended over them.
    /// </summary>
    private sealed class SceneSettings<T>(ComponentDefinition component, Func<T, T, float, T> blend)
        where T : SettingsRow, new()
    {
        private static readonly QueryTerm Visibility = QueryTerm.Read(VisibilityComponents.InheritedVisibility);
        private readonly QuerySpec _all = new([QueryTerm.Read(component), Visibility]);
        private readonly QuerySpec _volumes = new(
            [QueryTerm.Read(component), Visibility, QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform)]);

        public T? Read(World world, RenderHiddenState? hidden, Func<Vector3>? viewpoint)
        {
            bool ReadRow(Chunk chunk, int row, out T settings)
            {
                chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visibility);
                chunk.TryGetColumn(component, out var column);
                var drawn = VisibilityComponents.Drawn(visibility, row, hidden, chunk.Entities[row]);
                settings = drawn ? SettingsRow.Read<T>(column, row) : null!;
                return drawn;
            }

            var lowest = ulong.MaxValue;
            T? everywhere = null;
            var anyVolume = false;
            world.Query(_all).ForEachChunk((chunk, from, to) =>
            {
                if (chunk.Archetype.Has(VolumeComponents.Volume))
                {
                    anyVolume = true;
                    return;
                }
                for (var row = from; row < to; row++)
                {
                    if (chunk.Entities[row].Raw >= lowest || !ReadRow(chunk, row, out var settings)) continue;
                    lowest = chunk.Entities[row].Raw;
                    everywhere = settings;
                }
            });
            if (!anyVolume) return everywhere;
            var volumes = VolumeMath.Collect<T>(world.Query(_volumes), ReadRow, now: viewpoint is null);
            return volumes.Count == 0
                ? everywhere
                : VolumeMath.Blend(volumes, viewpoint?.Invoke(), everywhere, (under, over, weight) => (float)weight >= 1f ? over : blend(under ?? new T(), over, (float)weight));
        }
    }

    private static readonly SceneSettings<SkySettings> SceneSky = new(SkyEnvironment, static (under, over, weight) =>
        SettingsRow.Blend(under, over, weight) with
        {
            // The short way round.
            EnvRotation = under.EnvRotation + MathF.IEEERemainder(over.EnvRotation - under.EnvRotation, MathF.Tau) * weight,
        });

    private static readonly SceneSettings<PostProcessSettings> ScenePostProcess = new(PostProcess, static (under, over, weight) =>
    {
        var blended = SettingsRow.Blend(under, over, weight);
        if (under.GradeLut == over.GradeLut) return blended;
        // Without a LUT is the same as with any at no intensity. shortcut: two LUTs change over at half the weight, sample both to fade.
        if (under.GradeLut == 0u) return blended with { GradeLut = over.GradeLut, GradeLutIntensity = over.GradeLutIntensity * weight };
        if (over.GradeLut == 0u) return blended with { GradeLut = under.GradeLut, GradeLutIntensity = under.GradeLutIntensity * (1f - weight) };
        return blended;
    });

    /// <summary>What the Dev Console lays over the post-processing, the sky and the sun, for drawing only.</summary>
    internal static ConsoleOverrides ConsolePost { get; } = new(
        PostProcess.Schema, static field => $"render.{field}", static world => SettingsRow.WordsOf(ScenePostProcess.Read(world, HiddenIn(world), () => ResolveSamplePosition(world, HiddenIn(world)))));

    internal static ConsoleOverrides ConsoleSky { get; } = new(
        SkyEnvironment.Schema, static field => $"render.sky.{field}", static world => SettingsRow.WordsOf(SceneSky.Read(world, HiddenIn(world), () => ResolveSamplePosition(world, HiddenIn(world)))));

    internal static ConsoleOverrides ConsoleSun { get; } = new(
        DirectionalLight.Schema, static field => $"render.sun.{field}", static world => FindSun(world)?.Words);

    private static RenderHiddenState? HiddenIn(World world) => world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);

    // The drawn directional light of the lowest Entity.
    private static (ulong Entity, uint[] Words)? FindSun(World world)
    {
        var hidden = HiddenIn(world);
        (ulong Entity, uint[] Words)? sun = null;
        world.Query(DirectionalLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            chunk.TryGetColumn(DirectionalLight, out var lights);
            chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visibility);
            for (var row = from; row < to; row++)
            {
                var entity = chunk.Entities[row];
                if (entity.Raw >= (sun?.Entity ?? ulong.MaxValue) || !VisibilityComponents.Drawn(visibility, row, hidden, entity)) continue;
                sun = (entity.Raw, lights.Words.Slice(row * lights.StrideWords, lights.StrideWords).ToArray());
            }
        });
        return sun;
    }

    private static SceneLight Directional(ReadOnlySpan<uint> words, int row, Vector3 toward, ulong entity) => SceneLight.Directional(
        toward,
        DirColor.Read(words, row) * DirIntensity.Read(words, row),
        DirCastShadows.Read(words, row) != 0u,
        new SunShadowSettings
        {
            Distance = DirShadowDistance.Read(words, row),
            Cascades = (int)DirShadowCascades.Read(words, row),
            SourceAngle = DirSourceAngle.Read(words, row),
            Virtual = DirVirtualShadows.Read(words, row) != 0u,
        },
        entity);

    /// <summary>
    /// Reads what shines in the Scene, the same for drawing and for the lightmap bake. Sky Volumes blend over the base sky by
    /// <c>(priority, entity)</c>, as seen from <paramref name="viewpoint"/>. The bake has none: then only the Volumes without limits
    /// count, so the answer does not depend on a camera, and everything is where its Transforms put it now, not at the last Step.
    /// </summary>
    public static SceneIllumination ReadIllumination(World world, Func<Vector3>? viewpoint)
    {
        var fallback = world.FindObjectResource<Lighting>(SceneLightingResources.SceneLighting) ?? Lighting.Default;
        var hidden = world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        ReadOnlySpan<float> Placed(Entity entity, ReadOnlySpan<float> propagated) =>
            TransformMath.CurrentGlobalMatrix(world, entity, viewpoint is null ? default : propagated);

        var lights = new List<SceneLight>();
        world.Query(DirectionalLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(DirectionalLight, out var dlCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var entities = chunk.Entities;

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visCol, row, hidden, e))
                    continue;
                var m = Placed(e, gtFloats.Slice(row * gtStride + GtMatrixOff, 12));
                lights.Add(Directional(dlCol.Words, row * dlCol.StrideWords, new Vector3(m[2], m[6], m[10]), e.Raw));
            }
        });
        world.Query(PointLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(PointLight, out var plCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var entities = chunk.Entities;

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visCol, row, hidden, e))
                    continue;
                var intensity = plCol.Get(PointIntensity, row);
                var range = plCol.Get(PointRange, row);
                if (intensity <= 0f || range <= 0f) continue;
                var m = Placed(e, gtFloats.Slice(row * gtStride + GtMatrixOff, 12));
                lights.Add(SceneLight.Point(
                    new Vector3(m[3], m[7], m[11]),
                    plCol.Get(PointColor, row) * intensity,
                    range,
                    plCol.Get(PointCastShadows, row) != 0u,
                    plCol.Get(PointShadowBias, row),
                    e.Raw,
                    plCol.Get(PointSourceRadius, row)));
            }
        });
        world.Query(SpotLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(SpotLight, out var slCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var entities = chunk.Entities;

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visCol, row, hidden, e))
                    continue;
                var intensity = slCol.Get(SpotIntensity, row);
                var range = slCol.Get(SpotRange, row);
                if (intensity <= 0f || range <= 0f) continue;
                var m = Placed(e, gtFloats.Slice(row * gtStride + GtMatrixOff, 12));
                lights.Add(SceneLight.Spot(
                    new Vector3(m[3], m[7], m[11]),
                    new Vector3(-m[2], -m[6], -m[10]),
                    slCol.Get(SpotColor, row) * intensity,
                    range,
                    slCol.Get(SpotInner, row),
                    slCol.Get(SpotOuter, row),
                    slCol.Get(SpotCastShadows, row) != 0u,
                    slCol.Get(SpotShadowBias, row),
                    e.Raw,
                    slCol.Get(SpotSourceRadius, row)));
            }
        });

        lights.Sort(static (a, b) => a.Entity.CompareTo(b.Entity));
        var sunAt = lights.FindIndex(static l => l.Kind == KindDirectional);
        var sun = sunAt >= 0
            ? lights[sunAt]
            : SceneLight.Directional(new Vector3(fallback.SunDirection), new Vector3(fallback.SunColor));
        if (sunAt >= 0) lights.RemoveAt(sunAt);
        // A bake is of the Scene alone.
        var console = viewpoint is null ? null : world.FindObjectResource<ConsoleValues>(ConsoleValues.Resource);
        if (sunAt >= 0 && console is not null && ConsoleSun.Any(console))
            sun = Directional(ConsoleSun.Over(console, FindSun(world)!.Value.Words), 0, sun.Direction, sun.Entity);
        lights.Insert(0, sun);

        var sky = SceneSky.Read(world, hidden, viewpoint);
        if (viewpoint is not null) sky = SettingsRow.Overridden(sky, ConsoleSky, world);
        var skyAmbient = fallback.Sky;
        var groundAmbient = fallback.Ground;
        if (sky is not null)
        {
            if (sky.Mode == SkyMode.Hdri && sky.EnvMap != 0u)
            {
                if (world.FindObjectResource<AssetStore>(CoreResources.Assets)?.GetData(sky.EnvMap) is BakedEnvMap bakedEnv)
                    sky = sky with { ResolvedEnvMap = bakedEnv };
            }
            var a = sky.AmbientIntensity;
            if (sky.Mode == SkyMode.Hdri && sky.ResolvedEnvMap is { } env)
            {
                skyAmbient = Rgb(env.SkyAmbient * a);
                groundAmbient = Rgb(env.GroundAmbient * a);
            }
            else
            {
                skyAmbient = Rgb((sky.ZenithColor * 0.5f + sky.HorizonColor * 0.5f) * a);
                groundAmbient = Rgb(sky.GroundColor * a);
            }
        }

        return new SceneIllumination(
            new Lighting(
                sunAt >= 0 ? [sun.Direction.X, sun.Direction.Y, sun.Direction.Z] : fallback.SunDirection,
                sunAt >= 0 ? [sun.Color.X, sun.Color.Y, sun.Color.Z] : fallback.SunColor,
                skyAmbient,
                groundAmbient),
            sunAt >= 0 || sky is not null,
            sky,
            lights);
    }

    /// <summary>Extracts what drawing needs each frame: the lights packed for the GPU, sky, post-processing (<c>icicle.Volume</c>s blend at the camera), shadow casters and probes.</summary>
    public static ExtractedLightingData ExtractFromWorld(
        World world,
        ExtractedLightingData? previous = null,
        Vector3? cameraPosition = null)
    {
        var hidden = world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        Vector3? cachedPos = cameraPosition;
        Vector3 SamplePos() => cachedPos ??= ResolveSamplePosition(world, hidden);

        // 1. PostProcess + Volume blending
        var post = SettingsRow.Overridden(ScenePostProcess.Read(world, hidden, SamplePos), ConsolePost, world);
        if (post is { GradeLut: not 0u } && world.FindObjectResource<AssetStore>(CoreResources.Assets)?.GetData(post.GradeLut) is ColorLut lut)
            post = post with { ResolvedLut = lut };

        // 2. Lights and sky
        var illumination = ReadIllumination(world, SamplePos);
        var sun = illumination.Lights[0];
        var count = Math.Min(illumination.Lights.Count - 1, MaxDynamicLights);
        byte[] lightBuf;
        List<LocalShadowCaster>? castersList = null;
        if (count == 0)
        {
            lightBuf = SceneLightingResources.EmptyLightsBuffer;
        }
        else
        {
            var byteLen = 16 + count * SceneLight.RecordBytes;
            var scratch = t_lightScratch;
            if (scratch is null || scratch.Length < byteLen)
                t_lightScratch = scratch = new byte[Math.Max(byteLen, 16 + 16 * SceneLight.RecordBytes)];
            var span = scratch.AsSpan(0, byteLen);
            span.Clear();
            MemoryMarshal.Cast<byte, uint>(span[..16])[0] = (uint)count;
            List<LocalShadowAtlas.Request>? shadowRequests = null;
            for (var i = 0; i < count; i++)
            {
                var l = illumination.Lights[i + 1];
                if (l.CastShadows && l.Kind != KindDirectional)
                {
                    (shadowRequests ??= []).Add(new LocalShadowAtlas.Request(
                        i, new LocalShadowLight(l.Kind, l.Position, l.Direction, l.Range, l.OuterAngle, l.ShadowBias, l.SourceRadius)));
                }
            }
            Span<uint> shadowSlots = stackalloc uint[count];
            if (shadowRequests is not null)
                castersList = LocalShadowAtlas.Allocate(CollectionsMarshal.AsSpan(shadowRequests), shadowSlots);
            for (var i = 0; i < count; i++)
            {
                var l = illumination.Lights[i + 1];
                l.Pack(span.Slice(16 + i * SceneLight.RecordBytes, SceneLight.RecordBytes), shadowSlots[i]);
            }
            lightBuf = previous is not null && span.SequenceEqual(previous.Lights)
                ? previous.Lights
                : span.ToArray();
        }

        IReadOnlyList<LocalShadowCaster> localCasters;
        if (castersList is null || castersList.Count == 0)
        {
            localCasters = [];
        }
        else if (previous is not null && SameCasters(previous.LocalShadowCasters, castersList))
        {
            localCasters = previous.LocalShadowCasters;
        }
        else
        {
            localCasters = castersList.ToArray();
        }

        // 3. Local reflection probes sorted by (priority DESC, smallest volume ASC, entity ASC)
        var probesList = ExtractReflectionProbes(world, hidden);
        IReadOnlyList<ExtractedReflectionProbe> reflectionProbes;
        if (probesList.Count == 0)
        {
            reflectionProbes = [];
        }
        else if (previous is not null && SameProbes(previous.ReflectionProbes, probesList))
        {
            reflectionProbes = previous.ReflectionProbes;
        }
        else
        {
            reflectionProbes = probesList.ToArray();
        }

        var (fogVolumes, fogVolumesNotShown) = FogVolumes.Extract(world, hidden, previous?.FogVolumes);

        return new ExtractedLightingData
        {
            Lighting = illumination.Lighting,
            OverridesLighting = illumination.FromScene,
            Lights = lightBuf,
            LightCount = count,
            LightsNotDrawn = illumination.Lights.Count - 1 - count,
            CastShadows = sun.CastShadows,
            SunShadow = sun.SunShadow,
            Sky = illumination.Sky,
            PostProcess = post,
            LocalShadowCasters = localCasters,
            ReflectionProbes = reflectionProbes,
            FogVolumes = fogVolumes,
            FogVolumesNotShown = fogVolumesNotShown,
        };
    }

    /// <summary>Extracts visible local <c>icicle.ReflectionProbe</c> entities sorted deterministically by <c>(priority DESC, volume ASC, entity ASC)</c>.</summary>
    public static List<ExtractedReflectionProbe> ExtractReflectionProbes(World world, RenderHiddenState? hidden = null)
    {
        hidden ??= world.FindObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden);
        var assets = world.FindObjectResource<AssetStore>(CoreResources.Assets);
        world.FindObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)?.PruneDead(world);

        var probes = new List<ExtractedReflectionProbe>();
        world.Query(ReflectionProbeQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(ReflectionProbe, out var rpCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var entities = chunk.Entities;

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visCol, row, hidden, e))
                    continue;

                var m = TransformMath.CurrentGlobalMatrix(world, e, gtFloats.Slice(row * gtStride + GtMatrixOff, 12));

                var colX = new Vector3(m[0], m[4], m[8]);
                var colY = new Vector3(m[1], m[5], m[9]);
                var colZ = new Vector3(m[2], m[6], m[10]);
                var sx = colX.Length();
                var sy = colY.Length();
                var sz = colZ.Length();
                var axisX = sx > 1e-6f ? colX / sx : Vector3.UnitX;
                var axisY = sy > 1e-6f ? colY / sy : Vector3.UnitY;
                var axisZ = sz > 1e-6f ? colZ / sz : Vector3.UnitZ;
                var scaleX = sx > 1e-6f ? sx : 1f;
                var scaleY = sy > 1e-6f ? sy : 1f;
                var scaleZ = sz > 1e-6f ? sz : 1f;

                var rawExt = rpCol.Get(ProbeHalfExtents, row);
                var halfExtents = new Vector3(
                    MathF.Max(1e-4f, MathF.Abs(rawExt.X) * scaleX),
                    MathF.Max(1e-4f, MathF.Abs(rawExt.Y) * scaleY),
                    MathF.Max(1e-4f, MathF.Abs(rawExt.Z) * scaleZ));
                var captureOffset = rpCol.Get(ProbeCaptureOffset, row) * new Vector3(scaleX, scaleY, scaleZ);

                var envHandle = rpCol.Get(ProbeEnvMap, row);
                BakedEnvMap? envAsset = null;
                if (envHandle != 0u && assets?.GetData(envHandle) is BakedEnvMap bakedEnv)
                    envAsset = bakedEnv;

                probes.Add(new ExtractedReflectionProbe(
                    e.Raw,
                    new Vector3(m[3], m[7], m[11]),
                    axisX,
                    axisY,
                    axisZ,
                    halfExtents,
                    MathF.Max(0f, rpCol.Get(ProbeBlendDistance, row)),
                    rpCol.Get(ProbeBoxProjection, row) != 0u,
                    MathF.Max(0f, rpCol.Get(ProbeIntensity, row)),
                    rpCol.Get(ProbePriority, row),
                    captureOffset,
                    envHandle,
                    envAsset));
            }
        });

        probes.Sort(static (a, b) =>
        {
            var c = b.Priority.CompareTo(a.Priority);
            if (c != 0) return c;
            c = a.Volume.CompareTo(b.Volume);
            if (c != 0) return c;
            return a.Entity.CompareTo(b.Entity);
        });
        return probes;
    }

    internal static bool SameProbes(IReadOnlyList<ExtractedReflectionProbe> a, IReadOnlyList<ExtractedReflectionProbe> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            var pa = a[i];
            var pb = b[i];
            if (!ReferenceEquals(pa.AssetEnvMap, pb.AssetEnvMap)) return false;
            if (pa with { AssetEnvMap = pb.AssetEnvMap } != pb) return false;
        }
        return true;
    }

    internal static bool SameCasters(IReadOnlyList<LocalShadowCaster> a, IReadOnlyList<LocalShadowCaster> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static float[] Rgb(Vector3 color) => [color.X, color.Y, color.Z];

    private static Vector3 ResolveSamplePosition(World world, RenderHiddenState? hidden)
    {
        if (world.FindObjectResource<RenderViews>(RenderViews.Resource) is { Views.Count: > 0 } rv)
        {
            var view = rv.Views.FirstOrDefault(v => v.Window == "main") ?? rv.Views[0];
            if (view.Transform.Length >= 12)
                return new Vector3(view.Transform[3], view.Transform[7], view.Transform[11]);
        }

        var bestEntity = ulong.MaxValue;
        var bestPos = Vector3.Zero;
        foreach (var arch in world.Archetypes)
        {
            if (!arch.Has(CameraComponents.Camera)) continue;
            foreach (var chunk in arch.Chunks)
            {
                foreach (var e in chunk.Entities)
                {
                    var vis = world.Get(e, VisibilityComponents.InheritedVisibility);
                    if (vis is not null && !VisibilityComponents.Drawn((string)vis["state"]!, hidden, e)) continue;
                    if (e.Raw < bestEntity)
                    {
                        bestEntity = e.Raw;
                        var m = TransformMath.CurrentGlobalMatrix(world, e);
                        bestPos = new Vector3(m[3], m[7], m[11]);
                    }
                }
            }
        }
        return bestPos;
    }
}

public static class LightingPlugin
{
    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.lighting.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.views.extract"],
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World(), ["log"] = SystemParam.Log() },
        run: static ctx =>
        {
            var prev = ctx.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting);
            var next = LightingComponents.ExtractFromWorld(ctx.World, prev);
            if (next.LightsNotDrawn > 0 && prev is not { LightsNotDrawn: > 0 })
            {
                ctx.Logger.Warn(
                    $"{next.LightsNotDrawn} of {next.LightCount + next.LightsNotDrawn} lights are not drawn: " +
                    $"a Scene draws at most {LightingComponents.MaxDynamicLights}, the first ones by Entity.");
            }
            if (next.FogVolumesNotShown > 0 && prev is not { FogVolumesNotShown: > 0 })
            {
                ctx.Logger.Warn(
                    $"{next.FogVolumesNotShown} fog volumes are not shown: " +
                    $"a Scene shows at most {FogVolumes.Most}, the ones of the highest priority.");
            }
            // Inserting moves World.Revision, so an unchanged scene must not write it again.
            if (prev is null || !SameContent(prev, next))
                ctx.World.InsertObjectResource(SceneLightingResources.ExtractedLighting, next);
        });

    private static bool Same(float[] a, float[] b) => a.AsSpan().SequenceEqual(b);

    // Records compare arrays and lists by reference, so those are compared by value here.
    private static bool SameContent(ExtractedLightingData a, ExtractedLightingData b) =>
        Same(a.Lighting.SunDirection, b.Lighting.SunDirection) &&
        Same(a.Lighting.SunColor, b.Lighting.SunColor) &&
        Same(a.Lighting.Sky, b.Lighting.Sky) &&
        Same(a.Lighting.Ground, b.Lighting.Ground) &&
        a.Lights.AsSpan().SequenceEqual(b.Lights) &&
        LightingComponents.SameCasters(a.LocalShadowCasters, b.LocalShadowCasters) &&
        LightingComponents.SameProbes(a.ReflectionProbes, b.ReflectionProbes) &&
        a.FogVolumes.AsSpan().SequenceEqual(b.FogVolumes) &&
        a with { Lighting = b.Lighting, Lights = b.Lights, FogVolumes = b.FogVolumes, LocalShadowCasters = b.LocalShadowCasters, ReflectionProbes = b.ReflectionProbes } == b;

    public static InspectionMethodDefinition BakeReflectionProbesMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.bake_reflection_probes",
        "Captures 6 HDR cubemap faces for local icicle.ReflectionProbe entities (or a single entity) and prefilters them into GPU TexturePages.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entity"] = ValueCodec.EntityRefSchema,
                ["faceSize"] = new JsonObject { ["type"] = "integer", ["minimum"] = 16, ["maximum"] = 1024, ["default"] = ReflectionProbeBaker.DefaultFaceSize },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (p, ctx) =>
        {
            var (bakedCount, usedSize, entities) = await ReflectionProbeBaker
                .BakeAsync(ctx, p.EntityOrNull(ctx.App.World, "entity")?.Raw, p.Integer("faceSize"))
                .ConfigureAwait(false);
            var arr = new JsonArray();
            foreach (var e in entities) arr.Add((JsonNode?)JsonValue.Create((long)e));
            return new JsonObject
            {
                ["bakedCount"] = bakedCount,
                ["faceSize"] = usedSize,
                ["entities"] = arr,
            };
        });

    public static InspectionMethodDefinition ClearReflectionProbesMethod { get; } = InspectionMethodDefinition.DefineSync(
        "render.clear_reflection_probes",
        "Clears scene-baked local reflection probe maps (all or a single entity) and releases their GPU page slots.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entity"] = ValueCodec.EntityRefSchema,
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (p, ctx) =>
        {
            var store = ctx.App.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
            var removed = store?.Clear(p.EntityOrNull(ctx.App.World, "entity")?.Raw) ?? 0;
            ctx.App.World.GetObjectResource<RenderViews>(RenderViews.Resource)?.InputsChanged();
            ctx.App.World.GetObjectResource<IRedrawRequest>(CoreResources.RedrawRequest)?.Request();
            return new JsonObject
            {
                ["cleared"] = true,
                ["removed"] = removed,
            };
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.lighting",
        requires: [TransformPlugin.Instance, VisibilityPlugin.Plugin, VolumePlugin.Instance, RenderPlugin.Plugin],
        register:
        [
            LightingComponents.DirectionalLight,
            LightingComponents.PointLight,
            LightingComponents.SpotLight,
            LightingComponents.SkyEnvironment,
            LightingComponents.PostProcess,
            LightingComponents.ReflectionProbe,
            LightingComponents.FogVolume,
            .. LightingComponents.ConsolePost.Variables,
            .. LightingComponents.ConsoleSky.Variables,
            .. LightingComponents.ConsoleSun.Variables,
            ReflectionProbeRuntimeStore.Resource,
            BakeReflectionProbesMethod,
            ClearReflectionProbesMethod,
            ExtractSystem,
        ],
        start: static async (ctx, _, _) =>
        {
            var store = new ReflectionProbeRuntimeStore();
            ctx.World.InsertObjectResource(ReflectionProbeRuntimeStore.Resource, store);
            ctx.World.InsertObjectResource(
                SceneLightingResources.ExtractedLighting,
                LightingComponents.ExtractFromWorld(ctx.World));
            var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
            if (renderer is not null)
                await renderer.OnSession(r => r.Session.OnDispose(store.DetachSession)).ConfigureAwait(false);
        },
        dispose: static (ctx, _) =>
        {
            ctx.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)?.Dispose();
            return ValueTask.CompletedTask;
        });
}

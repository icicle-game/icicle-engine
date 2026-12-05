using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>Single dynamic light ready to pack into the GPU <c>LightBuffer</c> (64 bytes per entry).</summary>
public readonly record struct PackedLight(
    uint Kind,
    Vector3 Position,
    float Range,
    Vector3 Direction,
    Vector3 Color,
    float CosInner,
    float CosOuter);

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
            ("castShadows", FieldSchema.U32.Default(1u)),
            ("shadowDistance", FieldSchema.F32.Default(50f).Bounds(1, 500))),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition PointLight { get; } = ComponentDefinition.Define(
        "icicle.PointLight",
        ComponentSchema.Create(
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("intensity", FieldSchema.F32.Default(10f).Bounds(0, 10000).Animatable()),
            ("range", FieldSchema.F32.Default(10f).Bounds(0.01, 1000).Animatable())),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition SpotLight { get; } = ComponentDefinition.Define(
        "icicle.SpotLight",
        ComponentSchema.Create(
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("intensity", FieldSchema.F32.Default(20f).Bounds(0, 10000).Animatable()),
            ("range", FieldSchema.F32.Default(15f).Bounds(0.01, 1000).Animatable()),
            ("innerAngle", FieldSchema.F32.Default(0.35f).Bounds(0, 1.55).Animatable()),
            ("outerAngle", FieldSchema.F32.Default(0.55f).Bounds(0.01, 1.56).Animatable())),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition SkyEnvironment { get; } = ComponentDefinition.Define(
        "icicle.SkyEnvironment",
        ComponentSchema.Create(
            ("mode", FieldSchema.EnumOf("procedural", "gradient", "solid")),
            ("zenithColor", FieldSchema.Vec3f.Color().Default(new[] { 0.16f, 0.34f, 0.72f }).Animatable()),
            ("horizonColor", FieldSchema.Vec3f.Color().Default(new[] { 0.62f, 0.76f, 0.92f }).Animatable()),
            ("groundColor", FieldSchema.Vec3f.Color().Default(new[] { 0.14f, 0.12f, 0.10f }).Animatable()),
            ("sunDiscSize", FieldSchema.F32.Default(0.02f).Bounds(0, 0.5).Animatable()),
            ("sunDiscIntensity", FieldSchema.F32.Default(20f).Bounds(0, 200).Animatable()),
            ("ambientIntensity", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable())),
        requires: [VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition PostProcess { get; } = ComponentDefinition.Define(
        "icicle.PostProcess",
        ComponentSchema.Create(
            ("tonemap", FieldSchema.EnumOf("pbrNeutral", "aces", "agx", "reinhard", "none")),
            ("exposure", FieldSchema.F32.Default(0f).Bounds(-10, 10).Animatable()),
            ("bloomEnabled", FieldSchema.U32.Default(0u)),
            ("bloomThreshold", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable()),
            ("bloomIntensity", FieldSchema.F32.Default(0.35f).Bounds(0, 4).Animatable()),
            ("bloomKnee", FieldSchema.F32.Default(0.5f).Bounds(0, 1)),
            ("fogMode", FieldSchema.EnumOf("none", "linear", "exp2")),
            ("fogColor", FieldSchema.Vec3f.Color().Default(new[] { 0.62f, 0.74f, 0.88f }).Animatable()),
            ("fogStart", FieldSchema.F32.Default(20f).Bounds(0, 5000)),
            ("fogEnd", FieldSchema.F32.Default(120f).Bounds(0.1, 10000)),
            ("fogDensity", FieldSchema.F32.Default(0.015f).Bounds(0, 1)),
            ("vignetteIntensity", FieldSchema.F32.Default(0f).Bounds(0, 1).Animatable()),
            ("vignetteSmoothness", FieldSchema.F32.Default(0.5f).Bounds(0.01, 1))),
        requires: [VisibilityComponents.InheritedVisibility]);

    private static readonly QuerySpec DirectionalLightQuerySpec = new(
    [
        QueryTerm.Read(DirectionalLight),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly QuerySpec SkyEnvironmentQuerySpec = new(
    [
        QueryTerm.Read(SkyEnvironment),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly QuerySpec PostProcessQuerySpec = new(
    [
        QueryTerm.Read(PostProcess),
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

    /// <summary>Packs up to <see cref="MaxDynamicLights"/> into the 16 B header + <c>max(1, count) * 64 B</c> GPU layout.</summary>
    public static byte[] PackLightBuffer(IReadOnlyList<PackedLight> lights)
    {
        var count = Math.Min(lights.Count, MaxDynamicLights);
        var slots = Math.Max(1, count);
        var bytes = new byte[16 + slots * 64];
        var u32 = MemoryMarshal.Cast<byte, uint>(bytes.AsSpan(0, 16));
        u32[0] = (uint)count;
        var f32 = MemoryMarshal.Cast<byte, float>(bytes.AsSpan(16));
        for (var i = 0; i < count; i++)
        {
            var l = lights[i];
            var b = i * 16;
            f32[b] = l.Position.X;
            f32[b + 1] = l.Position.Y;
            f32[b + 2] = l.Position.Z;
            f32[b + 3] = l.Range;
            f32[b + 4] = l.Direction.X;
            f32[b + 5] = l.Direction.Y;
            f32[b + 6] = l.Direction.Z;
            f32[b + 7] = l.Kind;
            f32[b + 8] = l.Color.X;
            f32[b + 9] = l.Color.Y;
            f32[b + 10] = l.Color.Z;
            f32[b + 11] = l.CosInner;
            f32[b + 12] = l.CosOuter;
        }
        return bytes;
    }

    public static SkySettings BlendSky(SkySettings a, SkySettings b, float w)
    {
        if (w >= 1f) return b;
        if (w <= 0f) return a;
        return new SkySettings
        {
            Mode = w >= 0.5f ? b.Mode : a.Mode,
            ZenithColor = LerpRgb(a.ZenithColor, b.ZenithColor, w),
            HorizonColor = LerpRgb(a.HorizonColor, b.HorizonColor, w),
            GroundColor = LerpRgb(a.GroundColor, b.GroundColor, w),
            SunDiscSize = Lerp(a.SunDiscSize, b.SunDiscSize, w),
            SunDiscIntensity = Lerp(a.SunDiscIntensity, b.SunDiscIntensity, w),
            AmbientIntensity = Lerp(a.AmbientIntensity, b.AmbientIntensity, w),
        };
    }

    public static PostProcessSettings BlendPostProcess(PostProcessSettings a, PostProcessSettings b, float w)
    {
        if (w >= 1f) return b;
        if (w <= 0f) return a;
        return new PostProcessSettings
        {
            Tonemap = w >= 0.5f ? b.Tonemap : a.Tonemap,
            Exposure = Lerp(a.Exposure, b.Exposure, w),
            BloomEnabled = w >= 0.5f ? b.BloomEnabled : a.BloomEnabled,
            BloomThreshold = Lerp(a.BloomThreshold, b.BloomThreshold, w),
            BloomIntensity = Lerp(a.BloomIntensity, b.BloomIntensity, w),
            BloomKnee = Lerp(a.BloomKnee, b.BloomKnee, w),
            FogMode = w >= 0.5f ? b.FogMode : a.FogMode,
            FogColor = LerpRgb(a.FogColor, b.FogColor, w),
            FogStart = Lerp(a.FogStart, b.FogStart, w),
            FogEnd = Lerp(a.FogEnd, b.FogEnd, w),
            FogDensity = Lerp(a.FogDensity, b.FogDensity, w),
            VignetteIntensity = Lerp(a.VignetteIntensity, b.VignetteIntensity, w),
            VignetteSmoothness = Lerp(a.VignetteSmoothness, b.VignetteSmoothness, w),
        };
    }

    /// <summary>Extracts directional/point/spot lights, sky, and post-processing (including <c>icicle.Volume</c> blending sorted by <c>(priority, entity)</c>).</summary>
    public static ExtractedLightingData ExtractFromWorld(
        World world,
        ExtractedLightingData? previous = null,
        Vector3? cameraPosition = null)
    {
        Lighting? baseLighting = null;
        try { baseLighting = world.GetObjectResource<Lighting>(SceneLightingResources.SceneLighting); } catch { }
        var fallback = baseLighting ?? Lighting.Default;

        RenderHiddenState? hidden = null;
        try { hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden); } catch { }

        Vector3? cachedPos = cameraPosition;
        Vector3 SamplePos() => cachedPos ??= ResolveSamplePosition(world, hidden);

        // 1. Directional lights sorted by entity handle
        var dirs = new List<(ulong Entity, float[] Color, float Intensity, bool CastShadows, float ShadowDist, Vector3 Toward)>();
        world.Query(DirectionalLightQuerySpec).ForEach((e, row) =>
        {
            if (!VisibilityComponents.Drawn(row.GetField<string>(VisibilityComponents.InheritedVisibility, "state"), hidden, e))
                return;
            var rec = row.Read(DirectionalLight)!;
            var m = MatrixOrTransform(world, e, row);
            var toward = NormalizeOr(new Vector3(m[2], m[6], m[10]), Vector3.UnitY);
            dirs.Add((e.Raw, (float[])rec["color"]!, (float)rec["intensity"]!, (uint)rec["castShadows"]! != 0u, (float)rec["shadowDistance"]!, toward));
        });
        dirs.Sort(static (a, b) => a.Entity.CompareTo(b.Entity));

        // 2. Sky environment + Volume blending
        var skyEntity = ulong.MaxValue;
        SkySettings? sky = null;
        var skyVolumes = new List<(ulong Entity, int Priority, float Weight, SkySettings Settings)>();
        world.Query(SkyEnvironmentQuerySpec).ForEach((e, row) =>
        {
            if (!VisibilityComponents.Drawn(row.GetField<string>(VisibilityComponents.InheritedVisibility, "state"), hidden, e))
                return;
            var settings = ReadSky(row.Read(SkyEnvironment)!);
            var volRec = world.Get(e, VolumeComponents.Volume);
            if (volRec is not null)
            {
                var vol = VolumeData.FromRecord(volRec);
                var w = (float)VolumeMath.EvaluateVolumeWeight(SamplePos(), VolumeMath.MatrixOf(world, e), vol);
                if (w > 0f) skyVolumes.Add((e.Raw, vol.Priority, w, settings));
                return;
            }
            if (e.Raw < skyEntity)
            {
                skyEntity = e.Raw;
                sky = settings;
            }
        });
        if (skyVolumes.Count > 0)
        {
            skyVolumes.Sort(static (a, b) =>
            {
                var c = a.Priority.CompareTo(b.Priority);
                return c != 0 ? c : a.Entity.CompareTo(b.Entity);
            });
            var cur = sky ?? SkySettings.Default;
            foreach (var v in skyVolumes) cur = BlendSky(cur, v.Settings, v.Weight);
            sky = cur;
        }

        // 3. PostProcess + Volume blending
        var postEntity = ulong.MaxValue;
        PostProcessSettings? post = null;
        var postVolumes = new List<(ulong Entity, int Priority, float Weight, PostProcessSettings Settings)>();
        world.Query(PostProcessQuerySpec).ForEach((e, row) =>
        {
            if (!VisibilityComponents.Drawn(row.GetField<string>(VisibilityComponents.InheritedVisibility, "state"), hidden, e))
                return;
            var settings = ReadPostProcess(row.Read(PostProcess)!);
            var volRec = world.Get(e, VolumeComponents.Volume);
            if (volRec is not null)
            {
                var vol = VolumeData.FromRecord(volRec);
                var w = (float)VolumeMath.EvaluateVolumeWeight(SamplePos(), VolumeMath.MatrixOf(world, e), vol);
                if (w > 0f) postVolumes.Add((e.Raw, vol.Priority, w, settings));
                return;
            }
            if (e.Raw < postEntity)
            {
                postEntity = e.Raw;
                post = settings;
            }
        });
        if (postVolumes.Count > 0)
        {
            postVolumes.Sort(static (a, b) =>
            {
                var c = a.Priority.CompareTo(b.Priority);
                return c != 0 ? c : a.Entity.CompareTo(b.Entity);
            });
            var cur = post ?? PostProcessSettings.Default;
            foreach (var v in postVolumes) cur = BlendPostProcess(cur, v.Settings, v.Weight);
            post = cur;
        }

        // 4. Primary sun & hemisphere
        var sunDir = fallback.SunDirection;
        var sunCol = fallback.SunColor;
        var castShadows = true;
        float? shadowDistance = null;
        if (dirs.Count > 0)
        {
            var p = dirs[0];
            sunDir = [p.Toward.X, p.Toward.Y, p.Toward.Z];
            sunCol = [p.Color[0] * p.Intensity, p.Color[1] * p.Intensity, p.Color[2] * p.Intensity];
            castShadows = p.CastShadows;
            shadowDistance = p.ShadowDist;
        }

        var skyAmbient = fallback.Sky;
        var groundAmbient = fallback.Ground;
        if (sky is not null)
        {
            var a = sky.AmbientIntensity;
            skyAmbient =
            [
                (sky.ZenithColor[0] * 0.5f + sky.HorizonColor[0] * 0.5f) * a,
                (sky.ZenithColor[1] * 0.5f + sky.HorizonColor[1] * 0.5f) * a,
                (sky.ZenithColor[2] * 0.5f + sky.HorizonColor[2] * 0.5f) * a,
            ];
            groundAmbient = [sky.GroundColor[0] * a, sky.GroundColor[1] * a, sky.GroundColor[2] * a];
        }

        // 5. Dynamic lights (extra directional + point + spot)
        var dyn = new List<(ulong Entity, PackedLight Light)>();
        for (var i = 1; i < dirs.Count; i++)
        {
            var d = dirs[i];
            dyn.Add((d.Entity, new PackedLight(
                KindDirectional,
                Vector3.Zero,
                0f,
                d.Toward,
                new Vector3(d.Color[0] * d.Intensity, d.Color[1] * d.Intensity, d.Color[2] * d.Intensity),
                1f,
                1f)));
        }
        world.Query(PointLightQuerySpec).ForEach((e, row) =>
        {
            if (!VisibilityComponents.Drawn(row.GetField<string>(VisibilityComponents.InheritedVisibility, "state"), hidden, e))
                return;
            var rec = row.Read(PointLight)!;
            var intensity = (float)rec["intensity"]!;
            var range = (float)rec["range"]!;
            if (intensity <= 0f || range <= 0f) return;
            var col = (float[])rec["color"]!;
            var m = MatrixOrTransform(world, e, row);
            dyn.Add((e.Raw, new PackedLight(
                KindPoint,
                new Vector3(m[3], m[7], m[11]),
                range,
                -Vector3.UnitY,
                new Vector3(col[0] * intensity, col[1] * intensity, col[2] * intensity),
                1f,
                1f)));
        });
        world.Query(SpotLightQuerySpec).ForEach((e, row) =>
        {
            if (!VisibilityComponents.Drawn(row.GetField<string>(VisibilityComponents.InheritedVisibility, "state"), hidden, e))
                return;
            var rec = row.Read(SpotLight)!;
            var intensity = (float)rec["intensity"]!;
            var range = (float)rec["range"]!;
            if (intensity <= 0f || range <= 0f) return;
            var col = (float[])rec["color"]!;
            var innerAngle = (float)rec["innerAngle"]!;
            var outerAngle = (float)rec["outerAngle"]!;
            var inner = MathF.Min(innerAngle, outerAngle);
            var outer = MathF.Max(outerAngle, inner + 1e-4f);
            var m = MatrixOrTransform(world, e, row);
            var emitDir = NormalizeOr(new Vector3(-m[2], -m[6], -m[10]), -Vector3.UnitY);
            dyn.Add((e.Raw, new PackedLight(
                KindSpot,
                new Vector3(m[3], m[7], m[11]),
                range,
                emitDir,
                new Vector3(col[0] * intensity, col[1] * intensity, col[2] * intensity),
                MathF.Cos(inner),
                MathF.Cos(outer))));
        });

        dyn.Sort(static (a, b) => a.Entity.CompareTo(b.Entity));
        var count = Math.Min(dyn.Count, MaxDynamicLights);
        byte[] lightBuf;
        if (count == 0)
        {
            lightBuf = SceneLightingResources.EmptyLightsBuffer;
        }
        else
        {
            var byteLen = 16 + count * 64;
            var scratch = t_lightScratch;
            if (scratch is null || scratch.Length < byteLen)
                t_lightScratch = scratch = new byte[Math.Max(byteLen, 16 + 16 * 64)];
            var span = scratch.AsSpan(0, byteLen);
            span.Clear();
            MemoryMarshal.Cast<byte, uint>(span[..16])[0] = (uint)count;
            var f32 = MemoryMarshal.Cast<byte, float>(span[16..]);
            for (var i = 0; i < count; i++)
            {
                var l = dyn[i].Light;
                var b = i * 16;
                f32[b] = l.Position.X;
                f32[b + 1] = l.Position.Y;
                f32[b + 2] = l.Position.Z;
                f32[b + 3] = l.Range;
                f32[b + 4] = l.Direction.X;
                f32[b + 5] = l.Direction.Y;
                f32[b + 6] = l.Direction.Z;
                f32[b + 7] = l.Kind;
                f32[b + 8] = l.Color.X;
                f32[b + 9] = l.Color.Y;
                f32[b + 10] = l.Color.Z;
                f32[b + 11] = l.CosInner;
                f32[b + 12] = l.CosOuter;
            }
            lightBuf = previous is not null && span.SequenceEqual(previous.Lights)
                ? previous.Lights
                : span.ToArray();
        }

        return new ExtractedLightingData
        {
            Lighting = new Lighting(sunDir, sunCol, skyAmbient, groundAmbient),
            OverridesLighting = dirs.Count > 0 || sky is not null,
            Lights = lightBuf,
            LightCount = count,
            CastShadows = castShadows,
            ShadowDistance = shadowDistance,
            Sky = sky,
            PostProcess = post,
        };
    }

    private static float[] MatrixOrTransform(World world, Entity e, RowCursor row)
    {
        var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
        for (var i = 0; i < 12; i++)
        {
            if (m[i] != 0f) return m;
        }
        return VolumeMath.MatrixOf(world, e);
    }

    private static Vector3 ResolveSamplePosition(World world, RenderHiddenState? hidden)
    {
        try
        {
            var rv = world.GetObjectResource<RenderViews>(RenderViews.Resource);
            if (rv is not null && rv.Views.Count > 0)
            {
                var view = rv.Views.FirstOrDefault(v => v.Window == "main") ?? rv.Views[0];
                if (view.Transform.Length >= 12)
                    return new Vector3(view.Transform[3], view.Transform[7], view.Transform[11]);
            }
        }
        catch { }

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
                        var m = VolumeMath.MatrixOf(world, e);
                        bestPos = new Vector3(m[3], m[7], m[11]);
                    }
                }
            }
        }
        return bestPos;
    }

    private static SkySettings ReadSky(IReadOnlyDictionary<string, object?> r) => new()
    {
        Mode = (string)r["mode"]! switch
        {
            "gradient" => SkyMode.Gradient,
            "solid" => SkyMode.Solid,
            _ => SkyMode.Procedural,
        },
        ZenithColor = (float[])((float[])r["zenithColor"]!).Clone(),
        HorizonColor = (float[])((float[])r["horizonColor"]!).Clone(),
        GroundColor = (float[])((float[])r["groundColor"]!).Clone(),
        SunDiscSize = (float)r["sunDiscSize"]!,
        SunDiscIntensity = (float)r["sunDiscIntensity"]!,
        AmbientIntensity = (float)r["ambientIntensity"]!,
    };

    private static PostProcessSettings ReadPostProcess(IReadOnlyDictionary<string, object?> r) => new()
    {
        Tonemap = (string)r["tonemap"]! switch
        {
            "aces" => TonemapOperator.Aces,
            "agx" => TonemapOperator.Agx,
            "reinhard" => TonemapOperator.Reinhard,
            "none" => TonemapOperator.None,
            _ => TonemapOperator.PbrNeutral,
        },
        Exposure = (float)r["exposure"]!,
        BloomEnabled = (uint)r["bloomEnabled"]! != 0u,
        BloomThreshold = (float)r["bloomThreshold"]!,
        BloomIntensity = (float)r["bloomIntensity"]!,
        BloomKnee = (float)r["bloomKnee"]!,
        FogMode = (string)r["fogMode"]! switch
        {
            "linear" => FogMode.Linear,
            "exp2" => FogMode.Exp2,
            _ => FogMode.None,
        },
        FogColor = (float[])((float[])r["fogColor"]!).Clone(),
        FogStart = (float)r["fogStart"]!,
        FogEnd = (float)r["fogEnd"]!,
        FogDensity = (float)r["fogDensity"]!,
        VignetteIntensity = (float)r["vignetteIntensity"]!,
        VignetteSmoothness = (float)r["vignetteSmoothness"]!,
    };

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        var len = v.Length();
        return len < 1e-6f ? fallback : v / len;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
    private static float[] LerpRgb(float[] a, float[] b, float t) =>
        [Lerp(a[0], b[0], t), Lerp(a[1], b[1], t), Lerp(a[2], b[2], t)];
}

public static class LightingPlugin
{
    public static SystemDefinition ExtractSystem { get; } = SystemDefinition.Define(
        "icicle.lighting.extract",
        on: CoreSchedules.Extract,
        after: ["icicle.views.extract"],
        pinned: true,
        paramsMap: new() { ["world"] = SystemParam.World() },
        run: static ctx =>
        {
            var prev = ctx.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting);
            ctx.World.InsertObjectResource(
                SceneLightingResources.ExtractedLighting,
                LightingComponents.ExtractFromWorld(ctx.World, prev));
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
            ExtractSystem,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.ExtractedLighting,
                LightingComponents.ExtractFromWorld(ctx.World));
        });
}

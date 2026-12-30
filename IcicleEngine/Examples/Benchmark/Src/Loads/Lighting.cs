using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Render;

/// <summary>Asset references required by the GI &amp; lighting stress spawner.</summary>
[IcicleComponent("stress.lighting.Assets")]
public partial struct LightingAssets
{
    [IcicleField(AssetKind = "icicle.mesh")]
    public AssetHandle Box;

    [IcicleField(AssetKind = "icicle.mesh")]
    public AssetHandle Sphere;

    [IcicleField(AssetKind = "icicle.mesh")]
    public AssetHandle Mascot;

    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle OccluderMaterial;

    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle ChromeMaterial;

    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle EmissiveWarm;

    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle EmissiveCool;

    [IcicleField(AssetKind = "icicle.material")]
    public AssetHandle ToonMaterial;
}

/// <summary>Moving SDF occluder parameters for dynamic Global SDF updates.</summary>
[IcicleComponent("stress.lighting.Occluder")]
public partial struct OccluderMotion
{
    public Vector3 Origin;
    public float Amplitude;
    public float Speed;
    public float Phase;
    public float Spin;
}

/// <summary>Orbiting dynamic point or spot light parameters.</summary>
[IcicleComponent("stress.lighting.DynamicLight")]
public partial struct DynamicLightMotion
{
    public Vector3 Origin;
    public float DriftRadius;
    public float Speed;
    public float Phase;
    public uint IsSpot;
}

/// <summary>The sun that turns.</summary>
[IcicleComponent("stress.lighting.SunOrbit")]
public partial struct SunOrbit;

[IcicleMessage("stress.lighting.ToggleTsr")]
public partial struct ToggleTsr;

/// <summary>Deterministic counters exposed for inspection and verification.</summary>
[IcicleResource("stress.lighting.State")]
public partial struct LightingCounters
{
    public uint Tier;
    public uint Occluders;
    public uint DynamicLights;
    public uint TsrEnabled;
}

/// <summary>Light that bounces around moving things: Global Illumination, up to 256 lights that drift, and a sun that turns.</summary>
public static class LightingLoad
{
    private const float GoldenAngle = 2.3999632f;

    private readonly record struct TierSpec(
        string Name,
        GiPreset Preset,
        int Probes,
        int RaysPerProbe,
        uint Occluders,
        uint DynamicLights,
        bool DefaultTsr,
        float SpreadRadius,
        float CameraDist,
        float CameraHeight);

    private static readonly TierSpec[] Tiers =
    [
        new("smoke", GiPreset.Test, 256, 32, 16u, 8u, false, 6.5f, 11.5f, 4.4f),
        new("default", GiPreset.Medium, 4096, 128, 64u, 64u, false, 11.0f, 15.0f, 5.8f),
        new("heavy", GiPreset.High, 6144, 192, 256u, 128u, true, 13.5f, 17.5f, 6.8f),
        new("extreme", GiPreset.High, 6144, 192, 1024u, 256u, true, 14.5f, 19.5f, 7.6f),
    ];

    private sealed class Runtime : IResource<Runtime>
    {
        public static ResourceDefinition<Runtime> Definition { get; } = ResourceDefinition.DefineObject<Runtime>("stress.lighting.Runtime", state: false);

        public uint BuiltTier = uint.MaxValue;
        public bool TsrEnabled;
    }

    private static Vector3 LightColor(int index)
    {
        var hue = ((index * 0.61803399f) % 1f) * 6f;
        var sector = (int)hue;
        var f = hue - sector;
        var q = 1f - f;
        var (r, g, b) = sector switch
        {
            0 => (1f, f, 0.18f),
            1 => (q, 1f, 0.18f),
            2 => (0.18f, 1f, f),
            3 => (0.18f, q, 1f),
            4 => (f, 0.18f, 1f),
            _ => (1f, 0.18f, q),
        };
        return new(r, g, b);
    }

    private static void ApplyTsr(RenderViews views, Runtime rt, bool enabled)
    {
        views.SetUpscaling("main", enabled ? new UpscalingSettings("tsr", UpscaleQuality.Quality, Sharpness: 0.25f) : null);
        rt.TsrEnabled = enabled;
    }

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "stress.lighting.build",
        on: CoreSchedules.Update,
        run: static (ResMut<Runtime> runtime, ResMut<LightingCounters> counters, ResMut<GlobalIllumination> illumination, RenderViews views, MessageReader<ToggleTsr> toggles,
            Query<StressConfig, LightingAssets> configs, Query<With<OccluderMotion>> occluders, Query<With<DynamicLightMotion>> lights,
            Query<Mut<Transform>, With<Camera>> cameras, Commands commands) =>
        {
            var rt = runtime.Value;
            var toggleTsr = false;
            foreach (var _ in toggles) toggleTsr = !toggleTsr;

            foreach (var (config, assets) in configs)
            {
                var tier = config.Tier;
                if (rt.BuiltTier != tier)
                {
                    rt.BuiltTier = tier;
                    var spec = Tiers[tier];

                    illumination.Value = new GlobalIllumination { Enabled = true, Preset = spec.Preset, Hysteresis = 0.96f };

                    ApplyTsr(views, rt, spec.DefaultTsr);

                    foreach (var (entity, _) in occluders) commands.Despawn(entity);
                    foreach (var (entity, _) in lights) commands.Despawn(entity);

                    var pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan2(spec.CameraHeight * 0.45f, spec.CameraDist));
                    foreach (var (camera, _) in cameras) camera.Value = new Transform(new Vector3(0f, spec.CameraHeight, spec.CameraDist), pitch);

                    var occCount = (int)spec.Occluders;
                    var scaleBase = occCount >= 1024 ? 0.42f : occCount >= 256 ? 0.58f : 0.85f;
                    for (var i = 0; i < occCount; i++)
                    {
                        var frac = (i + 0.5f) / Math.Max(1, occCount);
                        var radius = 3.2f + MathF.Sqrt(frac) * (spec.SpreadRadius - 3.2f);
                        var angle = i * GoldenAngle;
                        var layer = i % 5;
                        var ox = MathF.Cos(angle) * radius;
                        var oz = MathF.Sin(angle) * (radius * 0.78f) - 1.2f;
                        var oy = 0.8f + layer * 1.45f;

                        // The mascot wears the materials of its own mesh.
                        var variant = i % 8;
                        var renderer = variant switch
                        {
                            0 => new MeshRenderer { Mesh = assets.Sphere, Material = assets.ChromeMaterial },
                            3 => new MeshRenderer { Mesh = assets.Sphere, Material = assets.ToonMaterial },
                            5 => new MeshRenderer { Mesh = assets.Box, Material = (i & 8) == 0 ? assets.EmissiveWarm : assets.EmissiveCool },
                            6 => new MeshRenderer { Mesh = assets.Sphere, Material = assets.OccluderMaterial },
                            7 => new MeshRenderer { Mesh = assets.Mascot },
                            _ => new MeshRenderer { Mesh = assets.Box, Material = assets.OccluderMaterial },
                        };
                        var scale = variant == 7
                            ? new Vector3(scaleBase * 0.85f)
                            : variant is 1 or 4
                                ? new Vector3(scaleBase * 0.7f, scaleBase * 2.1f, scaleBase * 0.7f)
                                : new Vector3(scaleBase);

                        var origin = new Vector3(ox, oy, oz);
                        commands.Spawn(
                            new Transform(origin, Quaternion.Identity, scale),
                            renderer,
                            new OccluderMotion
                            {
                                Origin = origin,
                                Amplitude = 0.65f + (i % 4) * 0.35f,
                                Speed = 0.7f + (i % 7) * 0.18f,
                                Phase = i * 0.37f,
                                Spin = (i % 2 == 0 ? 1f : -1f) * (0.4f + (i % 5) * 0.16f),
                            });
                    }

                    var lightCount = (int)spec.DynamicLights;
                    var cols = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(lightCount)));
                    var rows = Math.Max(1, (int)MathF.Ceiling(lightCount / (float)cols));
                    var spanX = spec.SpreadRadius * 1.75f;
                    var spanZ = spec.SpreadRadius * 1.45f;
                    var downRot = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.42f);

                    for (var i = 0; i < lightCount; i++)
                    {
                        var gx = i % cols;
                        var gz = i / cols;
                        var lx = cols == 1 ? 0f : ((gx / (float)(cols - 1)) - 0.5f) * spanX;
                        var lz = rows == 1 ? 0f : ((gz / (float)(rows - 1)) - 0.5f) * spanZ - 1.0f;
                        var isSpot = (i & 3) == 3;
                        var ly = isSpot ? 7.8f + (i % 3) * 0.8f : 1.8f + (i % 4) * 1.55f;
                        var color = LightColor(i);
                        var origin = new Vector3(lx, ly, lz);
                        var motion = new DynamicLightMotion
                        {
                            Origin = origin,
                            DriftRadius = 0.6f + (i % 3) * 0.4f,
                            Speed = 0.6f + (i % 5) * 0.2f,
                            Phase = i * 0.53f,
                            IsSpot = isSpot ? 1u : 0u,
                        };

                        if (isSpot)
                        {
                            commands.Spawn(
                                new Transform(origin, downRot),
                                new SpotLight { Color = color, Intensity = lightCount >= 128 ? 16f : 26f, Range = 14f, InnerAngle = 0.28f, OuterAngle = 0.58f },
                                motion);
                        }
                        else
                        {
                            commands.Spawn(
                                new Transform(origin),
                                new PointLight { Color = color, Intensity = lightCount >= 128 ? 8f : 14f, Range = lightCount >= 128 ? 7.5f : 10.5f },
                                motion);
                        }
                    }

                    counters.Value = new LightingCounters
                    {
                        Tier = tier,
                        Occluders = spec.Occluders,
                        DynamicLights = spec.DynamicLights,
                        TsrEnabled = rt.TsrEnabled ? 1u : 0u,
                    };
                }

                if (toggleTsr)
                {
                    ApplyTsr(views, rt, !rt.TsrEnabled);
                    counters.Value = counters.Value with { TsrEnabled = rt.TsrEnabled ? 1u : 0u };
                }
            }
        });

    private static readonly SystemDefinition AnimateOccludersSystem = SystemDefinition.Define(
        "stress.lighting.animateOccluders",
        on: CoreSchedules.Update,
        after: ["stress.lighting.build"],
        parallel: true,
        run: static (Query<OccluderMotion, Mut<Transform>> occluders, TimeData time) =>
        {
            var elapsed = time.Elapsed;
            foreach (var (o, transform) in occluders)
            {
                var t = elapsed * o.Speed + o.Phase;
                transform.Value = transform.Value with
                {
                    Translation = new Vector3(
                        o.Origin.X + MathF.Sin(t) * o.Amplitude,
                        o.Origin.Y + MathF.Cos(t * 0.7f) * (o.Amplitude * 0.35f),
                        o.Origin.Z + MathF.Cos(t * 0.5f) * (o.Amplitude * 0.5f)),
                    Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, elapsed * o.Spin + o.Phase),
                };
            }
        });

    private static readonly SystemDefinition AnimateLightsSystem = SystemDefinition.Define(
        "stress.lighting.animateLights",
        on: CoreSchedules.Update,
        after: ["stress.lighting.build"],
        parallel: true,
        run: static (Query<DynamicLightMotion, Mut<Transform>> lights, TimeData time) =>
        {
            var elapsed = time.Elapsed;
            foreach (var (l, transform) in lights)
            {
                var a = elapsed * l.Speed + l.Phase;
                var next = transform.Value with
                {
                    Translation = new Vector3(
                        l.Origin.X + MathF.Cos(a) * l.DriftRadius,
                        l.Origin.Y + MathF.Sin(a * 1.3f) * 0.25f,
                        l.Origin.Z + MathF.Sin(a) * l.DriftRadius),
                };
                if (l.IsSpot != 0u)
                {
                    next.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, a * 0.45f) *
                                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, -1.25f + MathF.Sin(a) * 0.2f);
                }
                transform.Value = next;
            }
        });

    private static readonly SystemDefinition AnimateSunSystem = SystemDefinition.Define(
        "stress.lighting.animateSun",
        on: CoreSchedules.Update,
        after: ["stress.lighting.build"],
        run: static (TimeData time, Query<Mut<Transform>, With<SunOrbit>> suns) =>
        {
            var elapsed = time.Elapsed;
            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, elapsed * 0.32f + 0.4f) *
                           Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.92f + MathF.Sin(elapsed * 0.2f) * 0.14f);
            foreach (var (transform, _) in suns) transform.Value = transform.Value with { Rotation = rotation };
        });

    public static readonly Load Load = new()
    {
        Title = "Lighting",
        Scene = "icicle.scene:tkjk986pvh",
        Light = new Lighting([0.5f, 1.0f, 0.35f], [3.2f, 3.0f, 2.75f], [0.18f, 0.22f, 0.32f], [0.06f, 0.06f, 0.07f]),
        Keys =
        [
            new("KeyT", "TSR", static world => world.Send(new ToggleTsr())),
        ],
        Asks = static (world, tier) =>
        {
            var spec = Tiers[tier];
            var tsr = world.Resource<LightingCounters>().TsrEnabled != 0u ? "on" : "off";
            return $"GI {spec.Preset.ToString().ToLowerInvariant()} ({spec.Probes:N0} probes, {spec.RaysPerProbe} rays each) | {spec.Occluders:N0} moving things | {spec.DynamicLights} lights | TSR {tsr}";
        },
        Reset = static world => world.SetResource(new Runtime()),
        Entries =
        [
            LightingAssets.Definition, OccluderMotion.Definition, DynamicLightMotion.Definition, SunOrbit.Definition, ToggleTsr.Definition, LightingCounters.Definition, Runtime.Definition,
            BuildSystem, AnimateOccludersSystem, AnimateLightsSystem, AnimateSunSystem,
        ],
    };
}

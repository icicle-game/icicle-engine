using System;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render;
using Icicle.Render.Extract;

/// <summary>Shared stress-template tier selector (0=smoke, 1=default, 2=heavy, 3=extreme).</summary>
[IcicleComponent("stress.Config")]
public partial struct StressConfigComponent
{
    [IcicleField(Default = 1u, Min = 0, Max = 3)]
    public uint Tier;
}

/// <summary>Asset references required by the GI &amp; lighting stress spawner.</summary>
[IcicleComponent("stress.GiAssets")]
public partial struct GiAssetsComponent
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
[IcicleComponent("stress.Occluder")]
public partial struct OccluderMotionComponent
{
    public Vector3 Origin;
    public float Amplitude;
    public float Speed;
    public float Phase;
    public float Spin;
}

/// <summary>Orbiting dynamic point or spot light parameters.</summary>
[IcicleComponent("stress.DynamicLight")]
public partial struct DynamicLightMotionComponent
{
    public Vector3 Origin;
    public float DriftRadius;
    public float Speed;
    public float Phase;
    public uint IsSpot;
}

/// <summary>Deterministic counters exposed for inspection and verification.</summary>
public struct GiStressState
{
    public uint Tier;
    public uint Occluders;
    public uint DynamicLights;
    public uint TsrEnabled;
}

public static class Game
{
    private const float GoldenAngle = 2.3999632f;

    private readonly record struct TierSpec(
        string Name,
        string Preset,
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
        new("smoke", "test", 256, 32, 16u, 8u, false, 6.5f, 11.5f, 4.4f),
        new("default", "medium", 4096, 128, 64u, 64u, false, 11.0f, 15.0f, 5.8f),
        new("heavy", "high", 6144, 192, 256u, 128u, true, 13.5f, 17.5f, 6.8f),
        new("extreme", "high", 6144, 192, 1024u, 256u, true, 14.5f, 19.5f, 7.6f),
    ];

    public static ComponentDefinition<StressConfigComponent> Config => StressConfigComponent.Definition;
    public static ComponentDefinition<GiAssetsComponent> Assets => GiAssetsComponent.Definition;
    public static ComponentDefinition<OccluderMotionComponent> Occluder => OccluderMotionComponent.Definition;
    public static ComponentDefinition<DynamicLightMotionComponent> DynamicLight => DynamicLightMotionComponent.Definition;
    public static ComponentDefinition SunOrbit { get; } = ComponentDefinition.DefineTag("stress.SunOrbit");
    public static MessageDefinition ToggleTsr { get; } = MessageDefinition.Define("stress.ToggleTsr", ComponentSchema.Empty);

    public static ResourceDefinition<GiStressState> State { get; } = ResourceDefinition.Define<GiStressState>(
        "stress.GiState",
        ComponentSchema.Create(
            ("tier", FieldSchema.U32),
            ("occluders", FieldSchema.U32),
            ("dynamicLights", FieldSchema.U32),
            ("tsrEnabled", FieldSchema.U32)));

    private sealed class RuntimeState
    {
        public required Func<double?> Now { get; init; }
        public uint BuiltTier = uint.MaxValue;
        public bool TsrEnabled;
        public double? LastMs;
        public double FrameMs;
    }

    private static readonly ObjectResourceDefinition<RuntimeState> RuntimeRes =
        ResourceDefinition.DefineObject<RuntimeState>("stress.GiRuntime", state: false);

    private static uint ClampTier(uint tier) => Math.Min(tier, (uint)(Tiers.Length - 1));

    private static float[] LightColor(int index)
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
        return [r, g, b];
    }

    private static void ApplyTsr(World world, RuntimeState rt, bool enabled)
    {
        var rv = world.GetObjectResource<RenderViews>(RenderViews.Resource);
        if (rv is not null)
        {
            rv.SetUpscaling("main", enabled ? new UpscalingSettings("tsr", UpscaleQuality.Quality, Sharpness: 0.25f) : null);
        }
        rt.TsrEnabled = enabled;
    }

    private static readonly SystemDefinition InputSystem = SystemDefinition.Define(
        "stress.gi.input",
        on: CoreSchedules.First,
        after: [HostInputPlugin.DrainSystemId, HostInputPlugin.ConsumeSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["input"] = SystemParam.Res(HostInputPlugin.InputFrame),
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["configs"] = SystemParam.Query([QueryTerm.Write(Config)]),
            ["toggleTsr"] = SystemParam.WriteMessages(ToggleTsr),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var now = rt.Now();
            if (now.HasValue)
            {
                if (rt.LastMs.HasValue)
                {
                    var delta = now.Value - rt.LastMs.Value;
                    rt.FrameMs = rt.FrameMs == 0.0 ? delta : rt.FrameMs + (delta - rt.FrameMs) * 0.08;
                }
                rt.LastMs = now.Value;
            }

            var input = ctx.Resource<InputFrameStore>("input");
            var events = input.Events;
            var tsrWriter = ctx.MessagesWriter("toggleTsr");
            var tierDelta = 0;
            for (var i = 0; i < events.Count; i++)
            {
                if (input.IsConsumed(i)) continue;
                if (events[i] is not KeyInputEvent { Phase: KeyPhase.Down, Repeat: false } ke) continue;
                switch (ke.Code)
                {
                    case "ArrowUp": tierDelta++; break;
                    case "ArrowDown": tierDelta--; break;
                    case "KeyT": tsrWriter.Write(); break;
                }
            }
            if (tierDelta == 0) return;
            ctx.Query("configs").ForEach((_, row) =>
            {
                var cfg = row.Get(Config);
                cfg.Tier = (uint)Math.Clamp((int)cfg.Tier + tierDelta, 0, Tiers.Length - 1);
                row.Set(Config, in cfg);
            });
        });

    private static readonly SystemDefinition BuildSystem = SystemDefinition.Define(
        "stress.gi.build",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.ResMut(RuntimeRes),
            ["state"] = SystemParam.ResMut(State),
            ["toggles"] = SystemParam.ReadMessages(ToggleTsr),
            ["configs"] = SystemParam.Query([QueryTerm.Read(Config), QueryTerm.Read(Assets)]),
            ["occluders"] = SystemParam.Query([], new QueryFilter(With: [Occluder])),
            ["lights"] = SystemParam.Query([], new QueryFilter(With: [DynamicLight])),
            ["cameras"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [CameraComponents.Camera])),
            ["world"] = SystemParam.World(),
            ["cmd"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var toggleTsr = false;
            foreach (var _ in ctx.MessagesReader("toggles").Read()) toggleTsr = !toggleTsr;

            var occluders = ctx.Query("occluders");
            var lights = ctx.Query("lights");
            var cameras = ctx.Query("cameras");
            var cmd = ctx.Commands;
            var world = ctx.World;

            ctx.Query("configs").ForEach((_, row) =>
            {
                var tier = ClampTier(row.Get(Config).Tier);
                if (rt.BuiltTier != tier)
                {
                    rt.BuiltTier = tier;
                    var spec = Tiers[tier];

                    world.InsertResource(
                        GiPlugin.GlobalIllumination,
                        ("enabled", true),
                        ("preset", spec.Preset),
                        ("giIntensity", 1.0f),
                        ("hysteresis", 0.96f),
                        ("normalBias", 0.2f),
                        ("viewBias", 0.1f),
                        ("bounceIntensity", 1.0f),
                        ("relocationEnabled", true),
                        ("cascadeRadii", new[] { 0f, 0f, 0f, 0f }),
                        ("debugProbeRadius", 0.15f));

                    ApplyTsr(world, rt, spec.DefaultTsr);

                    occluders.ForEach((e, _) => cmd.Despawn(e));
                    lights.ForEach((e, _) => cmd.Despawn(e));

                    var pitch = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.Atan2(spec.CameraHeight * 0.45f, spec.CameraDist));
                    cameras.ForEach((_, crow) =>
                    {
                        crow.Set(CoreComponents.Transform, new TransformData(
                            new Vector3(0f, spec.CameraHeight, spec.CameraDist),
                            new Vector4(pitch.X, pitch.Y, pitch.Z, pitch.W),
                            Vector3.One));
                    });

                    var assets = row.Get(Assets);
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

                        var variant = i % 8;
                        var mesh = variant switch
                        {
                            0 or 3 or 6 => assets.Sphere.Value,
                            7 => assets.Mascot.Value,
                            _ => assets.Box.Value,
                        };
                        var mat = variant switch
                        {
                            0 => assets.ChromeMaterial.Value,
                            3 => assets.ToonMaterial.Value,
                            5 => (i & 8) == 0 ? assets.EmissiveWarm.Value : assets.EmissiveCool.Value,
                            _ => assets.OccluderMaterial.Value,
                        };
                        var scale = variant == 7
                            ? new Vector3(scaleBase * 0.85f)
                            : variant is 1 or 4
                                ? new Vector3(scaleBase * 0.7f, scaleBase * 2.1f, scaleBase * 0.7f)
                                : new Vector3(scaleBase);

                        var origin = new Vector3(ox, oy, oz);
                        var rendererInit = variant == 7
                            ? MeshRendererComponents.MeshRenderer.Init(("mesh", mesh))
                            : MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", mat));
                        cmd.Spawn(
                            CoreComponents.Transform.Init(new TransformData(origin, new Vector4(0f, 0f, 0f, 1f), scale)),
                            rendererInit,
                            Occluder.Init(new OccluderMotionComponent
                            {
                                Origin = origin,
                                Amplitude = 0.65f + (i % 4) * 0.35f,
                                Speed = 0.7f + (i % 7) * 0.18f,
                                Phase = i * 0.37f,
                                Spin = (i % 2 == 0 ? 1f : -1f) * (0.4f + (i % 5) * 0.16f),
                            }));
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
                        var motion = DynamicLight.Init(new DynamicLightMotionComponent
                        {
                            Origin = origin,
                            DriftRadius = 0.6f + (i % 3) * 0.4f,
                            Speed = 0.6f + (i % 5) * 0.2f,
                            Phase = i * 0.53f,
                            IsSpot = isSpot ? 1u : 0u,
                        });

                        if (isSpot)
                        {
                            cmd.Spawn(
                                CoreComponents.Transform.Init(new TransformData(origin, new Vector4(downRot.X, downRot.Y, downRot.Z, downRot.W), Vector3.One)),
                                LightingComponents.SpotLight.Init(
                                    ("color", color),
                                    ("intensity", lightCount >= 128 ? 16f : 26f),
                                    ("range", 14f),
                                    ("innerAngle", 0.28f),
                                    ("outerAngle", 0.58f)),
                                motion);
                        }
                        else
                        {
                            cmd.Spawn(
                                CoreComponents.Transform.Init(TransformData.Identity with { Translation = origin }),
                                LightingComponents.PointLight.Init(
                                    ("color", color),
                                    ("intensity", lightCount >= 128 ? 8f : 14f),
                                    ("range", lightCount >= 128 ? 7.5f : 10.5f)),
                                motion);
                        }
                    }

                    ctx.SetResource("state", new GiStressState
                    {
                        Tier = tier,
                        Occluders = spec.Occluders,
                        DynamicLights = spec.DynamicLights,
                        TsrEnabled = rt.TsrEnabled ? 1u : 0u,
                    });
                }

                if (toggleTsr)
                {
                    ApplyTsr(world, rt, !rt.TsrEnabled);
                    var state = ctx.Resource<GiStressState>("state");
                    state.TsrEnabled = rt.TsrEnabled ? 1u : 0u;
                    ctx.SetResource("state", in state);
                }
            });
        });

    private static readonly SystemDefinition AnimateOccludersSystem = SystemDefinition.Define(
        "stress.gi.animateOccluders",
        on: CoreSchedules.Update,
        after: ["stress.gi.build"],
        paramsMap: new()
        {
            ["q"] = SystemParam.ParallelQuery([QueryTerm.Read(Occluder), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(Occluder, out var occCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var o = occCol.Get<OccluderMotionComponent>(i);
                    var t = elapsed * o.Speed + o.Phase;
                    var pos = new Vector3(
                        o.Origin.X + MathF.Sin(t) * o.Amplitude,
                        o.Origin.Y + MathF.Cos(t * 0.7f) * (o.Amplitude * 0.35f),
                        o.Origin.Z + MathF.Cos(t * 0.5f) * (o.Amplitude * 0.5f));
                    var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, elapsed * o.Spin + o.Phase);
                    var prev = txCol.Get<TransformData>(i);
                    txCol.Set(i, prev with
                    {
                        Translation = pos,
                        Rotation = new Vector4(q.X, q.Y, q.Z, q.W),
                    });
                }
            });
        });

    private static readonly SystemDefinition AnimateLightsSystem = SystemDefinition.Define(
        "stress.gi.animateLights",
        on: CoreSchedules.Update,
        after: ["stress.gi.build"],
        paramsMap: new()
        {
            ["lights"] = SystemParam.ParallelQuery([QueryTerm.Read(DynamicLight), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("lights").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(DynamicLight, out var lCol) ||
                    !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var l = lCol.Get<DynamicLightMotionComponent>(i);
                    var a = elapsed * l.Speed + l.Phase;
                    var pos = new Vector3(
                        l.Origin.X + MathF.Cos(a) * l.DriftRadius,
                        l.Origin.Y + MathF.Sin(a * 1.3f) * 0.25f,
                        l.Origin.Z + MathF.Sin(a) * l.DriftRadius);
                    var prev = txCol.Get<TransformData>(i);
                    if (l.IsSpot != 0u)
                    {
                        var sway = Quaternion.CreateFromAxisAngle(Vector3.UnitY, a * 0.45f) *
                                   Quaternion.CreateFromAxisAngle(Vector3.UnitX, -1.25f + MathF.Sin(a) * 0.2f);
                        txCol.Set(i, prev with { Translation = pos, Rotation = new Vector4(sway.X, sway.Y, sway.Z, sway.W) });
                    }
                    else
                    {
                        txCol.Set(i, prev with { Translation = pos });
                    }
                }
            });
        });

    private static readonly SystemDefinition AnimateSunSystem = SystemDefinition.Define(
        "stress.gi.animateSun",
        on: CoreSchedules.Update,
        after: ["stress.gi.build"],
        paramsMap: new()
        {
            ["suns"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)], new QueryFilter(With: [SunOrbit])),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            var sunRot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, elapsed * 0.32f + 0.4f) *
                         Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.92f + MathF.Sin(elapsed * 0.2f) * 0.14f);
            ctx.Query("suns").ForEach((_, row) =>
            {
                var prev = row.Get(CoreComponents.Transform);
                row.Set(CoreComponents.Transform, prev with { Rotation = new Vector4(sunRot.X, sunRot.Y, sunRot.Z, sunRot.W) });
            });
        });

    private static readonly SystemDefinition HudSystem = SystemDefinition.Define(
        "stress.gi.hud",
        on: CoreSchedules.PostUpdate,
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.Res(RuntimeRes),
            ["state"] = SystemParam.Res(State),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var rt = ctx.Resource<RuntimeState>("runtime");
            var state = ctx.Resource<GiStressState>("state");
            var tier = ClampTier(state.Tier);
            var spec = Tiers[tier];
            var tsr = state.TsrEnabled != 0u ? "ON" : "OFF";
            var timing = rt.FrameMs > 0.0
                ? string.Create(CultureInfo.InvariantCulture, $" | {rt.FrameMs:F1} ms")
                : string.Empty;
            var label = string.Create(
                CultureInfo.InvariantCulture,
                $"Tier {tier} ({spec.Name}) | GI {spec.Preset} ({spec.Probes:N0}x{spec.RaysPerProbe}) | {spec.Occluders:N0} occluders | {spec.DynamicLights} lights | TSR {tsr}{timing}");
            ctx.Screen.Print(label, new ScreenPrintOptions
            {
                Key = "stress.tier",
                Duration = Optional<double?>.Some(0.0),
            });
            ctx.Screen.Print("Up/Down: tier | T: toggle TSR", new ScreenPrintOptions
            {
                Key = "stress.keys",
                Duration = Optional<double?>.Some(0.0),
                Color = new ScreenColor(0.76f, 0.92f, 1.0f),
            });
        });

    /// <summary>Extreme GI &amp; dynamic lighting benchmark: tiered DDGI cascades, moving SDF occluders, 256 dynamic lights, orbiting directional shadow, and optional TSR.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "stress.giLighting",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 480, ["height"] = 270 }),
            RenderPlugins.Default,
            ToonPlugin.Plugin,
            HostInputPlugin.Instance,
        ],
        register:
        [
            Config, Assets, Occluder, DynamicLight, SunOrbit, ToggleTsr, State, RuntimeRes,
            InputSystem, BuildSystem, AnimateOccludersSystem, AnimateLightsSystem, AnimateSunSystem, HudSystem,
        ],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.5f, 1.0f, 0.35f],
                    [3.2f, 3.0f, 2.75f],
                    [0.18f, 0.22f, 0.32f],
                    [0.06f, 0.06f, 0.07f]));
            ctx.World.InsertObjectResource(RuntimeRes, new RuntimeState
            {
                Now = () => ctx.Host.Now(),
            });
        });
}

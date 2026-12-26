using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render.Tests;

public sealed class LightingExtractTests
{
    private static App CreateApp() => App.Create(new AppOptions(
        Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, VisibilityPlugin.Plugin, LightingPlugin.Plugin],
        Host: new MinimalCpuHost()));

    [Fact]
    public async Task ExtractFromWorldDecodesXorDefaultsForAllLightAndEnvironmentComponents()
    {
        await using var app = CreateApp();
        var world = app.World;

        // Spawn every light/environment component with default (all-zero raw) fields so XOR default masks are exercised.
        var dir = world.Spawn(LightingComponents.DirectionalLight.Init());
        var point = world.Spawn(LightingComponents.PointLight.Init());
        var spot = world.Spawn(LightingComponents.SpotLight.Init());
        var sky = world.Spawn(LightingComponents.SkyEnvironment.Init());
        var post = world.Spawn(LightingComponents.PostProcess.Init());
        Assert.True(world.Alive(dir) && world.Alive(sky) && world.Alive(post));

        // Do NOT run Transform propagate yet: all GlobalTransform matrices remain all-zero,
        // verifying fallback to Transform (default identity matrix).
        var extracted = LightingComponents.ExtractFromWorld(world);

        Assert.True(extracted.OverridesLighting);
        Assert.Equal([0f, 0f, 1f], extracted.Lighting.SunDirection);
        Assert.Equal([3f, 3f, 3f], extracted.Lighting.SunColor);
        Assert.True(extracted.CastShadows);
        Assert.Equal(50f, extracted.ShadowDistance);

        // Sky ambient = ((zenith + horizon) * 0.5) * ambientIntensity (defaults: [0.16,0.34,0.72], [0.62,0.76,0.92], 1.0).
        Assert.NotNull(extracted.Sky);
        Assert.Equal(SkyMode.Procedural, extracted.Sky.Mode);
        Assert.Equal([0.16f, 0.34f, 0.72f], extracted.Sky.ZenithColor);
        Assert.Equal([0.62f, 0.76f, 0.92f], extracted.Sky.HorizonColor);
        Assert.Equal([0.14f, 0.12f, 0.10f], extracted.Sky.GroundColor);
        Assert.Equal(0.02f, extracted.Sky.SunDiscSize);
        Assert.Equal(20f, extracted.Sky.SunDiscIntensity);
        Assert.Equal(1f, extracted.Sky.AmbientIntensity);
        Assert.Equal([0.39f, 0.55f, 0.82f], extracted.Lighting.Sky.Select(static v => MathF.Round(v, 5)).ToArray());
        Assert.Equal([0.14f, 0.12f, 0.10f], extracted.Lighting.Ground);

        // PostProcess defaults.
        Assert.NotNull(extracted.PostProcess);
        Assert.Equal(TonemapOperator.PbrNeutral, extracted.PostProcess.Tonemap);
        Assert.Equal(0f, extracted.PostProcess.Exposure);
        Assert.False(extracted.PostProcess.BloomEnabled);
        Assert.Equal(1f, extracted.PostProcess.BloomThreshold);
        Assert.Equal(0.35f, extracted.PostProcess.BloomIntensity);
        Assert.Equal(0.5f, extracted.PostProcess.BloomKnee);
        Assert.Equal(FogMode.None, extracted.PostProcess.FogMode);
        Assert.Equal([0.62f, 0.74f, 0.88f], extracted.PostProcess.FogColor);
        Assert.Equal(20f, extracted.PostProcess.FogStart);
        Assert.Equal(120f, extracted.PostProcess.FogEnd);
        Assert.Equal(0.015f, extracted.PostProcess.FogDensity);
        Assert.Equal(0f, extracted.PostProcess.VignetteIntensity);
        Assert.Equal(0.5f, extracted.PostProcess.VignetteSmoothness);
        Assert.False(extracted.PostProcess.AutoExposure);
        Assert.Equal(-4f, extracted.PostProcess.AutoExposureMinEv);
        Assert.Equal(6f, extracted.PostProcess.AutoExposureMaxEv);
        Assert.Equal(3f, extracted.PostProcess.AutoExposureSpeedUp);
        Assert.Equal(1.5f, extracted.PostProcess.AutoExposureSpeedDown);
        Assert.False(extracted.PostProcess.AoEnabled);
        Assert.Equal(0.75f, extracted.PostProcess.AoRadius);
        Assert.Equal(1f, extracted.PostProcess.AoIntensity);
        Assert.Equal(1.5f, extracted.PostProcess.AoPower);

        // Dynamic lights (point + spot), by Entity.
        Assert.Equal(2, extracted.LightCount);
        Assert.True(point.Raw < spot.Raw);
        AssertRecord(extracted.Lights, 0, [0f, 0f, 0f, 10f, 0f, -1f, 0f, 1f, 10f, 10f, 10f, 1f, 1f, 0f, 0f, 0f]);
        AssertRecord(extracted.Lights, 1, [0f, 0f, 0f, 15f, 0f, 0f, -1f, 2f, 20f, 20f, 20f, MathF.Cos(0.35f), MathF.Cos(0.55f), 0f, 0f, 0f]);
    }

    /// <summary>One 64-byte record: position, range | direction, kind | color, cos(inner) | cos(outer), shadow slot, bias, span.</summary>
    private static void AssertRecord(byte[] lights, int index, float[] expected)
    {
        for (var i = 0; i < 16; i++)
        {
            var actual = BitConverter.ToSingle(lights, 16 + index * 64 + i * 4);
            Assert.True(MathF.Abs(expected[i] - actual) < 1e-5f, $"Light {index}, float {i}: expected {expected[i]}, got {actual}.");
        }
    }

    [Fact]
    public async Task ExtractFromWorldPacksCustomTransformsExtraDirectionalVisibilityAndVolumesIdentically()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var world = app.World;

        // Primary directional rotated 90 deg about Y: local +Z maps to world +X.
        var qYaw90 = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        var dirPrimary = world.Spawn(
            CoreComponents.Transform.Init(("rotation", new[] { qYaw90.X, qYaw90.Y, qYaw90.Z, qYaw90.W })),
            LightingComponents.DirectionalLight.Init(
                ("color", new[] { 1f, 0.5f, 0.25f }),
                ("intensity", 4f),
                ("castShadows", 0u),
                ("shadowDistance", 120f)));

        // Secondary directional packed into dynamic buffer.
        var qPitchNeg90 = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.5f);
        var dirExtra = world.Spawn(
            CoreComponents.Transform.Init(("rotation", new[] { qPitchNeg90.X, qPitchNeg90.Y, qPitchNeg90.Z, qPitchNeg90.W })),
            LightingComponents.DirectionalLight.Init(
                ("color", new[] { 0.2f, 0.4f, 0.8f }),
                ("intensity", 2f)));

        // Hidden directional (must be ignored).
        world.Spawn(
            LightingComponents.DirectionalLight.Init(("intensity", 99f)),
            VisibilityComponents.Visibility.Init(("mode", "hidden")));

        // Translated point light + zero-intensity point light (skipped).
        var point = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 3f, 4f, -5f })),
            LightingComponents.PointLight.Init(
                ("color", new[] { 0.5f, 1f, 0.25f }),
                ("intensity", 8f),
                ("range", 25f)));
        world.Spawn(LightingComponents.PointLight.Init(("intensity", 0f), ("range", 10f)));

        // Render-hidden point light (skipped via RenderHiddenState).
        var renderHiddenPoint = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 9f, 9f, 9f })),
            LightingComponents.PointLight.Init(("intensity", 50f), ("range", 30f)));
        world.InsertObjectResource(
            VisibilityComponents.RenderHidden,
            new RenderHiddenState(new HashSet<Entity> { renderHiddenPoint }, Only: false, Version: 1));

        // Rotated & translated spot light with swapped inner > outer angle (clamped via min/max + 1e-4f).
        var spot = world.Spawn(
            CoreComponents.Transform.Init(
                ("translation", new[] { -2f, 6f, 1f }),
                ("rotation", new[] { qYaw90.X, qYaw90.Y, qYaw90.Z, qYaw90.W })),
            LightingComponents.SpotLight.Init(
                ("color", new[] { 1f, 0.2f, 0.1f }),
                ("intensity", 12f),
                ("range", 18f),
                ("innerAngle", 0.6f),
                ("outerAngle", 0.4f)));

        // Base sky + base post + local box volume with default halfExtents (1,1,1) XOR mask.
        world.Spawn(LightingComponents.SkyEnvironment.Init(
            ("mode", "gradient"),
            ("zenithColor", new[] { 0.1f, 0.2f, 0.3f }),
            ("horizonColor", new[] { 0.3f, 0.4f, 0.5f }),
            ("groundColor", new[] { 0.05f, 0.05f, 0.05f }),
            ("ambientIntensity", 2f)));
        world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
            VolumeComponents.Volume.Init(("priority", 5), ("weight", 0.5f)),
            LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0.9f, 0.8f, 0.7f }),
                ("ambientIntensity", 4f)));

        world.Spawn(LightingComponents.PostProcess.Init(
            ("tonemap", "reinhard"),
            ("exposure", 1.0f),
            ("bloomEnabled", 1u),
            ("fogMode", "exp2"),
            ("fogColor", new[] { 0.2f, 0.3f, 0.4f }),
            ("fogStart", 10f),
            ("fogEnd", 80f),
            ("fogDensity", 0.05f),
            ("vignetteIntensity", 0.4f),
            ("vignetteSmoothness", 0.8f),
            ("autoExposure", 0u),
            ("autoExposureMinEv", -2f),
            ("autoExposureMaxEv", 4f),
            ("autoExposureSpeedUp", 2f),
            ("autoExposureSpeedDown", 1f),
            ("aoEnabled", 0u),
            ("aoRadius", 0.5f),
            ("aoIntensity", 0.8f),
            ("aoPower", 1.0f)));
        world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
            VolumeComponents.Volume.Init(("priority", 5), ("weight", 0.5f)),
            LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 3.0f),
                ("fogMode", "linear"),
                ("autoExposure", 1u),
                ("autoExposureMinEv", -6f),
                ("autoExposureMaxEv", 8f),
                ("autoExposureSpeedUp", 6f),
                ("autoExposureSpeedDown", 3f),
                ("aoEnabled", 1u),
                ("aoRadius", 1.5f),
                ("aoIntensity", 1.6f),
                ("aoPower", 2.0f)));

        app.Step(1.0 / 60.0);

        var dirExtraMat = (float[])world.Get(dirExtra, CoreComponents.GlobalTransform)!["matrix"]!;
        var dirExtraToward = Vector3.Normalize(new Vector3(dirExtraMat[2], dirExtraMat[6], dirExtraMat[10]));
        var spotMat = (float[])world.Get(spot, CoreComponents.GlobalTransform)!["matrix"]!;
        var spotEmit = Vector3.Normalize(new Vector3(-spotMat[2], -spotMat[6], -spotMat[10]));

        // Sample inside the box volume centered at (10, 0, 0) with default halfExtents (1, 1, 1).
        var extracted = LightingComponents.ExtractFromWorld(world, cameraPosition: new Vector3(10.5f, 0f, 0f));

        Assert.True(dirPrimary.Raw < dirExtra.Raw);
        Assert.Equal([1f, 0f, 0f], extracted.Lighting.SunDirection.Select(static v => MathF.Round(v, 5)).ToArray());
        Assert.Equal([4f, 2f, 1f], extracted.Lighting.SunColor);
        Assert.False(extracted.CastShadows);
        Assert.Equal(120f, extracted.ShadowDistance);

        Assert.Equal(3, extracted.LightCount);
        Assert.True(dirExtra.Raw < point.Raw && point.Raw < spot.Raw);
        AssertRecord(extracted.Lights, 0, [0f, 0f, 0f, 0f, dirExtraToward.X, dirExtraToward.Y, dirExtraToward.Z, 0f, 0.4f, 0.8f, 1.6f, 1f, 1f, 0f, 0f, 0f]);
        AssertRecord(extracted.Lights, 1, [3f, 4f, -5f, 25f, 0f, -1f, 0f, 1f, 4f, 8f, 2f, 1f, 1f, 0f, 0f, 0f]);
        AssertRecord(extracted.Lights, 2, [-2f, 6f, 1f, 18f, spotEmit.X, spotEmit.Y, spotEmit.Z, 2f, 12f, 2.4f, 1.2f, MathF.Cos(0.4f), MathF.Cos(0.4f + 1e-4f), 0f, 0f, 0f]);

        // The bake reads the same lights, the sun first.
        var baked = LightingComponents.ReadIllumination(world, viewpoint: null).Lights;
        Assert.Equal(dirPrimary.Raw, baked[0].Entity);
        Assert.Equal(extracted.LightCount, baked.Count - 1);
        for (var i = 1; i < baked.Count; i++)
        {
            var l = baked[i];
            AssertRecord(extracted.Lights, i - 1,
            [
                l.Position.X, l.Position.Y, l.Position.Z, l.Range, l.Direction.X, l.Direction.Y, l.Direction.Z, l.Kind,
                l.Color.X, l.Color.Y, l.Color.Z, l.CosInner, l.CosOuter, 0f, 0f, 0f,
            ]);
        }

        // Blended Sky (w = 0.5 => selects volume mode Solid, averages zenith [0.1,0.2,0.3] and [0.9,0.8,0.7] => [0.5,0.5,0.5]).
        Assert.NotNull(extracted.Sky);
        Assert.Equal(SkyMode.Solid, extracted.Sky.Mode);
        Assert.Equal([0.5f, 0.5f, 0.5f], extracted.Sky.ZenithColor.Select(static v => MathF.Round(v, 5)).ToArray());
        Assert.Equal(3f, extracted.Sky.AmbientIntensity, 5);

        // Blended PostProcess (w = 0.5 => None tonemap, exposure 2.0, Linear fog, default bloomEnabled=false on volume).
        Assert.NotNull(extracted.PostProcess);
        Assert.Equal(TonemapOperator.None, extracted.PostProcess.Tonemap);
        Assert.Equal(2f, extracted.PostProcess.Exposure, 5);
        Assert.Equal(FogMode.Linear, extracted.PostProcess.FogMode);
        Assert.True(extracted.PostProcess.AutoExposure);
        Assert.Equal(-4f, extracted.PostProcess.AutoExposureMinEv, 5);
        Assert.Equal(6f, extracted.PostProcess.AutoExposureMaxEv, 5);
        Assert.Equal(4f, extracted.PostProcess.AutoExposureSpeedUp, 5);
        Assert.Equal(2f, extracted.PostProcess.AutoExposureSpeedDown, 5);
        Assert.True(extracted.PostProcess.AoEnabled);
        Assert.Equal(1.0f, extracted.PostProcess.AoRadius, 5);
        Assert.Equal(1.2f, extracted.PostProcess.AoIntensity, 5);
        Assert.Equal(1.5f, extracted.PostProcess.AoPower, 5);

        // Second extraction reuses byte[] reference when unchanged.
        var second = LightingComponents.ExtractFromWorld(world, extracted, cameraPosition: new Vector3(10.5f, 0f, 0f));
        Assert.Same(extracted.Lights, second.Lights);
    }

    [Fact]
    public async Task IdleStepKeepsExtractedLightingAndWorldRevision_AndALightChangeReplacesIt()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var world = app.World;
        var light = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })),
            LightingComponents.PointLight.Init(("intensity", 5f), ("range", 12f)));
        world.Spawn(LightingComponents.SkyEnvironment.Init(), LightingComponents.PostProcess.Init());
        app.Step(1.0 / 60.0);

        var before = world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting);
        var revision = world.Revision;
        app.Step(1.0 / 60.0);
        Assert.Same(before, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
        Assert.Equal(revision, world.Revision);

        world.Insert(light, LightingComponents.PointLight.Init(("intensity", 7f), ("range", 12f)));
        app.Step(1.0 / 60.0);
        Assert.NotSame(before, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
    }

    [Fact]
    public async Task AutoExposurePostProcessChangeReplacesExtractedLightingAndReportsLightingInfoAndDeltaTime()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var world = app.World;
        var post = world.Spawn(LightingComponents.PostProcess.Init(
            ("autoExposure", 1u),
            ("autoExposureMinEv", -3f),
            ("autoExposureMaxEv", 5f),
            ("autoExposureSpeedUp", 4f),
            ("autoExposureSpeedDown", 2f)));
        app.Step(1.0 / 30.0);

        var inputs = SceneLightingResources.FromWorld(world);
        Assert.Equal(1f / 30f, inputs.DeltaTime, 5);

        var before = world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting);
        var rev = world.Revision;
        app.Step(1.0 / 30.0);
        Assert.Same(before, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
        Assert.Equal(rev, world.Revision);

        var infoMethod = app.Registry.GetEntry(Icicle.Core.Protocol.InspectionMethodDefinition.Kind, "render.lighting_info")!.Value;
        var info = (System.Text.Json.Nodes.JsonObject?)await infoMethod.InvokeAsync(
            new System.Text.Json.Nodes.JsonObject(),
            new Icicle.Core.Protocol.InspectionContext(app, new Icicle.Core.Protocol.InspectionConnection()));
        var pp = info!["postProcess"]!.AsObject();
        Assert.True(pp["autoExposure"]!.GetValue<bool>());
        Assert.Equal(-3f, pp["autoExposureMinEv"]!.GetValue<float>(), 5);
        Assert.Equal(5f, pp["autoExposureMaxEv"]!.GetValue<float>(), 5);
        Assert.Equal(4f, pp["autoExposureSpeedUp"]!.GetValue<float>(), 5);
        Assert.Equal(2f, pp["autoExposureSpeedDown"]!.GetValue<float>(), 5);

        world.Insert(post, LightingComponents.PostProcess.Init(
            ("autoExposure", 1u),
            ("autoExposureMinEv", -5f),
            ("autoExposureMaxEv", 5f),
            ("autoExposureSpeedUp", 4f),
            ("autoExposureSpeedDown", 2f)));
        app.Step(1.0 / 30.0);
        Assert.NotSame(before, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
        Assert.Equal(-5f, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!.PostProcess!.AutoExposureMinEv);
    }

    [Fact]
    public async Task AoPostProcessChangeReplacesExtractedLightingAndReportsLightingInfo()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var world = app.World;
        var post = world.Spawn(LightingComponents.PostProcess.Init(
            ("aoEnabled", 1u),
            ("aoRadius", 1.25f),
            ("aoIntensity", 1.4f),
            ("aoPower", 2.0f)));
        app.Step(1.0 / 60.0);

        var before = world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting);
        var rev = world.Revision;
        app.Step(1.0 / 60.0);
        Assert.Same(before, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
        Assert.Equal(rev, world.Revision);

        var infoMethod = app.Registry.GetEntry(Icicle.Core.Protocol.InspectionMethodDefinition.Kind, "render.lighting_info")!.Value;
        var info = (System.Text.Json.Nodes.JsonObject?)await infoMethod.InvokeAsync(
            new System.Text.Json.Nodes.JsonObject(),
            new Icicle.Core.Protocol.InspectionContext(app, new Icicle.Core.Protocol.InspectionConnection()));
        var pp = info!["postProcess"]!.AsObject();
        Assert.True(pp["aoEnabled"]!.GetValue<bool>());
        Assert.Equal(1.25f, pp["aoRadius"]!.GetValue<float>(), 5);
        Assert.Equal(1.4f, pp["aoIntensity"]!.GetValue<float>(), 5);
        Assert.Equal(2.0f, pp["aoPower"]!.GetValue<float>(), 5);

        world.Insert(post, LightingComponents.PostProcess.Init(
            ("aoEnabled", 1u),
            ("aoRadius", 0.6f),
            ("aoIntensity", 1.4f),
            ("aoPower", 2.0f)));
        app.Step(1.0 / 60.0);
        Assert.NotSame(before, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
        Assert.Equal(0.6f, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!.PostProcess!.AoRadius);
    }

    [Fact]
    public async Task ScaledAndFlattenedLightsKeepUnitDirections()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        ComponentInit Scaled(float z) => CoreComponents.Transform.Init(
            ("rotation", new[] { MathF.Sin(MathF.PI / 4f), 0f, 0f, MathF.Cos(MathF.PI / 4f) }),
            ("scale", new[] { 1f, 1f, z }));
        app.World.Spawn(LightingComponents.DirectionalLight.Init());
        app.World.Spawn(Scaled(5f), LightingComponents.DirectionalLight.Init());
        app.World.Spawn(Scaled(0f), LightingComponents.DirectionalLight.Init());
        app.World.Spawn(Scaled(5f), LightingComponents.SpotLight.Init());
        app.World.Spawn(Scaled(0f), LightingComponents.SpotLight.Init());
        app.Step(1.0 / 60.0);

        var lights = LightingComponents.ExtractFromWorld(app.World).Lights;
        Vector3 DirAt(int i) => new(MemoryMarshal.Cast<byte, float>(lights.AsSpan(16 + i * 64 + 16, 12)));
        // Local +Z, turned 90 degrees about X, points down; a light scaled flat has no direction and gets the default one.
        Assert.True(Vector3.Distance(-Vector3.UnitY, DirAt(0)) < 1e-5f, $"{DirAt(0)}");
        Assert.Equal(Vector3.UnitY, DirAt(1));
        Assert.True(Vector3.Distance(Vector3.UnitY, DirAt(2)) < 1e-5f, $"{DirAt(2)}");
        Assert.Equal(-Vector3.UnitY, DirAt(3));
    }

    [Fact]
    public async Task LocalShadowAllocationEncodesSlotAndBias_AndEnforces64TileCap()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var world = app.World;

        // Default PointLight + SpotLight have castShadows == 0 -> empty LocalShadowCasters and zeroed spot_outer.yz.
        var defaultPoint = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })),
            LightingComponents.PointLight.Init());
        var defaultSpot = world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { -1f, 4f, 0f })),
            LightingComponents.SpotLight.Init());
        app.Step(1.0 / 60.0);

        var idleExtracted = LightingComponents.ExtractFromWorld(world);
        Assert.Empty(idleExtracted.LocalShadowCasters);
        for (var i = 0; i < idleExtracted.LightCount; i++)
        {
            var off = 16 + i * 64;
            Assert.Equal(0u, BitConverter.ToUInt32(idleExtracted.Lights, off + 52)); // spot_outer.y
            Assert.Equal(0f, BitConverter.ToSingle(idleExtracted.Lights, off + 56)); // spot_outer.z
        }

        // Enable shadows on SpotLight (1 tile) and PointLight (6 tiles) with custom shadowBias.
        world.Insert(defaultPoint, LightingComponents.PointLight.Init(
            ("intensity", 12f),
            ("range", 10f),
            ("castShadows", 1u),
            ("shadowBias", 0.004f)));
        world.Insert(defaultSpot, LightingComponents.SpotLight.Init(
            ("intensity", 18f),
            ("range", 15f),
            ("outerAngle", 0.6f),
            ("castShadows", 1u),
            ("shadowBias", 0.003f)));
        app.Step(1.0 / 60.0);

        var extracted = world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!;
        Assert.Equal(2, extracted.LocalShadowCasters.Count);
        // defaultPoint has lower entity Raw than defaultSpot -> point gets tiles [0..5] (slot=1), spot gets tile [6] (slot=7).
        Assert.True(defaultPoint.Raw < defaultSpot.Raw);
        Assert.Equal(LightingComponents.KindPoint, extracted.LocalShadowCasters[0].Light.Kind);
        Assert.Equal(0, extracted.LocalShadowCasters[0].TileBase);
        Assert.Equal(6, extracted.LocalShadowCasters[0].TileCount);
        Assert.Equal(0.004f, extracted.LocalShadowCasters[0].Light.ShadowBias, 6);
        Assert.Equal(LightingComponents.KindSpot, extracted.LocalShadowCasters[1].Light.Kind);
        Assert.Equal(6, extracted.LocalShadowCasters[1].TileBase);
        Assert.Equal(1, extracted.LocalShadowCasters[1].TileCount);
        Assert.Equal(0.003f, extracted.LocalShadowCasters[1].Light.ShadowBias, 6);

        // Verify packed spot_outer.yz matches tileBase + 1 and bias.
        Assert.Equal(1u, BitConverter.ToUInt32(extracted.Lights, 16 + 0 * 64 + 52));
        Assert.Equal(0.004f, BitConverter.ToSingle(extracted.Lights, 16 + 0 * 64 + 56), 6);
        Assert.Equal(7u, BitConverter.ToUInt32(extracted.Lights, 16 + 1 * 64 + 52));
        Assert.Equal(0.003f, BitConverter.ToSingle(extracted.Lights, 16 + 1 * 64 + 56), 6);

        // Idle step with active local shadow casters must not replace ExtractedLightingData or bump World.Revision.
        var rev = world.Revision;
        app.Step(1.0 / 60.0);
        Assert.Same(extracted, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));
        Assert.Equal(rev, world.Revision);

        // Changing shadowBias must replace ExtractedLightingData.
        world.Insert(defaultSpot, LightingComponents.SpotLight.Init(
            ("intensity", 18f),
            ("range", 15f),
            ("outerAngle", 0.6f),
            ("castShadows", 1u),
            ("shadowBias", 0.006f)));
        app.Step(1.0 / 60.0);
        Assert.NotSame(extracted, world.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting));

        // Deterministic 64-tile cap: spawn 10 more PointLights (total 11 PointLights = 66 tiles) + 2 SpotLights.
        for (var k = 0; k < 10; k++)
        {
            world.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { (float)k, 2f, 0f })),
                LightingComponents.PointLight.Init(("intensity", 5f), ("range", 8f), ("castShadows", 1u)));
        }
        world.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 3f, 2f })),
            LightingComponents.SpotLight.Init(("intensity", 5f), ("range", 8f), ("castShadows", 1u)));
        app.Step(1.0 / 60.0);

        var capped = LightingComponents.ExtractFromWorld(world);
        var totalTiles = capped.LocalShadowCasters.Sum(static c => c.TileCount);
        Assert.True(totalTiles <= LocalShadowAtlas.MaxTiles,
            $"Total tiles {totalTiles} must never exceed {LocalShadowAtlas.MaxTiles}.");
        // 1 Point (6) + 1 Spot (1) + 9 Points (54) + 1 Spot (1) = 62 tiles; 11th Point (would need 6 -> 67 > 64) skipped!
        Assert.Equal(62, totalTiles);
        Assert.Equal(12, capped.LocalShadowCasters.Count);
        // The skipped 11th PointLight (index 11 in sorted entity order) must have shadow_slot == 0 in the packed buffer.
        Assert.Equal(0u, BitConverter.ToUInt32(capped.Lights, 16 + 11 * 64 + 52));
        // The trailing SpotLight (index 12) fits into tile 61 (shadow_slot = 62).
        Assert.Equal(62u, BitConverter.ToUInt32(capped.Lights, 16 + 12 * 64 + 52));
    }

    [Fact]
    public async Task AChildThatPropagationHasNotReachedIsExtractedWhereItsParentPutsIt()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var world = app.World;
        var parent = world.Spawn(CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        ComponentInit[] Child(float x) =>
            [CoreComponents.Transform.Init(("translation", new[] { x, 0f, 0f })), CoreComponents.ChildOf.Init(("parent", parent))];

        world.Spawn([.. Child(1f), LightingComponents.PointLight.Init(("range", 5f))]);
        world.Spawn([.. Child(2f), VolumeComponents.Volume.Init(), LightingComponents.PostProcess.Init(("exposure", 3f))]);
        world.Spawn([.. Child(2f), LightingComponents.ReflectionProbe.Init()]);
        var extracted = LightingComponents.ExtractFromWorld(world, cameraPosition: new Vector3(12f, 0f, 0f));

        Assert.Equal(11f, BitConverter.ToSingle(extracted.Lights, 16));
        Assert.Equal(3f, extracted.PostProcess?.Exposure);
        Assert.Equal(12f, Assert.Single(extracted.ReflectionProbes).WorldPosition.X);
    }

    [Fact]
    public async Task AnErrorInAResourceTheLightingReadsReachesTheCaller()
    {
        ResourceDefinition[] read =
        [
            SceneLightingResources.SceneLighting,
            VisibilityComponents.RenderHidden,
            CoreResources.Assets,
            ReflectionProbeRuntimeStore.Resource,
            RenderViews.Resource,
        ];
        foreach (var resource in read)
        {
            await using var app = CreateApp();
            await app.StartAsync();
            app.World.Spawn(VolumeComponents.Volume.Init(), LightingComponents.PostProcess.Init());
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(("mode", "hdri"), ("envMap", 1u)));
            var good = app.World.GetObjectResource<object>(resource);
            app.World.InsertObjectResource<object>(resource, "something else");
            Assert.True(
                Record.Exception(() => LightingComponents.ExtractFromWorld(app.World)) is InvalidCastException,
                $"{resource.Id} was read as if it were missing.");
            app.World.InsertObjectResource<object?>(resource, good);
        }
    }

    [Fact]
    public async Task LightsPastTheLimitAreReportedOnceWithTheirNumber()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        void SpawnLights(int count)
        {
            for (var i = 0; i < count; i++) app.World.Spawn(LightingComponents.PointLight.Init());
        }
        string[] Warnings() => app.Log.Read(minLevel: LogLevel.Warn).Records.Select(static r => r.Message).ToArray();

        SpawnLights(256);
        app.Step(1.0 / 60.0);
        Assert.Empty(Warnings());

        SpawnLights(3);
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);
        SpawnLights(1);
        app.Step(1.0 / 60.0);
        Assert.Equal(["3 of 259 lights are not drawn: a Scene draws at most 256, the first ones by Entity."], Warnings());
        Assert.Equal(256, app.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!.LightCount);
    }

    [Theory]
    [InlineData(3f, -3f, MathF.PI)]
    [InlineData(-3f, 3f, MathF.PI)]
    [InlineData(0.5f, 1.5f, 1f)]
    [InlineData(1f, 1f + 2f * MathF.Tau, 1f)]
    public void ASkyBlendTurnsTheShortWay(float from, float to, float halfway)
    {
        var angle = LightingComponents.BlendSky(
            SkySettings.Default with { EnvRotation = from },
            SkySettings.Default with { EnvRotation = to },
            0.5f).EnvRotation;
        Assert.Equal(MathF.Cos(halfway), MathF.Cos(angle), 4);
        Assert.Equal(MathF.Sin(halfway), MathF.Sin(angle), 4);
    }

    private sealed class MinimalCpuHost : IHost
    {
        public string Name => "test-cpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }
}

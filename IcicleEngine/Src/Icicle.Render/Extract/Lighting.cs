using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Features;
using Icicle.Render.Gi;

namespace Icicle.Render.Extract;

/// <summary>Single dynamic light ready to pack into the GPU <c>LightBuffer</c> (64 bytes per entry).</summary>
public readonly record struct PackedLight(
    uint Kind,
    Vector3 Position,
    float Range,
    Vector3 Direction,
    Vector3 Color,
    float CosInner,
    float CosOuter,
    uint ShadowSlot = 0u,
    float ShadowBias = 0f,
    float ShadowTexelPerMeter = 0f);

/// <summary>Light, sky, and post-processing ECS components plus deterministic extraction with <see cref="VolumeMath"/> blending.</summary>
public static class LightingComponents
{
    public const int MaxDynamicLights = 256;
    public const int MaxLocalShadowTiles = 64;
    public const int DefaultShadowMapSize = 2048;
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
            ("range", FieldSchema.F32.Default(10f).Bounds(0.01, 1000).Animatable()),
            ("castShadows", FieldSchema.U32.Default(0u)),
            ("shadowBias", FieldSchema.F32.Default(0.002f).Bounds(0, 0.1))),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition SpotLight { get; } = ComponentDefinition.Define(
        "icicle.SpotLight",
        ComponentSchema.Create(
            ("color", FieldSchema.Vec3f.Color().Default(new[] { 1f, 1f, 1f }).Animatable()),
            ("intensity", FieldSchema.F32.Default(20f).Bounds(0, 10000).Animatable()),
            ("range", FieldSchema.F32.Default(15f).Bounds(0.01, 1000).Animatable()),
            ("innerAngle", FieldSchema.F32.Default(0.35f).Bounds(0, 1.55).Animatable()),
            ("outerAngle", FieldSchema.F32.Default(0.55f).Bounds(0.01, 1.56).Animatable()),
            ("castShadows", FieldSchema.U32.Default(0u)),
            ("shadowBias", FieldSchema.F32.Default(0.002f).Bounds(0, 0.1))),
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
            ("vignetteSmoothness", FieldSchema.F32.Default(0.5f).Bounds(0.01, 1)),
            ("autoExposure", FieldSchema.U32.Default(0u)),
            ("autoExposureMinEv", FieldSchema.F32.Default(-4f).Bounds(-12, 12).Animatable()),
            ("autoExposureMaxEv", FieldSchema.F32.Default(6f).Bounds(-12, 16).Animatable()),
            ("autoExposureSpeedUp", FieldSchema.F32.Default(3f).Bounds(0.01, 20).Animatable()),
            ("autoExposureSpeedDown", FieldSchema.F32.Default(1.5f).Bounds(0.01, 20).Animatable()),
            ("aoEnabled", FieldSchema.U32.Default(0u)),
            ("aoRadius", FieldSchema.F32.Default(0.75f).Bounds(0.05, 10).Animatable()),
            ("aoIntensity", FieldSchema.F32.Default(1f).Bounds(0, 4).Animatable()),
            ("aoPower", FieldSchema.F32.Default(1.5f).Bounds(0.25, 8).Animatable())),
        requires: [VisibilityComponents.InheritedVisibility]);

    public static ComponentDefinition ReflectionProbe { get; } = ComponentDefinition.Define(
        "icicle.ReflectionProbe",
        ComponentSchema.Create(
            ("envMap", FieldSchema.AssetRef("icicle.envMap")),
            ("halfExtents", FieldSchema.Vec3f.Default(new[] { 5f, 5f, 5f })),
            ("blendDistance", FieldSchema.F32.Default(1f).Bounds(0, 100)),
            ("boxProjection", FieldSchema.U32.Default(1u)),
            ("intensity", FieldSchema.F32.Default(1f).Bounds(0, 10).Animatable()),
            ("priority", FieldSchema.I32.Default(0)),
            ("captureOffset", FieldSchema.Vec3f.Default(new[] { 0f, 0f, 0f }))),
        requires: [CoreComponents.Transform, VisibilityComponents.InheritedVisibility]);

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

    private static readonly QuerySpec ReflectionProbeQuerySpec = new(
    [
        QueryTerm.Read(ReflectionProbe),
        QueryTerm.Read(CoreComponents.GlobalTransform),
        QueryTerm.Read(VisibilityComponents.InheritedVisibility),
    ]);

    private static readonly int VisStateOff = VisibilityComponents.InheritedVisibility.Schema.GetField("state").WordOffset;
    private static readonly int GtMatrixOff = CoreComponents.GlobalTransform.Schema.GetField("matrix").WordOffset;

    private static readonly int DirColorOff = DirectionalLight.Schema.GetField("color").WordOffset;
    private static readonly uint[] DirColorMask = DirectionalLight.Schema.GetField("color").Field.Mask!;
    private static readonly int DirIntensityOff = DirectionalLight.Schema.GetField("intensity").WordOffset;
    private static readonly uint DirIntensityMask = DirectionalLight.Schema.GetField("intensity").Field.Mask![0];
    private static readonly int DirCastShadowsOff = DirectionalLight.Schema.GetField("castShadows").WordOffset;
    private static readonly uint DirCastShadowsMask = DirectionalLight.Schema.GetField("castShadows").Field.Mask![0];
    private static readonly int DirShadowDistOff = DirectionalLight.Schema.GetField("shadowDistance").WordOffset;
    private static readonly uint DirShadowDistMask = DirectionalLight.Schema.GetField("shadowDistance").Field.Mask![0];

    private static readonly int PointColorOff = PointLight.Schema.GetField("color").WordOffset;
    private static readonly uint[] PointColorMask = PointLight.Schema.GetField("color").Field.Mask!;
    private static readonly int PointIntensityOff = PointLight.Schema.GetField("intensity").WordOffset;
    private static readonly uint PointIntensityMask = PointLight.Schema.GetField("intensity").Field.Mask![0];
    private static readonly int PointRangeOff = PointLight.Schema.GetField("range").WordOffset;
    private static readonly uint PointRangeMask = PointLight.Schema.GetField("range").Field.Mask![0];
    private static readonly int PointCastShadowsOff = PointLight.Schema.GetField("castShadows").WordOffset;
    private static readonly uint PointCastShadowsMask = PointLight.Schema.GetField("castShadows").Field.Mask![0];
    private static readonly int PointShadowBiasOff = PointLight.Schema.GetField("shadowBias").WordOffset;
    private static readonly uint PointShadowBiasMask = PointLight.Schema.GetField("shadowBias").Field.Mask![0];

    private static readonly int SpotColorOff = SpotLight.Schema.GetField("color").WordOffset;
    private static readonly uint[] SpotColorMask = SpotLight.Schema.GetField("color").Field.Mask!;
    private static readonly int SpotIntensityOff = SpotLight.Schema.GetField("intensity").WordOffset;
    private static readonly uint SpotIntensityMask = SpotLight.Schema.GetField("intensity").Field.Mask![0];
    private static readonly int SpotRangeOff = SpotLight.Schema.GetField("range").WordOffset;
    private static readonly uint SpotRangeMask = SpotLight.Schema.GetField("range").Field.Mask![0];
    private static readonly int SpotInnerOff = SpotLight.Schema.GetField("innerAngle").WordOffset;
    private static readonly uint SpotInnerMask = SpotLight.Schema.GetField("innerAngle").Field.Mask![0];
    private static readonly int SpotOuterOff = SpotLight.Schema.GetField("outerAngle").WordOffset;
    private static readonly uint SpotOuterMask = SpotLight.Schema.GetField("outerAngle").Field.Mask![0];
    private static readonly int SpotCastShadowsOff = SpotLight.Schema.GetField("castShadows").WordOffset;
    private static readonly uint SpotCastShadowsMask = SpotLight.Schema.GetField("castShadows").Field.Mask![0];
    private static readonly int SpotShadowBiasOff = SpotLight.Schema.GetField("shadowBias").WordOffset;
    private static readonly uint SpotShadowBiasMask = SpotLight.Schema.GetField("shadowBias").Field.Mask![0];

    private static readonly int SkyModeOff = SkyEnvironment.Schema.GetField("mode").WordOffset;
    private static readonly int SkyZenithOff = SkyEnvironment.Schema.GetField("zenithColor").WordOffset;
    private static readonly uint[] SkyZenithMask = SkyEnvironment.Schema.GetField("zenithColor").Field.Mask!;
    private static readonly int SkyHorizonOff = SkyEnvironment.Schema.GetField("horizonColor").WordOffset;
    private static readonly uint[] SkyHorizonMask = SkyEnvironment.Schema.GetField("horizonColor").Field.Mask!;
    private static readonly int SkyGroundOff = SkyEnvironment.Schema.GetField("groundColor").WordOffset;
    private static readonly uint[] SkyGroundMask = SkyEnvironment.Schema.GetField("groundColor").Field.Mask!;
    private static readonly int SkySunSizeOff = SkyEnvironment.Schema.GetField("sunDiscSize").WordOffset;
    private static readonly uint SkySunSizeMask = SkyEnvironment.Schema.GetField("sunDiscSize").Field.Mask![0];
    private static readonly int SkySunIntOff = SkyEnvironment.Schema.GetField("sunDiscIntensity").WordOffset;
    private static readonly uint SkySunIntMask = SkyEnvironment.Schema.GetField("sunDiscIntensity").Field.Mask![0];
    private static readonly int SkyAmbientOff = SkyEnvironment.Schema.GetField("ambientIntensity").WordOffset;
    private static readonly uint SkyAmbientMask = SkyEnvironment.Schema.GetField("ambientIntensity").Field.Mask![0];
    private static readonly int SkyEnvMapOff = SkyEnvironment.Schema.GetField("envMap").WordOffset;
    private static readonly int SkyEnvRotationOff = SkyEnvironment.Schema.GetField("envRotation").WordOffset;
    private static readonly uint SkyEnvRotationMask = SkyEnvironment.Schema.GetField("envRotation").Field.Mask![0];

    private static readonly int PostTonemapOff = PostProcess.Schema.GetField("tonemap").WordOffset;
    private static readonly int PostExposureOff = PostProcess.Schema.GetField("exposure").WordOffset;
    private static readonly uint PostExposureMask = PostProcess.Schema.GetField("exposure").Field.Mask![0];
    private static readonly int PostBloomEnabledOff = PostProcess.Schema.GetField("bloomEnabled").WordOffset;
    private static readonly uint PostBloomEnabledMask = PostProcess.Schema.GetField("bloomEnabled").Field.Mask![0];
    private static readonly int PostBloomThresholdOff = PostProcess.Schema.GetField("bloomThreshold").WordOffset;
    private static readonly uint PostBloomThresholdMask = PostProcess.Schema.GetField("bloomThreshold").Field.Mask![0];
    private static readonly int PostBloomIntensityOff = PostProcess.Schema.GetField("bloomIntensity").WordOffset;
    private static readonly uint PostBloomIntensityMask = PostProcess.Schema.GetField("bloomIntensity").Field.Mask![0];
    private static readonly int PostBloomKneeOff = PostProcess.Schema.GetField("bloomKnee").WordOffset;
    private static readonly uint PostBloomKneeMask = PostProcess.Schema.GetField("bloomKnee").Field.Mask![0];
    private static readonly int PostFogModeOff = PostProcess.Schema.GetField("fogMode").WordOffset;
    private static readonly int PostFogColorOff = PostProcess.Schema.GetField("fogColor").WordOffset;
    private static readonly uint[] PostFogColorMask = PostProcess.Schema.GetField("fogColor").Field.Mask!;
    private static readonly int PostFogStartOff = PostProcess.Schema.GetField("fogStart").WordOffset;
    private static readonly uint PostFogStartMask = PostProcess.Schema.GetField("fogStart").Field.Mask![0];
    private static readonly int PostFogEndOff = PostProcess.Schema.GetField("fogEnd").WordOffset;
    private static readonly uint PostFogEndMask = PostProcess.Schema.GetField("fogEnd").Field.Mask![0];
    private static readonly int PostFogDensityOff = PostProcess.Schema.GetField("fogDensity").WordOffset;
    private static readonly uint PostFogDensityMask = PostProcess.Schema.GetField("fogDensity").Field.Mask![0];
    private static readonly int PostVigIntOff = PostProcess.Schema.GetField("vignetteIntensity").WordOffset;
    private static readonly uint PostVigIntMask = PostProcess.Schema.GetField("vignetteIntensity").Field.Mask![0];
    private static readonly int PostVigSmoothOff = PostProcess.Schema.GetField("vignetteSmoothness").WordOffset;
    private static readonly uint PostVigSmoothMask = PostProcess.Schema.GetField("vignetteSmoothness").Field.Mask![0];
    private static readonly int PostAutoExposureOff = PostProcess.Schema.GetField("autoExposure").WordOffset;
    private static readonly uint PostAutoExposureMask = PostProcess.Schema.GetField("autoExposure").Field.Mask![0];
    private static readonly int PostAutoExpMinEvOff = PostProcess.Schema.GetField("autoExposureMinEv").WordOffset;
    private static readonly uint PostAutoExpMinEvMask = PostProcess.Schema.GetField("autoExposureMinEv").Field.Mask![0];
    private static readonly int PostAutoExpMaxEvOff = PostProcess.Schema.GetField("autoExposureMaxEv").WordOffset;
    private static readonly uint PostAutoExpMaxEvMask = PostProcess.Schema.GetField("autoExposureMaxEv").Field.Mask![0];
    private static readonly int PostAutoExpUpOff = PostProcess.Schema.GetField("autoExposureSpeedUp").WordOffset;
    private static readonly uint PostAutoExpUpMask = PostProcess.Schema.GetField("autoExposureSpeedUp").Field.Mask![0];
    private static readonly int PostAutoExpDownOff = PostProcess.Schema.GetField("autoExposureSpeedDown").WordOffset;
    private static readonly uint PostAutoExpDownMask = PostProcess.Schema.GetField("autoExposureSpeedDown").Field.Mask![0];
    private static readonly int PostAoEnabledOff = PostProcess.Schema.GetField("aoEnabled").WordOffset;
    private static readonly uint PostAoEnabledMask = PostProcess.Schema.GetField("aoEnabled").Field.Mask![0];
    private static readonly int PostAoRadiusOff = PostProcess.Schema.GetField("aoRadius").WordOffset;
    private static readonly uint PostAoRadiusMask = PostProcess.Schema.GetField("aoRadius").Field.Mask![0];
    private static readonly int PostAoIntensityOff = PostProcess.Schema.GetField("aoIntensity").WordOffset;
    private static readonly uint PostAoIntensityMask = PostProcess.Schema.GetField("aoIntensity").Field.Mask![0];
    private static readonly int PostAoPowerOff = PostProcess.Schema.GetField("aoPower").WordOffset;
    private static readonly uint PostAoPowerMask = PostProcess.Schema.GetField("aoPower").Field.Mask![0];

    private static readonly int VolShapeOff = VolumeComponents.Volume.Schema.GetField("shape").WordOffset;
    private static readonly int VolHeOff = VolumeComponents.Volume.Schema.GetField("halfExtents").WordOffset;
    private static readonly uint[] VolHeMask = VolumeComponents.Volume.Schema.GetField("halfExtents").Field.Mask!;
    private static readonly int VolRadiusOff = VolumeComponents.Volume.Schema.GetField("radius").WordOffset;
    private static readonly uint VolRadiusMask = VolumeComponents.Volume.Schema.GetField("radius").Field.Mask![0];
    private static readonly int VolHalfHeightOff = VolumeComponents.Volume.Schema.GetField("halfHeight").WordOffset;
    private static readonly uint VolHalfHeightMask = VolumeComponents.Volume.Schema.GetField("halfHeight").Field.Mask![0];
    private static readonly int VolPriorityOff = VolumeComponents.Volume.Schema.GetField("priority").WordOffset;
    private static readonly uint VolPriorityMask = VolumeComponents.Volume.Schema.GetField("priority").Field.Mask![0];
    private static readonly int VolBlendOff = VolumeComponents.Volume.Schema.GetField("blendRadius").WordOffset;
    private static readonly uint VolBlendMask = VolumeComponents.Volume.Schema.GetField("blendRadius").Field.Mask![0];
    private static readonly int VolWeightOff = VolumeComponents.Volume.Schema.GetField("weight").WordOffset;
    private static readonly uint VolWeightMask = VolumeComponents.Volume.Schema.GetField("weight").Field.Mask![0];
    private static readonly int VolChannelOff = VolumeComponents.Volume.Schema.GetField("channel").WordOffset;
    private static readonly uint VolChannelMask = VolumeComponents.Volume.Schema.GetField("channel").Field.Mask![0];
    private static readonly int VolFlagsOff = VolumeComponents.Volume.Schema.GetField("flags").WordOffset;
    private static readonly uint VolFlagsMask = VolumeComponents.Volume.Schema.GetField("flags").Field.Mask![0];

    private static readonly int RpEnvMapOff = ReflectionProbe.Schema.GetField("envMap").WordOffset;
    private static readonly int RpHalfExtentsOff = ReflectionProbe.Schema.GetField("halfExtents").WordOffset;
    private static readonly uint[] RpHalfExtentsMask = ReflectionProbe.Schema.GetField("halfExtents").Field.Mask ?? [0u, 0u, 0u];
    private static readonly int RpBlendDistOff = ReflectionProbe.Schema.GetField("blendDistance").WordOffset;
    private static readonly uint RpBlendDistMask = ReflectionProbe.Schema.GetField("blendDistance").Field.Mask?[0] ?? 0u;
    private static readonly int RpBoxProjOff = ReflectionProbe.Schema.GetField("boxProjection").WordOffset;
    private static readonly uint RpBoxProjMask = ReflectionProbe.Schema.GetField("boxProjection").Field.Mask?[0] ?? 0u;
    private static readonly int RpIntensityOff = ReflectionProbe.Schema.GetField("intensity").WordOffset;
    private static readonly uint RpIntensityMask = ReflectionProbe.Schema.GetField("intensity").Field.Mask?[0] ?? 0u;
    private static readonly int RpPriorityOff = ReflectionProbe.Schema.GetField("priority").WordOffset;
    private static readonly uint RpPriorityMask = ReflectionProbe.Schema.GetField("priority").Field.Mask?[0] ?? 0u;
    private static readonly int RpCaptureOffOff = ReflectionProbe.Schema.GetField("captureOffset").WordOffset;
    private static readonly uint[] RpCaptureOffMask = ReflectionProbe.Schema.GetField("captureOffset").Field.Mask ?? [0u, 0u, 0u];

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
            var dir = l.Kind switch
            {
                KindSpot => EnsureNormalized(l.Direction, -Vector3.UnitY),
                KindDirectional => EnsureNormalized(l.Direction, Vector3.UnitY),
                _ => l.Direction,
            };
            var b = i * 16;
            f32[b] = l.Position.X;
            f32[b + 1] = l.Position.Y;
            f32[b + 2] = l.Position.Z;
            f32[b + 3] = l.Range;
            f32[b + 4] = dir.X;
            f32[b + 5] = dir.Y;
            f32[b + 6] = dir.Z;
            f32[b + 7] = l.Kind;
            f32[b + 8] = l.Color.X;
            f32[b + 9] = l.Color.Y;
            f32[b + 10] = l.Color.Z;
            f32[b + 11] = l.CosInner;
            f32[b + 12] = l.CosOuter;
            f32[b + 13] = BitConverter.UInt32BitsToSingle(l.ShadowSlot);
            f32[b + 14] = l.ShadowSlot != 0u ? l.ShadowBias : 0f;
            f32[b + 15] = l.ShadowSlot != 0u ? l.ShadowTexelPerMeter : 0f;
        }
        return bytes;
    }

    /// <summary>Returns the world-space shadow texel size per meter of light distance for a SpotLight or PointLight tile.</summary>
    public static float LocalShadowTexelPerMeter(uint kind, float outerAngle, int tilePx)
    {
        var px = Math.Max(4, tilePx);
        if (kind == KindSpot)
        {
            var fovY = Math.Clamp(2.0 * outerAngle, 0.02, Math.PI - 0.02);
            return (float)(2.0 * Math.Tan(fovY * 0.5) / px);
        }
        if (kind == KindPoint)
            return (float)(2.0 * (1.0 + 2.0 / px) / px);
        return 0f;
    }

    /// <summary>Returns the adaptive square atlas grid dimension (2, 4, or 8) for up to 64 tiles, or 0 when empty.</summary>
    public static int AdaptiveLocalShadowGrid(int totalTiles) => totalTiles switch
    {
        <= 0 => 0,
        <= 4 => 2,
        <= 16 => 4,
        _ => 8,
    };

    /// <summary>Computes a Reversed-Z right-handed perspective clip-from-world matrix (near->1, far->0) for a SpotLight shadow tile.</summary>
    public static float[] SpotLightClipFromWorld(Vector3 position, Vector3 emitDirection, float range, float outerAngle)
    {
        var fovY = Math.Clamp(2.0 * outerAngle, 0.02, Math.PI - 0.02);
        var near = Math.Clamp(range * 0.005, 0.02, 0.25);
        var far = Math.Max((double)range, near + 0.1);
        var fwd = NormalizeOr(emitDirection, -Vector3.UnitY);
        var upHint = MathF.Abs(fwd.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        return PerspectiveLookClipFromWorld(position, fwd, upHint, fovY, near, far);
    }

    /// <summary>Computes a Reversed-Z perspective clip-from-world matrix for one PointLight cube face (0:+X, 1:-X, 2:+Y, 3:-Y, 4:+Z, 5:-Z) with 1-texel border expansion.</summary>
    public static float[] PointLightFaceClipFromWorld(Vector3 position, float range, int faceIndex, int tilePx)
    {
        var (fwd, upHint) = faceIndex switch
        {
            0 => (Vector3.UnitX, Vector3.UnitY),
            1 => (-Vector3.UnitX, Vector3.UnitY),
            2 => (Vector3.UnitY, Vector3.UnitZ),
            3 => (-Vector3.UnitY, -Vector3.UnitZ),
            4 => (Vector3.UnitZ, Vector3.UnitY),
            _ => (-Vector3.UnitZ, Vector3.UnitY),
        };
        var fovY = 2.0 * Math.Atan(1.0 + 2.0 / Math.Max(4, tilePx));
        var near = Math.Clamp(range * 0.005, 0.02, 0.25);
        var far = Math.Max((double)range, near + 0.1);
        return PerspectiveLookClipFromWorld(position, fwd, upHint, fovY, near, far);
    }

    private static float[] PerspectiveLookClipFromWorld(
        Vector3 position,
        Vector3 forward,
        Vector3 upHint,
        double fovY,
        double near,
        double far)
    {
        var back = -forward;
        var right = NormalizeOr(Vector3.Cross(forward, upHint), Vector3.UnitX);
        var up = Vector3.Cross(back, right);

        var y = 1.0 / Math.Tan(fovY * 0.5);
        var pz = near / (far - near);
        var pw = (near * far) / (far - near);

        var tx = -((double)right.X * position.X + (double)right.Y * position.Y + (double)right.Z * position.Z);
        var ty = -((double)up.X * position.X + (double)up.Y * position.Y + (double)up.Z * position.Z);
        var tz = -((double)back.X * position.X + (double)back.Y * position.Y + (double)back.Z * position.Z);

        return
        [
            (float)(y * right.X), (float)(y * up.X), (float)(pz * back.X), -back.X,
            (float)(y * right.Y), (float)(y * up.Y), (float)(pz * back.Y), -back.Y,
            (float)(y * right.Z), (float)(y * up.Z), (float)(pz * back.Z), -back.Z,
            (float)(y * tx),      (float)(y * ty),   (float)(pz * tz + pw), (float)(-tz),
        ];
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
            EnvMap = w >= 0.5f ? b.EnvMap : a.EnvMap,
            EnvRotation = Lerp(a.EnvRotation, b.EnvRotation, w),
            ResolvedEnvMap = w >= 0.5f ? b.ResolvedEnvMap : a.ResolvedEnvMap,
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
            AutoExposure = w >= 0.5f ? b.AutoExposure : a.AutoExposure,
            AutoExposureMinEv = Lerp(a.AutoExposureMinEv, b.AutoExposureMinEv, w),
            AutoExposureMaxEv = Lerp(a.AutoExposureMaxEv, b.AutoExposureMaxEv, w),
            AutoExposureSpeedUp = Lerp(a.AutoExposureSpeedUp, b.AutoExposureSpeedUp, w),
            AutoExposureSpeedDown = Lerp(a.AutoExposureSpeedDown, b.AutoExposureSpeedDown, w),
            AoEnabled = w >= 0.5f ? b.AoEnabled : a.AoEnabled,
            AoRadius = Lerp(a.AoRadius, b.AoRadius, w),
            AoIntensity = Lerp(a.AoIntensity, b.AoIntensity, w),
            AoPower = Lerp(a.AoPower, b.AoPower, w),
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
        var dirs = new List<(ulong Entity, Vector3 Color, float Intensity, bool CastShadows, float ShadowDist, Vector3 Toward)>();
        world.Query(DirectionalLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(DirectionalLight, out var dlCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasTf = chunk.TryGetColumn(CoreComponents.Transform, out var tfCol);
            var dlWords = dlCol.Words;
            var dlStride = dlCol.StrideWords;
            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var visWords = visCol.Words;
            var visStride = visCol.StrideWords;
            var entities = chunk.Entities;
            Span<float> matScratch = stackalloc float[12];

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visWords[row * visStride + VisStateOff], hidden, e))
                    continue;
                var db = row * dlStride;
                var m = ReadMatrixSpan(true, gtFloats, gtStride, hasTf, tfCol, row, matScratch);
                var toward = NormalizeOr(new Vector3(m[2], m[6], m[10]), Vector3.UnitY);
                dirs.Add((
                    e.Raw,
                    ReadVec3(dlWords, db + DirColorOff, DirColorMask),
                    ReadF32(dlWords, db + DirIntensityOff, DirIntensityMask),
                    (dlWords[db + DirCastShadowsOff] ^ DirCastShadowsMask) != 0u,
                    ReadF32(dlWords, db + DirShadowDistOff, DirShadowDistMask),
                    toward));
            }
        });
        dirs.Sort(static (a, b) => a.Entity.CompareTo(b.Entity));

        // 2. Sky environment + Volume blending
        var skyEntity = ulong.MaxValue;
        SkySettings? sky = null;
        var skyVolumes = new List<(ulong Entity, int Priority, float Weight, SkySettings Settings)>();
        world.Query(SkyEnvironmentQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(SkyEnvironment, out var skyCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasVol = chunk.TryGetColumn(VolumeComponents.Volume, out var volCol);
            ColumnView gtCol = default;
            ColumnView tfCol = default;
            var hasGt = hasVol && chunk.TryGetColumn(CoreComponents.GlobalTransform, out gtCol);
            var hasTf = hasVol && chunk.TryGetColumn(CoreComponents.Transform, out tfCol);
            var skyWords = skyCol.Words;
            var skyStride = skyCol.StrideWords;
            var visWords = visCol.Words;
            var visStride = visCol.StrideWords;
            var volWords = hasVol ? volCol.Words : default;
            var volStride = hasVol ? volCol.StrideWords : 0;
            var gtFloats = hasGt ? gtCol.Floats : default;
            var gtStride = hasGt ? gtCol.StrideWords : 0;
            var entities = chunk.Entities;
            Span<float> matScratch = stackalloc float[12];

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visWords[row * visStride + VisStateOff], hidden, e))
                    continue;
                if (hasVol)
                {
                    var vol = ReadVolume(volWords, row * volStride);
                    var m = ReadMatrixSpan(hasGt, gtFloats, gtStride, hasTf, tfCol, row, matScratch);
                    var w = (float)VolumeMath.EvaluateVolumeWeight(SamplePos(), m, vol);
                    if (w > 0f) skyVolumes.Add((e.Raw, vol.Priority, w, ReadSky(skyWords, row * skyStride)));
                    continue;
                }
                if (e.Raw < skyEntity)
                {
                    skyEntity = e.Raw;
                    sky = ReadSky(skyWords, row * skyStride);
                }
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
        world.Query(PostProcessQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(PostProcess, out var ppCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasVol = chunk.TryGetColumn(VolumeComponents.Volume, out var volCol);
            ColumnView gtCol = default;
            ColumnView tfCol = default;
            var hasGt = hasVol && chunk.TryGetColumn(CoreComponents.GlobalTransform, out gtCol);
            var hasTf = hasVol && chunk.TryGetColumn(CoreComponents.Transform, out tfCol);
            var ppWords = ppCol.Words;
            var ppStride = ppCol.StrideWords;
            var visWords = visCol.Words;
            var visStride = visCol.StrideWords;
            var volWords = hasVol ? volCol.Words : default;
            var volStride = hasVol ? volCol.StrideWords : 0;
            var gtFloats = hasGt ? gtCol.Floats : default;
            var gtStride = hasGt ? gtCol.StrideWords : 0;
            var entities = chunk.Entities;
            Span<float> matScratch = stackalloc float[12];

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visWords[row * visStride + VisStateOff], hidden, e))
                    continue;
                if (hasVol)
                {
                    var vol = ReadVolume(volWords, row * volStride);
                    var m = ReadMatrixSpan(hasGt, gtFloats, gtStride, hasTf, tfCol, row, matScratch);
                    var w = (float)VolumeMath.EvaluateVolumeWeight(SamplePos(), m, vol);
                    if (w > 0f) postVolumes.Add((e.Raw, vol.Priority, w, ReadPostProcess(ppWords, row * ppStride)));
                    continue;
                }
                if (e.Raw < postEntity)
                {
                    postEntity = e.Raw;
                    post = ReadPostProcess(ppWords, row * ppStride);
                }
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
            sunCol = [p.Color.X * p.Intensity, p.Color.Y * p.Intensity, p.Color.Z * p.Intensity];
            castShadows = p.CastShadows;
            shadowDistance = p.ShadowDist;
        }

        var skyAmbient = fallback.Sky;
        var groundAmbient = fallback.Ground;
        if (sky is not null)
        {
            if (sky.Mode == SkyMode.Hdri && sky.EnvMap != 0u)
            {
                AssetStore? assets = null;
                try { assets = world.GetObjectResource<AssetStore>(CoreResources.Assets); } catch { }
                if (assets?.GetData(sky.EnvMap) is BakedEnvMap bakedEnv)
                    sky = sky with { ResolvedEnvMap = bakedEnv };
            }
            var a = sky.AmbientIntensity;
            if (sky.Mode == SkyMode.Hdri && sky.ResolvedEnvMap is { } env)
            {
                skyAmbient = [env.SkyAmbient.X * a, env.SkyAmbient.Y * a, env.SkyAmbient.Z * a];
                groundAmbient = [env.GroundAmbient.X * a, env.GroundAmbient.Y * a, env.GroundAmbient.Z * a];
            }
            else
            {
                skyAmbient =
                [
                    (sky.ZenithColor[0] * 0.5f + sky.HorizonColor[0] * 0.5f) * a,
                    (sky.ZenithColor[1] * 0.5f + sky.HorizonColor[1] * 0.5f) * a,
                    (sky.ZenithColor[2] * 0.5f + sky.HorizonColor[2] * 0.5f) * a,
                ];
                groundAmbient = [sky.GroundColor[0] * a, sky.GroundColor[1] * a, sky.GroundColor[2] * a];
            }
        }

        // 5. Dynamic lights (extra directional + point + spot)
        var dyn = new List<(ulong Entity, PackedLight Light, bool CastShadows, float OuterAngle, float ShadowBias)>();
        for (var i = 1; i < dirs.Count; i++)
        {
            var d = dirs[i];
            dyn.Add((d.Entity, new PackedLight(
                KindDirectional,
                Vector3.Zero,
                0f,
                d.Toward,
                d.Color * d.Intensity,
                1f,
                1f), false, 0f, 0f));
        }
        world.Query(PointLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(PointLight, out var plCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasTf = chunk.TryGetColumn(CoreComponents.Transform, out var tfCol);
            var plWords = plCol.Words;
            var plStride = plCol.StrideWords;
            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var visWords = visCol.Words;
            var visStride = visCol.StrideWords;
            var entities = chunk.Entities;
            Span<float> matScratch = stackalloc float[12];

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visWords[row * visStride + VisStateOff], hidden, e))
                    continue;
                var pb = row * plStride;
                var intensity = ReadF32(plWords, pb + PointIntensityOff, PointIntensityMask);
                var range = ReadF32(plWords, pb + PointRangeOff, PointRangeMask);
                if (intensity <= 0f || range <= 0f) continue;
                var col = ReadVec3(plWords, pb + PointColorOff, PointColorMask);
                var ptCastShadows = (plWords[pb + PointCastShadowsOff] ^ PointCastShadowsMask) != 0u;
                var ptBias = MathF.Max(0f, ReadF32(plWords, pb + PointShadowBiasOff, PointShadowBiasMask));
                var m = ReadMatrixSpan(true, gtFloats, gtStride, hasTf, tfCol, row, matScratch);
                dyn.Add((e.Raw, new PackedLight(
                    KindPoint,
                    new Vector3(m[3], m[7], m[11]),
                    range,
                    -Vector3.UnitY,
                    col * intensity,
                    1f,
                    1f), ptCastShadows, 0f, ptBias));
            }
        });
        world.Query(SpotLightQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(SpotLight, out var slCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasTf = chunk.TryGetColumn(CoreComponents.Transform, out var tfCol);
            var slWords = slCol.Words;
            var slStride = slCol.StrideWords;
            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var visWords = visCol.Words;
            var visStride = visCol.StrideWords;
            var entities = chunk.Entities;
            Span<float> matScratch = stackalloc float[12];

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visWords[row * visStride + VisStateOff], hidden, e))
                    continue;
                var sb = row * slStride;
                var intensity = ReadF32(slWords, sb + SpotIntensityOff, SpotIntensityMask);
                var range = ReadF32(slWords, sb + SpotRangeOff, SpotRangeMask);
                if (intensity <= 0f || range <= 0f) continue;
                var col = ReadVec3(slWords, sb + SpotColorOff, SpotColorMask);
                var innerAngle = ReadF32(slWords, sb + SpotInnerOff, SpotInnerMask);
                var outerAngle = ReadF32(slWords, sb + SpotOuterOff, SpotOuterMask);
                var spCastShadows = (slWords[sb + SpotCastShadowsOff] ^ SpotCastShadowsMask) != 0u;
                var spBias = MathF.Max(0f, ReadF32(slWords, sb + SpotShadowBiasOff, SpotShadowBiasMask));
                var inner = MathF.Min(innerAngle, outerAngle);
                var outer = MathF.Max(outerAngle, inner + 1e-4f);
                var m = ReadMatrixSpan(true, gtFloats, gtStride, hasTf, tfCol, row, matScratch);
                var emitDir = NormalizeOr(new Vector3(-m[2], -m[6], -m[10]), -Vector3.UnitY);
                dyn.Add((e.Raw, new PackedLight(
                    KindSpot,
                    new Vector3(m[3], m[7], m[11]),
                    range,
                    emitDir,
                    col * intensity,
                    MathF.Cos(inner),
                    MathF.Cos(outer)), spCastShadows, outer, spBias));
            }
        });

        dyn.Sort(static (a, b) => a.Entity.CompareTo(b.Entity));
        var count = Math.Min(dyn.Count, MaxDynamicLights);
        byte[] lightBuf;
        List<LocalShadowCaster>? castersList = null;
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
            var nextTile = 0;
            for (var i = 0; i < count; i++)
            {
                var entry = dyn[i];
                var l = entry.Light;
                uint shadowSlot = 0u;
                float shadowBias = 0f;
                if (entry.CastShadows && (l.Kind == KindPoint || l.Kind == KindSpot))
                {
                    var needed = l.Kind == KindPoint ? 6 : 1;
                    if (nextTile + needed <= MaxLocalShadowTiles)
                    {
                        var tileBase = nextTile;
                        nextTile += needed;
                        shadowSlot = (uint)(tileBase + 1);
                        shadowBias = entry.ShadowBias;
                        castersList ??= [];
                        castersList.Add(new LocalShadowCaster(
                            l.Kind,
                            l.Position,
                            l.Direction,
                            l.Range,
                            entry.OuterAngle,
                            entry.ShadowBias,
                            tileBase,
                            needed));
                    }
                }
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
                f32[b + 13] = BitConverter.UInt32BitsToSingle(shadowSlot);
                f32[b + 14] = shadowBias;
            }
            if (nextTile > 0)
            {
                var gridDim = AdaptiveLocalShadowGrid(nextTile);
                var tilePx = Math.Max(1, DefaultShadowMapSize / gridDim);
                for (var i = 0; i < count; i++)
                {
                    var b = i * 16;
                    if (BitConverter.SingleToUInt32Bits(f32[b + 13]) == 0u) continue;
                    f32[b + 15] = LocalShadowTexelPerMeter(dyn[i].Light.Kind, dyn[i].OuterAngle, tilePx);
                }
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

        // 6. Local reflection probes sorted by (priority DESC, smallest volume ASC, entity ASC)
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
            LocalShadowCasters = localCasters,
            ReflectionProbes = reflectionProbes,
        };
    }

    /// <summary>Extracts visible local <c>icicle.ReflectionProbe</c> entities sorted deterministically by <c>(priority DESC, volume ASC, entity ASC)</c>.</summary>
    public static List<ExtractedReflectionProbe> ExtractReflectionProbes(World world, RenderHiddenState? hidden = null)
    {
        if (hidden is null)
        {
            try { hidden = world.GetObjectResource<RenderHiddenState>(VisibilityComponents.RenderHidden); } catch { }
        }
        AssetStore? assets = null;
        try { assets = world.GetObjectResource<AssetStore>(CoreResources.Assets); } catch { }
        try { world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)?.PruneDead(world); } catch { }

        var probes = new List<ExtractedReflectionProbe>();
        world.Query(ReflectionProbeQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(ReflectionProbe, out var rpCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasTf = chunk.TryGetColumn(CoreComponents.Transform, out var tfCol);
            var rpWords = rpCol.Words;
            var rpStride = rpCol.StrideWords;
            var gtFloats = gtCol.Floats;
            var gtStride = gtCol.StrideWords;
            var visWords = visCol.Words;
            var visStride = visCol.StrideWords;
            var entities = chunk.Entities;
            Span<float> matScratch = stackalloc float[12];

            for (var row = from; row < to; row++)
            {
                var e = entities[row];
                if (!VisibilityComponents.Drawn(visWords[row * visStride + VisStateOff], hidden, e))
                    continue;

                var rb = row * rpStride;
                var m = ReadMatrixSpan(true, gtFloats, gtStride, hasTf, tfCol, row, matScratch);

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

                var rawExt = ReadVec3(rpWords, rb + RpHalfExtentsOff, RpHalfExtentsMask);
                var halfExtents = new Vector3(
                    MathF.Max(1e-4f, MathF.Abs(rawExt.X) * scaleX),
                    MathF.Max(1e-4f, MathF.Abs(rawExt.Y) * scaleY),
                    MathF.Max(1e-4f, MathF.Abs(rawExt.Z) * scaleZ));
                var rawCap = ReadVec3(rpWords, rb + RpCaptureOffOff, RpCaptureOffMask);
                var captureOffset = new Vector3(rawCap.X * scaleX, rawCap.Y * scaleY, rawCap.Z * scaleZ);

                var envHandle = rpWords[rb + RpEnvMapOff];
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
                    MathF.Max(0f, ReadF32(rpWords, rb + RpBlendDistOff, RpBlendDistMask)),
                    (rpWords[rb + RpBoxProjOff] ^ RpBoxProjMask) != 0u,
                    MathF.Max(0f, ReadF32(rpWords, rb + RpIntensityOff, RpIntensityMask)),
                    unchecked((int)(rpWords[rb + RpPriorityOff] ^ RpPriorityMask)),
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

    private static float ReadF32(ReadOnlySpan<uint> words, int at, uint mask) =>
        BitConverter.UInt32BitsToSingle(words[at] ^ mask);

    private static Vector3 ReadVec3(ReadOnlySpan<uint> words, int at, uint[] mask) => new(
        BitConverter.UInt32BitsToSingle(words[at] ^ mask[0]),
        BitConverter.UInt32BitsToSingle(words[at + 1] ^ mask[1]),
        BitConverter.UInt32BitsToSingle(words[at + 2] ^ mask[2]));

    private static float[] ReadRgbArray(ReadOnlySpan<uint> words, int at, uint[] mask) =>
    [
        BitConverter.UInt32BitsToSingle(words[at] ^ mask[0]),
        BitConverter.UInt32BitsToSingle(words[at + 1] ^ mask[1]),
        BitConverter.UInt32BitsToSingle(words[at + 2] ^ mask[2]),
    ];

    private static VolumeData ReadVolume(ReadOnlySpan<uint> words, int baseW)
    {
        var shapeIdx = words[baseW + VolShapeOff];
        var shape = shapeIdx < (uint)VolumeComponents.Shapes.Count ? VolumeComponents.Shapes[(int)shapeIdx] : "box";
        return new VolumeData(
            shape,
            ReadVec3(words, baseW + VolHeOff, VolHeMask),
            ReadF32(words, baseW + VolRadiusOff, VolRadiusMask),
            ReadF32(words, baseW + VolHalfHeightOff, VolHalfHeightMask),
            unchecked((int)(words[baseW + VolPriorityOff] ^ VolPriorityMask)),
            ReadF32(words, baseW + VolBlendOff, VolBlendMask),
            ReadF32(words, baseW + VolWeightOff, VolWeightMask),
            words[baseW + VolChannelOff] ^ VolChannelMask,
            words[baseW + VolFlagsOff] ^ VolFlagsMask);
    }

    private static ReadOnlySpan<float> ReadMatrixSpan(
        bool hasGt, ReadOnlySpan<float> gtFloats, int gtStride,
        bool hasTf, ColumnView tfCol, int row,
        Span<float> scratch)
    {
        if (hasGt)
        {
            var gt = gtFloats.Slice(row * gtStride + GtMatrixOff, 12);
            for (var i = 0; i < 12; i++)
            {
                if (gt[i] != 0f) return gt;
            }
        }
        if (hasTf)
        {
            var tf = tfCol.Get<TransformData>(row);
            float x = tf.Rotation.X, y = tf.Rotation.Y, z = tf.Rotation.Z, w = tf.Rotation.W;
            float sx = tf.Scale.X, sy = tf.Scale.Y, sz = tf.Scale.Z;
            float xx = x * x, yy = y * y, zz = z * z;
            float xy = x * y, xz = x * z, yz = y * z;
            float wx = w * x, wy = w * y, wz = w * z;
            scratch[0] = (1f - 2f * (yy + zz)) * sx;
            scratch[1] = (2f * (xy - wz)) * sy;
            scratch[2] = (2f * (xz + wy)) * sz;
            scratch[3] = tf.Translation.X;
            scratch[4] = (2f * (xy + wz)) * sx;
            scratch[5] = (1f - 2f * (xx + zz)) * sy;
            scratch[6] = (2f * (yz - wx)) * sz;
            scratch[7] = tf.Translation.Y;
            scratch[8] = (2f * (xz - wy)) * sx;
            scratch[9] = (2f * (yz + wx)) * sy;
            scratch[10] = (1f - 2f * (xx + yy)) * sz;
            scratch[11] = tf.Translation.Z;
            return scratch;
        }
        scratch.Clear();
        scratch[0] = 1f;
        scratch[5] = 1f;
        scratch[10] = 1f;
        return scratch;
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

    private static SkySettings ReadSky(ReadOnlySpan<uint> words, int baseW) => new()
    {
        Mode = words[baseW + SkyModeOff] switch
        {
            1u => SkyMode.Gradient,
            2u => SkyMode.Solid,
            3u => SkyMode.Hdri,
            _ => SkyMode.Procedural,
        },
        ZenithColor = ReadRgbArray(words, baseW + SkyZenithOff, SkyZenithMask),
        HorizonColor = ReadRgbArray(words, baseW + SkyHorizonOff, SkyHorizonMask),
        GroundColor = ReadRgbArray(words, baseW + SkyGroundOff, SkyGroundMask),
        SunDiscSize = ReadF32(words, baseW + SkySunSizeOff, SkySunSizeMask),
        SunDiscIntensity = ReadF32(words, baseW + SkySunIntOff, SkySunIntMask),
        AmbientIntensity = ReadF32(words, baseW + SkyAmbientOff, SkyAmbientMask),
        EnvMap = words[baseW + SkyEnvMapOff],
        EnvRotation = ReadF32(words, baseW + SkyEnvRotationOff, SkyEnvRotationMask),
    };

    private static PostProcessSettings ReadPostProcess(ReadOnlySpan<uint> words, int baseW) => new()
    {
        Tonemap = words[baseW + PostTonemapOff] switch
        {
            1u => TonemapOperator.Aces,
            2u => TonemapOperator.Agx,
            3u => TonemapOperator.Reinhard,
            4u => TonemapOperator.None,
            _ => TonemapOperator.PbrNeutral,
        },
        Exposure = ReadF32(words, baseW + PostExposureOff, PostExposureMask),
        BloomEnabled = (words[baseW + PostBloomEnabledOff] ^ PostBloomEnabledMask) != 0u,
        BloomThreshold = ReadF32(words, baseW + PostBloomThresholdOff, PostBloomThresholdMask),
        BloomIntensity = ReadF32(words, baseW + PostBloomIntensityOff, PostBloomIntensityMask),
        BloomKnee = ReadF32(words, baseW + PostBloomKneeOff, PostBloomKneeMask),
        FogMode = words[baseW + PostFogModeOff] switch
        {
            1u => FogMode.Linear,
            2u => FogMode.Exp2,
            _ => FogMode.None,
        },
        FogColor = ReadRgbArray(words, baseW + PostFogColorOff, PostFogColorMask),
        FogStart = ReadF32(words, baseW + PostFogStartOff, PostFogStartMask),
        FogEnd = ReadF32(words, baseW + PostFogEndOff, PostFogEndMask),
        FogDensity = ReadF32(words, baseW + PostFogDensityOff, PostFogDensityMask),
        VignetteIntensity = ReadF32(words, baseW + PostVigIntOff, PostVigIntMask),
        VignetteSmoothness = ReadF32(words, baseW + PostVigSmoothOff, PostVigSmoothMask),
        AutoExposure = (words[baseW + PostAutoExposureOff] ^ PostAutoExposureMask) != 0u,
        AutoExposureMinEv = ReadF32(words, baseW + PostAutoExpMinEvOff, PostAutoExpMinEvMask),
        AutoExposureMaxEv = ReadF32(words, baseW + PostAutoExpMaxEvOff, PostAutoExpMaxEvMask),
        AutoExposureSpeedUp = ReadF32(words, baseW + PostAutoExpUpOff, PostAutoExpUpMask),
        AutoExposureSpeedDown = ReadF32(words, baseW + PostAutoExpDownOff, PostAutoExpDownMask),
        AoEnabled = (words[baseW + PostAoEnabledOff] ^ PostAoEnabledMask) != 0u,
        AoRadius = ReadF32(words, baseW + PostAoRadiusOff, PostAoRadiusMask),
        AoIntensity = ReadF32(words, baseW + PostAoIntensityOff, PostAoIntensityMask),
        AoPower = ReadF32(words, baseW + PostAoPowerOff, PostAoPowerMask),
    };

    private static Vector3 NormalizeOr(Vector3 v, Vector3 fallback)
    {
        var len = v.Length();
        return len < 1e-6f ? fallback : v / len;
    }

    private static Vector3 EnsureNormalized(Vector3 v, Vector3 fallback)
    {
        var lenSq = v.LengthSquared();
        if (MathF.Abs(lenSq - 1f) <= 1e-5f) return v;
        return !float.IsFinite(lenSq) || lenSq < 1e-12f ? fallback : v / MathF.Sqrt(lenSq);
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
            var next = LightingComponents.ExtractFromWorld(ctx.World, prev);
            // Inserting moves World.Revision, so an unchanged scene must not write it again.
            if (prev is null || !SameContent(prev, next))
                ctx.World.InsertObjectResource(SceneLightingResources.ExtractedLighting, next);
        });

    private static bool Same(float[] a, float[] b) => a.AsSpan().SequenceEqual(b);

    // The records compare their float[] members by reference, so those are compared by value here.
    private static bool SameContent(ExtractedLightingData a, ExtractedLightingData b) =>
        Same(a.Lighting.SunDirection, b.Lighting.SunDirection) &&
        Same(a.Lighting.SunColor, b.Lighting.SunColor) &&
        Same(a.Lighting.Sky, b.Lighting.Sky) &&
        Same(a.Lighting.Ground, b.Lighting.Ground) &&
        a.Lights.AsSpan().SequenceEqual(b.Lights) &&
        LightingComponents.SameCasters(a.LocalShadowCasters, b.LocalShadowCasters) &&
        LightingComponents.SameProbes(a.ReflectionProbes, b.ReflectionProbes) &&
        a with { Lighting = b.Lighting, Lights = b.Lights, Sky = b.Sky, PostProcess = b.PostProcess, LocalShadowCasters = b.LocalShadowCasters, ReflectionProbes = b.ReflectionProbes } == b &&
        (a.Sky is null || b.Sky is null
            ? a.Sky is null && b.Sky is null
            : Same(a.Sky.ZenithColor, b.Sky.ZenithColor) &&
              Same(a.Sky.HorizonColor, b.Sky.HorizonColor) &&
              Same(a.Sky.GroundColor, b.Sky.GroundColor) &&
              ReferenceEquals(a.Sky.ResolvedEnvMap, b.Sky.ResolvedEnvMap) &&
              a.Sky with { ZenithColor = b.Sky.ZenithColor, HorizonColor = b.Sky.HorizonColor, GroundColor = b.Sky.GroundColor, ResolvedEnvMap = b.Sky.ResolvedEnvMap } == b.Sky) &&
        (a.PostProcess is null || b.PostProcess is null
            ? a.PostProcess is null && b.PostProcess is null
            : Same(a.PostProcess.FogColor, b.PostProcess.FogColor) &&
              a.PostProcess with { FogColor = b.PostProcess.FogColor } == b.PostProcess);

    public static InspectionMethodDefinition BakeReflectionProbesMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.bake_reflection_probes",
        "Captures 6 HDR cubemap faces for local icicle.ReflectionProbe entities (or a single entity) and prefilters them into GPU TexturePages.",
        InspectionEffect.Control,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["entity"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                ["faceSize"] = new JsonObject { ["type"] = "integer", ["minimum"] = 16, ["maximum"] = 1024 },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (args, ctx) =>
        {
            ulong? onlyEntity = null;
            if (args?["entity"] is JsonValue ev)
            {
                var raw = ev.GetValue<long>();
                if (raw <= 0) throw IcicleError.InvalidParams("entity", "must be a positive integer");
                onlyEntity = (ulong)raw;
            }
            var faceSize = RenderJson.OptInt(args, "faceSize") ?? ReflectionProbeBaker.DefaultFaceSize;
            var (bakedCount, usedSize, entities) = await ReflectionProbeBaker
                .BakeAsync(ctx.App, onlyEntity, faceSize)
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
                ["entity"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static (args, ctx) =>
        {
            ulong? onlyEntity = null;
            if (args?["entity"] is JsonValue ev)
            {
                var raw = ev.GetValue<long>();
                if (raw <= 0) throw IcicleError.InvalidParams("entity", "must be a positive integer");
                onlyEntity = (ulong)raw;
            }
            var store = ctx.App.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
            var removed = store?.Clear(onlyEntity) ?? 0;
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
            {
                await renderer.OnSession(r =>
                {
                    if (store.AttachedSession is { } prevSession && !ReferenceEquals(prevSession, r.Session))
                        DdgiBinding.DisposeForSession(prevSession);
                    if (store.AttachedPages is { } prevPages && !ReferenceEquals(prevPages, r.Pages))
                        SkyFeature.DisposeForPages(prevPages);
                    store.AttachSession(r.Session, r.Pages, r.Textures);
                }).ConfigureAwait(false);
            }
        },
        dispose: static (ctx, _) =>
        {
            var store = ctx.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
            if (store is not null)
            {
                if (store.AttachedSession is { } s) DdgiBinding.DisposeForSession(s);
                if (store.AttachedPages is { } p) SkyFeature.DisposeForPages(p);
                store.Dispose();
            }
            return ValueTask.CompletedTask;
        });
}

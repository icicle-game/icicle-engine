using System.Numerics;
using Icicle.Core;
using Icicle.Render.Decals;
using Icicle.Render.Features;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render;

/// <summary>What a PointLight or SpotLight needs to cast shadows.</summary>
public readonly record struct LocalShadowLight(
    uint Kind,
    Vector3 Position,
    Vector3 Direction,
    float Range,
    float OuterAngle,
    float ShadowBias,
    float SourceRadius = 0f);

/// <summary>Local PointLight (6 cube-face tiles) or SpotLight (1 tile) shadow caster with its allocated atlas tile span.</summary>
public readonly record struct LocalShadowCaster(LocalShadowLight Light, int TileBase, int TileCount);

/// <summary>Extracted local reflection probe sorted by <c>(priority DESC, volume ASC, entity ASC)</c>.</summary>
public readonly record struct ExtractedReflectionProbe(
    ulong Entity,
    Vector3 WorldPosition,
    Vector3 AxisX,
    Vector3 AxisY,
    Vector3 AxisZ,
    Vector3 HalfExtents,
    float BlendDistance,
    bool BoxProjection,
    float Intensity,
    int Priority,
    Vector3 CaptureOffset,
    uint EnvMapHandle,
    BakedEnvMap? AssetEnvMap,
    bool StaleBake = false)
{
    public Vector3 WorldCapturePosition =>
        WorldPosition + AxisX * CaptureOffset.X + AxisY * CaptureOffset.Y + AxisZ * CaptureOffset.Z;

    public float Volume => 8f * HalfExtents.X * HalfExtents.Y * HalfExtents.Z;
}

/// <summary>Primary directional sun and hemisphere sky/ground ambient lighting.</summary>
public sealed record Lighting(
    float[] SunDirection,
    float[] SunColor,
    float[] Sky,
    float[] Ground) : IResource<Lighting>
{
    static ResourceDefinition<Lighting> IResource<Lighting>.Definition => SceneLightingResources.SceneLighting;

    public static readonly Lighting Default = new(
        [0.4f, 1f, 0.3f],
        [3f, 3f, 3f],
        [0.3f, 0.35f, 0.4f],
        [0.1f, 0.08f, 0.06f]);
}

public enum SkyMode
{
    /// <summary>Blends the three colors from top to bottom and adds the sun's disc and halo.</summary>
    Procedural = 0,
    /// <summary>Blends the three colors from top to bottom, without a sun.</summary>
    Gradient = 1,
    /// <summary>One color everywhere, that of the horizon.</summary>
    Solid = 2,
    /// <summary>Shows an Environment Map. Without one, or while it loads, it looks like <see cref="Procedural"/>.</summary>
    Hdri = 3,
}

/// <summary>The fields of <c>icicle.SkyEnvironment</c>.</summary>
public sealed record SkySettings() : SettingsRow(LightingComponents.SkyEnvironment)
{
    private static readonly ColumnField<uint> ModeField = LightingComponents.SkyEnvironment.Schema.Column<uint>("mode");
    private static readonly ColumnField<Vector3> ZenithColorField = LightingComponents.SkyEnvironment.Schema.Column<Vector3>("zenithColor");
    private static readonly ColumnField<Vector3> HorizonColorField = LightingComponents.SkyEnvironment.Schema.Column<Vector3>("horizonColor");
    private static readonly ColumnField<Vector3> GroundColorField = LightingComponents.SkyEnvironment.Schema.Column<Vector3>("groundColor");
    private static readonly ColumnField<float> SunDiscSizeField = LightingComponents.SkyEnvironment.Schema.Column<float>("sunDiscSize");
    private static readonly ColumnField<float> SunDiscIntensityField = LightingComponents.SkyEnvironment.Schema.Column<float>("sunDiscIntensity");
    private static readonly ColumnField<float> AmbientIntensityField = LightingComponents.SkyEnvironment.Schema.Column<float>("ambientIntensity");
    private static readonly ColumnField<uint> EnvMapField = LightingComponents.SkyEnvironment.Schema.Column<uint>("envMap");
    private static readonly ColumnField<float> EnvRotationField = LightingComponents.SkyEnvironment.Schema.Column<float>("envRotation");
    private static readonly ColumnField<float> SunHaloIntensityField = LightingComponents.SkyEnvironment.Schema.Column<float>("sunHaloIntensity");
    private static readonly ColumnField<float> CloudCoverField = LightingComponents.SkyEnvironment.Schema.Column<float>("cloudCover");
    private static readonly ColumnField<Vector3> CloudColorField = LightingComponents.SkyEnvironment.Schema.Column<Vector3>("cloudColor");
    private static readonly ColumnField<float> CloudSizeField = LightingComponents.SkyEnvironment.Schema.Column<float>("cloudSize");
    private static readonly ColumnField<Vector2> CloudDriftField = LightingComponents.SkyEnvironment.Schema.Column<Vector2>("cloudDrift");

    public SkyMode Mode { get => (SkyMode)Get(ModeField); init => Set(ModeField, (uint)value); }
    public Vector3 ZenithColor { get => Get(ZenithColorField); init => Set(ZenithColorField, value); }
    public Vector3 HorizonColor { get => Get(HorizonColorField); init => Set(HorizonColorField, value); }
    public Vector3 GroundColor { get => Get(GroundColorField); init => Set(GroundColorField, value); }
    public float SunDiscSize { get => Get(SunDiscSizeField); init => Set(SunDiscSizeField, value); }
    public float SunDiscIntensity { get => Get(SunDiscIntensityField); init => Set(SunDiscIntensityField, value); }
    public float AmbientIntensity { get => Get(AmbientIntensityField); init => Set(AmbientIntensityField, value); }
    public uint EnvMap { get => Get(EnvMapField); init => Set(EnvMapField, value); }
    public float EnvRotation { get => Get(EnvRotationField); init => Set(EnvRotationField, value); }
    public float SunHaloIntensity { get => Get(SunHaloIntensityField); init => Set(SunHaloIntensityField, value); }
    public float CloudCover { get => Get(CloudCoverField); init => Set(CloudCoverField, value); }
    public Vector3 CloudColor { get => Get(CloudColorField); init => Set(CloudColorField, value); }
    public float CloudSize { get => Get(CloudSizeField); init => Set(CloudSizeField, value); }
    public Vector2 CloudDrift { get => Get(CloudDriftField); init => Set(CloudDriftField, value); }

    /// <summary>The loaded asset of <see cref="EnvMap"/>, when the mode draws it.</summary>
    public BakedEnvMap? ResolvedEnvMap { get; init; }
}

public enum TonemapOperator
{
    /// <summary>Leaves colors below 0.76 nearly as they are, squeezes brighter ones and keeps their hue.</summary>
    PbrNeutral = 0,
    /// <summary>A film curve on red, green and blue: more contrast, and very bright colors change their hue.</summary>
    Aces = 1,
    /// <summary>A soft film curve on mixed channels: bright colors fade to white.</summary>
    Agx = 2,
    /// <summary>Divides each channel by itself plus 1: low contrast, and nothing gets fully white.</summary>
    Reinhard = 3,
    /// <summary>Cuts off what is brighter than 1.</summary>
    None = 4,
}

public enum FogMode
{
    /// <summary>No fog but that of Fog Volumes.</summary>
    None = 0,
    /// <summary>Thickens evenly between two distances and leaves the sky clear.</summary>
    Linear = 1,
    /// <summary>Thickens slowly at first and faster farther away, and leaves the sky clear.</summary>
    Exp2 = 2,
    /// <summary>Is thickest at the bottom and thins out upward. It covers the sky and lights up in the sun.</summary>
    Height = 3,
}

/// <summary>The fields of <c>icicle.PostProcess</c>.</summary>
public sealed record PostProcessSettings() : SettingsRow(LightingComponents.PostProcess)
{
    private static readonly ColumnField<uint> TonemapField = LightingComponents.PostProcess.Schema.Column<uint>("tonemap");
    private static readonly ColumnField<float> ExposureField = LightingComponents.PostProcess.Schema.Column<float>("exposure");
    private static readonly ColumnField<uint> BloomEnabledField = LightingComponents.PostProcess.Schema.Column<uint>("bloomEnabled");
    private static readonly ColumnField<float> BloomThresholdField = LightingComponents.PostProcess.Schema.Column<float>("bloomThreshold");
    private static readonly ColumnField<float> BloomIntensityField = LightingComponents.PostProcess.Schema.Column<float>("bloomIntensity");
    private static readonly ColumnField<float> BloomKneeField = LightingComponents.PostProcess.Schema.Column<float>("bloomKnee");
    private static readonly ColumnField<uint> FogModeField = LightingComponents.PostProcess.Schema.Column<uint>("fogMode");
    private static readonly ColumnField<Vector3> FogColorField = LightingComponents.PostProcess.Schema.Column<Vector3>("fogColor");
    private static readonly ColumnField<float> FogStartField = LightingComponents.PostProcess.Schema.Column<float>("fogStart");
    private static readonly ColumnField<float> FogEndField = LightingComponents.PostProcess.Schema.Column<float>("fogEnd");
    private static readonly ColumnField<float> FogDensityField = LightingComponents.PostProcess.Schema.Column<float>("fogDensity");
    private static readonly ColumnField<float> FogHeightField = LightingComponents.PostProcess.Schema.Column<float>("fogHeight");
    private static readonly ColumnField<float> FogHeightFalloffField = LightingComponents.PostProcess.Schema.Column<float>("fogHeightFalloff");
    private static readonly ColumnField<float> FogMaxOpacityField = LightingComponents.PostProcess.Schema.Column<float>("fogMaxOpacity");
    private static readonly ColumnField<float> FogScatteringField = LightingComponents.PostProcess.Schema.Column<float>("fogScattering");
    private static readonly ColumnField<float> FogAnisotropyField = LightingComponents.PostProcess.Schema.Column<float>("fogAnisotropy");
    private static readonly ColumnField<uint> VolumetricFogField = LightingComponents.PostProcess.Schema.Column<uint>("volumetricFog");
    private static readonly ColumnField<float> VolumetricFogDistanceField = LightingComponents.PostProcess.Schema.Column<float>("volumetricFogDistance");
    private static readonly ColumnField<float> GradeTemperatureField = LightingComponents.PostProcess.Schema.Column<float>("gradeTemperature");
    private static readonly ColumnField<float> GradeTintField = LightingComponents.PostProcess.Schema.Column<float>("gradeTint");
    private static readonly ColumnField<float> GradeContrastField = LightingComponents.PostProcess.Schema.Column<float>("gradeContrast");
    private static readonly ColumnField<float> GradeSaturationField = LightingComponents.PostProcess.Schema.Column<float>("gradeSaturation");
    private static readonly ColumnField<Vector3> GradeShadowsField = LightingComponents.PostProcess.Schema.Column<Vector3>("gradeShadows");
    private static readonly ColumnField<Vector3> GradeMidtonesField = LightingComponents.PostProcess.Schema.Column<Vector3>("gradeMidtones");
    private static readonly ColumnField<Vector3> GradeHighlightsField = LightingComponents.PostProcess.Schema.Column<Vector3>("gradeHighlights");
    private static readonly ColumnField<uint> GradeLutField = LightingComponents.PostProcess.Schema.Column<uint>("gradeLut");
    private static readonly ColumnField<float> GradeLutIntensityField = LightingComponents.PostProcess.Schema.Column<float>("gradeLutIntensity");
    private static readonly ColumnField<float> VignetteIntensityField = LightingComponents.PostProcess.Schema.Column<float>("vignetteIntensity");
    private static readonly ColumnField<float> VignetteSmoothnessField = LightingComponents.PostProcess.Schema.Column<float>("vignetteSmoothness");
    private static readonly ColumnField<uint> AutoExposureField = LightingComponents.PostProcess.Schema.Column<uint>("autoExposure");
    private static readonly ColumnField<float> AutoExposureMinEvField = LightingComponents.PostProcess.Schema.Column<float>("autoExposureMinEv");
    private static readonly ColumnField<float> AutoExposureMaxEvField = LightingComponents.PostProcess.Schema.Column<float>("autoExposureMaxEv");
    private static readonly ColumnField<float> AutoExposureSpeedUpField = LightingComponents.PostProcess.Schema.Column<float>("autoExposureSpeedUp");
    private static readonly ColumnField<float> AutoExposureSpeedDownField = LightingComponents.PostProcess.Schema.Column<float>("autoExposureSpeedDown");
    private static readonly ColumnField<uint> AoEnabledField = LightingComponents.PostProcess.Schema.Column<uint>("aoEnabled");
    private static readonly ColumnField<float> AoRadiusField = LightingComponents.PostProcess.Schema.Column<float>("aoRadius");
    private static readonly ColumnField<float> AoIntensityField = LightingComponents.PostProcess.Schema.Column<float>("aoIntensity");
    private static readonly ColumnField<float> AoPowerField = LightingComponents.PostProcess.Schema.Column<float>("aoPower");
    private static readonly ColumnField<uint> SsilEnabledField = LightingComponents.PostProcess.Schema.Column<uint>("ssilEnabled");
    private static readonly ColumnField<float> SsilIntensityField = LightingComponents.PostProcess.Schema.Column<float>("ssilIntensity");
    private static readonly ColumnField<float> SsilRadiusField = LightingComponents.PostProcess.Schema.Column<float>("ssilRadius");
    private static readonly ColumnField<uint> SsrEnabledField = LightingComponents.PostProcess.Schema.Column<uint>("ssrEnabled");
    private static readonly ColumnField<float> SsrIntensityField = LightingComponents.PostProcess.Schema.Column<float>("ssrIntensity");
    private static readonly ColumnField<float> SsrMaxRoughnessField = LightingComponents.PostProcess.Schema.Column<float>("ssrMaxRoughness");
    private static readonly ColumnField<float> SsrThicknessField = LightingComponents.PostProcess.Schema.Column<float>("ssrThickness");
    private static readonly ColumnField<uint> DofEnabledField = LightingComponents.PostProcess.Schema.Column<uint>("dofEnabled");
    private static readonly ColumnField<float> DofFocusDistanceField = LightingComponents.PostProcess.Schema.Column<float>("dofFocusDistance");
    private static readonly ColumnField<float> DofApertureField = LightingComponents.PostProcess.Schema.Column<float>("dofAperture");
    private static readonly ColumnField<float> DofBlurScaleField = LightingComponents.PostProcess.Schema.Column<float>("dofBlurScale");
    private static readonly ColumnField<uint> MotionBlurEnabledField = LightingComponents.PostProcess.Schema.Column<uint>("motionBlurEnabled");
    private static readonly ColumnField<float> MotionBlurShutterField = LightingComponents.PostProcess.Schema.Column<float>("motionBlurShutter");

    public TonemapOperator Tonemap { get => (TonemapOperator)Get(TonemapField); init => Set(TonemapField, (uint)value); }
    public float Exposure { get => Get(ExposureField); init => Set(ExposureField, value); }
    public bool BloomEnabled { get => Get(BloomEnabledField) != 0u; init => Set(BloomEnabledField, value ? 1u : 0u); }
    public float BloomThreshold { get => Get(BloomThresholdField); init => Set(BloomThresholdField, value); }
    public float BloomIntensity { get => Get(BloomIntensityField); init => Set(BloomIntensityField, value); }
    public float BloomKnee { get => Get(BloomKneeField); init => Set(BloomKneeField, value); }
    public FogMode FogMode { get => (FogMode)Get(FogModeField); init => Set(FogModeField, (uint)value); }
    public Vector3 FogColor { get => Get(FogColorField); init => Set(FogColorField, value); }
    public float FogStart { get => Get(FogStartField); init => Set(FogStartField, value); }
    public float FogEnd { get => Get(FogEndField); init => Set(FogEndField, value); }
    public float FogDensity { get => Get(FogDensityField); init => Set(FogDensityField, value); }
    public float FogHeight { get => Get(FogHeightField); init => Set(FogHeightField, value); }
    public float FogHeightFalloff { get => Get(FogHeightFalloffField); init => Set(FogHeightFalloffField, value); }
    public float FogMaxOpacity { get => Get(FogMaxOpacityField); init => Set(FogMaxOpacityField, value); }
    public float FogScattering { get => Get(FogScatteringField); init => Set(FogScatteringField, value); }
    public float FogAnisotropy { get => Get(FogAnisotropyField); init => Set(FogAnisotropyField, value); }
    public bool VolumetricFog { get => Get(VolumetricFogField) != 0u; init => Set(VolumetricFogField, value ? 1u : 0u); }
    public float VolumetricFogDistance { get => Get(VolumetricFogDistanceField); init => Set(VolumetricFogDistanceField, value); }
    public float GradeTemperature { get => Get(GradeTemperatureField); init => Set(GradeTemperatureField, value); }
    public float GradeTint { get => Get(GradeTintField); init => Set(GradeTintField, value); }
    public float GradeContrast { get => Get(GradeContrastField); init => Set(GradeContrastField, value); }
    public float GradeSaturation { get => Get(GradeSaturationField); init => Set(GradeSaturationField, value); }
    public Vector3 GradeShadows { get => Get(GradeShadowsField); init => Set(GradeShadowsField, value); }
    public Vector3 GradeMidtones { get => Get(GradeMidtonesField); init => Set(GradeMidtonesField, value); }
    public Vector3 GradeHighlights { get => Get(GradeHighlightsField); init => Set(GradeHighlightsField, value); }
    public uint GradeLut { get => Get(GradeLutField); init => Set(GradeLutField, value); }
    public float GradeLutIntensity { get => Get(GradeLutIntensityField); init => Set(GradeLutIntensityField, value); }
    public float VignetteIntensity { get => Get(VignetteIntensityField); init => Set(VignetteIntensityField, value); }
    public float VignetteSmoothness { get => Get(VignetteSmoothnessField); init => Set(VignetteSmoothnessField, value); }
    public bool AutoExposure { get => Get(AutoExposureField) != 0u; init => Set(AutoExposureField, value ? 1u : 0u); }
    public float AutoExposureMinEv { get => Get(AutoExposureMinEvField); init => Set(AutoExposureMinEvField, value); }
    public float AutoExposureMaxEv { get => Get(AutoExposureMaxEvField); init => Set(AutoExposureMaxEvField, value); }
    public float AutoExposureSpeedUp { get => Get(AutoExposureSpeedUpField); init => Set(AutoExposureSpeedUpField, value); }
    public float AutoExposureSpeedDown { get => Get(AutoExposureSpeedDownField); init => Set(AutoExposureSpeedDownField, value); }
    public bool AoEnabled { get => Get(AoEnabledField) != 0u; init => Set(AoEnabledField, value ? 1u : 0u); }
    public float AoRadius { get => Get(AoRadiusField); init => Set(AoRadiusField, value); }
    public float AoIntensity { get => Get(AoIntensityField); init => Set(AoIntensityField, value); }
    public float AoPower { get => Get(AoPowerField); init => Set(AoPowerField, value); }
    public bool SsilEnabled { get => Get(SsilEnabledField) != 0u; init => Set(SsilEnabledField, value ? 1u : 0u); }
    public float SsilIntensity { get => Get(SsilIntensityField); init => Set(SsilIntensityField, value); }
    public float SsilRadius { get => Get(SsilRadiusField); init => Set(SsilRadiusField, value); }
    public bool SsrEnabled { get => Get(SsrEnabledField) != 0u; init => Set(SsrEnabledField, value ? 1u : 0u); }
    public float SsrIntensity { get => Get(SsrIntensityField); init => Set(SsrIntensityField, value); }
    public float SsrMaxRoughness { get => Get(SsrMaxRoughnessField); init => Set(SsrMaxRoughnessField, value); }
    public bool DofEnabled { get => Get(DofEnabledField) != 0u; init => Set(DofEnabledField, value ? 1u : 0u); }
    /// <summary>How far away things are sharp, in meters.</summary>
    public float DofFocusDistance { get => Get(DofFocusDistanceField); init => Set(DofFocusDistanceField, value); }
    /// <summary>The f-number of the lens: the smaller, the wider it opens and the more it blurs.</summary>
    public float DofAperture { get => Get(DofApertureField); init => Set(DofApertureField, value); }
    /// <summary>How much more it blurs than a full-frame camera with the field of view of the View.</summary>
    public float DofBlurScale { get => Get(DofBlurScaleField); init => Set(DofBlurScaleField, value); }
    public bool MotionBlurEnabled { get => Get(MotionBlurEnabledField) != 0u; init => Set(MotionBlurEnabledField, value ? 1u : 0u); }
    /// <summary>How long the shutter is open, in seconds of game time.</summary>
    public float MotionBlurShutter { get => Get(MotionBlurShutterField); init => Set(MotionBlurShutterField, value); }
    public float SsrThickness { get => Get(SsrThicknessField); init => Set(SsrThicknessField, value); }

    /// <summary>The loaded asset of <see cref="GradeLut"/>.</summary>
    public ColorLut? ResolvedLut { get; init; }
}

/// <summary>Extracted dynamic light buffer, sky, and post-processing snapshot populated during Extract.</summary>
public sealed record ExtractedLightingData
{
    public required Lighting Lighting { get; init; }
    public bool OverridesLighting { get; init; }
    public required byte[] Lights { get; init; }
    public int LightCount { get; init; }
    /// <summary>How many lights of the Scene are past the limit and left out of <see cref="Lights"/>.</summary>
    public int LightsNotDrawn { get; init; }
    public bool CastShadows { get; init; } = true;
    /// <summary>Null without a Directional Light.</summary>
    public SunShadowSettings? SunShadow { get; init; }
    public SkySettings? Sky { get; init; }
    public PostProcessSettings? PostProcess { get; init; }
    public IReadOnlyList<LocalShadowCaster> LocalShadowCasters { get; init; } = [];
    public IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes { get; init; } = [];
    /// <summary>The records of <see cref="Fog.FogVolumes"/>.</summary>
    public byte[] FogVolumes { get; init; } = [];
    /// <summary>How many fog volumes of the Scene are past the limit and left out of <see cref="FogVolumes"/>.</summary>
    public int FogVolumesNotShown { get; init; }
}

/// <summary>Live per-frame lighting and clock accessor passed into Render Features.</summary>
public interface IFrameInputs
{
    Lighting Lighting { get; }
    float Time { get; }
    /// <summary>The seconds of the game since the last picture: fewer in slow motion, none while it is paused.</summary>
    float DeltaTime => 0f;
    /// <summary>The real seconds since the last picture, whatever the clock of the game does; 0 when they are not known, as where no Step draws it.</summary>
    double RealDelta => 0.0;
    byte[]? Lights { get; }
    bool CastShadows { get; }
    SunShadowSettings? SunShadow { get; }
    SkySettings? Sky { get; }
    PostProcessSettings? PostProcess { get; }
    IReadOnlyList<LocalShadowCaster> LocalShadowCasters => [];
    IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes => [];
    ReflectionProbeRuntimeStore? ReflectionProbeStore => null;
    byte[] FogVolumes => [];
    IReadOnlyList<PlacedDecal> Decals => [];
    MovingAir? Air => null;
}

/// <summary>Simple immutable <see cref="IFrameInputs"/> for standalone / offscreen studios and tests.</summary>
public sealed class StaticFrameInputs : IFrameInputs
{
    public Lighting Lighting { get; set; } = Lighting.Default;
    public float Time { get; set; }
    public float DeltaTime { get; set; }
    public byte[]? Lights { get; set; }
    public bool CastShadows { get; set; } = true;
    public SunShadowSettings? SunShadow { get; set; }
    public SkySettings? Sky { get; set; }
    public PostProcessSettings? PostProcess { get; set; }
    public IReadOnlyList<LocalShadowCaster> LocalShadowCasters { get; set; } = [];
    public IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes { get; set; } = [];
    public ReflectionProbeRuntimeStore? ReflectionProbeStore { get; set; }
}

/// <summary>Scene lighting resources surviving GPU device loss (<c>state: false</c>).</summary>
public static class SceneLightingResources
{
    /// <summary>Minimum valid GPU <c>LightBuffer</c>: 16 B header + 1 zeroed 64 B entry = 80 B.</summary>
    public static readonly byte[] EmptyLightsBuffer = new byte[80];

    public static ResourceDefinition<Lighting> SceneLighting { get; } =
        ResourceDefinition.DefineObject<Lighting>("icicle.SceneLighting", state: false);

    public static ResourceDefinition ExtractedLighting { get; } =
        ResourceDefinition.DefineObject<ExtractedLightingData>("icicle.ExtractedLighting", state: false);

    public static IFrameInputs FromWorld(World world) => new WorldFrameInputs(world);

    private sealed class WorldFrameInputs(World world) : IFrameInputs
    {
        public Lighting Lighting
        {
            get
            {
                var ex = world.GetObjectResource<ExtractedLightingData>(ExtractedLighting);
                if (ex is not null && ex.OverridesLighting) return ex.Lighting;
                return world.GetObjectResource<Lighting>(SceneLighting) ?? Lighting.Default;
            }
        }

        public float Time => world.GetResource(CoreResources.Time).Elapsed;
        public float DeltaTime => world.GetResource(CoreResources.Time).Dt;
        // Not GameClock.UnscaledDelta, which stands still in an App that is edited.
        public double RealDelta => world.GetObjectResource<StepNumber>(CoreResources.StepNumber)?.Plan.Dt ?? 0.0;

        public byte[]? Lights => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.Lights;
        public bool CastShadows => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.CastShadows ?? true;
        public SunShadowSettings? SunShadow => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.SunShadow;
        public SkySettings? Sky => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.Sky;
        public PostProcessSettings? PostProcess => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.PostProcess;
        public IReadOnlyList<LocalShadowCaster> LocalShadowCasters =>
            world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.LocalShadowCasters ?? [];
        public IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes =>
            world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.ReflectionProbes ?? [];
        public byte[] FogVolumes => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.FogVolumes ?? [];
        public IReadOnlyList<PlacedDecal> Decals => world.GetObjectResource<PlacedDecals>(DecalPlugin.Extracted)?.All ?? [];
        public MovingAir? Air => world.FindObjectResource<MovingAir>(MovingAir.Definition);
        public ReflectionProbeRuntimeStore? ReflectionProbeStore =>
            world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
    }
}

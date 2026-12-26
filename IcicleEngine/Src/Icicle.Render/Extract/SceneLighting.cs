using System.Numerics;
using Icicle.Core;
using Icicle.Render.Gi;

namespace Icicle.Render.Extract;

/// <summary>What a PointLight or SpotLight needs to cast shadows.</summary>
public readonly record struct LocalShadowLight(
    uint Kind,
    Vector3 Position,
    Vector3 Direction,
    float Range,
    float OuterAngle,
    float ShadowBias);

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
    BakedEnvMap? AssetEnvMap)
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
    float[] Ground)
{
    public static readonly Lighting Default = new(
        [0.4f, 1f, 0.3f],
        [3f, 3f, 3f],
        [0.3f, 0.35f, 0.4f],
        [0.1f, 0.08f, 0.06f]);
}

public enum SkyMode
{
    Procedural = 0,
    Gradient = 1,
    Solid = 2,
    Hdri = 3,
}

public sealed record SkySettings
{
    public static readonly SkySettings Default = new();

    public SkyMode Mode { get; init; } = SkyMode.Procedural;
    public float[] ZenithColor { get; init; } = [0.16f, 0.34f, 0.72f];
    public float[] HorizonColor { get; init; } = [0.62f, 0.76f, 0.92f];
    public float[] GroundColor { get; init; } = [0.14f, 0.12f, 0.10f];
    public float SunDiscSize { get; init; } = 0.02f;
    public float SunDiscIntensity { get; init; } = 20f;
    public float AmbientIntensity { get; init; } = 1f;
    public uint EnvMap { get; init; }
    public float EnvRotation { get; init; }
    public BakedEnvMap? ResolvedEnvMap { get; init; }
}

public enum TonemapOperator
{
    PbrNeutral = 0,
    Aces = 1,
    Agx = 2,
    Reinhard = 3,
    None = 4,
}

public enum FogMode
{
    None = 0,
    Linear = 1,
    Exp2 = 2,
}

public sealed record PostProcessSettings
{
    public static readonly PostProcessSettings Default = new();

    public TonemapOperator Tonemap { get; init; } = TonemapOperator.PbrNeutral;
    public float Exposure { get; init; }
    public bool BloomEnabled { get; init; }
    public float BloomThreshold { get; init; } = 1f;
    public float BloomIntensity { get; init; } = 0.35f;
    public float BloomKnee { get; init; } = 0.5f;
    public FogMode FogMode { get; init; } = FogMode.None;
    public float[] FogColor { get; init; } = [0.62f, 0.74f, 0.88f];
    public float FogStart { get; init; } = 20f;
    public float FogEnd { get; init; } = 120f;
    public float FogDensity { get; init; } = 0.015f;
    public float VignetteIntensity { get; init; }
    public float VignetteSmoothness { get; init; } = 0.5f;
    public bool AutoExposure { get; init; }
    public float AutoExposureMinEv { get; init; } = -4f;
    public float AutoExposureMaxEv { get; init; } = 6f;
    public float AutoExposureSpeedUp { get; init; } = 3f;
    public float AutoExposureSpeedDown { get; init; } = 1.5f;
    public bool AoEnabled { get; init; }
    public float AoRadius { get; init; } = 0.75f;
    public float AoIntensity { get; init; } = 1f;
    public float AoPower { get; init; } = 1.5f;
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
    public float? ShadowDistance { get; init; }
    public SkySettings? Sky { get; init; }
    public PostProcessSettings? PostProcess { get; init; }
    public IReadOnlyList<LocalShadowCaster> LocalShadowCasters { get; init; } = [];
    public IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes { get; init; } = [];
}

/// <summary>Live per-frame lighting and clock accessor passed into Render Features.</summary>
public interface IFrameInputs
{
    Lighting Lighting { get; }
    float Time { get; }
    float DeltaTime => 0f;
    byte[]? Lights { get; }
    bool CastShadows { get; }
    float? ShadowDistance { get; }
    SkySettings? Sky { get; }
    PostProcessSettings? PostProcess { get; }
    IReadOnlyList<LocalShadowCaster> LocalShadowCasters => [];
    IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes => [];
    ReflectionProbeRuntimeStore? ReflectionProbeStore => null;
}

/// <summary>Simple immutable <see cref="IFrameInputs"/> for standalone / offscreen studios and tests.</summary>
public sealed class StaticFrameInputs : IFrameInputs
{
    public Lighting Lighting { get; set; } = Lighting.Default;
    public float Time { get; set; }
    public float DeltaTime { get; set; }
    public byte[]? Lights { get; set; }
    public bool CastShadows { get; set; } = true;
    public float? ShadowDistance { get; set; }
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

    public static ResourceDefinition SceneLighting { get; } =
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

        public float Time
        {
            get
            {
                var words = world.GetResourceWords(CoreResources.Time);
                return words.Length > 1 ? BitConverter.UInt32BitsToSingle(words[1]) : 0f;
            }
        }

        public float DeltaTime
        {
            get
            {
                var words = world.GetResourceWords(CoreResources.Time);
                return words.Length > 0 ? BitConverter.UInt32BitsToSingle(words[0]) : 0f;
            }
        }

        public byte[]? Lights => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.Lights;
        public bool CastShadows => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.CastShadows ?? true;
        public float? ShadowDistance => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.ShadowDistance;
        public SkySettings? Sky => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.Sky;
        public PostProcessSettings? PostProcess => world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.PostProcess;
        public IReadOnlyList<LocalShadowCaster> LocalShadowCasters =>
            world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.LocalShadowCasters ?? [];
        public IReadOnlyList<ExtractedReflectionProbe> ReflectionProbes =>
            world.GetObjectResource<ExtractedLightingData>(ExtractedLighting)?.ReflectionProbes ?? [];
        public ReflectionProbeRuntimeStore? ReflectionProbeStore =>
            world.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource);
    }
}

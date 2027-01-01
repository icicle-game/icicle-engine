using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Fog;
using Icicle.Render.Gi;
using Icicle.Render.OpaqueGeometry;

namespace Icicle.Render;

/// <summary>
/// What shines in the Scene. <see cref="Lights"/> starts with the sun, the first Directional Light or else the Scene's base
/// <see cref="Extract.Lighting"/>; the other lights follow by Entity.
/// </summary>
/// <param name="FromScene">A light or sky Entity set this, not only the base Lighting.</param>
public sealed record SceneIllumination(Lighting Lighting, bool FromScene, SkySettings? Sky, IReadOnlyList<SceneLight> Lights);

/// <summary>Light from far away that shines along the Entity's -Z everywhere. The one of the lowest Entity is the sun, and only the sun draws shadows.</summary>
[IcicleComponent("icicle.DirectionalLight", Icon = "light-directional", IconRank = 70, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct DirectionalLight
{
    /// <summary>Color of the light, multiplied by <see cref="Intensity"/>.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 Color = Vector3.One;

    /// <summary>Brightness of the light: a white surface that faces it shows about a third of this, before exposure.</summary>
    [IcicleField(Min = 0, Max = 1000, Animatable = true)]
    public float Intensity = 3f;

    /// <summary>Whether things cast shadows in this light. For lights other than the sun it only counts in a lightmap bake.</summary>
    [IcicleField(AsNumber = true)]
    public bool CastShadows = true;

    /// <summary>How far from the Camera shadows show; they fade out over the last tenth.</summary>
    [IcicleField(Min = 1, Max = 1000, Unit = "m")]
    public float ShadowDistance = 100f;

    /// <summary>How many shadow maps share <see cref="ShadowDistance"/>, each for a deeper part of it than the one before. More make near shadows finer; <see cref="VirtualShadows"/> takes their place.</summary>
    [IcicleField(Min = 1, Max = SunCascades.Most)]
    public uint ShadowCascades = (uint)SunCascades.Most;

    /// <summary>Draws shadows about as fine as the pixels of the picture at any distance. Only Cameras on the Render Path <c>icicle.deferred</c> do so; others keep cascades.</summary>
    [IcicleField(AsNumber = true)]
    public bool VirtualShadows;

    /// <summary>How wide the light looks in the sky. The wider, the softer a shadow gets away from what casts it; 0 makes hard edges.</summary>
    [IcicleField(Min = 0, Max = 0.5, Unit = "rad", Animatable = true)]
    public float SourceAngle = 0.0093f;
}

/// <summary>Light that shines from the Entity in all directions.</summary>
[IcicleComponent("icicle.PointLight", Icon = "light-point", IconRank = 70, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct PointLight
{
    /// <summary>Color of the light, multiplied by <see cref="Intensity"/>.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 Color = Vector3.One;

    /// <summary>Brightness one meter away; it falls with the square of the distance. 0 turns the light off.</summary>
    [IcicleField(Min = 0, Max = 10000, Animatable = true)]
    public float Intensity = 10f;

    /// <summary>Distance at which the light has faded to nothing.</summary>
    [IcicleField(Min = 0.01, Max = 1000, Unit = "m", Animatable = true)]
    public float Range = 10f;

    /// <summary>Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Point Light takes 6; a light that finds too few left casts none.</summary>
    [IcicleField(AsNumber = true)]
    public bool CastShadows;

    /// <summary>How far a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map.</summary>
    [IcicleField(Min = 0, Max = 0.1, Unit = "m")]
    public float ShadowBias = 0.002f;

    /// <summary>Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges.</summary>
    [IcicleField(Min = 0, Max = 10, Unit = "m", Animatable = true)]
    public float SourceRadius;
}

/// <summary>Light that shines from the Entity in a cone along its -Z.</summary>
[IcicleComponent("icicle.SpotLight", Icon = "light-spot", IconRank = 70, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct SpotLight
{
    /// <summary>Color of the light, multiplied by <see cref="Intensity"/>.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 Color = Vector3.One;

    /// <summary>Brightness one meter away in the middle of the cone; it falls with the square of the distance. 0 turns the light off.</summary>
    [IcicleField(Min = 0, Max = 10000, Animatable = true)]
    public float Intensity = 20f;

    /// <summary>Distance at which the light has faded to nothing.</summary>
    [IcicleField(Min = 0.01, Max = 1000, Unit = "m", Animatable = true)]
    public float Range = 15f;

    /// <summary>Angle from the middle of the cone up to which the light is at full brightness. It counts as <see cref="OuterAngle"/> when it is larger.</summary>
    [IcicleField(Min = 0, Max = 1.55, Unit = "rad", Animatable = true)]
    public float InnerAngle = 0.35f;

    /// <summary>Angle from the middle of the cone to its edge, where the light ends: half of the whole opening.</summary>
    [IcicleField(Min = 0.01, Max = 1.56, Unit = "rad", Animatable = true)]
    public float OuterAngle = 0.55f;

    /// <summary>Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Spot Light takes 1; a light that finds none left casts none.</summary>
    [IcicleField(AsNumber = true)]
    public bool CastShadows;

    /// <summary>How far a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map.</summary>
    [IcicleField(Min = 0, Max = 0.1, Unit = "m")]
    public float ShadowBias = 0.002f;

    /// <summary>Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges.</summary>
    [IcicleField(Min = 0, Max = 10, Unit = "m", Animatable = true)]
    public float SourceRadius;
}

/// <summary>The sky behind a 3D Scene, with the ambient light and the reflections it gives. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume.</summary>
[IcicleComponent("icicle.SkyEnvironment", Icon = "light-directional", IconRank = 70, Requires = [typeof(InheritedVisibility)])]
public partial struct SkyEnvironment
{
    /// <summary>What the sky looks like. Each mode uses only some of the fields.</summary>
    public SkyMode Mode;

    /// <summary>Color of the sky straight up. Ambient light from above is the mean of it and <see cref="HorizonColor"/>.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 ZenithColor = new(0.16f, 0.34f, 0.72f);

    /// <summary>Color of the sky at the horizon, and of all of it in the mode <see cref="SkyMode.Solid"/>.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 HorizonColor = new(0.62f, 0.76f, 0.92f);

    /// <summary>Color of the sky straight down, and of the ambient light from below.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 GroundColor = new(0.14f, 0.12f, 0.10f);

    /// <summary>Radius of the sun's disc in the mode <see cref="SkyMode.Procedural"/>. It does not change how soft shadows are.</summary>
    [IcicleField(Min = 0, Max = 0.5, Unit = "rad", Animatable = true)]
    public float SunDiscSize = 0.02f;

    /// <summary>Brightness of the sun's disc in the mode <see cref="SkyMode.Procedural"/>. 0 leaves only the halo around it.</summary>
    [IcicleField(Min = 0, Max = 200, Animatable = true)]
    public float SunDiscIntensity = 20f;

    /// <summary>Multiplies the ambient light and the reflections of the sky. In the mode <see cref="SkyMode.Hdri"/> the visible sky too.</summary>
    [IcicleField(Min = 0, Max = 10, Animatable = true)]
    public float AmbientIntensity = 1f;

    /// <summary>The Environment Map that is the sky in the mode <see cref="SkyMode.Hdri"/>; other modes ignore it.</summary>
    [IcicleField(AssetKind = "icicle.envMap")]
    public AssetHandle EnvMap;

    /// <summary>Turns <see cref="EnvMap"/> around the vertical axis.</summary>
    [IcicleField(Min = -6.2831855, Max = 6.2831855, Unit = "rad", Animatable = true)]
    public float EnvRotation;

    /// <summary>Brightness of the glow around the sun in the mode <see cref="SkyMode.Procedural"/>.</summary>
    [IcicleField(Min = 0, Max = 10, Animatable = true)]
    public float SunHaloIntensity = 1f;

    /// <summary>How much of the sky is behind clouds, in the modes <see cref="SkyMode.Procedural"/> and <see cref="SkyMode.Gradient"/>. 0 is a clear sky.</summary>
    [IcicleField(Min = 0, Max = 1, Slider = [0, 1], Animatable = true)]
    public float CloudCover;

    /// <summary>Color of the clouds where the sun shines on them. Where they are thick they are as dark as the sky behind them.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 CloudColor = Vector3.One;

    /// <summary>How far it is from one cloud to the next, when they are 1000 meters up.</summary>
    [IcicleField(Min = 10, Max = 10000, Unit = "m")]
    public float CloudSize = 1000f;

    /// <summary>Where the clouds move, along X and Z.</summary>
    [IcicleField(Unit = "m/s")]
    public Vector2 CloudDrift = new(8f, 4f);
}

/// <summary>Fog, screen effects, exposure and colors of the picture, for Cameras on a 3D Render Path. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume.</summary>
[IcicleComponent("icicle.PostProcess", Icon = "vfx", IconRank = 60, Requires = [typeof(InheritedVisibility)])]
public partial struct PostProcess
{
    /// <summary>How light of any brightness is brought into the range a display shows.</summary>
    public TonemapOperator Tonemap;

    /// <summary>Brightness of the picture in stops: each 1 more doubles it. It also applies on top of <see cref="AutoExposure"/>.</summary>
    [IcicleField(Min = -10, Max = 10, Animatable = true)]
    public float Exposure;

    /// <summary>Lets bright parts of the picture glow into what is around them.</summary>
    [IcicleField(AsNumber = true)]
    public bool BloomEnabled;

    /// <summary>Brightness after exposure from which a pixel glows.</summary>
    [IcicleField(Min = 0, Max = 10, Animatable = true)]
    public float BloomThreshold = 1f;

    /// <summary>How strong the glow is; 0 turns it off.</summary>
    [IcicleField(Min = 0, Max = 4, Animatable = true)]
    public float BloomIntensity = 0.35f;

    /// <summary>How gradually the glow sets in around <see cref="BloomThreshold"/>, as a share of it; 0 is a sharp limit.</summary>
    [IcicleField(Min = 0, Max = 1)]
    public float BloomKnee = 0.5f;

    /// <summary>How the fog that fills the whole Scene thickens.</summary>
    public FogMode FogMode;

    /// <summary>Color of the fog. It stays the same in the dark; <see cref="FogScattering"/> adds the light of the lights to it.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 FogColor = new(0.62f, 0.74f, 0.88f);

    /// <summary>Distance at which <see cref="FogMode.Linear"/> fog begins.</summary>
    [IcicleField(Min = 0, Max = 5000, Unit = "m")]
    public float FogStart = 20f;

    /// <summary>Distance at which <see cref="FogMode.Linear"/> fog is at its thickest.</summary>
    [IcicleField(Min = 0.1, Max = 10000, Unit = "m")]
    public float FogEnd = 120f;

    /// <summary>Thickness per meter of <see cref="FogMode.Exp2"/> fog, and of <see cref="FogMode.Height"/> fog at <see cref="FogHeight"/>.</summary>
    [IcicleField(Min = 0, Max = 1)]
    public float FogDensity = 0.015f;

    /// <summary>World height at which <see cref="FogMode.Height"/> fog is as thick as <see cref="FogDensity"/> says; it is thicker below.</summary>
    [IcicleField(Min = -10000, Max = 10000, Unit = "m", Animatable = true)]
    public float FogHeight;

    /// <summary>How fast <see cref="FogMode.Height"/> fog thins out upward: at 0.2 it halves every 3.5 meters, at 0 it is the same at all heights.</summary>
    [IcicleField(Min = 0, Max = 10)]
    public float FogHeightFalloff = 0.2f;

    /// <summary>The largest share of what is behind it that fog hides; at 1 it can hide everything.</summary>
    [IcicleField(Min = 0, Max = 1, Animatable = true)]
    public float FogMaxOpacity = 1f;

    /// <summary>How strongly <see cref="FogMode.Height"/> fog lights up in the light of the sun, and of all lights where <see cref="VolumetricFog"/> reaches. Fog Volumes ignore it.</summary>
    [IcicleField(Min = 0, Max = 10, Animatable = true)]
    public float FogScattering = 1f;

    /// <summary>Where fog lights up most: above 0 when looking toward a light, below 0 when looking away from it, at 0 equally.</summary>
    [IcicleField(Min = -0.9, Max = 0.9)]
    public float FogAnisotropy = 0.2f;

    /// <summary>Computes the fog near the Camera so that lights and shadows show in it as shafts. It needs <see cref="FogMode.Height"/> fog or a Fog Volume.</summary>
    [IcicleField(AsNumber = true)]
    public bool VolumetricFog;

    /// <summary>How far from the Camera <see cref="VolumetricFog"/> reaches. Beyond it Fog Volumes do not show; <see cref="FogMode.Linear"/> and <see cref="FogMode.Exp2"/> fog only begin there.</summary>
    [IcicleField(Min = 1, Max = 1000, Unit = "m")]
    public float VolumetricFogDistance = 64f;

    /// <summary>White balance: above 0 the picture gets warmer, below 0 cooler.</summary>
    [IcicleField(Min = -100, Max = 100, Animatable = true)]
    public float GradeTemperature;

    /// <summary>White balance: above 0 the picture turns toward magenta, below 0 toward green.</summary>
    [IcicleField(Min = -100, Max = 100, Animatable = true)]
    public float GradeTint;

    /// <summary>Contrast around middle gray: 1 changes nothing, 0 makes all brightness the same.</summary>
    [IcicleField(Min = 0, Max = 4, Animatable = true)]
    public float GradeContrast = 1f;

    /// <summary>Strength of colors: 1 changes nothing, 0 is black and white.</summary>
    [IcicleField(Min = 0, Max = 4, Animatable = true)]
    public float GradeSaturation = 1f;

    /// <summary>Color that the dark parts of the picture are multiplied by; white changes nothing.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 GradeShadows = Vector3.One;

    /// <summary>Color that the parts of medium brightness are multiplied by; white changes nothing.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 GradeMidtones = Vector3.One;

    /// <summary>Color that the bright parts of the picture are multiplied by; white changes nothing.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 GradeHighlights = Vector3.One;

    /// <summary>Color LUT that replaces each color after tone mapping; empty changes nothing.</summary>
    [IcicleField(AssetKind = "icicle.colorLut")]
    public AssetHandle GradeLut;

    /// <summary>How much of the colors of <see cref="GradeLut"/> is mixed in; 0 turns it off.</summary>
    [IcicleField(Min = 0, Max = 1, Animatable = true)]
    public float GradeLutIntensity = 1f;

    /// <summary>How much the picture darkens toward its corners: 0 not at all, 1 to black.</summary>
    [IcicleField(Min = 0, Max = 1, Animatable = true)]
    public float VignetteIntensity;

    /// <summary>How far the darkening reaches in from the corners; at 1 it begins in the middle of the picture.</summary>
    [IcicleField(Min = 0.01, Max = 1)]
    public float VignetteSmoothness = 0.5f;

    /// <summary>Adapts the exposure to the average brightness of the picture, in which the middle counts most.</summary>
    [IcicleField(AsNumber = true)]
    public bool AutoExposure;

    /// <summary>The darkest average the exposure adapts to, as a power of 2; darker pictures stay dark.</summary>
    [IcicleField(Min = -12, Max = 12, Animatable = true)]
    public float AutoExposureMinEv = -4f;

    /// <summary>The brightest average the exposure adapts to, as a power of 2; brighter pictures stay bright.</summary>
    [IcicleField(Min = -12, Max = 16, Animatable = true)]
    public float AutoExposureMaxEv = 6f;

    /// <summary>How fast the exposure adapts when the picture gets brighter: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %.</summary>
    [IcicleField(Min = 0.01, Max = 20, Animatable = true)]
    public float AutoExposureSpeedUp = 3f;

    /// <summary>How fast the exposure adapts when the picture gets darker: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %.</summary>
    [IcicleField(Min = 0.01, Max = 20, Animatable = true)]
    public float AutoExposureSpeedDown = 1.5f;

    /// <summary>Darkens corners and places where opaque surfaces come close to each other (ambient occlusion).</summary>
    [IcicleField(AsNumber = true)]
    public bool AoEnabled;

    /// <summary>How far surfaces darken each other, up to 64 pixels of the picture.</summary>
    [IcicleField(Min = 0.05, Max = 10, Unit = "m", Animatable = true)]
    public float AoRadius = 0.75f;

    /// <summary>How strong the darkening is; 0 shows none.</summary>
    [IcicleField(Min = 0, Max = 4, Animatable = true)]
    public float AoIntensity = 1f;

    /// <summary>Exponent of the darkening: above 1 it gets deeper, below 1 lighter.</summary>
    [IcicleField(Min = 0.25, Max = 8, Animatable = true)]
    public float AoPower = 1.5f;

    /// <summary>Lets what is bright in the picture light the opaque surfaces near it (screen-space indirect light).</summary>
    [IcicleField(AsNumber = true)]
    public bool SsilEnabled;

    /// <summary>Multiplies that light; 0 turns it off.</summary>
    [IcicleField(Min = 0, Max = 8, Animatable = true)]
    public float SsilIntensity = 1f;

    /// <summary>How far surfaces light each other.</summary>
    [IcicleField(Min = 0.05, Max = 50, Unit = "m", Animatable = true)]
    public float SsilRadius = 3f;

    /// <summary>Lets smooth opaque surfaces reflect what the picture shows (screen-space reflections). Where it shows nothing fitting, Reflection Probes and the sky stay.</summary>
    [IcicleField(AsNumber = true)]
    public bool SsrEnabled;

    /// <summary>How much of these reflections replaces those of Reflection Probes and the sky; 0 turns them off.</summary>
    [IcicleField(Min = 0, Max = 1, Animatable = true)]
    public float SsrIntensity = 1f;

    /// <summary>Roughness from which surfaces no longer reflect the picture; the reflection fades out over the last quarter below it.</summary>
    [IcicleField(Min = 0, Max = 1, Animatable = true)]
    public float SsrMaxRoughness = 0.6f;

    /// <summary>How thick things in the picture count as. A reflected ray that passes farther behind them goes on.</summary>
    [IcicleField(Min = 0.001, Max = 10, Unit = "m")]
    public float SsrThickness = 0.25f;

    /// <summary>Blurs what is nearer or farther than <see cref="DofFocusDistance"/> (depth of field). It does nothing for an orthographic Camera.</summary>
    [IcicleField(AsNumber = true)]
    public bool DofEnabled;

    /// <summary>Distance at which things are sharp.</summary>
    [IcicleField(Min = 0.01, Max = 100000, Unit = "m", Animatable = true)]
    public float DofFocusDistance = 10f;

    /// <summary>The f-number of the lens: the smaller, the stronger the blur.</summary>
    [IcicleField(Min = 0.5, Max = 64, Animatable = true)]
    public float DofAperture = 2.8f;

    /// <summary>Multiplies the blur: 1 is that of a full-frame camera with the same field of view, 0 turns it off.</summary>
    [IcicleField(Min = 0, Max = 16, Animatable = true)]
    public float DofBlurScale = 1f;

    /// <summary>Blurs what moves across the picture along its way, also when only the Camera moves. While game time stands still there is no blur.</summary>
    [IcicleField(AsNumber = true)]
    public bool MotionBlurEnabled;

    /// <summary>How long the shutter is open, in game time: the longer, the longer the streaks. 0 turns the blur off.</summary>
    [IcicleField(Min = 0, Max = 0.1, Unit = "s", Animatable = true)]
    public float MotionBlurShutter = 1f / 120f;
}

/// <summary>A box in which shiny surfaces reflect what is around its Entity instead of the sky. At most 16 count at once.</summary>
[IcicleComponent("icicle.ReflectionProbe", Icon = "light-point", IconRank = 70, Requires = [typeof(Transform), typeof(InheritedVisibility)])]
public partial struct ReflectionProbe
{
    /// <summary>The Environment Map to reflect. Empty takes the one baked for this Entity, which its Baked Reflection names; without either the probe does nothing.</summary>
    [IcicleField(AssetKind = "icicle.envMap")]
    public AssetHandle EnvMap;

    /// <summary>Half the size of the box along the Entity's axes, before its scale.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 HalfExtents = new(5f, 5f, 5f);

    /// <summary>How far inside the box the reflection reaches full strength; 0 makes a sharp edge.</summary>
    [IcicleField(Min = 0, Max = 100, Unit = "m")]
    public float BlendDistance = 1f;

    /// <summary>Reflects as if the surroundings were on the sides of the box, as in a room. Off, they are infinitely far away.</summary>
    [IcicleField(AsNumber = true)]
    public bool BoxProjection = true;

    /// <summary>Multiplies the reflection; 0 turns the probe off.</summary>
    [IcicleField(Min = 0, Max = 10, Animatable = true)]
    public float Intensity = 1f;

    /// <summary>Where probes overlap, the higher one covers the lower; of equal ones the smallest box does.</summary>
    public int Priority;
    /// <summary>How far from the Entity, along its axes and before its scale, the surroundings are baked from.</summary>
    [IcicleField(Unit = "m")]
    public Vector3 CaptureOffset;
}

/// <summary>Where the surroundings baked for a Reflection Probe are. Baking the Reflection Probes writes it.</summary>
[IcicleComponent("icicle.BakedReflection", Icon = "light-point", Requires = [typeof(ReflectionProbe)])]
public partial struct BakedReflection
{
    /// <summary>The file that holds them.</summary>
    [IcicleField(AssetKind = "icicle.bakedLighting")]
    public AssetHandle Lighting;
    /// <summary>The name of the Environment Map in that file. When the file has none of this name, it is from another bake and the probe does nothing.</summary>
    public uint Map;
}

/// <summary>Adds fog inside its Volume or clears it there. It only shows with volumetric fog in the post-processing, and at most 64 do at once.</summary>
[IcicleComponent("icicle.FogVolume", Icon = "vfx", IconRank = 40, Requires = [typeof(Volume), typeof(InheritedVisibility)])]
public partial struct FogVolume
{
    /// <summary>Thickness per meter that the Volume adds; below 0 it takes fog away. Volumes that overlap add up.</summary>
    [IcicleField(Min = -10, Max = 10, Animatable = true)]
    public float Density = 0.1f;

    /// <summary>Color of the fog in white light. Without light from the sky or lights this fog is black.</summary>
    [IcicleField(Color = true, Animatable = true)]
    public Vector3 Color = Vector3.One;
}

/// <summary>Light, sky, and post-processing ECS components plus deterministic extraction with <see cref="VolumeMath"/> blending.</summary>
public static class LightingComponents
{
    /// <summary>The most Point and Spot Lights that are drawn at once; those beyond stay dark, and the log says so.</summary>
    public const int MaxDynamicLights = 256;
    public const uint KindDirectional = 0u;
    public const uint KindPoint = 1u;
    public const uint KindSpot = 2u;

    [ThreadStatic]
    private static byte[]? t_lightScratch;

    public static ComponentDefinition<DirectionalLight> DirectionalLight => global::Icicle.Render.DirectionalLight.Definition;

    public static ComponentDefinition<PointLight> PointLight => global::Icicle.Render.PointLight.Definition;

    public static ComponentDefinition<SpotLight> SpotLight => global::Icicle.Render.SpotLight.Definition;

    public static ComponentDefinition<SkyEnvironment> SkyEnvironment => global::Icicle.Render.SkyEnvironment.Definition;

    public static ComponentDefinition<PostProcess> PostProcess => global::Icicle.Render.PostProcess.Definition;

    public static ComponentDefinition<ReflectionProbe> ReflectionProbe => global::Icicle.Render.ReflectionProbe.Definition;

    public static ComponentDefinition<BakedReflection> BakedReflection => global::Icicle.Render.BakedReflection.Definition;

    public static ComponentDefinition<FogVolume> FogVolume => global::Icicle.Render.FogVolume.Definition;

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
    private static readonly ColumnField<uint> BakedLightingField = BakedReflection.Schema.Column<uint>("lighting");
    private static readonly ColumnField<uint> BakedMapField = BakedReflection.Schema.Column<uint>("map");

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
            if (viewpoint is not null) volumes = VolumesAtCamera.Place(world, volumes, viewpoint);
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
                skyAmbient = Rgb(SkyGradient.Of(sky).Mean * a);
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

        var (fogVolumes, fogVolumesNotShown) = FogVolumes.Extract(world, hidden, SamplePos, previous?.FogVolumes);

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

        var probes = new List<ExtractedReflectionProbe>();
        world.Query(ReflectionProbeQuerySpec).ForEachChunk((chunk, from, to) =>
        {
            if (!chunk.TryGetColumn(ReflectionProbe, out var rpCol) ||
                !chunk.TryGetColumn(CoreComponents.GlobalTransform, out var gtCol) ||
                !chunk.TryGetColumn(VisibilityComponents.InheritedVisibility, out var visCol))
                return;

            var hasBaked = chunk.TryGetColumn(BakedReflection, out var bakedCol);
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
                var stale = false;
                if (envHandle != 0u && assets?.GetData(envHandle) is BakedEnvMap bakedEnv)
                {
                    envAsset = bakedEnv;
                }
                else if (envHandle == 0u && hasBaked)
                {
                    var lighting = bakedCol.Get(BakedLightingField, row);
                    var file = assets?.GetData(lighting) as BakedLighting;
                    envAsset = file?.Find<BakedEnvMap>(bakedCol.Get(BakedMapField, row));
                    stale = envAsset is null && (file is not null || lighting == 0u);
                }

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
                    envAsset,
                    stale));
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
                    if (world.TryGet<InheritedVisibility>(e, out var visible) && !VisibilityComponents.Drawn(visible.State, hidden, e)) continue;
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
            ctx.World.FindObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)?.Stale
                .Check(next.ReflectionProbes.Any(static probe => probe.StaleBake), ctx.Logger);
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
        "Captures 6 HDR cubemap faces for local icicle.ReflectionProbe entities (or a single entity) and prefilters them into Environment Maps. With scene it keeps them in the .lighting file beside it and refers to them in BakedReflection components; it then returns inverse ops, which undo that in the World, but not in the file.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["scene"] = SceneLightingFile.BakedSceneParam,
                ["entity"] = ValueCodec.EntityRefSchema,
                ["faceSize"] = new JsonObject { ["type"] = "integer", ["minimum"] = 16, ["maximum"] = 1024, ["default"] = ReflectionProbeBaker.DefaultFaceSize },
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (p, ctx) =>
        {
            var path = SceneLightingFile.PathFor(p);
            var (maps, faceSize) = await ReflectionProbeBaker
                .CaptureAsync(ctx, p.EntityOrNull(ctx.App.World, "entity")?.Raw, p.Integer("faceSize"))
                .ConfigureAwait(false);
            return await ReflectionProbeBaker.KeepAsync(ctx, maps, faceSize, path).ConfigureAwait(false);
        });

    public static InspectionMethodDefinition ClearReflectionProbesMethod { get; } = InspectionMethodDefinition.DefineAsync(
        "render.clear_reflection_probes",
        "Clears what was baked for local reflection probes (all or a single entity), with their BakedReflection components, and with scene takes it out of the .lighting file beside it. Returns inverse ops, which undo it in the World, but not in the file.",
        InspectionEffect.Write,
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["scene"] = SceneLightingFile.ClearedSceneParam,
                ["entity"] = ValueCodec.EntityRefSchema,
            },
            ["additionalProperties"] = false,
        },
        new JsonObject { ["type"] = "object" },
        static async (p, ctx) => await ReflectionProbeBaker
            .ClearAsync(ctx, p.EntityOrNull(ctx.App.World, "entity")?.Raw, SceneLightingFile.PathFor(p))
            .ConfigureAwait(false));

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
            LightingComponents.BakedReflection,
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

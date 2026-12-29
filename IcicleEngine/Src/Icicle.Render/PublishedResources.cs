namespace Icicle.Render;

/// <summary>Published render graph resource names shared across features and render paths.</summary>
public static class PublishedResources
{
    public const string View = "icicle.view";
    public const string Lights = "icicle.lights";
    public const string GeometryPool = "icicle.geometryPool";
    public const string InstancePool = "icicle.instancePool";
    public const string Materials = "icicle.materials";
    public const string TexturePages = "icicle.texturePages";
    public const string DrawBuckets = "icicle.drawBuckets";
    public const string VisibleClusters = "icicle.visibleClusters";
    public const string ShadowMap = "icicle.shadowMap";
    /// <summary>Where in the shadow map each of the <c>SunPages</c> is, while the View has them.</summary>
    public const string ShadowPages = "icicle.shadowPages";
    public const string LocalShadows = "icicle.localShadows";
    public const string Decals = "icicle.decals";
    public const string SceneDepth = "icicle.sceneDepth";
    public const string SceneNormal = "icicle.sceneNormal";
    public const string SceneAo = "icicle.sceneAo";
    public const string FogVolume = "icicle.fogVolume";
    /// <summary>What <c>icicle::gi::packed_surface</c> keeps of each opaque surface, while a screen-space effect reads it.</summary>
    public const string SceneSurface = "icicle.sceneSurface";
    public const string SceneId = "icicle.sceneId";
    public const string Hzb = "icicle.hzb";
    public const string VisBuffer = "icicle.visBuffer";
    public const string SceneColor = "icicle.sceneColor";
    public const string Image = "icicle.image";

    public const string SpritePool = "icicle.spritePool";
    public const string SortedSprites = "icicle.sortedSprites";
    public const string SpriteSegments = "icicle.spriteSegments";
    public const string VisibleSprites = "icicle.visibleSprites";
    public const string SpriteDraws = "icicle.spriteDraws";
    public const string SpriteView = "icicle.spriteView";

    public const string GlobalSdf = "icicle.globalSdf";
    public const string GlobalSurface = "icicle.globalSurface";
    public const string GlobalSdfUniforms = "icicle.globalSdfUniforms";
    public const string DdgiUniforms = "icicle.ddgiUniforms";
    public const string DdgiIrradiance = "icicle.ddgiIrradiance";
    public const string DdgiDistance = "icicle.ddgiDistance";
    public const string DdgiProbes = "icicle.ddgiProbes";
    public const string ReflectionProbes = "icicle.reflectionProbes";

    public const string ParticlePool = "icicle.particlePool";
    public const string ParticleLists = "icicle.particleLists";
    public const string ParticleCounters = "icicle.particleCounters";
    public const string ParticleIndirect = "icicle.particleIndirect";
    public const string ParticleConfigs = "icicle.particleConfigs";
    public const string ParticleDepthHistory = "icicle.particleDepthHistory";

    public const string PrevWorlds = "icicle.prevWorlds";
    public const string MotionVectors = "icicle.motionVectors";
    public const string ReactiveMask = "icicle.reactiveMask";
    public const string UpscaledColor = "icicle.upscaledColor";
    /// <summary>The picture in linear light after everything that moved in it blurred; there only while something can.</summary>
    public const string MotionBlurredColor = "icicle.motionBlurredColor";
    public const string UiOverlay = "icicle.uiOverlay";

    public const string DeformJobs = "icicle.deformJobs";
    public const string DeformedGeometry = "icicle.deformedGeometry";
    public const string PrevDeformPositions = "icicle.prevDeformPositions";
}

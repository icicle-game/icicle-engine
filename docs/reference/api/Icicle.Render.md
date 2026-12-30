# Icicle.Render

The types of `Icicle.Render` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [BakedMesh](#bakedmesh): Baked mesh asset data including per-section material references, skin, morphs, and SDFs.
- [BakedTexture](#bakedtexture): A texture's baked pixel or compressed-block pyramid and placement/sampling metadata.
- [Camera](#camera): Draws the World as its Entity sees it, looking along -Z with +Y up.
- [CameraView](#cameraview): What a Camera shows in this frame: where it looks from, how, and into which picture.
- [GiPreset](#gipreset): How finely bounced light is computed: finer looks better, reaches farther and costs more.
- [GlobalIllumination](#globalillumination): Light that bounces between surfaces around the Camera, computed while the Game runs, so it follows lights and things that move.
- [InheritedVisibility](#inheritedvisibility): Whether an Entity shows once all its parents are counted in.
- [Lighting](#lighting): Primary directional sun and hemisphere sky/ground ambient lighting.
- [LightingComponents](#lightingcomponents): Light, sky, and post-processing ECS components plus deterministic extraction with `VolumeMath` blending.
- [LightmapBakeInput](#lightmapbakeinput): What `LightmapBaker` computes lightmaps and light probes from.
- [LightmapBakeInstance](#lightmapbakeinstance): One mesh in the Scene that a bake computes light for, or that stands in its way.
- [LightmapBakeResult](#lightmapbakeresult): What a bake computed.
- [LightmapBakeSettings](#lightmapbakesettings): How fine a bake is, and how long it takes.
- [LightmapBaker](#lightmapbaker): Deterministic CPU raytraced multi-bounce lightmap and 3D volumetric light probe baker.
- [LightmapImportanceRegion](#lightmapimportanceregion): A box in the Scene where the bake is finer.
- [LightmapProbeGrid](#lightmapprobegrid): Uniform 3D volumetric irradiance probe grid (`E / pi` linear RGB per probe).
- [MaterialOverrides](#materialoverrides): Swaps Materials on the mesh of this Entity only, up to 8 pairs.
- [MeshData](#meshdata): A mesh's vertex and cluster streams submitted to `GeometryPool`.
- [MeshRenderer](#meshrenderer): Draws a mesh where its Entity is.
- [MeshSection](#meshsection): A section range inside a `MeshData`.
- [PointLight](#pointlight): Light that shines from the Entity in all directions.
- [PostProcess](#postprocess): Fog, screen effects, exposure and colors of the picture, for Cameras on a 3D Render Path.
- [Primitives](#primitives): Procedural primitive mesh generators producing clustered `MeshData`.
- [ReflectionProbeBaker](#reflectionprobebaker): Offscreen 6-face `Rgba16Float` cubemap capture and GGX octahedral baking for local `icicle.ReflectionProbe`s.
- [RenderFeatureContext](#renderfeaturecontext): What a render feature of the game is made with.
- [RenderFeatureEntry](#renderfeatureentry): Registry entry for `icicle.renderFeature`, wrapping either a ready `IRenderFeature` or a lazy factory.
- [RenderHiddenState](#renderhiddenstate): Non-world render-side hiding/isolation state updated by `render.set_hidden`.
- [RenderPathEntry](#renderpathentry): Registry entry for `icicle.renderPath` (`Verb.Add` and `Verb.Replace`).
- [RenderViews](#renderviews): What the Cameras show in each window, and how: the way it is drawn and the scaling.
- [SceneLight](#scenelight): One light that is on in the Scene, the same for drawing, DDGI and the lightmap bake.
- [SkyEnvironment](#skyenvironment): The sky behind a 3D Scene, with the ambient light and the reflections it gives.
- [Sorting](#sorting): Which Sprites cover which: first by layer, then by order, then by the position along the layer's Sort Axis.
- [SpotLight](#spotlight): Light that shines from the Entity in a cone along its -Z.
- [Sprite](#sprite): A rectangle that shows a texture or a part of it.
- [TerrainMeshes](#terrainmeshes): Draws the patches of a `TerrainStream`; two of them in one game need different names.
- [TileSprites](#tilesprites): Draws a `TileMap` with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in magenta.
- [ToonPlugin](#toonplugin): Registers the Shading Model `icicle.toon`, its components (`icicle.ToonFace`, `icicle.ToonLight`), and the optional `icicle.screen_space_lines` contour feature.
- [UpscalingSettings](#upscalingsettings): How the 3D picture is drawn smaller and scaled up to the window.
- [ViewMode](#viewmode): All 18 debug/render visualization modes in exact shader constant order (`0..17`).
- [ViewTargets](#viewtargets): The pictures that Cameras draw into.
- [VisibilityComponents](#visibilitycomponents): `icicle.Visibility`, `icicle.InheritedVisibility`, hierarchy propagation, and `render.set_hidden`.

## BakedMesh

`record BakedMesh : MeshData, IEquatable<BakedMesh>`

Baked mesh asset data including per-section material references, skin, morphs, and SDFs.

Used in: CliffGate.

- `IReadOnlyList<BakedMeshSection> BakedSections`
- `IReadOnlyList<BakedMeshSdf?>? Sdfs`
- `ushort[]? Joints`
- `ushort[]? Weights`
- `BakedSkin? Skin`
- `IReadOnlyList<BakedMorphTarget>? MorphTargets`
- `BakedMorphDeltas? MorphDeltas`
- `static BakedMesh FromMeshData(MeshData mesh, string material = "")`: Wraps a `MeshData` as a `BakedMesh` assigning `material` to every section.

## BakedTexture

`record BakedTexture : IEquatable<BakedTexture>`

A texture's baked pixel or compressed-block pyramid and placement/sampling metadata.

Used in: TidalStation.

- `TextureColorSpace ColorSpace`
- `TextureUsage Usage`
- `SamplerKind Sampler`
- `<tuple> SourceSize`
- `float PixelsPerUnit`
- `<tuple> Anchor`
- `<tuple>? NineSlice`
- `int Width`: The width of the finest level in pixels.
- `int Height`: The height of the finest level in pixels.
- `IReadOnlyList<byte[]> Levels`: The mip levels from `BakedTexture.FirstLevel` on.
- `int FirstLevel`: The finest of `BakedTexture.Levels`; the finer ones, if any, are stored in `TextureTile`s.
- `string? Tiles`: What the chunk ids of its tiles begin with; null when `BakedTexture.Levels` has every level.
- `GpuTextureFormat Format`
- `GpuTextureFormat EffectiveFormat`: How the pixels are stored: `BakedTexture.Format`, or four bytes per pixel when that says nothing.
- `<tuple> FirstSize`: The size of the first of `BakedTexture.Levels`.

## Camera

`struct Camera`

Draws the World as its Entity sees it, looking along -Z with +Y up.

Used in: Benchmark, FirstPerson, Platformer, TidalStation.

- `int Order`: Cameras with the same target draw from the lowest to the highest, each over those before it.
- `CameraTarget Target`: Where the picture goes.
- `uint Image`: Number of the Image Target to draw, with the Target `CameraTarget.Image`. A Material shows it as `icicle.image:` and the number.
- `uint Width`: Width of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same.
- `uint Height`: Height of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same.
- `Vector4 Viewport`: The part of the target to draw into: x, y, width and height from its top left, as shares from 0 to 1.
- `CameraClear Clear`: What is behind everything the Camera draws.
- `Vector4 ClearColor`: The color behind everything, with the Clear `CameraClear.Color`. Where its alpha is below 1, earlier Cameras show through.
- `uint Layers`: A bit mask that is reported with the View. It does not change what the Camera draws.
- `FixedString64 Path`: The Render Path that draws the picture: `icicle.forwardPlus` or `icicle.visibilityBuffer` for 3D, `icicle.2d` for Sprites. It must be set: a Camera with an empty or unknown one is an error.

## CameraView

`record CameraView : IEquatable<CameraView>`

What a Camera shows in this frame: where it looks from, how, and into which picture.

Used in: Benchmark, PhysicsPile, Swarm, TidalStation.

- `static Entity NoCamera`
- `string Id`
- `Entity Camera`
- `string? Window`: The id of the window that the Camera draws into; null when it draws into an image.
- `RenderPath Path`: The Render Path that draws the View.
- `IGpuTexture Target`
- `int Order`
- `<tuple> Viewport`: The part of the window or image that the Camera fills, in pixels from the top left.
- `float[]? ClearColor`
- `uint Layers`
- `float[] Projection`: The projection matrix as 16 numbers, column after column, from the space of the Camera to the picture.
- `float[] Transform`: The world matrix of the Camera as three rows of four numbers, with its position in 3, 7 and 11.
- `IReadOnlyList<string>? Ties`
- `<tuple>? RenderSize`
- `<tuple>? JitterPx`
- `float[]? JitteredProjection`
- `float[]? PrevTransform`
- `float[]? PrevProjection`
- `bool ResetHistory`
- `ResolvedUpscaling? Upscaling`
- `bool IsOrthographic`: Whether the rays of the View are parallel, instead of parting from the eye.
- `Vector3 Forward`: The direction in the world the View looks along.
- `RenderView ToRenderView(GpuColor? clear = null)`: Builds a `RenderView` linked to this `CameraView` for `RenderGraph.Render`.
- `static CameraView FromContext(ViewContext ctx)`
- `static bool TryFromContext(ViewContext ctx, out CameraView? cv)`: The Camera whose View is drawn now; false when no Camera is behind it, as with a preview.
- `static void Attach(RenderView from, RenderView to)`: Links a cloned `RenderView` (e.g. with `Clear` set) to the same `CameraView`.

## GiPreset

`enum GiPreset`

How finely bounced light is computed: finer looks better, reaches farther and costs more.

Used in: Benchmark.

- `Medium`: 2 cascades of 8 and 24 meters, each with 16 x 8 x 16 probes of 128 rays.
- `Test`: 1 cascade of 8 meters with 8 x 4 x 8 probes of 32 rays: coarse and fast, for automated tests.
- `Low`: 2 cascades of 8 and 24 meters, each with 8 x 6 x 8 probes of 96 rays.
- `High`: 3 cascades of 8, 24 and 72 meters, each with 16 x 8 x 16 probes of 192 rays.

## GlobalIllumination

`struct GlobalIllumination`

Light that bounces between surfaces around the Camera, computed while the Game runs, so it follows lights and things that move.

Used in: Benchmark.

- `bool Enabled`: Computes the bounced light. Off, indirect light comes only from the sky and from lightmaps.
- `GiPreset Preset`: How much is computed: the number of cascades, of probes and of rays.
- `float GiIntensity`: Multiplies the light that surfaces get from the probes.
- `float Hysteresis`: The share of its former light that a probe keeps each frame. Higher is steadier, but follows changes more slowly.
- `float NormalBias`: How far off its surface a point looks the probes up, as a share of their spacing, so that the surface does not block its own light.
- `float ViewBias`: How far toward the Camera a point looks the probes up, as a share of their spacing; it adds to `GlobalIllumination.NormalBias`.
- `float BounceIntensity`: Multiplies the light of every bounce after the first; 0 leaves one bounce.
- `bool RelocationEnabled`: Moves probes out of walls and away from surfaces. Off, probes inside walls are left out instead.
- `Vector4 CascadeRadii`: How far each cascade reaches from its middle, in meters, the finest first. 0 keeps the value of `GlobalIllumination.Preset`, and values past its number of cascades do nothing.
- `float DebugProbeRadius`: Radius in meters of the spheres that stand for probes in the View Mode `giProbes`.

## InheritedVisibility

`struct InheritedVisibility`

Whether an Entity shows once all its parents are counted in. The engine writes it; a Game only reads it.

Used in: TidalStation.

- `VisibilityState State`: Hidden when the Entity or any of its parents is.

## Lighting

`record Lighting : IResource<Lighting>, IEquatable<Lighting>`

Primary directional sun and hemisphere sky/ground ambient lighting.

Used in: Benchmark, CliffGate, Crowd, NightWatch, Orrery, PhysicsPile.

- `Lighting(float[] SunDirection, float[] SunColor, float[] Sky, float[] Ground)`: Primary directional sun and hemisphere sky/ground ambient lighting.
- `float[] SunDirection`
- `float[] SunColor`
- `float[] Sky`
- `float[] Ground`
- `static Lighting Default`

## LightingComponents

`static class LightingComponents`

Light, sky, and post-processing ECS components plus deterministic extraction with `VolumeMath` blending.

Used in: Benchmark.

- `int MaxDynamicLights = 256`: The most Point and Spot Lights that are drawn at once; those beyond stay dark, and the log says so.
- `uint KindDirectional = 0`
- `uint KindPoint = 1`
- `uint KindSpot = 2`
- `ComponentDefinition<DirectionalLight> DirectionalLight`
- `ComponentDefinition<PointLight> PointLight`
- `ComponentDefinition<SpotLight> SpotLight`
- `ComponentDefinition<SkyEnvironment> SkyEnvironment`
- `ComponentDefinition<PostProcess> PostProcess`
- `ComponentDefinition<ReflectionProbe> ReflectionProbe`
- `ComponentDefinition<FogVolume> FogVolume`
- `SceneIllumination ReadIllumination(World world, Func<Vector3>? viewpoint)`: Reads what shines in the Scene, the same for drawing and for the lightmap bake. Sky Volumes blend over the base sky by `(priority, entity)`, as seen from `viewpoint`. The bake has none: then only the Volumes without limits count, so the answer does not depend on a camera, and everything is where its Transforms put it now, not at the last Step.
- `ExtractedLightingData ExtractFromWorld(World world, ExtractedLightingData? previous = null, Vector3? cameraPosition = null)`: Extracts what drawing needs each frame: the lights packed for the GPU, sky, post-processing (`icicle.Volume`s blend at the camera), shadow casters and probes.
- `List<ExtractedReflectionProbe> ExtractReflectionProbes(World world, RenderHiddenState? hidden = null)`: Extracts visible local `icicle.ReflectionProbe` entities sorted deterministically by `(priority DESC, volume ASC, entity ASC)`.

## LightmapBakeInput

`record LightmapBakeInput : IEquatable<LightmapBakeInput>`

What `LightmapBaker` computes lightmaps and light probes from.

Used in: TidalStation.

- `IReadOnlyList<LightmapBakeInstance> Instances`: The meshes of the Scene.
- `IReadOnlyList<SceneLight> Lights`: The lights of the Scene.
- `<tuple> SkyColor`: The linear light that comes from straight above where nothing is in the way; it blends into `LightmapBakeInput.GroundColor` below.
- `<tuple> GroundColor`: The linear light that comes from straight below where nothing is in the way.
- `IReadOnlyList<LightmapImportanceRegion> ImportanceVolumes`: Boxes that are baked finer; when there are any, light probes stand only in them.
- `LightmapBakeSettings Settings`: How fine the bake is.

## LightmapBakeInstance

`record LightmapBakeInstance : IEquatable<LightmapBakeInstance>`

One mesh in the Scene that a bake computes light for, or that stands in its way.

Used in: TidalStation.

- `ulong Id`: A number of your own by which `LightmapBakeResult.Allocations` names the instance.
- `MeshData Mesh`: Its shape.
- `float[] World`: The world matrix as three rows of four numbers, with the position in 3, 7 and 11.
- `<tuple> Albedo`: The linear color of its surface, when it has no `LightmapBakeInstance.SectionMaterials`.
- `<tuple> Emissive`: The linear light that its surface gives off, when it has no `LightmapBakeInstance.SectionMaterials`.
- `IReadOnlyList<LightmapBakeMaterial>? SectionMaterials`
- `bool CastShadow`
- `bool ReceiveLightmap`: Whether it gets a lightmap; without one it only blocks and reflects light for the others.
- `float Scale`

## LightmapBakeResult

`record LightmapBakeResult : IEquatable<LightmapBakeResult>`

What a bake computed.

Used in: TidalStation.

- `LightmapBakeResult(IReadOnlyList<BakedLightmapAtlas> Atlases, IReadOnlyDictionary<ulong, LightmapAllocation> Allocations, LightmapProbeGrid? Probes, LightmapBakeStats Stats)`: What a bake computed.
- `IReadOnlyList<BakedLightmapAtlas> Atlases`: The lightmaps.
- `IReadOnlyDictionary<ulong, LightmapAllocation> Allocations`: Where in the lightmaps each instance is, by its `LightmapBakeInstance.Id`.
- `LightmapProbeGrid? Probes`: The light probes; null when there was no mesh.
- `LightmapBakeStats Stats`: How large it all became.

## LightmapBakeSettings

`record LightmapBakeSettings : IEquatable<LightmapBakeSettings>`

How fine a bake is, and how long it takes.

Used in: TidalStation.

- `int AtlasSize`
- `float TexelsPerUnit`
- `int Samples`: Rays that each texel of a lightmap sends out, from 1 to 512; a light probe sends 8 to 32 of them.
- `int Bounces`: How often light is reflected on its way to a lightmap, from 0 to 6; light probes always take it once.
- `bool BakeDirect`
- `float ProbeSpacing`
- `int ProbeBudget`: Limit on the volumetric grid, clamped to 8 through 65536 probes per bake.
- `float MaxRange`
- `bool Denoise`

## LightmapBaker

`static class LightmapBaker`

Deterministic CPU raytraced multi-bounce lightmap and 3D volumetric light probe baker. Computes linear irradiance in `E / pi` units using a median-split BVH, PCG hashing, stratified cosine-weighted hemisphere bounces, edge-preserving bilateral denoising, and gutter dilation.

Used in: TidalStation.

- `int MaxProbes = 1024`
- `ProbeSample SampleProbeGrid(LightmapProbeGrid grid, <tuple> worldPos)`: Trilinearly samples a baked 3D `LightmapProbeGrid` at `worldPos`.
- `LightmapBakeResult Bake(LightmapBakeInput input)`: Runs a deterministic CPU multi-bounce raytraced bake returning RGBM atlases, chart UV rects, and a 3D probe grid.

## LightmapImportanceRegion

`record LightmapImportanceRegion : IEquatable<LightmapImportanceRegion>`

A box in the Scene where the bake is finer.

Used in: TidalStation.

- `LightmapImportanceRegion(float[] Bounds, float TexelScale, float ProbeSpacing)`: A box in the Scene where the bake is finer.
- `float[] Bounds`: Its least X, Y and Z, then its greatest, in meters.
- `float TexelScale`: How many times finer lightmaps are in it, from 0.1; where boxes overlap the greatest counts.
- `float ProbeSpacing`: Meters between light probes, from 0.25, and 0 for no wish; the smallest of all boxes holds for every probe.

## LightmapProbeGrid

`record LightmapProbeGrid : IEquatable<LightmapProbeGrid>`

Uniform 3D volumetric irradiance probe grid (`E / pi` linear RGB per probe).

Used in: TidalStation.

- `LightmapProbeGrid(<tuple> Origin, <tuple> Spacing, <tuple> Dims, float[] Irradiance)`: Uniform 3D volumetric irradiance probe grid (`E / pi` linear RGB per probe).
- `<tuple> Origin`: The place of the first probe in the world.
- `<tuple> Spacing`: Meters between two probes on each axis.
- `<tuple> Dims`: How many probes there are on each axis.
- `float[] Irradiance`: Red, green and blue for each probe, first along X, then Y, then Z.

## MaterialOverrides

`struct MaterialOverrides`

Swaps Materials on the mesh of this Entity only, up to 8 pairs.

Used in: Benchmark, Crowd.

- `MaterialOverrideSlots From`: The Materials to replace, as the mesh shows them without this Component.
- `MaterialOverrideSlots To`: The Material to show instead of the one at the same place in `MaterialOverrides.From`. An empty one, or one that is not loaded, changes nothing.

## MeshData

`record MeshData : IEquatable<MeshData>`

A mesh's vertex and cluster streams submitted to `GeometryPool`.

Used in: CliffGate, TidalStation.

- `float[] Bounds`: Axis-aligned bounding box: min xyz, max xyz (6 floats).
- `IReadOnlyList<MeshSection> Sections`: The parts of the mesh that each have a Material of their own.
- `uint[] Clusters`: Per cluster (4 u32): vertexOffset, triangleOffset (bytes), vertexCount, triangleCount.
- `float[] ClusterBounds`: Per cluster (8 f32): bounding sphere (xyz, r), normal cone (xyz, cutoff).
- `uint[]? ClusterLod`: Optional per cluster (12 u32): LOD hierarchy metadata.
- `uint[] ClusterVertices`: The numbers of the vertices that each cluster uses, one cluster after the other.
- `byte[] ClusterTriangles`: Three bytes per triangle, each the place of a corner among the vertices of its cluster in `MeshData.ClusterVertices`.
- `float[] Positions`: Per vertex (3 f32): xyz.
- `float[] Normals`: Per vertex (7 f32): normal xyz, tangent xyzw.
- `uint[]? OutlineNormals`: Optional per vertex (1 u32): octahedral snorm16x2 outline normal.
- `uint[] Attributes`: Per vertex (3 u32): uv0 (2 f32 bits), vertex color (unorm8x4).
- `float[]? Uv1`: Optional per vertex (2 f32): second UV set.
- `uint[]? Deform`: Optional deformer stream words (Stream 8).
- `BakedMeshStreaming? Streaming`

## MeshRenderer

`struct MeshRenderer`

Draws a mesh where its Entity is.

Used in: Benchmark, CliffGate, FeatureGallery, Orrery, PhysicsPile, TidalStation.

- `AssetHandle Mesh`: The mesh to draw; empty draws nothing.
- `AssetHandle Material`: Material of the whole mesh; empty takes those that the sections of the mesh name. The mesh does not show while a section has none that is loaded.
- `bool ReceivesDecals`: Whether Decals show on the mesh.

## MeshSection

`record struct MeshSection : IEquatable<MeshSection>`

A section range inside a `MeshData`.

Used in: TidalStation.

- `MeshSection(int FirstCluster, int ClusterCount, int? LeafClusterCount = null)`: A section range inside a `MeshData`.
- `int FirstCluster`: The number of its first cluster in the mesh.
- `int ClusterCount`: How many clusters it has, those of the coarser levels included.
- `int? LeafClusterCount`: How many of them, from the first on, are the finest level; null when all are.

## PointLight

`struct PointLight`

Light that shines from the Entity in all directions.

Used in: Benchmark.

- `Vector3 Color`: Color of the light, multiplied by `PointLight.Intensity`.
- `float Intensity`: Brightness one meter away; it falls with the square of the distance. 0 turns the light off.
- `float Range`: Distance in meters at which the light has faded to nothing.
- `bool CastShadows`: Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Point Light takes 6; a light that finds too few left casts none.
- `float ShadowBias`: How far in meters a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map.
- `float SourceRadius`: Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges.

## PostProcess

`struct PostProcess`

Fog, screen effects, exposure and colors of the picture, for Cameras on a 3D Render Path. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume.

Used in: DawnCloister.

- `TonemapOperator Tonemap`: How light of any brightness is brought into the range a display shows.
- `float Exposure`: Brightness of the picture in stops: each 1 more doubles it. It also applies on top of `PostProcess.AutoExposure`.
- `bool BloomEnabled`: Lets bright parts of the picture glow into what is around them.
- `float BloomThreshold`: Brightness after exposure from which a pixel glows.
- `float BloomIntensity`: How strong the glow is; 0 turns it off.
- `float BloomKnee`: How gradually the glow sets in around `PostProcess.BloomThreshold`, as a share of it; 0 is a sharp limit.
- `FogMode FogMode`: How the fog that fills the whole Scene thickens.
- `Vector3 FogColor`: Color of the fog. It stays the same in the dark; `PostProcess.FogScattering` adds the light of the lights to it.
- `float FogStart`: Distance in meters at which `FogMode.Linear` fog begins.
- `float FogEnd`: Distance in meters at which `FogMode.Linear` fog is at its thickest.
- `float FogDensity`: Thickness per meter of `FogMode.Exp2` fog, and of `FogMode.Height` fog at `PostProcess.FogHeight`.
- `float FogHeight`: World height in meters at which `FogMode.Height` fog is as thick as `PostProcess.FogDensity` says; it is thicker below.
- `float FogHeightFalloff`: How fast `FogMode.Height` fog thins out upward: at 0.2 it halves every 3.5 meters, at 0 it is the same at all heights.
- `float FogMaxOpacity`: The largest share of what is behind it that fog hides; at 1 it can hide everything.
- `float FogScattering`: How strongly `FogMode.Height` fog lights up in the light of the sun, and of all lights where `PostProcess.VolumetricFog` reaches. Fog Volumes ignore it.
- `float FogAnisotropy`: Where fog lights up most: above 0 when looking toward a light, below 0 when looking away from it, at 0 equally.
- `bool VolumetricFog`: Computes the fog near the Camera so that lights and shadows show in it as shafts. It needs `FogMode.Height` fog or a Fog Volume.
- `float VolumetricFogDistance`: How many meters from the Camera `PostProcess.VolumetricFog` reaches. Beyond it Fog Volumes do not show; `FogMode.Linear` and `FogMode.Exp2` fog only begin there.
- `float GradeTemperature`: White balance: above 0 the picture gets warmer, below 0 cooler.
- `float GradeTint`: White balance: above 0 the picture turns toward magenta, below 0 toward green.
- `float GradeContrast`: Contrast around middle gray: 1 changes nothing, 0 makes all brightness the same.
- `float GradeSaturation`: Strength of colors: 1 changes nothing, 0 is black and white.
- `Vector3 GradeShadows`: Color that the dark parts of the picture are multiplied by; white changes nothing.
- `Vector3 GradeMidtones`: Color that the parts of medium brightness are multiplied by; white changes nothing.
- `Vector3 GradeHighlights`: Color that the bright parts of the picture are multiplied by; white changes nothing.
- `AssetHandle GradeLut`: Color LUT that replaces each color after tone mapping; empty changes nothing.
- `float GradeLutIntensity`: How much of the colors of `PostProcess.GradeLut` is mixed in; 0 turns it off.
- `float VignetteIntensity`: How much the picture darkens toward its corners: 0 not at all, 1 to black.
- `float VignetteSmoothness`: How far the darkening reaches in from the corners; at 1 it begins in the middle of the picture.
- `bool AutoExposure`: Adapts the exposure to the average brightness of the picture, in which the middle counts most.
- `float AutoExposureMinEv`: The darkest average the exposure adapts to, as a power of 2; darker pictures stay dark.
- `float AutoExposureMaxEv`: The brightest average the exposure adapts to, as a power of 2; brighter pictures stay bright.
- `float AutoExposureSpeedUp`: How fast the exposure adapts when the picture gets brighter: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %.
- `float AutoExposureSpeedDown`: How fast the exposure adapts when the picture gets darker: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %.
- `bool AoEnabled`: Darkens corners and places where opaque surfaces come close to each other (ambient occlusion).
- `float AoRadius`: How far in meters surfaces darken each other, up to 64 pixels of the picture.
- `float AoIntensity`: How strong the darkening is; 0 shows none.
- `float AoPower`: Exponent of the darkening: above 1 it gets deeper, below 1 lighter.
- `bool SsilEnabled`: Lets what is bright in the picture light the opaque surfaces near it (screen-space indirect light).
- `float SsilIntensity`: Multiplies that light; 0 turns it off.
- `float SsilRadius`: How far in meters surfaces light each other.
- `bool SsrEnabled`: Lets smooth opaque surfaces reflect what the picture shows (screen-space reflections). Where it shows nothing fitting, Reflection Probes and the sky stay.
- `float SsrIntensity`: How much of these reflections replaces those of Reflection Probes and the sky; 0 turns them off.
- `float SsrMaxRoughness`: Roughness from which surfaces no longer reflect the picture; the reflection fades out over the last quarter below it.
- `float SsrThickness`: How thick in meters things in the picture count as. A reflected ray that passes farther behind them goes on.
- `bool DofEnabled`: Blurs what is nearer or farther than `PostProcess.DofFocusDistance` (depth of field). It does nothing for an orthographic Camera.
- `float DofFocusDistance`: Distance in meters at which things are sharp.
- `float DofAperture`: The f-number of the lens: the smaller, the stronger the blur.
- `float DofBlurScale`: Multiplies the blur: 1 is that of a full-frame camera with the same field of view, 0 turns it off.
- `bool MotionBlurEnabled`: Blurs what moves across the picture along its way, also when only the Camera moves. While game time stands still there is no blur.
- `float MotionBlurShutter`: How long the shutter is open, in seconds of game time: the longer, the longer the streaks. 0 turns the blur off.

## Primitives

`static class Primitives`

Procedural primitive mesh generators producing clustered `MeshData`.

Used in: CliffGate, TidalStation.

- `MeshData BuildMeshData(IReadOnlyList<float> positions, IReadOnlyList<float> normals, IReadOnlyList<Vector2> uvs, IReadOnlyList<int> indices, IReadOnlyList<Vector2>? uv1s = null)`: Splits indexed triangles into meshlet clusters of at most 124 triangles and 64 vertices.
- `MeshData CreateBox(float hx = 0.5, float hy = 0.5, float hz = 0.5)`: Creates an axis-aligned 3D box centered at the origin with half-extents `(hx, hy, hz)`.
- `MeshData CreateSphere(float radius = 0.5, int segments = 24, int rings = 16)`: Creates a UV sphere centered at the origin.
- `MeshData CreatePlane(float width = 1, float depth = 1, int subdivX = 1, int subdivZ = 1)`: Creates a horizontal XZ plane facing `+Y`, centered at the origin.
- `MeshData CreateQuad(float width = 1, float height = 1)`: Creates a vertical XY quad facing `+Z`, centered at the origin.
- `MeshData CreateCylinder(float radius = 0.5, float height = 1, int segments = 24)`: Creates a vertical Y-axis cylinder with top and bottom caps centered at the origin.
- `MeshData CreateCapsule(float radius = 0.35, float halfHeight = 0.55, int segments = 20, int hemiRings = 6)`: Creates a vertical Y-axis capsule centered at the origin.

## ReflectionProbeBaker

`static class ReflectionProbeBaker`

Offscreen 6-face `Rgba16Float` cubemap capture and GGX octahedral baking for local `icicle.ReflectionProbe`s.

Used in: FeatureGallery.

- `string ProbeCopyFeatureId = "icicle.probeCopy"`
- `int DefaultFaceSize = 128`
- `IViewFeature CreateProbeCopyFeature()`: Creates the internal `icicle.probeCopy` View Feature that copies HDR `SceneColor` into a cubemap face target.
- `Task<<tuple>> BakeAsync(InspectionContext ctx, ulong? onlyEntity = null, int faceSize = 128)`: Captures 6 offscreen 90-degree `Rgba16Float` cubemap faces for matching local reflection probes (suppressing reflection probes during capture to avoid self-feedback), bakes each into a `BakedEnvMap`, and stores them in `ReflectionProbeRuntimeStore` between Steps of `ctx`'s App.
- `IDisposable AttachStartupBake(PluginContext ctx, int faceSize = 128)`: Registers a non-blocking one-shot post-frame hook (executed inside the render step gate) that automatically bakes all unbaked scene-captured `icicle.ReflectionProbe` entities once startup assets and GPU pipelines finish settling.
- `float[] CubemapFaceTransform(Vector3 pos, int faceIndex)`: Builds the right-handed 3x4 row-major world-from-camera transform for cubemap face 0..5 matching `EnvMapCache`.

## RenderFeatureContext

`record RenderFeatureContext : IEquatable<RenderFeatureContext>`

What a render feature of the game is made with.

Used in: TidalStation.

- `RenderFeatureContext(GpuSession Session, World World, IHost? Host = null)`: What a render feature of the game is made with.
- `GpuSession Session`: The GPU, on which it makes its buffers and pipelines.
- `World World`: The World of the game.
- `IHost? Host`: What the device offers; null when it is not known.

## RenderFeatureEntry

`class RenderFeatureEntry : IDefinedEntry`

Registry entry for `icicle.renderFeature`, wrapping either a ready `IRenderFeature` or a lazy factory. A feature the factory builds belongs to the graph it is built for: if it is `IDisposable`, it is disposed when that graph's GPU Session ends.

Used in: TidalStation.

- `static RegistryKind<RenderFeatureEntry> RegistryKind`
- `string Id`
- `IRegistryKind Kind`
- `RenderFeatureEntry(IRenderFeature instance, Anchors? anchors = null)` and 1 more
- `IRenderFeature Resolve(RenderFeatureContext ctx)`
- `void Apply(IAppBuilder app)`
- `static RenderFeatureEntry Define(IRenderFeature feature, Anchors? anchors = null)` and 1 more
- `static RenderFeatureEntry[] FromResource<T>(ResourceDefinition resource, Func<T, IReadOnlyList<IRenderFeature>> getFeatures, params string[] ids)`: Creates lazy `RenderFeatureEntry` definitions looking up each id from an object resource's feature list.

## RenderHiddenState

`record RenderHiddenState : IEquatable<RenderHiddenState>`

Non-world render-side hiding/isolation state updated by `render.set_hidden`.

Used in: TidalStation.

- `RenderHiddenState(IReadOnlySet<Entity> Entities, bool Only, int Version)`: Non-world render-side hiding/isolation state updated by `render.set_hidden`.
- `IReadOnlySet<Entity> Entities`
- `bool Only`
- `int Version`

## RenderPathEntry

`class RenderPathEntry : IDefinedEntry`

Registry entry for `icicle.renderPath` (`Verb.Add` and `Verb.Replace`).

Used in: TidalStation.

- `RenderPathEntry(RenderPath path)`: Registry entry for `icicle.renderPath` (`Verb.Add` and `Verb.Replace`).
- `static RegistryKind<RenderPathEntry> RegistryKind`
- `RenderPath Path`
- `string Id`
- `IRegistryKind Kind`
- `void Apply(IAppBuilder app)`

## RenderViews

`class RenderViews : IResource<RenderViews>`

What the Cameras show in each window, and how: the way it is drawn and the scaling.

Used in: Benchmark, PhysicsPile, Swarm.

- `static ResourceDefinition<RenderViews> Resource`
- `Func<IReadOnlyDictionary<string, WindowSummary>>? WindowSummariesProvider`
- `INativeUpscaler? NativeUpscaler`
- `GpuAdapterInfo? AdapterInfo`
- `void SetDirectViews(IReadOnlyList<CameraView> views)`
- `RenderViews(ViewTargets? initialTargets = null)`
- `ViewTargets Targets`: The pictures that the Cameras draw into, such as that of the window `main`.
- `bool Enabled`
- `IReadOnlyList<CameraView> Views`: What each Camera shows, in the order in which they are drawn; a System that runs before Extract sees those of the last frame.
- `IReadOnlyDictionary<string, ViewMode> Modes`
- `IReadOnlyDictionary<string, GridSettings> Grids`
- `IReadOnlyDictionary<string, WindowSummary> Windows`
- `string KnownWindow(string id)`
- `void Extract(World world)`
- `void SetOverride(string window, ResolvedViewOverride? override)`
- `bool HasOverride(string window)`
- `void SetMode(string window, ViewMode mode, Entity? camera = null)`: Shows the window in another way, such as lighting only, or just the View of `camera`; `ViewMode.Lit` goes back to normal.
- `void SetGrid(string window, GridSettings? grid)`
- `void SetUpscaling(string window, UpscalingSettings? settings, Entity? camera = null)`: Draws the 3D picture of the window, or just that of `camera`, smaller and scales it up; null goes back to full size. When the GPU lacks the upscaler nothing happens, whereas `RenderViews.Upscale` throws.
- `void Upscale(string window, UpscalingSettings? settings, Entity? camera = null)`: Like `RenderViews.SetUpscaling`, but throws when the GPU has no such upscaler.
- `UpscalingSettings? UpscalingSetting(string window)`
- `ViewMode WindowMode(string window)`: What `RenderViews.SetMode` set for `window`.
- `void RemoveWindow(string window)`
- `ViewMode ModeOf(string viewId)`
- `bool IsOverridden(string viewId)`
- `bool TakesOverlays(CameraView view)`: Whether what is laid over a Window, such as its grid and gizmos, goes into this View: into all of the Window's, but where a View Override takes one over, only into that one.
- `bool Redraws(World world)`
- `void NeedsFramesToConverge(int frames)`: Keeps frames coming until this many frames have advanced since the last input change; asked again every frame.
- `void InputsChanged()`: Marks something outside the World, the views and the Asset Store (a compiled pipeline, a streamed upload) as changed. Thread-safe.
- `bool FrameRendered(World world)`: Records an advanced frame and returns whether a history-accumulating effect still needs another one to converge.
- `void StepStarted(World world)`

## SceneLight

`record struct SceneLight : IEquatable<SceneLight>`

One light that is on in the Scene, the same for drawing, DDGI and the lightmap bake. Owns the clamps, the 64-byte GPU record and the falloff, once in WESL and once in C#.

Used in: TidalStation.

- `static int RecordBytes = 64`
- `static string Wesl = "import icicle::shading::{light_directional, light_spot};\n\nstruct GpuLight {\n  pos_range: vec4f,\n  dir_kind: vec4f,\n  color_inner: vec4f,\n  spot_outer: vec4f,\n}\n\nstruct LightBuffer {\n  count: u32,\n  _pad0: u32,\n  _pad1: u32,\n  _pad2: u32,\n  lights: array<GpuLight>,\n}\n\nstruct ArrivingLight {\n  toward: vec3f,\n  distance: f32,\n  color: vec3f,\n}\n\nfn light_kind(gl: GpuLight) -> u32 {\n  return u32(gl.dir_kind.w + 0.5);\n}\n\nfn arriving(gl: GpuLight, p: vec3f) -> ArrivingLight {\n  let kind = light_kind(gl);\n  if (kind == light_directional) {\n    return ArrivingLight(gl.dir_kind.xyz, 1e30, gl.color_inner.rgb);\n  }\n  let to_light = gl.pos_range.xyz - p;\n  let dist_sq = dot(to_light, to_light);\n  let range = max(gl.pos_range.w, 1e-4);\n  if (dist_sq >= range * range) {\n    return ArrivingLight(vec3f(0.0, 1.0, 0.0), 0.0, vec3f(0.0));\n  }\n  let dist = sqrt(dist_sq);\n  let toward = to_light / max(dist, 1e-5);\n  let ratio = dist / range;\n  let ratio2 = ratio * ratio;\n  let win = max(0.0, 1.0 - ratio2 * ratio2);\n  var atten = (win * win) / (dist_sq + 0.01);\n  if (kind == light_spot) {\n    let cos_theta = dot(-toward, gl.dir_kind.xyz);\n    let cos_outer = gl.spot_outer.x;\n    let cos_inner = max(gl.color_inner.w, cos_outer + 1e-4);\n    let cone = saturate((cos_theta - cos_outer) / (cos_inner - cos_outer));\n    atten *= cone * cone;\n  }\n  return ArrivingLight(toward, dist, gl.color_inner.rgb * atten);\n}"`: `icicle::light`: the light buffer and the falloff.
- `ulong Entity`
- `uint Kind`
- `Vector3 Position`
- `Vector3 Direction`: Toward a Directional Light; the way a Spot Light shines.
- `Vector3 Color`: Color times intensity.
- `float Range`
- `float CosInner`
- `float CosOuter`
- `float OuterAngle`
- `bool CastShadows`
- `SunShadowSettings? SunShadow`: How a Directional Light casts shadows; null leaves it to the renderer.
- `float SourceRadius`: The size of a Point or Spot Light's lamp, in meters; 0 makes its shadows hard.
- `float ShadowBias`
- `static SceneLight Directional(Vector3 toward, Vector3 color, bool castShadows = true, SunShadowSettings? sunShadow = null, ulong entity = 0)`: A light as from the sun, the same everywhere.
- `static SceneLight Point(Vector3 position, Vector3 color, float range, bool castShadows = false, float shadowBias = 0, ulong entity = 0, float sourceRadius = 0)`
- `static SceneLight Spot(Vector3 position, Vector3 direction, Vector3 color, float range, float innerAngle, float outerAngle, bool castShadows = false, float shadowBias = 0, ulong entity = 0, float sourceRadius = 0)`
- `ArrivingLight Arriving(Vector3 point)`: The light at a point nothing blocks: `icicle::light::arriving` in C#.

## SkyEnvironment

`struct SkyEnvironment`

The sky behind a 3D Scene, with the ambient light and the reflections it gives. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume.

Used in: FeatureGallery.

- `SkyMode Mode`: What the sky looks like. Each mode uses only some of the fields.
- `Vector3 ZenithColor`: Color of the sky straight up. Ambient light from above is the mean of it and `SkyEnvironment.HorizonColor`.
- `Vector3 HorizonColor`: Color of the sky at the horizon, and of all of it in the mode `SkyMode.Solid`.
- `Vector3 GroundColor`: Color of the sky straight down, and of the ambient light from below.
- `float SunDiscSize`: Radius in radians of the sun's disc in the mode `SkyMode.Procedural`. It does not change how soft shadows are.
- `float SunDiscIntensity`: Brightness of the sun's disc in the mode `SkyMode.Procedural`. 0 leaves only the halo around it.
- `float AmbientIntensity`: Multiplies the ambient light and the reflections of the sky. In the mode `SkyMode.Hdri` the visible sky too.
- `AssetHandle EnvMap`: The Environment Map that is the sky in the mode `SkyMode.Hdri`; other modes ignore it.
- `float EnvRotation`: Turns `SkyEnvironment.EnvMap` around the vertical axis, in radians.

## Sorting

`struct Sorting`

Which Sprites cover which: first by layer, then by order, then by the position along the layer's Sort Axis.

Used in: Benchmark.

- `uint Layer`: Index of the Sorting Layer in `icicle.SortingLayers`, at most 255; a higher one covers a lower one. An index without a layer sorts along +Z.
- `int Order`: Order within the layer: the higher covers the lower. It is held between -32768 and 32767.

## SpotLight

`struct SpotLight`

Light that shines from the Entity in a cone along its -Z.

Used in: Benchmark, NightWatch.

- `Vector3 Color`: Color of the light, multiplied by `SpotLight.Intensity`.
- `float Intensity`: Brightness one meter away in the middle of the cone; it falls with the square of the distance. 0 turns the light off.
- `float Range`: Distance in meters at which the light has faded to nothing.
- `float InnerAngle`: Angle in radians from the middle of the cone up to which the light is at full brightness. It counts as `SpotLight.OuterAngle` when it is larger.
- `float OuterAngle`: Angle in radians from the middle of the cone to its edge, where the light ends: half of the whole opening.
- `bool CastShadows`: Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Spot Light takes 1; a light that finds none left casts none.
- `float ShadowBias`: How far in meters a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map.
- `float SourceRadius`: Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges.

## Sprite

`struct Sprite`

A rectangle that shows a texture or a part of it. Only Cameras on the Render Path `icicle.2d` draw it.

Used in: Benchmark, Platformer, Swarm.

- `SpriteSource Source`: Whether `Sprite.Texture` or `Sprite.Image` is shown.
- `AssetHandle Texture`: The texture to show; empty is plain white and needs a `Sprite.Size`.
- `uint Image`: Number of the Image Target to show, with the Source `SpriteSource.Image`: that of the Camera that draws it.
- `Vector4 Rect`: The part of the texture to show: x, y, width and height from its top left, as shares from 0 to 1.
- `Vector4 Color`: Multiplies the colors and the opacity of the texture.
- `Vector2 Size`: Width and height in meters; 0, 0 takes the size of the shown part of `Sprite.Texture`. An Image Target has no size of its own, so it needs one here.
- `Vector2 Anchor`: The point of the rectangle that lies on the Entity: 0, 0 is the bottom left and 1, 1 the top right.
- `uint Flags`: 1 mirrors left and right, 2 mirrors top and bottom, 3 does both.
- `AssetHandle Material`: Material that draws the rectangle. Empty shows the texture unlit.

## TerrainMeshes

`class TerrainMeshes`

Draws the patches of a `TerrainStream`; two of them in one game need different names.

Used in: CliffGate.

- `TerrainMeshes(World world, string name, uint material = 0, uint vegetation = 0)`
- `static BakedMesh Bake(TerrainPatch patch)`
- `TerrainMesh Acquire(TerrainPatch patch)`: Shows the ground of a patch, and its plants when it was given a mesh for them, until the result is disposed; it is made to be the `acquire` of a `TerrainStream`.

## TileSprites

`class TileSprites : TileEntities`

Draws a `TileMap` with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in magenta.

Used in: Platformer.

- `TileSprites(World world, float cellSize = 1, Vector2 origin = default(Vector2))`: Draws a `TileMap` with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in magenta.
- `int Sync(TileMap map, TileSet tiles, TileArea view, uint texture)`: Draws the tiles in `view` and removes those outside it, and returns how many blocks of 16 by 16 cells it built: 0 when nothing had to change.

## ToonPlugin

`static class ToonPlugin`

Registers the Shading Model `icicle.toon`, its components (`icicle.ToonFace`, `icicle.ToonLight`), and the optional `icicle.screen_space_lines` contour feature.

Used in: Benchmark, FeatureGallery.

- `PluginDefinition Plugin`: Draws Materials with toon shading; every game has it without asking.

## UpscalingSettings

`record UpscalingSettings : IEquatable<UpscalingSettings>`

How the 3D picture is drawn smaller and scaled up to the window.

Used in: Benchmark.

- `UpscalingSettings(string Backend = "auto", UpscaleQuality Quality = Quality, float Sharpness = 0, float? RenderScale = null)`: How the 3D picture is drawn smaller and scaled up to the window.
- `string Backend`: The upscaler: `none`, `tsr`, `wgsl-fsr1`, `wgsl-fsr`, one that needs a certain GPU such as `dlss`, or `auto` for that of the GPU where it has one and `tsr` elsewhere.
- `UpscaleQuality Quality`: How much smaller it is drawn.
- `float Sharpness`: How much the result is sharpened, from 0 to 1.
- `float? RenderScale`: The share of the width and height that is drawn, from 0.1 to 1, instead of what `Quality` says; null for that.

## ViewMode

`enum ViewMode`

All 18 debug/render visualization modes in exact shader constant order (`0..17`).

Used in: Benchmark.

- `Lit`
- `Unlit`
- `Lighting`
- `Wireframe`
- `LitWireframe`
- `Normals`
- `Depth`
- `Instances`
- `Clusters`
- `Lod`
- `Triangles`
- `GiIrradiance`
- `GiProbes`
- `GlobalSdf`
- `Lightmap`
- `LightmapDensity`
- `MotionVectors`
- `ReactiveMask`

## ViewTargets

`record ViewTargets : IEquatable<ViewTargets>`

The pictures that Cameras draw into.

Used in: Benchmark.

- `ViewTargets(IReadOnlyDictionary<string, IGpuTexture> Windows, IReadOnlyList<RenderPath> Paths, IReadOnlyDictionary<int, IGpuTexture>? Images = null)`: The pictures that Cameras draw into.
- `IReadOnlyDictionary<string, IGpuTexture> Windows`: The picture of each window by its id.
- `IReadOnlyList<RenderPath> Paths`: The Render Paths that Cameras may ask for.
- `IReadOnlyDictionary<int, IGpuTexture>? Images`: The pictures of Cameras that draw into an image, by the number of the image; null without any.

## VisibilityComponents

`static class VisibilityComponents`

`icicle.Visibility`, `icicle.InheritedVisibility`, hierarchy propagation, and `render.set_hidden`.

Used in: TidalStation.

- `ComponentDefinition<Visibility> Visibility`
- `ComponentDefinition<InheritedVisibility> InheritedVisibility`
- `ResourceDefinition<RenderHiddenState> RenderHidden`: What the Editor keeps from being drawn while someone works on the Scene; it is not part of the game.
- `bool Drawn(VisibilityState inherited, RenderHiddenState? hidden, Entity entity)`: Whether the Entity is drawn: neither it nor an Entity above it is hidden, and the Editor does not hide it either.
- `bool Drawn(in ColumnView inherited, int row, RenderHiddenState? hidden, Entity entity)`: The same for a row of the `VisibilityComponents.InheritedVisibility` column.

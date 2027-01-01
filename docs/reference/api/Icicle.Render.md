# Icicle.Render

The types of `Icicle.Render` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [AssetResidency](#assetresidency): Keeps `icicle.mesh`, `icicle.texture`, and `icicle.material` assets resident on the GPU within their Residency Budgets, logging a warning for each asset that is refused.
- [BakedMesh](#bakedmesh): Baked mesh asset data including per-section material references, skin, morphs, and SDFs.
- [BakedTexture](#bakedtexture): A texture's baked pixel or compressed-block pyramid and placement/sampling metadata.
- [Camera](#camera): Draws the World as its Entity sees it, looking along -Z with +Y up.
- [CameraView](#cameraview): What a Camera shows in this frame: where it looks from, how, and into which picture.
- [GiPreset](#gipreset): How finely bounced light is computed: finer looks better, reaches farther and costs more.
- [GlobalIllumination](#globalillumination): Light that bounces between surfaces around the Camera, computed while the Game runs, so it follows lights and things that move.
- [Lighting](#lighting): Primary directional sun and hemisphere sky/ground ambient lighting.
- [LightingComponents](#lightingcomponents): Light, sky, and post-processing ECS components plus deterministic extraction with `VolumeMath` blending.
- [MaterialField](#materialfield): A single field inside a Shading Model's Material Schema (scalar, vector, enum, or texture reference).
- [MaterialOverrides](#materialoverrides): Swaps Materials on the mesh of this Entity only, up to 8 pairs.
- [MaterialSchema](#materialschema): Material Schema helpers: WGSL type mapping, snake_case conversion, and generated `<id>_params` WESL library.
- [MeshRenderer](#meshrenderer): Draws a mesh where its Entity is.
- [ParamOptions](#paramoptions): Metadata options attached to a `MaterialField`.
- [PointLight](#pointlight): Light that shines from the Entity in all directions.
- [PostProcess](#postprocess): Fog, screen effects, exposure and colors of the picture, for Cameras on a 3D Render Path.
- [Primitives](#primitives): Procedural primitive mesh generators producing clustered `MeshData`.
- [ReflectionProbeBaker](#reflectionprobebaker): Offscreen 6-face `Rgba16Float` cubemap capture and GGX octahedral baking for local `icicle.ReflectionProbe`s.
- [RenderViews](#renderviews): What the Cameras show in each window, and how: the way it is drawn and the scaling.
- [ShaderLibrary](#shaderlibrary): Importable WESL shader modules keyed by library-relative path (for example, `./lighting.wesl`).
- [ShadingModelDefinition](#shadingmodeldefinition): A registered Shading Model (`icicle.shadingModel`), supporting `Verb.Add` and `Verb.Replace`.
- [ShadingModelOptions](#shadingmodeloptions): Input options for `ShadingModelDefinition.Define`.
- [ShadingModelShader](#shadingmodelshader): Reference to the WESL module implementing a Shading Model.
- [SkyEnvironment](#skyenvironment): The sky behind a 3D Scene, with the ambient light and the reflections it gives.
- [Sorting](#sorting): Which Sprites cover which: first by layer, then by order, then by the position along the layer's Sort Axis.
- [SpotLight](#spotlight): Light that shines from the Entity in a cone along its -Z.
- [Sprite](#sprite): A rectangle that shows a texture or a part of it.
- [TileSprites](#tilesprites): Draws a `TileMap` with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in magenta.
- [ToonPlugin](#toonplugin): Registers the Shading Model `icicle.toon` and the optional `icicle.screen_space_lines` contour feature.
- [UpscalingSettings](#upscalingsettings): How the 3D picture is drawn smaller and scaled up to the window.
- [ViewMode](#viewmode): All 18 debug/render visualization modes in exact shader constant order (`0..17`).
- [ViewTargets](#viewtargets): The pictures that Cameras draw into.
- [Visibility](#visibility): Hides an Entity and everything below it in the Hierarchy.
- [VisibilityMode](#visibilitymode): Whether an Entity shows.

## AssetResidency

`class AssetResidency : IDisposable`

Keeps `icicle.mesh`, `icicle.texture`, and `icicle.material` assets resident on the GPU within their Residency Budgets, logging a warning for each asset that is refused.

Used in: TidalStation.

- `static ResourceDefinition<AssetResidency> Resource`: The Resource that holds it. Its object is null while nothing draws.
- `IReadOnlyList<string> Kinds`
- `GeometryPool Geometry`
- `MeshSdfPool MeshSdf`
- `GeometryStreamer Streamer`
- `TextureStreamer TextureStreamer`
- `IPageFeedbackSink FeedbackSink`
- `AssetResidency(GpuSession session, AssetStore assets, TexturePages pages, TextureTable textures, IReadOnlyDictionary<string, ulong>? budgets = null, Action? onStreamingWorkReady = null)`
- `ResidentMesh? MeshOf(uint handle)`
- `uint TextureHandleOf(uint handle)`: The Texture Handle of the Asset `handle` for a feature that samples it without Views noting which pages, so all of them are kept.
- `void KeepTexturesOf(uint material)`: Notes that `material` is drawn where Views do not note which pages it samples, so all of its Textures are kept.
- `Func<uint, int?> AddMaterialTable(MaterialTable table)`: Subscribes a `MaterialTable` to live material residency updates and returns its slot lookup.
- `void BeginFrame(IReadOnlyList<AssetResidencyEvent> events, SystemLogger? log = null)`: Processes asset lifecycle events from the current Step.
- `ResidencyReport Report()`
- `MeshExtractTarget CreateMeshExtractTarget(GpuSession session, InstancePool instances, MaterialTable materials, Func<uint, int?> slotOf, IDeformerPlacer? deformer = null)`: Creates a `MeshExtractTarget` backed by this residency instance and a material table lookup.
- `void Paint(uint texture, BakedTexture picture)`: Shows `picture` wherever the loaded Texture `texture` is used, until that is loaded again; the Asset stays as it is. It is for a System in `CoreSchedules.Extract`, after `icicle.residency.sync` and with `EditPolicy.Run`, that paints what the World holds: then a past Step shows what it was like. Call it for every picture: nothing is done while `picture` is the same object.
- `void Dispose()`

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

Used in: Benchmark, FirstPerson, LakeLights, Platformer, TidalStation.

- `int Order`: Cameras with the same target draw from the lowest to the highest, each over those before it.
- `CameraTarget Target`: Where the picture goes.
- `uint Image`: Number of the Image Target to draw, with the Target `CameraTarget.Image`. A Material shows it as `icicle.image:` and the number.
- `uint Width`: Width of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same.
- `uint Height`: Height of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same.
- `Vector4 Viewport`: The part of the target to draw into: x, y, width and height from its top left, as shares from 0 to 1.
- `CameraClear Clear`: What is behind everything the Camera draws.
- `Vector4 ClearColor`: The color behind everything, with the Clear `CameraClear.Color`. Where its alpha is below 1, earlier Cameras show through.
- `FixedString64 Path`: The Render Path that draws the picture: `icicle.forwardPlus` or `icicle.deferred` for 3D, `icicle.2d` for Sprites. An unknown one is an error.
- `uint Player`: In a game for several, the number of the player who sees its picture, from 1; 0 is for all. It is drawn on no other machine.

## CameraView

`record CameraView : IEquatable<CameraView>`

What a Camera shows in this frame: where it looks from, how, and into which picture.

Used in: Benchmark, PhysicsPile, Swarm.

- `static Entity NoCamera`
- `string Id`
- `Entity Camera`
- `string? Window`: The id of the window that the Camera draws into; null when it draws into an image.
- `RenderPath Path`: The Render Path that draws the View.
- `IGpuTexture Target`
- `int Order`
- `<tuple> Viewport`: The part of the window or image that the Camera fills, in pixels from the top left.
- `<tuple>? LaidOutFor`: The size in pixels that an interface is laid out for, and then made to fit `CameraView.Viewport`; null when it is laid out for that.
- `float[]? ClearColor`
- `float[] Projection`: The projection matrix as 16 numbers, column after column, from the space of the Camera to the picture.
- `float[] Transform`: The world matrix of the Camera as three rows of four numbers, with its position in 3, 7 and 11.
- `IReadOnlyList<string>? Ties`
- `<tuple>? RenderSize`
- `<tuple>? JitterPx`
- `float[]? JitteredProjection`
- `float[]? PrevTransform`
- `float[]? PrevProjection`
- `bool ResetHistory`
- `CameraShown? Shown`: What the Camera shows for now in place of what its own Components say; `CameraView.Projection` has the angle already. Null when it never did.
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

Used in: Benchmark, TidalStation.

- `bool Enabled`: Computes the bounced light. Off, indirect light comes only from the sky and from lightmaps.
- `GiPreset Preset`: How much is computed: the number of cascades, of probes and of rays.
- `float GiIntensity`: Multiplies the light that surfaces get from the probes.
- `float Hysteresis`: The share of its former light that a probe keeps each frame. Higher is steadier, but follows changes more slowly.
- `float NormalBias`: How far off its surface a point looks the probes up, as a share of their spacing, so that the surface does not block its own light.
- `float ViewBias`: How far toward the Camera a point looks the probes up, as a share of their spacing; it adds to `GlobalIllumination.NormalBias`.
- `float BounceIntensity`: Multiplies the light of every bounce after the first; 0 leaves one bounce.
- `bool RelocationEnabled`: Moves probes out of walls and away from surfaces. Off, probes inside walls are left out instead.
- `Vector3 CascadeRadii`: How far each cascade reaches from its middle, the finest first. 0 keeps the value of `GlobalIllumination.Preset`. The lower presets have fewer cascades and use the first ones.
- `float DebugProbeRadius`: Radius of the spheres that stand for probes in the View Mode `giProbes`.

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
- `ComponentDefinition<BakedReflection> BakedReflection`
- `ComponentDefinition<FogVolume> FogVolume`
- `SceneIllumination ReadIllumination(World world, Func<Vector3>? viewpoint)`: Reads what shines in the Scene, the same for drawing and for the lightmap bake. Sky Volumes blend over the base sky by `(priority, entity)`, as seen from `viewpoint`. The bake has none: then only the Volumes without limits count, so the answer does not depend on a camera, and everything is where its Transforms put it now, not at the last Step.
- `ExtractedLightingData ExtractFromWorld(World world, ExtractedLightingData? previous = null, Vector3? cameraPosition = null)`: Extracts what drawing needs each frame: the lights packed for the GPU, sky, post-processing (`icicle.Volume`s blend at the camera), shadow casters and probes.
- `List<ExtractedReflectionProbe> ExtractReflectionProbes(World world, RenderHiddenState? hidden = null)`: Extracts visible local `icicle.ReflectionProbe` entities sorted deterministically by `(priority DESC, volume ASC, entity ASC)`.

## MaterialField

`class MaterialField`

A single field inside a Shading Model's Material Schema (scalar, vector, enum, or texture reference).

Used in: TidalStation.

- `static MaterialField Texture`: Texture reference field (`icicle.texture:*`, `icicle.image:*`, or `null`), stored as a `u32` texture handle.
- `FieldSchema? Field`
- `bool IsTexture`
- `string WgslType`
- `int Align`
- `int Size`
- `JsonObject JsonSchema`
- `static MaterialField From(FieldSchema field)`
- `MaterialField With(ParamOptions options)`
- `JsonNode? DefaultValue()`: Default JSON value used when a Material omits this field.
- `void WriteJson(Span<uint> words, int wordOffset, JsonNode? value)`: Writes a validated JSON parameter value into `words` at `wordOffset`.

## MaterialOverrides

`struct MaterialOverrides`

Swaps Materials on the mesh of this Entity only, up to 8 pairs.

Used in: Benchmark, Crowd.

- `MaterialOverrideSlots From`: The Materials to replace, as the mesh shows them without this Component.
- `MaterialOverrideSlots To`: The Material to show instead of the one at the same place in `MaterialOverrides.From`. An empty one, or one that is not loaded, changes nothing.

## MaterialSchema

`static class MaterialSchema`

Material Schema helpers: WGSL type mapping, snake_case conversion, and generated `<id>_params` WESL library.

Used in: TidalStation.

- `MaterialField Param(FieldSchema field, ParamOptions options)`: A param that is a number, a vector, a color or a choice, such as `FieldSchema.F32`.
- `MaterialField Param(MaterialField field, ParamOptions options)`: A param that is a texture: `MaterialField.Texture`.
- `JsonArray Vec(params double[] values)`
- `string? WgslTypeOf(FieldSchema field)`: Returns the WGSL type of `field`, or null when unsupported in a Material Schema.
- `string SnakeCase(string name)`: Converts `baseColor` to `base_color` and `icicle.positionOnly` to `icicle_position_only`.
- `ShaderLibrary BuildParamsLibrary(string id, IReadOnlyList<KeyValuePair<string, MaterialField>> schema, MaterialLayout layout)`: Generates the `<snake_id>_params` WESL `ShaderLibrary` containing `struct Params` and `fn load(base: u32)`.

## MeshRenderer

`struct MeshRenderer`

Draws a mesh where its Entity is.

Used in: Benchmark, CliffGate, FeatureGallery, LakeLights, Orrery, PhysicsPile.

- `AssetHandle Mesh`: The mesh to draw; empty draws nothing.
- `AssetHandle Material`: Material of the whole mesh; empty takes those that the sections of the mesh name. The mesh does not show while a section has none that is loaded.
- `bool ReceivesDecals`: Whether Decals show on the mesh.
- `uint Number`: A number of your own, by which a Shading Model of the game tells objects with the same Material apart, such as several screens.

## ParamOptions

`record ParamOptions : IEquatable<ParamOptions>`

Metadata options attached to a `MaterialField`.

Used in: TidalStation.

- `JsonNode? Default`: The value of a material that gives none.
- `double? Min`: The smallest value allowed, for each number of a vector.
- `double? Max`: The largest value allowed, for each number of a vector.
- `string? Doc`: What the param does, in a sentence or two. The Inspector shows it.
- `string? Title`: The name the Inspector shows; without one it is made from the name of the param.
- `bool Evaluated`

## PointLight

`struct PointLight`

Light that shines from the Entity in all directions.

Used in: Benchmark, LakeLights, TidalStation.

- `Vector3 Color`: Color of the light, multiplied by `PointLight.Intensity`.
- `float Intensity`: Brightness one meter away; it falls with the square of the distance. 0 turns the light off.
- `float Range`: Distance at which the light has faded to nothing.
- `bool CastShadows`: Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Point Light takes 6; a light that finds too few left casts none.
- `float ShadowBias`: How far a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map.
- `float SourceRadius`: Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges.

## PostProcess

`struct PostProcess`

Fog, screen effects, exposure and colors of the picture, for Cameras on a 3D Render Path. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume.

Used in: DawnCloister, TidalStation.

- `TonemapOperator Tonemap`: How light of any brightness is brought into the range a display shows.
- `float Exposure`: Brightness of the picture in stops: each 1 more doubles it. It also applies on top of `PostProcess.AutoExposure`.
- `bool BloomEnabled`: Lets bright parts of the picture glow into what is around them.
- `float BloomThreshold`: Brightness after exposure from which a pixel glows.
- `float BloomIntensity`: How strong the glow is; 0 turns it off.
- `float BloomKnee`: How gradually the glow sets in around `PostProcess.BloomThreshold`, as a share of it; 0 is a sharp limit.
- `FogMode FogMode`: How the fog that fills the whole Scene thickens.
- `Vector3 FogColor`: Color of the fog. It stays the same in the dark; `PostProcess.FogScattering` adds the light of the lights to it.
- `float FogStart`: Distance at which `FogMode.Linear` fog begins.
- `float FogEnd`: Distance at which `FogMode.Linear` fog is at its thickest.
- `float FogDensity`: Thickness per meter of `FogMode.Exp2` fog, and of `FogMode.Height` fog at `PostProcess.FogHeight`.
- `float FogHeight`: World height at which `FogMode.Height` fog is as thick as `PostProcess.FogDensity` says; it is thicker below.
- `float FogHeightFalloff`: How fast `FogMode.Height` fog thins out upward: at 0.2 it halves every 3.5 meters, at 0 it is the same at all heights.
- `float FogMaxOpacity`: The largest share of what is behind it that fog hides; at 1 it can hide everything.
- `float FogScattering`: How strongly `FogMode.Height` fog lights up in the light of the sun, and of all lights where `PostProcess.VolumetricFog` reaches. Fog Volumes ignore it.
- `float FogAnisotropy`: Where fog lights up most: above 0 when looking toward a light, below 0 when looking away from it, at 0 equally.
- `bool VolumetricFog`: Computes the fog near the Camera so that lights and shadows show in it as shafts. It needs `FogMode.Height` fog or a Fog Volume.
- `float VolumetricFogDistance`: How far from the Camera `PostProcess.VolumetricFog` reaches. Beyond it Fog Volumes do not show; `FogMode.Linear` and `FogMode.Exp2` fog only begin there.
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
- `float AoRadius`: How far surfaces darken each other, up to 64 pixels of the picture.
- `float AoIntensity`: How strong the darkening is; 0 shows none.
- `float AoPower`: Exponent of the darkening: above 1 it gets deeper, below 1 lighter.
- `bool SsilEnabled`: Lets what is bright in the picture light the opaque surfaces near it (screen-space indirect light).
- `float SsilIntensity`: Multiplies that light; 0 turns it off.
- `float SsilRadius`: How far surfaces light each other.
- `bool SsrEnabled`: Lets smooth opaque surfaces reflect what the picture shows (screen-space reflections). Where it shows nothing fitting, Reflection Probes and the sky stay.
- `float SsrIntensity`: How much of these reflections replaces those of Reflection Probes and the sky; 0 turns them off.
- `float SsrMaxRoughness`: Roughness from which surfaces no longer reflect the picture; the reflection fades out over the last quarter below it.
- `float SsrThickness`: How thick things in the picture count as. A reflected ray that passes farther behind them goes on.
- `bool DofEnabled`: Blurs what is nearer or farther than `PostProcess.DofFocusDistance` (depth of field). It does nothing for an orthographic Camera.
- `float DofFocusDistance`: Distance at which things are sharp.
- `float DofAperture`: The f-number of the lens: the smaller, the stronger the blur.
- `float DofBlurScale`: Multiplies the blur: 1 is that of a full-frame camera with the same field of view, 0 turns it off.
- `bool MotionBlurEnabled`: Blurs what moves across the picture along its way, also when only the Camera moves. While game time stands still there is no blur.
- `float MotionBlurShutter`: How long the shutter is open, in game time: the longer, the longer the streaks. 0 turns the blur off.

## Primitives

`static class Primitives`

Procedural primitive mesh generators producing clustered `MeshData`.

Used in: CliffGate.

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
- `IDisposable AttachStartupBake(PluginContext ctx, int faceSize = 128)`: Registers a non-blocking one-shot post-frame hook (executed inside the render step gate) that automatically bakes all unbaked scene-captured `icicle.ReflectionProbe` entities once startup assets and GPU pipelines finish settling.
- `float[] CubemapFaceTransform(Vector3 pos, int faceIndex)`: Builds the right-handed 3x4 row-major world-from-camera transform for cubemap face 0..5 matching `EnvMapCache`.

## RenderViews

`class RenderViews : IResource<RenderViews>, IGoesBack`

What the Cameras show in each window, and how: the way it is drawn and the scaling.

Used in: Benchmark, PhysicsPile, Swarm, TidalStation.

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
- `void SetMode(string window, ViewMode mode, Entity? camera = null)`: Shows the window in another way, such as lighting only, or just the View of `camera`, which only "main" has; `ViewMode.Lit` goes back to normal.
- `void SetGrid(string window, GridSettings? grid)`
- `void SetUpscaling(string window, UpscalingSettings? settings, Entity? camera = null)`: Draws the 3D picture of the window, or just that of `camera`, which only "main" has, smaller and scales it up, in place of what the Project says; null draws it at full size. Throws when the GPU has no such upscaler.
- `UpscalingSettings? UpscalingSetting(string window)`: What `RenderViews.SetUpscaling` set for `window`, or else what the Project says; null at full size.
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

## ShaderLibrary

`record ShaderLibrary : IEquatable<ShaderLibrary>`

Importable WESL shader modules keyed by library-relative path (for example, `./lighting.wesl`).

Used in: TidalStation.

- `string Name`
- `string Edition`
- `IReadOnlyDictionary<string, string> Modules`
- `ShaderLibrary()` and 1 more

## ShadingModelDefinition

`class ShadingModelDefinition : IDefinedEntry`

A registered Shading Model (`icicle.shadingModel`), supporting `Verb.Add` and `Verb.Replace`.

Used in: TidalStation.

- `static int MaxSwitchCombinations = 8`
- `static RegistryKind<ShadingModelDefinition> RegistryKind`
- `string Id`
- `int Version`
- `ShadingModelShader Shader`
- `IReadOnlyList<KeyValuePair<string, MaterialField>> Schema`
- `IReadOnlyDictionary<string, MaterialField> SchemaByName`
- `IReadOnlyList<string> Switches`
- `IReadOnlyList<ShadingModelPart> Parts`
- `IReadOnlyList<string> Functions`
- `Func<string, IReadOnlyDictionary<string, JsonNode?>, bool>? Participates`
- `Func<IReadOnlyDictionary<string, JsonNode?>, OutlineReach>? OutlineReach`
- `Func<IReadOnlyDictionary<string, JsonNode?>, float>? DeformReach`
- `Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? GiSurface`
- `MaterialLayout Layout`
- `ShaderLibrary ParamsLibrary`
- `IRegistryKind Kind`
- `bool HasFunction(string name)`
- `string[] CompiledWith(MaterialData material)`: What the shaders of `material` are compiled with: the switches that are on in it, the parts it uses, and `ShadingModelDefinition.Deform` if it moves vertices.
- `IEnumerable<KeyValuePair<string, bool>> ConditionsOf(IReadOnlyList<string>? active)`: The link conditions of the model's shaders compiled with what `ShadingModelDefinition.CompiledWith` says.
- `void Apply(IAppBuilder app)`
- `static void CheckBindings(string id, ShadingModelShader shader)`: Throws if the model's WESL module declares `@group` or `@binding`.
- `static ShadingModelDefinition Define(ShadingModelOptions options)`: Validates and defines a new `ShadingModelDefinition`.

## ShadingModelOptions

`record ShadingModelOptions : IEquatable<ShadingModelOptions>`

Input options for `ShadingModelDefinition.Define`.

Used in: TidalStation.

- `string Id`: The name that materials give as `shadingModel`, such as `star.metal`.
- `int Version`
- `ShadingModelShader Shader`: The library and the module in it that has `Surface` and the functions `surface`, `direct`, `indirect` and `resolve`.
- `IReadOnlyList<KeyValuePair<string, MaterialField>> Schema`: What a material of the model can set, in the order the Inspector shows it. The shader reads it in snake case.
- `IReadOnlyList<string>? Switches`
- `IReadOnlyList<ShadingModelPart>? Parts`
- `IReadOnlyList<string>? Functions`: The functions the module has that not every model needs, such as `coverage` for cut-out edges or `decal` to be painted on by decals.
- `Func<string, IReadOnlyDictionary<string, JsonNode?>, bool>? Participates`
- `Func<IReadOnlyDictionary<string, JsonNode?>, OutlineReach>? OutlineReach`
- `Func<IReadOnlyDictionary<string, JsonNode?>, float>? DeformReach`: How many meters the function `deform` may move a vertex of a material with these params. A material for which it is 0 is drawn without `deform`. Virtual shadow maps never move with it, so that they need not be drawn again in every frame.
- `Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? GiSurface`

## ShadingModelShader

`record struct ShadingModelShader : IEquatable<ShadingModelShader>`

Reference to the WESL module implementing a Shading Model.

Used in: TidalStation.

- `ShadingModelShader(ShaderLibrary Library, string Module)`: Reference to the WESL module implementing a Shading Model.
- `ShaderLibrary Library`
- `string Module`

## SkyEnvironment

`struct SkyEnvironment`

The sky behind a 3D Scene, with the ambient light and the reflections it gives. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume.

Used in: FeatureGallery.

- `SkyMode Mode`: What the sky looks like. Each mode uses only some of the fields.
- `Vector3 ZenithColor`: Color of the sky straight up. Ambient light from above is the mean of it and `SkyEnvironment.HorizonColor`.
- `Vector3 HorizonColor`: Color of the sky at the horizon, and of all of it in the mode `SkyMode.Solid`.
- `Vector3 GroundColor`: Color of the sky straight down, and of the ambient light from below.
- `float SunDiscSize`: Radius of the sun's disc in the mode `SkyMode.Procedural`. It does not change how soft shadows are.
- `float SunDiscIntensity`: Brightness of the sun's disc in the mode `SkyMode.Procedural`. 0 leaves only the halo around it.
- `float AmbientIntensity`: Multiplies the ambient light and the reflections of the sky. In the mode `SkyMode.Hdri` the visible sky too.
- `AssetHandle EnvMap`: The Environment Map that is the sky in the mode `SkyMode.Hdri`; other modes ignore it.
- `float EnvRotation`: Turns `SkyEnvironment.EnvMap` around the vertical axis.
- `float SunHaloIntensity`: Brightness of the glow around the sun in the mode `SkyMode.Procedural`.
- `float CloudCover`: How much of the sky is behind clouds, in the modes `SkyMode.Procedural` and `SkyMode.Gradient`. 0 is a clear sky.
- `Vector3 CloudColor`: Color of the clouds where the sun shines on them. Where they are thick they are as dark as the sky behind them.
- `float CloudSize`: How far it is from one cloud to the next, when they are 1000 meters up.
- `Vector2 CloudDrift`: Where the clouds move, along X and Z.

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
- `float Range`: Distance at which the light has faded to nothing.
- `float InnerAngle`: Angle from the middle of the cone up to which the light is at full brightness. It counts as `SpotLight.OuterAngle` when it is larger.
- `float OuterAngle`: Angle from the middle of the cone to its edge, where the light ends: half of the whole opening.
- `bool CastShadows`: Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Spot Light takes 1; a light that finds none left casts none.
- `float ShadowBias`: How far a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map.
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
- `Vector2 Size`: Width and height; 0, 0 takes the size of the shown part of the texture, or of the Image Target at 100 pixels a meter.
- `Vector2 Anchor`: The point of the rectangle that lies on the Entity: 0, 0 is the bottom left and 1, 1 the top right.
- `SpriteFlags Flags`: `SpriteFlags.FlipX` mirrors left and right, `SpriteFlags.FlipY` top and bottom.
- `AssetHandle Material`: Material that draws the rectangle. Empty shows the texture unlit.

## TileSprites

`class TileSprites : TileEntities`

Draws a `TileMap` with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in magenta.

Used in: Platformer.

- `TileSprites(World world, float cellSize = 1, Vector2 origin = default(Vector2))`: Draws a `TileMap` with a Sprite for every tile near the Camera; a tile that the Tile Set does not have shows in magenta.
- `int Sync(TileMap map, TileSet tiles, TileArea view)`: Draws the tiles in `view` and removes those outside it, and returns how many blocks of 16 by 16 cells it built: 0 when nothing had to change.

## ToonPlugin

`static class ToonPlugin`

Registers the Shading Model `icicle.toon` and the optional `icicle.screen_space_lines` contour feature.

Used in: Benchmark, FeatureGallery.

- `PluginDefinition Plugin`: Draws Materials with toon shading; every game has it without asking.

## UpscalingSettings

`record UpscalingSettings : IEquatable<UpscalingSettings>`

How the 3D picture is drawn smaller and scaled up to the window.

Used in: Benchmark, TidalStation.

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

## Visibility

`struct Visibility`

Hides an Entity and everything below it in the Hierarchy. Simulation, physics and animation go on.

Used in: LakeLights.

- `VisibilityMode Mode`: Whether this Entity hides itself.

## VisibilityMode

`enum VisibilityMode`

Whether an Entity shows.

Used in: LakeLights.

- `Inherited`: Shows unless a parent is hidden.
- `Hidden`: Does not show, nor does anything below it in the Hierarchy.

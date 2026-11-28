import "./protocol.ts";

export type {
  ClusterStats,
  PageFeedbackSink,
  VirtualGeometryOptions,
} from "./cull/cluster-cull.ts";
export { type HzbDimensions, hzbDimensions } from "./cull/hzb.ts";
export {
  createDeformer,
  type DeformerOptions,
  type DeformFrame,
  type DeformPose,
  deformData,
} from "./deform/deformer.ts";
export {
  MaterialAssetKind,
  MeshAssetKind,
  RenderAssetsPlugin,
  TextureAssetKind,
  VfxAssetKind,
} from "./extract/asset-kinds.ts";
export {
  type AssetPlacement,
  AssetResidency,
  type AssetResidencyConfig,
  type AssetResidencyFactory,
  AssetResidencyKind,
  type AssetResidencyOptions,
  AssetResidencyPlugin,
  createAssetResidency,
  type GeometryStreamingStats,
  meshExtractTarget,
  type ResidencyReport,
  type ResidentMesh,
} from "./extract/asset-residency.ts";
export type { Bounds } from "./extract/bounds.ts";
export {
  Camera,
  CameraPlugin,
  type CameraView,
  camera2d,
  camera3d,
  clipFromWorld,
  extractViews,
  Projection,
  projectionMatrix,
  type ResolvedUpscaling,
  type ViewTargets,
} from "./extract/camera.ts";
export type { DebugShape } from "./extract/debug-draw.ts";
export { Deformer } from "./extract/deform-extract.ts";
export { ForwardPlus, ForwardPlusPlugin } from "./extract/forward-plus-plugin.ts";
export { GiPlugin, GiRuntime, GlobalIllumination } from "./extract/gi-plugin.ts";
export {
  Deformed,
  MaterialOverrides,
  MeshExtract,
  type MeshExtractTarget,
  MeshRenderer,
  MeshRendererPlugin,
  type ResolvedMesh,
} from "./extract/mesh-renderer.ts";
export {
  ParticlePlugin,
  ParticleRuntime,
  type VfxPreviewState,
} from "./extract/particles.ts";
export {
  countIntervalSpawns,
  createParticleStepBuffer,
  cumulativeEmitterSpawns,
  type IntervalSpawnResult,
  ParticleEcsPlugin,
  ParticleForceField,
  type ParticleForceKind,
  type ParticleForceShape,
  type ParticleLoopMode,
  type ParticleStepBuffer,
  type ParticleStepCommand,
  ParticleStepState,
  ParticleSystem,
  type PendingParticleBurst,
} from "./extract/particles-ecs.ts";
export { Path2d, Path2dPlugin } from "./extract/path-2d-plugin.ts";
export {
  type DefinedRenderFeature,
  defineRenderFeature,
  defineRenderFeaturesFrom,
  type RenderConfig,
  Renderer,
  type RenderFeatureContext,
  type RenderFeatureFactory,
  RenderFeatureKind,
  RenderPathKind,
  RenderPlugin,
} from "./extract/render-plugin.ts";
export { RenderPlugins } from "./extract/render-plugins.ts";
export {
  Sorting,
  type SortingLayer,
  SortingLayers,
  SortKey,
  Sprite,
  SpritePlugin,
  SpritePool,
  spriteRecord,
} from "./extract/sprites.ts";
export {
  type Thumbnail,
  type Thumbnailer,
  ThumbnailerKind,
  textureThumbnailer,
} from "./extract/thumbnails.ts";
export { ToonFace, ToonLight, ToonPlugin } from "./extract/toon-plugin.ts";
export {
  createRenderViews,
  type GridSettings,
  RenderViews,
  type RenderViewsOptions,
  RenderViewsPlugin,
  type ResolvedViewOverride,
  type ViewInfo,
  type ViewMode,
  type ViewOverride,
  type ViewUpscalerInfo,
  viewModes,
  type WindowInfo,
  type WindowState,
} from "./extract/views.ts";
export {
  drawn,
  InheritedVisibility,
  RenderHidden,
  Visibility,
  VisibilityPlugin,
} from "./extract/visibility.ts";
export {
  VisibilityBuffer,
  VisibilityBufferPlugin,
} from "./extract/visibility-buffer-plugin.ts";
export { VrmMaterialsPlugin } from "./extract/vrm-materials.ts";
export { compositeFeature } from "./features/composite.ts";
export {
  createPath2d,
  type Path2dOptions,
  path2d,
  transparent2dMaterialPass,
} from "./features/path-2d.ts";
export {
  type CompiledDrawBucket,
  compileMaterialPasses,
} from "./forward-plus/compile-material-passes.ts";
export {
  createForwardPlus,
  type DrawBucketState,
  type ForwardPlusOptions,
  forwardPlusPath,
  type Lighting,
  materialPasses,
  opaqueMaterialPass,
  outlineMaterialPass,
  prepassMaterialPass,
  shadowMaterialPass,
} from "./forward-plus/forward-plus.ts";
export {
  icicleLibrary,
  pbrShadingModel,
  positionOnlyShadingModel,
  toonShadingModel,
  unlitShadingModel,
} from "./forward-plus/shading-models.ts";
export {
  createDdgi,
  type Ddgi,
  type DdgiFrameParams,
  type DdgiGraphHandles,
  type DdgiOptions,
  type DdgiStats,
  type GiPreset,
  type GiPresetSpec,
  giPresets,
} from "./gi/ddgi.ts";
export {
  createDdgiBindGroupLayout,
  DDGI_DISTANCE_TILE,
  DDGI_IRRADIANCE_TILE,
  DDGI_UNIFORM_BYTES,
  type DdgiBindResources,
  ddgiBindResources,
  ddgiCommonWesl,
  deterministicRayRotation,
  giModuleWesl,
  octBorderSource,
  octDecode,
  octEncode,
  slotToGrid,
  toroidalSlot,
} from "./gi/ddgi-binding.ts";
export {
  extractGiMaterial,
  GiMaterialTable,
  type GiSurfaceMaterial,
  giMaterialLibrary,
} from "./gi/gi-material-table.ts";
export {
  createGlobalSdf,
  type GlobalSdf,
  type GlobalSdfGraphHandles,
  type GlobalSdfOptions,
  type GlobalSdfUpdateParams,
} from "./gi/global-sdf.ts";
export { globalSdfWesl } from "./gi/global-sdf.wesl.ts";
export {
  type Material,
  MaterialError,
  type MaterialIssue,
  materialJsonSchema,
  type RenderState,
  readMaterial,
} from "./materials/material.ts";
export {
  type DrawBucketSpec,
  drawBucketSpec,
  type MaterialPass,
  MaterialPassKind,
} from "./materials/material-pass.ts";
export {
  type MaterialParams,
  type ParamOptions,
  param,
  texture,
} from "./materials/material-schema.ts";
export {
  MaterialTable,
  type MaterialTableOptions,
  materialTableLibrary,
  type ShadingBinSpec,
} from "./materials/material-table.ts";
export {
  type DefinedShadingModel,
  defineShadingModel,
  type OutlineReach,
  type ShadingModel,
  ShadingModelKind,
  type ShadingModelOptions,
} from "./materials/shading-model.ts";
export {
  createParticleRenderer,
  depthCameraFromView,
  type ParticleDrawEntry,
  type ParticleMeshBinding,
  type ParticleRenderer,
  type ParticleRendererOptions,
} from "./particles/render.ts";
export {
  createParticleSimulator,
  type DepthHistoryCamera,
  type DepthHistoryTarget,
  EMITTER_CONFIG_BYTES,
  EMITTER_COUNTER_BYTES,
  EMITTER_INDIRECT_BYTES,
  EVENTS_PER_EMITTER,
  FORCE_FIELD_BYTES,
  MAX_FORCE_FIELDS,
  PARTICLE_BYTES,
  type ParticleCounterSnapshot,
  type ParticleEmitterFrameParams,
  type ParticleEmitterHandle,
  type ParticleForceFieldInput,
  type ParticleSimulator,
  type ParticleSimulatorOptions,
  type ParticleSubEmitterLink,
  particleCommonWesl,
  particleSimLibrary,
  RENDER_MODE_INDEX,
  type ReadbackParticle,
  SUB_EMITTER_EVENT_BYTES,
} from "./particles/sim.ts";
export {
  createParticleBitonicSorter,
  type ParticleBitonicSorter,
  type PlannedSortBatch,
  SORT_ENTRY_BYTES,
  SORT_LOCAL_BLOCK,
  SORT_WORKGROUP_SIZE,
  type SortBatchSpec,
  type SortCamera,
} from "./particles/sort.ts";
export {
  type BakedColorCurve,
  type BakedSizeCurve,
  bakeColorCurve,
  bakeSizeCurve,
  MAX_VFX_CAPACITY,
  MAX_VFX_CURVE_STOPS,
  MAX_VFX_EMITTERS,
  readVfxEffect,
  VFX_FORMAT_V1,
  type VfxBlendMode,
  type VfxBurst,
  type VfxCollisionConfig,
  type VfxCollisionMode,
  type VfxColorKey,
  type VfxEffect,
  type VfxEmitter,
  VfxError,
  type VfxInitConfig,
  type VfxIssue,
  type VfxLocalForceConfig,
  type VfxLocalForceKind,
  type VfxRenderConfig,
  type VfxRenderMode,
  type VfxRibbonConfig,
  type VfxRibbonUvMode,
  type VfxShapeConfig,
  type VfxShapeKind,
  type VfxSimulationSpace,
  type VfxSizeKey,
  type VfxSortMode,
  type VfxSpawnConfig,
  type VfxSubEmitter,
  type VfxSubEmitterTrigger,
  type VfxTurbulenceConfig,
  type VfxUpdateConfig,
  vfxJsonSchema,
  writeVfxEffect,
} from "./particles/vfx-asset.ts";
export {
  type BakedMesh,
  type BakedMeshPage,
  type BakedMeshPageMeta,
  type BakedMeshSdf,
  type BakedMeshStreaming,
  type BakedMorphDeltas,
  type BakedMorphTarget,
  decodeBakedMesh,
  decodeMeshPage,
  encodeBakedMesh,
  encodeMeshPage,
} from "./pools/baked-mesh.ts";
export {
  type GeometryMesh,
  type GeometryPageAllocation,
  GeometryPool,
  type GeometryPoolStats,
  type GeometryRegion,
  type GeometryStreamStats,
  geometryLibrary,
  type MeshData,
  NO_STREAMING_PAGE_BASE,
  PAGE_FLAG_PINNED,
  PAGE_FLAG_RESIDENT,
  type StreamedMeshData,
} from "./pools/geometry-pool.ts";
export {
  GeometryStreamer,
  type GeometryStreamerOptions,
} from "./pools/geometry-streamer.ts";
export { InstancePool, type InstanceRecord, instancePoolLibrary } from "./pools/instance-pool.ts";
export {
  MeshSdfPool,
  type MeshSdfPoolOptions,
  type MeshSdfPoolStats,
  meshSdfLibrary,
} from "./pools/mesh-sdf-pool.ts";
export { decodeOctahedral, encodeOctahedral } from "./pools/octahedral.ts";
export type {
  GiStats,
  ParticleEmitterStats,
  ParticleSystemStats,
  ParticlesStats,
} from "./protocol.ts";
export type {
  LinkedShader,
  ShaderLibrary,
  ShaderSourceLocation,
  ShaderVariant,
} from "./shaders/link-shader.ts";
export { ShaderLibraries } from "./shaders/shader-libraries.ts";
export { sortKey } from "./sprites/sort-key.ts";
export { type Segment, SortedSprites } from "./sprites/sorted-sprites.ts";
export {
  type BakedTexture,
  decodeBakedTexture,
  encodeBakedTexture,
  type TextureUsage,
} from "./textures/baked-texture.ts";
export {
  defaultTexturePageGroups,
  layerBytes,
  type TexturePageGroup,
  type TexturePageGroupStats,
  TexturePages,
  type TexturePagesOptions,
  texturePageGroupKey,
} from "./textures/texture-pages.ts";
export {
  type SamplerKind,
  samplerKinds,
  TextureTable,
  type TextureTableEntry,
  type UvRect,
} from "./textures/texture-table.ts";
export {
  createMotionVectorsFeature,
  type MotionVectorsViewSource,
} from "./upscale/motion-vectors.ts";
export {
  cameraParamsFromProjection,
  createUpscaleFeature,
  type UpscaleFeatureOptions,
} from "./upscale/upscale-feature.ts";
export { createWgslFsr, type WgslFsr, type WgslFsrDispatch } from "./upscale/wgsl-fsr.ts";
export {
  createWgslFsr1,
  createWgslRcas,
  type WgslFsr1,
  type WgslRcas,
} from "./upscale/wgsl-fsr1.ts";
export { barycentricsLibrary } from "./visibility-buffer/barycentrics.wesl.ts";
export {
  createVisibilityBuffer,
  type VisibilityBufferInstance,
  type VisibilityBufferOptions,
  visibilityBufferPath,
} from "./visibility-buffer/visibility-buffer.ts";

import type { Optional } from "@icicle-engine/core";
import type {
  Access,
  CachedPipeline,
  GpuSession,
  GraphBuffer,
  GraphBuilder,
  GraphTexture,
  PassResources,
  PipelineStatus,
  ShaderDiagnostic,
  ViewContext,
  ViewFeature,
} from "@icicle-engine/gpu";
import {
  type ClusterStats,
  createClusterCuller,
  type PageFeedbackSink,
  type ViewCullFrame,
  type ViewCullState,
  type VirtualGeometryOptions,
} from "../cull/cluster-cull.ts";
import { type CameraView, cameraView } from "../extract/camera.ts";
import { imageReads } from "../extract/image-targets.ts";
import { EMPTY_LIGHTS_BUFFER, type FrameInputs } from "../extract/scene-lighting.ts";
import { icicleLibrary, positionOnlyShadingModel } from "../forward-plus/shading-models.ts";
import { ddgiBindResources, ddgiGraphBinding } from "../gi/ddgi-binding.ts";
import type { DrawBucketSpec, MaterialPass } from "../materials/material-pass.ts";
import { snakeCase } from "../materials/material-schema.ts";
import { MaterialTable, materialTableLibrary } from "../materials/material-table.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { type GeometryPool, geometryLibrary } from "../pools/geometry-pool.ts";
import { GrowableBuffer } from "../pools/growable-buffer.ts";
import { type InstancePool, instancePoolLibrary } from "../pools/instance-pool.ts";
import type { ViewMode } from "../protocol.ts";
import type { LinkedShader, ShaderLibrary } from "../shaders/link-shader.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import type { TexturePages } from "../textures/texture-pages.ts";
import type { TextureTable } from "../textures/texture-table.ts";
import { drawConstants, drawLibrary } from "./draw.wesl.ts";
import { createSunShadow } from "./sun-shadow.ts";
import { packView, type ViewMatrices, viewLibrary, viewMatrices } from "./view-uniform.ts";

declare module "@icicle-engine/gpu" {
  interface PublishedResources {
    /** A View's uniforms: matrices, Camera, lighting, View Mode and time. */
    "icicle.view": GraphBuffer;
    /** Dynamic directional, point and spot lights for the current frame. */
    "icicle.lights": GraphBuffer;
    "icicle.geometryPool": GraphBuffer;
    "icicle.instancePool": GraphBuffer;
    /** The Material Table. */
    "icicle.materials": GraphBuffer;
    /** The Texture Table, where Texture Handles find their page. */
    "icicle.texturePages": GraphBuffer;
    /** Indirect draws, one for each Draw Bucket of each culling pass. */
    "icicle.drawBuckets": GraphBuffer;
    /** Instance slot and Cluster of each Cluster that survived culling, by Draw Bucket. */
    "icicle.visibleClusters": GraphBuffer;
    /** depth32float Reversed-Z depth of the sun's one shadow cascade. */
    "icicle.shadowMap": GraphTexture;
    /** depth32float Reversed-Z depth of a View's opaque Meshes. */
    "icicle.sceneDepth": GraphTexture;
    /** rgba16float view-space normals of a View's opaque Meshes. */
    "icicle.sceneNormal": GraphTexture;
  }
}

/** Writes depth and what a Render Path shades from, for every opaque Cluster in view. */
export const prepassMaterialPass: MaterialPass = { id: "icicle.prepass", positionOnly: true };
/** Writes the sun's shadow cascade. */
export const shadowMaterialPass: MaterialPass = { id: "icicle.shadow", positionOnly: true };
/** Shades with one directional light and hemisphere ambient where the prepass depth is equal. */
export const opaqueMaterialPass: MaterialPass = { id: "icicle.opaque" };
/**
 * Draws a Hull Outline after opaque: back faces pushed out by the Shading Model's `outline_extent`,
 * colored by its `outline_color`, into scene color, depth and id.
 */
export const outlineMaterialPass: MaterialPass = {
  id: "icicle.outline",
  requires: ["outline_extent", "outline_color"],
};

/** The opaque Material Passes, in the order a Material Table header lists them. */
export const materialPasses: readonly MaterialPass[] = [
  prepassMaterialPass,
  shadowMaterialPass,
  opaqueMaterialPass,
  outlineMaterialPass,
];

export interface OpaqueGeometryOptions {
  readonly session: GpuSession;
  /** The Shading Models Materials may use; `icicle.positionOnly` is always added. */
  readonly models: Iterable<ShadingModel>;
  readonly geometry: GeometryPool;
  readonly instances: InstancePool;
  readonly textures: TextureTable;
  /** Built with `bindGroup: 1`. */
  readonly pages: TexturePages;
  /** A Material Table to share with another Render Path; one of its own by default. */
  readonly materials?: Optional<MaterialTable>;
  /** The frame's Views, the images they render to, and their View Modes. */
  readonly views: {
    readonly views: readonly CameraView[];
    readonly targets?: Optional<{ readonly images?: Optional<ReadonlyMap<number, GPUTexture>> }>;
    readonly modes?: Optional<ReadonlyMap<string, ViewMode>>;
  };
  /** The light and time to draw with, read anew each frame. */
  readonly frame: FrameInputs;
  /** Edge of the square shadow map, in texels; 2048 by default. */
  readonly shadowMapSize?: Optional<number>;
  /** How far from the camera the shadow cascade reaches, in meters; 50 by default. */
  readonly shadowDistance?: Optional<number>;
  /** Virtual geometry culling thresholds and toggles. */
  readonly virtualGeometry?: Optional<VirtualGeometryOptions>;
  /** Optional consumer of per-frame GPU streaming page feedback. */
  readonly feedbackSink?: Optional<PageFeedbackSink>;
}

/** What a Render Path brings to the opaque geometry: how it rasters and what shades. */
export interface OpaquePath {
  /** Labels its GPU objects. */
  readonly name: string;
  /** Goes before a Draw Bucket's key in its pipeline's. */
  readonly keyPrefix: string;
  /** The ids of its Render Features; `shade` is the one that makes `icicle.sceneColor`. */
  readonly features: Readonly<Record<"cull" | "shadow" | "raster" | "shade" | "outline", string>>;
  readonly libraries: (models: readonly ShadingModel[]) => readonly ShaderLibrary[];
  /** How it rasters: the module with an entry module for each Shading Model, and the textures besides depth by the name they are published under. */
  readonly raster: {
    readonly entries: string;
    readonly conditions?: Optional<Readonly<Record<string, boolean>>>;
    readonly targets: Readonly<Record<string, GPUTextureFormat>>;
  };
  /** The module with the opaque pass's entry module for each Shading Model; without it nothing draws that pass. */
  readonly opaque?: Optional<string>;
  /** The stages that read the sun's shadow map. */
  readonly shadowStages: GPUShaderStageFlags;
}

/** A Draw Bucket and the state of its pipeline. */
export interface DrawBucketState {
  readonly drawBucket: string;
  readonly status: PipelineStatus;
  readonly diagnostics: readonly ShaderDiagnostic[];
  /** Visible Clusters it has room for in a View: every Cluster of the instances whose Material falls into it. */
  readonly capacity: number;
}

/** What a shader binds at groups 1 to 3 to sample Textures and be lit. */
export interface Shading {
  readonly reads: readonly Access[];
  bind(encoder: GPUBindingCommandsMixin, resources: PassResources): void;
}

/**
 * The opaque Meshes of a Render Path's Views: culled once for all passes, in Draw Buckets that the
 * sun's shadow map, the raster pass, shading and outlines draw.
 */
export interface OpaqueGeometry {
  readonly materials: MaterialTable;
  /** The layouts of groups 1 to 3, which `shading` binds. */
  readonly shadingLayouts: readonly GPUBindGroupLayout[];
  /** The layout of a pipeline that draws Draw Buckets without shading them. */
  readonly rasterLayout: GPUPipelineLayout;
  /** Publishes the View's uniforms, the pools, and the Clusters and draws that survive culling. */
  readonly cull: ViewFeature;
  readonly shadow: ViewFeature;
  /** Rasters depth and the path's targets, what was visible last frame and then what that reveals. */
  readonly raster: ViewFeature;
  readonly outline: ViewFeature;
  viewMode(view: string): ViewMode;
  /** Links `root`; `constants` default to `icicle_draw`'s bindings. */
  link(
    root: string,
    conditions?: Readonly<Record<string, boolean>>,
    constants?: Readonly<Record<string, number>>,
  ): LinkedShader;
  /** The entry module in `module` of a Shading Model, with `switches` of its own on. */
  linkModel(
    module: string,
    modelId: string,
    switches?: readonly string[],
    conditions?: Readonly<Record<string, boolean>>,
    constants?: Readonly<Record<string, number>>,
  ): LinkedShader;
  /** What shades the Materials that the opaque Material Pass draws in a View. */
  shading(graph: GraphBuilder, context: ViewContext): Shading;
  /** Adds a raster pass of a Material Pass's Draw Buckets, each with its pipeline or all with `pipeline`. */
  draw(
    graph: GraphBuilder,
    context: ViewContext,
    pass: {
      readonly name: string;
      readonly draws: MaterialPass;
      readonly color?: Optional<readonly GraphTexture[]>;
      readonly depth: GraphTexture;
      readonly pipeline?: Optional<CachedPipeline<GPURenderPipeline>>;
    },
  ): void;
  /** Every Draw Bucket the Material Table knows, requesting the pipelines not yet requested. */
  drawBuckets(): DrawBucketState[];
  /** Reads back the latest GPU cluster culling statistics for `viewId`. */
  readClusterStats(viewId: string): Promise<ClusterStats>;
  /** Reads back the latest GPU streaming page feedback words for `viewId`. */
  readPageFeedback(viewId: string): Promise<Uint32Array>;
  /** Resolves once every Draw Bucket's pipeline has settled. */
  ready(): Promise<void>;
}

/** The size a View renders at. */
export const viewSize = ({ renderSize, viewport }: CameraView): [number, number] =>
  renderSize ? [renderSize[0], renderSize[1]] : [viewport[2], viewport[3]];

/** The name a feature's passes go by, such as `shadow` for `icicle.shadow`. */
const passName = (feature: string): string => feature.slice("icicle.".length);

// The fixed part of a Draw Bucket's dynamic offset at T0.
const offsetAlignment = 256;

/** How Draw Buckets are drawn: not at all without `entries`. */
interface BucketDraw {
  readonly entries: Optional<string>;
  readonly conditions?: Optional<Readonly<Record<string, boolean>>>;
  readonly formats: readonly GPUTextureFormat[];
}

/** What culling one View this frame left for the passes that draw it. */
interface CulledView {
  readonly frame: ViewCullFrame;
  readonly state: ViewCullState;
}

const sharedLightsBySession = new WeakMap<
  GpuSession,
  { readonly buf: GrowableBuffer; lastRef: Optional<ArrayBuffer> }
>();

function sharedLightsFor(session: GpuSession): {
  readonly buf: GrowableBuffer;
  lastRef: Optional<ArrayBuffer>;
} {
  let entry = sharedLightsBySession.get(session);
  if (!entry) {
    const buf = new GrowableBuffer(
      session,
      "icicle.lights",
      GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
    );
    buf.grow(EMPTY_LIGHTS_BUFFER.byteLength);
    session.device.queue.writeBuffer(buf.buffer, 0, EMPTY_LIGHTS_BUFFER);
    entry = { buf, lastRef: EMPTY_LIGHTS_BUFFER };
    sharedLightsBySession.set(session, entry);
  }
  return entry;
}

/** The opaque geometry that Render Path `path` draws. */
export function createOpaqueGeometry(
  options: OpaqueGeometryOptions,
  path: OpaquePath,
): OpaqueGeometry {
  const { session, geometry, instances, textures, pages, views, frame } = options;
  const { device, tier } = session;
  const { shadowMapSize = 2048, shadowDistance = 50 } = options;
  const models = new Map<string, ShadingModel>();
  for (const model of [positionOnlyShadingModel, ...options.models]) models.set(model.id, model);
  const materials =
    options.materials ??
    new MaterialTable({ models: models.values(), passes: materialPasses, textures });
  const libraries = new ShaderLibraries();
  for (const library of [
    icicleLibrary,
    geometryLibrary,
    viewLibrary,
    instancePoolLibrary,
    materialTableLibrary,
    pages.library,
    ...path.libraries([...models.values()]),
    drawLibrary(models.values()),
    ...[...models.values()].flatMap((m) => [m.params, m.shader.library]),
  ]) {
    libraries.register(library);
  }
  const link: OpaqueGeometry["link"] = (root, conditions = {}, constants = drawConstants) =>
    libraries.link({ root, tier, features: device.features, conditions, constants });
  const linkModel: OpaqueGeometry["linkModel"] = (
    module,
    modelId,
    on = [],
    conditions = {},
    constants,
  ) => {
    const { switches } = models.get(modelId) as ShadingModel;
    const id = snakeCase(modelId);
    const own = Object.fromEntries(switches.map((s) => [`${id}_${snakeCase(s)}`, on.includes(s)]));
    return link(`${module}::${id}`, { ...conditions, ...own }, constants);
  };

  const stages = GPUShaderStage.VERTEX | GPUShaderStage.FRAGMENT;
  const drawLayout = device.createBindGroupLayout({
    label: `${path.name}.draw`,
    entries: [
      { binding: 0, visibility: stages, buffer: { type: "uniform" } },
      ...[1, 2, 3, 4].map((binding) => ({
        binding,
        visibility: stages,
        buffer: { type: "read-only-storage" as const },
      })),
      ...(tier === "T0"
        ? [
            {
              binding: 5,
              visibility: GPUShaderStage.VERTEX,
              buffer: { type: "uniform" as const, hasDynamicOffset: true },
            },
          ]
        : []),
    ],
  });
  const sunShadow = createSunShadow(session, `${path.name}.shadow`, path.shadowStages);
  const gi = ddgiBindResources(session);
  const shadingLayouts = [pages.layout, sunShadow.layout, gi.layout];
  const rasterLayout = device.createPipelineLayout({
    bindGroupLayouts: [drawLayout, pages.layout],
  });
  const shadedLayout = device.createPipelineLayout({
    bindGroupLayouts: [drawLayout, ...shadingLayouts],
  });

  const culler = createClusterCuller({
    session,
    geometry,
    instances,
    materials,
    passes: {
      passCount: materialPasses.length,
      primaryPass: materialPasses.indexOf(prepassMaterialPass),
      shadowPass: materialPasses.indexOf(shadowMaterialPass),
      secondaryPassMask: path.opaque ? 1 << materialPasses.indexOf(opaqueMaterialPass) : 0,
      outlinePass: materialPasses.indexOf(outlineMaterialPass),
    },
    virtualGeometry: options.virtualGeometry,
    feedbackSink: options.feedbackSink,
  });
  const culled = new WeakMap<ViewContext, CulledView>();
  const matricesOf = (view: CameraView): ViewMatrices =>
    viewMatrices(view, frame.lighting.sunDirection, {
      distance: frame.shadowDistance ?? shadowDistance,
      size: shadowMapSize,
    });

  const color: GPUTextureFormat = "rgba16float";
  /** How the Draw Buckets of each Material Pass are drawn. */
  const drawn: Readonly<Record<string, BucketDraw>> = {
    [prepassMaterialPass.id]: { ...path.raster, formats: Object.values(path.raster.targets) },
    [shadowMaterialPass.id]: { entries: "icicle_draw::shadow", formats: [] },
    [opaqueMaterialPass.id]: { entries: path.opaque, formats: [color] },
    [outlineMaterialPass.id]: { entries: "icicle_draw::outline", formats: [color, "r32uint"] },
  };
  const isShaded = (passId: string) =>
    passId === opaqueMaterialPass.id || passId === outlineMaterialPass.id;

  let errorColor: Optional<LinkedShader>;
  const pipelines = new Map<string, CachedPipeline<GPURenderPipeline>>();
  /** A Draw Bucket's pipeline; none in a Material Pass the path does not draw. */
  function pipelineOf(spec: DrawBucketSpec): Optional<CachedPipeline<GPURenderPipeline>> {
    const { entries, formats = [], conditions } = drawn[spec.passId] ?? {};
    if (!entries) return undefined;
    const key = `${path.keyPrefix}${spec.key}`;
    let cached = pipelines.get(key);
    if (cached) return cached;
    const opaque = spec.passId === opaqueMaterialPass.id;
    const outline = spec.passId === outlineMaterialPass.id;
    if (opaque) errorColor ??= linkModel(entries, positionOnlyShadingModel.id);
    cached = session.pipelines.render(`${key}/${tier}`, {
      shader: () =>
        linkModel(entries, spec.modelId, spec.switches, {
          ...conditions,
          icicle_alpha_mask: spec.alphaMode === "mask",
        }),
      // A failed opaque Draw Bucket still draws, in the error color.
      ...(opaque && errorColor && { fallback: errorColor }),
      descriptor: {
        label: key,
        layout: isShaded(spec.passId) ? shadedLayout : rasterLayout,
        vertex: { entryPoint: "vs" },
        fragment: { entryPoint: "fs", targets: formats.map((format) => ({ format })) },
        // The hull shows only its back faces, double-sided or not.
        primitive: { cullMode: outline ? "front" : spec.doubleSided ? "none" : "back" },
        depthStencil: {
          format: "depth32float",
          depthWriteEnabled: !opaque,
          depthCompare: opaque ? "equal" : outline ? "greater-equal" : "greater",
        },
      },
    });
    pipelines.set(key, cached);
    return cached;
  }

  const bases = new GrowableBuffer(
    session,
    `${path.name}.bases`,
    GPUBufferUsage.UNIFORM | GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST,
  );
  // Passes bind it even when nothing culls.
  bases.grow(2 * offsetAlignment);
  const sharedLights = sharedLightsFor(session);
  // This frame's Draw Buckets by indirect draw slot, those on one pipeline next to each other.
  let drawOrder: number[] = [];
  let cachedCapacities: number[] = [];
  let cachedInstancesVersion = -1;
  let cachedMaterialsVersion = -1;
  let basesTotal = 0;
  let basesDirty = true;

  /** Each Draw Bucket's capacity: the Clusters of the instances whose Material falls into it. */
  function capacities(): readonly number[] {
    const { clustersVersion } = instances;
    const { bucketsVersion } = materials;
    if (clustersVersion === cachedInstancesVersion && bucketsVersion === cachedMaterialsVersion) {
      return cachedCapacities;
    }
    const room = new Array<number>(materials.drawBuckets.length).fill(0);
    instances.forEachMaterialClusters((slot, clusters) => {
      for (let pass = 0; pass < materialPasses.length; pass++) {
        const b = materials.drawBucketOf(slot, pass);
        if (b !== undefined) room[b] = (room[b] ?? 0) + clusters;
      }
    });
    cachedCapacities = room;
    cachedInstancesVersion = clustersVersion;
    cachedMaterialsVersion = bucketsVersion;
    basesDirty = true;
    return room;
  }

  /**
   * Brings the Draw Buckets up to date, requesting the pipelines of new ones. Writes each one's
   * first visible Cluster for Pass 1 (`0..B-1`) and Pass 2 primary (`B..2B-1`), packed by capacity
   * at its T0 dynamic offset, followed by its indirect draw slot.
   */
  function writeBases(): void {
    const specs = materials.drawBucketSpecs;
    const count = specs.length;
    // Pipelines are requested as soon as a Material brings a new Draw Bucket, not when first drawn.
    if (count !== drawOrder.length) {
      drawOrder = [
        ...Map.groupBy(specs.keys(), (b) => pipelineOf(specs[b] as DrawBucketSpec)).values(),
      ].flat();
      basesDirty = true;
    }
    const room = capacities();
    if (!basesDirty) return;
    const size = offsetAlignment * Math.max(2, count * 2);
    if (bases.size < size) bases.grow(size);
    const words = new Uint32Array(size / 4);
    const stride = offsetAlignment / 4;
    let total = 0;
    room.forEach((capacity, b) => {
      words[stride * b] = total;
      total += capacity;
    });
    // Pass 2 primary buckets get disjoint slices of `visible` at indices `count + b`.
    room.forEach((capacity, b) => {
      words[stride * (count + b)] = total;
      if (specs[b]?.passId === prepassMaterialPass.id) total += capacity;
    });
    drawOrder.forEach((b, slot) => {
      words[stride * b + 1] = slot;
      words[stride * (count + b) + 1] = count + slot;
    });
    device.queue.writeBuffer(bases.buffer, 0, words);
    basesTotal = total;
    basesDirty = false;
  }

  const viewMode = (view: string): ViewMode => views.modes?.get(view) ?? "lit";

  const cull: ViewFeature = {
    id: path.features.cull,
    publishes: [
      "icicle.view",
      "icicle.lights",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.prevWorlds",
      "icicle.materials",
      "icicle.texturePages",
      "icicle.drawBuckets",
      "icicle.visibleClusters",
    ],
    setup(graph, context) {
      const view = cameraView(context);
      writeBases();
      const { lighting } = frame;
      const matrices = matricesOf(view);
      const uniforms = graph.uploadBuffer(
        "icicle.view",
        packView(
          view,
          matrices,
          lighting,
          viewMode(view.id),
          frame.time,
          frame.castShadows === false,
        ),
      );
      const lightsSrc = frame.lights ?? EMPTY_LIGHTS_BUFFER;
      if (lightsSrc !== sharedLights.lastRef) {
        if (sharedLights.buf.size < lightsSrc.byteLength) {
          sharedLights.buf.grow(lightsSrc.byteLength);
        }
        device.queue.writeBuffer(sharedLights.buf.buffer, 0, lightsSrc);
        sharedLights.lastRef = lightsSrc;
      }
      const lightsBuffer = graph.importBuffer("icicle.lights", sharedLights.buf.buffer);
      const geometryBuffer = graph.importBuffer("icicle.geometryPool", geometry.buffer);
      const instanceBuffer = graph.importBuffer("icicle.instancePool", instances.upload(session));
      const materialBuffer = graph.importBuffer("icicle.materials", materials.upload(session));
      const [width, height] = viewSize(view);
      const cullFrame: ViewCullFrame = {
        viewId: view.id,
        width,
        height,
        viewFromWorld: matrices.viewFromWorld,
        projection: view.projection,
        cameraPos: [3, 7, 11].map((i) => view.transform[i]) as [number, number, number],
        cameraPlanes: matrices.cameraPlanes,
        shadowPlanes: matrices.shadowPlanes,
        shadowTexel: matrices.cascade.texel,
        sunDirection: lighting.sunDirection,
        bucketCount: drawOrder.length,
        totalCapacity: basesTotal,
        basesBuffer: bases.buffer,
        instanceBuffer,
        materialBuffer,
        geometryBuffer,
      };
      const state = culler.setupPass1(graph, cullFrame);
      culled.set(context, { frame: cullFrame, state });

      graph.publish("icicle.view", uniforms);
      graph.publish("icicle.lights", lightsBuffer);
      graph.publish("icicle.geometryPool", geometryBuffer);
      graph.publish("icicle.instancePool", instanceBuffer);
      graph.publish("icicle.prevWorlds", state.prevWorlds);
      graph.publish("icicle.materials", materialBuffer);
      graph.publish(
        "icicle.texturePages",
        graph.importBuffer("icicle.texturePages", textures.upload(session)),
      );
      graph.publish("icicle.drawBuckets", state.draws);
      graph.publish("icicle.visibleClusters", state.visible);
    },
  };

  /**
   * The images `pass` of a View samples: those of the Materials it draws with more than positions,
   * of the instances inside the cascade for the shadow pass and the camera frustum otherwise.
   */
  function sampledImages(context: ViewContext, pass: MaterialPass): number[] {
    if (materials.images.size === 0) return [];
    const index = materialPasses.indexOf(pass);
    const sampling = new Map(
      [...materials.images].filter(([slot]) => {
        const spec = materials.drawBucketSpecs[materials.drawBucketOf(slot, index) ?? -1];
        return spec !== undefined && !spec.positionOnly;
      }),
    );
    if (sampling.size === 0) return [];
    const { cameraPlanes, shadowPlanes } = matricesOf(cameraView(context));
    const planes = pass === shadowMaterialPass ? shadowPlanes : cameraPlanes;
    const slots = instances.materialsInside(planes, sampling);
    return [...slots].flatMap((slot) => sampling.get(slot) ?? []);
  }

  /** What `pass` samples, and for a shaded one its light. */
  function shadingOf(graph: GraphBuilder, context: ViewContext, pass: MaterialPass): Shading {
    const table = graph.published("icicle.texturePages");
    const images = imageReads(graph, context.id, sampledImages(context, pass), views, (ref) =>
      textures.handleOf(ref),
    );
    const sampled: Shading = {
      reads: [[table, "storage"], ...images],
      bind: (encoder, r) => encoder.setBindGroup(1, pages.bindGroup(r.buffer(table))),
    };
    if (!isShaded(pass.id)) return sampled;
    const map = graph.published("icicle.shadowMap");
    const lights = graph.tryPublished("icicle.lights");
    const probes = ddgiGraphBinding(graph, device, gi, `${path.name}.ddgi`);
    return {
      reads: [
        ...sampled.reads,
        [map, "sampled"],
        ...(lights ? ([[lights, "storage"]] as Access[]) : []),
        ...probes.reads,
      ],
      bind(encoder, r) {
        sampled.bind(encoder, r);
        encoder.setBindGroup(2, sunShadow.group(r, map, lights));
        encoder.setBindGroup(3, probes.bindGroup(r));
      },
    };
  }

  /** `draw`, of the Clusters culling Pass 2 revealed when `revealed`. */
  function drawBucketsOf(
    graph: GraphBuilder,
    context: ViewContext,
    { name, draws: pass, color = [], depth, pipeline }: Parameters<OpaqueGeometry["draw"]>[2],
    revealed = false,
  ): void {
    const buffers = [
      "icicle.view",
      "icicle.geometryPool",
      "icicle.instancePool",
      "icicle.materials",
      "icicle.visibleClusters",
    ].map((published) => graph.published(published) as GraphBuffer);
    const draws = graph.published("icicle.drawBuckets");
    // The Draw Bucket bases cull wrote this frame.
    const offsets = tier === "T0" ? graph.importBuffer(`${name}.bases`, bases.buffer) : undefined;
    const shading = shadingOf(graph, context, pass);
    const reads = [
      [buffers[0], "uniform"],
      ...buffers.slice(1).map((b) => [b, "storage"]),
      [draws, "indirect"],
      ...(offsets ? [[offsets, "uniform"]] : []),
      ...shading.reads,
    ] as Access[];
    graph.rasterPass(name, { color, depth, reads }, (encoder, r) => {
      const group = device.createBindGroup({
        layout: drawLayout,
        entries: [
          ...buffers.map((handle, binding) => ({
            binding,
            resource: { buffer: r.buffer(handle) },
          })),
          ...(offsets ? [{ binding: 5, resource: { buffer: r.buffer(offsets), size: 16 } }] : []),
        ],
      });
      shading.bind(encoder, r);
      const specs = drawOrder.map((b) => materials.drawBucketSpecs[b] as DrawBucketSpec);
      const first = revealed ? specs.length : 0;
      const ready = specs.map((spec) =>
        spec.passId === pass.id ? (pipeline ?? pipelineOf(spec))?.pipeline : undefined,
      );
      for (let slot = 0; slot < specs.length; ) {
        const current = ready[slot];
        if (!current) {
          slot++;
          continue;
        }
        // Draw Buckets on one pipeline sit in adjacent slots and go out as one multi-draw where
        // the tier has it; below T2 that is a draw each, so each is counted on its own.
        let count = 1;
        while (tier === "T2" && ready[slot + count] === current) count++;
        for (const spec of specs.slice(slot, slot + count)) r.drawBucket(spec.key);
        encoder.setPipeline(current);
        const base = offsetAlignment * (first + (drawOrder[slot] as number));
        encoder.setBindGroup(0, group, offsets ? [base] : []);
        session.multiDrawIndirect(encoder, r.buffer(draws), 16 * (first + slot), count);
        slot += count;
      }
    });
  }

  const shadow: ViewFeature = {
    id: path.features.shadow,
    after: [path.features.cull],
    publishes: ["icicle.shadowMap"],
    setup(graph, context) {
      const depth = graph.createTexture("icicle.shadowMap", {
        format: "depth32float",
        size: [shadowMapSize, shadowMapSize],
        clear: 0,
      });
      const name = passName(path.features.shadow);
      if (frame.castShadows === false) {
        graph.rasterPass(name, { depth }, () => {});
      } else {
        drawBucketsOf(graph, context, { name, draws: shadowMaterialPass, depth });
      }
      graph.publish("icicle.shadowMap", depth);
    },
  };

  const raster: ViewFeature = {
    id: path.features.raster,
    after: [path.features.shadow],
    publishes: [...Object.keys(path.raster.targets), "icicle.sceneDepth", "icicle.hzb"],
    setup(graph, context) {
      const size = viewSize(cameraView(context));
      const depth = graph.createTexture("icicle.sceneDepth", {
        format: "depth32float",
        size,
        clear: 0,
      });
      const targets = Object.entries(path.raster.targets).map(
        ([target, format]) => [target, graph.createTexture(target, { format, size })] as const,
      );
      const name = passName(path.features.raster);
      const pass = { draws: prepassMaterialPass, color: targets.map(([, t]) => t), depth };
      drawBucketsOf(graph, context, { ...pass, name });
      // None when a Plugin's Render Feature culls in place of the path's own.
      const pass1 = culled.get(context);
      if (pass1) {
        culler.setupMidHzbAndPass2(graph, pass1.frame, pass1.state, depth);
        drawBucketsOf(graph, context, { ...pass, name: `${name}_pass2` }, true);
        culler.setupFinalHzb(graph, pass1.state, depth);
        graph.publish("icicle.hzb", pass1.state.currentHzb);
      }
      for (const [target, texture] of targets) graph.publish(target, texture);
      graph.publish("icicle.sceneDepth", depth);
    },
  };

  const outline: ViewFeature = {
    id: path.features.outline,
    after: [path.features.shade],
    before: ["icicle.tonemap"],
    setup(graph, context) {
      if (viewMode(context.id) === "wireframe") return;
      drawBucketsOf(graph, context, {
        name: passName(path.features.outline),
        draws: outlineMaterialPass,
        color: [graph.published("icicle.sceneColor"), graph.published("icicle.sceneId")],
        depth: graph.published("icicle.sceneDepth"),
      });
    },
  };

  const drawBuckets = (): DrawBucketState[] => {
    const room = capacities();
    return materials.drawBucketSpecs.flatMap((spec, b) => {
      const pipeline = pipelineOf(spec);
      if (!pipeline) return [];
      const { status, diagnostics } = pipeline;
      return [{ drawBucket: spec.key, status, diagnostics, capacity: room[b] ?? 0 }];
    });
  };

  return {
    materials,
    shadingLayouts,
    rasterLayout,
    cull,
    shadow,
    raster,
    outline,
    viewMode,
    link,
    linkModel,
    shading: (graph, context) => shadingOf(graph, context, opaqueMaterialPass),
    draw: (graph, context, pass) => drawBucketsOf(graph, context, pass),
    drawBuckets,
    readClusterStats: (viewId) => culler.readStats(viewId),
    readPageFeedback: (viewId) => culler.readPageFeedback(viewId),
    async ready() {
      drawBuckets();
      await culler.ready();
    },
  };
}

import type { Nullable, Optional } from "@icicle-engine/types";
import { orderFeatures } from "./feature-order.ts";
import { type FrameStatsCollector, recordFrame, type TimedPassInfo } from "./frame-stats.ts";
import type { GpuSession } from "./gpu-session.ts";
import type { PipelineStatus, ShaderDiagnostic } from "./pipeline-cache.ts";

/** An opaque, unversioned handle to a texture in one frame's Render Graph. */
export interface GraphTexture {
  readonly type: "texture";
  readonly index: number;
}

/** An opaque, unversioned handle to a buffer in one frame's Render Graph. */
export interface GraphBuffer {
  readonly type: "buffer";
  readonly index: number;
}

export type GraphResource = GraphTexture | GraphBuffer;

/** Published Resource names and their handle types; plugins add entries by declaration merging. */
// biome-ignore lint/suspicious/noEmptyInterface: filled in by declaration merging
export interface PublishedResources {}

export type TextureUsage = "sampled" | "storage" | "copy-src" | "copy-dst" | "attachment";
export type BufferUsage =
  | "uniform"
  | "storage"
  | "vertex"
  | "index"
  | "indirect"
  | "copy-src"
  | "copy-dst";
/** One declared use of a resource by a pass; `storage` in `writes` means read-write. */
export type Access = readonly [GraphTexture, TextureUsage] | readonly [GraphBuffer, BufferUsage];

export interface TextureDescriptor {
  readonly format: GPUTextureFormat;
  /** Width, height and array layers, 1 when omitted; the View's size when omitted whole. */
  readonly size?:
    | readonly [width: number, height: number]
    | readonly [width: number, height: number, layers: number];
  /** Number of mip levels; 1 when omitted. */
  readonly mipLevelCount?: Optional<number>;
  /** The value the first pass rendering to it clears it to; zero, or depth 1, when omitted. */
  readonly clear?: GPUColor | number;
}

export interface PassDeclaration {
  readonly reads?: readonly Access[];
  readonly writes?: readonly Access[];
}

export interface RasterPassDeclaration extends PassDeclaration {
  readonly color?: readonly GraphTexture[];
  readonly depth?: GraphTexture;
  /** Attaches `depth` read-only, omitting load/store ops so the same pass can also sample it. */
  readonly depthReadOnly?: Optional<boolean>;
}

/** The GPU objects behind a pass's declared resources, valid while the pass encodes. */
export interface PassResources {
  readonly device: GPUDevice;
  texture(handle: GraphTexture): GPUTexture;
  buffer(handle: GraphBuffer): GPUBuffer;
  /**
   * Counts the pass's later draw calls, in the Graph Snapshot, under this Draw Bucket key. Keys named
   * with no draw between share the next draws, as when one multi-draw covers several Draw Buckets.
   */
  drawBucket(key: string): void;
}

export interface ViewContext {
  readonly id: string;
  /** The View as the caller gave it to `render`, with whatever else it carries. */
  readonly view: View;
  readonly width: number;
  readonly height: number;
  /** The View's target, a Graph Output. */
  readonly target: GraphTexture;
  readonly options: Readonly<Record<string, unknown>>;
}

/** A resource carried across frames, and what goes with it. */
export interface History<R extends GraphResource, S> {
  /** What `current` held at the end of the last advancing frame; meaningless while `state` is undefined. */
  readonly previous: R;
  /** This frame's contents, a Graph Output; a redraw's are dropped with it. */
  readonly current: R;
  /**
   * The `state` of the frame that wrote `previous`, such as the matrices it drew with. Undefined
   * when the last advancing frame did not use this history at this size and format, or no pass
   * that writes it recorded a draw, dispatch or copy, as while its pipeline compiles.
   */
  readonly state: Optional<S>;
}

/** What a Render Feature uses to add resources and passes to one View of the frame. */
export interface GraphBuilder {
  /**
   * Whether the next frame starts from this one. False for a redraw of the last advancing frame,
   * such as a capture's: it reads the history that frame read and leaves nothing behind.
   */
  readonly advances: boolean;
  /** A transient texture: the graph creates it with the usage its passes declare, and pools it. */
  createTexture(name: string, descriptor: TextureDescriptor): GraphTexture;
  /** A transient buffer: the graph creates it with the usage its passes declare, and pools it. */
  createBuffer(name: string, descriptor: { readonly size: number }): GraphBuffer;
  /**
   * A transient buffer the size of `data`, which fills it before any pass of this frame reads it,
   * such as a pass's uniforms. `data` is read when the frame executes.
   */
  uploadBuffer(name: string, data: ArrayBuffer | ArrayBufferView<ArrayBuffer>): GraphBuffer;
  /** A texture the caller owns, such as a canvas texture or an image another system keeps. */
  importTexture(name: string, texture: GPUTexture): GraphTexture;
  /** A buffer the caller owns, such as an instance pool or a read-back buffer. */
  importBuffer(name: string, buffer: GPUBuffer): GraphBuffer;
  /** A texture or buffer carried across frames, with the `state` that goes with it. */
  history<S = true>(
    name: string,
    descriptor: TextureDescriptor,
    state?: S,
  ): History<GraphTexture, S>;
  history<S = true>(
    name: string,
    descriptor: { readonly size: number },
    state?: S,
  ): History<GraphBuffer, S>;
  /**
   * What this feature keeps for this View under `name` from frame to frame, such as a buffer that
   * grows: made when it keeps none, and destroyed after the first advancing frame in which it does
   * not ask for it, or with the graph.
   */
  perView<T extends { destroy(): void }>(name: string, create: () => T): T;
  /** Marks a resource as a Graph Output, so the passes it depends on are not culled. */
  output(resource: GraphResource): void;
  publish(name: string, resource: GraphResource): void;
  /** A resource another feature published in this View, or in an earlier `view`. */
  published<K extends keyof PublishedResources>(name: K, view?: string): PublishedResources[K];
  published(name: string, view?: string): GraphResource;
  /**
   * `published`, or undefined where no enabled feature publishes `name` this frame; throws, as
   * `published` does, when one that publishes it has yet to run.
   */
  tryPublished<K extends keyof PublishedResources>(
    name: K,
    view?: string,
  ): Optional<PublishedResources[K]>;
  tryPublished(name: string, view?: string): Optional<GraphResource>;
  rasterPass(
    name: string,
    declaration: RasterPassDeclaration,
    execute: (pass: GPURenderPassEncoder, resources: PassResources) => void,
  ): void;
  computePass(
    name: string,
    declaration: PassDeclaration,
    execute: (pass: GPUComputePassEncoder, resources: PassResources) => void,
  ): void;
  /** A pass for copy commands, recorded directly on the frame's command encoder. */
  copyPass(
    name: string,
    declaration: PassDeclaration,
    execute: (encoder: GPUCommandEncoder, resources: PassResources) => void,
  ): void;
  /**
   * An external GPU pass (such as a native upscaler): flushes prior encoded commands, invokes
   * `execute` directly against the declared resources, and resumes on a fresh command encoder.
   */
  externalPass(
    name: string,
    declaration: PassDeclaration,
    execute: (resources: PassResources) => void,
  ): void;
}

interface FeatureBase {
  readonly id: string;
  /** Feature ids this one runs before. */
  readonly before?: readonly string[];
  /** Feature ids this one runs after. */
  readonly after?: readonly string[];
  /** The Published Resource names this feature publishes wherever it runs. */
  readonly publishes?: readonly string[];
}

/** A Render Feature that runs once per View whose Render Path enables it. */
export interface ViewFeature extends FeatureBase {
  readonly scope?: "view";
  /** Adds this feature's resources and passes to one View; runs every frame. */
  setup(graph: GraphBuilder, view: ViewContext): void;
}

/**
 * A Render Feature that runs once per frame, before every View, such as work that all Views
 * share. Its passes and resources are named under `frame/`, and every View can read what it
 * publishes.
 */
export interface FrameFeature extends FeatureBase {
  readonly scope: "frame";
  /** Adds this feature's resources and passes to the frame; runs every frame. */
  setup(graph: GraphBuilder): void;
}

export type RenderFeature = ViewFeature | FrameFeature;

/** The features one View runs, as data; their order comes from their anchors and registration order. */
export interface RenderPath {
  readonly id: string;
  readonly features: readonly string[];
  readonly options?: Readonly<Record<string, unknown>>;
}

export interface View {
  readonly id: string;
  readonly path: RenderPath;
  readonly target: GPUTexture;
  /** The value its first pass rendering to the target clears the target to; it loads it when omitted. */
  readonly clear?: GPUColor;
  /** Views on the same target whose place relative to this one a tie-break decided. */
  readonly ties?: readonly string[];
}

export interface RenderGraphOptions {
  /** Every registered Render Feature, in registration order. */
  readonly features: readonly RenderFeature[];
  /** Registered feature ids that never run, whatever a Render Path names. */
  readonly disable?: readonly string[];
  /**
   * Checks each frame's declarations against WebGPU's usage rules before encoding, and each pass's
   * resource lookups against its declarations, throwing errors that name the pass and resource.
   * On by default; production builds turn it off.
   */
  readonly validate?: boolean;
}

export interface RenderFrameOptions {
  readonly stats?: Optional<FrameStatsCollector>;
  readonly step?: Optional<number>;
  /** False to redraw the last advancing frame, as `GraphBuilder.advances` describes; true by default. */
  readonly advances?: Optional<boolean>;
}

export interface RenderGraph {
  /**
   * Builds, compiles and executes one frame covering `views`, in order; `frame` optionally records
   * Frame Stats, keeps a GPU Frame Profile under `step`, or makes it a redraw.
   */
  render(views: readonly View[], frame?: RenderFrameOptions): void;
  /** The Graph Snapshot of the last rendered frame. */
  snapshot(): GraphSnapshot;
  /** Destroys what its features keep for their Views; its textures and buffers go with the GPU Session. */
  dispose(): void;
}

export type PassKind = "raster" | "compute" | "copy" | "external";

export interface SnapshotAccess {
  readonly resource: string;
  readonly usage: TextureUsage | BufferUsage | "attachment";
  readonly access: "read" | "write";
  readonly load?: GPULoadOp;
  readonly store?: GPUStoreOp;
}

export interface SnapshotPass {
  readonly id: string;
  readonly kind: PassKind;
  readonly feature: string;
  readonly view: string;
  /** Why the pass was culled, or null when it ran. */
  readonly culled: Nullable<string>;
  readonly accesses: readonly SnapshotAccess[];
  /** Draw and dispatch calls the pass encoded in the last frame. */
  readonly draws: number;
  readonly dispatches: number;
  /** Draw calls per Draw Bucket the pass named; absent when it named none. */
  readonly drawBuckets?: Readonly<Record<string, number>>;
}

export interface SnapshotResource {
  readonly name: string;
  readonly kind: "transient" | "imported" | "history";
  readonly type: "texture" | "buffer";
  readonly format?: GPUTextureFormat;
  /** Width and height of a texture, byte size of a buffer. */
  readonly size: readonly number[];
  /** The GPU usage flags it has, or its passes need. */
  readonly usage: readonly string[];
  readonly output: boolean;
  /** The first and last pass that use it, or null when no pass that ran uses it. */
  readonly lifetime: Nullable<{ readonly first: string; readonly last: string }>;
  /** Its slot in the cross-frame pool, or null when the graph does not pool it. */
  readonly poolSlot: Nullable<number>;
}

export interface SnapshotView {
  readonly id: string;
  readonly path: string;
  /** The features the View ran, in order. */
  readonly features: readonly string[];
  /** Present when the View's order on its target was a tie, which the caller broke. */
  readonly ties?: readonly string[];
}

/** A pipeline of the GPU Session; a Draw Bucket's is keyed by the Draw Bucket and Capability Tier. */
export interface SnapshotPipeline {
  readonly status: PipelineStatus;
  /** Why it failed; absent when there is nothing to say. */
  readonly diagnostics?: readonly ShaderDiagnostic[];
}

/** A compiled frame as deterministic JSON data: what ran, in which order, on which resources. */
export interface GraphSnapshot {
  /** Changes exactly when the frame's structure does; frames with equal hashes share one compile. */
  readonly hash: string;
  readonly tier: string;
  /** The GPU Session's `generation`: 1 for the App's first device, one more after each device loss. */
  readonly generation: number;
  /** The frame-scoped features that ran, in order, before every View. */
  readonly frameFeatures: readonly string[];
  readonly views: readonly SnapshotView[];
  readonly passes: readonly SnapshotPass[];
  readonly resources: readonly SnapshotResource[];
  /** Every pipeline requested so far, by key, with its status and, unless it is ready, why. */
  readonly pipelines: Readonly<Record<string, SnapshotPipeline>>;
}

interface ResourceNode {
  readonly name: string;
  readonly type: "texture" | "buffer";
  readonly kind: "transient" | "imported" | "history";
  /** For a history, the name the pair shares and whether this is the previous frame's. */
  readonly history?: { readonly name: string; readonly previous: boolean };
  readonly format?: GPUTextureFormat;
  readonly size: readonly number[];
  readonly mipLevelCount?: Optional<number>;
  readonly clear?: GPUColor | number;
  /** The usage flags an imported resource was created with. */
  readonly usage: number;
  output: boolean;
  readonly object?: GPUTexture | GPUBuffer;
}

type Usage = TextureUsage | BufferUsage | "attachment";

interface AccessNode {
  readonly resource: number;
  readonly usage: Usage;
  readonly write: boolean;
}

interface PassNode {
  readonly id: string;
  readonly kind: PassKind;
  readonly feature: string;
  readonly view: string;
  readonly accesses: readonly AccessNode[];
  readonly color: readonly number[];
  readonly depth?: number;
  readonly depthReadOnly?: Optional<boolean>;
  // biome-ignore lint/suspicious/noExplicitAny: each pass kind hands its execute its own encoder type
  readonly execute: (encoder: any, resources: PassResources) => void;
}

interface Frame {
  frameFeatures: string[];
  readonly views: SnapshotView[];
  readonly resources: ResourceNode[];
  readonly passes: PassNode[];
  /** Each history's `state`, by name. */
  readonly states: Map<string, unknown>;
  /** The keys of what its features keep for its Views. */
  readonly kept: Set<string>;
}

/** The two resources of a history, which swap roles as each advancing frame that used them ends. */
interface HistoryPair {
  /** The descriptor both have. */
  readonly key: string;
  usage: number;
  objects: (GPUTexture | GPUBuffer)[];
  /** Which of `objects` holds the previous frame. */
  flip: number;
  /** The `state` that goes with the previous frame. */
  state: unknown;
  /** Set by the last advancing frame, until the next: the `state` its `current` ended with. */
  next: Optional<{ readonly state: unknown }>;
}

interface FrameShape {
  readonly frameFeatures: readonly string[];
  readonly views: readonly SnapshotView[];
  readonly resources: readonly Omit<ResourceNode, "object">[];
  readonly passes: readonly Omit<PassNode, "execute">[];
}

function arrayEqual<T>(a: Optional<readonly T[]>, b: Optional<readonly T[]>): boolean {
  if (a === b) return true;
  if (!a || !b || a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
  return true;
}

function clearEqual(a: Optional<GPUColor | number>, b: Optional<GPUColor | number>): boolean {
  if (a === undefined || b === undefined) return a === b;
  if (typeof a !== "object" || typeof b !== "object") return a === b;
  if (Array.isArray(a) || Array.isArray(b)) {
    return Array.isArray(a) && Array.isArray(b) && arrayEqual(a, b);
  }
  if (Symbol.iterator in a || Symbol.iterator in b) return false;
  const da = a as GPUColorDict;
  const db = b as GPUColorDict;
  return da.r === db.r && da.g === db.g && da.b === db.b && da.a === db.a;
}

function framesEqual(a: FrameShape, b: Frame): boolean {
  if (!arrayEqual(a.frameFeatures, b.frameFeatures)) return false;
  if (a.views.length !== b.views.length) return false;
  for (let i = 0; i < a.views.length; i++) {
    const va = a.views[i] as SnapshotView;
    const vb = b.views[i] as SnapshotView;
    if (
      va.id !== vb.id ||
      va.path !== vb.path ||
      !arrayEqual(va.features, vb.features) ||
      !arrayEqual(va.ties, vb.ties)
    ) {
      return false;
    }
  }
  if (a.resources.length !== b.resources.length) return false;
  for (let i = 0; i < a.resources.length; i++) {
    const ra = a.resources[i] as Omit<ResourceNode, "object">;
    const rb = b.resources[i] as ResourceNode;
    if (
      ra.name !== rb.name ||
      ra.type !== rb.type ||
      ra.kind !== rb.kind ||
      ra.format !== rb.format ||
      ra.mipLevelCount !== rb.mipLevelCount ||
      ra.usage !== rb.usage ||
      ra.output !== rb.output ||
      (ra.history === undefined) !== (rb.history === undefined) ||
      (ra.history !== undefined &&
        rb.history !== undefined &&
        (ra.history.name !== rb.history.name || ra.history.previous !== rb.history.previous)) ||
      !arrayEqual(ra.size, rb.size) ||
      !clearEqual(ra.clear, rb.clear)
    ) {
      return false;
    }
  }
  if (a.passes.length !== b.passes.length) return false;
  for (let i = 0; i < a.passes.length; i++) {
    const pa = a.passes[i] as Omit<PassNode, "execute">;
    const pb = b.passes[i] as PassNode;
    if (
      pa.id !== pb.id ||
      pa.kind !== pb.kind ||
      pa.feature !== pb.feature ||
      pa.view !== pb.view ||
      pa.depth !== pb.depth ||
      pa.depthReadOnly !== pb.depthReadOnly ||
      pa.accesses.length !== pb.accesses.length ||
      !arrayEqual(pa.color, pb.color)
    ) {
      return false;
    }
    for (let j = 0; j < pa.accesses.length; j++) {
      const aa = pa.accesses[j] as AccessNode;
      const ab = pb.accesses[j] as AccessNode;
      if (aa.resource !== ab.resource || aa.usage !== ab.usage || aa.write !== ab.write) {
        return false;
      }
    }
  }
  return true;
}

function cloneClear(clear: GPUColor | number): GPUColor | number {
  if (typeof clear !== "object") return clear;
  if (Array.isArray(clear)) return [...clear];
  if (Symbol.iterator in clear) return clear;
  const d = clear as GPUColorDict;
  return { r: d.r, g: d.g, b: d.b, a: d.a };
}

function captureShape(frame: Frame): FrameShape {
  // Drop transient GPU handles and pass closures so cached shapes never retain frame objects.
  return {
    frameFeatures: frame.frameFeatures,
    views: frame.views.map((v) => (v.ties ? { ...v, ties: [...v.ties] } : v)),
    resources: frame.resources.map(({ object: _, clear, size, ...rest }) => ({
      ...rest,
      size: [...size],
      ...(clear !== undefined ? { clear: cloneClear(clear) } : {}),
    })),
    passes: frame.passes.map(({ execute: _, ...rest }) => rest),
  };
}

interface Compiled {
  readonly live: readonly boolean[];
  readonly usage: readonly number[];
  /** Per pass, the load and store op of each attachment, color first; undefined for read-only depth. */
  readonly ops: readonly (readonly Optional<readonly [GPULoadOp, GPUStoreOp]>[])[];
  readonly poolKey: readonly Optional<string>[];
  readonly poolSlot: readonly number[];
  readonly snapshot: Omit<GraphSnapshot, "pipelines">;
}

const textureFlags: Partial<Record<Usage, number>> = {
  "copy-src": 0x01,
  "copy-dst": 0x02,
  sampled: 0x04,
  storage: 0x08,
  attachment: 0x10,
};
const textureFlagNames = [
  "COPY_SRC",
  "COPY_DST",
  "TEXTURE_BINDING",
  "STORAGE_BINDING",
  "RENDER_ATTACHMENT",
  "TRANSIENT_ATTACHMENT",
];
const bufferFlags: Partial<Record<Usage, number>> = {
  "copy-src": 0x04,
  "copy-dst": 0x08,
  index: 0x10,
  vertex: 0x20,
  uniform: 0x40,
  storage: 0x80,
  indirect: 0x100,
};
const bufferFlagNames = [
  "MAP_READ",
  "MAP_WRITE",
  "COPY_SRC",
  "COPY_DST",
  "INDEX",
  "VERTEX",
  "UNIFORM",
  "STORAGE",
  "INDIRECT",
  "QUERY_RESOLVE",
];

const flagNames = (flags: number, names: readonly string[]): string[] =>
  names.filter((_, bit) => flags & (1 << bit));

/** Copies all of `from` into `to`, both as `r` describes. */
function copyWhole(
  encoder: GPUCommandEncoder,
  r: ResourceNode,
  from: GPUTexture | GPUBuffer,
  to: GPUTexture | GPUBuffer,
): void {
  if (r.type === "buffer") {
    encoder.copyBufferToBuffer(from as GPUBuffer, to as GPUBuffer);
    return;
  }
  const [width = 1, height = 1, layers = 1] = r.size;
  for (let mipLevel = 0; mipLevel < (r.mipLevelCount ?? 1); mipLevel++) {
    encoder.copyTextureToTexture(
      { texture: from as GPUTexture, mipLevel },
      { texture: to as GPUTexture, mipLevel },
      [Math.max(1, width >> mipLevel), Math.max(1, height >> mipLevel), layers],
    );
  }
}

const culledReason = "no Graph Output depends on its writes";

/** 32-bit FNV-1a of `text`, as 8 hex digits. */
function fnv1a(text: string): string {
  let hash = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) hash = Math.imul(hash ^ text.charCodeAt(i), 0x01000193);
  return (hash >>> 0).toString(16).padStart(8, "0");
}

/** Creates the Render Graph that builds, compiles and executes each frame on `session`'s device. */
export function createRenderGraph(session: GpuSession, options: RenderGraphOptions): RenderGraph {
  const { device } = session;
  const { validate = true } = options;
  const features = orderFeatures(options.features);
  const disabled = new Set(options.disable);
  for (const id of disabled) {
    if (!features.some((f) => f.id === id)) {
      throw new Error(`No Render Feature "${id}" is registered`);
    }
  }
  const transientAttachment = globalThis.GPUTextureUsage?.TRANSIENT_ATTACHMENT ?? 0;
  // Pooled transients by descriptor; slot i of a key is the i-th transient with that descriptor.
  const pool = new Map<string, (GPUTexture | GPUBuffer)[]>();
  const histories = new Map<string, HistoryPair>();
  const kept = new Map<string, { destroy(): void }>();
  const historyKey = (r: Pick<ResourceNode, "type" | "format" | "size" | "mipLevelCount">) =>
    JSON.stringify([r.type, r.format, r.size, r.mipLevelCount ?? 1]);
  let cached: Optional<{ shape: FrameShape; compiled: Compiled }>;
  let last: Optional<{ compiled: Compiled; counts: readonly PassCount[] }>;

  function build(views: readonly View[], advances: boolean): Frame {
    const frame: Frame = {
      frameFeatures: [],
      views: [],
      resources: [],
      passes: [],
      states: new Map(),
      kept: new Set(),
    };
    const texture = (node: Omit<ResourceNode, "type">): GraphTexture => ({
      type: "texture",
      index: frame.resources.push({ ...node, type: "texture" }) - 1,
    });
    const buffer = (node: Omit<ResourceNode, "type">): GraphBuffer => ({
      type: "buffer",
      index: frame.resources.push({ ...node, type: "buffer" }) - 1,
    });
    const imported = (name: string, object: GPUTexture): Omit<ResourceNode, "type"> => ({
      name,
      kind: "imported",
      format: object.format,
      size: [object.width, object.height],
      usage: object.usage,
      output: false,
      object,
    });
    // Published Resources, enabled features, and those of them yet to run, by scope: each View id, and "frame".
    const publishedIn = new Map<string, Map<string, GraphResource>>();
    const enabledIn = new Map<string, readonly RenderFeature[]>(
      views.map(({ id, path }) => [
        id,
        features.filter(
          (f) => !disabled.has(f.id) && f.scope !== "frame" && path.features.includes(f.id),
        ),
      ]),
    );
    enabledIn.set(
      "frame",
      features.filter((f) => !disabled.has(f.id) && f.scope === "frame"),
    );
    const pendingIn = new Map([...enabledIn].map(([id, enabled]) => [id, new Set(enabled)]));
    /** Runs the setup of one scope's enabled features; returns their ids. */
    const scope = (scopeId: string, context: Optional<ViewContext>): string[] => {
      const publishedHere = new Map<string, GraphResource>();
      publishedIn.set(scopeId, publishedHere);
      const enabled = enabledIn.get(scopeId) ?? [];
      for (const feature of enabled) {
        pendingIn.get(scopeId)?.delete(feature);
        const pass = (
          name: string,
          kind: PassKind,
          d: RasterPassDeclaration,
          execute: PassNode["execute"],
        ): void => {
          const color = (d.color ?? []).map((h) => h.index);
          const depthReadOnly = Boolean(d.depth && d.depthReadOnly);
          frame.passes.push({
            id: `${scopeId}/${name}`,
            kind,
            feature: feature.id,
            view: scopeId,
            accesses: [
              ...color.map((resource) => ({
                resource,
                usage: "attachment" as const,
                write: true,
              })),
              ...(d.depth
                ? [
                    {
                      resource: d.depth.index,
                      usage: "attachment" as const,
                      write: !depthReadOnly,
                    },
                  ]
                : []),
              ...(d.reads ?? []).map(([h, usage]) => ({ resource: h.index, usage, write: false })),
              ...(d.writes ?? []).map(([h, usage]) => ({ resource: h.index, usage, write: true })),
            ],
            color,
            ...(d.depth ? { depth: d.depth.index } : {}),
            ...(depthReadOnly ? { depthReadOnly: true } : {}),
            execute,
          });
        };
        const owned = (name: string, d: TextureDescriptor) => {
          const size = d.size ?? (context && [context.width, context.height]);
          if (!size) throw new Error(`Texture "${scopeId}/${name}" needs a size outside a View`);
          return {
            name: `${scopeId}/${name}`,
            kind: "transient" as const,
            format: d.format,
            size,
            ...(d.mipLevelCount !== undefined && d.mipLevelCount > 1
              ? { mipLevelCount: d.mipLevelCount }
              : {}),
            ...(d.clear === undefined ? {} : { clear: d.clear }),
            usage: 0,
            output: false,
          };
        };
        const publishing = (name: string) => (f: RenderFeature) =>
          f.publishes?.includes(name) ?? false;
        const tryPublished = (name: string, fromScope = scopeId): Optional<GraphResource> => {
          const resource =
            publishedIn.get(fromScope)?.get(name) ??
            (fromScope === scopeId ? publishedIn.get("frame")?.get(name) : undefined);
          if (resource) return resource;
          const later = [...(pendingIn.get(fromScope) ?? [])].find(publishing(name));
          if (!later) return undefined;
          const reads = `Render Feature "${feature.id}" reads "${name}"`;
          throw new Error(
            fromScope === scopeId
              ? `${reads} before "${later.id}" publishes it; anchor it after "${later.id}"`
              : `${reads} of View "${fromScope}" before "${later.id}" publishes it there; render View "${fromScope}" earlier`,
          );
        };
        const published = (name: string, fromScope = scopeId): GraphResource => {
          const resource = tryPublished(name, fromScope);
          if (resource) return resource;
          const reads = `Render Feature "${feature.id}" reads "${name}"`;
          const publishers = features.filter(publishing(name));
          const scopeOf = (f: RenderFeature) => (f.scope === "frame" ? "frame" : fromScope);
          const ran = publishers.find(
            (f) => f !== feature && enabledIn.get(scopeOf(f))?.includes(f),
          );
          if (ran) {
            throw new Error(
              `${reads}, which "${ran.id}" did not publish in View "${scopeOf(ran)}" this frame`,
            );
          }
          const [publisher] = publishers;
          if (!publisher) throw new Error(`${reads}, which no Render Feature publishes`);
          throw new Error(
            `${reads}, but "${publisher.id}", which publishes it, is disabled in View "${scopeOf(publisher)}"`,
          );
        };
        const ownedBuffer = (name: string, d: { readonly size: number }) => ({
          name: `${scopeId}/${name}`,
          kind: "transient" as const,
          size: [d.size],
          usage: 0,
          output: false,
        });
        const history = (
          name: string,
          d: TextureDescriptor | { readonly size: number },
          state: unknown = true,
        ): History<GraphResource, unknown> => {
          const isBuffer = typeof d.size === "number";
          const add: (node: Omit<ResourceNode, "type">) => GraphResource = isBuffer
            ? buffer
            : texture;
          const node = {
            ...(isBuffer
              ? ownedBuffer(name, d as { size: number })
              : owned(name, d as TextureDescriptor)),
            kind: "history" as const,
          };
          const pair = histories.get(node.name);
          const key = historyKey({ ...node, type: isBuffer ? "buffer" : "texture" });
          frame.states.set(node.name, state);
          return {
            previous: add({
              ...node,
              name: `${node.name} (previous)`,
              history: { name: node.name, previous: true },
            }),
            current: add({
              ...node,
              output: true,
              history: { name: node.name, previous: false },
            }),
            state: pair?.key === key ? pair.state : undefined,
          };
        };
        const graph: GraphBuilder = {
          advances,
          createTexture: (name, d) => texture(owned(name, d)),
          history: history as GraphBuilder["history"],
          createBuffer: (name, d) => buffer(ownedBuffer(name, d)),
          uploadBuffer(name, data) {
            const uploaded = graph.createBuffer(name, { size: data.byteLength });
            graph.copyPass(name, { writes: [[uploaded, "copy-dst"]] }, (_, r) =>
              device.queue.writeBuffer(r.buffer(uploaded), 0, data),
            );
            return uploaded;
          },
          importTexture: (name, object) => texture(imported(`${scopeId}/${name}`, object)),
          importBuffer: (name, object) =>
            buffer({
              name: `${scopeId}/${name}`,
              kind: "imported",
              size: [object.size],
              usage: object.usage,
              output: false,
              object,
            }),
          perView<T extends { destroy(): void }>(name: string, create: () => T): T {
            const key = `${scopeId}/${feature.id}/${name}`;
            const object = (kept.get(key) as Optional<T>) ?? create();
            kept.set(key, object);
            frame.kept.add(key);
            return object;
          },
          output(resource) {
            (frame.resources[resource.index] as ResourceNode).output = true;
          },
          publish(name, resource) {
            if (!feature.publishes?.includes(name)) {
              throw new Error(
                `Render Feature "${feature.id}" publishes "${name}" without declaring it in \`publishes\``,
              );
            }
            publishedHere.set(name, resource);
          },
          published: published as GraphBuilder["published"],
          tryPublished: tryPublished as GraphBuilder["tryPublished"],
          rasterPass: (name, d, execute) => pass(name, "raster", d, execute),
          computePass: (name, d, execute) => pass(name, "compute", d, execute),
          copyPass: (name, d, execute) => pass(name, "copy", d, execute),
          externalPass: (name, d, execute) =>
            pass(name, "external", d, (_encoder, resources) => execute(resources)),
        };
        if (feature.scope === "frame") feature.setup(graph);
        else feature.setup(graph, context as ViewContext);
      }
      return enabled.map((f) => f.id);
    };
    frame.frameFeatures = scope("frame", undefined);
    for (const view of views) {
      if (view.id === "frame") throw new Error('"frame" is reserved and cannot be a View id');
      const missing = view.path.features.find((id) => !features.some((f) => f.id === id));
      if (missing !== undefined) {
        throw new Error(
          `Render Path "${view.path.id}" names unregistered Render Feature "${missing}"`,
        );
      }
      const target = texture({
        ...imported(`${view.id}/target`, view.target),
        output: true,
        ...(view.clear && { clear: view.clear }),
      });
      const context: ViewContext = {
        id: view.id,
        view,
        width: view.target.width,
        height: view.target.height,
        target,
        options: view.path.options ?? {},
      };
      frame.views.push({
        id: view.id,
        path: view.path.id,
        features: scope(view.id, context),
        ...(view.ties && { ties: view.ties }),
      });
    }
    return frame;
  }

  function compile(frame: Frame, key: string): Compiled {
    const { resources, passes } = frame;
    // Walk back from the Graph Outputs: a pass runs only if an output or a later running pass
    // needs a resource it writes. Handles are unversioned, so anything a running pass touches
    // stays needed by the passes before it.
    const needed = resources.map((r) => r.output);
    const live = passes.map(() => false);
    for (let i = passes.length - 1; i >= 0; i--) {
      const accesses = (passes[i] as PassNode).accesses;
      if (!accesses.some((a) => a.write && needed[a.resource])) continue;
      live[i] = true;
      for (const a of accesses) needed[a.resource] = true;
    }
    const first: Optional<number>[] = [];
    const lastUse: number[] = [];
    const usage = resources.map((r) => r.usage);
    passes.forEach((p, i) => {
      if (!live[i]) return;
      for (const a of p.accesses) {
        const r = resources[a.resource] as ResourceNode;
        first[a.resource] ??= i;
        lastUse[a.resource] = i;
        const flag = (r.type === "texture" ? textureFlags : bufferFlags)[a.usage] ?? 0;
        if (r.kind !== "imported") usage[a.resource] = (usage[a.resource] ?? 0) | flag;
        else if (validate && !(r.usage & flag)) {
          const names = r.type === "texture" ? textureFlagNames : bufferFlagNames;
          throw new Error(
            `Pass "${p.id}" uses "${r.name}" as ${a.usage}, but it was created without ${flagNames(flag, names)[0]}`,
          );
        }
      }
      // Compute and external passes manage their own sub-pass / native synchronization scopes.
      if (validate && p.kind !== "compute" && p.kind !== "external") {
        checkUsageScope(p, resources);
      }
    });
    // Each frame swaps the two resources of a history, so both need the usage of either.
    const historyUsage = new Map<string, number>();
    resources.forEach((r, i) => {
      if (r.history)
        historyUsage.set(r.history.name, (historyUsage.get(r.history.name) ?? 0) | (usage[i] ?? 0));
    });
    resources.forEach((r, i) => {
      if (r.history) usage[i] = historyUsage.get(r.history.name) ?? 0;
    });
    // A graph-owned texture, or an imported one given a clear value, is cleared by its first pass;
    // a transient is kept only while a later pass or an output needs it.
    const ops = passes.map((p, i) => [
      ...p.color.map((r): readonly [GPULoadOp, GPUStoreOp] => {
        const node = resources[r] as ResourceNode;
        const clears = first[r] === i && (node.kind !== "imported" || node.clear !== undefined);
        const keeps = (lastUse[r] ?? 0) > i || node.output || node.kind !== "transient";
        return [clears ? "clear" : "load", keeps ? "store" : "discard"];
      }),
      ...(p.depth === undefined
        ? []
        : p.depthReadOnly
          ? [undefined]
          : [
              ((): readonly [GPULoadOp, GPUStoreOp] => {
                const r = p.depth;
                const node = resources[r] as ResourceNode;
                const clears =
                  first[r] === i && (node.kind !== "imported" || node.clear !== undefined);
                const keeps = (lastUse[r] ?? 0) > i || node.output || node.kind !== "transient";
                return [clears ? "clear" : "load", keeps ? "store" : "discard"];
              })(),
            ]),
    ]);
    // A texture only one pass renders to never leaves tile memory on GPUs that support it.
    resources.forEach((r, i) => {
      if (r.kind === "transient" && !r.output && usage[i] === 0x10 && first[i] === lastUse[i]) {
        usage[i] = 0x10 | transientAttachment;
      }
    });
    const poolKey = resources.map((r, i) =>
      r.kind === "transient" && first[i] !== undefined
        ? JSON.stringify([r.type, r.format, r.size, usage[i], r.mipLevelCount ?? 1])
        : undefined,
    );
    const perKey = new Map<string, number>();
    const poolSlot = poolKey.map((key) => {
      if (key === undefined) return -1;
      const slot = perKey.get(key) ?? 0;
      perKey.set(key, slot + 1);
      return slot;
    });
    let slots = 0;
    const snapshot: Omit<GraphSnapshot, "pipelines"> = {
      hash: fnv1a(key),
      tier: session.tier,
      generation: session.generation,
      frameFeatures: frame.frameFeatures,
      views: frame.views,
      passes: passes.map((p, i) => {
        let attachment = 0;
        return {
          id: p.id,
          kind: p.kind,
          feature: p.feature,
          view: p.view,
          culled: live[i] ? null : culledReason,
          accesses: p.accesses.map((a) => {
            const op = a.usage === "attachment" && live[i] ? ops[i]?.[attachment++] : undefined;
            return {
              resource: (resources[a.resource] as ResourceNode).name,
              usage: a.usage,
              access: a.write ? "write" : "read",
              ...(op ? { load: op[0], store: op[1] } : {}),
            };
          }),
          draws: 0,
          dispatches: 0,
        };
      }),
      resources: resources.map((r, i) => {
        const firstPass = first[i];
        return {
          name: r.name,
          kind: r.kind,
          type: r.type,
          ...(r.format ? { format: r.format } : {}),
          size: r.size,
          usage: flagNames(
            usage[i] ?? 0,
            r.type === "texture" ? textureFlagNames : bufferFlagNames,
          ),
          output: r.output,
          lifetime:
            firstPass === undefined
              ? null
              : {
                  first: (passes[firstPass] as PassNode).id,
                  last: (passes[lastUse[i] as number] as PassNode).id,
                },
          poolSlot: poolKey[i] === undefined ? null : slots++,
        };
      }),
    };
    return { live, usage, ops, poolKey, poolSlot, snapshot };
  }

  function execute(
    frame: Frame,
    compiled: Compiled,
    advances: boolean,
    timing?: RenderFrameOptions,
  ): PassCount[] {
    const used = new Map<string, number>();
    const create = (r: ResourceNode, label: string, usage: number): GPUTexture | GPUBuffer =>
      r.type === "texture"
        ? session.createTexture({
            label,
            format: r.format as GPUTextureFormat,
            size: [...r.size],
            ...(r.mipLevelCount === undefined ? {} : { mipLevelCount: r.mipLevelCount }),
            usage,
          })
        : session.createBuffer({ label, size: r.size[0] as number, usage });
    // Copyable, so a later frame that uses it in more ways can keep its contents.
    const createHistory = (r: ResourceNode, label: string, usage: number) => {
      const flags = r.type === "texture" ? textureFlags : bufferFlags;
      return create(r, label, usage | (flags["copy-src"] ?? 0) | (flags["copy-dst"] ?? 0));
    };
    const createPair = (r: ResourceNode, name: string, usage: number) =>
      [0, 1].map((k) => createHistory(r, `${name}#${k}`, usage));
    const pooled = (key: string, slot: number, make: () => GPUTexture | GPUBuffer) => {
      const list = pool.get(key) ?? [];
      pool.set(key, list);
      used.set(key, Math.max(used.get(key) ?? 0, slot + 1));
      list[slot] ??= make();
      return list[slot];
    };
    /** A history's resource this frame; a redraw's, where `histories` has none for it, is a transient. */
    const historyObject = (
      r: ResourceNode,
      { name, previous }: { readonly name: string; readonly previous: boolean },
      usage: number,
    ): GPUTexture | GPUBuffer => {
      const key = historyKey(r);
      let pair = histories.get(name);
      if (pair?.key !== key && advances) {
        for (const t of pair?.objects ?? []) t.destroy();
        const objects = createPair(r, name, usage);
        pair = { key, usage, objects, flip: 0, state: undefined, next: undefined };
        histories.set(name, pair);
      }
      if (pair?.key !== key || !(previous || advances)) {
        const redraw = `redraw ${usage} ${key}`;
        return pooled(redraw, used.get(redraw) ?? 0, () => createHistory(r, r.name, usage));
      }
      if (usage & ~pair.usage) {
        pair.usage |= usage;
        const grown = createPair(r, name, pair.usage);
        const copies = device.createCommandEncoder({ label: "render graph history" });
        grown.forEach((to, k) => {
          const from = (pair as HistoryPair).objects[k] as GPUTexture | GPUBuffer;
          copyWhole(copies, r, from, to);
        });
        device.queue.submit([copies.finish()]);
        for (const t of pair.objects) t.destroy();
        pair.objects = grown;
      }
      if (advances) pair.next = { state: undefined };
      return pair.objects[previous ? pair.flip : 1 - pair.flip] as GPUTexture | GPUBuffer;
    };
    const objects = frame.resources.map((r, i) => {
      const usage = compiled.usage[i] ?? 0;
      if (r.history) return historyObject(r, r.history, usage);
      const key = compiled.poolKey[i];
      if (key === undefined) return r.object;
      return pooled(key, compiled.poolSlot[i] as number, () => create(r, r.name, usage));
    });
    const resourcesFor = (p: PassNode, count: PassCount): PassResources => {
      const declared = new Set(p.accesses.map((a) => a.resource));
      const get = (h: GraphResource) => {
        if (validate && !declared.has(h.index)) {
          const name = (frame.resources[h.index] as ResourceNode).name;
          throw new Error(`Pass "${p.id}" uses "${name}" without declaring it`);
        }
        return objects[h.index];
      };
      return {
        device,
        texture: (h) => get(h) as GPUTexture,
        buffer: (h) => get(h) as GPUBuffer,
        drawBucket(key) {
          count.bucket = count.drew ? [key] : [...(count.bucket ?? []), key];
          count.drew = false;
          count.buckets ??= {};
          count.buckets[key] ??= 0;
        },
      };
    };
    const counts = frame.passes.map(
      (): PassCount => ({ draws: 0, dispatches: 0, recorded: false }),
    );
    let encoder = device.createCommandEncoder({ label: "render graph" });
    const encode = (
      passTiming?: (info: TimedPassInfo) => Optional<GPURenderPassTimestampWrites>,
    ): GPUCommandEncoder => {
      frame.passes.forEach((p, i) => {
        if (!compiled.live[i]) return;
        const count = counts[i] as PassCount;
        if (p.kind === "copy") {
          p.execute(counting(encoder, count), resourcesFor(p, count));
          return;
        }
        if (p.kind === "external") {
          count.recorded = true;
          device.queue.submit([encoder.finish()]);
          p.execute(undefined, resourcesFor(p, count));
          encoder = device.createCommandEncoder({ label: "render graph" });
          return;
        }
        const tw = passTiming?.({ id: p.id, feature: p.feature, view: p.view });
        const pass =
          p.kind === "raster"
            ? encoder.beginRenderPass({
                ...renderPass(p, frame.resources, objects, compiled.ops[i] ?? []),
                ...(tw && { timestampWrites: tw }),
              })
            : encoder.beginComputePass({ label: p.id, ...(tw && { timestampWrites: tw }) });
        p.execute(counting(pass, count), resourcesFor(p, count));
        pass.end();
      });
      return encoder;
    };
    const submit = () => device.queue.submit([encoder.finish()]);
    if (timing?.stats) {
      const timedPasses = frame.passes.filter(
        (p, i) => compiled.live[i] && p.kind !== "copy" && p.kind !== "external",
      ).length;
      recordFrame(timing.stats, encoder, timedPasses, timing.step, encode, submit);
    } else {
      encode();
      submit();
    }
    // Free pooled resources this frame did not use, so a resize does not keep the old ones alive.
    for (const [key, list] of pool) {
      for (const stale of list.splice(used.get(key) ?? 0)) stale.destroy();
      if (list.length === 0) pool.delete(key);
    }
    if (!advances) return counts;
    frame.passes.forEach((p, i) => {
      if (!counts[i]?.recorded) return;
      for (const a of p.accesses) {
        const { history } = frame.resources[a.resource] as ResourceNode;
        const pair = a.write && history && !history.previous && histories.get(history.name);
        if (pair) pair.next = { state: frame.states.get(history.name) };
      }
    });
    for (const [name, pair] of histories) {
      if (pair.next) continue;
      for (const t of pair.objects) t.destroy();
      histories.delete(name);
    }
    for (const [name, object] of kept) {
      if (frame.kept.has(name)) continue;
      object.destroy();
      kept.delete(name);
    }
    return counts;
  }

  return {
    render(views, timing) {
      const advances = timing?.advances ?? true;
      if (advances) {
        for (const pair of histories.values()) {
          if (!pair.next) continue;
          pair.flip = 1 - pair.flip;
          pair.state = pair.next.state;
          pair.next = undefined;
        }
      }
      const frame = build(views, advances);
      if (!cached || !framesEqual(cached.shape, frame)) {
        const key = JSON.stringify(frame, (k, v) =>
          ["object", "execute", "states", "kept"].includes(k) ? undefined : v,
        );
        cached = { shape: captureShape(frame), compiled: compile(frame, key) };
      }
      last = {
        compiled: cached.compiled,
        counts: execute(frame, cached.compiled, advances, timing),
      };
    },
    snapshot() {
      if (!last) throw new Error("No frame has been rendered yet");
      const { compiled, counts } = last;
      return {
        ...compiled.snapshot,
        passes: compiled.snapshot.passes.map((p, i) => {
          const { draws = 0, dispatches = 0, buckets } = counts[i] ?? {};
          return { ...p, draws, dispatches, ...(buckets && { drawBuckets: { ...buckets } }) };
        }),
        pipelines: Object.fromEntries(
          session.pipelines
            .entries()
            .map(([key, { status, diagnostics }]) => [
              key,
              diagnostics.length > 0 ? { status, diagnostics } : { status },
            ]),
        ),
      };
    },
    dispose() {
      for (const object of kept.values()) object.destroy();
      kept.clear();
    },
  };
}

/** Throws if the pass uses a resource as writable together with any other use, as WebGPU forbids. */
function checkUsageScope(p: PassNode, resources: readonly ResourceNode[]): void {
  for (const a of p.accesses) {
    const uses = p.accesses.filter((b) => b.resource === a.resource);
    if (uses.length > 1 && uses.some((b) => b.write)) {
      const name = (resources[a.resource] as ResourceNode).name;
      const list = uses.map((b) => b.usage).join(" and ");
      throw new Error(`Pass "${p.id}" uses "${name}" as ${list} in one usage scope`);
    }
  }
}

/** One pass's calls in the last frame; draws after `drawBucket(key)` also count under each key of `bucket`. */
interface PassCount {
  draws: number;
  dispatches: number;
  /** Whether it recorded any draw, dispatch or copy. */
  recorded: boolean;
  bucket?: string[];
  /** A draw came after the last `drawBucket`. */
  drew?: boolean;
  buckets?: Record<string, number>;
}

/** Wraps an encoder so its draw, dispatch and copy calls are counted into `count`. */
function counting<T extends object>(encoder: T, count: PassCount): T {
  return new Proxy(encoder, {
    get(target, key) {
      const value: unknown = Reflect.get(target, key);
      if (typeof value !== "function") return value;
      const kind =
        typeof key === "string" && /^(?:multiD|d)(raw|ispatch)|^(?:copy|executeBundles)/.exec(key);
      if (!kind) return value.bind(target);
      return (...args: unknown[]) => {
        count.recorded = true;
        if (kind[1] === "ispatch") count.dispatches++;
        else if (kind[1] === "raw") {
          count.draws++;
          count.drew = true;
          const { bucket = [], buckets = {} } = count;
          for (const name of bucket) buckets[name] = (buckets[name] ?? 0) + 1;
        }
        return value.apply(target, args);
      };
    },
  });
}

function renderPass(
  p: PassNode,
  resources: readonly ResourceNode[],
  objects: readonly Optional<GPUTexture | GPUBuffer>[],
  ops: readonly Optional<readonly [GPULoadOp, GPUStoreOp]>[],
): GPURenderPassDescriptor {
  return {
    label: p.id,
    colorAttachments: p.color.map((r, k) => {
      const [loadOp, storeOp] = ops[k] as readonly [GPULoadOp, GPUStoreOp];
      const node = resources[r] as ResourceNode;
      const clear = node.clear;
      const tex = objects[r] as GPUTexture;
      return {
        view:
          (node.mipLevelCount ?? 1) > 1
            ? tex.createView({ baseMipLevel: 0, mipLevelCount: 1 })
            : tex.createView(),
        loadOp,
        storeOp,
        ...(loadOp === "clear" && clear !== undefined ? { clearValue: clear as GPUColor } : {}),
      };
    }),
    ...(p.depth === undefined
      ? {}
      : {
          depthStencilAttachment: depthAttachment(
            resources[p.depth] as ResourceNode,
            objects[p.depth] as GPUTexture,
            ops[p.color.length],
            p.depthReadOnly,
          ),
        }),
  };
}

function depthAttachment(
  node: ResourceNode,
  texture: GPUTexture,
  op: Optional<readonly [GPULoadOp, GPUStoreOp]>,
  readOnly?: boolean,
): GPURenderPassDepthStencilAttachment {
  const format = node.format as GPUTextureFormat;
  const view =
    (node.mipLevelCount ?? 1) > 1
      ? texture.createView({ baseMipLevel: 0, mipLevelCount: 1 })
      : texture.createView();
  if (readOnly) {
    return {
      view,
      ...(format.startsWith("depth") ? { depthReadOnly: true } : {}),
      ...(format.includes("stencil") ? { stencilReadOnly: true } : {}),
    };
  }
  const [loadOp, storeOp] = op as readonly [GPULoadOp, GPUStoreOp];
  const depthClearValue = typeof node.clear === "number" ? node.clear : 1;
  return {
    view,
    ...(format.startsWith("depth")
      ? {
          depthLoadOp: loadOp,
          depthStoreOp: storeOp,
          ...(loadOp === "clear" ? { depthClearValue } : {}),
        }
      : {}),
    ...(format.includes("stencil") ? { stencilLoadOp: loadOp, stencilStoreOp: storeOp } : {}),
  };
}

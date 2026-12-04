import type {
  EntityRef,
  JsonObject,
  Nullable,
  Optional,
  UpscaleQuality,
  UpscalerKind,
} from "@icicle-engine/core/protocol-client";
import type {
  CapabilityTier,
  FrameStats,
  GpuFrameProfile,
  GraphSnapshot,
  ShaderDiagnostic,
} from "@icicle-engine/gpu";
import type { GeometryPoolStats } from "./pools/geometry-pool.ts";
import type { TexturePageGroupStats } from "./textures/texture-pages.ts";

/** Where a Mesh, Texture or Material is resident, as `render.residency` lists it. */
export interface AssetPlacement {
  readonly ref: string;
  /**
   * `downgraded`: a Texture resident a Size Tier or more down; `refused`: no room for it;
   * `placeholder`: it failed or was released, so its Texture samples as magenta or white, and its
   * Mesh, or what draws with its Material, draws nothing.
   */
  readonly placement: "resident" | "downgraded" | "refused" | "placeholder";
  /** A resident Texture's Texture Page Group, by its `texturePageGroupKey`, and page there. */
  readonly group?: Optional<string>;
  readonly layer?: Optional<number>;
  /** A downgraded Texture's edge length, and its own. */
  readonly size?: Optional<number>;
  readonly from?: Optional<number>;
  /** Why it is downgraded or refused, or a Mesh is resident without all of its Mesh SDFs. */
  readonly reason?: Optional<string>;
}

/** Virtual Geometry streaming page residency and activity counters reported by `render.residency`. */
export interface GeometryStreamingStats {
  readonly pages: {
    readonly total: number;
    readonly resident: number;
    readonly pinned: number;
    readonly loading: number;
    readonly requested: number;
  };
  readonly bytes: {
    readonly resident: number;
    readonly budget?: Optional<number>;
  };
  readonly counters: {
    readonly loads: number;
    readonly evictions: number;
    readonly hits: number;
  };
}

/** What an asset residency holds on the GPU, against its Residency Budgets. */
export interface ResidencyReport {
  /** Each asset Texture Page Group, by Texture Table group index. */
  readonly groups: TexturePageGroupStats[];
  readonly geometry: GeometryPoolStats;
  /** Streaming geometry page residency and counters; present when at least one streamed Mesh is resident. */
  readonly streaming?: Optional<GeometryStreamingStats>;
  /** Each Mesh, Texture and Material a load or release took effect for, sorted by reference. */
  readonly assets: AssetPlacement[];
}

interface ShapeStyle {
  readonly color: number[];
  readonly depthTest?: Optional<boolean>;
}

/** A shape of Debug Draw, in world space: lines, or filled triangles. */
export type DebugShape =
  | (ShapeStyle & {
      readonly kind: "polyline";
      readonly points: number[][];
      readonly closed?: Optional<boolean>;
      /** Device pixels; 1 by default. */
      readonly width?: Optional<number>;
    })
  | (ShapeStyle & {
      readonly kind: "arc";
      readonly center: number[];
      readonly x: number[];
      readonly y: number[];
      readonly start?: Optional<number>;
      readonly end?: Optional<number>;
      /** Device pixels; 1 by default. */
      readonly width?: Optional<number>;
    })
  | (ShapeStyle & {
      readonly kind: "mesh";
      readonly positions: number[][];
      /** Three per triangle into `positions`; without, every three positions make one. */
      readonly indices?: Optional<number[]>;
    });

/** A Window's Ground Grid. */
export interface GridSettings {
  /** The world plane through the origin it lies in. */
  readonly plane: "xz" | "xy" | "yz";
  /** Meters between the finest lines that can show; 1 by default. */
  readonly cell?: Optional<number>;
  /** How many cells one coarser level spans; 10 by default. */
  readonly subdivisions?: Optional<number>;
}

/** Where a Window's screen messages go. */
export interface ScreenLayout {
  /** Device pixels per logical pixel; those of the display the Window is on by default. */
  readonly scale?: Optional<number>;
  /** Logical pixels inside each edge, 8 by default. */
  readonly inset?: Optional<{
    readonly top?: Optional<number>;
    readonly right?: Optional<number>;
    readonly bottom?: Optional<number>;
    readonly left?: Optional<number>;
  }>;
}

/** What `render.screenshot` wrote, and statistics of its pixels. */
export interface Screenshot {
  readonly name: string;
  /** The Step that rendered the frame, as `app.step` counts. */
  readonly frame: number;
  readonly view: string;
  /** The Window it shows; null for a View onto an image. */
  readonly window: Nullable<string>;
  readonly path: string;
  readonly width: number;
  readonly height: number;
  readonly pixelHash: string;
  /** Every pixel is the same color. */
  readonly likelyBlank: boolean;
  /** Mean RGBA, each 0 to 255. */
  readonly meanColor: readonly number[];
  /**
   * The pipelines requested so far that failed, by Graph Snapshot key, with why; absent when none
   * did. What they draw is missing from the frame or drawn in the error color.
   */
  readonly failedPipelines?: Optional<Readonly<Record<string, readonly ShaderDiagnostic[]>>>;
  /** The World changed since the frame; absent when it did not. */
  readonly stale?: Optional<true>;
  /** What to do to see the World as it is now; given with `stale`. */
  readonly hint?: Optional<string>;
  /** With `inline: "preview"`: the image scaled down to fit `previewSize`, as a base64 PNG. */
  readonly preview?: Optional<{
    readonly width: number;
    readonly height: number;
    readonly base64: string;
  }>;
}

/**
 * The Entity a Pick ID points to, its Scene Id if it has one, and the world-space point hit where
 * the View has depth.
 */
export interface Picked {
  readonly entity: number;
  readonly sceneId?: Optional<string>;
  readonly point?: Optional<[number, number, number]>;
}

/** A pick on a frame the World changed since: what the frame shows, `entity` null for nothing. */
export interface StalePick {
  readonly entity: Nullable<number>;
  readonly sceneId?: Optional<string>;
  readonly point?: Optional<[number, number, number]>;
  readonly stale: true;
  readonly hint: string;
}

export interface ShadingModels {
  /** Every enabled Shading Model, in Registry order, with the JSON Schema of a Material of it. */
  readonly models: { readonly id: string; readonly schema: JsonObject }[];
  /** The Shading Model a new Material starts with. */
  readonly default: string;
}

/** Frame Stats together with the active GPU Session's Capability Tier. */
export type RenderFrameStats = FrameStats & { readonly tier: CapabilityTier };

/** The GPU the App renders on, as `render.device_info` gives it. */
export interface DeviceInfo {
  /** The adapter's WebGPU `GPUAdapterInfo`; `fallback` is true for a software adapter. */
  readonly adapter: {
    readonly vendor: string;
    readonly architecture: string;
    readonly device: string;
    readonly description: string;
    readonly fallback: boolean;
  };
  /** The native graphics API, such as `vulkan`, `metal` or `d3d12`; `unknown` when the Host does not say. */
  readonly backend: string;
  readonly tier: CapabilityTier;
}

/** Result of `render.gpu_profiles`. */
export interface GpuProfiles {
  /** Counts every GPU Frame Profile kept since the App started, across device losses. */
  readonly cursor: number;
  readonly profiles: GpuFrameProfile[];
  /** Whether `render.set_pass_timing` turned pass timing on. */
  readonly passTiming: boolean;
  /** Present when the device lacks timestamp-query, so no frame is ever timed. */
  readonly gpuUnavailable?: Optional<"unsupported">;
}

/** A Render Path as JSON data, used by `render.get_path` and `render.set_path`. */
export interface RenderPathData {
  readonly id: string;
  readonly features: string[];
  readonly options?: Optional<Record<string, unknown>>;
}

/** What `render.thumbnail` drew. */
export interface Thumbnail {
  readonly ref: string;
  /** The Asset's generation the image shows, as `asset.info` counts. */
  readonly generation: number;
  /** The PNG file written; absent with `file: false`. */
  readonly path?: Optional<string>;
  readonly width: number;
  readonly height: number;
  readonly pixelHash: string;
  /**
   * Drawn by an earlier call for the same size and generations of the Asset and the Assets it
   * depends on; absent when drawn now.
   */
  readonly cached?: Optional<true>;
  /** With `inline: "preview"`: the image as a base64 PNG. */
  readonly preview?: Optional<{
    readonly width: number;
    readonly height: number;
    readonly base64: string;
  }>;
}

/** Every View Mode, in menu order; a mode's index is its number in the View uniform's `counts.z`. */
export const viewModes = [
  "lit",
  "unlit",
  "lighting",
  "wireframe",
  "litWireframe",
  "normals",
  "depth",
  "instances",
  "clusters",
  "lod",
  "triangles",
  "giIrradiance",
  "giProbes",
  "globalSdf",
  "lightmap",
  "lightmapDensity",
  "motionVectors",
  "reactiveMask",
] as const;

/** What a View renders instead of its lit image; `lit` is the normal image. */
export type ViewMode = (typeof viewModes)[number];

/** Summary stats reported by `lightmap.bake` and `lightmap.stats`. */
export interface LightmapStats {
  readonly enabled: boolean;
  readonly mode: "baked" | "hybrid" | "realtime";
  readonly bakeDirect: boolean;
  readonly bounces: number;
  readonly samples: number;
  readonly texelsPerUnit: number;
  readonly intensity: number;
  readonly probeSpacing: number;
  readonly maxRange: number;
  readonly atlasCount: number;
  readonly atlasSize: number;
  readonly bakedEntities: number;
  readonly probeCount: number;
  readonly totalTriangles: number;
  readonly bakedTexels: number;
  readonly averageIrradiance: number;
}

/** A View Override: where the overridden View looks from and how it projects. */
export interface ViewOverride {
  /** The Camera whose View it replaces; the Window's lowest-order View's by default. */
  readonly camera?: Optional<EntityRef>;
  /** World from view; scale is 1. */
  readonly transform: { readonly translation: number[]; readonly rotation: number[] };
  readonly projection: {
    readonly kind: "perspective" | "orthographic";
    /** Perspective: vertical field of view in radians; π/4 by default. */
    readonly fovY?: Optional<number>;
    /** Orthographic: meters visible vertically; 10 by default. */
    readonly height?: Optional<number>;
    readonly near: number;
    readonly far: number;
  };
}

/** Upscaler backend identifier reported by `render.view_info` and accepted by `render.set_upscaling`. */
export type ProtocolUpscalerKind = UpscalerKind;

/** Upscaling quality preset reported by `render.view_info` and accepted by `render.set_upscaling`. */
export type ProtocolUpscaleQuality = UpscaleQuality;

/** Active upscaler metadata reported per View by `render.view_info`. */
export interface ViewUpscalerInfo {
  readonly backend: UpscalerKind;
  /** Present when the requested selector differed from the active `backend` (e.g. `"auto"`). */
  readonly requestedBackend?: Optional<"auto" | UpscalerKind>;
  readonly quality: UpscaleQuality;
  readonly renderScale: number;
  readonly sharpness: number;
}

/** One View of the last frame, of a Step or a Redraw, for a client that projects and unprojects points. */
export interface ViewInfo {
  readonly id: string;
  /** Null for the View a View Override adds when no Camera renders to its Window. */
  readonly camera: Nullable<number>;
  readonly target: "window" | "image";
  /** The Window it renders to; null for a View onto an image. */
  readonly window: Nullable<string>;
  /** The Render Path it runs. */
  readonly path: string;
  /** The target's width and height in pixels. */
  readonly size: readonly number[];
  /** x, y, width and height in pixels, from the target's top-left corner. */
  readonly viewport: readonly number[];
  /** Whether a View Override set its matrices. */
  readonly override: boolean;
  /** View from world, column-major like a WGSL `mat4x4f`. */
  readonly view: readonly number[];
  /** Clip from view, column-major. */
  readonly projection: readonly number[];
  /** The View Mode it renders in. */
  readonly mode: ViewMode;
  /** Internal 3D render dimensions `[width, height]` when upscaling is active. */
  readonly renderSize?: Optional<readonly number[]>;
  /** Resolved upscaler metadata when upscaling is active on this View. */
  readonly upscaler?: Optional<ViewUpscalerInfo>;
}

/** One Window of the App, as `render.view_info` lists it. */
export interface WindowInfo {
  readonly id: string;
  /** Width and height in pixels. */
  readonly size: readonly number[];
  /** As `render.set_enabled {window}` last left it; a disabled Window has no View. */
  readonly enabled: boolean;
  /** Whether it presents to a canvas rather than a texture of its own. */
  readonly presented: boolean;
  /** As `render.set_grid` last left it, its defaults filled in. */
  readonly grid: Nullable<GridSettings>;
  /** As `render.set_upscaling` last left it for the Window, its defaults filled in. */
  readonly upscaling: WindowUpscaling;
}

/** The upscaling `render.set_upscaling` requested for a Window; a View's `upscaler` is what resolved. */
export interface WindowUpscaling {
  readonly enabled: boolean;
  readonly backend: "auto" | UpscalerKind;
  readonly quality: UpscaleQuality;
  /** Overrides `quality` when set. */
  readonly renderScale?: Optional<number>;
  readonly sharpness: number;
}

/** A world-space axis-aligned box. */
export interface Bounds {
  readonly min: number[];
  readonly max: number[];
}

/** Real-time Global Illumination state and pool metrics returned by `gi.stats`. */
export interface GiStats {
  readonly enabled: boolean;
  readonly preset: "test" | "low" | "medium" | "high";
  readonly frameIndex: number;
  readonly cascadeCount: number;
  readonly sdfResolution: number;
  readonly cascadeRadii: number[];
  readonly probeDims: number[];
  readonly totalProbes: number;
  readonly raysPerProbe: number;
  readonly meshSdf: {
    readonly descriptorsUsed: number;
    readonly voxelsUsed: number;
    readonly bytesUsed: number;
    readonly bytesCapacity: number;
  };
}

/** Per-emitter metrics reported by `particles.stats`. */
export interface ParticleEmitterStats {
  readonly name: string;
  readonly capacity: number;
  readonly spawnedLastStep: number;
  /** Exact GPU live count, included only when `readback: true`. */
  readonly alive?: Optional<number>;
  readonly renderMode:
    | "billboard"
    | "stretchedBillboard"
    | "horizontalBillboard"
    | "ribbon"
    | "mesh";
  readonly collisionMode: "none" | "plane" | "depthBuffer" | "globalSdf";
}

/** Per-Entity `ParticleSystem` metrics reported by `particles.stats`. */
export interface ParticleSystemStats {
  readonly entity: number;
  readonly sceneId?: Optional<string>;
  readonly effect: string;
  readonly playing: boolean;
  readonly time: number;
  readonly emitters: readonly ParticleEmitterStats[];
}

/** Summary and per-system particle telemetry returned by `particles.stats`. */
export interface ParticlesStats {
  readonly systems: number;
  readonly emitters: number;
  readonly totalCapacity: number;
  readonly spawnedLastStep: number;
  readonly gpuBytes: number;
  readonly forceFields: number;
  readonly details: readonly ParticleSystemStats[];
}

/** Summary of active lighting, sky, shadows, and post-process state returned by `render.lighting_info`. */
export interface RenderLightingInfo {
  readonly lighting: {
    readonly sunDirection: readonly number[];
    readonly sunColor: readonly number[];
    readonly sky: readonly number[];
    readonly ground: readonly number[];
  };
  readonly overridesLighting: boolean;
  readonly lightCount: number;
  readonly castShadows: boolean;
  readonly shadowDistance?: Optional<number>;
  readonly sky?: Optional<Record<string, unknown>>;
  readonly postProcess?: Optional<Record<string, unknown>>;
}

/** Registered Render Paths and Render Features returned by `render.paths`. */
export interface RenderPathsInfo {
  readonly paths: readonly RenderPathData[];
  readonly features: readonly string[];
}

/** Per-view Virtual Geometry cluster culling & LOD counters returned by `render.cluster_stats`. */
export interface RenderClusterStats {
  readonly view: string;
  readonly path: string;
  readonly candidateClusters: number;
  readonly visiblePass1: number;
  readonly visiblePass2: number;
  readonly culledFrustum: number;
  readonly culledCone: number;
  readonly culledHzb: number;
  readonly lodDistribution: readonly number[];
}

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "gi.stats": { params: Record<never, never>; result: GiStats };
    "particles.stats": {
      params: { entity?: Optional<EntityRef>; readback?: Optional<boolean> };
      result: ParticlesStats;
    };
    "particles.preview": {
      params: {
        entity?: Optional<EntityRef>;
        time?: Optional<number>;
        playing?: Optional<boolean>;
        reset?: Optional<boolean>;
      };
      result: {
        readonly active: boolean;
        readonly entity: Nullable<number>;
        readonly time: number;
        readonly playing: boolean;
      };
    };
    "particles.burst": {
      params: {
        entity: EntityRef;
        emitter?: Optional<string | number>;
        count: number;
      };
      result: { readonly queued: number };
    };
    "render.screenshot": {
      params: {
        name?: Optional<string>;
        path?: Optional<string>;
        view?: Optional<string>;
        window?: Optional<string>;
        inline?: Optional<"preview">;
        messages?: Optional<boolean>;
      };
      result: Screenshot;
    };
    "render.pick": {
      params: { x: number; y: number; window?: Optional<string>; view?: Optional<string> };
      result: Nullable<Picked | StalePick>;
    };
    "render.pick_rect": {
      /** A rectangle of the Window, `main` by default, in its pixels. */
      params: {
        x: number;
        y: number;
        width: number;
        height: number;
        window?: Optional<string>;
      };
      /** Most pixels first; `stale` and `hint` when the World changed since the frame. */
      result: {
        entities: { entity: number; sceneId?: Optional<string> }[];
        stale?: Optional<true>;
        hint?: Optional<string>;
      };
    };
    "render.ready": { params: Record<never, never>; result: Record<never, never> };
    "render.shading_models": { params: Record<never, never>; result: ShadingModels };
    "render.graph_snapshot": { params: Record<never, never>; result: GraphSnapshot };
    "render.frame_stats": { params: Record<never, never>; result: RenderFrameStats };
    "render.device_info": { params: Record<never, never>; result: DeviceInfo };
    "render.gpu_profiles": {
      params: { since?: Optional<number>; limit?: Optional<number> };
      result: GpuProfiles;
    };
    "render.set_pass_timing": { params: { enabled: boolean }; result: Record<never, never> };
    "render.get_path": { params: { id: string }; result: RenderPathData };
    "render.set_path": { params: RenderPathData; result: RenderPathData };
    "render.paths": { params: Record<never, never>; result: RenderPathsInfo };
    "render.lighting_info": { params: Record<never, never>; result: RenderLightingInfo };
    "render.cluster_stats": {
      params: { readonly view?: Optional<string> };
      result: RenderClusterStats;
    };
    "render.set_window_size": {
      params: { width: number; height: number; window?: Optional<string> };
      result: Record<never, never>;
    };
    "render.set_screen_layout": {
      params: ScreenLayout & { window?: Optional<string> };
      result: Record<never, never>;
    };
    "render.set_enabled": {
      params: { enabled: boolean; window?: Optional<string> };
      result: Record<never, never>;
    };
    "render.add_window": {
      params: { window: string; width?: Optional<number>; height?: Optional<number> };
      result: Record<never, never>;
    };
    "render.remove_window": { params: { window: string }; result: Record<never, never> };
    "render.debug_draw": {
      params: { layer: string; shapes: Nullable<DebugShape[]>; windows?: Optional<string[]> };
      result: Record<never, never>;
    };
    "render.residency": { params: { ref?: Optional<string> }; result: ResidencyReport };
    "render.set_grid": {
      params: { window?: Optional<string>; grid: Nullable<GridSettings> };
      result: Record<never, never>;
    };
    "render.set_highlight": {
      /** `layer` is `selection` and `order` 0 by default. */
      params: {
        entities: EntityRef[];
        layer?: Optional<string>;
        order?: Optional<number>;
        color?: Optional<number[]>;
        windows?: Optional<string[]>;
      };
      result: Record<never, never>;
    };
    "render.thumbnail": {
      params: {
        ref: string;
        size?: Optional<number>;
        path?: Optional<string>;
        inline?: Optional<"preview">;
        file?: Optional<false>;
      };
      result: Thumbnail;
    };
    "render.set_view_mode": {
      params: { window?: Optional<string>; camera?: Optional<EntityRef>; mode: ViewMode };
      result: Record<never, never>;
    };
    "render.set_upscaling": {
      params: {
        window?: Optional<string>;
        camera?: Optional<EntityRef>;
        enabled: boolean;
        backend?: Optional<"auto" | ProtocolUpscalerKind>;
        quality?: Optional<ProtocolUpscaleQuality>;
        renderScale?: Optional<number>;
        sharpness?: Optional<number>;
      };
      result: Record<never, never>;
    };
    "render.view_info": {
      params: Record<never, never>;
      result: {
        views: ViewInfo[];
        windows: WindowInfo[];
        enabled?: Optional<boolean>;
        hidden?: Optional<{ readonly entities: number[]; readonly only: boolean }>;
      };
    };
    "render.set_view_override": {
      params: { window?: Optional<string>; override: Nullable<ViewOverride> };
      result: Record<never, never>;
    };
    "render.bounds": { params: { entities: EntityRef[] }; result: Nullable<Bounds> };
    "render.set_hidden": {
      params: { entities: EntityRef[]; only?: Optional<boolean> };
      result: Record<never, never>;
    };
    "lightmap.bake": {
      params: {
        bounces?: Optional<number>;
        samples?: Optional<number>;
        texelsPerUnit?: Optional<number>;
        atlasSize?: Optional<number>;
        bakeDirect?: Optional<boolean>;
        intensity?: Optional<number>;
        probeSpacing?: Optional<number>;
        denoise?: Optional<boolean>;
        includeAllStatic?: Optional<boolean>;
      };
      result: LightmapStats;
    };
    "lightmap.stats": {
      params: Record<never, never>;
      result: LightmapStats;
    };
    "lightmap.clear": {
      params: Record<never, never>;
      result: { cleared: boolean; clearedEntities: number };
    };
    "lightmap.sample_probe": {
      params: { position: readonly [number, number, number] };
      result: {
        hasProbes: boolean;
        insideBounds: boolean;
        irradiance: readonly [number, number, number];
      };
    };
  }
}

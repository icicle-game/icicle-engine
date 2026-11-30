import {
  type Component,
  type ComponentValue,
  defineComponent,
  definePlugin,
  type Entity,
  enumOf,
  type Field,
  f32,
  fixedString,
  GlobalTransform,
  type Init,
  i32,
  mat4x4f,
  type NativeUpscaler,
  type NativeUpscalerContext,
  type Optional,
  type Plugin,
  query,
  read,
  Transform,
  TransformPlugin,
  type Tuple,
  type UpscaleQuality,
  type UpscalerKind,
  u32,
  vec4f,
  type World,
} from "@icicle-engine/core";
import type { GraphBuilder, GraphTexture, RenderPath, View, ViewContext } from "@icicle-engine/gpu";

export type { NativeUpscaler, NativeUpscalerContext };

/**
 * How a Camera maps view space to clip space, independent of the Render Path it runs. View space
 * looks down -Z with +Y up; depth is reversed, 1 at `near` and 0 at `far`.
 */
export const Projection: Component<{
  readonly kind: Field<"perspective" | "orthographic" | "custom">;
  readonly fovY: Field<number>;
  readonly near: Field<number>;
  readonly far: Field<number>;
  readonly scaling: Field<"pixelsPerUnit" | "fixedHeight">;
  readonly pixelsPerUnit: Field<number>;
  readonly height: Field<number>;
  readonly matrix: Field<Tuple<number, 16>>;
}> = defineComponent("icicle.Projection", {
  kind: enumOf("perspective", "orthographic", "custom"),
  /** Perspective: the vertical field of view in radians. */
  fovY: f32.default(Math.PI / 4),
  near: f32.default(0.1),
  far: f32.default(1000),
  /** Orthographic: whether `pixelsPerUnit` or `height` sets the visible size. */
  scaling: enumOf("pixelsPerUnit", "fixedHeight"),
  pixelsPerUnit: f32.default(100),
  /** Orthographic with `fixedHeight`: meters visible vertically. */
  height: f32.default(10),
  /** Custom: the clip-from-view matrix, column-major. */
  matrix: mat4x4f.default([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]),
});
export type Projection = ComponentValue<typeof Projection>;

/** An Entity that renders a View: what it projects, onto which target, in which order and with which Render Path. */
export const Camera: Component<{
  readonly order: Field<number>;
  readonly target: Field<"window" | "image">;
  readonly image: Field<number>;
  readonly width: Field<number>;
  readonly height: Field<number>;
  readonly viewport: Field<Tuple<number, 4>>;
  readonly clear: Field<"color" | "none">;
  readonly clearColor: Field<Tuple<number, 4>>;
  readonly layers: Field<number>;
  readonly path: Field<string>;
}> = defineComponent(
  "icicle.Camera",
  {
    /** Views on one target run in ascending order. */
    order: i32,
    target: enumOf("window", "image"),
    /** With an `image` target: the number of the image it renders to, which Materials sample as `icicle.image:<image>`. */
    image: u32,
    /** With an `image` target: the image's size in pixels; zero takes the window's. */
    width: u32,
    height: u32,
    /** x, y, width and height as fractions of the target, from its top-left corner. */
    viewport: vec4f.default([0, 0, 1, 1]),
    /** `none` keeps what earlier Views drew, so the View overlays them. */
    clear: enumOf("color", "none"),
    clearColor: vec4f.default([0, 0, 0, 1]).color({ premultiplied: true }),
    /** The render layers it sees, one bit each. */
    layers: u32.default(1),
    /** The registered id of the Render Path its View runs. */
    path: fixedString(64),
  },
  { requires: [Projection, Transform] },
);
export type Camera = ComponentValue<typeof Camera>;

/** A Camera running the default 3D Render Path through a perspective Projection. */
export function camera3d(
  camera: Partial<Camera> = {},
): readonly [Init<typeof Camera>, Init<typeof Projection>] {
  return [
    [Camera, { path: "icicle.forwardPlus", ...camera }],
    [Projection, { kind: "perspective" }],
  ];
}

/** A Camera running the 2D Render Path through an orthographic Projection of 100 pixels per meter. */
export function camera2d(
  camera: Partial<Camera> = {},
): readonly [Init<typeof Camera>, Init<typeof Projection>] {
  return [
    [Camera, { path: "icicle.2d", ...camera }],
    [Projection, { kind: "orthographic", near: -1000, far: 1000 }],
  ];
}

/** Camera and Projection. */
export const CameraPlugin: Plugin = definePlugin({
  name: "icicle.camera",
  requires: [TransformPlugin],
  register: [Projection, Camera],
});

/** The clip-from-view matrix, column-major like a WGSL `mat4x4f`, for a viewport of this many pixels. */
export function projectionMatrix(p: Readonly<Projection>, width: number, height: number): number[] {
  const { near: n, far: f } = p;
  if (p.kind === "custom") return [...p.matrix];
  if (p.kind === "perspective") {
    const y = 1 / Math.tan(p.fovY / 2);
    return [
      (y * height) / width,
      0,
      0,
      0,
      0,
      y,
      0,
      0,
      0,
      0,
      n / (f - n),
      -1,
      0,
      0,
      (n * f) / (f - n),
      0,
    ];
  }
  const halfHeight = p.scaling === "pixelsPerUnit" ? height / 2 / p.pixelsPerUnit : p.height / 2;
  const halfWidth = (halfHeight * width) / height;
  return [
    1 / halfWidth,
    0,
    0,
    0,
    0,
    1 / halfHeight,
    0,
    0,
    0,
    0,
    1 / (f - n),
    0,
    0,
    0,
    f / (f - n),
    1,
  ];
}

/** Clip from world: the projection times the inverse of the Camera's affine world-from-view. */
export function clipFromWorld({
  projection: p,
  transform: m,
}: Pick<CameraView, "projection" | "transform">): Float32Array {
  const [a, b, c, x, d, e, f, y, g, h, i, z] = m as unknown as Tuple<number, 12>;
  const det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
  // Rows of the inverse rotation-scale.
  const r = [
    [e * i - f * h, c * h - b * i, b * f - c * e],
    [f * g - d * i, a * i - c * g, c * d - a * f],
    [d * h - e * g, b * g - a * h, a * e - b * d],
  ].map((row) => row.map((v) => v / det)) as number[][];
  const t = r.map(
    (row) => -((row[0] as number) * x + (row[1] as number) * y + (row[2] as number) * z),
  );
  const view = (row: number, col: number): number =>
    row === 3 ? Number(col === 3) : col === 3 ? (t[row] as number) : (r[row]?.[col] as number);
  const out = new Float32Array(16);
  for (let col = 0; col < 4; col++) {
    for (let row = 0; row < 4; row++) {
      let sum = 0;
      for (let k = 0; k < 4; k++) sum += (p[4 * k + row] as number) * view(k, col);
      out[4 * col + row] = sum;
    }
  }
  return out;
}

/** Resolved upscaling configuration active on a 3D CameraView this frame. */
export interface ResolvedUpscaling {
  readonly backend: UpscalerKind;
  /** Original requested backend when different from resolved `backend` (e.g. `"auto"`). */
  readonly requestedBackend?: Optional<"auto" | UpscalerKind>;
  readonly quality: UpscaleQuality;
  readonly renderScale: number;
  readonly sharpness: number;
  readonly mipBias: number;
  readonly jitterPhaseCount: number;
  readonly temporal: boolean;
}

/** One Camera's View this frame, as the render side keeps it after Extract. */
export interface CameraView extends View {
  readonly camera: Entity;
  /** The Window it renders to; undefined for a View onto an image. */
  readonly window: Optional<string>;
  readonly order: number;
  /** x, y, width and height in pixels, from the target's top-left corner. */
  readonly viewport: readonly [number, number, number, number];
  /** Premultiplied; undefined when the View keeps what earlier Views drew. */
  readonly clearColor: Optional<[number, number, number, number]>;
  readonly layers: number;
  /** Unjittered clip from view, column-major like a WGSL `mat4x4f`. */
  readonly projection: readonly number[];
  /** World from view: the Camera's GlobalTransform, row-major 3x4. */
  readonly transform: readonly number[];
  /** Internal 3D render dimensions `[width, height]` when upscaling is active; omitted otherwise. */
  readonly renderSize?: Optional<readonly [number, number]>;
  /** Canonical sub-pixel Halton geometry offset `[jx, jy]` in render pixels; omitted when unjittered. */
  readonly jitterPx?: Optional<readonly [number, number]>;
  /** Jittered clip-from-view projection matrix used by main 3D raster and resolve passes. */
  readonly jitteredProjection?: Optional<readonly number[]>;
  /** Previous rendered Step's world-from-view transform (row-major 3x4). */
  readonly prevTransform?: Optional<readonly number[]>;
  /** Previous rendered Step's unjittered clip-from-view projection matrix. */
  readonly prevProjection?: Optional<readonly number[]>;
  /** True on the first frame, after a size or backend change, or after a camera cut. */
  readonly resetHistory?: Optional<boolean>;
  /** Resolved upscaling settings for this View when upscaling is enabled. */
  readonly upscaling?: Optional<ResolvedUpscaling>;
}

/** The extracted View a Render Feature runs for; throws in a View no Camera has. */
export function cameraView({ view }: ViewContext): CameraView {
  if (!("projection" in view)) throw new Error(`View "${view.id}" is not a Camera's`);
  return view as CameraView;
}

/** A View's `icicle.sceneDepth`, or where its Render Path has none, a depth that hides nothing: the far plane's. */
export function depthOrFar(graph: GraphBuilder): GraphTexture {
  return (
    graph.tryPublished("icicle.sceneDepth") ??
    // Zero, the far plane under reversed depth: no pass writes it, so it is as the GPU creates it.
    graph.createTexture("noDepth", { format: "depth32float", size: [1, 1] })
  );
}

export interface ViewTargets {
  /** This frame's texture of each enabled Window, by Window id in the order they were added. */
  readonly windows: ReadonlyMap<string, GPUTexture>;
  /** Image targets by Texture Handle. */
  readonly images?: ReadonlyMap<number, GPUTexture>;
  /** The registered Render Paths. */
  readonly paths: readonly RenderPath[];
}

const cameras = query([read(Camera), read(Projection), read(GlobalTransform)]);

/**
 * Every Camera's View in the order they run: Views onto images first, then onto each Window in
 * `windows` order; on each, by ascending `order`, then by Entity rank. Views on one target with
 * equal `order` list each other as ties. A Camera with an empty viewport has no View, and so has a
 * window Camera while the `main` Window, which they all render to, is disabled.
 */
export function extractViews(world: World, targets: ViewTargets): CameraView[] {
  const views: (CameraView & { readonly key: string })[] = [];
  const windows = [...targets.windows.keys()];
  world.query(cameras).forEach((camera, projection, global, e) => {
    const path = targets.paths.find((p) => p.id === camera.path);
    if (!path) {
      throw new Error(`Camera ${e} runs Render Path "${camera.path}", which is not registered`);
    }
    const image = camera.target === "image";
    const window = image ? undefined : "main";
    const target = image ? targets.images?.get(camera.image) : targets.windows.get("main");
    if (!target) {
      if (window) return;
      throw new Error(`Camera ${e} renders to image ${camera.image}, which has no texture`);
    }
    const [fx, fy, fw, fh] = camera.viewport;
    const x = Math.round(fx * target.width);
    const y = Math.round(fy * target.height);
    const width = Math.round((fx + fw) * target.width) - x;
    const height = Math.round((fy + fh) * target.height) - y;
    if (width <= 0 || height <= 0) return;
    views.push({
      key: image ? `image ${camera.image}` : `window:${window}`,
      id: `camera-${e}`,
      camera: e,
      window,
      path,
      target,
      order: camera.order,
      viewport: [x, y, width, height],
      clearColor: camera.clear === "color" ? camera.clearColor : undefined,
      layers: camera.layers,
      projection: projectionMatrix(projection, width, height),
      transform: global.matrix,
    });
  });
  const rank = (v: CameraView) => (v.window === undefined ? -1 : windows.indexOf(v.window));
  views.sort((a, b) => rank(a) - rank(b) || a.order - b.order || a.camera - b.camera);
  return views.map(({ key, ...view }, i) => {
    const ties = views
      .filter((o, j) => j !== i && o.key === key && o.order === view.order)
      .map((o) => o.id);
    return ties.length > 0 ? { ...view, ties } : view;
  });
}

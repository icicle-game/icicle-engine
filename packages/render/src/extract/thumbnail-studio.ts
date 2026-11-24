import {
  type App,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  ComponentKind,
  definePlugin,
  type Entity,
  globalMatrix,
  IcicleError,
  type JsonObject,
  type Plugin,
  type Scene,
  sceneInlineAsset,
  Transform,
} from "@icicle-engine/core";
import { createRenderGraph, type RenderGraph } from "@icicle-engine/gpu";
import { compositeFeature } from "../features/composite.ts";
import { createPath2d, path2d } from "../features/path-2d.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import type { GeometryMesh, MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { sortKey } from "../sprites/sort-key.ts";
import { AssetResidency, meshMaterialSlot } from "./asset-residency.ts";
import { type CameraView, type Projection, projectionMatrix } from "./camera.ts";
import type { MeshExtractTarget } from "./mesh-renderer.ts";
import type { Rgba } from "./preview.ts";
import { Renderer, readPixels } from "./render-plugin.ts";
import {
  Pool,
  type Sorting,
  type SortingLayer,
  SortingLayers,
  type SortKey,
  Sprite,
  spriteSize,
  spriteSortKey,
} from "./sprites.ts";
import { type Thumbnailer, ThumbnailerKind } from "./thumbnails.ts";

/** A UV sphere of radius 1, `rings` by `segments`, in Clusters of whole rings. */
function uvSphere(rings: number, segments: number): MeshData {
  const positions: number[] = [];
  const normals: number[] = [];
  const attributes = new Uint32Array(3 * (rings + 1) * (segments + 1));
  for (let r = 0; r <= rings; r++) {
    const theta = (Math.PI * r) / rings;
    for (let s = 0; s <= segments; s++) {
      const phi = (2 * Math.PI * s) / segments;
      const p = [
        Math.sin(theta) * Math.cos(phi),
        Math.cos(theta),
        -Math.sin(theta) * Math.sin(phi),
      ];
      const v = r * (segments + 1) + s;
      positions.push(...p);
      // The normal is the position; the tangent runs along the segments.
      normals.push(...p, -Math.sin(phi), 0, -Math.cos(phi), 1);
      new Float32Array(attributes.buffer, 12 * v, 2).set([s / segments, r / rings]);
      attributes[3 * v + 2] = 0xffffffff;
    }
  }
  // Each ring is 2 triangles a segment, and a Cluster holds at most 128 triangles.
  const perCluster = Math.floor(64 / segments);
  const clusters: number[] = [];
  const bounds: number[] = [];
  const vertices: number[] = [];
  const triangles: number[] = [];
  for (let first = 0; first < rings; first += perCluster) {
    const last = Math.min(rings, first + perCluster);
    const base = first * (segments + 1);
    const count = (last - first + 1) * (segments + 1);
    clusters.push(vertices.length, triangles.length, count, 2 * segments * (last - first));
    for (let v = 0; v < count; v++) vertices.push(base + v);
    for (let r = 0; r < last - first; r++) {
      for (let s = 0; s < segments; s++) {
        const a = r * (segments + 1) + s;
        const b = a + segments + 1;
        triangles.push(a, b, a + 1, a + 1, b, b + 1);
      }
    }
    // shortcut: every Cluster bounds the whole sphere with no normal cone; nothing culls by them yet.
    bounds.push(0, 0, 0, 1, 0, 0, 0, -1);
  }
  return {
    bounds: new Float32Array([-1, -1, -1, 1, 1, 1]),
    sections: [{ firstCluster: 0, clusterCount: clusters.length / 4 }],
    clusters: new Uint32Array(clusters),
    clusterBounds: new Float32Array(bounds),
    clusterVertices: new Uint32Array(vertices),
    clusterTriangles: new Uint8Array(triangles),
    positions: new Float32Array(positions),
    normals: new Float32Array(normals),
    attributes,
  };
}

/** Forward+ of its own outside the World, sharing the residency's GPU storage, and a sphere. */
interface Studio {
  readonly graph: RenderGraph;
  readonly view: { views: CameraView[] };
  readonly instances: InstancePool;
  readonly path: CameraView["path"];
  readonly slotOf: (material: AssetHandle) => number | undefined;
  sphere?: GeometryMesh;
  /** The last render, which the next one waits for: they share the Instance Pool and the View. */
  queue: Promise<unknown>;
}

/** The 2D Render Path of its own outside the World, sharing the residency's GPU storage. */
interface FlatStudio {
  readonly graph: RenderGraph;
  readonly view: { views: CameraView[] };
  readonly pool: Pool;
  readonly path: CameraView["path"];
  readonly slotOf: (material: AssetHandle) => number | undefined;
  /** The last render, which the next one waits for: they share the Sprite Pool and the View. */
  queue: Promise<unknown>;
}

/** Each GPU Session's Studios, by the residency made on it. */
const studios = new WeakMap<AssetResidency, Studio>();
const flatStudios = new WeakMap<AssetResidency, FlatStudio>();

function studioOf(app: App, renderer: Renderer, residency: AssetResidency): Studio {
  let studio = studios.get(residency);
  if (studio) return studio;
  const { session, pages, textures } = renderer;
  const instances = new InstancePool();
  const view: Studio["view"] = { views: [] };
  const forwardPlus = createForwardPlus({
    session,
    models: app.registry.entries(ShadingModelKind).map((e) => e.value),
    geometry: residency.geometry,
    instances,
    textures,
    pages,
    views: view,
    // One object about a meter across, a few meters from the camera.
    shadowMapSize: 512,
    shadowDistance: 8,
  });
  const graph = createRenderGraph(session, {
    features: [...forwardPlus.features, compositeFeature(session, view)],
  });
  const features = [...forwardPlus.features.map((f) => f.id), "icicle.tonemap"];
  studio = {
    graph,
    view,
    instances,
    path: { ...forwardPlus.path, id: "icicle.thumbnail", features },
    slotOf: residency.addMaterialTable(forwardPlus.materials),
    queue: Promise.resolve(),
  };
  studios.set(residency, studio);
  return studio;
}

function flatStudioOf(app: App, renderer: Renderer, residency: AssetResidency): FlatStudio {
  let studio = flatStudios.get(residency);
  if (studio) return studio;
  const { session, pages, textures } = renderer;
  const pool = new Pool();
  const view: FlatStudio["view"] = { views: [] };
  const flat = createPath2d({
    session,
    pool,
    views: view,
    pages,
    textures,
    models: app.registry.entries(ShadingModelKind).map((e) => e.value),
  });
  const slotOf = residency.addMaterialTable(flat.materials);
  pool.textureHandle = (texture) => residency.textureHandle(texture);
  // The studio has no Cameras producing Image Targets.
  pool.imageHandle = () => 0;
  pool.materialSlot = (material) => (material === 0 ? 0 : (slotOf(material) ?? 0xffffffff));
  studio = {
    graph: createRenderGraph(session, {
      features: [...flat.features, compositeFeature(session, view)],
    }),
    view,
    pool,
    path: {
      id: "icicle.thumbnail2d",
      features: ["icicle.sprite.cull", "icicle.transparent2d", "icicle.tonemap"],
    },
    slotOf,
    queue: Promise.resolve(),
  };
  flatStudios.set(residency, studio);
  return studio;
}

const fovY = Math.PI / 6;
type Vec3 = [number, number, number];
const dot = (a: readonly number[], b: readonly number[]) =>
  a.reduce((sum, v, i) => sum + v * (b[i] as number), 0);
const centerOf = (min: readonly number[], max: readonly number[]) =>
  min.map((v, i) => (v + (max[i] as number)) / 2);
const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
const empty = (size: number): Rgba => ({
  width: size,
  height: size,
  data: new Uint8Array(4 * size * size),
});
const unit = (v: Vec3): Vec3 => v.map((c) => c / Math.hypot(...v)) as Vec3;
/** The camera's axes: from the object toward the camera, up and to the right of its front, and level. */
const z = unit([0.45, 0.4, 0.8]);
const x = unit([z[2], 0, -z[0]]);
const y: Vec3 = [z[1] * x[2] - z[2] * x[1], z[2] * x[0] - z[0] * x[2], z[0] * x[1] - z[1] * x[0]];

/** World from view for the camera on the z axis looking at the origin, `distance` away. */
const lookingAtOrigin = (distance: number): number[] =>
  [0, 1, 2].flatMap((row) => [x[row], y[row], z[row], (z[row] as number) * distance] as number[]);

/** How far back the camera sees every corner of the box `[min xyz, max xyz]`, with a margin. */
function distanceToFit(aabb: readonly number[]): number {
  const t = 0.95 * Math.tan(fovY / 2);
  let distance = 0;
  for (let corner = 0; corner < 8; corner++) {
    const p = [0, 1, 2].map((axis) => aabb[(corner >> axis) & 1 ? axis + 3 : axis] as number);
    const reach = Math.max(Math.abs(dot(p, x)), Math.abs(dot(p, y)));
    distance = Math.max(distance, dot(p, z) + reach / t);
  }
  return distance;
}

/** The Renderer and residency of an App rendering now; throws why it is not. */
function live(app: App): { renderer: Renderer; residency: AssetResidency } {
  const renderer = app.world.resource(Renderer);
  const residency = app.world.resource(AssetResidency);
  if (!renderer || !residency) {
    throw new IcicleError("icicle.bad_state", "The App renders nothing: its Host has no GPU.");
  }
  if (renderer.rebuilding) {
    throw new IcicleError(
      "icicle.bad_state",
      "The GPU device was lost; the render side is rebuilding on a new one.",
      { hint: "Step the App until render.graph_snapshot answers, then try again." },
    );
  }
  if (!renderer.enabled) {
    throw new IcicleError("icicle.bad_state", "Rendering is disabled.", {
      hint: 'Call render.set_enabled {"enabled": true}.',
    });
  }
  return { renderer, residency };
}

/** Runs `render` once the studio's last render is done. */
function queued<T>(studio: { queue: Promise<unknown> }, render: () => Promise<T>): Promise<T> {
  const rendered = studio.queue.then(render);
  studio.queue = rendered.catch(() => undefined);
  return rendered;
}

/**
 * Renders `views` into a `size`-pixel square on a transparent background as View `view` sees it.
 * A frame requests its pipelines as it renders; once they settle, the next one draws with them.
 */
async function shoot(
  renderer: Renderer,
  studio: Pick<Studio, "graph" | "view" | "path">,
  size: number,
  view: Pick<CameraView, "projection" | "transform">,
): Promise<Rgba> {
  const { session } = renderer;
  const target = session.createTexture({
    label: "thumbnail",
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  studio.view.views = [
    {
      id: "thumbnail",
      camera: 0 as Entity,
      path: studio.path,
      target,
      order: 0,
      viewport: [0, 0, size, size],
      clearColor: [0, 0, 0, 0],
      layers: 1,
      ...view,
    },
  ];
  try {
    for (let attempt = 0; ; attempt++) {
      studio.graph.render(studio.view.views);
      const pending = session.pipelines.entries().some(([, p]) => p.status === "pending");
      if (!pending || attempt === 2) break;
      await session.pipelines.ready();
    }
    return {
      width: size,
      height: size,
      data: await readPixels(session, target, [0, 0, size, size]),
    };
  } finally {
    target.destroy();
  }
}

/** Meshes, each with its Sections' Studio Material Table slots, placed by a row-major 3x4 matrix. */
interface Shot {
  readonly draws: readonly {
    readonly mesh: GeometryMesh;
    readonly slots: readonly number[];
    readonly world?: readonly number[];
  }[];
  /** The bounding sphere the camera scales to radius 1, and the box `[min xyz, max xyz]` it fits in view. */
  readonly center: readonly number[];
  readonly radius: number;
  readonly box: readonly number[];
  /** A sphere is framed by its radius, half its box's width, rather than by the box's corners. */
  readonly round?: true;
}

/** One Mesh where it is. */
const alone = (mesh: GeometryMesh, slots: readonly number[], round?: true): Shot => ({
  draws: [{ mesh, slots }],
  center: [...mesh.bounds].slice(0, 3),
  radius: mesh.bounds[3] as number,
  box: mesh.aabb,
  ...(round && { round }),
});

/**
 * Renders `pick`'s Meshes seen by a fixed camera that fits their box in view, under forward+'s
 * default light; renders of one GPU Session run one after another.
 */
function render(
  app: App,
  pick: (studio: Studio, residency: AssetResidency) => Shot,
  size: number,
): Promise<Rgba> {
  const { renderer, residency } = live(app);
  const studio = studioOf(app, renderer, residency);
  return queued(studio, () => renderIn(studio, renderer, pick(studio, residency), size));
}

/** Renders the Shot in the Studio, then gives its Instance Pool slots back. */
async function renderIn(
  studio: Studio,
  renderer: Renderer,
  { draws, center, radius, box, round }: Shot,
  size: number,
): Promise<Rgba> {
  if (draws.length === 0) return empty(size);
  // Centered on the origin and scaled to fit a sphere of radius 1, whatever their own size.
  const s = radius > 0 ? 1 / radius : 1;
  const fitted = box.map((v, i) => (v - (center[i % 3] as number)) * s);
  const { instances } = studio;
  let slot = instances.allocate(
    1,
    draws.reduce((n, d) => n + d.mesh.sections.length, 0),
  );
  for (const { mesh, slots, world = identity } of draws) {
    const placed = world.map((v, i) =>
      i % 4 === 3 ? (v - (center[i >> 2] as number)) * s : v * s,
    );
    mesh.sections.forEach((section, i) => {
      instances.write(slot++, {
        world: placed,
        bounds: mesh.bounds,
        firstCluster: section.firstCluster,
        clusterCount: section.clusterCount,
        material: slots[i] as number,
        flags: 0,
        deformVertexBase: mesh.vertexBase,
        staticVertexBase: mesh.staticVertexBase,
        instanceData: 0,
      });
    });
  }
  const projection = { kind: "perspective", fovY, near: 0.1, far: 10 } as Projection;
  try {
    return await shoot(renderer, studio, size, {
      projection: projectionMatrix(projection, size, size),
      transform: lookingAtOrigin(
        round ? (fitted[3] as number) / Math.sin(fovY / 2) / 0.95 : distanceToFit(fitted),
      ),
    });
  } finally {
    instances.free(1);
  }
}

const zero = new ArrayBuffer(Sprite.layout.size);
const words = {
  f32: new Float32Array(zero),
  u32: new Uint32Array(zero),
  i32: new Int32Array(zero),
};
const defaultSprite = Object.fromEntries(
  Object.entries(Sprite.fields).map(([name, field]) => [name, field.read(words, 0)]),
) as Sprite;

interface SpriteDraw {
  readonly sprite: Sprite;
  readonly world: readonly number[];
  readonly key: SortKey;
}

/** Fits the corners of the Sprites' quads in the Flat Studio's orthographic camera. */
async function renderSprites(
  studio: FlatStudio,
  renderer: Renderer,
  draws: readonly SpriteDraw[],
  size: number,
  fill: number,
): Promise<Rgba> {
  if (draws.length === 0) return empty(size);
  const { pool } = studio;
  const min = [Infinity, Infinity, Infinity];
  const max = [-Infinity, -Infinity, -Infinity];
  let count = 0;
  try {
    for (const { sprite, world, key } of draws) {
      const [w, h] = spriteSize(sprite, pool.textureSize);
      if (w === 0 || h === 0) continue;
      pool.allocate(++count);
      pool.write(count, sprite, world, key);
      for (let corner = 0; corner < 4; corner++) {
        const x = ((corner & 1) - sprite.anchor[0]) * w;
        const y = ((corner >> 1) - sprite.anchor[1]) * h;
        for (let row = 0; row < 3; row++) {
          const at = 4 * row;
          const v =
            (world[at] as number) * x + (world[at + 1] as number) * y + (world[at + 3] as number);
          min[row] = Math.min(min[row] as number, v);
          max[row] = Math.max(max[row] as number, v);
        }
      }
    }
    if (count === 0) return empty(size);
    pool.sort();
    const [width, height, depth] = max.map((v, i) => v - (min[i] as number)) as Vec3;
    const [x, y, z] = centerOf(min, max) as Vec3;
    const projection = {
      kind: "orthographic",
      near: -depth / 2 - 1,
      far: depth / 2 + 1,
      scaling: "fixedHeight",
      height: Math.max(width, height) / fill || 1,
    } as Projection;
    return await shoot(renderer, studio, size, {
      projection: projectionMatrix(projection, size, size),
      transform: [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z],
    });
  } finally {
    // Reuse slots in the same order so equal Sort Keys break ties the same way on every shot.
    for (let i = count; i > 0; i--) pool.free(i);
  }
}

const refOf = (app: App, asset: AssetHandle): string => app.assets.info(asset).ref;

const notResident = (ref: string) =>
  new IcicleError(
    "icicle.bad_state",
    `Asset "${ref}" is not resident on the GPU, or a Material it draws with is not.`,
    {
      hint: "render.thumbnail draws Assets the render side holds; the log says why one has no room.",
    },
  );

/**
 * Why `owner` cannot be drawn without `missing`, which the studio does not hold:
 * `icicle.thumbnail_pending` while each of them has a request yet to take effect.
 */
function unready(app: App, owner: AssetHandle, missing: Iterable<AssetHandle>): IcicleError {
  const infos = [...new Set(missing)].map((handle) => app.assets.info(handle));
  if (!infos.every(({ pending }) => pending)) return notResident(refOf(app, owner));
  const waitingFor = infos.map(({ ref, generation }) => ({ ref, generation }));
  return new IcicleError(
    "icicle.thumbnail_pending",
    `Assets "${refOf(app, owner)}" draws with have requests yet to take effect.`,
    {
      details: { waitingFor },
      hint: "Retry when asset.changes reports these generations or later ones.",
    },
  );
}

/** The Studio slots of `materials`, which `owner` draws with. */
function slotsOf(
  app: App,
  owner: AssetHandle,
  materials: readonly AssetHandle[],
  slotOf: Studio["slotOf"],
  overrides?: Parameters<MeshExtractTarget["resolve"]>[2],
): number[] {
  const absent = new Set<AssetHandle>();
  const lookup = (material: AssetHandle) => {
    const slot = slotOf(material);
    if (slot === undefined && material !== 0) absent.add(material);
    return slot;
  };
  const slots = materials.map((material) => meshMaterialSlot(material, overrides, lookup));
  if (slots.every((slot) => slot !== undefined)) return slots;
  throw unready(app, owner, [...absent]);
}

/** A Mesh with its Sections' default Materials, filling the image. */
export const meshThumbnailer: Thumbnailer = {
  id: "icicle.mesh",
  draw: (app, asset, size) =>
    render(
      app,
      ({ slotOf }, residency) => {
        const resident = residency.mesh(asset);
        if (!resident) throw notResident(refOf(app, asset));
        return alone(resident.mesh, slotsOf(app, asset, resident.materials, slotOf));
      },
      size,
    ),
};

/**
 * A Material on a sphere filling the image if the App has forward+ and the Material participates in
 * it. Other Materials are drawn on a white Sprite filling the image.
 */
const materialThumbnailer: Thumbnailer = {
  id: "icicle.material",
  draw(app, asset, size) {
    const { renderer, residency } = live(app);
    const studio = renderer.paths.has(forwardPlusPath.id)
      ? studioOf(app, renderer, residency)
      : undefined;
    if (studio && studio.slotOf(asset) !== undefined) {
      return queued(studio, () => {
        const slot = studio.slotOf(asset);
        if (slot === undefined) throw notResident(refOf(app, asset));
        studio.sphere ??= residency.geometry.add(uvSphere(16, 32));
        return renderIn(studio, renderer, alone(studio.sphere, [slot], true), size);
      });
    }
    const flat = flatStudioOf(app, renderer, residency);
    return queued(flat, () => {
      const slot = flat.slotOf(asset);
      if (slot === undefined) throw notResident(refOf(app, asset));
      return renderSprites(
        flat,
        renderer,
        [
          {
            sprite: { ...defaultSprite, size: [1, 1], material: asset },
            world: identity,
            key: sortKey(0, 0, 0),
          },
        ],
        size,
        1,
      );
    });
  },
};

/** The Thumbnailers both Render Path Plugins use. */
export const StudioThumbnailersPlugin: Plugin = definePlugin({
  name: "icicle.studioThumbnailers",
  build(app) {
    app.add(ThumbnailerKind, materialThumbnailer).add(ThumbnailerKind, sceneThumbnailer);
  },
});

type SceneAssetValue = string | JsonObject | null;

type SceneComponents = {
  readonly "icicle.ChildOf"?: { readonly parent?: string | null };
  readonly "icicle.MaterialOverrides"?: {
    readonly from?: readonly SceneAssetValue[];
    readonly to?: readonly SceneAssetValue[];
  };
  readonly "icicle.MeshRenderer"?: {
    readonly mesh?: string | null;
    readonly material?: SceneAssetValue;
  };
  readonly "icicle.SceneInstance"?: { readonly scene?: string | null };
  readonly "icicle.Sorting"?: Partial<Sorting>;
  readonly "icicle.Sprite"?: Partial<Omit<Sprite, "texture" | "material">> & {
    readonly texture?: SceneAssetValue;
    readonly material?: SceneAssetValue;
  };
  readonly "icicle.Transform"?: Partial<Transform>;
};

interface SceneDraw {
  readonly components: SceneComponents;
  readonly world: readonly number[];
}

interface ScenePlacement {
  readonly asset: AssetHandle;
  readonly world?: readonly number[] | undefined;
  readonly parent?: ScenePlacement;
}

/** The drawable Entities of the Scene and its Instances, in the order they would spawn. */
function sceneDraws(
  app: App,
  asset: AssetHandle,
  store: AssetStore,
  handleOf: (ref: string) => AssetHandle,
): SceneDraw[] {
  const withTransform = new Set(
    app.registry
      .entries(ComponentKind)
      .filter(({ value }) => {
        const required = new Set([value]);
        for (const component of required) {
          if (component === Transform) return true;
          for (const dependency of component.requires) required.add(dependency);
        }
        return false;
      })
      .map(({ id }) => id),
  );
  const draws: SceneDraw[] = [];
  const placements: ScenePlacement[] = [{ asset }];
  for (const placement of placements) {
    const scene = store.get(placement.asset) as Scene | undefined;
    if (scene === undefined && store.info(placement.asset).pending) {
      throw unready(app, asset, [placement.asset]);
    }
    if (!Array.isArray(scene?.entities)) {
      throw new IcicleError(
        "icicle.bad_state",
        `Asset "${refOf(app, placement.asset)}" does not hold a drawable Scene.`,
      );
    }
    const byId = new Map(scene.entities.map((e) => [e.id, e.components as SceneComponents]));
    const worlds = new Map<string, readonly number[] | undefined>();
    const worldOf = (id: string): readonly number[] | undefined => {
      if (worlds.has(id)) return worlds.get(id);
      const path = new Map<string, Partial<Transform> | undefined>();
      let cursor: string | undefined = id;
      let world: readonly number[] | undefined;
      // Collect ancestors first, then place from the nearest resolved ancestor down to id.
      while (cursor !== undefined) {
        if (worlds.has(cursor)) {
          world = worlds.get(cursor);
          break;
        }
        const components = byId.get(cursor);
        if (!components || !Object.keys(components).some((key) => withTransform.has(key))) {
          worlds.set(cursor, undefined);
          break;
        }
        path.set(cursor, components["icicle.Transform"]);
        const child = components["icicle.ChildOf"];
        if (child === undefined) {
          world = placement.world;
          break;
        }
        const parent = child?.parent;
        cursor = parent && !path.has(parent) ? parent : undefined;
      }
      for (const [placed, transform] of [...path].reverse()) {
        world = globalMatrix(transform ?? {}, world);
        worlds.set(placed, world);
      }
      return world;
    };
    for (const [id, components] of byId) {
      const world = worldOf(id);
      if (components["icicle.MeshRenderer"]?.mesh || components["icicle.Sprite"]) {
        if (world) draws.push({ components, world });
      }
      const ref = components["icicle.SceneInstance"]?.scene;
      if (!ref) continue;
      const nested = handleOf(ref);
      for (
        let ancestor: ScenePlacement | undefined = placement;
        ancestor;
        ancestor = ancestor.parent
      ) {
        if (ancestor.asset === nested) {
          throw new IcicleError(
            "icicle.bad_state",
            `Scene Instance references "${ref}" in its own ancestry.`,
          );
        }
      }
      placements.push({ asset: nested, world, parent: placement });
    }
  }
  return draws;
}

/** A Scene's MeshRenderers or Sprites where their Transforms and Hierarchy put them. */
const sceneThumbnailer: Thumbnailer = {
  id: "icicle.scene",
  async draw(app, asset, size) {
    const { renderer, residency } = live(app);
    const store = app.world.resource(AssetsResource) as AssetStore;
    const handleOf = (ref: SceneAssetValue | undefined): AssetHandle => {
      if (!ref) return 0;
      if (typeof ref !== "string") {
        const inline = sceneInlineAsset(ref);
        if (inline !== undefined) return inline;
        throw new IcicleError("icicle.bad_state", "The Scene's inline Asset could not be loaded.");
      }
      try {
        const handle = store.lookup(ref);
        if (handle !== undefined) return handle;
      } catch {}
      throw notResident(ref);
    };
    const entities = sceneDraws(app, asset, store, handleOf);
    if (
      renderer.paths.has(forwardPlusPath.id) &&
      entities.some(({ components }) => components["icicle.MeshRenderer"]?.mesh)
    ) {
      const studio = studioOf(app, renderer, residency);
      return queued(studio, () => {
        const draws: Shot["draws"][number][] = [];
        const min = [Infinity, Infinity, Infinity];
        const max = [-Infinity, -Infinity, -Infinity];
        for (const { components, world } of entities) {
          const meshRenderer = components["icicle.MeshRenderer"];
          if (!meshRenderer?.mesh) continue;
          const mesh = handleOf(meshRenderer.mesh);
          const resident = residency.mesh(mesh);
          if (!resident) throw unready(app, asset, [mesh]);
          const material = handleOf(meshRenderer.material);
          const materials = material ? resident.materials.map(() => material) : resident.materials;
          const swaps = components["icicle.MaterialOverrides"];
          const overrides = swaps && {
            from: swaps.from?.map(handleOf) ?? [],
            to: swaps.to?.map(handleOf) ?? [],
          };
          const slots = slotsOf(app, mesh, materials, studio.slotOf, overrides);
          draws.push({ mesh: resident.mesh, slots, world });
          const { aabb } = resident.mesh;
          for (let corner = 0; corner < 8; corner++) {
            const p = [0, 1, 2].map((a) => aabb[(corner >> a) & 1 ? a + 3 : a] as number);
            for (let row = 0; row < 3; row++) {
              const at = 4 * row;
              const v = dot(world.slice(at, at + 3), p) + (world[at + 3] as number);
              min[row] = Math.min(min[row] as number, v);
              max[row] = Math.max(max[row] as number, v);
            }
          }
        }
        const center = centerOf(min, max);
        const radius = Math.hypot(...max.map((v, i) => v - (center[i] as number)));
        return renderIn(studio, renderer, { draws, center, radius, box: [...min, ...max] }, size);
      });
    }
    if (
      renderer.paths.has(path2d.id) &&
      entities.some(({ components }) => components["icicle.Sprite"])
    ) {
      const studio = flatStudioOf(app, renderer, residency);
      const scene = store.get(asset) as Scene;
      const layers = scene.resources?.[SortingLayers.id] as unknown as
        | readonly SortingLayer[]
        | undefined;
      return queued(studio, () => {
        const draws: SpriteDraw[] = [];
        for (const { components, world } of entities) {
          const raw = components["icicle.Sprite"];
          if (!raw) continue;
          const material = handleOf(raw.material);
          const texture = raw.source === "image" ? 0 : handleOf(raw.texture);
          const sprite = { ...defaultSprite, ...raw, texture, material };
          if (material !== 0 && studio.slotOf(material) === undefined) {
            throw unready(app, asset, [material]);
          }
          if (texture !== 0) {
            const { state, pending } = app.assets.info(texture);
            if (state === "loading" && pending) throw unready(app, asset, [texture]);
          }
          draws.push({
            sprite,
            world,
            key: spriteSortKey(components["icicle.Sorting"], world, layers),
          });
        }
        return renderSprites(studio, renderer, draws, size, 0.95);
      });
    }
    return empty(size);
  },
};

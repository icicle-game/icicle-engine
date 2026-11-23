import {
  type App,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  type Entity,
  globalMatrix,
  IcicleError,
  type Scene,
  type Transform,
} from "@icicle-engine/core";
import { createRenderGraph, type RenderGraph } from "@icicle-engine/gpu";
import { compositeFeature } from "../features/composite.ts";
import { createPath2d } from "../features/path-2d.ts";
import { createForwardPlus } from "../forward-plus/forward-plus.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import type { GeometryMesh, MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { sortKey } from "../sprites/sort-key.ts";
import { AssetResidency } from "./asset-residency.ts";
import { type CameraView, type Projection, projectionMatrix } from "./camera.ts";
import type { Rgba } from "./preview.ts";
import { Renderer, readPixels } from "./render-plugin.ts";
import { Pool } from "./sprites.ts";
import type { Thumbnailer } from "./thumbnails.ts";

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
  readonly sphere: GeometryMesh;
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
    sphere: residency.geometry.add(uvSphere(16, 32)),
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
  const path2d = createPath2d({
    session,
    pool,
    views: view,
    pages,
    textures,
    models: app.registry.entries(ShadingModelKind).map((e) => e.value),
  });
  studio = {
    graph: createRenderGraph(session, {
      features: [...path2d.features, compositeFeature(session, view)],
    }),
    view,
    pool,
    path: {
      id: "icicle.thumbnail2d",
      features: ["icicle.sprite.cull", "icicle.transparent2d", "icicle.tonemap"],
    },
    slotOf: residency.addMaterialTable(path2d.materials),
    queue: Promise.resolve(),
  };
  flatStudios.set(residency, studio);
  return studio;
}

const fovY = Math.PI / 6;
type Vec3 = [number, number, number];
const dot = (a: readonly number[], b: readonly number[]) =>
  a.reduce((sum, v, i) => sum + v * (b[i] as number), 0);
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
  if (draws.length === 0)
    return { width: size, height: size, data: new Uint8Array(4 * size * size) };
  // Centered on the origin and scaled to fit a sphere of radius 1, whatever their own size.
  const s = radius > 0 ? 1 / radius : 1;
  const fitted = box.map((v, i) => (v - (center[i % 3] as number)) * s);
  const { instances } = studio;
  let slot = instances.allocate(
    1,
    draws.reduce((n, d) => n + d.mesh.sections.length, 0),
  );
  for (const { mesh, slots, world = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0] } of draws) {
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

/** Renders a white Sprite of the Material in Flat Studio slot `material`, filling the image. */
async function renderSprite(
  studio: FlatStudio,
  renderer: Renderer,
  material: number,
  size: number,
): Promise<Rgba> {
  const { pool } = studio;
  const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];
  pool.allocate(1);
  pool.write(
    1,
    {
      source: "texture",
      texture: 0,
      image: 0,
      rect: [0, 0, 1, 1],
      color: [1, 1, 1, 1],
      size: [1, 1],
      anchor: [0.5, 0.5],
      flags: 0,
      material,
    },
    identity,
    sortKey(0, 0, 0),
  );
  pool.sort();
  const projection = {
    kind: "orthographic",
    near: -1,
    far: 1,
    scaling: "fixedHeight",
    height: 1,
  } as Projection;
  try {
    return await shoot(renderer, studio, size, {
      projection: projectionMatrix(projection, size, size),
      transform: identity,
    });
  } finally {
    pool.free(1);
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
): number[] {
  const slots = materials.map(slotOf);
  if (slots.every((slot) => slot !== undefined)) return slots;
  throw unready(
    app,
    owner,
    materials.filter((_, i) => slots[i] === undefined),
  );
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
 * A Material on a sphere filling the image, or when only the 2D Render Path draws it, on a white
 * Sprite filling it.
 */
export const materialThumbnailer: Thumbnailer = {
  id: "icicle.material",
  draw(app, asset, size) {
    const { renderer, residency } = live(app);
    const studio = studioOf(app, renderer, residency);
    if (studio.slotOf(asset) === undefined) {
      const flat = flatStudioOf(app, renderer, residency);
      return queued(flat, () => {
        const slot = flat.slotOf(asset);
        if (slot === undefined) throw notResident(refOf(app, asset));
        return renderSprite(flat, renderer, slot, size);
      });
    }
    return queued(studio, () => {
      const slot = studio.slotOf(asset);
      if (slot === undefined) throw notResident(refOf(app, asset));
      return renderIn(studio, renderer, alone(studio.sphere, [slot], true), size);
    });
  },
};

type SceneComponents = {
  readonly "icicle.ChildOf"?: { readonly parent?: string };
  readonly "icicle.MeshRenderer"?: {
    readonly mesh?: string | null;
    readonly material?: string | null;
  };
  readonly "icicle.Transform"?: Partial<Transform>;
};

/**
 * A Scene's MeshRenderers where their Transforms and ChildOf put them, together filling the image.
 * shortcut: Scene Instances inside it and Sprites are left out; draw them when Scenes nest or are 2D.
 */
export const sceneThumbnailer: Thumbnailer = {
  id: "icicle.scene",
  draw: (app, asset, size) =>
    render(
      app,
      ({ slotOf }, residency) => {
        const store = app.world.resource(AssetsResource) as AssetStore;
        const { entities } = store.get(asset) as Scene;
        const byId = new Map(entities.map((e) => [e.id, e.components as SceneComponents]));
        const worlds = new Map<string, readonly number[]>();
        const worldOf = (id: string, seen = new Set<string>()): readonly number[] => {
          const known = worlds.get(id);
          if (known) return known;
          seen.add(id);
          const c = byId.get(id);
          const parent = c?.["icicle.ChildOf"]?.parent;
          const t = c?.["icicle.Transform"];
          const world = globalMatrix(
            {
              translation: t?.translation ?? [0, 0, 0],
              rotation: t?.rotation ?? [0, 0, 0, 1],
              scale: t?.scale ?? [1, 1, 1],
            },
            parent !== undefined && byId.has(parent) && !seen.has(parent)
              ? worldOf(parent, seen)
              : undefined,
          );
          worlds.set(id, world);
          return world;
        };
        // An Asset no one requested has no Handle.
        const handleOf = (ref: string): AssetHandle => {
          try {
            return store.refs().indexOf(store.canonical(ref)) + 1;
          } catch {
            return 0;
          }
        };
        const draws: Shot["draws"][number][] = [];
        const min = [Infinity, Infinity, Infinity];
        const max = [-Infinity, -Infinity, -Infinity];
        for (const { id } of entities) {
          const renderer = byId.get(id)?.["icicle.MeshRenderer"];
          if (!renderer?.mesh) continue;
          const mesh = handleOf(renderer.mesh);
          if (mesh === 0) throw notResident(renderer.mesh);
          const resident = residency.mesh(mesh);
          if (!resident) throw unready(app, asset, [mesh]);
          const material = renderer.material ? handleOf(renderer.material) : 0;
          if (renderer.material && material === 0) throw notResident(renderer.material);
          const materials = material ? resident.materials.map(() => material) : resident.materials;
          const world = worldOf(id);
          draws.push({ mesh: resident.mesh, slots: slotsOf(app, mesh, materials, slotOf), world });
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
        const center = min.map((v, i) => (v + (max[i] as number)) / 2);
        const radius = Math.hypot(...max.map((v, i) => v - (center[i] as number)));
        return { draws, center, radius, box: [...min, ...max] };
      },
      size,
    ),
};

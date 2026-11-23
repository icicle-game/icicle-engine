import { type App, type AssetHandle, type Entity, IcicleError } from "@icicle-engine/core";
import { createRenderGraph, type RenderGraph } from "@icicle-engine/gpu";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus } from "../forward-plus/forward-plus.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import type { GeometryMesh, MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { AssetResidency } from "./asset-residency.ts";
import { type CameraView, type Projection, projectionMatrix } from "./camera.ts";
import type { Rgba } from "./preview.ts";
import { Renderer, readPixels } from "./render-plugin.ts";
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

/** Each GPU Session's Studio, by the residency made on it. */
const studios = new WeakMap<AssetResidency, Studio>();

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

/**
 * Renders `mesh` with the Materials in Studio Material Table `slots`, seen by a fixed camera that
 * fits its bounding box in view, under forward+'s default light, into a `size`-pixel square on a
 * transparent background; renders of one GPU Session run one after another.
 */
async function render(
  app: App,
  pick: (
    studio: Studio,
    residency: AssetResidency,
  ) => { mesh: GeometryMesh; slots: number[]; round?: true },
  size: number,
): Promise<Rgba> {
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
  const studio = studioOf(app, renderer, residency);
  const rendered = studio.queue.then(() =>
    renderIn(studio, renderer, pick(studio, residency), size),
  );
  studio.queue = rendered.catch(() => undefined);
  return rendered;
}

/** Renders the picked Mesh in the Studio, then gives its Instance Pool slots and target back. */
async function renderIn(
  studio: Studio,
  renderer: Renderer,
  { mesh, slots, round }: { mesh: GeometryMesh; slots: number[]; round?: true },
  size: number,
): Promise<Rgba> {
  const { session } = renderer;
  const target = session.createTexture({
    label: "thumbnail",
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  // Centered on the origin and scaled to fit a sphere of radius 1, whatever the Mesh's own size.
  const [cx, cy, cz, radius] = mesh.bounds as [number, number, number, number];
  const s = radius > 0 ? 1 / radius : 1;
  const box = mesh.aabb.map((v, i) => (v - ([cx, cy, cz][i % 3] as number)) * s);
  const { instances } = studio;
  const first = instances.allocate(1, mesh.sections.length);
  mesh.sections.forEach((section, i) => {
    instances.write(first + i, {
      world: [s, 0, 0, -cx * s, 0, s, 0, -cy * s, 0, 0, s, -cz * s],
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
  const projection = { kind: "perspective", fovY, near: 0.1, far: 10 } as Projection;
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
      projection: projectionMatrix(projection, size, size),
      // A sphere is framed by its radius, half its box's width, rather than by the box's corners.
      transform: lookingAtOrigin(
        round ? (s * (mesh.aabb[3] as number)) / Math.sin(fovY / 2) / 0.95 : distanceToFit(box),
      ),
    },
  ];
  try {
    // A frame requests its pipelines as it renders; once they settle, the next one draws with them.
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
    instances.free(1);
    target.destroy();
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

/** A Mesh with its Sections' default Materials, filling the image. */
export const meshThumbnailer: Thumbnailer = {
  id: "icicle.mesh",
  draw: (app, asset, size) =>
    render(
      app,
      ({ slotOf }, residency) => {
        const resident = residency.mesh(asset);
        if (!resident) throw notResident(refOf(app, asset));
        const slots = resident.materials.map(slotOf);
        const missing = new Set(resident.materials.filter((_, i) => slots[i] === undefined));
        if (missing.size > 0) {
          const materials = [...missing].map((material) => app.assets.info(material));
          if (materials.every(({ pending }) => pending)) {
            const waitingFor = materials.map(({ ref, generation }) => ({ ref, generation }));
            throw new IcicleError(
              "icicle.thumbnail_pending",
              `Materials of "${refOf(app, asset)}" have requests yet to take effect.`,
              {
                details: { waitingFor },
                hint: "Retry when asset.changes reports these generations or later ones.",
              },
            );
          }
          throw notResident(refOf(app, asset));
        }
        return { mesh: resident.mesh, slots: slots as number[] };
      },
      size,
    ),
};

/** A Material on a sphere filling the image. */
export const materialThumbnailer: Thumbnailer = {
  id: "icicle.material",
  draw: (app, asset, size) =>
    render(
      app,
      ({ slotOf, sphere }) => {
        const slot = slotOf(asset);
        if (slot === undefined) throw notResident(refOf(app, asset));
        return { mesh: sphere, slots: [slot], round: true };
      },
      size,
    ),
};

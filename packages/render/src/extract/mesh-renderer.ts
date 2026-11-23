import {
  AnimationPlugin,
  AssetEvent,
  added,
  asset,
  type Chunk,
  type Component,
  ComponentKind,
  component,
  definePlugin,
  Extract,
  type Field,
  GlobalTransform,
  type ObjectResource,
  objectResource,
  PerfCounterKind,
  type Plugin,
  query,
  ResourceKind,
  read,
  readMessages,
  removed,
  type System,
  system,
  Transform,
  world,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { OutlineReach } from "../materials/shading-model.ts";
import type { GeometryMesh } from "../pools/geometry-pool.ts";
import type { InstancePool } from "../pools/instance-pool.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";

/** Draws a Mesh at the Entity's GlobalTransform; `material` 0 draws each Section with its default Material. */
export const MeshRenderer: Component<{
  readonly mesh: Field<number>;
  readonly material: Field<number>;
}> = component(
  "icicle.MeshRenderer",
  1,
  { mesh: asset("icicle.mesh"), material: asset("icicle.material") },
  { track: true, requires: [Transform] },
);

/** A MeshRenderer's Mesh as it is resident on the GPU, and each Section's Material Table slot. */
export interface ResolvedMesh {
  readonly mesh: GeometryMesh;
  readonly materials: readonly number[];
}

/** Where Extract puts MeshRenderers: the Instance Pool it fills and uploads, and how Asset Handles resolve. */
export interface MeshExtractTarget {
  readonly session: GpuSession;
  readonly instances: InstancePool;
  /** Undefined while the Mesh or a Material is not resident; such an Entity gets no slots. */
  resolve(mesh: number, material: number): ResolvedMesh | undefined;
  /** How far the Hull Outline of the Material in Material Table slot `material` reaches past its Mesh; undefined, or left out, when unknown. */
  outlineReach?(material: number): OutlineReach | undefined;
}

export const MeshExtract: ObjectResource<MeshExtractTarget> = objectResource<MeshExtractTarget>(
  "icicle.MeshExtract",
  1,
  { state: false },
);

const terms = [read(GlobalTransform), read(MeshRenderer)] as const;

/** Targets Extract has placed every MeshRenderer in. */
const placed = new WeakSet<MeshExtractTarget>();

/** Writes one Entity's records, first taking a slot per Section if its slot count does not match. */
function place(
  target: MeshExtractTarget,
  entity: number,
  world: ArrayLike<number>,
  mesh: number,
  material: number,
): void {
  const { instances } = target;
  const resolved = target.resolve(mesh, material);
  const count = resolved?.mesh.sections.length ?? 0;
  if (instances.slotsOf(entity)?.count !== count) {
    instances.free(entity);
    if (count > 0) instances.allocate(entity, count);
  }
  const first = instances.slotsOf(entity)?.first;
  if (!resolved || first === undefined) return;
  const { vertexBase, staticVertexBase, bounds } = resolved.mesh;
  resolved.mesh.sections.forEach((section, i) => {
    instances.write(first + i, {
      world,
      bounds,
      firstCluster: section.firstCluster,
      clusterCount: section.clusterCount,
      material: resolved.materials[i] ?? 0,
      flags: 0,
      deformVertexBase: vertexBase,
      staticVertexBase,
      instanceData: 0,
    });
  });
}

const extractMeshRenderers: System = system(
  "icicle.meshRenderer.extract",
  {
    world: world(),
    loaded: readMessages(AssetEvent),
    added: readMessages(added(MeshRenderer)),
    removed: readMessages(removed(MeshRenderer)),
    all: query(terms),
    moved: query(terms, { changed: [GlobalTransform] }),
    edited: query(terms, { changed: [MeshRenderer] }),
  },
  ({ world, loaded, added, removed, all, moved, edited }) => {
    // No GPU, nothing resident: MeshRenderers stay unplaced.
    const target = world.resource(MeshExtract);
    if (!target) return;
    // Assets that took effect may resolve differently, and a new target is empty, so every Entity is placed again.
    const reload = [...loaded].length > 0 || !placed.has(target);
    placed.add(target);
    // Removals first, so an Entity that lost and regained its MeshRenderer gets fresh slots.
    for (const { entity } of removed) target.instances.free(entity);
    for (const { entity } of added) {
      const row = all.get(entity);
      if (row) place(target, entity, row[0].matrix, row[1].mesh, row[1].material);
    }
    const done = new Set<Chunk>();
    const changed = reload ? all.chunks() : [...moved.chunks(), ...edited.chunks()];
    for (const chunk of changed) {
      if (done.has(chunk)) continue;
      done.add(chunk);
      const g = chunk.column(GlobalTransform);
      const m = chunk.column(MeshRenderer);
      if (!g || !m) continue;
      for (let row = 0; row < chunk.length; row++) {
        const at = row * g.stride + (g.at.matrix as number);
        const mesh = m.u32[row * m.stride + (m.at.mesh as number)] as number;
        const material = m.u32[row * m.stride + (m.at.material as number)] as number;
        place(target, chunk.entities[row] as number, g.f32.subarray(at, at + 12), mesh, material);
      }
    }
    target.instances.upload(target.session);
  },
);

/** MeshRenderer and the Extract System that keeps the Instance Pool in step with it. */
export const MeshRendererPlugin: Plugin = definePlugin({
  name: "icicle.meshRenderer",
  requires: [AnimationPlugin, RenderAssetsPlugin],
  build(app) {
    app
      .add(ComponentKind, MeshRenderer)
      .add(ResourceKind, MeshExtract)
      .add(PerfCounterKind, {
        id: "icicle.render.instances",
        // Before GPU culling: every MeshRenderer whose Mesh and Materials are resident.
        read: (app) => app.world.resource(MeshExtract)?.instances.entities ?? 0,
      })
      .addSystems(Extract, [extractMeshRenderers]);
  },
});

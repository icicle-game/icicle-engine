import {
  added,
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
  type Plugin,
  query,
  ResourceKind,
  read,
  readMessages,
  removed,
  res,
  type System,
  system,
  Transform,
  TransformPlugin,
  u32,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { GeometryMesh } from "../pools/geometry-pool.ts";
import type { InstancePool } from "../pools/instance-pool.ts";

/** Draws a Mesh at the Entity's GlobalTransform; both fields are Asset Handles, 0 being none. */
export const MeshRenderer: Component<{
  readonly mesh: Field<number>;
  readonly material: Field<number>;
}> = component(
  "icicle.MeshRenderer",
  1,
  { mesh: u32, material: u32 },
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
  /** Undefined while the Mesh is not resident; such an Entity gets slots when its Chunk next changes. */
  resolve(mesh: number, material: number): ResolvedMesh | undefined;
}

export const MeshExtract: ObjectResource<MeshExtractTarget> = objectResource<MeshExtractTarget>(
  "icicle.meshExtract",
  1,
  { state: false },
);

const terms = [read(GlobalTransform), read(MeshRenderer)] as const;

/** Writes one Entity's records, first taking a slot per Section if its slot count does not match. */
function place(
  { instances, resolve }: MeshExtractTarget,
  entity: number,
  world: ArrayLike<number>,
  mesh: number,
  material: number,
): void {
  const resolved = resolve(mesh, material);
  const sections = resolved?.mesh.sections ?? [];
  let first = instances.slotsOf(entity)?.first;
  if (instances.slotsOf(entity)?.count !== sections.length) {
    instances.free(entity);
    first = sections.length > 0 ? instances.allocate(entity, sections.length) : undefined;
  }
  if (!resolved || first === undefined) return;
  const { vertexBase, bounds } = resolved.mesh;
  sections.forEach((section, i) => {
    instances.write((first as number) + i, {
      world,
      bounds,
      firstCluster: section.firstCluster,
      clusterCount: section.clusterCount,
      material: resolved.materials[i] ?? 0,
      flags: 0,
      deformVertexBase: vertexBase,
      staticVertexBase: vertexBase,
      instanceData: 0,
    });
  });
}

const extractMeshRenderers: System = system(
  "icicle.extract.meshRenderers",
  {
    target: res(MeshExtract),
    added: readMessages(added(MeshRenderer)),
    removed: readMessages(removed(MeshRenderer)),
    all: query(terms),
    moved: query(terms, { changed: [GlobalTransform] }),
    edited: query(terms, { changed: [MeshRenderer] }),
  },
  ({ target, added, removed, all, moved, edited }) => {
    // Removals first, so an Entity that lost and regained its MeshRenderer gets fresh slots.
    for (const { entity } of removed) target.instances.free(entity);
    for (const { entity } of added) {
      const row = all.get(entity);
      if (row) place(target, entity, row[0].matrix, row[1].mesh, row[1].material);
    }
    const done = new Set<Chunk>();
    for (const chunk of [...moved.chunks(), ...edited.chunks()]) {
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
  requires: [TransformPlugin],
  build(app) {
    app
      .add(ComponentKind, MeshRenderer)
      .add(ResourceKind, MeshExtract)
      .addSystems(Extract, [extractMeshRenderers]);
  },
});

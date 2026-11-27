import {
  defineObjectResource,
  defineSystem,
  type Entity,
  Extract,
  GlobalTransform,
  Joint,
  MorphWeights,
  type ObjectResource,
  type PlacedSystem,
  query,
  read,
  SkinnedMesh,
  world,
} from "@icicle-engine/core";
import type { Deformer as DeformerInstance, DeformPose } from "../deform/deformer.ts";

export type Deformer = DeformerInstance;

/** The Deformer the default 3D Render Path poses deformed MeshRenderers with. */
export const Deformer: ObjectResource<Deformer> = defineObjectResource<Deformer>(
  "icicle.Deformer",
  { state: false },
);

const joints = query([read(Joint), read(GlobalTransform)]);

/**
 * Hands the Deformer this frame's Joint Pool, each Skeleton's joints by index with Skeletons in the
 * order their first joint comes, the Morph weight table, and each deformed Entity's pose.
 */
export const extractDeform: PlacedSystem = defineSystem({
  id: "icicle.deform.extract",
  on: Extract,
  after: ["icicle.meshRenderer.extract"],
  params: { world: world() },
  run({ world }) {
    const deformer = world.resource(Deformer);
    if (!deformer) return;
    const bases = new Map<Entity, number>();
    world.query(joints).forEach(({ skeleton, index }) => {
      bases.set(skeleton, Math.max(bases.get(skeleton) ?? 0, index + 1));
    });
    let total = 0;
    for (const [skeleton, count] of bases) {
      bases.set(skeleton, total);
      total += count;
    }
    const pool = new Float32Array(12 * total);
    world.query(joints).forEach(({ skeleton, index }, { matrix }) => {
      pool.set(matrix, 12 * ((bases.get(skeleton) as number) + index));
    });
    const weights: number[] = [];
    const instances = new Map<number, DeformPose>();
    for (const entity of deformer.entities()) {
      const global = world.get(entity, GlobalTransform);
      if (!global) continue;
      const skeleton = world.get(entity, SkinnedMesh)?.skeleton;
      const morph = world.get(entity, MorphWeights)?.weights;
      instances.set(entity, {
        world: global.matrix,
        joints: skeleton === undefined ? undefined : bases.get(skeleton),
        weights: morph ? weights.push(...morph) - morph.length : undefined,
      });
    }
    deformer.pose({ joints: pool, weights: new Float32Array(weights), instances });
  },
});

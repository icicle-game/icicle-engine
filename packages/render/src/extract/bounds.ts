import {
  ComponentKind,
  defineMethod,
  type Entity,
  entityRef,
  GlobalTransform,
  type MethodOf,
  type Nullable,
  type Optional,
  resolveEntity,
  schema,
} from "@icicle-engine/core";
import type { Bounds } from "../protocol.ts";
import { MeshExtract, MeshRenderer } from "./mesh-renderer.ts";
import { Sprite, SpritePool, spriteSize } from "./sprites.ts";

export type { Bounds };

const numbers = schema.array(schema.number());

/** `render.bounds`: world-space axis-aligned bounding box of the given Entities' resident Meshes and Sprites. */
export const boundsMethod: MethodOf<"render.bounds"> = defineMethod({
  id: "render.bounds",
  summary:
    "The world-space axis-aligned box around the resident Meshes and the Sprites the given Entities draw, as of their GlobalTransforms now; null when none draws one.",
  effect: "read",
  params: schema.object({ entities: schema.array(entityRef) }),
  result: schema.union(schema.object({ min: numbers, max: numbers }), schema.literal(null)),
  handle({ entities }, app) {
    const { world, registry } = app;
    const has = (c: unknown) => registry.entries(ComponentKind).some((e) => e.value === c);
    const meshes = has(MeshRenderer) ? world.resource(MeshExtract) : undefined;
    const sprites = has(Sprite) ? world.resource(SpritePool) : undefined;
    /** The local box an Entity draws, min then max corner: its Mesh's, or its Sprite's quad. */
    const localBox = (entity: Entity): Optional<readonly number[]> => {
      const renderer = meshes && world.get(entity, MeshRenderer);
      if (renderer) return meshes?.resolve(renderer.mesh, renderer.material)?.mesh.aabb;
      const sprite = sprites && world.get(entity, Sprite);
      if (!(sprites && sprite)) return undefined;
      const [w, h] = spriteSize(sprite, sprites.textureSize);
      const [ax, ay] = sprite.anchor;
      return [-ax * w, -ay * h, 0, (1 - ax) * w, (1 - ay) * h, 0];
    };
    let box: Nullable<Bounds> = null;
    entities.forEach((ref, i) => {
      const entity = resolveEntity(world, ref, `entities[${i}]`);
      const global = world.get(entity, GlobalTransform);
      const aabb = localBox(entity);
      if (!(aabb && global)) return;
      const m = global.matrix;
      const at = (k: number) => m[k] as number;
      const half = [0, 1, 2].map((k) => ((aabb[k + 3] as number) - (aabb[k] as number)) / 2);
      const center = [0, 1, 2].map((k) => (aabb[k] as number) + (half[k] as number));
      for (let r = 0; r < 3; r++) {
        const row = [at(4 * r), at(4 * r + 1), at(4 * r + 2)];
        const c = row.reduce((sum, v, k) => sum + v * (center[k] as number), at(4 * r + 3));
        // The transformed box's half extent along world axis r: |row| dotted with the local one.
        const e = row.reduce((sum, v, k) => sum + Math.abs(v) * (half[k] as number), 0);
        box ??= { min: [Infinity, Infinity, Infinity], max: [-Infinity, -Infinity, -Infinity] };
        box.min[r] = Math.min(box.min[r] as number, c - e);
        box.max[r] = Math.max(box.max[r] as number, c + e);
      }
    });
    return box;
  },
});

import type { Nullable, Optional } from "@icicle-engine/core";
import type { BakedMeshSdf } from "@icicle-engine/render";
import { copyIn, withImportWasm } from "./import-wasm.ts";

export interface MeshSdfBakeOptions {
  /** Max-axis voxel resolution (`"auto"`: one voxel per 10 cm within 16..48, `0` disables SDF baking). */
  readonly resolution?: Optional<number | "auto">;
}

/**
 * Deterministically bakes a local-space 3D signed distance field for one Mesh Section.
 * Gives null when `resolution === 0` or the section has no non-degenerate triangles; throws when an
 * index or a vertex it uses is not a valid one.
 */
export async function bakeMeshSdf(
  positions: Float32Array,
  indices: Uint32Array,
  uvs?: Float32Array,
  options: MeshSdfBakeOptions = {},
): Promise<Nullable<BakedMeshSdf>> {
  const { resolution = "auto" } = options;
  if (resolution === 0 || indices.length < 3) return null;
  return withImportWasm("A Mesh SDF cannot be baked", (wasm) => {
    const inputs = [positions, indices, uvs].map((array) => copyIn(wasm, array));
    const [at, indicesAt, uvsAt] = inputs as [number, number, number];
    const result = wasm.sdf_bake(
      ...[at, Math.floor(positions.length / 3), indicesAt, indices.length],
      ...[uvsAt, Math.floor((uvs?.length ?? 0) / 2)],
      resolution === "auto" ? 0 : Math.min(Math.max(Math.round(resolution), 1), 64),
    );
    for (const input of inputs) wasm.release(input);
    if (!result) return null;
    const f64 = new Float64Array(wasm.memory.buffer, result >>> 0, 7);
    const [x0 = 0, y0 = 0, z0 = 0, x1 = 0, y1 = 0, z1 = 0, maxDist = 0] = f64;
    const u32 = new Uint32Array(wasm.memory.buffer, (result >>> 0) + f64.byteLength, 5);
    const [dx = 0, dy = 0, dz = 0, flags = 0, voxelsAt = 0] = u32;
    const voxels = new Uint32Array(wasm.memory.buffer, voxelsAt, dx * dy * dz).slice();
    wasm.release(voxelsAt);
    return { min: [x0, y0, z0], max: [x1, y1, z1], dims: [dx, dy, dz], maxDist, flags, voxels };
  });
}

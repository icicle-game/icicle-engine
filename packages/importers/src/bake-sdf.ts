import type { Nullable, Optional } from "@icicle-engine/core";
import type { BakedMeshSdf } from "@icicle-engine/render";
import { copyIn, withImportWasm } from "./import-wasm.ts";

export interface MeshSdfBakeOptions {
  /** Max-axis voxel resolution (`"auto"`: one voxel per 10 cm within 16..48, `0` disables SDF baking). */
  readonly resolution?: Optional<number | "auto">;
}

/**
 * Deterministically bakes a local-space 3D signed distance field for each of a Mesh's Sections, given
 * as triangle lists. Gives null for all when `resolution === 0`, and for a Section without
 * non-degenerate triangles; throws when an index or a vertex it uses is not a valid one.
 */
export async function bakeMeshSdfs(
  positions: Float32Array,
  sections: readonly Uint32Array[],
  uvs?: Float32Array,
  options: MeshSdfBakeOptions = {},
): Promise<Nullable<BakedMeshSdf>[]> {
  const { resolution = "auto" } = options;
  if (resolution === 0 || sections.every((indices) => indices.length < 3)) {
    return sections.map(() => null);
  }
  return withImportWasm("A Mesh SDF cannot be baked", (wasm) => {
    // Once for every Section: they share the vertices.
    const [at, uvsAt] = [copyIn(wasm, positions), copyIn(wasm, uvs)];
    const sdfs = sections.map((indices): Nullable<BakedMeshSdf> => {
      if (indices.length < 3) return null;
      const indicesAt = copyIn(wasm, indices);
      const result = wasm.sdf_bake(
        ...[at, Math.floor(positions.length / 3), indicesAt, indices.length],
        ...[uvsAt, Math.floor((uvs?.length ?? 0) / 2)],
        resolution === "auto" ? 0 : Math.min(Math.max(Math.round(resolution), 1), 64),
      );
      wasm.release(indicesAt);
      if (!result) return null;
      const f64 = new Float64Array(wasm.memory.buffer, result >>> 0, 7);
      const [x0 = 0, y0 = 0, z0 = 0, x1 = 0, y1 = 0, z1 = 0, maxDist = 0] = f64;
      const u32 = new Uint32Array(wasm.memory.buffer, (result >>> 0) + f64.byteLength, 5);
      const [dx = 0, dy = 0, dz = 0, flags = 0, voxelsAt = 0] = u32;
      const voxels = new Uint32Array(wasm.memory.buffer, voxelsAt, dx * dy * dz).slice();
      wasm.release(voxelsAt);
      return { min: [x0, y0, z0], max: [x1, y1, z1], dims: [dx, dy, dz], maxDist, flags, voxels };
    });
    for (const input of [at, uvsAt]) wasm.release(input);
    return sdfs;
  });
}

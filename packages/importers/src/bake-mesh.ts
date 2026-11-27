import type { Nullable, Optional } from "@icicle-engine/core";
import type { BakedMeshSdf } from "@icicle-engine/render";
import { bakeMeshSdf } from "./bake-sdf.ts";
import { buildClusterDag } from "./cluster-dag.ts";
import { bakeOutlineNormals } from "./outline-normals.ts";

export interface MeshSourceSection {
  /** Reference to the Section's default Material. */
  readonly material: string;
  /** Triangle list into the Mesh's shared vertex streams. */
  readonly indices: Uint32Array;
}

export interface MeshSource {
  /** xyz per vertex. */
  readonly positions: Float32Array;
  /** Optional uv0 (two floats per vertex), used when baking closest-surface UVs into Mesh SDFs. */
  readonly uvs?: Optional<Float32Array>;
  readonly sections: readonly MeshSourceSection[];
}

export interface ClusteredSection {
  readonly material: string;
  readonly firstCluster: number;
  readonly clusterCount: number;
  /** Number of LOD 0 leaf Clusters stored contiguously at `[firstCluster, firstCluster + leafClusterCount)`. */
  readonly leafClusterCount: number;
}

export interface ClusteredMesh {
  /** Axis-aligned bounding box: min xyz, max xyz. */
  readonly bounds: Float32Array;
  readonly sections: readonly ClusteredSection[];
  /** Per Cluster: vertexOffset, triangleOffset, vertexCount, triangleCount. */
  readonly clusters: Uint32Array;
  /** Per Cluster: bounding sphere center xyz and radius, normal cone axis xyz and cutoff. */
  readonly clusterBounds: Float32Array;
  /** Per Cluster (12 words = 48 B): lodSphere, parentSphere, lodError, parentError, packedMeta, reserved. */
  readonly clusterLod: Uint32Array;
  /** Cluster-local vertex slots, each an index into the Mesh's vertex streams. */
  readonly clusterVertices: Uint32Array;
  /** Three Cluster-local vertex slots per triangle. */
  readonly clusterTriangles: Uint8Array;
  /** Per vertex: octahedral snorm16x2 Outline Normal; present when asked for. */
  readonly outlineNormals?: Uint32Array;
  /** Per-Section local 3D Mesh SDFs, aligned with `sections`. */
  readonly sdfs?: Optional<readonly Nullable<BakedMeshSdf>[]>;
}

export interface MeshBakeOptions {
  readonly outlineNormals?: boolean;
  /** Target max-axis Mesh SDF voxel resolution (`"auto"` -> 16, `0` disables SDF baking). */
  readonly sdfResolution?: Optional<number | "auto">;
}

export async function bakeMesh(
  source: MeshSource,
  options: MeshBakeOptions = {},
): Promise<ClusteredMesh> {
  const vertexCount = source.positions.length / 3;
  for (const s of source.sections) {
    const bad = s.indices.find((i) => i >= vertexCount);
    if (bad !== undefined) {
      throw new RangeError(
        `Section "${s.material}" indexes vertex ${bad} but the Mesh has ${vertexCount} vertices`,
      );
    }
  }
  const dag = await buildClusterDag(source);
  const axes = [0, 1, 2].map((k) => source.positions.filter((_, i) => i % 3 === k));
  const bounds = new Float32Array([
    ...axes.map((a) => a.reduce((min, x) => Math.min(min, x), Infinity)),
    ...axes.map((a) => a.reduce((max, x) => Math.max(max, x), -Infinity)),
  ]);
  const sdfs =
    options.sdfResolution === 0
      ? undefined
      : source.sections.map((s) =>
          bakeMeshSdf(source.positions, s.indices, source.uvs, {
            resolution: options.sdfResolution,
          }),
        );
  const mesh: ClusteredMesh = { bounds, ...dag, ...(sdfs && { sdfs }) };
  if (!options.outlineNormals) return mesh;
  const triangleLists = source.sections.map((s) => s.indices);
  return { ...mesh, outlineNormals: bakeOutlineNormals(source.positions, triangleLists) };
}

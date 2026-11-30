import type { Nullable, Optional } from "@icicle-engine/core";
import {
  type BakedMesh,
  type BakedMeshPage,
  type BakedMeshPageMeta,
  type BakedMeshSdf,
  encodeMeshPage,
} from "@icicle-engine/render";
import { bakeMeshSdf } from "./bake-sdf.ts";
import { buildClusterDag, type ClusterDagOptions, type ClusterDagPage } from "./cluster-dag.ts";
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
  /** Per Cluster (12 words = 48 B): lodSphere, parentSphere, lodError, parentError, packedMeta, packedPages. */
  readonly clusterLod: Uint32Array;
  /** Cluster-local vertex slots, each an index into the Mesh's vertex streams. */
  readonly clusterVertices: Uint32Array;
  /** Three Cluster-local vertex slots per triangle. */
  readonly clusterTriangles: Uint8Array;
  /** Per vertex: octahedral snorm16x2 Outline Normal; present when asked for. */
  readonly outlineNormals?: Uint32Array;
  /** Per-Section local 3D Mesh SDFs, aligned with `sections`. */
  readonly sdfs?: Optional<readonly Nullable<BakedMeshSdf>[]>;
  /** Coarse-to-fine streaming pages when `streaming` was enabled and the Mesh exceeded the root limit. */
  readonly pages?: Optional<readonly ClusterDagPage[]>;
}

export interface MeshBakeOptions extends ClusterDagOptions {
  readonly outlineNormals?: boolean;
  /** Target max-axis Mesh SDF voxel resolution (`"auto"` -> 16, `0` disables SDF baking). */
  readonly sdfResolution?: Optional<number | "auto">;
}

function sliceStride<T extends Float32Array | Uint32Array>(
  Ctor: new (length: number) => T,
  src: T,
  vertices: Uint32Array,
  stride: number,
): T {
  const out = new Ctor(vertices.length * stride);
  for (let i = 0; i < vertices.length; i++) {
    const base = (vertices[i] as number) * stride;
    for (let k = 0; k < stride; k++) out[i * stride + k] = src[base + k] as number;
  }
  return out;
}

function sliceVertexStreams(full: BakedMesh, vertices: Uint32Array) {
  return {
    positions: sliceStride(Float32Array, full.positions, vertices, 3),
    normals: sliceStride(Float32Array, full.normals, vertices, 7),
    ...(full.outlineNormals && {
      outlineNormals: sliceStride(Uint32Array, full.outlineNormals, vertices, 1),
    }),
    attributes: sliceStride(Uint32Array, full.attributes, vertices, 3),
    ...(full.uv1 && { uv1: sliceStride(Float32Array, full.uv1, vertices, 2) }),
  };
}

/**
 * Splits a full-vertex `BakedMesh` and its `ClusterDagPage[]` into:
 * - a root-only `BakedMesh` carrying Page 0 geometry + all Clusters' DAG metadata + `streaming.pages`
 * - encoded binary page chunks (`chunkId -> Uint8Array`) for Pages `1..N-1`.
 */
export function buildStreamedBakedMesh(
  full: BakedMesh,
  pages: readonly ClusterDagPage[],
  chunkPrefix: string,
): {
  readonly mesh: BakedMesh;
  readonly pageChunks: Readonly<Record<string, Uint8Array>>;
} {
  const rootPage = pages[0] as ClusterDagPage;
  const rootMeta: BakedMeshPageMeta[] = [
    {
      section: rootPage.section,
      clusterOffset: rootPage.clusterOffset,
      clusterCount: rootPage.clusterCount,
      vertexCount: rootPage.sourceVertices.length,
      deps: rootPage.deps,
      chunkId: "",
    },
  ];
  const pageChunks: Record<string, Uint8Array> = {};
  for (let p = 1; p < pages.length; p++) {
    const pg = pages[p] as ClusterDagPage;
    const chunkId = `${chunkPrefix}/page-${p}.bin`;
    const payload: BakedMeshPage = {
      ...sliceVertexStreams(full, pg.sourceVertices),
      clusterVertices: pg.clusterVertices,
      clusterTriangles: pg.clusterTriangles,
      clusterOffsets: pg.clusterOffsets,
    };
    pageChunks[chunkId] = encodeMeshPage(payload);
    rootMeta.push({
      section: pg.section,
      clusterOffset: pg.clusterOffset,
      clusterCount: pg.clusterCount,
      vertexCount: pg.sourceVertices.length,
      deps: pg.deps,
      chunkId,
    });
  }
  const mesh: BakedMesh = {
    ...full,
    ...sliceVertexStreams(full, rootPage.sourceVertices),
    clusterVertices: rootPage.clusterVertices,
    clusterTriangles: rootPage.clusterTriangles,
    streaming: { pages: rootMeta },
  };
  return { mesh, pageChunks };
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
  const dag = await buildClusterDag(source, options);
  const bounds = new Float32Array([Infinity, Infinity, Infinity, -Infinity, -Infinity, -Infinity]);
  for (let i = 0; i < source.positions.length; i++) {
    const k = i % 3;
    bounds[k] = Math.min(bounds[k] as number, source.positions[i] as number);
    bounds[k + 3] = Math.max(bounds[k + 3] as number, source.positions[i] as number);
  }
  let sdfs: Optional<Nullable<BakedMeshSdf>[]>;
  if (options.sdfResolution !== 0) {
    sdfs = [];
    const { positions, uvs, sections } = source;
    const resolution = { resolution: options.sdfResolution };
    // One at a time, all on the one instance.
    for (const s of sections) sdfs.push(await bakeMeshSdf(positions, s.indices, uvs, resolution));
  }
  const mesh: ClusteredMesh = { bounds, ...dag, ...(sdfs && { sdfs }) };
  if (!options.outlineNormals) return mesh;
  const triangleLists = source.sections.map((s) => s.indices);
  return { ...mesh, outlineNormals: bakeOutlineNormals(source.positions, triangleLists) };
}

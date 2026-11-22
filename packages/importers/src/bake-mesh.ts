import { MeshoptClusterizer } from "meshoptimizer/clusterizer";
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
  readonly sections: readonly MeshSourceSection[];
}

export interface ClusteredSection {
  readonly material: string;
  readonly firstCluster: number;
  readonly clusterCount: number;
}

export interface ClusteredMesh {
  /** Axis-aligned bounding box: min xyz, max xyz. */
  readonly bounds: Float32Array;
  readonly sections: readonly ClusteredSection[];
  /** Per Cluster: vertexOffset, triangleOffset, vertexCount, triangleCount. */
  readonly clusters: Uint32Array;
  /** Per Cluster: bounding sphere center xyz and radius, normal cone axis xyz and cutoff. */
  readonly clusterBounds: Float32Array;
  /** Cluster-local vertex slots, each an index into the Mesh's vertex streams. */
  readonly clusterVertices: Uint32Array;
  /** Three Cluster-local vertex slots per triangle. */
  readonly clusterTriangles: Uint8Array;
  /** Per vertex: octahedral snorm16x2 Outline Normal; present when asked for. */
  readonly outlineNormals?: Uint32Array;
}

export interface MeshBakeOptions {
  readonly outlineNormals?: boolean;
}

const maxClusterVertices = 128;
const maxClusterTriangles = 128;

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
  await MeshoptClusterizer.ready;
  const parts = source.sections.map((s) => {
    const m = MeshoptClusterizer.buildMeshlets(
      s.indices,
      source.positions,
      3,
      maxClusterVertices,
      maxClusterTriangles,
    );
    return {
      material: s.material,
      m,
      bounds: MeshoptClusterizer.computeMeshletBounds(m, source.positions, 3),
    };
  });
  const clusters = new Uint32Array(parts.reduce((n, p) => n + p.m.meshletCount * 4, 0));
  const clusterBounds = new Float32Array(clusters.length * 2);
  const clusterVertices = new Uint32Array(parts.reduce((n, p) => n + p.m.vertices.length, 0));
  const clusterTriangles = new Uint8Array(parts.reduce((n, p) => n + p.m.triangles.length, 0));
  const sections: ClusteredSection[] = [];
  let c = 0;
  let v = 0;
  let t = 0;
  for (const { material, m, bounds } of parts) {
    sections.push({ material, firstCluster: c, clusterCount: m.meshletCount });
    // Section-local offsets become Mesh-wide ones.
    clusters.set(
      m.meshlets.map((x, k) => x + (k % 4 === 0 ? v : k % 4 === 1 ? t : 0)),
      c * 4,
    );
    clusterBounds.set(
      bounds.flatMap((b) => [
        b.centerX,
        b.centerY,
        b.centerZ,
        b.radius,
        b.coneAxisX,
        b.coneAxisY,
        b.coneAxisZ,
        b.coneCutoff,
      ]),
      c * 8,
    );
    clusterVertices.set(m.vertices, v);
    clusterTriangles.set(m.triangles, t);
    c += m.meshletCount;
    v += m.vertices.length;
    t += m.triangles.length;
  }
  const axes = [0, 1, 2].map((k) => source.positions.filter((_, i) => i % 3 === k));
  const bounds = new Float32Array([
    ...axes.map((a) => a.reduce((min, x) => Math.min(min, x), Infinity)),
    ...axes.map((a) => a.reduce((max, x) => Math.max(max, x), -Infinity)),
  ]);
  const mesh = { bounds, sections, clusters, clusterBounds, clusterVertices, clusterTriangles };
  if (!options.outlineNormals) return mesh;
  const triangleLists = source.sections.map((s) => s.indices);
  return { ...mesh, outlineNormals: bakeOutlineNormals(source.positions, triangleLists) };
}

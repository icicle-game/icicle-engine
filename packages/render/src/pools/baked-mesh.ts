import type { Nullable, Optional } from "@icicle-engine/core";
import type { MeshData } from "./geometry-pool.ts";

/** A Morph Target's name and its default weight. */
export interface BakedMorphTarget {
  readonly name: string;
  /** The default weight. */
  readonly weight: number;
  /** Legacy Baked Data: position offset xyz per vertex. */
  readonly positions?: Float32Array;
  /** Legacy Baked Data: normal offset xyz per vertex. */
  readonly normals?: Float32Array;
}

/** Sparse Morph Target deltas grouped by Mesh vertex, in ascending target order. */
export interface BakedMorphDeltas {
  /** A vertex's deltas run from offsets[v] to offsets[v + 1], exclusive. */
  readonly offsets: Uint32Array;
  /** Morph Target index per delta. */
  readonly targets: Uint8Array;
  /** Position and normal offsets, xyz per delta. */
  readonly positions: Float32Array;
  readonly normals: Float32Array;
}

/** A Mesh Section's baked local-space 3D signed distance field. */
export interface BakedMeshSdf {
  /** Padded local AABB minimum xyz in meters. */
  readonly min: readonly [number, number, number];
  /** Padded local AABB maximum xyz in meters. */
  readonly max: readonly [number, number, number];
  /** Voxel grid dimensions (dx, dy, dz). */
  readonly dims: readonly [number, number, number];
  /** Denormalization distance scale in meters (padded AABB diagonal length). */
  readonly maxDist: number;
  /** Bit 0: single-sided shell (thickened unsigned shell). */
  readonly flags: number;
  /**
   * Voxels in Z-major order (`z * dy * dx + y * dx + x`):
   * low 16 bits = snorm16 signed distance normalized by `maxDist`,
   * bits 16..23 = unorm8 closest-point U, bits 24..31 = unorm8 closest-point V.
   */
  readonly voxels: Uint32Array;
}

/** Metadata for one streaming geometry page of a `BakedMesh`. */
export interface BakedMeshPageMeta {
  /** Section index this page belongs to (0 for the root page). */
  readonly section: number;
  /** First Cluster index (mesh-local) belonging to this page. */
  readonly clusterOffset: number;
  /** Number of Clusters in this page. */
  readonly clusterCount: number;
  /** Number of compacted vertices stored in this page. */
  readonly vertexCount: number;
  /** Sorted unique parent page indices (all strictly less than this page's index). */
  readonly deps: readonly number[];
  /** Chunk identifier for on-demand streaming (`""` for the inline root page 0). */
  readonly chunkId: string;
}

/** Streaming page layout of a multi-page `BakedMesh`; Page 0 is inline and permanently pinned. */
export interface BakedMeshStreaming {
  readonly pages: readonly BakedMeshPageMeta[];
}

/** Binary payload of one on-demand streamed geometry page (`localPage >= 1`). */
export interface BakedMeshPage {
  readonly positions: Float32Array;
  readonly normals: Float32Array;
  readonly outlineNormals?: Optional<Uint32Array>;
  readonly attributes: Uint32Array;
  readonly uv1?: Optional<Float32Array>;
  readonly clusterVertices: Uint32Array;
  readonly clusterTriangles: Uint8Array;
  /** Per Cluster in this page: vertexOffset, triangleOffset (in bytes), vertexCount, triangleCount. */
  readonly clusterOffsets: Uint32Array;
}

/**
 * A Mesh's Baked Data: what the Geometry Pool takes, each Section's default Material, and the
 * Skin and Morph Target streams used by the Deformer.
 */
export interface BakedMesh extends MeshData {
  readonly sections: readonly {
    /** Reference string of the Section's default Material. */
    readonly material: string;
    readonly firstCluster: number;
    readonly clusterCount: number;
    readonly leafClusterCount?: Optional<number>;
  }[];
  /** Streaming page table when the Mesh is split into an inline root page and on-demand page chunks. */
  readonly streaming?: Optional<BakedMeshStreaming>;
  /** Per-Section local 3D Mesh SDF aligned with `sections`; null falls back to an analytic box. */
  readonly sdfs?: Optional<readonly Nullable<BakedMeshSdf>[]>;
  /** Per vertex: four joint indices into the source skin's joint list. */
  readonly joints?: Uint16Array;
  /** Per vertex: four unorm16 joint weights. */
  readonly weights?: Uint16Array;
  /** The source skin: each joint's Scene Id in the source's Scene (null outside it), and its inverse bind matrix. */
  readonly skin?: {
    readonly joints: readonly Nullable<string>[];
    /** Maps local joint indices to their indices in the Scene's Skeleton. */
    readonly skeletonIndices?: Uint32Array;
    /** Column-major 4×4 per joint. */
    readonly inverseBindMatrices: Float32Array;
  };
  readonly morphTargets?: readonly BakedMorphTarget[];
  readonly morphDeltas?: BakedMorphDeltas;
}

const arrays = { Float32Array, Uint32Array, Uint16Array, Uint8Array };
type ArrayName = keyof typeof arrays;
interface StreamRef {
  readonly $stream: ArrayName;
  readonly length: number;
}

const pad4 = (n: number): number => Math.ceil(n / 4) * 4;
const utf8Encode = new TextEncoder();
const utf8Decode = new TextDecoder();

// Layout: u32 header length, the header as JSON with each typed array replaced by a stream
// reference, zero padding to 4 bytes, then every stream in header order, each padded to 4 bytes.
function encodeStreams<T>(value: T): Uint8Array {
  const streams: ArrayBufferView[] = [];
  const header = utf8Encode.encode(
    JSON.stringify(value, (_, item: unknown) => {
      if (!ArrayBuffer.isView(item)) return item;
      streams.push(item);
      const name = item.constructor.name as ArrayName;
      return { $stream: name, length: (item as Uint8Array).length } satisfies StreamRef;
    }),
  );
  const start = pad4(4 + header.length);
  const out = new Uint8Array(streams.reduce((n, s) => n + pad4(s.byteLength), start));
  new DataView(out.buffer).setUint32(0, header.length, true);
  out.set(header, 4);
  let at = start;
  for (const s of streams) {
    out.set(new Uint8Array(s.buffer, s.byteOffset, s.byteLength), at);
    at += pad4(s.byteLength);
  }
  return out;
}

function decodeStreams<T>(bytes: Uint8Array): T {
  const length = new DataView(bytes.buffer, bytes.byteOffset).getUint32(0, true);
  let at = pad4(4 + length);
  // JSON.parse revives leaves before their parents, so streams come back in header order.
  return JSON.parse(utf8Decode.decode(bytes.subarray(4, 4 + length)), (_, value) => {
    if (typeof value !== "object" || value === null || !("$stream" in value)) return value;
    const { $stream, length } = value as StreamRef;
    const ctor = arrays[$stream];
    const byteLength = length * ctor.BYTES_PER_ELEMENT;
    const copy = bytes.slice(at, at + byteLength);
    at += pad4(byteLength);
    return new ctor(copy.buffer, 0, length);
  }) as T;
}

export function encodeBakedMesh(mesh: BakedMesh): Uint8Array {
  return encodeStreams(mesh);
}

export function decodeBakedMesh(bytes: Uint8Array): BakedMesh {
  return decodeStreams<BakedMesh>(bytes);
}

export function encodeMeshPage(page: BakedMeshPage): Uint8Array {
  return encodeStreams(page);
}

export function decodeMeshPage(bytes: Uint8Array): BakedMeshPage {
  return decodeStreams<BakedMeshPage>(bytes);
}

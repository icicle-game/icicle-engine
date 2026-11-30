import type { Optional } from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { ShaderLibrary } from "../shaders/link-shader.ts";
import type { BakedMeshPage, BakedMeshStreaming } from "./baked-mesh.ts";
import { GrowableBuffer, grownCapacity, storageRefusal } from "./growable-buffer.ts";
import { RangeAllocator } from "./range-allocator.ts";

/** Page base sentinel for non-streamed or deformed instances. */
const NO_STREAMING_PAGE_BASE = 0xffffffff;
/** Stream 11 (`pages`) flag bit 0: page geometry is mounted and readable on the GPU. */
const PAGE_FLAG_RESIDENT = 1;
/** Stream 11 (`pages`) flag bit 1: page is permanently pinned (Page 0 root) and never evicted. */
const PAGE_FLAG_PINNED = 2;

/** A Mesh's Baked Data with its vertex streams; every stream goes to the GPU in one write. */
export interface MeshData {
  /** Axis-aligned bounding box: min xyz, max xyz. */
  readonly bounds: ArrayLike<number>;
  readonly sections: readonly {
    readonly firstCluster: number;
    readonly clusterCount: number;
    /** Number of LOD 0 leaf Clusters stored contiguously at `[firstCluster, firstCluster + leafClusterCount)`. */
    readonly leafClusterCount?: Optional<number>;
  }[];
  /** Per Cluster: vertexOffset, triangleOffset (in bytes), vertexCount, triangleCount, all within this Mesh. */
  readonly clusters: Uint32Array;
  /** Per Cluster: bounding sphere center xyz and radius, normal cone axis xyz and cutoff. */
  readonly clusterBounds: Float32Array;
  /** Per Cluster (12 words = 48 B): lodSphere(4f), parentSphere(4f), lodError(f), parentError(f), packedMeta(u32), packedPages(u32). */
  readonly clusterLod?: Optional<Uint32Array>;
  /** Cluster-local vertex slots, each a vertex index of this Mesh. */
  readonly clusterVertices: Uint32Array;
  /** Three Cluster-local vertex slots per triangle. */
  readonly clusterTriangles: Uint8Array;
  /** Per vertex: xyz. */
  readonly positions: Float32Array;
  /** Per vertex: normal xyz, then tangent xyzw. */
  readonly normals: Float32Array;
  /** Per vertex: octahedral snorm16x2 Outline Normal; outline passes use the normal when absent. */
  readonly outlineNormals?: Uint32Array;
  /** Per vertex: UV as two f32, then vertex color as unorm8x4. */
  readonly attributes: Uint32Array;
  /** Per vertex: the second UV set as two f32; reads zero when absent. */
  readonly uv1?: Float32Array;
  /** What a Deformer reads to pose the Mesh, such as its Skin and Morph Targets; absent when it has none. */
  readonly deform?: Optional<Uint32Array>;
  /** Streaming page table when the Mesh is split into an inline root page and on-demand page chunks. */
  readonly streaming?: Optional<BakedMeshStreaming>;
}

/** GPU stream allocation owned by one mounted streaming page (`localPage >= 1`). */
export interface GeometryPageAllocation {
  readonly vertices: number;
  readonly staticVertices: number;
  readonly slots: number;
  readonly triangleWords: number;
  readonly vertexCount: number;
  readonly slotCount: number;
  readonly triangleWordCount: number;
  /** Exact live GPU byte footprint across all geometry streams of this page. */
  readonly bytes: number;
}

/** Where a Mesh lives in the Geometry Pool. */
export interface GeometryMesh {
  /** Index of the Mesh's vertex 0 in the streams a Deformer may rewrite: positions, normals and tangents, Outline Normals. */
  readonly vertexBase: number;
  /** Index of the Mesh's vertex 0 in the streams that never change: UV and vertex color. */
  readonly staticVertexBase: number;
  readonly vertexCount: number;
  /** Where the Mesh's `deform` words start in their stream; absent when it has none. */
  readonly deform?: number;
  /** Local bounding sphere: center xyz, radius. */
  readonly bounds: readonly number[];
  /** Local axis-aligned bounding box: min xyz, max xyz. */
  readonly aabb: readonly number[];
  /** Each Section's Clusters, as Cluster indices of the pool. */
  readonly sections: readonly {
    readonly firstCluster: number;
    readonly clusterCount: number;
    readonly leafClusterCount: number;
  }[];
  /** First Cluster index of this Mesh in the pool. */
  readonly firstCluster?: Optional<number>;
  /** First page index in Stream 11 (`pages`); absent for non-streamed Meshes. */
  readonly pageBase?: Optional<number>;
  /** Number of page slots allocated in Stream 11 (`pages`); absent for non-streamed Meshes. */
  readonly pageCount?: Optional<number>;
  /** Streaming page table of a streamed Mesh. */
  readonly streaming?: Optional<BakedMeshStreaming>;
}

/** An exclusive region: vertices of the streams a Deformer rewrites that one instance owns. */
export interface GeometryRegion {
  readonly vertexBase: number;
}

/**
 * What Meshes take room in, counted in vertices of the streams a Deformer may rewrite, vertices of
 * the static streams, Clusters, Cluster vertex slots, words of Cluster triangles, deform words, and streaming pages.
 */
type Counter =
  | "vertices"
  | "staticVertices"
  | "clusters"
  | "slots"
  | "triangleWords"
  | "deformWords"
  | "pages";

/** How much of one of the Geometry Pool's streams is in use and made, and its largest free run. */
export interface GeometryStreamStats {
  readonly used: number;
  readonly capacity: number;
  readonly largestFree: number;
}

/** How much of the Geometry Pool's GPU storage is in use, made, and allowed. */
export interface GeometryPoolStats {
  readonly bytes: {
    readonly used: number;
    readonly capacity: number;
    readonly budget?: Optional<number>;
  };
  readonly streams: Readonly<Record<Counter, GeometryStreamStats>>;
  /** The exclusive regions: how many, their vertices together, and the bytes those take. */
  readonly regions: { readonly count: number; readonly vertices: number; readonly bytes: number };
}
const counters: readonly Counter[] = [
  "vertices",
  "staticVertices",
  "clusters",
  "slots",
  "triangleWords",
  "deformWords",
  "pages",
];
interface PendingWrite {
  readonly offsetWords: number;
  readonly words: number;
  readonly data?: ArrayBufferView;
  readonly fill?: number;
}

/** In buffer order; the header holds each stream's base word in this order. */
const streams: readonly { readonly counter: Counter; readonly words: number }[] = [
  { counter: "vertices", words: 3 }, // positions
  { counter: "vertices", words: 7 }, // normals and tangents
  { counter: "vertices", words: 1 }, // Outline Normals
  { counter: "staticVertices", words: 3 }, // UV and vertex color
  { counter: "clusters", words: 4 },
  { counter: "clusters", words: 8 }, // Cluster bounds
  { counter: "slots", words: 1 }, // Cluster vertices
  { counter: "triangleWords", words: 1 }, // Cluster triangles, four bytes a word
  { counter: "deformWords", words: 1 }, // what Deformers read
  { counter: "staticVertices", words: 2 }, // the second UV set
  { counter: "clusters", words: 12 }, // Cluster LOD hierarchy metadata
  { counter: "pages", words: 4 }, // Streaming geometry page descriptors
];
/** Words a vertex of an exclusive region takes. */
const regionWords = 11;
const headerWords = streams.length;
/** The pool's size in words with room for `capacity` of each counter. */
const wordsFor = (capacity: Record<Counter, number>): number =>
  streams.reduce((words, s) => words + s.words * capacity[s.counter], headerWords);
const noOutlineNormal = 0x80008000;
const zero = (): Record<Counter, number> => ({
  vertices: 0,
  staticVertices: 0,
  clusters: 0,
  slots: 0,
  triangleWords: 0,
  deformWords: 0,
  pages: 0,
});
const needOf = (mesh: MeshData): Record<Counter, number> => {
  const vertices = mesh.positions.length / 3;
  return {
    vertices,
    staticVertices: vertices,
    clusters: mesh.clusters.length / 4,
    slots: mesh.clusterVertices.length,
    triangleWords: Math.ceil(mesh.clusterTriangles.length / 4),
    deformWords: mesh.deform?.length ?? 0,
    pages: mesh.streaming ? mesh.streaming.pages.length : 0,
  };
};
const pageNeedOf = (page: BakedMeshPage): Record<Counter, number> => {
  const vertices = page.positions.length / 3;
  return {
    vertices,
    staticVertices: vertices,
    clusters: 0,
    slots: page.clusterVertices.length,
    triangleWords: Math.ceil(page.clusterTriangles.length / 4),
    deformWords: 0,
    pages: 0,
  };
};
const pageBytesOf = (need: Record<Counter, number>): number =>
  4 * (11 * need.vertices + 5 * need.staticVertices + need.slots + need.triangleWords);
const firstCapacity: Record<Counter, number> = {
  vertices: 4096,
  staticVertices: 4096,
  clusters: 256,
  slots: 4096,
  triangleWords: 4096,
  deformWords: 0,
  pages: 0,
};

/**
 * Decodes the Geometry Pool, an `array<u32>`: `cluster` and `cluster_bounds` by Cluster index,
 * `cluster_vertex(&g, cluster, corner)` the Mesh vertex at corner `3 * triangle + k`, and the
 * vertex attributes by Mesh vertex plus the instance's vertex base.
 */
export const geometryLibrary: ShaderLibrary = {
  name: "icicle_geometry",
  edition: "2026_pre",
  modules: {
    "./lib.wesl": /* wgsl */ `
struct Cluster {
  vertex_offset: u32,
  triangle_offset: u32,
  vertex_count: u32,
  triangle_count: u32,
}

struct ClusterBounds {
  sphere: vec4f,
  cone: vec4f,
}

struct ClusterLod {
  lod_sphere: vec4f,
  parent_sphere: vec4f,
  lod_error: f32,
  parent_error: f32,
  packed_meta: u32,
  packed_pages: u32,
}

const cluster_lod_is_leaf = 0x100u;
const cluster_lod_is_root = 0x200u;
const page_flag_resident = ${PAGE_FLAG_RESIDENT}u;
const page_flag_pinned = ${PAGE_FLAG_PINNED}u;
const no_page_base = ${NO_STREAMING_PAGE_BASE}u;

struct GeometryPage {
  vertex_base: u32,
  static_vertex_base: u32,
  flags: u32,
  reserved: u32,
}

fn word(g: ptr<storage, array<u32>, read>, stream: u32, i: u32) -> u32 {
  return (*g)[(*g)[stream] + i];
}

fn float(g: ptr<storage, array<u32>, read>, stream: u32, i: u32) -> f32 {
  return bitcast<f32>(word(g, stream, i));
}

fn geometry_page(g: ptr<storage, array<u32>, read>, p: u32) -> GeometryPage {
  let i = 4u * p;
  return GeometryPage(word(g, 11u, i), word(g, 11u, i + 1u), word(g, 11u, i + 2u), word(g, 11u, i + 3u));
}

fn page_is_resident(g: ptr<storage, array<u32>, read>, p: u32) -> bool {
  return (word(g, 11u, 4u * p + 2u) & page_flag_resident) != 0u;
}

/** Resolves (deform/position vertex base, static vertex base) for Cluster \`cluster_idx\`, supporting both non-streamed and paged Meshes. */
fn vertex_bases(
  g: ptr<storage, array<u32>, read>,
  cluster_idx: u32,
  page_base: u32,
  deform_base: u32,
  static_base: u32,
) -> vec2u {
  if (page_base == no_page_base) {
    return vec2u(deform_base, static_base);
  }
  let local_page = word(g, 10u, 12u * cluster_idx + 11u) & 0xffffu;
  let pg = geometry_page(g, page_base + local_page);
  return vec2u(pg.vertex_base, pg.static_vertex_base);
}

fn cluster(g: ptr<storage, array<u32>, read>, c: u32) -> Cluster {
  let i = 4u * c;
  return Cluster(word(g, 4u, i), word(g, 4u, i + 1u), word(g, 4u, i + 2u), word(g, 4u, i + 3u));
}

fn cluster_bounds(g: ptr<storage, array<u32>, read>, c: u32) -> ClusterBounds {
  let i = 8u * c;
  return ClusterBounds(
    vec4f(float(g, 5u, i), float(g, 5u, i + 1u), float(g, 5u, i + 2u), float(g, 5u, i + 3u)),
    vec4f(float(g, 5u, i + 4u), float(g, 5u, i + 5u), float(g, 5u, i + 6u), float(g, 5u, i + 7u)),
  );
}

fn cluster_lod(g: ptr<storage, array<u32>, read>, c: u32) -> ClusterLod {
  let i = 12u * c;
  return ClusterLod(
    vec4f(float(g, 10u, i), float(g, 10u, i + 1u), float(g, 10u, i + 2u), float(g, 10u, i + 3u)),
    vec4f(float(g, 10u, i + 4u), float(g, 10u, i + 5u), float(g, 10u, i + 6u), float(g, 10u, i + 7u)),
    float(g, 10u, i + 8u),
    float(g, 10u, i + 9u),
    word(g, 10u, i + 10u),
    word(g, 10u, i + 11u),
  );
}

fn cluster_vertex(g: ptr<storage, array<u32>, read>, c: Cluster, corner: u32) -> u32 {
  let byte = c.triangle_offset + corner;
  let slot = (word(g, 7u, byte / 4u) >> (8u * (byte % 4u))) & 0xffu;
  return word(g, 6u, c.vertex_offset + slot);
}

fn position(g: ptr<storage, array<u32>, read>, v: u32) -> vec3f {
  return vec3f(float(g, 0u, 3u * v), float(g, 0u, 3u * v + 1u), float(g, 0u, 3u * v + 2u));
}

fn normal(g: ptr<storage, array<u32>, read>, v: u32) -> vec3f {
  return vec3f(float(g, 1u, 7u * v), float(g, 1u, 7u * v + 1u), float(g, 1u, 7u * v + 2u));
}

fn tangent(g: ptr<storage, array<u32>, read>, v: u32) -> vec4f {
  let i = 7u * v + 3u;
  return vec4f(float(g, 1u, i), float(g, 1u, i + 1u), float(g, 1u, i + 2u), float(g, 1u, i + 3u));
}

/** Octahedral snorm16x2, x in the low half: unpack with unpack2x16snorm; no_outline_normal where the Mesh has none. */
fn outline_normal(g: ptr<storage, array<u32>, read>, v: u32) -> u32 {
  return word(g, 2u, v);
}

// Both halves at -32768, which no direction encodes to.
const no_outline_normal = ${noOutlineNormal}u;

/** The unit direction a Hull Outline pushes vertex v out along: its Outline Normal, or its normal where the Mesh has none. */
fn outline_direction(g: ptr<storage, array<u32>, read>, v: u32) -> vec3f {
  let packed = outline_normal(g, v);
  if (packed == no_outline_normal) { return normalize(normal(g, v)); }
  let e = unpack2x16snorm(packed);
  let z = 1.0 - abs(e.x) - abs(e.y);
  let folded = (1.0 - abs(e.yx)) * select(vec2f(-1.0), vec2f(1.0), e >= vec2f(0.0));
  return normalize(vec3f(select(e, folded, z < 0.0), z));
}

/** v counts from the instance's static vertex base. */
fn uv(g: ptr<storage, array<u32>, read>, v: u32) -> vec2f {
  return vec2f(float(g, 3u, 3u * v), float(g, 3u, 3u * v + 1u));
}

fn color(g: ptr<storage, array<u32>, read>, v: u32) -> vec4f {
  return unpack4x8unorm(word(g, 3u, 3u * v + 2u));
}

/** The second UV set; v counts from the instance's static vertex base. */
fn uv1(g: ptr<storage, array<u32>, read>, v: u32) -> vec2f {
  return vec2f(float(g, 9u, 2u * v), float(g, 9u, 2u * v + 1u));
}
`,
  },
};

/**
 * Every Mesh's vertices and Clusters in one storage buffer that shaders pull vertices from. A
 * header of stream base words leads it, so streams can move when the pool grows while vertex and
 * Cluster indices stay valid.
 */
export class GeometryPool {
  readonly #session: GpuSession;
  // A stream's end is the end of what any Mesh has used of it, so the room past it was never written.
  readonly #space: Readonly<Record<Counter, RangeAllocator>> = {
    vertices: new RangeAllocator(),
    staticVertices: new RangeAllocator(),
    clusters: new RangeAllocator(),
    slots: new RangeAllocator(),
    triangleWords: new RangeAllocator(),
    deformWords: new RangeAllocator(),
    pages: new RangeAllocator(),
  };
  readonly #ranges = new WeakMap<
    GeometryMesh | GeometryRegion,
    { at: Record<Counter, number>; need: Record<Counter, number> }
  >();
  /** Live exclusive regions and their vertex counts. */
  readonly #regions = new Map<GeometryRegion, number>();
  #capacity = zero();
  #bases: number[] = [];
  readonly #storage: GrowableBuffer;
  #budget: Optional<number>;
  #batchDepth = 0;
  readonly #pending: PendingWrite[][] = streams.map(() => []);
  #scratchU32 = new Uint32Array(0);

  /**
   * `budget` is the pool's Residency Budget in bytes: it never grows past it, and a Mesh that would
   * make it throws from `add`. The buffer it starts with is made regardless.
   */
  constructor(session: GpuSession, { budget }: { readonly budget?: Optional<number> } = {}) {
    this.#session = session;
    this.#storage = new GrowableBuffer(
      session,
      "icicle.geometryPool",
      GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
    );
    this.#grow(firstCapacity);
    this.#budget = budget;
  }

  /** Replaced by a bigger buffer when a Mesh does not fit. */
  get buffer(): GPUBuffer {
    return this.#storage.buffer;
  }

  /** High-water count of Stream 11 (`pages`) slots allocated so far. */
  get usedPages(): number {
    return this.#space.pages.end;
  }

  /** Residency Budget in bytes when configured; undefined otherwise. */
  get budget(): Optional<number> {
    return this.#budget;
  }

  /** Whether `page` fits in the Geometry Pool without exceeding the device limit or Residency Budget. */
  wouldFitPage(page: BakedMeshPage): boolean {
    return this.#roomFor(this.#top(pageNeedOf(page)));
  }

  /**
   * The pool's bytes: those its header and resident Meshes take, those made, and its Residency
   * Budget when it has one. Per stream, in its own units: those resident Meshes take, those made,
   * and the most a Mesh can take there without the pool growing.
   */
  stats(): GeometryPoolStats {
    const live = zero();
    const streams = {} as Record<Counter, GeometryStreamStats>;
    for (const c of counters) {
      const [space, capacity] = [this.#space[c], this.#capacity[c]];
      live[c] = space.used;
      streams[c] = { used: space.used, capacity, largestFree: space.largestFree(capacity) };
    }
    const bytes = { used: 4 * wordsFor(live), capacity: 4 * wordsFor(this.#capacity) };
    let vertices = 0;
    for (const count of this.#regions.values()) vertices += count;
    return {
      bytes: this.#budget === undefined ? bytes : { ...bytes, budget: this.#budget },
      streams,
      regions: { count: this.#regions.size, vertices, bytes: 4 * regionWords * vertices },
    };
  }

  /** Takes an exclusive region of `vertexCount` vertices in the streams a Deformer rewrites. */
  addRegion(vertexCount: number): GeometryRegion {
    const need = { ...zero(), vertices: vertexCount };
    const { at } = this.#take(need);
    const region: GeometryRegion = { vertexBase: at.vertices };
    this.#ranges.set(region, { at, need });
    this.#regions.set(region, vertexCount);
    return region;
  }

  /**
   * Ensures room for `meshes` on top of what is currently used, growing once up front instead of
   * doubling per Mesh. Does nothing if the target would exceed device limits or the Residency
   * Budget so individual `add` calls still enforce per-Mesh limits.
   */
  reserveFor(meshes: Iterable<MeshData>): void {
    const top = zero();
    for (const c of counters) top[c] = this.#space[c].end;
    for (const mesh of meshes) {
      const need = needOf(mesh);
      for (const c of counters) top[c] += need[c];
    }
    if (this.#roomFor(top)) this.#growFor(top);
  }

  /**
   * Runs `fn` while buffering stream writes so contiguous Meshes upload in one `writeBuffer` per
   * stream when the outermost batch ends. When `options.reserve` is given, reserves room for those
   * Meshes up front so the batch grows at most once.
   */
  batch<T>(fn: () => T, options?: { readonly reserve?: Optional<Iterable<MeshData>> }): T {
    if (options?.reserve) this.reserveFor(options.reserve);
    this.#batchDepth++;
    try {
      return fn();
    } finally {
      if (--this.#batchDepth === 0) this.#flush();
    }
  }

  /**
   * Writes a Mesh's streams into the first free ranges that fit them, growing the pool if none do.
   * Of a streamed Mesh only Page 0 is uploaded, resident and pinned, with every Cluster's metadata;
   * Pages `1..N-1` start unmounted.
   */
  add(mesh: MeshData): GeometryMesh {
    if (mesh.streaming?.pages.length === 0) {
      throw new RangeError("Streamed Mesh must have at least Page 0.");
    }
    return this.#addInternal(mesh, mesh.streaming !== undefined);
  }

  #validateVertexStreams(
    streams: {
      readonly normals: Float32Array;
      readonly outlineNormals?: Optional<Uint32Array>;
      readonly attributes: Uint32Array;
      readonly uv1?: Optional<Float32Array>;
    },
    vertexCount: number,
    prefix: string,
  ): void {
    const perVertex = { normals: 7, outlineNormals: 1, attributes: 3, uv1: 2 } as const;
    for (const [name, words] of Object.entries(perVertex)) {
      const stream = streams[name as keyof typeof perVertex];
      if (stream && stream.length !== words * vertexCount) {
        throw new RangeError(
          `${prefix}${name} hold ${stream.length / words} vertices, but positions hold ${vertexCount}.`,
        );
      }
    }
  }

  #writeGeometryStreams(
    at: {
      readonly vertices: number;
      readonly staticVertices: number;
      readonly slots: number;
      readonly triangleWords: number;
    },
    vertexCount: number,
    triangleWordCount: number,
    reusedStaticVertices: boolean,
    data: {
      readonly positions: Float32Array;
      readonly normals: Float32Array;
      readonly outlineNormals?: Optional<Uint32Array>;
      readonly attributes: Uint32Array;
      readonly uv1?: Optional<Float32Array>;
      readonly clusterVertices: Uint32Array;
      readonly clusterTriangles: Uint8Array;
    },
  ): void {
    // writeBuffer takes whole words.
    let triangles: Uint8Array;
    if (data.clusterTriangles.byteLength === 4 * triangleWordCount) {
      triangles = data.clusterTriangles;
    } else {
      triangles = new Uint8Array(4 * triangleWordCount);
      triangles.set(data.clusterTriangles);
    }
    this.#writeStream(0, 3 * at.vertices, 3 * vertexCount, data.positions);
    this.#writeStream(1, 7 * at.vertices, 7 * vertexCount, data.normals);
    if (data.outlineNormals) {
      this.#writeStream(2, at.vertices, vertexCount, data.outlineNormals);
    } else {
      this.#fillStream(2, at.vertices, vertexCount, noOutlineNormal);
    }
    this.#writeStream(3, 3 * at.staticVertices, 3 * vertexCount, data.attributes);
    this.#writeStream(6, at.slots, data.clusterVertices.length, data.clusterVertices);
    this.#writeStream(7, at.triangleWords, triangleWordCount, triangles);
    if (data.uv1) {
      this.#writeStream(9, 2 * at.staticVertices, 2 * vertexCount, data.uv1);
    } else if (reusedStaticVertices) {
      // Fresh WebGPU tail bytes are already zero; only a reused freed range may hold old UV1 data.
      this.#fillStream(9, 2 * at.staticVertices, 2 * vertexCount, 0);
    }
  }

  #addInternal(mesh: MeshData, streamed: boolean): GeometryMesh {
    const need = needOf(mesh);
    if (!streamed) need.pages = 0;
    const vertexCount = need.vertices;
    this.#validateVertexStreams(mesh, vertexCount, "");
    if (mesh.clusterLod && mesh.clusterLod.length !== 12 * need.clusters) {
      throw new RangeError(
        `clusterLod holds ${mesh.clusterLod.length / 12} clusters, but clusters holds ${need.clusters}.`,
      );
    }
    const { at, reusedStaticVertices } = this.#take(need);

    const clusters = mesh.clusters.slice();
    for (let c = 0; c < need.clusters; c++) {
      // For streamed meshes, only Page 0 clusters have live slot/triangle offsets on initial upload.
      if (
        streamed &&
        mesh.clusterLod &&
        ((mesh.clusterLod[12 * c + 11] as number) & 0xffff) !== 0
      ) {
        continue;
      }
      clusters[4 * c] = (clusters[4 * c] as number) + at.slots;
      clusters[4 * c + 1] = (clusters[4 * c + 1] as number) + 4 * at.triangleWords;
    }
    let clusterLod: Uint32Array;
    if (mesh.clusterLod) {
      clusterLod = mesh.clusterLod;
    } else {
      // Meshes without a baked Cluster DAG act as single-level LOD 0 roots using their cull spheres.
      clusterLod = new Uint32Array(12 * need.clusters);
      const lodF32 = new Float32Array(clusterLod.buffer);
      for (let c = 0; c < need.clusters; c++) {
        const b = 8 * c;
        const o = 12 * c;
        const cx = mesh.clusterBounds[b] as number;
        const cy = mesh.clusterBounds[b + 1] as number;
        const cz = mesh.clusterBounds[b + 2] as number;
        const r = mesh.clusterBounds[b + 3] as number;
        lodF32[o] = cx;
        lodF32[o + 1] = cy;
        lodF32[o + 2] = cz;
        lodF32[o + 3] = r;
        lodF32[o + 4] = cx;
        lodF32[o + 5] = cy;
        lodF32[o + 6] = cz;
        lodF32[o + 7] = r;
        lodF32[o + 8] = 0;
        lodF32[o + 9] = -1;
        clusterLod[o + 10] = 0x300;
        clusterLod[o + 11] = 0;
      }
    }
    this.#writeGeometryStreams(at, vertexCount, need.triangleWords, reusedStaticVertices, mesh);
    this.#writeStream(4, 4 * at.clusters, clusters.length, clusters);
    this.#writeStream(5, 8 * at.clusters, mesh.clusterBounds.length, mesh.clusterBounds);
    if (mesh.deform && need.deformWords > 0) {
      this.#writeStream(8, at.deformWords, need.deformWords, mesh.deform);
    }
    this.#writeStream(10, 12 * at.clusters, clusterLod.length, clusterLod);
    if (streamed && need.pages > 0) {
      const pageWords = new Uint32Array(4 * need.pages);
      pageWords[0] = at.vertices;
      pageWords[1] = at.staticVertices;
      pageWords[2] = PAGE_FLAG_RESIDENT | PAGE_FLAG_PINNED;
      pageWords[3] = 0;
      this.#writeStream(11, 4 * at.pages, pageWords.length, pageWords);
    }
    const b = Array.from(mesh.bounds);
    const min = b.slice(0, 3);
    const max = b.slice(3, 6);
    const resident: GeometryMesh = {
      vertexBase: at.vertices,
      staticVertexBase: at.staticVertices,
      vertexCount,
      ...(mesh.deform && { deform: at.deformWords }),
      aabb: b.slice(0, 6),
      bounds: [
        ...min.map((v, i) => (v + (max[i] as number)) / 2),
        Math.hypot(...min.map((v, i) => (max[i] as number) - v)) / 2,
      ],
      sections: mesh.sections.map((s) => ({
        firstCluster: s.firstCluster + at.clusters,
        clusterCount: s.clusterCount,
        leafClusterCount: s.leafClusterCount ?? s.clusterCount,
      })),
      ...(streamed &&
        mesh.streaming && {
          firstCluster: at.clusters,
          pageBase: at.pages,
          pageCount: need.pages,
          streaming: mesh.streaming,
        }),
    };
    this.#ranges.set(resident, { at, need });
    return resident;
  }

  /**
   * Mounts streaming page `localPage` (>= 1) of `mesh`: allocates vertex/slot/triangle ranges,
   * uploads geometry, patches Stream 4 (`clusters`) in one contiguous slice, and marks Stream 11 resident.
   */
  mountPage(mesh: GeometryMesh, localPage: number, page: BakedMeshPage): GeometryPageAllocation {
    if (
      mesh.pageBase === undefined ||
      mesh.pageCount === undefined ||
      mesh.firstCluster === undefined ||
      !mesh.streaming
    ) {
      throw new RangeError("Cannot mount a page on a non-streamed GeometryMesh.");
    }
    if (localPage < 1 || localPage >= mesh.pageCount) {
      throw new RangeError(
        `Streaming page ${localPage} is out of range [1, ${mesh.pageCount - 1}].`,
      );
    }
    const meta = mesh.streaming.pages[localPage];
    if (!meta) throw new RangeError(`Missing metadata for streaming page ${localPage}.`);
    const need = pageNeedOf(page);
    const vertexCount = need.vertices;
    if (page.clusterOffsets.length !== 4 * meta.clusterCount) {
      throw new RangeError(
        `Page ${localPage} clusterOffsets hold ${page.clusterOffsets.length / 4} clusters, expected ${meta.clusterCount}.`,
      );
    }
    this.#validateVertexStreams(page, vertexCount, `Page ${localPage} `);

    const { at, reusedStaticVertices } = this.#take(need);
    const relocated = page.clusterOffsets.slice();
    for (let i = 0; i < relocated.length; i += 4) {
      relocated[i] = (relocated[i] as number) + at.slots;
      relocated[i + 1] = (relocated[i + 1] as number) + 4 * at.triangleWords;
    }

    this.#writeGeometryStreams(at, vertexCount, need.triangleWords, reusedStaticVertices, page);
    this.#writeStream(4, 4 * (mesh.firstCluster + meta.clusterOffset), relocated.length, relocated);
    const descriptor = new Uint32Array([at.vertices, at.staticVertices, PAGE_FLAG_RESIDENT, 0]);
    this.#writeStream(11, 4 * (mesh.pageBase + localPage), 4, descriptor);

    return {
      vertices: at.vertices,
      staticVertices: at.staticVertices,
      slots: at.slots,
      triangleWords: at.triangleWords,
      vertexCount,
      slotCount: need.slots,
      triangleWordCount: need.triangleWords,
      bytes: pageBytesOf(need),
    };
  }

  /** Marks streaming page `localPage` (>= 1) non-resident in Stream 11; call `releasePage` once in-flight GPU work finishes. */
  unmountPage(mesh: GeometryMesh, localPage: number): void {
    if (mesh.pageBase === undefined || mesh.pageCount === undefined) return;
    if (localPage < 1 || localPage >= mesh.pageCount) {
      throw new RangeError(`Cannot unmount streaming page ${localPage}.`);
    }
    const cleared = new Uint32Array([0, 0, 0, 0]);
    this.#writeStream(11, 4 * (mesh.pageBase + localPage), 4, cleared);
  }

  /** Returns a previously unmounted page's stream ranges back to the free lists. */
  releasePage(alloc: GeometryPageAllocation): void {
    if (this.#batchDepth > 0) this.#flush();
    const pairs: readonly (readonly [Counter, number, number])[] = [
      ["vertices", alloc.vertices, alloc.vertexCount],
      ["staticVertices", alloc.staticVertices, alloc.vertexCount],
      ["slots", alloc.slots, alloc.slotCount],
      ["triangleWords", alloc.triangleWords, alloc.triangleWordCount],
    ];
    for (const [c, at, count] of pairs) this.#space[c].free(at, count);
  }

  #writeStream(stream: number, offsetWords: number, words: number, data: ArrayBufferView): void {
    if (words === 0) return;
    if (this.#batchDepth > 0) {
      (this.#pending[stream] as PendingWrite[]).push({ offsetWords, words, data });
      return;
    }
    const byteOffset = 4 * ((this.#bases[stream] as number) + offsetWords);
    this.#session.device.queue.writeBuffer(this.#storage.buffer, byteOffset, data);
  }

  #fillStream(stream: number, offsetWords: number, words: number, value: number): void {
    if (words === 0) return;
    if (this.#batchDepth > 0) {
      (this.#pending[stream] as PendingWrite[]).push({ offsetWords, words, fill: value });
      return;
    }
    if (this.#scratchU32.length < words) this.#scratchU32 = new Uint32Array(words);
    const slice = this.#scratchU32.subarray(0, words);
    slice.fill(value);
    const byteOffset = 4 * ((this.#bases[stream] as number) + offsetWords);
    this.#session.device.queue.writeBuffer(this.#storage.buffer, byteOffset, slice);
  }

  #flush(): void {
    const queue = this.#session.device.queue;
    let staging = new Uint32Array(0);
    let stagingBytes = new Uint8Array(staging.buffer);
    for (let s = 0; s < this.#pending.length; s++) {
      const list = this.#pending[s] as PendingWrite[];
      if (list.length === 0) continue;
      let sorted = true;
      for (let i = 1; i < list.length; i++) {
        if ((list[i] as PendingWrite).offsetWords < (list[i - 1] as PendingWrite).offsetWords) {
          sorted = false;
          break;
        }
      }
      if (!sorted) list.sort((a, b) => a.offsetWords - b.offsetWords);
      const base = this.#bases[s] as number;
      for (let i = 0; i < list.length; ) {
        const first = list[i] as PendingWrite;
        const runStart = first.offsetWords;
        let runEnd = runStart + first.words;
        let j = i + 1;
        while (j < list.length && (list[j] as PendingWrite).offsetWords === runEnd) {
          runEnd += (list[j] as PendingWrite).words;
          j++;
        }
        if (j === i + 1 && first.data) {
          queue.writeBuffer(this.#storage.buffer, 4 * (base + runStart), first.data);
        } else {
          const totalWords = runEnd - runStart;
          if (staging.length < totalWords) {
            staging = new Uint32Array(totalWords);
            stagingBytes = new Uint8Array(staging.buffer);
          }
          for (let k = i; k < j; k++) {
            const w = list[k] as PendingWrite;
            const rel = w.offsetWords - runStart;
            if (w.data) {
              stagingBytes.set(
                new Uint8Array(w.data.buffer, w.data.byteOffset, w.data.byteLength),
                4 * rel,
              );
            } else if (w.fill !== undefined) {
              staging.fill(w.fill, rel, rel + w.words);
            }
          }
          queue.writeBuffer(
            this.#storage.buffer,
            4 * (base + runStart),
            staging.subarray(0, totalWords),
          );
        }
        i = j;
      }
      list.length = 0;
    }
  }

  /** Frees a Mesh's or exclusive region's ranges for later ones; it must no longer be drawn. */
  release(mesh: GeometryMesh | GeometryRegion): void {
    const ranges = this.#ranges.get(mesh);
    if (!ranges) return;
    if (this.#batchDepth > 0) this.#flush();
    this.#ranges.delete(mesh);
    this.#regions.delete(mesh);
    for (const c of counters) this.#space[c].free(ranges.at[c], ranges.need[c]);
  }

  /** Where each stream's use would end, were `need` taken. */
  #top(need: Record<Counter, number>): Record<Counter, number> {
    const top = zero();
    for (const c of counters) {
      const space = this.#space[c];
      top[c] = space.end + (space.fit(need[c]) === undefined ? need[c] : 0);
    }
    return top;
  }

  /** Why the pool may not have `capacity`; undefined when it may. */
  #refusal(capacity: Readonly<Record<Counter, number>>): Optional<string> {
    const bytes = 4 * wordsFor(capacity);
    return storageRefusal(this.#session, "The Geometry Pool", [bytes], this.#budget);
  }

  /** Whether the pool holds `top`, or may grow to. */
  #roomFor(top: Record<Counter, number>): boolean {
    const capacity = { ...this.#capacity };
    for (const c of counters) capacity[c] = Math.max(capacity[c], top[c]);
    return counters.every((c) => capacity[c] === this.#capacity[c]) || !this.#refusal(capacity);
  }

  #growFor(top: Record<Counter, number>): void {
    const capacity = grownCapacity(this.#capacity, top, (c) => this.#refusal(c));
    if (capacity) this.#grow(capacity);
  }

  /** Takes each counter's first free range that fits `need`, or the end of what is used, growing the pool if needed. */
  #take(need: Record<Counter, number>): {
    readonly at: Record<Counter, number>;
    readonly reusedStaticVertices: boolean;
  } {
    this.#growFor(this.#top(need));
    const unused = this.#space.staticVertices.end;
    const at = zero();
    for (const c of counters) at[c] = this.#space[c].allocate(need[c]);
    return { at, reusedStaticVertices: at.staticVertices < unused };
  }

  /** Lays the streams out for `capacity` in a new buffer and moves what is already there. */
  #grow(capacity: Record<Counter, number>): void {
    // Batched writes go into the old buffer before it is copied to the new one.
    if (this.#batchDepth > 0) this.#flush();
    const oldBases = this.#bases;
    const bases: number[] = [];
    let words = headerWords;
    for (const s of streams) {
      bases.push(words);
      words += s.words * capacity[s.counter];
    }
    const buffer = this.#storage.grow(4 * words, (encoder, from, to) => {
      streams.forEach((s, i) => {
        const bytes = 4 * s.words * this.#space[s.counter].end;
        if (bytes === 0) return;
        const [at, next] = [4 * (oldBases[i] as number), 4 * (bases[i] as number)];
        encoder.copyBufferToBuffer(from, at, to, next, bytes);
      });
    });
    this.#session.device.queue.writeBuffer(buffer, 0, new Uint32Array(bases));
    this.#bases = bases;
    this.#capacity = capacity;
  }
}

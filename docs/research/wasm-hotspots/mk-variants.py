"""Patches the two copies of the repository: wt-ts (TypeScript-only fixes) and wt-wasm (WASM prototypes)."""
import os

H = os.path.expanduser("~/.cache/icicle-wasm/")
ORIG = "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2/packages/"


def read(p):
    return open(ORIG + p).read()


def write(v, p, s):
    open(f"{H}wt-{v}/packages/{p}", "w").write(s)


def sub(s, a, b, n=1):
    assert s.count(a) >= 1, a
    return s.replace(a, b) if n == 0 else s.replace(a, b, n)


# ---- cluster-dag
p = "importers/src/cluster-dag.ts"
s = read(p)
ts = s
# TS fix 1: compact a triangle list's vertices before each meshoptimizer call, so no call copies the whole Mesh.
ts = sub(ts, "function buildSectionClusters(\n  indices: Uint32Array,", """let localOf = new Int32Array(0);
/** The triangle list over only the vertices it uses, in order of first use. */
function compact(indices: Uint32Array, positions: Float32Array) {
  if (localOf.length < positions.length / 3) localOf = new Int32Array(positions.length / 3);
  const local = new Uint32Array(indices.length);
  const used = new Uint32Array(indices.length);
  let count = 0;
  for (let i = 0; i < indices.length; i++) {
    const v = indices[i]!;
    if (localOf[v] === 0) {
      used[count++] = v;
      localOf[v] = count;
    }
    local[i] = localOf[v]! - 1;
  }
  const at = new Float32Array(count * 3);
  for (let i = 0; i < count; i++) {
    const v = used[i]! * 3;
    at[i * 3] = positions[v]!;
    at[i * 3 + 1] = positions[v + 1]!;
    at[i * 3 + 2] = positions[v + 2]!;
    localOf[used[i]!] = 0;
  }
  return { local, vertices: used.subarray(0, count), positions: at };
}

function buildSectionClusters(
  sourceIndices: Uint32Array,""")
ts = sub(ts, "  positions: Float32Array,\n  lodLevel: number,", "  sourcePositions: Float32Array,\n  lodLevel: number,")
ts = sub(ts, "  if (indices.length === 0) return [];\n  const buffers", "  if (sourceIndices.length === 0) return [];\n  const { local: indices, vertices: source, positions } = compact(sourceIndices, sourcePositions);\n  const buffers")
ts = sub(ts, "      vertices: buffers.vertices.slice(vOff, vOff + vCount),", "      vertices: buffers.vertices.slice(vOff, vOff + vCount).map((v) => source[v]!),")
a = ts.index("      const groupIndices = new Uint32Array(groupIndicesList);")
b = ts.index("      // Stall protection")
ts = ts[:a] + """      const groupIndices = new Uint32Array(groupIndicesList);
      const group = compact(groupIndices, positions);
      const lock = new Uint8Array(group.vertices.length);
      for (let i = 0; i < lock.length; i++) {
        const pid = posRemap[group.vertices[i]!]!;
        if (posGroupCount[pid]! > 1 || crossSectionPos[pid] === 1) lock[i] = 1;
      }

      const targetIndices = Math.max(3, Math.floor((groupIndices.length / 3) * SIMPLIFY_RATIO) * 3);
      const [simplifiedLocal, rawError] = MeshoptSimplifier.simplifyWithAttributes(
        group.local,
        group.positions,
        3,
        EMPTY_ATTRS,
        0,
        EMPTY_WEIGHTS,
        lock,
        targetIndices,
        1e30,
        SIMPLIFY_FLAGS,
      );
      const simplified = simplifiedLocal.map((v) => group.vertices[v]!);

""" + ts[b:]
ts = sub(ts, "  const vertexLock = new Uint8Array(vertexCount);\n", "")
# TS fix 2: edges in an open-addressing table; adjacency as before.
a = ts.index("  const stride = Math.max(vertexCount, 1);")
b = ts.index("  // 2. Deterministic Morton ordering")
ts = ts[:a] + """  let triangles = 0;
  for (const c of frontier) triangles += c.triangles.length / 3;
  let cap = 64;
  while (cap < triangles * 4) cap *= 2;
  const edgeA = new Int32Array(cap).fill(-1);
  const edgeB = new Int32Array(cap);
  const head = new Int32Array(cap).fill(-1);
  const tail = new Int32Array(cap);
  const owner = new Int32Array(triangles * 3);
  const next = new Int32Array(triangles * 3).fill(-1);
  let owned = 0;
  for (let fi = 0; fi < n; fi++) {
    const { vertices, triangles: t } = frontier[fi]!;
    for (let i = 0; i < t.length; i++) {
      const k = i % 3 === 2 ? i - 2 : i + 1;
      let x = posRemap[vertices[t[i]!]!]!;
      let y = posRemap[vertices[t[k]!]!]!;
      if (x === y) continue;
      if (x > y) [x, y] = [y, x];
      let h = Math.imul(x, 0x9e3779b1) ^ Math.imul(y, 0x5f356495);
      h ^= h >>> 16;
      let slot = h & (cap - 1);
      while (edgeA[slot] !== -1 && (edgeA[slot] !== x || edgeB[slot] !== y)) slot = (slot + 1) & (cap - 1);
      if (edgeA[slot] === -1) {
        edgeA[slot] = x;
        edgeB[slot] = y;
        head[slot] = owned;
      } else {
        if (owner[tail[slot]!] === fi) continue;
        next[tail[slot]!] = owned;
      }
      tail[slot] = owned;
      owner[owned++] = fi;
    }
  }

  const adj: Map<number, number>[] = Array.from({ length: n }, () => new Map<number, number>());
  for (let slot = 0; slot < cap; slot++) {
    for (let i = head[slot]!; i >= 0; i = next[i]!) {
      const u = owner[i]!;
      for (let j = next[i]!; j >= 0; j = next[j]!) {
        const v = owner[j]!;
        adj[u]!.set(v, (adj[u]!.get(v) ?? 0) + 1);
        adj[v]!.set(u, (adj[v]!.get(u) ?? 0) + 1);
      }
    }
  }

""" + ts[b:]
write("ts", p, ts)
# WASM
w = s
a = w.index("function buildSectionDag(")
b = w.index("function compactPageGeometry")
w = w[:a] + """function buildSectionDag(
  section: MeshSourceSection,
  positions: Float32Array,
  posRemap: Uint32Array,
  crossSectionPos: Uint8Array,
  vertexCount: number,
): { readonly clusters: DagCluster[]; readonly leafClusterCount: number } {
  const x = geometry;
  const put = (a: Float32Array | Uint32Array | Uint8Array) => {
    const at = x.alloc(a.byteLength);
    new Uint8Array(x.memory.buffer, at, a.byteLength).set(new Uint8Array(a.buffer, a.byteOffset, a.byteLength));
    return at;
  };
  const [p, i, r, c] = [put(positions), put(section.indices), put(posRemap), put(crossSectionPos)];
  const leafClusterCount = x.dag_build(p, vertexCount, i, section.indices.length, r, c);
  for (const q of [p, i, r, c]) x.release(q);
  const n = x.dag_count();
  const u = new Uint32Array(x.memory.buffer, x.dag_clusters(), n * 28);
  const f = new Float32Array(u.buffer, u.byteOffset, n * 28);
  const verts = new Uint32Array(x.memory.buffer, x.dag_verts(), x.dag_vert_count()).slice();
  const tris = new Uint8Array(x.memory.buffer, x.dag_tris(), x.dag_tri_bytes()).slice();
  const clusters: DagCluster[] = [];
  for (let k = 0; k < n; k++) {
    const o = k * 28;
    const four = (at: number): [number, number, number, number] => [f[o + at]!, f[o + at + 1]!, f[o + at + 2]!, f[o + at + 3]!];
    const created = u[o + 25]!;
    clusters.push({
      vertices: verts.subarray(u[o]!, u[o]! + u[o + 2]!),
      triangles: tris.subarray(u[o + 1]!, u[o + 1]! + u[o + 3]! * 3),
      cullSphere: four(4),
      cone: four(8),
      lodSphere: four(12),
      parentSphere: four(16),
      lodError: f[o + 20]!,
      parentError: f[o + 21]!,
      lodLevel: u[o + 22]!,
      isLeaf: u[o + 23] === 1,
      isRoot: u[o + 24] === 1,
      groupId: created & 0xffff,
      createdGroupId: created,
      parentGroupId: u[o + 26]!,
      localPageId: 0,
      childPageId: PAGE_CHILD_NONE,
    });
  }
  return { clusters, leafClusterCount };
}

""" + w[b:]
w = sub(w, "const EMPTY_ATTRS", """import { geometry } from "./geometry-wasm.ts";
const EMPTY_ATTRS""")
w = sub(w, """MeshoptSimplifier.generatePositionRemap(source.positions, 3)""", """positionRemap(source.positions)""")
w = sub(w, "const EMPTY_ATTRS", """function positionRemap(positions: Float32Array): Uint32Array {
  const x = geometry;
  const p = x.alloc(positions.byteLength);
  new Float32Array(x.memory.buffer, p, positions.length).set(positions);
  const o = x.alloc((positions.length / 3) * 4);
  x.position_remap(o, p, positions.length / 3);
  const out = new Uint32Array(x.memory.buffer, o, positions.length / 3).slice();
  x.release(p);
  x.release(o);
  return out;
}
const EMPTY_ATTRS""")
write("wasm", p, w)
write("wasm", "importers/src/geometry-wasm.ts", """const url = new URL("./geometry.wasm", import.meta.url);
const bytes: Uint8Array = url.protocol === "file:"
  ? await (await import("node:fs/promises")).readFile(url)
  : new Uint8Array(await (await fetch(url)).arrayBuffer());
const wasi = { wasi_snapshot_preview1: new Proxy({}, { get: () => () => 52 }) };
const { instance } = (await WebAssembly.instantiate(bytes as any, wasi as any)) as any;
export const geometry: any = instance.exports;
geometry._initialize?.();
""")
os.system(f"cp {H}wasm/geometry.wasm {H}wt-wasm/packages/importers/src/")
# ---- SDF
os.system(f"python3 {H}wasm/mk-ts.py; cp {H}wasm/bake-sdf-ts.ts {H}wt-ts/packages/importers/src/bake-sdf.ts")
write("wasm", "importers/src/bake-sdf.ts", """import { geometry as x } from "./geometry-wasm.ts";
export interface MeshSdfBakeOptions { readonly resolution?: number | "auto" | undefined }
export function bakeMeshSdf(positions: Float32Array, indices: Uint32Array, uvs?: Float32Array, { resolution = "auto" }: MeshSdfBakeOptions = {}): any {
  if (resolution === 0 || indices.length < 3) return null;
  const put = (a: Float32Array | Uint32Array) => {
    const at = x.alloc(a.byteLength);
    new Uint8Array(x.memory.buffer, at, a.byteLength).set(new Uint8Array(a.buffer, a.byteOffset, a.byteLength));
    return at;
  };
  const p = put(positions);
  const i = put(indices);
  const u = uvs ? put(uvs) : 0;
  const head = x.alloc(72);
  const v = x.sdf_bake(p, i, indices.length, u, uvs?.length ?? 0, resolution === "auto" ? -1 : resolution, head);
  let out = null;
  if (v) {
    const h = new Float64Array(x.memory.buffer, head, 7);
    const [dx, dy, dz, flags] = new Int32Array(x.memory.buffer, head + 56, 4) as any;
    out = { min: [h[0], h[1], h[2]], max: [h[3], h[4], h[5]], dims: [dx, dy, dz], maxDist: h[6], flags, voxels: new Uint32Array(x.memory.buffer, v, dx * dy * dz).slice() };
    x.release(v);
  }
  for (const q of [p, i, u, head]) if (q) x.release(q);
  return out;
}
""")
if os.path.exists(H + "wasm/mk-more.py"):
    exec(open(H + "wasm/mk-more.py").read())
if os.environ.get("GLTF"):
    exec(open(H + "wasm/mk-gltf.py").read())
if os.environ.get("ANIM"):
    exec(open(H + "wasm/mk-anim.py").read())
    exec(open(H + "wasm/mk-animw.py").read())
if os.environ.get("TF"):
    exec(open(H + "wasm/mk-tf.py").read())
if os.environ.get("TF"):
    exec(open(H + "wasm/mk-gm.py").read())
if os.environ.get("TF"):
    exec(open(H + "wasm/mk-sprites.py").read())

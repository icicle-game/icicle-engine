"""Derives bake-sdf-ts.ts, the TypeScript-only fix, from packages/importers/src/bake-sdf.ts:
flat Float32Array/Int32Array BVH nodes, numeric weld and edge keys, and the voxel before's triangle as first bound."""
import re

R = "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2/"
s = open(R + "packages/importers/src/bake-sdf.ts").read()
s = s.replace('import type { Nullable, Optional } from "@icicle-engine/core";\nimport type { BakedMeshSdf } from "@icicle-engine/render";\n',
              "type Nullable<T> = T | null; type Optional<T> = T | undefined; type BakedMeshSdf = any;\n")
# flat nodes
s = s.replace("return { nodes, order };", """const box = new Float32Array(nodes.length * 6);
  const link = new Int32Array(nodes.length * 4);
  nodes.forEach((n, i) => {
    box[i * 6] = n.minX; box[i * 6 + 1] = n.minY; box[i * 6 + 2] = n.minZ;
    box[i * 6 + 3] = n.maxX; box[i * 6 + 4] = n.maxY; box[i * 6 + 5] = n.maxZ;
    link[i * 4] = n.left; link[i * 4 + 1] = n.right; link[i * 4 + 2] = n.start; link[i * 4 + 3] = n.count;
  });
  return { box, link, order };""")
s = s.replace("{ nodes: BvhNode[]; order: Uint32Array }", "{ box: Float32Array; link: Int32Array; order: Uint32Array }")
a = s.index("function aabbPointDistSq")
b = s.index("interface ClosestHit")
s = s[:a] + """function aabbPointDistSq(px: number, py: number, pz: number, box: Float32Array, at: number): number {
  const x0 = box[at] as number; const y0 = box[at + 1] as number; const z0 = box[at + 2] as number;
  const x1 = box[at + 3] as number; const y1 = box[at + 4] as number; const z1 = box[at + 5] as number;
  const dx = px < x0 ? x0 - px : px > x1 ? px - x1 : 0;
  const dy = py < y0 ? y0 - py : py > y1 ? py - y1 : 0;
  const dz = pz < z0 ? z0 - pz : pz > z1 ? pz - z1 : 0;
  return dx * dx + dy * dy + dz * dz;
}

/** Ids of keys of up to three numbers, by first insertion. */
class KeyIds {
  size = 0;
  readonly keys: Float64Array;
  readonly slots: Int32Array;
  readonly mask: number;
  constructor(max: number) {
    let cap = 16;
    while (cap < max * 2) cap *= 2;
    this.mask = cap - 1;
    this.slots = new Int32Array(cap).fill(-1);
    this.keys = new Float64Array(max * 3);
  }
  id(a: number, b: number, c: number): number {
    const { keys, slots, mask } = this;
    let h = Math.imul(a, 73856093) ^ Math.imul(b, 19349663) ^ Math.imul(c, 83492791);
    h ^= h >>> 15;
    for (let s = h & mask; ; s = (s + 1) & mask) {
      const i = slots[s] as number;
      if (i < 0) {
        slots[s] = this.size;
        keys[this.size * 3] = a; keys[this.size * 3 + 1] = b; keys[this.size * 3 + 2] = c;
        return this.size++;
      }
      if (keys[i * 3] === a && keys[i * 3 + 1] === b && keys[i * 3 + 2] === c) return i;
    }
  }
}

""" + s[b:]
s = s.replace("const weldMap = new Map<string, number>();", "const weldMap = new KeyIds(indices.length);")
a = s.index("    const key = `${Math.round(x * weldScale)}")
b = s.index("  const edgeMap")
s = s[:a] + "    return weldMap.id(Math.round(x * weldScale), Math.round(y * weldScale), Math.round(z * weldScale));\n  };\n\n" + s[b:]
s = s.replace("const edgeMap = new Map<string, number>();", "const edgeMap = new KeyIds(indices.length);")
a = s.index("    const key = `${a}:${b}`")
b = s.index("  const rawTriCount")
s = s[:a] + """    const id = edgeMap.id(a, b, 0);
    if (id === edgeCounts.length) {
      edgeCounts.push(0);
      edgeNormals.push(0, 0, 0);
    }
    return id;
  };

""" + s[b:]
s = re.sub(r"const \{ nodes, order \} = buildBvh", "const { box, link, order } = buildBvh", s)
a = s.index("        let sp = 0;\n        stack[sp++] = 0;")
b = s.index("        const dist = Math.sqrt(hit.distSq);")
s = s[:a] + """        if (prev >= 0) closestPointOnTriangle(px, py, pz, verts, prev, hit);
        let sp = 0;
        stack[sp++] = 0;
        while (sp > 0) {
          const node = stack[--sp] as number;
          if (aabbPointDistSq(px, py, pz, box, node * 6) > hit.distSq) continue;
          const count = link[node * 4 + 3] as number;
          if (count > 0) {
            const start = link[node * 4 + 2] as number;
            for (let k = start; k < start + count; k++) {
              closestPointOnTriangle(px, py, pz, verts, order[k] as number, hit);
            }
          } else {
            const left = link[node * 4] as number;
            const right = link[node * 4 + 1] as number;
            const dL = aabbPointDistSq(px, py, pz, box, left * 6);
            const dR = aabbPointDistSq(px, py, pz, box, right * 6);
            if (dL < dR) {
              if (dR <= hit.distSq) stack[sp++] = right;
              if (dL <= hit.distSq) stack[sp++] = left;
            } else {
              if (dL <= hit.distSq) stack[sp++] = left;
              if (dR <= hit.distSq) stack[sp++] = right;
            }
          }
        }
        prev = hit.triIndex;

""" + s[b:]
s = s.replace("  const stack = new Int32Array(64);", "  const stack = new Int32Array(256);\n  let prev = -1;")
s = s.replace("function windingNumber", """/** Math.hypot of three, as V8 computes it, without its argument checks. */
function windingNumber""")
open("/home/loki/.cache/icicle-wasm/wasm/bake-sdf-ts.ts", "w").write(s)

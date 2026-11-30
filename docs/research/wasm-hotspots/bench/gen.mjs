// Generates the GLB loads: node gen.mjs
import { writeFileSync } from "node:fs";

const D = `${process.env.HOME}/.cache/icicle-wasm/data/`;
const noise = (x, y, z) =>
  0.12 * Math.sin(5 * x + 1.3 * y) * Math.cos(4 * y - z) +
  0.05 * Math.sin(17 * x + 3 * z) * Math.sin(13 * y + 2 * x) +
  0.012 * Math.sin(61 * x) * Math.cos(53 * z + y * 47);

/** Closed, displaced UV sphere with a UV seam. */
export function blob(tris) {
  const nu = Math.round(Math.sqrt(tris));
  const nv = Math.max(2, Math.round(tris / nu / 2));
  const pos = [];
  const uv = [];
  const idx = [];
  for (let j = 0; j <= nv; j++)
    for (let i = 0; i <= nu; i++) {
      const a = ((i % nu) / nu) * 2 * Math.PI;
      const b = (j / nv) * Math.PI;
      const s = j === 0 || j === nv ? 0 : Math.sin(b);
      const x = s * Math.cos(a);
      const y = Math.cos(b);
      const z = s * Math.sin(a);
      const r = 1.5 * (1 + noise(x, y, z));
      pos.push(x * r, y * r, z * r);
      uv.push(i / nu, j / nv);
    }
  const w = nu + 1;
  for (let j = 0; j < nv; j++)
    for (let i = 0; i < nu; i++) {
      const a = j * w + i;
      const b = a + 1;
      const c = a + w;
      const d = c + 1;
      if (j > 0) idx.push(a, b, c);
      if (j < nv - 1) idx.push(b, d, c);
    }
  return { pos: new Float32Array(pos), uv: new Float32Array(uv), idx: new Uint32Array(idx) };
}

export function terrain(tris) {
  const n = Math.round(Math.sqrt(tris / 2));
  const pos = [];
  const uv = [];
  const idx = [];
  for (let j = 0; j <= n; j++)
    for (let i = 0; i <= n; i++) {
      const x = (i / n) * 2 - 1;
      const z = (j / n) * 2 - 1;
      pos.push(x * 20, 3 * noise(x * 2, 0.3, z * 2), z * 20);
      uv.push(i / n, j / n);
    }
  const w = n + 1;
  for (let j = 0; j < n; j++)
    for (let i = 0; i < n; i++) {
      const a = j * w + i;
      idx.push(a, a + w, a + 1, a + 1, a + w, a + w + 1);
    }
  return { pos: new Float32Array(pos), uv: new Float32Array(uv), idx: new Uint32Array(idx) };
}

export function normals({ pos, idx }) {
  const n = new Float32Array(pos.length);
  for (let i = 0; i < idx.length; i += 3) {
    const a = idx[i] * 3;
    const b = idx[i + 1] * 3;
    const c = idx[i + 2] * 3;
    const ux = pos[b] - pos[a];
    const uy = pos[b + 1] - pos[a + 1];
    const uz = pos[b + 2] - pos[a + 2];
    const vx = pos[c] - pos[a];
    const vy = pos[c + 1] - pos[a + 1];
    const vz = pos[c + 2] - pos[a + 2];
    const m = [uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx];
    for (const v of [a, b, c]) for (let k = 0; k < 3; k++) n[v + k] += m[k];
  }
  for (let i = 0; i < n.length; i += 3) {
    const l = Math.hypot(n[i], n[i + 1], n[i + 2]) || 1;
    n[i] /= l;
    n[i + 1] /= l;
    n[i + 2] /= l;
  }
  return n;
}

export function glb(meshes, { noNormals = false, png, vrm = false } = {}) {
  const json = {
    asset: { version: "2.0" },
    scene: 0,
    scenes: [{ nodes: [] }],
    nodes: [],
    meshes: [],
    accessors: [],
    bufferViews: [],
    buffers: [{ byteLength: 0 }],
    materials: [{ name: "m" }],
  };
  const parts = [];
  let off = 0;
  const raw = (b) => {
    json.bufferViews.push({ buffer: 0, byteOffset: off, byteLength: b.length });
    parts.push(b);
    off += b.length;
    const pad = (4 - (off % 4)) % 4;
    if (pad) {
      parts.push(Buffer.alloc(pad));
      off += pad;
    }
    return json.bufferViews.length - 1;
  };
  const add = (arr, type, comp, extra = {}) => {
    const n = { SCALAR: 1, VEC2: 2, VEC3: 3 }[type];
    const bufferView = raw(Buffer.from(arr.buffer, arr.byteOffset, arr.byteLength));
    json.accessors.push({ bufferView, componentType: comp, count: arr.length / n, type, ...extra });
    return json.accessors.length - 1;
  };
  if (png) {
    json.images = [{ bufferView: raw(png), mimeType: "image/png" }];
    json.textures = [{ source: 0 }];
    json.materials[0].normalTexture = { index: 0 };
  }
  if (vrm) {
    json.extensionsUsed = ["VRMC_vrm"];
    json.extensions = { VRMC_vrm: { specVersion: "1.0" } };
  }
  for (const m of meshes) {
    const min = [Infinity, Infinity, Infinity];
    const max = [-Infinity, -Infinity, -Infinity];
    for (let i = 0; i < m.pos.length; i++) {
      min[i % 3] = Math.min(min[i % 3], m.pos[i]);
      max[i % 3] = Math.max(max[i % 3], m.pos[i]);
    }
    const attributes = {
      POSITION: add(m.pos, "VEC3", 5126, { min, max }),
      TEXCOORD_0: add(m.uv, "VEC2", 5126),
    };
    if (!noNormals) attributes.NORMAL = add(normals(m), "VEC3", 5126);
    const i = json.meshes.length;
    json.meshes.push({
      name: `mesh${i}`,
      primitives: [{ attributes, indices: add(m.idx, "SCALAR", 5125), material: 0 }],
    });
    json.nodes.push({ mesh: i, name: `n${i}`, translation: [i * 4, 0, 0] });
    json.scenes[0].nodes.push(i);
  }
  json.buffers[0].byteLength = off;
  let j = Buffer.from(JSON.stringify(json));
  j = Buffer.concat([j, Buffer.alloc((4 - (j.length % 4)) % 4, 32)]);
  const bin = Buffer.concat(parts);
  const h = Buffer.alloc(20);
  h.writeUInt32LE(0x46546c67, 0);
  h.writeUInt32LE(2, 4);
  h.writeUInt32LE(28 + j.length + bin.length, 8);
  h.writeUInt32LE(j.length, 12);
  h.writeUInt32LE(0x4e4f534a, 16);
  const h2 = Buffer.alloc(8);
  h2.writeUInt32LE(bin.length, 0);
  h2.writeUInt32LE(0x004e4942, 4);
  return Buffer.concat([h, j, h2, bin]);
}

if (process.argv[1] === import.meta.filename) {
  for (const [n, t] of [
    ["10k", 1e4],
    ["100k", 1e5],
    ["500k", 5e5],
    ["1m", 1e6],
    ["2m", 2e6],
  ])
    writeFileSync(`${D}blob-${n}.glb`, glb([blob(t)]));
  writeFileSync(`${D}terrain-100k.glb`, glb([terrain(1e5)]));
  writeFileSync(`${D}terrain-1m.glb`, glb([terrain(1e6)]));
  writeFileSync(
    `${D}many-50x10k.glb`,
    glb(Array.from({ length: 50 }, (_, i) => blob(1e4 + i * 20))),
  );
  writeFileSync(`${D}nonormals-100k.glb`, glb([blob(1e5)], { noNormals: true }));
  writeFileSync(`${D}vrmlike-100k.vrm`, glb([blob(1e5)], { vrm: true }));
  const png = Buffer.from(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==",
    "base64",
  );
  writeFileSync(`${D}tangent-100k.glb`, glb([blob(1e5)], { png }));
}

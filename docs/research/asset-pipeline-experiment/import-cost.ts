// 量 Baked Data 缓存能省下多少：冷导入，对比"命中缓存"时要做的事（为缓存键 hash 源文件，再 decode Baked Data）。
// 运行：复制到 packages/importers/src/ 下（依赖要从那里解析），然后 node packages/importers/src/import-cost.ts
import { Document, WebIO } from "@gltf-transform/core";
import { importAsset } from "@icicle-engine/core";
import { createHasher } from "../../core/src/hash.ts"; // 相对 packages/importers/src/
import { decodeBakedMesh, decodeBakedTexture } from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import jpeg from "jpeg-js";
import { gltfImporter } from "./gltf-importer.ts";
import { imageImporter } from "./image-importer.ts";
import { gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "./material-mappers.ts";

const mappers = [gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper];

/** A grid of n×n quads (2n² triangles) with positions, normals and UVs. */
async function gridGlb(n: number): Promise<Uint8Array> {
  const doc = new Document();
  const buffer = doc.createBuffer();
  const v = n + 1;
  const pos = new Float32Array(v * v * 3);
  const nor = new Float32Array(v * v * 3);
  const uv = new Float32Array(v * v * 2);
  for (let y = 0; y < v; y++)
    for (let x = 0; x < v; x++) {
      const i = y * v + x;
      pos.set([x / n, Math.sin(x * 0.3) * Math.cos(y * 0.2) * 0.05, y / n], i * 3);
      nor.set([0, 1, 0], i * 3);
      uv.set([x / n, y / n], i * 2);
    }
  const idx = new Uint32Array(n * n * 6);
  let k = 0;
  for (let y = 0; y < n; y++)
    for (let x = 0; x < n; x++) {
      const a = y * v + x;
      idx.set([a, a + v, a + 1, a + 1, a + v, a + v + 1], k);
      k += 6;
    }
  const acc = (type: "VEC3" | "VEC2" | "SCALAR", array: Float32Array | Uint32Array) =>
    doc.createAccessor().setType(type).setArray(array).setBuffer(buffer);
  const prim = doc
    .createPrimitive()
    .setAttribute("POSITION", acc("VEC3", pos))
    .setAttribute("NORMAL", acc("VEC3", nor))
    .setAttribute("TEXCOORD_0", acc("VEC2", uv))
    .setIndices(acc("SCALAR", idx))
    .setMaterial(doc.createMaterial("M"));
  doc.createScene().addChild(doc.createNode("Grid").setMesh(doc.createMesh("Grid").addPrimitive(prim)));
  return new WebIO().writeBinary(doc);
}

function noise(w: number, h: number): Uint8Array {
  const data = new Uint8Array(w * h * 4);
  let s = 1;
  for (let i = 0; i < data.length; i++) {
    s = (s * 1103515245 + 12345) >>> 0;
    data[i] = i % 4 === 3 ? 255 : ((i >> 6) & 0xff) ^ (s >>> 28);
  }
  return data;
}

const ms = (t: number) => `${(performance.now() - t).toFixed(1)} ms`;

async function measure(name: string, file: string, bytes: Uint8Array, importer: never, decode: (b: Uint8Array) => unknown) {
  const read = async (p: string) => {
    if (p === file) return bytes;
    const e = new Error(p);
    e.name = "NotFoundError";
    throw e;
  };
  const times: number[] = [];
  let result: Awaited<ReturnType<typeof importAsset>> | undefined;
  for (let r = 0; r < 3; r++) {
    const t = performance.now();
    result = await importAsset(importer, file, read, mappers);
    times.push(performance.now() - t);
  }
  const baked = Object.values(result!.assets);
  const bakedSize = baked.reduce((a, b) => a + b.length, 0);
  // A cache hit: hash the source and settings for the key, then decode the Baked Data.
  const t = performance.now();
  for (let r = 0; r < 3; r++) {
    const h = createHasher();
    h.bytes(bytes);
    h.digest();
  }
  const hashMs = (performance.now() - t) / 3;
  const t2 = performance.now();
  for (let r = 0; r < 3; r++) for (const [n, b] of Object.entries(result!.assets)) if (n.startsWith("mesh/") || n === "") decode(b);
  const decodeMs = (performance.now() - t2) / 3;
  console.log(
    `${name}: source ${(bytes.length / 1e6).toFixed(2)} MB, baked ${(bakedSize / 1e6).toFixed(2)} MB in ${baked.length} Assets; ` +
      `import ${times.map((x) => x.toFixed(0)).join("/")} ms; hash source ${hashMs.toFixed(1)} ms; decode baked ${decodeMs.toFixed(1)} ms`,
  );
}

const t0 = performance.now();
for (const n of [128, 256, 512]) {
  const glb = await gridGlb(n);
  await measure(`grid ${2 * n * n} tris`, "grid.glb", glb, gltfImporter as never, decodeBakedMesh);
}
for (const size of [1024, 2048]) {
  const png = encodePng({ width: size, height: size, data: noise(size, size), channels: 4 });
  await measure(`png ${size}²`, "a.png", png, imageImporter as never, decodeBakedTexture);
  const jpg = jpeg.encode({ width: size, height: size, data: noise(size, size) }, 85).data;
  await measure(`jpeg ${size}²`, "a.jpg", new Uint8Array(jpg), imageImporter as never, decodeBakedTexture);
}
console.log(`total ${ms(t0)}; node ${process.version}`);

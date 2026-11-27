/**
 * Generates procedural GLB meshes and PNG particle textures for the GPU Particle & VFX stage:
 * - `models/stage.glb`: unit `Box` (floor and obstacle pillars for Global SDF collision and soft
 *   particle depth fade) and faceted `Debris` crystal mesh for GPU mesh particle instancing.
 * - `textures/spark.png`: radial hot spark glow.
 * - `textures/smoke.png`: soft multi-lobe smoke puff.
 * - `textures/ribbon.png`: glowing energy ribbon profile.
 * - `textures/flipbook.png`: 2x2 expanding impact ring flipbook sprite sheet.
 *
 * Run from anywhere: `node examples/particles/scripts/generate-assets.ts`.
 */
import { mkdir, writeFile } from "node:fs/promises";
import { Document, type Material, type Mesh, WebIO } from "@gltf-transform/core";
import { encode } from "fast-png";

const assets = new URL("../assets/", import.meta.url);

interface GeometryPart {
  readonly positions: number[];
  readonly normals: number[];
  readonly uvs: number[];
  readonly indices: number[];
  readonly material: Material;
}

function addMesh(doc: Document, name: string, parts: readonly GeometryPart[]): Mesh {
  const buffer = doc.getRoot().listBuffers()[0] ?? null;
  const vec3 = (arr: number[]) =>
    doc.createAccessor().setType("VEC3").setArray(new Float32Array(arr)).setBuffer(buffer);
  const vec2 = (arr: number[]) =>
    doc.createAccessor().setType("VEC2").setArray(new Float32Array(arr)).setBuffer(buffer);
  const idx = (arr: number[]) =>
    doc.createAccessor().setType("SCALAR").setArray(new Uint16Array(arr)).setBuffer(buffer);
  const m = doc.createMesh(name);
  for (const part of parts) {
    m.addPrimitive(
      doc
        .createPrimitive()
        .setAttribute("POSITION", vec3(part.positions))
        .setAttribute("NORMAL", vec3(part.normals))
        .setAttribute("TEXCOORD_0", vec2(part.uvs))
        .setIndices(idx(part.indices))
        .setMaterial(part.material),
    );
  }
  return m;
}

function boxPart(material: Material): GeometryPart {
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (const n of [
    [1, 0, 0],
    [-1, 0, 0],
    [0, 1, 0],
    [0, -1, 0],
    [0, 0, 1],
    [0, 0, -1],
  ]) {
    const axis = n.findIndex((c) => c !== 0);
    const u = [0, 0, 0];
    const v = [0, 0, 0];
    u[(axis + 1) % 3] = 1;
    v[(axis + 2) % 3] = n[axis] as number;
    const first = positions.length / 3;
    for (const [a, b, uu, vv] of [
      [-1, -1, 0, 0],
      [1, -1, 1, 0],
      [1, 1, 1, 1],
      [-1, 1, 0, 1],
    ] as const) {
      positions.push(...n.map((c, i) => 0.5 * (c + a * (u[i] as number) + b * (v[i] as number))));
      normals.push(...n);
      uvs.push(uu, vv);
    }
    indices.push(first, first + 1, first + 2, first, first + 2, first + 3);
  }
  return { positions, normals, uvs, indices, material };
}

function debrisPart(material: Material): GeometryPart {
  // Faceted octahedron crystal with flat normals per face for crisp tumbling specular highlights.
  const verts: readonly [number, number, number][] = [
    [0, 0.7, 0],
    [0, -0.7, 0],
    [0.5, 0, 0],
    [-0.5, 0, 0],
    [0, 0, 0.5],
    [0, 0, -0.5],
  ];
  const faces: readonly [number, number, number][] = [
    [0, 4, 2],
    [0, 2, 5],
    [0, 5, 3],
    [0, 3, 4],
    [1, 2, 4],
    [1, 5, 2],
    [1, 3, 5],
    [1, 4, 3],
  ];
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (const [a, b, c] of faces) {
    const pa = verts[a] as [number, number, number];
    const pb = verts[b] as [number, number, number];
    const pc = verts[c] as [number, number, number];
    const e1 = [pb[0] - pa[0], pb[1] - pa[1], pb[2] - pa[2]] as const;
    const e2 = [pc[0] - pa[0], pc[1] - pa[1], pc[2] - pa[2]] as const;
    let nx = e1[1] * e2[2] - e1[2] * e2[1];
    let ny = e1[2] * e2[0] - e1[0] * e2[2];
    let nz = e1[0] * e2[1] - e1[1] * e2[0];
    const len = Math.hypot(nx, ny, nz) || 1;
    nx /= len;
    ny /= len;
    nz /= len;
    const base = positions.length / 3;
    positions.push(...pa, ...pb, ...pc);
    normals.push(nx, ny, nz, nx, ny, nz, nx, ny, nz);
    uvs.push(0.5, 0, 1, 1, 0, 1);
    indices.push(base, base + 1, base + 2);
  }
  return { positions, normals, uvs, indices, material };
}

async function stageGlb(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const stone = doc
    .createMaterial("Stone")
    .setBaseColorFactor([0.65, 0.56, 0.48, 1])
    .setMetallicFactor(0)
    .setRoughnessFactor(0.8);
  const shard = doc
    .createMaterial("Shard")
    .setBaseColorFactor([0.92, 0.68, 0.34, 1])
    .setMetallicFactor(0.4)
    .setRoughnessFactor(0.35);
  const scene = doc.createScene("Stage");
  scene.addChild(doc.createNode("Box").setMesh(addMesh(doc, "Box", [boxPart(stone)])));
  scene.addChild(doc.createNode("Debris").setMesh(addMesh(doc, "Debris", [debrisPart(shard)])));
  return new WebIO().writeBinary(doc);
}

const clampByte = (v: number): number => Math.max(0, Math.min(255, Math.round(v * 255)));

function sparkPng(): Uint8Array {
  const size = 64;
  const data = new Uint8Array(size * size * 4);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const u = (x + 0.5) / size - 0.5;
      const v = (y + 0.5) / size - 0.5;
      const r = Math.hypot(u, v) * 2;
      const core = Math.exp(-r * r * 12);
      const halo = Math.max(0, 1 - r) ** 2.2 * 0.6;
      const intensity = Math.min(1, core + halo);
      const off = (y * size + x) * 4;
      data[off] = clampByte(Math.min(1, core * 1.1 + halo));
      data[off + 1] = clampByte(Math.min(1, core * 0.95 + halo * 0.65));
      data[off + 2] = clampByte(Math.min(1, core * 0.8 + halo * 0.25));
      data[off + 3] = clampByte(intensity);
    }
  }
  return encode({ width: size, height: size, data, channels: 4 });
}

function smokePng(): Uint8Array {
  const size = 64;
  const data = new Uint8Array(size * size * 4);
  const lobes: readonly [number, number, number][] = [
    [0, 0, 0.42],
    [-0.16, 0.1, 0.28],
    [0.18, 0.08, 0.26],
    [0.04, -0.15, 0.27],
    [-0.12, -0.12, 0.24],
  ];
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const u = (x + 0.5) / size - 0.5;
      const v = (y + 0.5) / size - 0.5;
      let density = 0;
      for (const [cx, cy, rad] of lobes) {
        const d = Math.hypot(u - cx, v - cy) / rad;
        if (d < 1) {
          const s = 1 - d * d;
          density += s * s * 0.45;
        }
      }
      const edge = Math.max(0, 1 - Math.hypot(u, v) * 2);
      const alpha = Math.min(1, density * edge * 1.6);
      const shade = 0.78 + 0.22 * (0.5 - v);
      const off = (y * size + x) * 4;
      data[off] = clampByte(shade);
      data[off + 1] = clampByte(shade);
      data[off + 2] = clampByte(shade);
      data[off + 3] = clampByte(alpha);
    }
  }
  return encode({ width: size, height: size, data, channels: 4 });
}

function ribbonPng(): Uint8Array {
  const width = 64;
  const height = 32;
  const data = new Uint8Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    const v = Math.abs(((y + 0.5) / height) * 2 - 1);
    const band = Math.max(0, 1 - v) ** 1.8;
    const core = Math.exp(-v * v * 16);
    for (let x = 0; x < width; x++) {
      const u = (x + 0.5) / width;
      const pulse = 0.82 + 0.18 * Math.sin(u * Math.PI * 4);
      const a = Math.min(1, (band * 0.7 + core * 0.6) * pulse);
      const off = (y * width + x) * 4;
      data[off] = clampByte(0.4 + 0.6 * core);
      data[off + 1] = clampByte(0.82 + 0.18 * core);
      data[off + 2] = 255;
      data[off + 3] = clampByte(a);
    }
  }
  return encode({ width, height, data, channels: 4 });
}

function flipbookPng(): Uint8Array {
  const cell = 64;
  const size = cell * 2;
  const data = new Uint8Array(size * size * 4);
  for (let fy = 0; fy < 2; fy++) {
    for (let fx = 0; fx < 2; fx++) {
      const frame = fy * 2 + fx;
      const ringRadius = 0.14 + frame * 0.1;
      const ringWidth = 0.1 - frame * 0.014;
      const fade = 1 - frame * 0.18;
      for (let ly = 0; ly < cell; ly++) {
        for (let lx = 0; lx < cell; lx++) {
          const u = (lx + 0.5) / cell - 0.5;
          const v = (ly + 0.5) / cell - 0.5;
          const r = Math.hypot(u, v);
          const ring = Math.exp(-(((r - ringRadius) / ringWidth) ** 2));
          const center = frame === 0 ? Math.exp(-r * r * 35) : 0;
          const intensity = Math.min(1, (ring + center) * fade);
          const x = fx * cell + lx;
          const y = fy * cell + ly;
          const off = (y * size + x) * 4;
          data[off] = clampByte(Math.min(1, intensity * 1.1));
          data[off + 1] = clampByte(Math.min(1, intensity * 0.75));
          data[off + 2] = clampByte(Math.min(1, intensity * 0.35));
          data[off + 3] = clampByte(intensity);
        }
      }
    }
  }
  return encode({ width: size, height: size, data, channels: 4 });
}

await mkdir(new URL("models/", assets), { recursive: true });
await mkdir(new URL("textures/", assets), { recursive: true });
await writeFile(new URL("models/stage.glb", assets), await stageGlb());
await writeFile(new URL("textures/spark.png", assets), sparkPng());
await writeFile(new URL("textures/smoke.png", assets), smokePng());
await writeFile(new URL("textures/ribbon.png", assets), ribbonPng());
await writeFile(new URL("textures/flipbook.png", assets), flipbookPng());

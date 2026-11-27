/**
 * Generates procedural GLB meshes for the Real-Time GI atrium:
 * - `models/atrium.glb`: unit `Box` and smooth `Sphere` for the Cornell-box atrium, emissive light
 *   strips, animated occluder pillar, and metallic/diffuse spheres.
 * - `models/mascot.glb`: two-sphere VRM MToon figure with `giEqualizationFactor = 0.4` so indirect
 *   color bleed from the red and green atrium walls visibly tints its cel-shaded silhouette.
 *
 * Run from anywhere: `node examples/realtime-gi/scripts/generate-assets.ts`.
 */
import { mkdir, writeFile } from "node:fs/promises";
import { Document, Format, type Material, type Mesh, WebIO } from "@gltf-transform/core";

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

function spherePart(
  radius: number,
  center: readonly [number, number, number],
  material: Material,
): GeometryPart {
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  const [rings, segments] = [20, 32];
  for (let r = 0; r <= rings; r++) {
    const v = r / rings;
    const phi = v * Math.PI;
    for (let s = 0; s <= segments; s++) {
      const u = s / segments;
      const theta = u * 2 * Math.PI;
      const nx = Math.sin(phi) * Math.cos(theta);
      const ny = Math.cos(phi);
      const nz = -Math.sin(phi) * Math.sin(theta);
      normals.push(nx, ny, nz);
      positions.push(center[0] + radius * nx, center[1] + radius * ny, center[2] + radius * nz);
      uvs.push(u, v);
    }
  }
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * (segments + 1) + s;
      const b = a + segments + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return { positions, normals, uvs, indices, material };
}

async function atrium(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const plaster = doc
    .createMaterial("Plaster")
    .setBaseColorFactor([0.85, 0.85, 0.84, 1])
    .setMetallicFactor(0)
    .setRoughnessFactor(0.9);
  const scene = doc.createScene("Atrium");
  scene.addChild(doc.createNode("Box").setMesh(addMesh(doc, "Box", [boxPart(plaster)])));
  scene.addChild(
    doc.createNode("Sphere").setMesh(addMesh(doc, "Sphere", [spherePart(0.5, [0, 0, 0], plaster)])),
  );
  return new WebIO().writeBinary(doc);
}

const mtoon = (shade: number[], outline: number[], giEqualizationFactor: number) => ({
  specVersion: "1.0",
  shadeColorFactor: shade,
  shadingToonyFactor: 0.9,
  shadingShiftFactor: -0.05,
  giEqualizationFactor,
  outlineWidthMode: "screenCoordinates",
  outlineWidthFactor: 0.01,
  outlineColorFactor: outline,
  outlineLightingMixFactor: 0.35,
});

// biome-ignore lint/suspicious/noExplicitAny: raw glTF JSON is untyped.
async function glb(doc: Document, patch: (json: any) => void): Promise<Uint8Array> {
  const { json, resources } = await new WebIO().writeJSON(doc, { format: Format.GLB });
  patch(json);
  const pad = (b: Uint8Array, fill: number) => {
    const out = new Uint8Array(Math.ceil(b.length / 4) * 4).fill(fill);
    out.set(b);
    return out;
  };
  const head = pad(new TextEncoder().encode(JSON.stringify(json)), 0x20);
  const bin = pad(Object.values(resources)[0] ?? new Uint8Array(), 0);
  const out = new Uint8Array(28 + head.length + bin.length);
  const view = new DataView(out.buffer);
  view.setUint32(0, 0x46546c67, true);
  view.setUint32(4, 2, true);
  view.setUint32(8, out.length, true);
  view.setUint32(12, head.length, true);
  view.setUint32(16, 0x4e4f534a, true);
  out.set(head, 20);
  view.setUint32(20 + head.length, bin.length, true);
  view.setUint32(24 + head.length, 0x004e4942, true);
  out.set(bin, 28 + head.length);
  return out;
}

async function mascot(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const body = doc.createMaterial("Body").setBaseColorFactor([0.82, 0.86, 0.92, 1]);
  const head = doc.createMaterial("Head").setBaseColorFactor([0.98, 0.86, 0.78, 1]);
  const figure = addMesh(doc, "Mascot", [
    spherePart(0.42, [0, 0.42, 0], body),
    spherePart(0.28, [0, 1.05, 0], head),
  ]);
  doc.createScene("Mascot").addChild(doc.createNode("Mascot").setMesh(figure));
  return glb(doc, (json) => {
    json.extensionsUsed = ["VRMC_materials_mtoon"];
    json.materials[0].extensions = {
      VRMC_materials_mtoon: mtoon([0.38, 0.42, 0.56], [0.08, 0.1, 0.16], 0.4),
    };
    json.materials[1].extensions = {
      VRMC_materials_mtoon: mtoon([0.74, 0.52, 0.48], [0.18, 0.08, 0.08], 0.35),
    };
  });
}

await mkdir(new URL("models/", assets), { recursive: true });
await writeFile(new URL("models/atrium.glb", assets), await atrium());
await writeFile(new URL("models/mascot.glb", assets), await mascot());

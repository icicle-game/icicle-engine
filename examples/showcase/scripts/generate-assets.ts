/**
 * Writes the showcase's binary assets: `models/props.glb` (a unit box and a sphere with PBR
 * materials), `models/mascot.glb` (a two-sphere figure with VRM MToon materials) and
 * `textures/badge.png`. Every byte comes from this script, so the files are ours to redistribute.
 *
 * Run from anywhere: `node examples/showcase/scripts/generate-assets.ts`.
 */
import { writeFile } from "node:fs/promises";
import { Document, Format, type Material, type Mesh, WebIO } from "@gltf-transform/core";
import { encode } from "fast-png";

const assets = new URL("../assets/", import.meta.url);

function box(doc: Document, material: Material): Mesh {
  const positions: number[] = [];
  const normals: number[] = [];
  const indices: number[] = [];
  for (const n of [
    [1, 0, 0],
    [-1, 0, 0],
    [0, 1, 0],
    [0, -1, 0],
    [0, 0, 1],
    [0, 0, -1],
  ]) {
    // Two axes spanning the face, ordered so its corners wind counter-clockwise seen from outside.
    const axis = n.findIndex((c) => c !== 0);
    const u = [0, 0, 0];
    const v = [0, 0, 0];
    u[(axis + 1) % 3] = 1;
    v[(axis + 2) % 3] = n[axis] as number;
    const first = positions.length / 3;
    for (const [a, b] of [
      [-1, -1],
      [1, -1],
      [1, 1],
      [-1, 1],
    ] as const) {
      positions.push(...n.map((c, i) => 0.5 * (c + a * (u[i] as number) + b * (v[i] as number))));
      normals.push(...n);
    }
    indices.push(first, first + 1, first + 2, first, first + 2, first + 3);
  }
  return mesh(doc, "Box", [{ positions, normals, indices, material }]);
}

/** A UV sphere of `radius` around `center`. */
function sphere(radius: number, center: readonly number[], material: Material) {
  const positions: number[] = [];
  const normals: number[] = [];
  const indices: number[] = [];
  const [rings, segments] = [16, 32];
  for (let r = 0; r <= rings; r++) {
    const phi = (r / rings) * Math.PI;
    for (let s = 0; s <= segments; s++) {
      const theta = (s / segments) * 2 * Math.PI;
      const n = [Math.sin(phi) * Math.cos(theta), Math.cos(phi), -Math.sin(phi) * Math.sin(theta)];
      normals.push(...n);
      positions.push(...n.map((c, i) => (center[i] as number) + radius * c));
    }
  }
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * (segments + 1) + s;
      const b = a + segments + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  return { positions, normals, indices, material };
}

function mesh(
  doc: Document,
  name: string,
  parts: readonly {
    positions: number[];
    normals: number[];
    indices: number[];
    material: Material;
  }[],
): Mesh {
  const buffer = doc.getRoot().listBuffers()[0];
  const accessor = (type: "VEC3" | "SCALAR", array: Float32Array | Uint16Array) =>
    doc
      .createAccessor()
      .setType(type)
      .setArray(array as Float32Array<ArrayBuffer>)
      .setBuffer(buffer ?? null);
  const result = doc.createMesh(name);
  for (const { positions, normals, indices, material } of parts) {
    result.addPrimitive(
      doc
        .createPrimitive()
        .setAttribute("POSITION", accessor("VEC3", new Float32Array(positions)))
        .setAttribute("NORMAL", accessor("VEC3", new Float32Array(normals)))
        .setIndices(accessor("SCALAR", new Uint16Array(indices)))
        .setMaterial(material),
    );
  }
  return result;
}

async function props(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const crate = doc
    .createMaterial("Crate")
    .setBaseColorFactor([0.85, 0.45, 0.12, 1])
    .setMetallicFactor(0)
    .setRoughnessFactor(0.6);
  const chrome = doc
    .createMaterial("Chrome")
    .setBaseColorFactor([0.9, 0.9, 0.92, 1])
    .setMetallicFactor(1)
    .setRoughnessFactor(0.25);
  const scene = doc.createScene("Props");
  scene.addChild(doc.createNode("Box").setMesh(box(doc, crate)));
  scene.addChild(
    doc.createNode("Sphere").setMesh(mesh(doc, "Sphere", [sphere(0.5, [0, 0, 0], chrome)])),
  );
  return new WebIO().writeBinary(doc);
}

/** VRM 1.0 MToon parameters of a Material, which the importer maps to `icicle.toon`. */
const mtoon = (shade: number[], outline: number[]) => ({
  specVersion: "1.0",
  shadeColorFactor: shade,
  shadingToonyFactor: 0.95,
  shadingShiftFactor: 0,
  outlineWidthMode: "screenCoordinates",
  outlineWidthFactor: 0.012,
  outlineColorFactor: outline,
  outlineLightingMixFactor: 0.3,
});

async function mascot(): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const body = doc.createMaterial("Body").setBaseColorFactor([0.55, 0.8, 1, 1]);
  const head = doc.createMaterial("Head").setBaseColorFactor([1, 0.72, 0.55, 1]);
  const figure = mesh(doc, "Mascot", [
    sphere(0.45, [0, 0.45, 0], body),
    sphere(0.3, [0, 1.12, 0], head),
  ]);
  doc.createScene("Mascot").addChild(doc.createNode("Mascot").setMesh(figure));
  return glb(doc, (json) => {
    json.extensionsUsed = ["VRMC_materials_mtoon"];
    json.materials[0].extensions = {
      VRMC_materials_mtoon: mtoon([0.25, 0.3, 0.7], [0.05, 0.08, 0.2]),
    };
    json.materials[1].extensions = {
      VRMC_materials_mtoon: mtoon([0.75, 0.35, 0.45], [0.2, 0.08, 0.06]),
    };
  });
}

/** `doc` as GLB bytes after `patch` edits its JSON, which can add extensions glTF-Transform does not know. */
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
  view.setUint32(0, 0x46546c67, true); // "glTF"
  view.setUint32(4, 2, true);
  view.setUint32(8, out.length, true);
  view.setUint32(12, head.length, true);
  view.setUint32(16, 0x4e4f534a, true); // "JSON"
  out.set(head, 20);
  view.setUint32(20 + head.length, bin.length, true);
  view.setUint32(24 + head.length, 0x004e4942, true); // "BIN"
  out.set(bin, 28 + head.length);
  return out;
}

/** A 16×16 badge: a white snowflake cross on a blue disc with a dark rim; clear outside it. */
function badge(): Uint8Array {
  const size = 16;
  const data = new Uint8Array(size * size * 4);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      const [dx, dy] = [x - 7.5, y - 7.5];
      const r = Math.hypot(dx, dy);
      const arm = Math.abs(dx) < 1 || Math.abs(dy) < 1 || Math.abs(Math.abs(dx) - Math.abs(dy)) < 1;
      const color =
        r > 8
          ? [0, 0, 0, 0]
          : r > 6.5
            ? [20, 30, 70, 255]
            : arm && r < 5.5
              ? [255, 255, 255, 255]
              : [60, 120, 220, 255];
      data.set(color, (y * size + x) * 4);
    }
  }
  return encode({ width: size, height: size, data, channels: 4 });
}

await writeFile(new URL("models/props.glb", assets), await props());
await writeFile(new URL("models/mascot.glb", assets), await mascot());
await writeFile(new URL("textures/badge.png", assets), badge());

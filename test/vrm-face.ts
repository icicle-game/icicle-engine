import { Document, Format, WebIO } from "@gltf-transform/core";

/** A quad facing +Z from (x0, y0) to (x1, y1) at depth z, as glTF positions and triangle indices. */
const quad = (x0: number, y0: number, x1: number, y1: number, z: number) => ({
  positions: [x0, y0, z, x1, y0, z, x1, y1, z, x0, y1, z],
  indices: [0, 1, 2, 0, 2, 3],
});

/**
 * A VRM 1.0 face with the preset Expressions given: a skin-colored quad, material 0, with two dark
 * eyes, material 1, in front of it. Its one Morph Target lowers each eye's top edge to leave a slit.
 */
export async function faceVrm(preset: object): Promise<Uint8Array> {
  const doc = new Document();
  const buffer = doc.createBuffer();
  const accessor = (
    type: "VEC3" | "SCALAR",
    array: Float32Array<ArrayBuffer> | Uint16Array<ArrayBuffer>,
  ) => doc.createAccessor().setType(type).setArray(array).setBuffer(buffer);
  const primitive = (quads: ReturnType<typeof quad>[], material: string, lower: boolean) => {
    const p = quads.flatMap((q) => q.positions);
    const i = quads.flatMap((q, n) => q.indices.map((k) => k + n * 4));
    // The top two corners of each eye move down by 90% of its height.
    const blink = p.map((_, k) => (lower && k % 3 === 1 && k % 12 >= 6 ? -0.18 : 0));
    return doc
      .createPrimitive()
      .setMaterial(doc.createMaterial(material))
      .setAttribute("POSITION", accessor("VEC3", new Float32Array(p)))
      .setAttribute(
        "NORMAL",
        accessor("VEC3", new Float32Array(p.map((_, k) => (k % 3 === 2 ? 1 : 0)))),
      )
      .setIndices(accessor("SCALAR", new Uint16Array(i)))
      .addTarget(
        doc
          .createPrimitiveTarget("Blink")
          .setAttribute("POSITION", accessor("VEC3", new Float32Array(blink))),
      );
  };
  const skin = primitive([quad(-0.5, -0.4, 0.5, 0.4, 0)], "Skin", false);
  const eyes = primitive(
    [quad(0.12, -0.05, 0.28, 0.15, 0.02), quad(-0.28, -0.05, -0.12, 0.15, 0.02)],
    "Eyes",
    true,
  );
  const mesh = doc.createMesh("Face").addPrimitive(skin).addPrimitive(eyes);
  doc.createScene().addChild(doc.createNode("Face").setMesh(mesh));
  const { json, resources } = await new WebIO().writeJSON(doc, { format: Format.GLB });
  const mtoon = (base: number[], shade: number[]) => ({
    pbrMetallicRoughness: { baseColorFactor: base },
    extensions: {
      KHR_materials_unlit: {},
      VRMC_materials_mtoon: {
        specVersion: "1.0",
        shadeColorFactor: shade,
        shadingToonyFactor: 0.95,
        outlineWidthMode: "none",
      },
    },
  });
  json.materials = [
    { name: "Skin", ...mtoon([1, 0.82, 0.72, 1], [0.85, 0.55, 0.5]) },
    { name: "Eyes", ...mtoon([0.16, 0.1, 0.3, 1], [0.1, 0.05, 0.2]) },
  ];
  json.extensionsUsed = ["KHR_materials_unlit", "VRMC_materials_mtoon", "VRMC_vrm"];
  json.extensions = {
    VRMC_vrm: {
      specVersion: "1.0",
      humanoid: { humanBones: {} },
      expressions: { preset },
    },
  };
  return glb(json, Object.values(resources)[0] ?? new Uint8Array());
}

/** A GLB of a glTF JSON and its one binary buffer. */
function glb(json: object, bin: Uint8Array): Uint8Array {
  const pad = (b: Uint8Array, fill: number) => {
    const out = new Uint8Array(Math.ceil(b.length / 4) * 4).fill(fill);
    out.set(b);
    return out;
  };
  const head = pad(new TextEncoder().encode(JSON.stringify(json)), 0x20);
  const body = pad(bin, 0);
  const out = new Uint8Array(28 + head.length + body.length);
  const view = new DataView(out.buffer);
  view.setUint32(0, 0x46546c67, true);
  view.setUint32(4, 2, true);
  view.setUint32(8, out.length, true);
  view.setUint32(12, head.length, true);
  view.setUint32(16, 0x4e4f534a, true);
  out.set(head, 20);
  view.setUint32(20 + head.length, body.length, true);
  view.setUint32(24 + head.length, 0x004e4942, true);
  out.set(body, 28 + head.length);
  return out;
}

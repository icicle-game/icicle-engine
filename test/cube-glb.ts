import { Document, WebIO } from "@gltf-transform/core";

/** A 1 m cube with a red PBR material, turned so three faces show, as a glTF binary. */
export async function cubeGlb(): Promise<Uint8Array> {
  const doc = new Document();
  const buffer = doc.createBuffer();
  const faces = [
    [1, 0, 0],
    [-1, 0, 0],
    [0, 1, 0],
    [0, -1, 0],
    [0, 0, 1],
    [0, 0, -1],
  ];
  const positions: number[] = [];
  const normals: number[] = [];
  const indices: number[] = [];
  for (const n of faces) {
    // Two axes spanning the face, ordered so its corners wind counter-clockwise seen from outside.
    const axis = n.findIndex((c) => c !== 0);
    const sign = n[axis] as number;
    const u = [0, 0, 0];
    const v = [0, 0, 0];
    u[(axis + 1) % 3] = 1;
    v[(axis + 2) % 3] = sign;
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
  const accessor = (
    type: "VEC3" | "SCALAR",
    array: Float32Array<ArrayBuffer> | Uint16Array<ArrayBuffer>,
  ) => doc.createAccessor().setType(type).setArray(array).setBuffer(buffer);
  const material = doc
    .createMaterial("Red")
    .setBaseColorFactor([0.8, 0.1, 0.08, 1])
    .setMetallicFactor(0)
    .setRoughnessFactor(0.5);
  const primitive = doc
    .createPrimitive()
    .setAttribute("POSITION", accessor("VEC3", new Float32Array(positions)))
    .setAttribute("NORMAL", accessor("VEC3", new Float32Array(normals)))
    .setIndices(accessor("SCALAR", new Uint16Array(indices)))
    .setMaterial(material);
  const half = (angle: number) => [Math.sin(angle / 2), Math.cos(angle / 2)] as const;
  const [sx, cx] = half(Math.PI / 6);
  const [sy, cy] = half(Math.PI / 4);
  // Turned 45° about Y, then tilted 30° about X toward the camera.
  const rotation: [number, number, number, number] = [sx * cy, cx * sy, sx * sy, cx * cy];
  doc
    .createScene()
    .addChild(
      doc
        .createNode("Cube")
        .setMesh(doc.createMesh("Cube").addPrimitive(primitive))
        .setRotation(rotation),
    );
  return new WebIO().writeBinary(doc);
}

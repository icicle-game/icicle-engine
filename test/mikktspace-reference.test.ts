import { readFileSync } from "node:fs";
import { WebIO } from "@gltf-transform/core";
import { importAsset, memoryAssetSource } from "@icicle-engine/core";
import { gltfImporter, gltfPbrMapper } from "@icicle-engine/importers";
import { decodeBakedMesh } from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import { expect, test } from "vitest";

test("a normal-mapped glTF primitive without tangents imports with the MikkTSpace tangents Blender exported for it", async () => {
  // A curved patch, a quad and a mirrored quad of Khronos' NormalTangentMirrorTest (CC-BY 4.0),
  // with the tangents Blender exported.
  const io = new WebIO();
  const doc = await io.readBinary(
    readFileSync(new URL("mikktspace-reference.glb", import.meta.url)),
  );
  const p = doc.getRoot().listMeshes()[0]?.listPrimitives()[0];
  if (!p) throw new Error("The fixture has no primitive.");
  const at = (name: string, v: number) => p.getAttribute(name)?.getElement(v, []) ?? [];
  const reference = new Map<string, number[]>();
  for (let v = 0; v < (p.getAttribute("POSITION")?.getCount() ?? 0); v++) {
    const key = [...at("POSITION", v), ...at("NORMAL", v), ...at("TEXCOORD_0", v)];
    reference.set(JSON.stringify(key), at("TANGENT", v));
  }
  expect(new Set([...reference.values()].map((t) => t[3]))).toEqual(new Set([1, -1]));
  const bumps = encodePng({ width: 1, height: 1, data: new Uint8Array([128, 128, 255, 255]) });
  const texture = doc.createTexture().setImage(bumps).setMimeType("image/png");
  p.setAttribute("TANGENT", null).setMaterial(doc.createMaterial().setNormalTexture(texture));

  const files = { "ref.glb": await io.writeBinary(doc) };
  const read = memoryAssetSource("t", files).read;
  const result = await importAsset(gltfImporter, "ref.glb", read, [gltfPbrMapper]);
  const mesh = decodeBakedMesh(result.assets["mesh/Tangents"] ?? new Uint8Array());
  const uvs = new Float32Array(mesh.attributes.buffer);
  const count = mesh.positions.length / 3;
  expect(count).toBe(reference.size);
  for (let v = 0; v < count; v++) {
    const key = JSON.stringify([
      ...mesh.positions.subarray(3 * v, 3 * v + 3),
      ...mesh.normals.subarray(7 * v, 7 * v + 3),
      ...uvs.subarray(3 * v, 3 * v + 2),
    ]);
    const expected = reference.get(key) ?? [];
    const tangent = Array.from(mesh.normals.subarray(7 * v + 3, 7 * v + 7));
    expect(tangent[3], key).toBe(expected[3]);
    for (let c = 0; c < 3; c++) expect(tangent[c], key).toBeCloseTo(expected[c] ?? Number.NaN, 4);
  }
});

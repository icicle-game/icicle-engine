// biome-ignore-all lint/style/noNonNullAssertion: fixtures index arrays within their lengths.
// biome-ignore-all lint/suspicious/noExplicitAny: fixtures patch raw glTF JSON.

import { Document, Format, type TypedArray, WebIO } from "@gltf-transform/core";
import {
  AssetSourceKind,
  createApp,
  definePlugin,
  importAsset,
  memoryAssetSource,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  decodeBakedMesh,
  decodeBakedTexture,
  RenderAssetsPlugin,
  ToonPlugin,
} from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import { expect, test } from "vitest";
import { gltfImporter } from "./gltf-importer.ts";
import { ImportersPlugin } from "./importers-plugin.ts";
import { gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "./material-mappers.ts";

const mappers = [gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper];
const utf8 = (s: string) => new TextEncoder().encode(s);
const text = (bytes: Uint8Array | undefined) => new TextDecoder().decode(bytes);
const json = (bytes: Uint8Array | undefined) => JSON.parse(text(bytes));
const png = (gray: number) =>
  encodePng({ width: 2, height: 2, data: new Uint8Array(16).fill(gray), channels: 4 });

/** A GLB of the document, its JSON patched first, as a VRM's extensions must be. */
async function glb(doc: Document, patch: (json: any) => void = () => {}): Promise<Uint8Array> {
  const { json, resources } = await new WebIO().writeJSON(doc, { format: Format.GLB });
  patch(json);
  const pad = (b: Uint8Array, fill: number) => {
    const out = new Uint8Array(Math.ceil(b.length / 4) * 4).fill(fill);
    out.set(b);
    return out;
  };
  const head = pad(utf8(JSON.stringify(json)), 0x20);
  const bin = pad(Object.values(resources)[0] ?? new Uint8Array(), 0);
  const out = new Uint8Array(20 + head.length + (bin.length > 0 ? 8 + bin.length : 0));
  const view = new DataView(out.buffer);
  view.setUint32(0, 0x46546c67, true);
  view.setUint32(4, 2, true);
  view.setUint32(8, out.length, true);
  view.setUint32(12, head.length, true);
  view.setUint32(16, 0x4e4f534a, true);
  out.set(head, 20);
  if (bin.length > 0) {
    view.setUint32(20 + head.length, bin.length, true);
    view.setUint32(24 + head.length, 0x004e4942, true);
    out.set(bin, 28 + head.length);
  }
  return out;
}

const run = (files: Record<string, Uint8Array | string>, path: string) =>
  importAsset(gltfImporter, path, memoryAssetSource("t", files).read, mappers);

function accessor(doc: Document, type: "SCALAR" | "VEC2" | "VEC3" | "VEC4", array: TypedArray) {
  return doc
    .createAccessor()
    .setType(type)
    .setArray(array)
    .setBuffer(doc.getRoot().listBuffers()[0]!);
}

/** Each Section's triangles, as Mesh vertex indices read back through its Clusters. */
function sectionTriangles(mesh: BakedMesh): number[][][] {
  return mesh.sections.map((s) => {
    const out: number[][] = [];
    for (let c = s.firstCluster; c < s.firstCluster + s.clusterCount; c++) {
      const [vertexOffset, triangleOffset, , triangleCount] = mesh.clusters.subarray(
        c * 4,
        c * 4 + 4,
      );
      for (let t = 0; t < triangleCount!; t++) {
        const corner = (k: number) =>
          mesh.clusterVertices[
            vertexOffset! + mesh.clusterTriangles[triangleOffset! + t * 3 + k]!
          ]!;
        out.push([corner(0), corner(1), corner(2)]);
      }
    }
    return out.sort((a, b) => a[0]! - b[0]!);
  });
}

/** A quad and a triangle without normals in one Mesh, under a translated root node. */
function quadAndTriangle(): Document {
  const doc = new Document();
  doc.createBuffer();
  const bricks = doc.createTexture("Bricks").setImage(png(200)).setMimeType("image/png");
  const red = doc
    .createMaterial("Red")
    .setBaseColorFactor([1, 0, 0, 1])
    .setBaseColorTexture(bricks)
    .setDoubleSided(true);
  const glow = doc
    .createMaterial("Glow")
    .setEmissiveFactor([1, 1, 0])
    .setAlphaMode("MASK")
    .setAlphaCutoff(0.25);
  const quad = doc
    .createPrimitive()
    .setMaterial(red)
    .setAttribute(
      "POSITION",
      accessor(doc, "VEC3", new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0])),
    )
    .setAttribute(
      "NORMAL",
      accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1])),
    )
    .setAttribute("TEXCOORD_0", accessor(doc, "VEC2", new Float32Array([0, 1, 1, 1, 0, 0, 1, 0])))
    .setIndices(accessor(doc, "SCALAR", new Uint16Array([0, 1, 2, 2, 1, 3])));
  const triangle = doc
    .createPrimitive()
    .setMaterial(glow)
    .setAttribute("POSITION", accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 2, 0, 1, 1])))
    .setAttribute(
      "COLOR_0",
      accessor(doc, "VEC4", new Float32Array([1, 0, 0, 1, 0, 1, 0, 1, 0, 0, 1, 0.5])),
    );
  const mesh = doc.createMesh("Panel").addPrimitive(quad).addPrimitive(triangle);
  const body = doc.createNode("Body").setMesh(mesh).setRotation([0, Math.SQRT1_2, 0, Math.SQRT1_2]);
  const root = doc.createNode("Root").setTranslation([0, 1.5, 0]).addChild(body);
  doc.createScene("Scene").addChild(root);
  return doc;
}

test("a GLB imports to a Mesh with a Section per primitive, its Materials, Textures and #scene", async () => {
  const result = await run({ "props/panel.glb": await glb(quadAndTriangle()) }, "props/panel.glb");
  expect(Object.keys(result.assets).sort()).toEqual([
    "material/Glow",
    "material/Red",
    "mesh/Panel",
    "scene",
    "texture/0",
  ]);
  expect(result.warnings).toEqual([]);

  const mesh = decodeBakedMesh(result.assets["mesh/Panel"]!);
  expect(mesh.sections.map((s) => s.material)).toEqual([
    "icicle.material:props/panel.glb#material/Red",
    "icicle.material:props/panel.glb#material/Glow",
  ]);
  // The triangle's vertices follow the quad's in the shared streams.
  expect(sectionTriangles(mesh)).toEqual([
    [
      [0, 1, 2],
      [2, 1, 3],
    ],
    [[4, 5, 6]],
  ]);
  expect(Array.from(mesh.positions)).toEqual([
    0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0, 0, 0, 1, 0, 0, 2, 0, 1, 1,
  ]);
  expect(Array.from(mesh.bounds)).toEqual([0, 0, 0, 1, 1, 2]);
  // Normal xyz and tangent xyzw; the triangle had no normals, so it gets its flat one (-x).
  expect(Array.from(mesh.normals.subarray(0, 7))).toEqual([0, 0, 1, 0, 0, 0, 0]);
  expect(Array.from(mesh.normals.subarray(28, 35))).toEqual([-1, 0, 0, 0, 0, 0, 0]);
  // UV as two f32, then unorm8x4 vertex color: white where the primitive has none.
  const uv = new Float32Array(mesh.attributes.buffer);
  expect([uv[3], uv[4], mesh.attributes[5]]).toEqual([1, 1, 0xffffffff]);
  expect(mesh.attributes[20]).toBe(0x80ff0000);
  expect(mesh.outlineNormals).toBeUndefined();

  expect(json(result.assets["material/Red"])).toEqual({
    shadingModel: "icicle.pbr@1",
    params: {
      baseColorFactor: [1, 0, 0, 1],
      baseColorTexture: "icicle.texture:props/panel.glb#texture/0",
    },
    renderState: { alphaMode: "opaque", alphaCutoff: 0.5, doubleSided: true },
  });
  expect(json(result.assets["material/Glow"])).toEqual({
    shadingModel: "icicle.pbr@1",
    params: { emissiveFactor: [1, 1, 0] },
    renderState: { alphaMode: "mask", alphaCutoff: 0.25, doubleSided: false },
  });
  const texture = decodeBakedTexture(result.assets["texture/0"]!);
  expect(texture).toMatchObject({
    colorSpace: "srgb",
    usage: "wrap",
    sampler: "linear-repeat",
    width: 256,
  });

  expect(text(result.assets.scene)).toBe(`{
  "format": "icicle.scene@1",
  "components": {
    "icicle.ChildOf": 1,
    "icicle.MeshRenderer": 1,
    "icicle.Transform": 1
  },
  "entities": [
    {
      "id": "Root",
      "components": {
        "icicle.Transform": {
          "translation": [
            0,
            1.5,
            0
          ]
        }
      }
    },
    {
      "id": "Root/Body",
      "components": {
        "icicle.ChildOf": {
          "parent": "Root"
        },
        "icicle.MeshRenderer": {
          "mesh": "icicle.mesh:props/panel.glb#mesh/Panel"
        },
        "icicle.Transform": {
          "rotation": [
            0,
            0.70710677,
            0,
            0.70710677
          ]
        }
      }
    }
  ]
}
`);
});

/** A skinned triangle with a Morph Target and an MToon material, as a VRM 1.0 file has them. */
async function vrmFile(mtoon: Record<string, unknown> = {}): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const base = doc.createTexture("Base").setImage(png(220)).setMimeType("image/png");
  const normal = doc.createTexture("Normal").setImage(png(128)).setMimeType("image/png");
  doc.createTexture("Shade").setImage(png(90)).setMimeType("image/png");
  const face = doc
    .createMaterial("Face")
    .setBaseColorFactor([1, 0.9, 0.8, 1])
    .setBaseColorTexture(base)
    .setNormalTexture(normal)
    .setNormalScale(0.5);
  const blink = doc
    .createPrimitiveTarget("Blink")
    .setAttribute(
      "POSITION",
      accessor(doc, "VEC3", new Float32Array([0, -0.1, 0, 0, -0.1, 0, 0, 0, 0])),
    );
  const triangle = doc
    .createPrimitive()
    .setMaterial(face)
    .setAttribute("POSITION", accessor(doc, "VEC3", new Float32Array([0, 1, 0, 1, 1, 0, 0, 2, 0])))
    .setAttribute("NORMAL", accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 1, 0, 0, 1])))
    .setAttribute(
      "JOINTS_0",
      accessor(doc, "VEC4", new Uint16Array([0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0])),
    )
    .setAttribute(
      "WEIGHTS_0",
      accessor(doc, "VEC4", new Float32Array([0.5, 0.5, 0, 0, 0.5, 0.5, 0, 0, 1, 0, 0, 0])),
    )
    .addTarget(blink);
  const mesh = doc.createMesh("Face").addPrimitive(triangle).setWeights([0.25]);
  const armature = doc.createNode("Armature");
  const hips = doc.createNode("Hips").setTranslation([0, 1, 0]);
  const spine = doc.createNode("Spine");
  const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  const skin = doc
    .createSkin()
    .addJoint(hips)
    .addJoint(spine)
    .setInverseBindMatrices(
      accessor(doc, "MAT4" as "VEC4", new Float32Array([...identity, ...identity])),
    );
  const body = doc.createNode("Body").setMesh(mesh).setSkin(skin);
  hips.addChild(spine);
  armature.addChild(hips).addChild(body);
  doc.createScene().addChild(armature);
  return glb(doc, (json) => {
    const shade = json.images.findIndex((i: any) => i.name === "Shade");
    json.textures.push({ source: shade });
    json.extensionsUsed = [
      "KHR_materials_unlit",
      "VRMC_materials_mtoon",
      "VRMC_vrm",
      "VRMC_springBone",
    ];
    json.materials[0].extensions = {
      KHR_materials_unlit: {},
      VRMC_materials_mtoon: {
        specVersion: "1.0",
        shadeColorFactor: [0.5, 0.4, 0.4],
        shadeMultiplyTexture: { index: json.textures.length - 1 },
        shadingShiftFactor: -0.1,
        shadingShiftTexture: { index: 0, scale: 0.3 },
        shadingToonyFactor: 0.95,
        giEqualizationFactor: 0.8,
        outlineWidthMode: "screenCoordinates",
        outlineWidthFactor: 0.01,
        outlineColorFactor: [0, 0, 0],
        outlineLightingMixFactor: 1,
        ...mtoon,
      },
    };
    json.extensions = {
      VRMC_vrm: {
        specVersion: "1.0",
        humanoid: { humanBones: { hips: { node: 1 }, spine: { node: 2 } } },
      },
      VRMC_springBone: { specVersion: "1.0", springs: [] },
    };
  });
}

test("a VRM's MToon material maps to icicle.toon field for field, with each texture in its color space", async () => {
  const result = await run({ "hero.vrm": await vrmFile() }, "hero.vrm");
  expect(result.warnings).toEqual([]);
  expect(Object.keys(result.assets).sort()).toEqual([
    "material/Face",
    "mesh/Face",
    "scene",
    "texture/0",
    "texture/0/linear",
    "texture/1",
    "texture/2",
    "vrm",
  ]);
  const texture = (name: string) => `icicle.texture:hero.vrm#${name}`;
  expect(json(result.assets["material/Face"])).toEqual({
    shadingModel: "icicle.toon@1",
    params: {
      baseColorFactor: [1, 0.9, 0.8, 1],
      baseColorTexture: texture("texture/0"),
      normalTexture: texture("texture/1"),
      normalTextureScale: 0.5,
      shadeColorFactor: [0.5, 0.4, 0.4],
      shadeMultiplyTexture: texture("texture/2"),
      shadingShiftFactor: -0.1,
      shadingShiftTexture: texture("texture/0/linear"),
      shadingShiftTextureScale: 0.3,
      shadingToonyFactor: 0.95,
      giEqualizationFactor: 0.8,
      outlineWidthMode: "screenCoordinates",
      outlineWidthFactor: 0.01,
      outlineColorFactor: [0, 0, 0],
      outlineLightingMixFactor: 1,
    },
    renderState: { alphaMode: "opaque", alphaCutoff: 0.5, doubleSided: false },
  });
  const colorSpace = (name: string) => decodeBakedTexture(result.assets[name]!).colorSpace;
  expect(["texture/0", "texture/0/linear", "texture/1", "texture/2"].map(colorSpace)).toEqual([
    "srgb",
    "linear",
    "linear",
    "srgb",
  ]);
});

test("with the toon Plugin, a VRM's Material loads checked against icicle.toon@1", async () => {
  const files = {
    "hero.vrm": await vrmFile(),
    "bad.vrm": await vrmFile({ shadingToonyFactor: 1.5 }),
  };
  const game = definePlugin({
    name: "game",
    requires: [ImportersPlugin, RenderAssetsPlugin, ToonPlugin],
    build: (app) => app.add(AssetSourceKind, memoryAssetSource("game.files", files)),
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const hero = app.assets.load("icicle.material:hero.vrm#material/Face");
  const bad = app.assets.load("icicle.material:bad.vrm#material/Face");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.get(hero)).toMatchObject({
    shadingModel: "icicle.toon",
    params: { shadeColorFactor: [0.5, 0.4, 0.4], shadingToonyFactor: 0.95, receiveShadowFactor: 1 },
  });
  expect(app.assets.info(hero).warnings).toEqual([
    "icicle.toon@1 does not evaluate params.normalTexture, params.normalTextureScale, params.shadingShiftTexture, params.shadingShiftTextureScale, params.outlineWidthMode, params.outlineWidthFactor yet; they are kept but change nothing.",
  ]);
  expect(app.assets.info(bad)).toMatchObject({
    state: "failed",
    error: expect.stringContaining("params.shadingToonyFactor: must be at most 1"),
  });
});

test("a VRM carries its skin and Morph Target streams, Outline Normals and its raw VRM JSON", async () => {
  const result = await run({ "hero.vrm": await vrmFile() }, "hero.vrm");
  const mesh = decodeBakedMesh(result.assets["mesh/Face"]!);
  expect(Array.from(mesh.joints!)).toEqual([0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0]);
  expect(Array.from(mesh.weights!)).toEqual([
    32768, 32768, 0, 0, 32768, 32768, 0, 0, 65535, 0, 0, 0,
  ]);
  expect(mesh.skin?.joints).toEqual(["Armature/Hips", "Armature/Hips/Spine"]);
  expect(mesh.skin?.inverseBindMatrices).toHaveLength(32);
  expect(mesh.morphTargets).toEqual([
    { name: "Blink", weight: 0.25, positions: new Float32Array([0, -0.1, 0, 0, -0.1, 0, 0, 0, 0]) },
  ]);
  expect(mesh.outlineNormals).toHaveLength(3);

  expect(json(result.assets.vrm)).toEqual({
    VRMC_vrm: {
      specVersion: "1.0",
      humanoid: { humanBones: { hips: { node: 1 }, spine: { node: 2 } } },
    },
    VRMC_springBone: { specVersion: "1.0", springs: [] },
    nodes: ["Armature", "Armature/Hips", "Armature/Hips/Spine", "Armature/Body"],
  });

  const files = {
    "hero.vrm": await vrmFile(),
    "hero.vrm.import.json": '{ "outlineNormals": false }',
  };
  const off = await run(files, "hero.vrm");
  expect(decodeBakedMesh(off.assets["mesh/Face"]!).outlineNormals).toBeUndefined();
});

test("texCoord other than 0, KHR_texture_transform, blending and non-triangle primitives import with warnings", async () => {
  const file = await glb(quadAndTriangle(), (json) => {
    const red = json.materials[0];
    red.alphaMode = "BLEND";
    red.pbrMetallicRoughness.baseColorTexture.texCoord = 1;
    red.normalTexture = { index: 0, extensions: { KHR_texture_transform: { scale: [2, 2] } } };
    json.meshes[0].primitives[1].mode = 1;
  });
  const result = await run({ "panel.glb": file }, "panel.glb");
  expect(result.warnings).toEqual([
    "material/Red: a texture reads texCoord 1; only texCoord 0 is read.",
    "material/Red: KHR_texture_transform is not supported; ignored.",
    "material/Red: alphaMode BLEND is not supported; drawn as opaque.",
    "mesh/Panel: a primitive is not triangles; not imported.",
  ]);
  expect(json(result.assets["material/Red"]).renderState.alphaMode).toBe("opaque");
  expect(decodeBakedMesh(result.assets["mesh/Panel"]!).sections).toHaveLength(1);
});

test("glTF JSON reads its external buffers and images through the Asset Source", async () => {
  const { json: gltf, resources } = await new WebIO().writeJSON(quadAndTriangle(), {
    basename: "panel",
  });
  const files: Record<string, Uint8Array | string> = { "props/panel.gltf": JSON.stringify(gltf) };
  for (const [uri, bytes] of Object.entries(resources)) files[`props/${uri}`] = bytes;
  const result = await run(files, "props/panel.gltf");
  expect(result.reads).toEqual(["props/panel.gltf", "props/panel.bin", "props/baseColor.png"]);
  expect(Object.keys(result.assets)).toContain("texture/0");
});

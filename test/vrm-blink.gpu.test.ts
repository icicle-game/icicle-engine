import { fileURLToPath } from "node:url";
import { Document, Format, WebIO } from "@gltf-transform/core";
import {
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  SceneInstance,
  serveInspection,
  Transform,
  VrmModel,
  vrm,
} from "@icicle-engine/core";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import { camera3d, ForwardPlus, RenderPlugins, ToonPlugin } from "@icicle-engine/render";
import { expect, test } from "vitest";

/** A quad facing +Z from (x0, y0) to (x1, y1) at depth z, as glTF positions and triangle indices. */
const quad = (x0: number, y0: number, x1: number, y1: number, z: number) => ({
  positions: [x0, y0, z, x1, y0, z, x1, y1, z, x0, y1, z],
  indices: [0, 1, 2, 0, 2, 3],
});

/**
 * A VRM 1.0 face: a skin-colored quad with two dark eyes in front of it. Its one Morph Target,
 * bound by the `blink` Expression, lowers each eye's top edge to leave a slit.
 */
async function faceVrm(): Promise<Uint8Array> {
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
      expressions: {
        preset: { blink: { morphTargetBinds: [{ node: 0, index: 0, weight: 1 }] } },
      },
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

test("a VRM's blink Expression closes its eyes on screen, through the Morph Target it binds", async () => {
  const files = { "face.vrm": await faceVrm() };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const images = new Map<string, RgbaImage>();
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, ToonPlugin, ImportersPlugin, Files],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async (path, image) => void images.set(path, image),
    },
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const { world, assets } = app;
  const face = world.spawn(
    [SceneInstance, { scene: assets.load("icicle.scene:face.vrm#scene") }],
    [VrmModel, { vrm: assets.load("icicle.vrm:face.vrm#vrm") }],
  );
  world.spawn(...camera3d({ clearColor: [0.42, 0.6, 0.85, 1] }), [
    Transform,
    { translation: [0, 0, 1.4] },
  ]);
  (world.resource(ForwardPlus) as ForwardPlus).lighting = {
    sunDirection: [0.3, 0.5, 1],
    sunColor: [1, 1, 1],
    sky: [0.35, 0.38, 0.45],
    ground: [0.12, 0.1, 0.08],
  };
  const client = createInspectionClient(serveInspection(app));
  const shot = async (blink: number) => {
    vrm.setExpression(world, face, "blink", blink);
    for (let i = 0; i < 3; i++) {
      await assets.settled();
      app.step(1 / 60);
    }
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };
  const golden = fileURLToPath(new URL("golden/vrm-blink.png", import.meta.url));

  const closed = await shot(1);
  expect((await expectGolden(closed, golden)).status).toMatch(/^(match|updated)$/);
  const open = await shot(0);
  expect(compareImages(open, closed).match).toBe(false);
  expect(compareImages(await shot(1), closed, { threshold: 0, ratio: 0 }).match).toBe(true);
  await app.dispose();
});

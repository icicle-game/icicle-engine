import { fileURLToPath } from "node:url";
import {
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  vec3f,
  worldHash,
} from "@icicle-engine/core";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  type BakedMesh,
  camera3d,
  defineShadingModel,
  encodeBakedMesh,
  encodeBakedTexture,
  MeshRenderer,
  RenderPlugins,
  ShadingModelKind,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { square } from "../packages/render/src/test/forward-plus-scene.ts";

const json = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
const red = [255, 0, 0, 255];
const blue = [0, 0, 255, 255];
/** A 2×2 Baked Texture of one `color`. */
const solid = (color: number[]) =>
  encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [2, 2],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 2,
    height: 2,
    levels: [new Uint8Array([color, color, color, color].flat())],
  });
const files: Record<string, Uint8Array> = {
  "orange.mesh": encodeBakedMesh({
    ...square,
    sections: [
      { material: "icicle.material:orange.material.json", firstCluster: 0, clusterCount: 1 },
    ],
  } satisfies BakedMesh),
  "orange.material.json": json({
    shadingModel: "icicle.pbr@1",
    params: { baseColorFactor: [1, 0.4, 0, 1] },
  }),
  "teal.material.json": json({
    shadingModel: "icicle.pbr@1",
    params: { baseColorFactor: [0.1, 0.6, 0.6, 1] },
  }),
  "painted.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorTexture: "icicle.texture:paint.texture" },
  }),
  "paint.texture": solid(red),
  // The orange square lying flat as a 4 m teal floor, and standing upright as a 2 m board 1 m above it.
  "board.scene.json": json({
    format: "icicle.scene@1",
    components: { "icicle.ChildOf": 1, "icicle.MeshRenderer": 1, "icicle.Transform": 1 },
    entities: [
      {
        id: "Floor",
        components: {
          "icicle.MeshRenderer": {
            mesh: "icicle.mesh:orange.mesh",
            material: "icicle.material:teal.material.json",
          },
          "icicle.Transform": { rotation: [-Math.SQRT1_2, 0, 0, Math.SQRT1_2], scale: [2, 2, 2] },
        },
      },
      {
        id: "Board",
        components: {
          "icicle.ChildOf": { parent: "Floor" },
          "icicle.MeshRenderer": { mesh: "icicle.mesh:orange.mesh" },
          "icicle.Transform": {
            translation: [0, 0, 1],
            rotation: [Math.SQRT1_2, 0, 0, Math.SQRT1_2],
            scale: [0.5, 0.5, 0.5],
          },
        },
      },
    ],
  }),
  "empty.scene.json": json({
    format: "icicle.scene@1",
    components: { "icicle.Transform": 1 },
    entities: [{ id: "Marker", components: { "icicle.Transform": {} } }],
  }),
  "ramp.material.json": json({ shadingModel: "acme.ramp@1", params: { ink: [1, 0.5, 0] } }),
  // 4×2, its left half red and its right half blue.
  "halves.texture": encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [4, 2],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 4,
    height: 2,
    levels: [new Uint8Array([red, red, blue, blue, red, red, blue, blue].flat())],
  }),
};

/** Inks the Sprite's texel times its tint, fading from transparent on the left; only 2D draws it. */
const ramp = defineShadingModel({
  id: "acme.ramp",
  version: 1,
  shader: {
    library: {
      name: "acme",
      edition: "2026_pre",
      modules: {
        "./ramp.wesl": /* wgsl */ `
import acme_ramp_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec4f }
fn surface(p: Params, i: SurfaceInput) -> Surface {
  return Surface(vec4f(p.ink * i.color.rgb, i.color.a * i.uv0.x));
}
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return s.color; }
`,
      },
    },
    module: "acme::ramp",
  },
  schema: { ink: vec3f },
  participates: (pass) => pass === "icicle.transparent2d",
});

/** An App whose World draws the orange square in front of a window Camera, with every file loaded. */
async function start() {
  const written = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      written.set(path, image);
    },
  };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) =>
      void app
        .add(AssetSourceKind, memoryAssetSource("acme.files", files))
        .add(ShadingModelKind, ramp),
  });
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, Files],
    host,
    configure: { "icicle.render": { width: 64, height: 64 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { world, assets } = app;
  world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  world.spawn([MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }], [Transform, {}]);
  for (const ref of [
    "icicle.material:teal.material.json",
    "icicle.texture:halves.texture",
    "icicle.scene:board.scene.json",
    "icicle.material:ramp.material.json",
  ]) {
    assets.load(ref);
  }
  for (let i = 0; i < 2; i++) {
    await assets.settled();
    app.step(1 / 60);
  }
  await client.call("render.ready");
  app.step(1 / 60);
  return { app, client, written };
}

const golden = (name: string) => fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));

test("render.thumbnail draws a Mesh and a Material in a scene of their own, leaving the World, its hash and its frame as they were", async () => {
  const { app, client, written } = await start();
  const hash = worldHash(app.world).hash;
  const frame = (await client.call("render.screenshot", {})).pixelHash;

  const mesh = await client.call("render.thumbnail", { ref: "icicle.mesh:orange.mesh", size: 64 });
  expect(mesh).toMatchObject({ width: 64, height: 64 });
  const meshImage = written.get(mesh.path) as RgbaImage;
  expect((await expectGolden(meshImage, golden("thumbnail-mesh"))).status).toMatch(
    /^(match|updated)$/,
  );
  const material = await client.call("render.thumbnail", {
    ref: "icicle.material:teal.material.json",
    size: 64,
  });
  const materialImage = written.get(material.path) as RgbaImage;
  expect((await expectGolden(materialImage, golden("thumbnail-material"))).status).toMatch(
    /^(match|updated)$/,
  );

  expect(worldHash(app.world).hash).toBe(hash);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  // Nor does the next frame the World renders show any of it.
  app.step(1 / 60);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  await app.dispose();
});

test("render.thumbnail draws a whole Scene, each MeshRenderer where its hierarchy puts it, leaving the World, its hash and its frame as they were", async () => {
  const { app, client, written } = await start();
  const hash = worldHash(app.world).hash;
  const frame = (await client.call("render.screenshot", {})).pixelHash;

  const scene = await client.call("render.thumbnail", {
    ref: "icicle.scene:board.scene.json",
    size: 64,
  });
  const image = written.get(scene.path) as RgbaImage;
  expect((await expectGolden(image, golden("thumbnail-scene"))).status).toMatch(
    /^(match|updated)$/,
  );

  expect(worldHash(app.world).hash).toBe(hash);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  app.step(1 / 60);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  await app.dispose();
});

test("a Scene with no MeshRenderer to draw has an empty Thumbnail", async () => {
  const { app, client, written } = await start();
  app.assets.load("icicle.scene:empty.scene.json");
  await app.assets.settled();
  app.step(1 / 60);
  const { path } = await client.call("render.thumbnail", {
    ref: "icicle.scene:empty.scene.json",
    size: 2,
  });
  expect(written.get(path)).toEqual({ width: 2, height: 2, data: new Uint8Array(16) });
  await app.dispose();
});

test("a Material only the 2D Render Path draws is drawn on a white Sprite filling its Thumbnail, leaving the World, its hash and its frame as they were", async () => {
  const { app, client, written } = await start();
  const hash = worldHash(app.world).hash;
  const frame = (await client.call("render.screenshot", {})).pixelHash;

  const material = await client.call("render.thumbnail", {
    ref: "icicle.material:ramp.material.json",
    size: 64,
  });
  const image = written.get(material.path) as RgbaImage;
  expect((await expectGolden(image, golden("thumbnail-material-2d"))).status).toMatch(
    /^(match|updated)$/,
  );

  expect(worldHash(app.world).hash).toBe(hash);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  app.step(1 / 60);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  await app.dispose();
});

test("a resident Texture's Thumbnail is read from its source, since residency dropped its pixels", async () => {
  const { app, client, written } = await start();
  const { path } = await client.call("render.thumbnail", {
    ref: "icicle.texture:halves.texture",
    size: 2,
  });
  expect(written.get(path)).toEqual({
    width: 2,
    height: 1,
    data: new Uint8Array([...red, ...blue]),
  });
  await app.dispose();
});

test("Thumbnails asked for at once are each drawn as if alone", async () => {
  const { app, client, written } = await start();
  const [mesh, material] = await Promise.all([
    client.call("render.thumbnail", { ref: "icicle.mesh:orange.mesh", size: 64 }),
    client.call("render.thumbnail", { ref: "icicle.material:teal.material.json", size: 64 }),
  ]);
  const meshImage = written.get(mesh.path) as RgbaImage;
  expect((await expectGolden(meshImage, golden("thumbnail-mesh"))).status).toBe("match");
  const materialImage = written.get(material.path) as RgbaImage;
  expect((await expectGolden(materialImage, golden("thumbnail-material"))).status).toBe("match");
  await app.dispose();
});

test("a Material's Thumbnail shows its Texture anew once a reload of the Texture takes effect", async () => {
  const { app, client } = await start();
  const ref = "icicle.material:painted.material.json";
  app.assets.load(ref);
  const step = async () => {
    await app.assets.settled();
    app.step(1 / 60);
  };
  await step();
  await step();
  const before = await client.call("render.thumbnail", { ref, size: 16 });

  await (app.world.resource(AssetsResource) as AssetStore).write("paint.texture", solid(blue));
  app.assets.reload("icicle.texture:paint.texture");
  await app.assets.settled();
  // Until the reload takes effect, the Thumbnail shows the old Texture, and is not kept.
  const meanwhile = await client.call("render.thumbnail", { ref, size: 16 });
  expect(meanwhile.pixelHash).toBe(before.pixelHash);
  await step();
  const after = await client.call("render.thumbnail", { ref, size: 16 });
  expect(after).not.toHaveProperty("cached");
  expect(after.generation).toBe(before.generation);
  expect(after.pixelHash).not.toBe(before.pixelHash);
  await app.dispose();
});

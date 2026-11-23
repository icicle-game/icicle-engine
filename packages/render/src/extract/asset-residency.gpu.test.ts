import {
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  createApp,
  definePlugin,
  type Host,
  type JsonObject,
  memoryAssetSource,
  type PluginRef,
  ResourceKind,
  resource,
  SystemKind,
  system,
  Transform,
  Update,
  u32,
  vec3f,
  world,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { param, texture } from "../materials/material-schema.ts";
import { MaterialTable } from "../materials/material-table.ts";
import { defineShadingModel, ShadingModelKind } from "../materials/shading-model.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { readInstances } from "../test/decode.ts";
import { sampleAll } from "../test/sample-textures.ts";
import { encodeBakedTexture } from "../textures/baked-texture.ts";
import type { TextureTableEntry } from "../textures/texture-table.ts";
import {
  AssetResidency,
  AssetResidencyKind,
  AssetResidencyPlugin,
  createAssetResidency,
  meshExtractTarget,
} from "./asset-residency.ts";
import { ForwardPlus } from "./forward-plus-plugin.ts";
import {
  MeshExtract,
  type MeshExtractTarget,
  MeshRenderer,
  MeshRendererPlugin,
} from "./mesh-renderer.ts";
import { Path2d } from "./path-2d-plugin.ts";
import { Renderer } from "./render-plugin.ts";
import { RenderPlugins } from "./render-plugins.ts";
import { SpritePool } from "./sprites.ts";

const host: Host = {
  sharedMemory: false,
  threads: false,
  canBlock: false,
  coreBudget: 1,
  gpu: navigator.gpu,
};

/** A Shading Model with no shader, taking part in the Material Passes `participates` allows. */
const model = (id: string, participates?: (pass: string) => boolean) =>
  defineShadingModel({
    id,
    version: 1,
    shader: {
      library: { name: id.replace(".", "_"), edition: "2026_pre", modules: {} },
      module: "x",
    },
    schema: { color: param(vec3f, { max: 1 }), albedo: texture },
    ...(participates && { participates }),
  });

const flat = model("acme.flat");

/** Three Sections, each one triangle, whose default Materials are red, blue and red. */
const crate: BakedMesh = {
  bounds: new Float32Array([0, 0, 0, 2, 4, 4]),
  sections: ["red", "blue", "red"].map((name, i) => ({
    material: `icicle.material:${name}.material.json`,
    firstCluster: i,
    clusterCount: 1,
  })),
  clusters: new Uint32Array([0, 0, 3, 1, 0, 0, 3, 1, 0, 0, 3, 1]),
  clusterBounds: new Float32Array(24),
  clusterVertices: new Uint32Array([0, 1, 2]),
  clusterTriangles: new Uint8Array([0, 1, 2]),
  positions: new Float32Array(9),
  normals: new Float32Array(21),
  attributes: new Uint32Array(9),
};

const files: Record<string, string | Uint8Array> = {
  "crate.mesh": encodeBakedMesh(crate),
  "rust.tex": encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [1, 1],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 1,
    height: 1,
    levels: [new Uint8Array([200, 90, 40, 255])],
  }),
  "red.material.json": JSON.stringify({
    shadingModel: "acme.flat@1",
    params: { color: [1, 0, 0], albedo: "icicle.texture:rust.tex" },
  }),
  "blue.material.json": JSON.stringify({
    shadingModel: "acme.flat@1",
    params: { color: [0, 0, 1], albedo: "icicle.texture:gone.png" },
  }),
};

/**
 * Starts an App on a GPU Host with `plugins` and a Plugin that serves `files` and adds `models`,
 * with the Residency Budgets `budgets`.
 */
async function start(plugins: readonly PluginRef[], models = [flat], budgets: JsonObject = {}) {
  const acme = definePlugin({
    name: "acme.files",
    build(app) {
      for (const m of models) app.add(ShadingModelKind, m);
      app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
    },
  });
  const app = createApp({
    plugins: [...plugins, acme],
    host,
    configure: {
      "icicle.render": { width: 8, height: 8 },
      "icicle.assetResidency": { budgets },
    },
  });
  await app.start();
  return app;
}

test("a Mesh's Entities are drawn once it is resident, a Section to a slot, in consecutive slots", async () => {
  const instances = new InstancePool();
  const Meshes = definePlugin({
    name: "acme.meshes",
    requires: [AssetResidencyPlugin, MeshRendererPlugin],
    build(app) {
      app.order(SystemKind, "icicle.meshRenderer.extract", { after: ["icicle.assetResidency"] });
    },
    start({ world }) {
      const residency = world.resource(AssetResidency) as AssetResidency;
      const renderer = world.resource(Renderer) as Renderer;
      const { textures } = renderer;
      const table = new MaterialTable({ models: [flat], passes: [{ id: "acme.pass" }], textures });
      world.insertResource(
        MeshExtract,
        meshExtractTarget(renderer.session, residency, table, instances),
      );
    },
  });
  const app = await start([Meshes]);
  const { world } = app;
  const { session } = world.resource(Renderer) as Renderer;

  const mesh = app.assets.load("icicle.mesh:crate.mesh");
  const blue = app.assets.load("icicle.material:blue.material.json");
  const a = world.spawn([MeshRenderer, { mesh }], [Transform, {}]);
  const b = world.spawn([MeshRenderer, { mesh, material: blue }], [Transform, {}]);
  app.step(0);
  expect(instances.slotsOf(a)).toBeUndefined();

  await app.assets.settled();
  app.step(0);
  expect(instances.slotsOf(a)).toEqual({ first: 0, count: 3 });
  expect(instances.slotsOf(b)).toEqual({ first: 3, count: 3 });
  const records = await readInstances(session, instances.upload(session), 6);

  // Materials take Material Table slots in load order: blue 0, red 1. Material 0 means each Section's own.
  expect(records.map((r) => r.material)).toEqual([1, 0, 1, 0, 0, 0]);
  expect(records.map((r) => r.firstCluster)).toEqual([0, 1, 2, 0, 1, 2]);
  // A texture that fails leaves its Material in effect.
  expect(app.assets.info(app.assets.load("icicle.texture:gone.png")).state).toBe("failed");
  // Uploading drops the CPU copy: the Asset's data is now where it lives on the GPU.
  expect(app.assets.get(mesh)).toMatchObject({ vertexBase: 0 });
  expect(app.assets.get(mesh)).not.toHaveProperty("positions");
  expect(app.assets.get(app.assets.load("icicle.texture:rust.tex"))).toMatchObject({
    group: 8,
    sampler: "nearest-clamp",
  });
  await app.dispose();
});

test("the Steps after resident Assets are released still run", async () => {
  const app = await start([AssetResidencyPlugin]);
  const refs = [
    "icicle.mesh:crate.mesh",
    "icicle.material:red.material.json",
    "icicle.texture:rust.tex",
  ];
  const handles = refs.map((ref) => app.assets.load(ref));
  await app.assets.settled();
  app.step(0);
  const states = () => handles.map((h) => app.assets.info(h).state);
  expect(states()).toEqual(["ready", "ready", "ready"]);

  for (const ref of refs) app.assets.release(ref);
  app.step(0);
  app.step(0);
  expect(states()).toEqual(["released", "released", "released"]);
  await app.dispose();
});

test("a Texture loaded after a whole-page one of its Size Tier is released takes the freed page, and the group does not grow", async () => {
  const page = (color: readonly number[]) =>
    encodeBakedTexture({
      colorSpace: "srgb",
      usage: "wrap",
      sampler: "linear-repeat",
      sourceSize: [256, 256],
      pixelsPerUnit: 100,
      anchor: [0.5, 0.5],
      width: 256,
      height: 256,
      levels: Array.from({ length: 9 }, (_, i) =>
        new Uint8Array(4 * (256 >> i) ** 2).map((_, j) => color[j % 4] as number),
      ),
    });
  files["grass.tex"] = page([40, 160, 40, 255]);
  files["sand.tex"] = page([220, 200, 120, 255]);
  const app = await start([AssetResidencyPlugin]);
  const { pages } = app.world.resource(Renderer) as Renderer;
  const grass = app.assets.load("icicle.texture:grass.tex");
  await app.assets.settled();
  app.step(0);
  const placed = app.assets.get(grass) as TextureTableEntry;
  const group = pages.groups[placed.group] as GPUTexture;

  app.assets.release("icicle.texture:grass.tex");
  const sand = app.assets.load("icicle.texture:sand.tex");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(sand)).toMatchObject({ group: placed.group, layer: placed.layer });
  expect(pages.groups[placed.group]).toBe(group);
  expect(group.depthOrArrayLayers).toBe(1);
  await app.dispose();
});

const red = [255, 0, 0, 255];
const green = [0, 255, 0, 255];
const blue = [0, 0, 255, 255];

/** A whole-page sRGB Texture whose mip levels are each one color: level 0 red, level 1 green, the rest blue. */
function levelColored(size: number): Uint8Array {
  return encodeBakedTexture({
    colorSpace: "srgb",
    usage: "wrap",
    sampler: "linear-clamp",
    sourceSize: [size, size],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: size,
    height: size,
    levels: Array.from({ length: Math.log2(size) + 1 }, (_, i) => {
      const pixel = new Uint8Array([red, green][i] ?? blue);
      // One u32 per pixel, in the platform's byte order like the pixel's own bytes.
      const level = new Uint32Array((size >> i) ** 2).fill(
        new Uint32Array(pixel.buffer)[0] as number,
      );
      return new Uint8Array(level.buffer);
    }),
  });
}

test("a whole-page Texture its Size Tier's Residency Budget has no room for is resident one Size Tier down, sampling as its first mip level", async () => {
  files["near.tex"] = levelColored(2048);
  files["far.tex"] = levelColored(2048);
  // One 2048 page with every mip level: 4 × (2048² + 1024² + … + 1²) bytes.
  const onePage = 22369620;
  const app = await start([AssetResidencyPlugin], [flat], {
    "wrap/rgba8unorm-srgb/2048": onePage,
  });
  const { session, pages, textures } = app.world.resource(Renderer) as Renderer;
  const { cursor } = app.log.read();
  const near = app.assets.load("icicle.texture:near.tex");
  const far = app.assets.load("icicle.texture:far.tex");
  await app.assets.settled();
  app.step(0);

  const at = (ref: string) => [textures.handleOf(ref), 0.5, 0.5] as const;
  expect(
    await sampleAll(
      session,
      pages,
      textures,
      [at("icicle.texture:near.tex"), at("icicle.texture:far.tex")],
      1,
    ),
  ).toEqual([red, green]);
  // Groups by index: 256, 512, 1024 and 2048 in sRGB then linear, then the atlas.
  expect(app.assets.get(near)).toMatchObject({ group: 6, layer: 0 });
  expect(app.assets.get(far)).toMatchObject({ group: 4, layer: 0 });
  expect(pages.groups[6]?.depthOrArrayLayers).toBe(1);
  expect([app.assets.info(near).state, app.assets.info(far).state]).toEqual(["ready", "ready"]);
  const warnings = app.log.read({ since: cursor, level: "warn" }).records;
  const reason = `Texture Page Group wrap/rgba8unorm-srgb/2048 needs ${2 * onePage} bytes, more than its Residency Budget of ${onePage}.`;
  expect(warnings.map((r) => [r.source, r.msg, r.data])).toEqual([
    [
      "icicle.assetResidency",
      `icicle.texture:far.tex is resident at 1024×1024 instead of 2048×2048: ${reason}`,
      { ref: "icicle.texture:far.tex", size: 1024, from: 2048, reason },
    ],
  ]);
  await app.dispose();
});

/** One triangle among 5000 vertices: more than the Geometry Pool starts with room for. */
const big: BakedMesh = {
  ...crate,
  sections: [{ material: "icicle.material:red.material.json", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 3, 1]),
  clusterBounds: new Float32Array(8),
  positions: new Float32Array(3 * 5000),
  normals: new Float32Array(7 * 5000),
  attributes: new Uint32Array(3 * 5000),
};

/** How many requested Assets are ready, written into the World each Step. */
const Ready = resource("acme.Ready", 1, { count: u32 });
const countReady = system("acme.countReady", { world: world() }, ({ world }) => {
  const assets = world.resource(AssetsResource) as AssetStore;
  const count = assets.refs().filter((_, i) => assets.info(i + 1).state === "ready").length;
  world.insertResource(Ready, { count });
});
const CountReady = definePlugin({
  name: "acme.countReady",
  build: (app) => void app.add(ResourceKind, Ready).addSystems(Update, [countReady]),
});

test("an Asset its Residency Budget has no room for is not resident: its Texture samples as magenta, its Mesh draws nothing, and the Asset and World are as without budgets", async () => {
  files["small.tex"] = levelColored(256);
  files["big.mesh"] = encodeBakedMesh(big);
  const run = async (budgets: JsonObject) => {
    const app = await start([AssetResidencyPlugin, CountReady], [flat], budgets);
    const { cursor } = app.log.read();
    const handles = ["icicle.texture:small.tex", "icicle.mesh:big.mesh"].map((ref) =>
      app.assets.load(ref),
    );
    await app.assets.settled();
    app.step(0);
    app.step(0);
    const warnings = app.log.read({ since: cursor, level: "warn" }).records;
    return { app, handles, warnings };
  };
  const tight = await run({ "wrap/rgba8unorm-srgb/256": 0, geometry: 300000 });
  const { app, handles } = tight;
  const { session, pages, textures } = app.world.resource(Renderer) as Renderer;
  const [texture, mesh] = handles as [number, number];

  expect(
    await sampleAll(
      session,
      pages,
      textures,
      [[textures.handleOf("icicle.texture:small.tex"), 0.5, 0.5]],
      1,
    ),
  ).toEqual([[255, 0, 255, 255]]);
  expect((app.world.resource(AssetResidency) as AssetResidency).mesh(mesh)).toBeUndefined();
  expect([app.assets.info(texture).state, app.assets.info(mesh).state]).toEqual(["ready", "ready"]);
  const reasons = [
    // One 256 page with every mip level.
    "Texture Page Group wrap/rgba8unorm-srgb/256 needs 349524 bytes, more than its Residency Budget of 0.",
    // Room for exactly the 5000 vertices, past what the pool started with.
    "The Geometry Pool needs 325088 bytes, more than its Residency Budget of 300000.",
  ];
  expect(tight.warnings.map((r) => [r.source, r.msg, r.data])).toEqual(
    ["icicle.texture:small.tex", "icicle.mesh:big.mesh"].map((ref, i) => [
      "icicle.assetResidency",
      `${ref} is not resident: ${reasons[i]}`,
      { ref, reason: reasons[i] },
    ]),
  );

  const loose = await run({});
  expect((loose.app.world.resource(AssetResidency) as AssetResidency).mesh(mesh)).toBeDefined();
  expect(loose.warnings).toEqual([]);
  expect(worldHash(app.world).hash).toBe(worldHash(loose.app.world).hash);
  await app.dispose();
  await loose.app.dispose();
});

test("a Material Asset is written into the forward+ and 2D Material Tables whose Material Passes its Shading Model takes part in", async () => {
  const models = [
    model("acme.both"),
    model("acme.solid", (pass) => pass !== "icicle.transparent2d"),
    model("acme.decal", (pass) => pass === "icicle.transparent2d"),
  ];
  for (const m of models) {
    files[`${m.id}.material.json`] = JSON.stringify({ shadingModel: `${m.id}@1` });
  }
  const app = await start([RenderPlugins], [flat, ...models]);
  const crate = app.assets.load("icicle.mesh:crate.mesh");
  const handles = models.map((m) => app.assets.load(`icicle.material:${m.id}.material.json`));
  await app.assets.settled();
  app.step(0);

  const meshes = app.world.resource(MeshExtract) as MeshExtractTarget;
  const sprites = app.world.resource(SpritePool) as SpritePool;
  const noSlot = 0xffffffff;
  // Whether a MeshRenderer and a Sprite with the Material resolve to a slot in their Path's table.
  expect(
    handles.map((h) => [
      meshes.resolve(crate, h) !== undefined,
      sprites.materialSlot(h) !== noSlot,
    ]),
  ).toEqual([
    [true, true],
    [true, false],
    [false, true],
  ]);

  // A table fed later, such as another Render Path's, gets the resident Materials that take part in its pass.
  const residency = app.world.resource(AssetResidency) as AssetResidency;
  const { textures } = app.world.resource(Renderer) as Renderer;
  const late = residency.addMaterialTable(
    new MaterialTable({ models, passes: [{ id: "acme.late" }], textures }),
  );
  expect(handles.map((h) => late(h) !== undefined)).toEqual([true, true, false]);
  await app.dispose();
});

test("a third-party Plugin replaces the asset residency that forward+ and 2D both draw from", async () => {
  const fed: MaterialTable[] = [];
  let applied = 0;
  const Acme = definePlugin({
    name: "acme",
    requires: [RenderPlugins],
    build(app) {
      app.replace(AssetResidencyKind, "icicle.assetResidency", {
        id: "acme.residency",
        create({ session, world }) {
          const { pages, textures } = world.resource(Renderer) as Renderer;
          const assets = world.resource(AssetsResource) as AssetStore;
          const engine = createAssetResidency({ session, assets, pages, textures });
          return {
            geometry: engine.geometry,
            mesh: (mesh) => engine.mesh(mesh),
            textureHandle: (texture) => engine.textureHandle(texture),
            addMaterialTable(table) {
              fed.push(table);
              return engine.addMaterialTable(table);
            },
            apply(events) {
              applied += events.length;
              engine.apply(events);
            },
          };
        },
      });
    },
  });
  const app = await start([Acme]);
  app.assets.load("icicle.material:red.material.json");
  await app.assets.settled();
  app.step(0);

  const forwardPlus = app.world.resource(ForwardPlus) as ForwardPlus;
  const path2d = app.world.resource(Path2d) as Path2d;
  expect(fed).toEqual([forwardPlus.materials, path2d.materials]);
  // The red Material and its texture.
  expect(applied).toBe(2);
  expect(forwardPlus.materials.drawBuckets).toContain("icicle.opaque/acme.flat/opaque");
  await app.dispose();
});

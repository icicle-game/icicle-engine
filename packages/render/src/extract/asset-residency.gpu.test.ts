import {
  type AssetStore,
  AssetsResource,
  createApp,
  createInspectionClient,
  definePlugin,
  defineResource,
  defineSystem,
  type Host,
  InspectionPlugin,
  type JsonObject,
  memoryAssetSource,
  type Optional,
  order,
  type PluginRef,
  replace,
  SystemKind,
  serveInspection,
  Transform,
  tomlText,
  Update,
  u32,
  vec3f,
  world,
  worldHash,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { readMaterial } from "../materials/material.ts";
import { param, texture } from "../materials/material-schema.ts";
import { MaterialTable } from "../materials/material-table.ts";
import { defineShadingModel } from "../materials/shading-model.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { readInstances, readWords } from "../test/decode.ts";
import { sampleAll } from "../test/sample-textures.ts";
import { encodeBakedTexture } from "../textures/baked-texture.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable, type TextureTableEntry } from "../textures/texture-table.ts";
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
import { RenderPlugins } from "./render-plugins.ts";
import { Renderer } from "./renderer.ts";
import { Sprite, SpritePool } from "./sprites.ts";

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
    material: `icicle.material:${name}.material.toml`,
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
  "red.material.toml": tomlText({
    shadingModel: "acme.flat@1",
    params: { color: [1, 0, 0], albedo: "icicle.texture:rust.tex" },
  }),
  "blue.material.toml": tomlText({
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
    register: [...models, memoryAssetSource("acme.files", files)],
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
    register: [
      order(SystemKind, "icicle.meshRenderer.extract", { after: ["icicle.assetResidency"] }),
    ],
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
  const blue = app.assets.load("icicle.material:blue.material.toml");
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
    "icicle.material:red.material.toml",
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
  const one = { used: 1, capacity: 1 };
  // One 1024 page with every mip level: 4 × (1024² + 512² + … + 1²) bytes.
  const tierDown = 5592404;
  expect([pages.stats()[4], pages.stats()[6]]).toEqual([
    {
      key: "wrap/rgba8unorm-srgb/1024",
      layers: one,
      bytes: { used: tierDown, capacity: tierDown },
    },
    {
      key: "wrap/rgba8unorm-srgb/2048",
      layers: one,
      bytes: { used: onePage, capacity: onePage, budget: onePage },
    },
  ]);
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
  sections: [{ material: "icicle.material:red.material.toml", firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 3, 1]),
  clusterBounds: new Float32Array(8),
  positions: new Float32Array(3 * 5000),
  normals: new Float32Array(7 * 5000),
  attributes: new Uint32Array(3 * 5000),
};

/** How many requested Assets are ready, written into the World each Step. */
const Ready = defineResource("acme.Ready", { count: u32 });
const countReady = defineSystem({
  id: "acme.countReady",
  on: Update,
  params: { world: world() },
  run({ world }) {
    const assets = world.resource(AssetsResource) as AssetStore;
    const count = assets
      .entries()
      .filter(({ handle }) => assets.info(handle).state === "ready").length;
    world.insertResource(Ready, { count });
  },
});
const CountReady = definePlugin({
  name: "acme.countReady",
  register: [Ready, countReady],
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
  const tight = await run({ "wrap/rgba8unorm-srgb/256": 0, geometry: 320000 });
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
  const residency = app.world.resource(AssetResidency) as AssetResidency;
  expect(residency.mesh(mesh)).toBeUndefined();
  // Only the 12-word header is in use, of the 4096 vertices, 256 Clusters and 4096 slots and triangle words it starts with.
  expect(residency.geometry.stats()).toEqual({
    bytes: { used: 48, capacity: 319536, budget: 320000 },
    streams: {
      vertices: { used: 0, capacity: 4096, largestFree: 4096 },
      staticVertices: { used: 0, capacity: 4096, largestFree: 4096 },
      clusters: { used: 0, capacity: 256, largestFree: 256 },
      slots: { used: 0, capacity: 4096, largestFree: 4096 },
      triangleWords: { used: 0, capacity: 4096, largestFree: 4096 },
      deformWords: { used: 0, capacity: 0, largestFree: 0 },
      pages: { used: 0, capacity: 0, largestFree: 0 },
    },
    regions: { count: 0, vertices: 0, bytes: 0 },
  });
  expect(pages.stats()[0]).toEqual({
    key: "wrap/rgba8unorm-srgb/256",
    layers: { used: 0, capacity: 0 },
    bytes: { used: 0, capacity: 0, budget: 0 },
  });
  // The placeholders and the Mesh's Material's texture share one atlas page of 4 × 2048² bytes.
  expect(pages.stats()[8]).toEqual({
    key: "atlas/rgba8unorm-srgb/2048",
    layers: { used: 1, capacity: 1 },
    bytes: { used: 16777216, capacity: 16777216 },
    holeArea: 0,
  });
  expect([app.assets.info(texture).state, app.assets.info(mesh).state]).toEqual(["ready", "ready"]);
  const reasons = [
    // One 256 page with every mip level.
    "Texture Page Group wrap/rgba8unorm-srgb/256 needs 349524 bytes, more than its Residency Budget of 0.",
    // Room for exactly the 5000 vertices, past what the pool started with.
    "The Geometry Pool needs 377392 bytes, more than its Residency Budget of 320000.",
  ];
  expect(tight.warnings.map((r) => [r.source, r.msg, r.data])).toEqual(
    ["icicle.texture:small.tex", "icicle.mesh:big.mesh"].map((ref, i) => [
      "icicle.assetResidency",
      `${ref} is not resident: ${reasons[i]}`,
      { ref, reason: reasons[i] },
    ]),
  );

  const loose = await run({});
  const looseResidency = loose.app.world.resource(AssetResidency) as AssetResidency;
  expect(looseResidency.mesh(mesh)).toBeDefined();
  // The 5000 vertices, one Cluster, 3 slots and 1 triangle word; 8192 vertices once the pool doubles.
  expect(looseResidency.geometry.stats()).toEqual({
    bytes: { used: 320160, capacity: 581680 },
    streams: {
      vertices: { used: 5000, capacity: 8192, largestFree: 3192 },
      staticVertices: { used: 5000, capacity: 8192, largestFree: 3192 },
      clusters: { used: 1, capacity: 256, largestFree: 255 },
      slots: { used: 3, capacity: 4096, largestFree: 4093 },
      triangleWords: { used: 1, capacity: 4096, largestFree: 4095 },
      deformWords: { used: 0, capacity: 0, largestFree: 0 },
      pages: { used: 0, capacity: 0, largestFree: 0 },
    },
    regions: { count: 0, vertices: 0, bytes: 0 },
  });
  expect(loose.warnings).toEqual([]);
  expect(worldHash(app.world).hash).toBe(worldHash(loose.app.world).hash);
  await app.dispose();
  await loose.app.dispose();
});

/** A whole-page linear white Texture of `size` with its first `levels` mip levels. */
const whiteTile = (size: number, levels: number): Uint8Array =>
  encodeBakedTexture({
    colorSpace: "linear",
    usage: "wrap",
    sampler: "nearest-clamp",
    sourceSize: [size, size],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: size,
    height: size,
    levels: Array.from({ length: levels }, (_, i) =>
      new Uint8Array(4 * (size >> i) ** 2).fill(255),
    ),
  });

test("render.residency reports each page group's and stream's use against its budget, and where each Mesh, Texture and Material is resident, down a Size Tier, refused or a placeholder", async () => {
  files["tier.tex"] = whiteTile(512, 2);
  files["tile.tex"] = whiteTile(256, 1);
  files["big.mesh"] = encodeBakedMesh(big);
  // No linear 512 page, one linear 256 page with every mip level, and room for the crate but not the big Mesh.
  const app = await start([InspectionPlugin, AssetResidencyPlugin], [flat], {
    "wrap/rgba8unorm/512": 0,
    "wrap/rgba8unorm/256": 349524,
    geometry: 320000,
  });
  const client = createInspectionClient(serveInspection(app));
  for (const ref of ["tier.tex", "tile.tex"]) app.assets.load(`icicle.texture:${ref}`);
  for (const ref of ["crate.mesh", "big.mesh"]) app.assets.load(`icicle.mesh:${ref}`);
  await app.assets.settled();
  app.step(0);
  await app.assets.settled();
  app.step(0);
  await app.assets.settled();
  app.step(0);

  const empty = { layers: { used: 0, capacity: 0 }, bytes: { used: 0, capacity: 0 } };
  const onePage = { used: 1, capacity: 1 };
  const groups = (linear256: object, holeArea: number) => [
    { key: "wrap/rgba8unorm-srgb/256", ...empty },
    { key: "wrap/rgba8unorm/256", ...linear256 },
    { key: "wrap/rgba8unorm-srgb/512", ...empty },
    {
      key: "wrap/rgba8unorm/512",
      layers: { used: 0, capacity: 0 },
      bytes: { used: 0, capacity: 0, budget: 0 },
    },
    { key: "wrap/rgba8unorm-srgb/1024", ...empty },
    { key: "wrap/rgba8unorm/1024", ...empty },
    { key: "wrap/rgba8unorm-srgb/2048", ...empty },
    { key: "wrap/rgba8unorm/2048", ...empty },
    // The placeholders and the red Material's texture: one page of 4 × 2048² bytes.
    {
      key: "atlas/rgba8unorm-srgb/2048",
      layers: onePage,
      bytes: { used: 16777216, capacity: 16777216 },
      holeArea,
    },
  ];
  // The crate's 3 vertices, 3 Clusters, 3 slots and 1 triangle word, past the 12-word header.
  const geometry = {
    bytes: { used: 544, capacity: 319536, budget: 320000 },
    streams: {
      vertices: { used: 3, capacity: 4096, largestFree: 4093 },
      staticVertices: { used: 3, capacity: 4096, largestFree: 4093 },
      clusters: { used: 3, capacity: 256, largestFree: 253 },
      slots: { used: 3, capacity: 4096, largestFree: 4093 },
      triangleWords: { used: 1, capacity: 4096, largestFree: 4095 },
      deformWords: { used: 0, capacity: 0, largestFree: 0 },
      pages: { used: 0, capacity: 0, largestFree: 0 },
    },
    regions: { count: 0, vertices: 0, bytes: 0 },
  };
  // One 256 page with every mip level: 4 × (256² + 128² + … + 1²) bytes; one 512 page is 1398100.
  const tierUsed = {
    layers: onePage,
    bytes: { used: 349524, capacity: 349524, budget: 349524 },
  };
  expect(await client.call("render.residency", {})).toEqual({
    groups: groups(tierUsed, 0),
    geometry,
    assets: [
      { ref: "icicle.material:blue.material.toml", placement: "resident" },
      { ref: "icicle.material:red.material.toml", placement: "resident" },
      {
        ref: "icicle.mesh:big.mesh",
        placement: "refused",
        reason: "The Geometry Pool needs 377584 bytes, more than its Residency Budget of 320000.",
      },
      { ref: "icicle.mesh:crate.mesh", placement: "resident" },
      // The blue Material's texture failed to load, so it samples as magenta.
      { ref: "icicle.texture:gone.png", placement: "placeholder" },
      {
        ref: "icicle.texture:rust.tex",
        placement: "resident",
        group: "atlas/rgba8unorm-srgb/2048",
        layer: 0,
      },
      {
        ref: "icicle.texture:tier.tex",
        placement: "downgraded",
        group: "wrap/rgba8unorm/256",
        layer: 0,
        size: 256,
        from: 512,
        reason:
          "Texture Page Group wrap/rgba8unorm/512 needs 1398100 bytes, more than its Residency Budget of 0.",
      },
      {
        ref: "icicle.texture:tile.tex",
        placement: "refused",
        reason:
          "Texture Page Group wrap/rgba8unorm/256 needs 699048 bytes, more than its Residency Budget of 349524.",
      },
    ],
  });

  app.assets.release("icicle.texture:tier.tex");
  app.assets.release("icicle.texture:rust.tex");
  app.step(0);
  // The 1-pixel image with its 1-pixel border left a 3×3 hole in the atlas.
  const tierFree = { ...tierUsed, bytes: { ...tierUsed.bytes, used: 0 } };
  expect(await client.call("render.residency", { ref: "icicle.texture:tier.tex" })).toEqual({
    groups: groups({ ...tierFree, layers: { used: 0, capacity: 1 } }, 9),
    geometry,
    assets: [{ ref: "icicle.texture:tier.tex", placement: "placeholder" }],
  });
  await expect(
    client.call("render.residency", { ref: "icicle.texture:tiel.tex" }),
  ).rejects.toMatchObject({
    kind: "icicle.unknown_name",
    path: "ref",
    candidates: ["icicle.texture:tier.tex", "icicle.texture:tile.tex", "icicle.texture:rust.tex"],
  });
  await app.dispose();
});

test("a Texture past the device's layer limit is not resident and samples as magenta, rather than throwing out of the Step", async () => {
  let pages: Optional<TexturePages>;
  let textures: Optional<TextureTable>;
  // Pages of one 4×4 Size Tier, which the device's layer limit fills cheaply, and an atlas for the placeholders.
  const Small = definePlugin({
    name: "acme.small",
    requires: [AssetResidencyPlugin],
    register: [
      replace(AssetResidencyKind, "icicle.assetResidency", {
        id: "acme.small",
        create({ session, world }) {
          pages = new TexturePages(session, {
            groups: [
              { format: "rgba8unorm", size: 4, layers: 1 },
              { format: "rgba8unorm-srgb", size: 8, layers: 1, usage: "atlas" },
            ],
            renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
            bindGroup: 0,
          });
          textures = new TextureTable(pages.white);
          const assets = world.resource(AssetsResource) as AssetStore;
          return createAssetResidency({ session, assets, pages, textures });
        },
      }),
    ],
  });
  const tile = encodeBakedTexture({
    colorSpace: "linear",
    usage: "wrap",
    sampler: "nearest-clamp",
    sourceSize: [4, 4],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 4,
    height: 4,
    levels: [new Uint8Array(64).fill(255)],
  });
  // The App's device has the same limits as any other on this GPU.
  const probe = await createGpuSession(navigator.gpu);
  const max = probe.device.limits.maxTextureArrayLayers;
  probe.device.destroy();
  const refs = Array.from({ length: max + 1 }, (_, i) => `icicle.texture:tile${i}.tex`);
  for (const ref of refs) files[ref.slice("icicle.texture:".length)] = tile;
  const app = await start([Small]);
  const { session } = app.world.resource(Renderer) as Renderer;
  expect(session.device.limits.maxTextureArrayLayers).toBe(max);
  const { cursor } = app.log.read();
  for (const ref of refs) app.assets.load(ref);
  await app.assets.settled();
  app.step(0);

  const last = refs[max] as string;
  const reason = `Texture Page Group 0 is full: it has ${max} layers, the most the device allows.`;
  expect(
    app.log.read({ since: cursor, level: "warn" }).records.map((r) => [r.msg, r.data]),
  ).toEqual([[`${last} is not resident: ${reason}`, { ref: last, reason }]]);
  const t = textures as TextureTable;
  expect(
    await sampleAll(session, pages as TexturePages, t, [
      [t.handleOf(refs[0] as string), 0.5, 0.5],
      [t.handleOf(last), 0.5, 0.5],
    ]),
  ).toEqual([
    [255, 255, 255, 255],
    [255, 0, 255, 255],
  ]);
  await app.dispose();
});

test("placing a Mesh does not undo a Release of its Material asked for in the same Step", async () => {
  const red = "icicle.material:red.material.toml";
  const release = defineSystem({
    id: "acme.release",
    on: Update,
    params: { world: world() },
    run: ({ world }) => world.resource(AssetsResource)?.release(red),
  });
  const Release = definePlugin({ name: "acme.release", register: [release] });
  const app = await start([AssetResidencyPlugin, Release]);
  app.assets.load("icicle.mesh:crate.mesh");
  await app.assets.settled();
  app.step(0);
  app.step(0);
  const assets = app.world.resource(AssetsResource) as AssetStore;
  expect(assets.info(assets.lookup(red) as number).state).toBe("released");
  await app.dispose();
});

test("a Mesh that lists no loads is drawn once its Materials are there, never requested or created after it", async () => {
  const app = await start([RenderPlugins]);
  const bare = (material: string): BakedMesh => ({
    ...crate,
    sections: [{ material, firstCluster: 0, clusterCount: 1 }],
  });
  const spawn = (name: string, material: string) => {
    const mesh = app.assets.create(`icicle.mesh:#${name}`, bare(material));
    return app.world.spawn([MeshRenderer, { mesh }], [Transform, {}]);
  };
  const requested = spawn("file", "icicle.material:red.material.toml");
  const created = spawn("anonymous", "icicle.material:#late");
  const drawn = () => {
    const { instances } = app.world.resource(MeshExtract) as MeshExtractTarget;
    return [requested, created].map((e) => instances.slotsOf(e) !== undefined);
  };
  app.step(0);
  await app.assets.settled();
  app.step(0);
  expect(drawn()).toEqual([true, false]);

  const late = readMaterial({ shadingModel: "acme.flat@1" }, [flat]);
  app.assets.create("icicle.material:#late", late);
  await app.assets.settled();
  app.step(0);
  expect(drawn()).toEqual([true, true]);
  await app.dispose();
});

test("a Mesh whose Mesh SDFs have no room is drawn without them, warning and reporting why", async () => {
  files["solid.mesh"] = encodeBakedMesh(crate);
  const app = await start([InspectionPlugin, AssetResidencyPlugin]);
  const residency = app.world.resource(AssetResidency) as AssetResidency;
  const { cursor } = app.log.read();
  const reason = "The Mesh SDF Pool needs 2 bytes, more than the 1 the device allows.";
  // Every Section past the first finds the pool full.
  const add = residency.meshSdf.add.bind(residency.meshSdf);
  let added = 0;
  residency.meshSdf.add = (...args) => {
    if (added++ > 0) throw new RangeError(reason);
    return add(...args);
  };
  const ref = "icicle.mesh:solid.mesh";
  const mesh = app.assets.load(ref);
  await app.assets.settled();
  app.step(0);
  const [first, ...rest] = residency.mesh(mesh)?.sdfIds ?? [];
  expect(first).toBeGreaterThan(0);
  expect(rest).toEqual([0, 0]);
  const warnings = app.log.read({ since: cursor, level: "warn" }).records;
  const ours = warnings.filter((r) => r.source === "icicle.assetResidency");
  expect(ours.map((r) => [r.msg, r.data])).toEqual([
    [`${ref} is resident only in part: ${reason}`, { ref, reason }],
  ]);
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("render.residency", { ref })).assets).toEqual([
    { ref, placement: "resident", reason },
  ]);
  await app.dispose();
});

/** A 1022×509 atlas image whose pixels tell where they are and which image they belong to. */
function patterned(id: number): Uint8Array {
  const [width, height] = [1022, 509];
  const pixels = new Uint8Array(4 * width * height);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      pixels.set([x % 251, y % 251, 20 + 25 * id, 255], 4 * (y * width + x));
    }
  }
  return encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [width, height],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width,
    height,
    levels: [pixels],
  });
}

test("an atlas page whose released images left room takes as many of their size by repacking, without growing, and every Texture Handle and Sprite samples the same pixels", async () => {
  // With 1-pixel borders, 8 images of 1024×511 fill the 2048 page below the white placeholder's 3-pixel shelf.
  const refs = Array.from({ length: 8 }, (_, i) => {
    files[`a${i}.tex`] = patterned(i);
    return `icicle.texture:a${i}.tex`;
  });
  // Each image of the second batch repeats the pixels of one released.
  const released = [0, 2, 4, 6];
  const kept = [1, 3, 5, 7];
  const later = released.map((i) => {
    files[`b${i}.tex`] = patterned(i);
    return `icicle.texture:b${i}.tex`;
  });
  const unready = "icicle.texture:unready.tex";
  const app = await start([RenderPlugins]);
  const { session, pages, textures } = app.world.resource(Renderer) as Renderer;
  const handles = refs.map((ref) => app.assets.load(ref));
  // Zero-sized, so their records hold their textures' sizes too.
  for (const i of kept) {
    app.world.spawn([Sprite, { texture: handles[i] as number }], [Transform, {}]);
  }
  await app.assets.settled();
  app.step(0);
  const atlas = 8;
  expect(pages.stats()[atlas]?.layers).toEqual({ used: 1, capacity: 1 });

  // Texel centers of each image's top-left border, top-left and bottom-right corners, bottom-right border, and middle.
  const [w, h] = [1022, 509];
  const uvs = [
    [-0.5 / w, -0.5 / h],
    [0.5 / w, 0.5 / h],
    [1 - 0.5 / w, 1 - 0.5 / h],
    [1 + 0.5 / w, 1 + 0.5 / h],
    [0.5, 0.5],
  ] as const;
  const sample = (of: readonly string[]) =>
    sampleAll(
      session,
      pages,
      textures,
      of.flatMap((ref) => uvs.map(([u, v]) => [textures.handleOf(ref), u, v] as const)),
      1,
    );
  const pool = app.world.resource(SpritePool) as SpritePool;
  const records = () => readWords(session, pool.upload(session).records, pool.records.length);
  const textureHandles = () => [...refs, unready].map((ref) => textures.handleOf(ref));
  const handlesBefore = textureHandles();
  const before = await sample([...refs, unready]);
  const recordsBefore = await records();

  for (const i of released) app.assets.release(refs[i] as string);
  app.step(0);
  for (const ref of later) app.assets.load(ref);
  await app.assets.settled();
  app.step(0);

  expect(pages.stats()[atlas]?.layers).toEqual({ used: 1, capacity: 1 });
  expect(pages.groups[atlas]?.depthOrArrayLayers).toBe(1);
  expect(pages.holes(atlas)).toEqual([]);
  const keptRefs = kept.map((i) => refs[i] as string);
  const after = await sample([...keptRefs, ...later, unready, "icicle.texture:newer.tex"]);
  const of = (samples: number[][], image: number) => samples.slice(5 * image, 5 * image + 5);
  expect(after.slice(0, 45)).toEqual([...kept, ...released, 8].flatMap((i) => of(before, i)));
  for (let i = 0; i < 8; i++) {
    const [border, corner, far, farBorder] = of(after, i);
    expect([border, farBorder]).toEqual([corner, far]);
  }
  // Textures not loaded yet sample as the white placeholder wherever it moved, whether asked for before the repack or after.
  const white = uvs.map(() => [255, 255, 255, 255]);
  expect([of(after, 8), of(after, 9)]).toEqual([white, white]);
  expect(textureHandles()).toEqual(handlesBefore);
  expect(await records()).toEqual(recordsBefore);

  // Tallest first, then in the order they were added: the first kept image now starts the page.
  const first = handles[1] as number;
  expect(app.assets.get(first)).toMatchObject({ layer: 0, rect: { x: 1 / 2048, y: 1 / 2048 } });
  app.assets.release(keptRefs[0] as string);
  app.step(0);
  expect(pages.holes(atlas)).toEqual([{ layer: 0, x: 0, y: 0, width: 1024, height: 511 }]);
  expect((await sample([keptRefs[0] as string]))[4]).toEqual([255, 255, 255, 255]);
  await app.dispose();
});

test("render.residency reports the page an atlas image moved to when its group repacked", async () => {
  // One 8×8 atlas group: the white placeholder's 3-pixel shelf and one 8×4 image fill a page.
  const Small = definePlugin({
    name: "acme.small",
    requires: [AssetResidencyPlugin],
    register: [
      replace(AssetResidencyKind, "icicle.assetResidency", {
        id: "acme.small",
        create({ session, world }) {
          const pages = new TexturePages(session, {
            groups: [{ format: "rgba8unorm-srgb", size: 8, layers: 1, usage: "atlas" }],
            renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
            bindGroup: 0,
          });
          const textures = new TextureTable(pages.white);
          const assets = world.resource(AssetsResource) as AssetStore;
          return createAssetResidency({ session, assets, pages, textures });
        },
      }),
    ],
  });
  // 6×2, so 8×4 with its 1-pixel border.
  const strip = encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [6, 2],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 6,
    height: 2,
    levels: [new Uint8Array(48).fill(255)],
  });
  const refs = ["a", "b", "c", "d"].map((name) => {
    files[`${name}.strip.tex`] = strip;
    return `icicle.texture:${name}.strip.tex`;
  });
  const [a, b, c, d] = refs as [string, string, string, string];
  const app = await start([InspectionPlugin, Small]);
  const client = createInspectionClient(serveInspection(app));
  // a fills page 0 under the placeholder; b and c fill page 1.
  for (const ref of [a, b, c]) app.assets.load(ref);
  await app.assets.settled();
  app.step(0);
  const atlas = "atlas/rgba8unorm-srgb/8";
  expect((await client.call("render.residency", { ref: b })).assets).toEqual([
    { ref: b, placement: "resident", group: atlas, layer: 1 },
  ]);

  // d finds no room, so the group repacks: b and c, the tallest, take page 0, the placeholder and d page 1.
  app.assets.release(a);
  app.step(0);
  app.assets.load(d);
  await app.assets.settled();
  app.step(0);
  const report = await client.call("render.residency", {});
  expect(report.groups).toEqual([
    {
      key: atlas,
      layers: { used: 2, capacity: 2 },
      bytes: { used: 512, capacity: 512 },
      holeArea: 0,
    },
  ]);
  expect(report.assets).toEqual([
    { ref: a, placement: "placeholder" },
    { ref: b, placement: "resident", group: atlas, layer: 0 },
    { ref: c, placement: "resident", group: atlas, layer: 0 },
    { ref: d, placement: "resident", group: atlas, layer: 1 },
  ]);
  await app.dispose();
});

test("a Material Asset is written into the forward+ and 2D Material Tables whose Material Passes its Shading Model takes part in", async () => {
  const models = [
    model("acme.both"),
    model("acme.solid", (pass) => pass !== "icicle.transparent2d"),
    model("acme.decal", (pass) => pass === "icicle.transparent2d"),
  ];
  for (const m of models) {
    files[`${m.id}.material.toml`] = tomlText({ shadingModel: `${m.id}@1` });
  }
  const app = await start([RenderPlugins], [flat, ...models]);
  const crate = app.assets.load("icicle.mesh:crate.mesh");
  const handles = models.map((m) => app.assets.load(`icicle.material:${m.id}.material.toml`));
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
    register: [
      replace(AssetResidencyKind, "icicle.assetResidency", {
        id: "acme.residency",
        create({ session, world }) {
          const { pages, textures } = world.resource(Renderer) as Renderer;
          const assets = world.resource(AssetsResource) as AssetStore;
          const engine = createAssetResidency({ session, assets, pages, textures });
          return {
            kinds: engine.kinds,
            geometry: engine.geometry,
            meshSdf: engine.meshSdf,
            mesh: (mesh) => engine.mesh(mesh),
            textureHandle: (texture) => engine.textureHandle(texture),
            addMaterialTable(table) {
              fed.push(table);
              return engine.addMaterialTable(table);
            },
            beginFrame(events) {
              applied += events.length;
              engine.beginFrame(events);
            },
          };
        },
      }),
    ],
  });
  const app = await start([InspectionPlugin, Acme]);
  app.assets.load("icicle.material:red.material.toml");
  await app.assets.settled();
  app.step(0);

  const forwardPlus = app.world.resource(ForwardPlus) as ForwardPlus;
  const path2d = app.world.resource(Path2d) as Path2d;
  expect(fed).toEqual([forwardPlus.materials, path2d.materials]);
  // The red Material and its texture.
  expect(applied).toBe(2);
  expect(forwardPlus.materials.drawBuckets).toContain("icicle.opaque/acme.flat/opaque");
  // It gives no report, so render.residency says so rather than reporting what is not its own.
  const client = createInspectionClient(serveInspection(app));
  await expect(client.call("render.residency", {})).rejects.toMatchObject({
    kind: "icicle.bad_state",
    message: "The asset residency does not report what it holds.",
  });
  await app.dispose();
});

test("loading a batch of skinned Meshes in one Step grows the Geometry Pool once for their deform streams", async () => {
  const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  const skinned: BakedMesh = {
    ...crate,
    sections: [{ material: "icicle.material:red.material.toml", firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 3, 1]),
    clusterBounds: new Float32Array(8),
    joints: new Uint16Array(12),
    weights: new Uint16Array([65535, 0, 0, 0, 65535, 0, 0, 0, 65535, 0, 0, 0]),
    skin: {
      joints: ["root"],
      skeletonIndices: new Uint32Array([0]),
      inverseBindMatrices: new Float32Array(identity),
    },
  };
  const count = 8;
  const refs = Array.from({ length: count }, (_, i) => {
    files[`skinned${i}.mesh`] = encodeBakedMesh(skinned);
    return `icicle.mesh:skinned${i}.mesh`;
  });
  const app = await start([AssetResidencyPlugin]);
  const { session } = app.world.resource(Renderer) as Renderer;
  const residency = app.world.resource(AssetResidency) as AssetResidency;

  let geometryGrows = 0;
  const origCreateBuffer = session.createBuffer.bind(session);
  session.createBuffer = ((...args: Parameters<typeof origCreateBuffer>) => {
    if (args[0].label === "icicle.geometryPool") geometryGrows++;
    return origCreateBuffer(...args);
  }) as typeof origCreateBuffer;

  const handles = refs.map((ref) => app.assets.load(ref));
  await app.assets.settled();
  app.step(0);

  session.createBuffer = origCreateBuffer;

  // Each skinned Mesh takes 2 + 4 * 3 + 13 * 1 = 27 deformWords; all 8 fit in one up-front grow.
  expect(geometryGrows).toBe(1);
  expect(residency.geometry.stats().streams.deformWords).toEqual({
    used: count * 27,
    capacity: count * 27,
    largestFree: 0,
  });
  expect(handles.map((h) => residency.mesh(h)?.mesh.deform)).toEqual(
    Array.from({ length: count }, (_, i) => i * 27),
  );
  await app.dispose();
});

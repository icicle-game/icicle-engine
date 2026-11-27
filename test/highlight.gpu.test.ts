import { fileURLToPath } from "node:url";
import {
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  type PluginRef,
  SceneInstance,
  serveInspection,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  camera2d,
  camera3d,
  MeshRenderer,
  RenderFeatureKind,
  RenderPlugin,
  RenderPlugins,
  type ShadingModel,
  ShadingModelKind,
  Sorting,
  Sprite,
  ToonPlugin,
  toonShadingModel,
  type ViewOverride,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { cubeGlb } from "./cube-glb.ts";

/** An App of the default render Plugins showing the red cube from 3 m, settled. */
async function start(plugins: readonly PluginRef[] = []) {
  const images = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      images.set(path, image);
    },
  };
  const files = { "cube.glb": await cubeGlb() };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) => void app.add(AssetSourceKind, memoryAssetSource("acme.files", files)),
  });
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, ImportersPlugin, Files, ...plugins],
    host,
    configure: { "icicle.render": { width: 96, height: 64 } },
  });
  await app.start();
  const { world, assets } = app;
  world.spawn([SceneInstance, { scene: assets.load("icicle.scene:cube.glb#scene") }]);
  world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  for (let i = 0; i < 3; i++) {
    await app.assets.settled();
    app.step(1 / 60);
  }
  const client = createInspectionClient(serveInspection(app));
  const shot = async (params: { window?: string; view?: string } = {}) => {
    const { path } = await client.call("render.screenshot", params);
    return images.get(path) as RgbaImage;
  };
  /** The Render Features with a pass in the last Step's frame. */
  const features = async () => {
    app.step(1 / 60);
    const { passes } = await client.call("render.graph_snapshot");
    return new Set(passes.map((p) => p.feature));
  };
  return { app, client, shot, features };
}

const magenta = [255, 0, 255, 255];

/** The indices of the pixels that differ between two images of the same size. */
function changed(a: RgbaImage, b: RgbaImage): number[] {
  const out: number[] = [];
  for (let i = 0; i < a.width * a.height; i++) {
    if (a.data.subarray(4 * i, 4 * i + 4).some((v, c) => v !== b.data[4 * i + c])) out.push(i);
  }
  return out;
}

const pixel = ({ data }: RgbaImage, i: number) => [...data.subarray(4 * i, 4 * i + 4)];

/** Whether pixel `i` of `image` has a pixel other than `background` within `r` pixels. */
function nearShape(image: RgbaImage, i: number, background: number[], r: number): boolean {
  const [x, y] = [i % image.width, Math.floor(i / image.width)];
  for (let dy = -r; dy <= r; dy++) {
    for (let dx = -r; dx <= r; dx++) {
      const [nx, ny] = [x + dx, y + dy];
      if (nx < 0 || ny < 0 || nx >= image.width || ny >= image.height) continue;
      if (pixel(image, ny * image.width + nx).some((v, c) => v !== background[c])) return true;
    }
  }
  return false;
}

test("render.set_highlight outlines a picked Mesh in the Highlight color, leaves every other pixel and the World unchanged, and clears with []", async () => {
  const { app, client, shot, features } = await start();
  const plain = await shot();
  expect((await features()).has("icicle.highlight")).toBe(false);
  const background = pixel(plain, 0);

  const picked = await client.call("render.pick", { x: 48, y: 32 });
  expect(picked).not.toBeNull();
  const hash = worldHash(app.world).hash;
  await client.call("render.set_highlight", {
    entities: [picked?.entity as number],
    color: [1, 0, 1, 1],
  });
  expect(worldHash(app.world).hash).toBe(hash);

  // The App stays paused: the first screenshot after the call already shows the outline.
  const outlined = await shot();
  const edge = changed(plain, outlined);
  expect(edge.length).toBeGreaterThan(20);
  for (const i of edge) {
    expect(pixel(outlined, i)).toEqual(magenta);
    // Drawn on the background just outside the cube's silhouette.
    expect(pixel(plain, i)).toEqual(background);
    expect(nearShape(plain, i, background, 2)).toBe(true);
  }
  const golden = fileURLToPath(new URL("golden/highlight-3d.png", import.meta.url));
  const result = await expectGolden(outlined, golden);
  expect(result.status).toMatch(/^(match|updated)$/);
  expect((await features()).has("icicle.highlight")).toBe(true);

  await client.call("render.set_highlight", { entities: [] });
  expect(changed(plain, await shot())).toEqual([]);
  expect((await features()).has("icicle.highlight")).toBe(false);
  await app.dispose();
});

test("render.set_highlight outlines a Sprite of a 2D View drawn over the 3D View along with the Mesh", async () => {
  const { app, client, shot } = await start();
  app.world.spawn(...camera2d({ order: 1, clear: "none" }));
  const sprite = app.world.spawn(
    [Sprite, { color: [0.2, 0.9, 0.3, 1], size: [0.12, 0.12] }],
    [Transform, { translation: [-0.33, 0.12, 0] }],
    [Sorting, {}],
  );
  app.step(1 / 60);
  const plain = await shot();
  const background = pixel(plain, 0);

  const cube = await client.call("render.pick", { x: 48, y: 32 });
  await client.call("render.set_highlight", {
    entities: [sprite, cube?.entity as number],
    color: [1, 0, 1, 1],
  });

  const outlined = await shot();
  const edge = changed(plain, outlined);
  for (const i of edge) {
    expect(pixel(outlined, i)).toEqual(magenta);
    expect(pixel(plain, i)).toEqual(background);
    expect(nearShape(plain, i, background, 2)).toBe(true);
  }
  // Outlined pixels left of the cube's, around the Sprite.
  expect(edge.filter((i) => i % plain.width < 24).length).toBeGreaterThan(10);
  const golden = fileURLToPath(new URL("golden/highlight-2d-over-3d.png", import.meta.url));
  const result = await expectGolden(outlined, golden);
  expect(result.status).toMatch(/^(match|updated)$/);
  await app.dispose();
});

test("a turned, off-center Sprite highlighted alone is outlined just as when highlighted along with a Mesh", async () => {
  const { app, client, shot } = await start();
  app.world.spawn(...camera2d({ order: 1, clear: "none" }));
  const sprite = app.world.spawn(
    [Sprite, { color: [0.2, 0.9, 0.3, 1], size: [0.1, 0.16], anchor: [0.2, 0.9] }],
    [Transform, { translation: [-0.55, 0.2, 0], rotation: [0, 0, Math.sin(0.4), Math.cos(0.4)] }],
    [Sorting, {}],
  );
  app.step(1 / 60);
  const plain = await shot();
  const cube = (await client.call("render.pick", { x: 48, y: 32 }))?.entity as number;
  const outline = async (entities: number[]) => {
    await client.call("render.set_highlight", { entities, color: [1, 0, 1, 1] });
    return changed(plain, await shot());
  };

  const cubeOnly = new Set(await outline([cube]));
  const both = await outline([sprite, cube]);
  const spriteOnly = await outline([sprite]);
  expect(spriteOnly.length).toBeGreaterThan(10);
  expect(spriteOnly).toEqual(both.filter((i) => !cubeOnly.has(i)));
  await app.dispose();
});

test("a Plugin that disables icicle.highlight through the Registry turns the outline off", async () => {
  const NoHighlight = definePlugin({
    name: "acme",
    requires: [RenderPlugin],
    build: (app) => void app.disable(RenderFeatureKind, "icicle.highlight"),
  });
  const { app, client, shot, features } = await start([NoHighlight]);
  const plain = await shot();
  const picked = await client.call("render.pick", { x: 48, y: 32 });
  await client.call("render.set_highlight", { entities: [picked?.entity as number] });

  expect(changed(plain, await shot())).toEqual([]);
  expect((await features()).has("icicle.highlight")).toBe(false);
  await app.dispose();
});

test("render.set_highlight with windows outlines only on the Views onto those Windows, not on other Windows' or an image's", async () => {
  const { app, client, shot } = await start();
  const atCube: ViewOverride = {
    transform: { translation: [0, 0, 3], rotation: [0, 0, 0, 1] },
    projection: { kind: "perspective", near: 0.1, far: 100 },
  };
  const image = app.world.spawn(
    ...camera3d({ target: "image", image: 7, width: 48, height: 32, order: -1 }),
    [Transform, { translation: [0, 0, 3] }],
  );
  await client.call("render.add_window", { window: "w2", width: 48, height: 32 });
  await client.call("render.set_view_override", { override: atCube });
  await client.call("render.set_view_override", { window: "w2", override: atCube });
  app.step(1 / 60);
  await client.call("render.ready");
  app.step(1 / 60);
  const shots = () =>
    Promise.all([shot(), shot({ window: "w2" }), shot({ view: `camera-${image}` })]);
  const [main, w2, onImage] = await shots();
  const cube = (await client.call("render.pick", { window: "w2", x: 24, y: 16 }))?.entity as number;

  await client.call("render.set_highlight", { entities: [cube], color: [1, 0, 1, 1] });
  const everywhere = await shots();
  for (const [i, plain] of [main, w2, onImage].entries()) {
    expect(changed(plain, everywhere[i] as RgbaImage).length).toBeGreaterThan(10);
  }

  await client.call("render.set_highlight", {
    entities: [cube],
    color: [1, 0, 1, 1],
    windows: ["w2"],
  });
  const [mainAfter, w2After, imageAfter] = await shots();
  const edge = changed(w2, w2After);
  expect(edge.length).toBeGreaterThan(10);
  for (const i of edge) expect(pixel(w2After, i)).toEqual(magenta);
  expect(changed(main, mainAfter)).toEqual([]);
  expect(changed(onImage, imageAfter)).toEqual([]);
  await app.dispose();
});

const toon = (mode: string, width: number) =>
  JSON.stringify({
    shadingModel: "icicle.toon@1",
    params: {
      baseColorFactor: [0.3, 0.6, 0.9, 1],
      outlineWidthMode: mode,
      outlineWidthFactor: width,
      outlineColorFactor: [0.1, 0.05, 0.02],
    },
  });

/**
 * A 160x96 View of cubes from 3 m, `icicle.toon` swapped for `model` when given: a small toon cube
 * top left, toon cubes Hull Outlined in meters and in screen heights, a PBR cube half past the
 * right edge, and a PBR bar reaching from behind the camera into view at the bottom.
 */
async function cubes(model?: ShadingModel) {
  const images = new Map<string, RgbaImage>();
  const files = {
    "cube.glb": await cubeGlb(),
    "meters.imaterial": toon("worldCoordinates", 0.2),
    "heights.imaterial": toon("screenCoordinates", 0.06),
  };
  const Scene = definePlugin({
    name: "acme",
    requires: [RenderPlugins, ToonPlugin],
    build(app) {
      app.add(AssetSourceKind, memoryAssetSource("acme.files", files));
      if (model) app.replace(ShadingModelKind, "icicle.toon", model);
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, ImportersPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async (path, image) => void images.set(path, image),
    },
    configure: { "icicle.render": { width: 160, height: 96 } },
  });
  await app.start();
  const { world, assets } = app;
  type Vec3 = [number, number, number];
  const cube = (material: Optional<string>, translation: Vec3, scale: Vec3) =>
    world.spawn(
      [
        MeshRenderer,
        {
          mesh: assets.load("icicle.mesh:cube.glb#mesh/Cube"),
          material: material ? assets.load(`icicle.material:${material}.imaterial`) : 0,
        },
      ],
      [Transform, { translation, scale }],
    );
  const cubes = {
    corner: cube("meters", [-1.7, 0.95, 0], [0.2, 0.2, 0.2]),
    meters: cube("meters", [-0.7, -0.3, 0], [0.5, 0.5, 0.5]),
    heights: cube("heights", [0.5, 0.45, 0], [0.4, 0.4, 0.4]),
    offscreen: cube(undefined, [2.1, -0.5, 0], [0.6, 0.6, 0.6]),
    behind: cube(undefined, [0.9, -1, 1.5], [0.1, 0.1, 5]),
  };
  world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);
  await assets.settled();
  app.step(1 / 60);
  const client = createInspectionClient(serveInspection(app));
  const shot = async () => {
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };
  const plain = await shot();
  /** The pixels the Highlight of `entities` changes. */
  const outline = async (entities: number[]) => {
    await client.call("render.set_highlight", { entities, color: [1, 0, 1, 1] });
    return changed(plain, await shot());
  };
  return { app, cubes, outline };
}

test("a Mesh highlighted alone, Hull Outlined, past the viewport's edge or reaching behind the camera, is outlined just as over the whole viewport", async () => {
  const bounded = await cubes();
  // Without outlineReach a toon Hull Outline may reach anywhere, so highlighting the corner cube
  // looks for the outline over the whole viewport.
  const { outlineReach: _, ...unbounded } = toonShadingModel;
  const anywhere = await cubes(unbounded);
  const { corner } = anywhere.cubes;
  const cornerOnly = new Set(await anywhere.outline([corner]));
  expect(cornerOnly.size).toBeGreaterThan(10);
  for (const name of ["meters", "heights", "offscreen", "behind"] as const) {
    const alone = await bounded.outline([bounded.cubes[name]]);
    const whole = await anywhere.outline([anywhere.cubes[name], corner]);
    expect(alone.length, name).toBeGreaterThan(10);
    expect(alone, name).toEqual(whole.filter((i) => !cornerOnly.has(i)));
  }
  await bounded.app.dispose();
  await anywhere.app.dispose();
});

test("the Highlight of a Mesh looks for its outline only as far as its Shading Model's outlineReach says the Hull Outline reaches", async () => {
  const declared = await cubes();
  const understated = await cubes({
    ...toonShadingModel,
    outlineReach: () => ({ world: 0, screen: 0 }),
  });
  const full = await declared.outline([declared.cubes.meters]);
  const cut = await understated.outline([understated.cubes.meters]);
  // Cut short at the cube's own bounds: the outline around the outer edge of the hull is missing.
  expect(cut.length).toBeLessThan(full.length);
  expect(cut.filter((i) => !full.includes(i))).toEqual([]);
  await declared.app.dispose();
  await understated.app.dispose();
});

import {
  type App,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  SceneInstance,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import {
  createAppHost,
  createSharedGpuDevice,
  createWindowTextures,
  type RgbaImage,
} from "@icicle-engine/host-node";
import { ImportersPlugin } from "@icicle-engine/importers";
import { camera3d, Renderer, RenderPlugins } from "@icicle-engine/render";
import { UiPlugin, UiRuntime, UiTree, uiHudCamera } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { cubeGlb } from "./cube-glb.ts";

const game = { width: 64, height: 48 };
const editor = { width: 128, height: 96 };
/** Where the Editor's image node shows the Game's main Window, at its size. */
const at = { left: 40, top: 30 };

function hostWith(fields: Partial<Host>) {
  const images = new Map<string, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    async writeImage(path, image) {
      images.set(path, image);
    },
    ...fields,
  };
  return { host, images };
}

function protocol(app: App, images: Map<string, RgbaImage>) {
  const client = createInspectionClient(serveInspection(app));
  return {
    client,
    async shot(): Promise<RgbaImage> {
      const { path } = await client.call("render.screenshot", {});
      return images.get(path) as RgbaImage;
    },
  };
}

/**
 * Two Apps on one Shared Device: `game` renders a cube into the Window Texture of its main Window,
 * `editor` has only UI, whose image node samples that texture.
 */
async function start() {
  const gpuDevice = createSharedGpuDevice(navigator.gpu);
  const windowTextures = createWindowTextures();

  const g = hostWith({
    gpuDevice,
    presentationTargets: windowTextures.presentationTargets("game"),
  });
  const Files = definePlugin({
    name: "acme.files",
    register: [memoryAssetSource("acme.files", { "cube.glb": await cubeGlb() })],
  });
  const gameApp = createApp({
    plugins: [InspectionPlugin, RenderPlugins, ImportersPlugin, Files],
    host: g.host,
    configure: { "icicle.render": game },
  });
  await gameApp.start();
  gameApp.world.spawn([
    SceneInstance,
    { scene: gameApp.assets.load("icicle.scene:cube.glb#scene") },
  ]);
  gameApp.world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
    Transform,
    { translation: [0, 0, 3] },
  ]);

  const e = hostWith({ gpuDevice, windowTextures });
  const editorApp = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host: e.host,
    configure: { "icicle.render": editor },
  });
  await editorApp.start();
  editorApp.world.spawn(...uiHudCamera(), [Transform, {}]);
  const root = new UiTree(
    {
      key: "root",
      style: { width: "100%", height: "100%", background: [0, 0, 1, 1] },
      children: [
        {
          key: "viewport",
          image: { source: { windowTexture: { app: "game", window: "main" } } },
          style: { position: "absolute", ...at, ...game },
        },
      ],
    },
    editor.width,
    editor.height,
  );
  (editorApp.world.resource(UiRuntime) as UiRuntime).setWindowUi("main", root);

  const gameSide = protocol(gameApp, g.images);
  const editorSide = protocol(editorApp, e.images);
  /** One host frame: the Game steps before the Editor, so the Editor samples this frame's image. */
  const frame = async () => {
    for (let i = 0; i < 2; i++) {
      await gameApp.assets.settled();
      gameApp.step(1 / 60);
      editorApp.step(1 / 60);
      await gameSide.client.call("render.ready");
      await editorSide.client.call("render.ready");
    }
    gameApp.step(1 / 60);
    editorApp.step(1 / 60);
  };
  return { gpuDevice, windowTextures, gameApp, editorApp, gameSide, editorSide, frame };
}

const pixel = (image: RgbaImage, x: number, y: number) => [
  ...image.data.subarray((y * image.width + x) * 4, (y * image.width + x) * 4 + 4),
];

/**
 * Where the Editor's pixels around the image node differ from what it should show: the Game's
 * color at full alpha inside the node, edges included, and the Editor's own blue on the ring of
 * pixels just outside it.
 */
function mismatches(gameShot: RgbaImage, editorShot: RgbaImage): string[] {
  const bad: string[] = [];
  for (let y = -1; y <= game.height; y++) {
    for (let x = -1; x <= game.width; x++) {
      const inside = x >= 0 && y >= 0 && x < game.width && y < game.height;
      const want = inside ? [...pixel(gameShot, x, y).slice(0, 3), 255] : [0, 0, 255, 255];
      const got = pixel(editorShot, at.left + x, at.top + y);
      if (got.join() !== want.join()) bad.push(`${x},${y}: ${got} instead of ${want}`);
    }
  }
  return bad;
}

test("an App's UI image node at its Window Texture's size shows it byte for byte, opaque, with hard edges", async () => {
  const { gameApp, editorApp, gameSide, editorSide, frame } = await start();
  await frame();
  const gameRenderer = gameApp.world.resource(Renderer) as Renderer;
  const editorRenderer = editorApp.world.resource(Renderer) as Renderer;
  expect(gameRenderer.session.device).toBe(editorRenderer.session.device);

  const gameShot = await gameSide.shot();
  const editorShot = await editorSide.shot();
  expect([gameShot.width, gameShot.height]).toEqual([game.width, game.height]);
  // The cube covers the middle of the Game's image, unlike the clear color in its corner.
  expect(pixel(gameShot, 32, 24)).not.toEqual(pixel(gameShot, 1, 1));
  expect(mismatches(gameShot, editorShot)).toEqual([]);
  await gameApp.dispose();
  await editorApp.dispose();
});

test("render.set_window_size resizes the Window Texture, and render.add_window gets one of its own", async () => {
  const { windowTextures, gameApp, editorApp, gameSide, frame } = await start();
  await frame();
  await gameSide.client.call("render.set_window_size", { width: 32, height: 24 });
  await gameSide.client.call("render.add_window", { window: "viewport-2", width: 20, height: 10 });
  await gameSide.client.call("render.set_view_override", {
    window: "viewport-2",
    override: {
      transform: { translation: [0, 0, 3], rotation: [0, 0, 0, 1] },
      projection: { kind: "perspective", near: 0.1, far: 100 },
    },
  });
  await frame();
  const size = (window: string) => {
    const texture = windowTextures.get("game", window);
    return [texture?.width, texture?.height, texture?.format];
  };
  expect(size("main")).toEqual([32, 24, "rgba8unorm"]);
  expect(size("viewport-2")).toEqual([20, 10, "rgba8unorm"]);
  expect(windowTextures.get("editor", "main")).toBeUndefined();
  await gameApp.dispose();
  await editorApp.dispose();
});

test("disposing one App leaves the Shared Device to the other, which keeps rendering", async () => {
  const { gpuDevice, gameApp, editorApp, editorSide, frame } = await start();
  await frame();
  const before = await editorSide.shot();
  await gameApp.dispose();
  const device = await gpuDevice();
  const lost = await Promise.race([
    device.lost.then(() => true),
    new Promise((resolve) => setTimeout(() => resolve(false), 50)),
  ]);
  expect(lost).toBe(false);
  editorApp.step(1 / 60);
  const after = await editorSide.shot();
  // The Window Texture keeps the Game's last frame.
  expect(Buffer.from(after.data).equals(Buffer.from(before.data))).toBe(true);
  await editorApp.dispose();
});

test("when the Shared Device is lost, both Apps rebuild on the one new device the Host lends and the image node shows the Game again", async () => {
  const { gpuDevice, gameApp, editorApp, gameSide, editorSide, frame } = await start();
  await frame();
  const before = await editorSide.shot();
  const lost = await gpuDevice();
  lost.destroy();
  await lost.lost;
  const generation = async () =>
    Math.min(
      ...(await Promise.all(
        [gameSide, editorSide].map((side) =>
          side.client.call("render.graph_snapshot").then(
            (s) => s.generation,
            () => 0,
          ),
        ),
      )),
    );
  for (let i = 0; i < 200 && (await generation()) !== 2; i++) {
    gameApp.step(1 / 60);
    editorApp.step(1 / 60);
    await new Promise((resolve) => setTimeout(resolve, 5));
  }
  expect(await generation()).toBe(2);
  await frame();
  const next = await gpuDevice();
  expect(next).not.toBe(lost);
  expect((gameApp.world.resource(Renderer) as Renderer).session.device).toBe(next);
  expect((editorApp.world.resource(Renderer) as Renderer).session.device).toBe(next);
  const after = await editorSide.shot();
  expect(Buffer.from(after.data).equals(Buffer.from(before.data))).toBe(true);
  await gameApp.dispose();
  await editorApp.dispose();
});

test("host.rebuild_app keeps the App's Windows, their sizes and the Shared Device", async () => {
  const plugin = definePlugin({ name: "game", requires: [RenderPlugins] });
  const host = await createAppHost({ game: plugin, mode: "edit", paused: true });
  try {
    const client = createInspectionClient(host.connect("main"));
    await client.call("render.set_window_size", { width: 48, height: 32 });
    await client.call("render.add_window", { window: "viewport-2", width: 24, height: 16 });
    await client.call("app.step");
    const device = await host.gpuDevice();
    const sizes = async () =>
      (await client.call("render.view_info")).windows.map(({ id, size, presented }) => [
        id,
        size,
        presented,
      ]);
    const before = [
      ["main", [48, 32], true],
      ["viewport-2", [24, 16], true],
    ];
    expect(await sizes()).toEqual(before);
    const { instance } = await client.call("app.info");

    await client.call("host.rebuild_app", { appId: "main" });
    expect((await client.call("app.info")).instance).not.toBe(instance);
    expect(await sizes()).toEqual(before);
    expect(await host.gpuDevice()).toBe(device);
    await client.call("app.step");
    const texture = host.windowTextures.get("main", "main");
    expect([texture?.width, texture?.height]).toEqual([48, 32]);
  } finally {
    await host.close();
  }
});

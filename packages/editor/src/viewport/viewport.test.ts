import {
  type App,
  AssetSourceKind,
  createApp,
  createInspectionClient,
  definePlugin,
  InputModifier,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  SceneId,
  SceneInstance,
  serveInspection,
  TransformPlugin,
  tomlText,
} from "@icicle-engine/core";
import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
  type UiTree,
} from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import { editorPlugin } from "../editor-plugin.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import type { EditorUiNode } from "../protocol.ts";
import { PICTURE_BOTTOM, PICTURE_TOP } from "../shell.fixture.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

async function started(app: App): Promise<App> {
  apps.push(app);
  await app.start();
  return app;
}

const flat = (nodes: readonly EditorUiNode[]): EditorUiNode[] =>
  nodes.flatMap((n) => [n, ...flat(n.children ?? [])]);

const glacier = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});

/** A camera at (0, 2, 5) looking down -Z: the column-major view matrix only translates. */
const sceneView = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, -2, -5, 1];
const sceneProjection = (() => {
  const [n, f, y] = [0.1, 100, 1 / Math.tan(Math.PI / 8)];
  return [y, 0, 0, 0, 0, y, 0, 0, 0, 0, n / (f - n), -1, 0, 0, (n * f) / (f - n), 0];
})();

/** What main's renderer answers, for a main without a GPU; each a function of the params. */
type Answers = Record<string, (params: Record<string, unknown>) => unknown>;
const renderAnswers = (): Answers => ({
  "render.view_info": () => ({
    views: [{ id: "camera-1", window: "main", view: sceneView, projection: sceneProjection }],
    windows: [{ id: "main", upscaling: { enabled: false, backend: "auto" } }],
  }),
  "render.device_info": () => ({
    adapter: { vendor: "", architecture: "", device: "", description: "Test GPU", fallback: false },
    backend: "vulkan",
    tier: 2,
  }),
  "render.pick": () => null,
  "render.pick_rect": () => ({ entities: [] }),
  "render.frame_stats": () => ({ completedFps: 60, gpuFrameMs: 9.8, tier: 2 }),
  "render.bounds": () => null,
});

/**
 * An Editor App in a 1600 x 900 window editing a fresh `main` whose `render.*` methods answer from
 * `answers`, with every message it sent `main`.
 */
async function viewportEditor(
  options: {
    readonly answers?: Optional<Partial<Answers>>;
    readonly width?: Optional<number>;
    /** The edited App; a fresh one by default. */
    readonly main?: Optional<App>;
    readonly preferences?: Optional<UserPreferenceStore>;
  } = {},
) {
  const answers = { ...renderAnswers(), ...options.answers } as Answers;
  const main =
    options.main ??
    (await started(createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" })));
  const toMain = serveInspection(main);
  const sent: { method: string; params: Record<string, unknown> }[] = [];
  const editor = await started(
    createApp({
      plugins: [
        InspectionPlugin,
        editorPlugin({
          preferences: options.preferences,
          connect: () => async (message, signal) => {
            const { id, method, params = {} } = JSON.parse(message);
            sent.push({ method, params });
            if (!method.startsWith("render.") && !(method in answers))
              return toMain(message, signal);
            return JSON.stringify({
              jsonrpc: "2.0",
              id,
              result: (await answers[method]?.(params)) ?? {},
            });
          },
        }),
      ],
    }),
  );
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(options.width ?? 1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  /** A frame: the Editor Steps and lays its UI out, as painting it would; then its answers land. */
  const frame = async () => {
    editor.step(1 / 60);
    tree.layout(runtime.atlas.engine);
    await new Promise((resolve) => setTimeout(resolve, 0));
  };
  await frame();
  await frame();
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const find = async (role: string, name: string) => {
    const found = (await nodes()).find((n) => n.role === role && n.name === name);
    if (!found) throw new Error(`No ${role} "${name}" in the Editor's UI.`);
    return found;
  };
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    await frame();
  };
  const of = (method: string) => sent.filter((m) => m.method === method).map((m) => m.params);
  const mainClient = createInspectionClient(toMain);
  return { editor, agent, mainClient, tree, sent, of, frame, nodes, find, input };
}

type Viewport = Awaited<ReturnType<typeof viewportEditor>>;
const box = ({ rect: { x, y, width, height } }: EditorUiNode) => [x, y, width, height];

test("the Viewport and the status bar read render.view_info of main once between them", async () => {
  const { of, frame } = await viewportEditor();
  for (let i = 0; i < 5; i++) await frame();

  expect(of("render.view_info")).toHaveLength(1);
});

test("the tool groups float 8 px inside the picture's top corners, 32 tall and 4 apart, with 28 x 24 buttons", async () => {
  const { find } = await viewportEditor();
  const tools = await find("toolbar", "Tools");
  const snapping = await find("toolbar", "Space and Snapping");
  const camera = await find("toolbar", "Camera");
  const display = await find("toolbar", "Display");
  // The picture spans x 268–1272.
  expect(box(tools).slice(0, 2)).toEqual([276, PICTURE_TOP + 8]);
  expect(tools.rect.height).toBe(32);
  expect(snapping.rect.x).toBe(tools.rect.x + tools.rect.width + 4);
  expect(camera.rect.x).toBe(snapping.rect.x + snapping.rect.width + 4);
  expect(display.rect.x + display.rect.width).toBe(1272 - 8);
  expect(display.rect.y).toBe(PICTURE_TOP + 8);
  expect(box(await find("button", "Move"))).toEqual([276 + 4 + 28, PICTURE_TOP + 12, 28, 24]);
});

const pointer = (phase: string, [x, y]: readonly [number, number], extra: object = {}) => ({
  kind: "pointer",
  phase,
  x,
  y,
  ...extra,
});
const click = (at: readonly [number, number], modifiers = 0) => [
  pointer("down", at, { modifiers }),
  pointer("up", at, { modifiers }),
];
const PICTURE_HEIGHT = PICTURE_BOTTOM - PICTURE_TOP;
/** A point of main's picture, which spans x 268–1272 of the window. */
const picture = [600, 400] as const;
const lastOf = <T>(list: readonly T[]) => list[list.length - 1];

test("the current tool shows its icon in the accent on the pressed color, and Q, W, E and R switch it in the Viewport", async () => {
  const { agent, tree, input } = await viewportEditor();
  const style = (key: string) => tree.findKey(key)?.node.style;
  expect(style("tool-move")).toMatchObject({
    background: glacier.color.state.press,
    color: glacier.color.accent.base,
  });
  expect(style("tool-select")?.background).toBeUndefined();

  await input(...click(picture));
  await input({ kind: "key", key: "q", code: "KeyQ" });
  expect((await agent.call("editor.state")).tool).toBe("select");
  expect(style("tool-select")).toMatchObject({ color: glacier.color.accent.base });
  await agent.call("editor.run_command", { id: "tool.scale" });
  expect((await agent.call("editor.state")).tool).toBe("scale");
});

test("the tool buttons' Tooltips show the Shortcuts in effect", async () => {
  const { agent, find, frame, tree } = await viewportEditor();
  const shortcut = async (name: string) => (await find("button", name)).tooltip?.shortcut;
  expect(await shortcut("Move")).toBe("W");
  expect(await shortcut("Use Local Space")).toBe("X");
  const rebind = (command: string, keys: string[]) =>
    agent.call("editor.run_command", { id: "keymap.set", args: { command, keys } });
  await rebind("tool.move", ["G"]);
  await rebind("viewport.toggle-space", ["L"]);
  await rebind("viewport.toggle-snap", ["S"]);
  await frame();
  expect(await shortcut("Move")).toBe("G");
  expect(await shortcut("Use Local Space")).toBe("L");
  expect(tree.findKey("snap")?.node.tooltip?.shortcut).toBe("S");
});

test("a click on the picture picks main's Window at that pixel and selects what it hit; Shift adds and a click on nothing clears", async () => {
  let hit: unknown = { entity: 7, sceneId: "cube" };
  const { agent, of, input, frame } = await viewportEditor({
    answers: { "render.pick": () => hit },
  });
  await input(...click(picture));
  await frame();
  expect(lastOf(of("render.pick"))).toEqual({ window: "main", x: 600 - 268, y: 400 - PICTURE_TOP });
  expect((await agent.call("editor.state")).selection.entities).toEqual(["cube"]);

  hit = { entity: 8, sceneId: "sphere" };
  await input(...click(picture, 1));
  await frame();
  expect((await agent.call("editor.state")).selection.entities).toEqual(["cube", "sphere"]);

  hit = null;
  await input(...click(picture));
  await frame();
  expect((await agent.call("editor.state")).selection.entities).toEqual([]);
});

test("a click on an Entity without a Scene Id, such as one a running Game spawned, selects it by its number", async () => {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const { results } = await createInspectionClient(serveInspection(main)).call("world.apply", {
    ops: [{ op: "spawn", components: { "icicle.Transform": {} } }],
  });
  const entity = results[0]?.entity;
  const { agent, input, frame } = await viewportEditor({
    main,
    answers: { "render.pick": () => ({ entity }) },
  });
  await input(...click(picture));
  await frame();
  expect((await agent.call("editor.state")).selection.entities).toEqual([`#${entity}`]);
});

test("a pick of a frame older than the World is tried once more on the next frame", async () => {
  const answers = [
    { entity: null, stale: true, hint: "Step first." },
    { entity: 7, sceneId: "cube" },
  ];
  const { agent, of, input, frame } = await viewportEditor({
    answers: { "render.pick": () => answers.shift() ?? null },
  });
  await input(...click(picture));
  await frame();
  await frame();
  expect(of("render.pick")).toHaveLength(2);
  expect((await agent.call("editor.state")).selection.entities).toEqual(["cube"]);
});

test("dragging a box on the picture selects what render.pick_rect finds in it", async () => {
  const { agent, of, input, frame } = await viewportEditor({
    answers: {
      "render.pick_rect": () => ({ entities: [{ entity: 3, sceneId: "a" }, { entity: 4 }] }),
    },
  });
  await input(pointer("down", [400, 200]), pointer("move", [500, 260], { buttons: 1 }));
  await input(pointer("up", [500, 260]));
  await frame();
  expect(of("render.pick_rect")).toEqual([
    { window: "main", x: 400 - 268, y: 200 - PICTURE_TOP, width: 100, height: 60 },
  ]);
  expect((await agent.call("editor.state")).selection.entities).toEqual(["a"]);
});

const { Shift: SHIFT, Control: CTRL, Alt: ALT } = InputModifier;

/** An edited App with the Scene Instance `left` of a crate Scene: `left/Crate`, and `left/Lid` under it. */
async function crateMain(): Promise<App> {
  const crate = tomlText({
    format: "icicle.scene@1",
    components: { "icicle.ChildOf": 1 },
    entities: [
      { id: "Crate" },
      { id: "Lid", components: { "icicle.ChildOf": { parent: "Crate" } } },
    ],
  });
  const files = definePlugin({
    name: "test.files",
    build(app) {
      app.add(AssetSourceKind, memoryAssetSource("test.files", { "crate.scene.toml": crate }));
    },
  });
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin, files], mode: "edit" }),
  );
  const scene = main.assets.load("icicle.scene:crate.scene.toml");
  main.world.spawn([SceneId, "left"], [SceneInstance, { scene }]);
  await main.assets.settled();
  main.step(0);
  return main;
}

test("Ctrl+click toggles, Shift+click on a selected Entity makes it Active, and a click on nothing with a modifier keeps the Selection", async () => {
  let hit: unknown = { entity: 7, sceneId: "cube" };
  const { agent, input, frame } = await viewportEditor({
    answers: { "render.pick": () => hit },
  });
  const selection = async () => (await agent.call("editor.state")).selection;
  const clickOn = async (picked: unknown, modifiers = 0) => {
    hit = picked;
    await input(...click(picture, modifiers));
    await frame();
  };
  await clickOn({ entity: 7, sceneId: "cube" });
  await clickOn({ entity: 8, sceneId: "sphere" }, CTRL);
  expect(await selection()).toEqual({ entities: ["cube", "sphere"], active: "sphere" });
  await clickOn({ entity: 7, sceneId: "cube" }, SHIFT);
  expect(await selection()).toEqual({ entities: ["cube", "sphere"], active: "cube" });
  await clickOn(null, SHIFT);
  await clickOn(null, CTRL);
  expect(await selection()).toEqual({ entities: ["cube", "sphere"], active: "cube" });
  await clickOn({ entity: 7, sceneId: "cube" }, CTRL);
  expect(await selection()).toEqual({ entities: ["sphere"], active: "sphere" });
});

test("a box with Shift adds what it finds and with Ctrl subtracts it, the Active Entity kept while selected", async () => {
  let found = [{ entity: 3, sceneId: "a" }];
  const { agent, input, frame } = await viewportEditor({
    answers: { "render.pick_rect": () => ({ entities: found }) },
  });
  const drag = async (modifiers: number) => {
    await input(
      pointer("down", [400, 200], { modifiers }),
      pointer("move", [500, 260], { buttons: 1, modifiers }),
    );
    await input(pointer("up", [500, 260], { modifiers }));
    await frame();
  };
  await agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["x", "y"], active: "x" },
  });
  await drag(SHIFT);
  expect((await agent.call("editor.state")).selection).toEqual({
    entities: ["x", "y", "a"],
    active: "x",
  });
  found = [
    { entity: 5, sceneId: "x" },
    { entity: 3, sceneId: "a" },
  ];
  await drag(CTRL);
  expect((await agent.call("editor.state")).selection).toEqual({ entities: ["y"], active: "y" });
});

test("a pick inside a Scene Instance selects the instance, whose whole subtree the Selection outlines", async () => {
  const main = await crateMain();
  const mainClient = createInspectionClient(serveInspection(main));
  const entity = async (sceneId: string) =>
    (await mainClient.call("world.get_components", { entity: sceneId, components: [] })).entity;
  const [inner, lid] = [await entity("left/Crate"), await entity("left/Lid")];
  const { agent, of, input, frame } = await viewportEditor({
    main,
    answers: {
      "render.pick": () => ({ entity: lid, sceneId: "left/Lid" }),
      "render.pick_rect": () => ({
        entities: [
          { entity: lid, sceneId: "left/Lid" },
          { entity: inner, sceneId: "left/Crate" },
        ],
      }),
    },
  });
  await input(...click(picture));
  await frame();
  await frame();
  expect((await agent.call("editor.state")).selection).toEqual({
    entities: ["left"],
    active: "left",
  });
  const layer = (name: string) =>
    lastOf(of("render.set_highlight").filter((p) => p.layer === name))?.entities;
  expect(layer("selection")).toEqual(["left", inner, lid]);
  expect(layer("active")).toEqual(["left", inner, lid]);

  await agent.call("editor.run_command", { id: "selection.none" });
  await input(pointer("down", [400, 200]), pointer("move", [500, 260], { buttons: 1 }));
  await input(pointer("up", [500, 260]));
  await frame();
  expect((await agent.call("editor.state")).selection).toEqual({
    entities: ["left"],
    active: "left",
  });
});

test("a double-click inside a Scene Instance drills in to the Entity hit; clicks inside then select it, until a click outside or Escape", async () => {
  const main = await crateMain();
  main.world.spawn([SceneId, "floor"]);
  main.step(0);
  const mainClient = createInspectionClient(serveInspection(main));
  const entity = async (sceneId: string) =>
    (await mainClient.call("world.get_components", { entity: sceneId, components: [] })).entity;
  const [inner, lid, floor] = [
    await entity("left/Crate"),
    await entity("left/Lid"),
    await entity("floor"),
  ];
  let hit: unknown = { entity: lid, sceneId: "left/Lid" };
  const { agent, input, frame } = await viewportEditor({
    main,
    answers: { "render.pick": () => hit },
  });
  const selected = async () => {
    await frame();
    await frame();
    return (await agent.call("editor.state")).selection.entities;
  };
  await input(...click(picture));
  expect(await selected()).toEqual(["left"]);
  await input(...click(picture));
  expect(await selected()).toEqual(["left/Lid"]);

  hit = { entity: inner, sceneId: "left/Crate" };
  await input(...click([700, 300]));
  expect(await selected()).toEqual(["left/Crate"]);

  hit = { entity: floor, sceneId: "floor" };
  await input(...click([800, 300]));
  expect(await selected()).toEqual(["floor"]);
  hit = { entity: lid, sceneId: "left/Lid" };
  await input(...click([700, 300]));
  expect(await selected()).toEqual(["left"]);

  await input(...click([700, 300]));
  expect(await selected()).toEqual(["left/Lid"]);
  await input({ kind: "key", key: "Escape" });
  await input(...click([600, 500]));
  expect(await selected()).toEqual(["left"]);
});

test("Escape and Alt+A in the Viewport clear the Selection, and Ctrl+A selects every Entity", async () => {
  const main = await crateMain();
  const { agent, input } = await viewportEditor({ main });
  await input(...click(picture));
  await input({ kind: "key", key: "a", code: "KeyA", modifiers: CTRL });
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect((await agent.call("editor.state")).selection.entities).toEqual(["left"]);
  await input({ kind: "key", key: "Escape" });
  expect((await agent.call("editor.state")).selection.entities).toEqual([]);
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: ["left"] } });
  await input({ kind: "key", key: "a", code: "KeyA", modifiers: ALT });
  expect((await agent.call("editor.state")).selection.entities).toEqual([]);
});

/** A color main draws into its linear target, to 4 decimals. */
const rounded = (color: unknown) => (color as Optional<number[]>)?.map((v) => Number(v.toFixed(4)));

test("the Selection is outlined in the Viewport's Windows in the selection color, its Active Entity in the active color, both linear", async () => {
  const { agent, of, frame } = await viewportEditor();
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: ["a", "b"] } });
  await frame();
  const layer = (name: string) =>
    lastOf(of("render.set_highlight").filter((p) => p.layer === name));
  expect(layer("selection")).toMatchObject({
    entities: ["a", "b"],
    layer: "selection",
    order: 1,
    windows: ["main"],
  });
  // Glacier's sRGB selection (0.953, 0.511, 0.113) and active (1, 0.735, 0.413), decoded.
  expect(rounded(layer("selection")?.color)).toEqual([0.8962, 0.2247, 0.0121, 1]);
  expect(layer("active")).toMatchObject({ entities: ["b"], order: 2 });
  expect(rounded(layer("active")?.color)).toEqual([1, 0.4998, 0.1425, 1]);

  await agent.call("editor.run_command", { id: "viewport.toggle-outline" });
  await frame();
  expect(layer("selection")?.entities).toEqual([]);
});

test("the pointer resting on the picture outlines what is under it in the hover color", async () => {
  const { of, input, frame } = await viewportEditor({
    answers: { "render.pick": () => ({ entity: 9, sceneId: "lamp" }) },
  });
  await input(pointer("move", picture));
  await frame();
  await frame();
  const hover = lastOf(of("render.set_highlight").filter((p) => p.layer === "hover"));
  expect(hover).toMatchObject({ entities: [9], layer: "hover", order: 0, windows: ["main"] });
  // Linear RGB; the alpha stays straight.
  expect(rounded(hover?.color)).toEqual([0.8962, 0.2247, 0.0121, 0.5]);
});

test("the pointer resting inside a Scene Instance outlines the whole instance, as a click would select it", async () => {
  const main = await crateMain();
  const mainClient = createInspectionClient(serveInspection(main));
  const entity = async (sceneId: string) =>
    (await mainClient.call("world.get_components", { entity: sceneId, components: [] })).entity;
  const [left, inner, lid] = [
    await entity("left"),
    await entity("left/Crate"),
    await entity("left/Lid"),
  ];
  const { of, input, frame } = await viewportEditor({
    main,
    answers: { "render.pick": () => ({ entity: lid, sceneId: "left/Lid" }) },
  });
  await input(pointer("move", picture));
  await frame();
  await frame();
  expect(lastOf(of("render.set_highlight").filter((p) => p.layer === "hover"))?.entities).toEqual([
    left,
    inner,
    lid,
  ]);
});

test("the Editor starts on the camera main shows and sends main a View Override only once it moves", async () => {
  const { agent, of, input } = await viewportEditor();
  expect(of("render.set_view_override")).toEqual([]);
  const camera = (await agent.call("editor.state")).viewports[0]?.camera;
  expect(camera?.transform.translation.map((v) => Math.round(v * 1000) / 1000)).toEqual([0, 2, 5]);
  expect(camera?.projection).toMatchObject({ kind: "perspective" });

  // A wheel tick in the picture's middle dollies a tenth of the way to the pivot 10 m ahead.
  await input({ kind: "wheel", x: 770, y: (PICTURE_TOP + PICTURE_BOTTOM) / 2, dy: -1 });
  const sent = lastOf(of("render.set_view_override")) as {
    window: string;
    override: { transform: { translation: number[] } };
  };
  expect(sent.window).toBe("main");
  expect(sent.override.transform.translation[2]).toBeCloseTo(4);
});

test("a wheel tick dollies toward the point under the pointer, not the middle of the picture", async () => {
  const { agent, input } = await viewportEditor();
  const camera = async () => (await agent.call("editor.state")).viewports[0]?.camera;
  // Right of and above the middle of the picture, which spans x 268–1272 and y 72–652.
  await input({ kind: "wheel", x: 1100, y: 150, dy: -1 });
  const [x = 0, y = 0, z = 0] = (await camera())?.transform.translation ?? [];
  expect(x).toBeGreaterThan(0.1);
  expect(y).toBeGreaterThan(2.05);
  expect(z).toBeLessThan(5);
  // Its rotation stays: only the zoom moved it.
  expect((await camera())?.transform.rotation.map((r) => Math.round(r * 1e6) / 1e6)).toEqual([
    0, 0, 0, 1,
  ]);
});

test("the right button looks around and, held, W flies ahead; the Viewport's Shortcuts wait meanwhile", async () => {
  const { agent, input, frame } = await viewportEditor();
  const camera = async () => (await agent.call("editor.state")).viewports[0]?.camera;
  await input(pointer("down", picture, { button: 2 }));
  await input(pointer("move", picture, { buttons: 2, dx: -100, dy: 0 }));
  // Turning left about +Y: the rotation's y component grows.
  expect((await camera())?.transform.rotation[1]).toBeGreaterThan(0.1);

  await input({ kind: "key", key: "w", code: "KeyW" });
  const before = (await camera())?.transform.translation ?? [];
  await frame();
  const after = (await camera())?.transform.translation ?? [];
  expect(Math.hypot(...after.map((v, i) => v - (before[i] ?? 0)))).toBeCloseTo(4 / 60);
  expect((await agent.call("editor.state")).tool).toBe("move");

  await input(
    { kind: "key", key: "w", code: "KeyW", phase: "up" },
    pointer("up", picture, { button: 2 }),
  );
});

test("the speed the wheel sets while flying is written to settings.toml's [viewport] when the flight ends", async () => {
  const writes: unknown[] = [];
  const preferences: UserPreferenceStore = {
    readSettings: async () => ({ viewport: { cameraSpeed: 5 } }),
    writeSetting: async (...args) => writes.push(args) > 0,
    writeSettings: async () => true,
    listThemes: async () => [],
    writeTheme: async () => "",
    deleteTheme: async () => {},
  };
  const { agent, input, frame } = await viewportEditor({ preferences });
  await frame();
  const speed = async () => (await agent.call("editor.state")).viewports[0]?.camera?.speed;
  expect(await speed()).toBe(5);
  await input(pointer("down", picture, { button: 2 }));
  await input({ kind: "wheel", x: picture[0], y: picture[1], dy: -1 });
  expect(writes).toEqual([]);
  await input(pointer("up", picture, { button: 2 }));
  expect(await speed()).toBeCloseTo(6);
  expect(writes).toEqual([["viewport", "cameraSpeed", 5 * 1.2]]);
});

test("Alt and a drag orbit about the middle of the Selection's box, at the distance the camera is from it", async () => {
  const { agent, input, frame } = await viewportEditor({
    answers: { "render.bounds": () => ({ min: [1, 1, -1], max: [3, 3, 1] }) },
  });
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: ["cube"] } });
  await frame();
  const to = (dx: number) => [picture[0] + dx, picture[1]] as const;
  await input(pointer("down", picture, { modifiers: ALT }));
  await input(pointer("move", to(40), { buttons: 1, dx: 40, modifiers: ALT }));
  await input(pointer("move", to(80), { buttons: 1, dx: 40, modifiers: ALT }));
  await input(pointer("up", to(80), { modifiers: ALT }));
  const camera = (await agent.call("editor.state")).viewports[0]?.camera;
  const [x = 0, y = 0, z = 0] = camera?.transform.translation ?? [];
  // From (0, 2, 5), the box's middle (2, 2, 0) is the square root of 29 away, and stays so.
  expect(Math.hypot(x - 2, y - 2, z)).toBeCloseTo(Math.sqrt(29));
  expect(camera?.distance).toBeCloseTo(Math.sqrt(29));
  expect(x).not.toBeCloseTo(0);
});

test("viewport.frame-selection frames the box render.bounds gives for the Selection", async () => {
  const { agent, of } = await viewportEditor({
    answers: { "render.bounds": () => ({ min: [-1, -1, -1], max: [1, 1, 1] }) },
  });
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: ["cube"] } });
  await agent.call("editor.run_command", { id: "viewport.frame-selection" });
  expect(lastOf(of("render.bounds"))).toEqual({ entities: ["cube"] });
  const camera = (await agent.call("editor.state")).viewports[0]?.camera;
  // The camera looks down -Z, so the box's center is straight ahead at the fitting distance.
  const distance = Math.sqrt(3) / Math.sin(Math.PI / 8);
  expect(camera?.transform.translation[2]).toBeCloseTo(distance);
  expect(camera?.distance).toBeCloseTo(distance);
});

test("a preset view looks along its axis orthographically, Perspective brings the camera back, and the compass picks one", async () => {
  const { agent, find, of, input, frame } = await viewportEditor();
  await agent.call("editor.run_command", { id: "viewport.view-top" });
  await frame();
  expect((await agent.call("editor.state")).viewports[0]?.camera).toMatchObject({
    view: "top",
    projection: { kind: "orthographic" },
  });
  await agent.call("editor.run_command", { id: "viewport.view", args: { view: "perspective" } });
  await frame();
  const camera = (await agent.call("editor.state")).viewports[0]?.camera;
  expect(camera?.projection.kind).toBe("perspective");
  expect(camera?.transform.translation.map((v) => Math.round(v * 1000) / 1000)).toEqual([0, 2, 5]);

  const y = await find("button", "Top View");
  await input(...click([y.rect.x + y.rect.width / 2, y.rect.y + y.rect.height / 2]));
  expect((await agent.call("editor.state")).viewports[0]?.camera?.view).toBe("top");
  expect(lastOf(of("render.set_view_override"))).toMatchObject({
    override: { projection: { kind: "orthographic" } },
  });
});

test("dragging the compass orbits the camera about its pivot, and the axis pressed is no click", async () => {
  const { agent, find, input } = await viewportEditor();
  const camera = async () => (await agent.call("editor.state")).viewports[0]?.camera;
  const pivotBefore = await camera();
  const axis = await find("button", "Top View");
  const from = [axis.rect.x + axis.rect.width / 2, axis.rect.y + axis.rect.height / 2] as const;
  const to = [from[0] + 40, from[1]] as const;
  await input(pointer("down", from));
  await input(pointer("move", to, { buttons: 1 }));
  await input(pointer("up", to));
  const after = await camera();
  expect(after?.view).toBeNull();
  expect(after?.projection.kind).toBe("perspective");
  // Turning about +Y: the rotation's y component moved off 0, at the same distance from the pivot.
  expect(Math.abs(after?.transform.rotation[1] ?? 0)).toBeGreaterThan(0.05);
  expect(after?.distance).toBeCloseTo(pivotBefore?.distance ?? 0);
});

test("the View Mode and the ground grid of main's Window follow the Display group's commands", async () => {
  const { agent, of, tree, frame } = await viewportEditor();
  expect(of("render.set_grid")).toEqual([{ window: "main", grid: { plane: "xz" } }]);
  await agent.call("editor.run_command", { id: "viewport.toggle-grid" });
  await agent.call("editor.run_command", { id: "viewport.view-mode", args: { mode: "wireframe" } });
  await frame();
  expect(lastOf(of("render.set_grid"))).toEqual({ window: "main", grid: null });
  expect(lastOf(of("render.set_view_mode"))).toEqual({ window: "main", mode: "wireframe" });
  const label = tree.paintList.find((e) => e.id.endsWith("/view-mode/label"));
  expect(label?.node.text?.content).toBe("Wireframe");
});

/** The Editor's stats as main shows them: each message's lines, and its Window. */
const statsOf = async ({ mainClient }: Pick<Viewport, "mainClient">) =>
  (await mainClient.call("screen.read", {})).messages.map((m) => [m.window, ...m.text.split("\n")]);

test("the stats are one screen message of main's Window with its frame rate, CPU and GPU time, until Show Stats clears it", async () => {
  const editor = await viewportEditor({
    answers: {
      // The CPU time is the mean wall time of the Steps since the last read.
      "perf.profiles": ({ since = 0 }) => ({
        cursor: (since as number) + 2,
        profiles: [
          { step: since, frame: 0, startMs: 0, wallMs: 1.5, schedules: [] },
          { step: (since as number) + 1, frame: 0, startMs: 2, wallMs: 2.5, schedules: [] },
        ],
      }),
    },
  });
  const { agent, frame, mainClient } = editor;
  await frame();
  expect(await statsOf(editor)).toEqual([["main", "60 fps · 16.7 ms", "CPU 2.0 ms", "GPU 9.8 ms"]]);
  expect((await mainClient.call("screen.read", {})).messages[0]).toMatchObject({
    key: "editor.viewport.stats",
    remaining: null,
  });
  await agent.call("editor.run_command", { id: "viewport.toggle-stats" });
  await frame();
  expect(await statsOf(editor)).toEqual([]);
  // Another client's messages stay.
  await mainClient.call("screen.print", { text: "mine" });
  await agent.call("editor.run_command", { id: "viewport.toggle-stats" });
  await frame();
  await frame();
  expect(await statsOf(editor)).toEqual([
    ["main", expect.any(String), expect.any(String), expect.any(String)],
    [undefined, "mine"],
  ]);
});

test("the stats show in the focused cell alone", async () => {
  const editor = await viewportEditor();
  const { agent, find, input, frame, editor: app } = editor;
  await agent.call("editor.run_command", { id: "viewport.cells", args: { count: 2 } });
  for (let i = 0; i < 3; i++) await frame();
  expect((await statsOf(editor)).map(([window]) => window)).toEqual(["main"]);
  const label = await find("button", "Top · Lit");
  await input(...click([label.rect.x + 4, label.rect.y + 4]));
  // The stats are read again a quarter second later.
  app.step(0.3);
  for (let i = 0; i < 3; i++) await frame();
  expect((await statsOf(editor)).map(([window]) => window)).toEqual(["viewport-2"]);
});

test("the stats of a paused App that only they redraw read Idle and are not printed again", async () => {
  let fps = 60;
  const editor = await viewportEditor({
    answers: {
      "render.frame_stats": () => ({ completedFps: fps, tier: 2 }),
      "app.info": () => ({ paused: true }),
    },
  });
  const { of, frame, editor: app } = editor;
  const read = async () => {
    app.step(0.3);
    for (let i = 0; i < 3; i++) await frame();
    return (await statsOf(editor))[0]?.[1];
  };
  // Something else redraws it 60 times a second.
  expect(await read()).toBe("60 fps · 16.7 ms");
  fps = 4;
  expect(await read()).toBe("Idle");
  const printed = of("screen.print").length;
  for (fps of [3, 2, 0]) expect(await read()).toBe("Idle");
  expect(of("screen.print")).toHaveLength(printed);
});

test("screen messages go below the tool groups and above the compass of each cell", async () => {
  const { of } = await viewportEditor();
  expect(of("render.set_screen_layout")).toEqual([
    { window: "main", scale: 1, inset: { top: 8 + 32 + 8, bottom: 8 + 64 + 8 } },
  ]);
});

test("the Upscaler Unavailable marker follows what viewport.upscaling asks of main", async () => {
  let enabled = false;
  const { agent, frame, nodes } = await viewportEditor({
    answers: {
      "render.view_info": () => ({
        views: [
          {
            id: "camera-1",
            window: "main",
            view: sceneView,
            projection: sceneProjection,
            upscaler: { backend: "none", renderScale: 1 },
          },
        ],
        windows: [{ id: "main", upscaling: { enabled, backend: "fsr3" } }],
      }),
      "render.set_upscaling": (params) => {
        enabled = params.enabled === true;
        return {};
      },
    },
  });
  const marked = async () => {
    await frame();
    return (await nodes()).some((n) => n.name === "Upscaler Unavailable");
  };
  expect(await marked()).toBe(false);
  const ask = (on: boolean) =>
    agent.call("editor.run_command", { id: "viewport.upscaling", args: { enabled: on } });
  await ask(true);
  expect(await marked()).toBe(true);
  await ask(false);
  expect(await marked()).toBe(false);
});

test("a software adapter shows a warning marker before the Display group", async () => {
  const { find } = await viewportEditor({
    answers: {
      "render.device_info": () => ({
        adapter: { description: "llvmpipe", device: "", fallback: true },
        backend: "vulkan",
        tier: 1,
      }),
    },
  });
  const marker = await find("button", "Software Rendering");
  const display = await find("toolbar", "Display");
  expect(marker.rect.x).toBeLessThan(display.rect.x);
});

test("a narrow Viewport folds Space and Snapping into a More button, and a narrower one folds Camera and Display too", async () => {
  const narrow = await viewportEditor({ width: 1100 });
  const names = async (editor: typeof narrow) =>
    (await editor.nodes()).filter((n) => n.role === "toolbar" && n.rect.x > 200).map((n) => n.name);
  expect(await names(narrow)).toEqual(["Tools", "Camera", "Display"]);
  expect((await narrow.find("button", "More")).rect.y).toBe(PICTURE_TOP + 12);

  const narrower = await viewportEditor({ width: 1000 });
  expect(await names(narrower)).toEqual(["Tools", "Display"]);
  expect((await narrower.nodes()).filter((n) => n.name === "More")).toHaveLength(2);
});

test("splitting the Viewport adds main's viewport-2 Window as a second cell, labelled until it is clicked", async () => {
  const { agent, of, find, input, frame } = await viewportEditor();
  await agent.call("editor.run_command", { id: "viewport.cells", args: { count: 2 } });
  await frame();
  await frame();
  expect(of("render.add_window")).toEqual([
    { window: "viewport-2", width: expect.any(Number), height: PICTURE_HEIGHT },
  ]);
  expect(lastOf(of("render.set_highlight"))?.windows).toEqual(["main", "viewport-2"]);
  const label = await find("button", "Top · Lit");
  await input(...click([label.rect.x + 4, label.rect.y + 4]));
  expect((await agent.call("editor.state")).focusedCell).toBe(1);
  expect((await agent.call("editor.state")).viewports.map((v) => v.window)).toEqual([
    "main",
    "viewport-2",
  ]);

  await agent.call("editor.run_command", { id: "viewport.cells", args: { count: 1 } });
  await frame();
  expect(lastOf(of("render.set_enabled"))).toEqual({ window: "viewport-2", enabled: false });
});

test("viewport.set-camera poses the camera of a cell as an agent gives it", async () => {
  const { agent, of, frame } = await viewportEditor();
  await agent.call("editor.run_command", {
    id: "viewport.set-camera",
    args: { translation: [1, 2, 3], rotation: [0, 0, 0, 1], fovY: 1 },
  });
  await frame();
  expect(lastOf(of("render.set_view_override"))).toMatchObject({
    window: "main",
    override: {
      transform: { translation: [1, 2, 3] },
      projection: { kind: "perspective", fovY: 1 },
    },
  });
});

test("the Editor reads main's camera again until main has rendered a View of its main Window", async () => {
  let rendered = false;
  const { agent, editor, frame } = await viewportEditor({
    answers: {
      "render.view_info": () => ({
        views: rendered
          ? [{ id: "camera-1", window: "main", view: sceneView, projection: sceneProjection }]
          : [],
        windows: [],
      }),
    },
  });
  expect((await agent.call("editor.state")).viewports[0]?.camera).toBeNull();
  rendered = true;
  // A quarter second later.
  editor.step(0.25);
  await frame();
  expect((await agent.call("editor.state")).viewports[0]?.camera).not.toBeNull();
});

test("the stats read Idle while main renders no frames", async () => {
  const editor = await viewportEditor({
    answers: { "render.frame_stats": () => ({ completedFps: 0, tier: 2 }) },
  });
  await editor.frame();
  expect(await statsOf(editor)).toEqual([["main", "Idle"]]);
});

/** An Editor with the Move tool on a cube at (0, 2, 0), straight ahead of main's camera 5 m away. */
async function cubeSelected(answers: Partial<Answers> = {}) {
  const editor = await viewportEditor({ answers });
  await editor.mainClient.call("world.spawn_entity", {
    sceneId: "cube",
    components: { "icicle.Transform": { translation: [0, 2, 0] } },
  });
  await editor.agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["cube"] },
  });
  await editor.frame();
  await editor.frame();
  const translation = async () =>
    (
      (await editor.mainClient.call("world.get_components", { entity: "cube" })).components[
        "icicle.Transform"
      ] as { translation: number[] }
    ).translation;
  return { ...editor, translation };
}
/** The cube's center in the window: the middle of main's picture, x 268–1272. */
const cubeAt = [770, (PICTURE_TOP + PICTURE_BOTTOM) / 2] as const;
/** Meters a pixel spans 5 m away on the picture. */
const METERS_PER_PIXEL = (2 * 5 * Math.tan(Math.PI / 8)) / PICTURE_HEIGHT;

test("the Editor starts on the Move tool and draws its Gizmo on the selected entity in main's Window", async () => {
  const { agent, of, frame } = await cubeSelected();
  expect((await agent.call("editor.state")).tool).toBe("move");
  const layer = lastOf(of("render.debug_draw"));
  expect(layer).toMatchObject({ layer: "editor.gizmo:main", windows: ["main"] });
  const shapes = layer?.shapes as { kind: string; color: number[] }[];
  // The X and Y arrows in their axis colors; Z points away from the camera, along its view.
  for (const axis of ["x", "y"] as const) {
    expect(
      shapes.some((s) => s.kind === "mesh" && s.color.join() === glacier.color.gizmo[axis].join()),
    ).toBe(true);
  }

  await agent.call("editor.run_command", { id: "tool.select" });
  await frame();
  expect(lastOf(of("render.debug_draw"))?.shapes).toBeNull();
});

test("the arrow under the pointer draws in the hover color", async () => {
  const { of, input, frame } = await cubeSelected();
  await input(pointer("move", [cubeAt[0] + 60, cubeAt[1]]));
  await frame();
  const shapes = lastOf(of("render.debug_draw"))?.shapes as { kind: string; color: number[] }[];
  const hover = glacier.color.gizmo.hover.join();
  expect(shapes.filter((s) => s.kind === "polyline" && s.color.join() === hover)).toHaveLength(1);
});

test("dragging the X arrow writes main at most once a frame and is one Undo Group, Move, that undo takes back", async () => {
  const { agent, of, input, frame, translation } = await cubeSelected();
  const writes = () => of("world.apply").length;
  const before = writes();
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]]));
  await input(
    pointer("move", [cubeAt[0] + 100, cubeAt[1] + 10], { buttons: 1 }),
    pointer("move", [cubeAt[0] + 160, cubeAt[1] + 20], { buttons: 1 }),
  );
  await frame();
  expect(writes() - before).toBe(1);
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1] + 20]));
  await frame();
  const [x, y, z] = await translation();
  expect(x).toBeCloseTo(100 * METERS_PER_PIXEL, 2);
  expect([y, z]).toEqual([2, 0]);
  expect((await agent.call("editor.state")).undo).toMatchObject({ depth: 1, undoLabel: "Move" });
  // The press on the Gizmo selects nothing else.
  expect((await agent.call("editor.state")).selection).toEqual({
    entities: ["cube"],
    active: "cube",
  });

  await agent.call("editor.run_command", { id: "edit.undo" });
  expect(await translation()).toEqual([0, 2, 0]);
});

test("Esc during a Gizmo drag puts the entity back and leaves no Undo Group", async () => {
  const { agent, input, frame, translation } = await cubeSelected();
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]]));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1 }));
  await frame();
  expect((await translation())[0]).toBeGreaterThan(0.5);
  await input({ kind: "key", key: "Escape", code: "Escape" });
  await frame();
  expect(await translation()).toEqual([0, 2, 0]);
  expect((await agent.call("editor.state")).undo.depth).toBe(0);
});

test("the Center pivot puts the Gizmo at the middle of the box render.bounds gives for the Selection", async () => {
  const editor = await viewportEditor({
    answers: { "render.bounds": () => ({ min: [1, 1, -1], max: [3, 3, 1] }) },
  });
  const { mainClient, agent, frame, of } = editor;
  await mainClient.call("world.spawn_entity", {
    sceneId: "cube",
    components: { "icicle.Transform": { translation: [0, 2, 0] } },
  });
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: ["cube"] } });
  await frame();
  await frame();
  await frame();
  expect(lastOf(of("render.bounds"))).toEqual({ entities: ["cube"] });
  const shapes = lastOf(of("render.debug_draw"))?.shapes as {
    kind: string;
    closed?: boolean;
    points: number[][];
  }[];
  // The Move Gizmo's center square, the one closed outline in the view's plane.
  const square = shapes.find((s) => s.kind === "polyline" && s.closed && s.points[0]?.[2] === 0);
  const mean = [0, 1, 2].map(
    (k) => (square?.points ?? []).reduce((sum, p) => sum + (p[k] ?? 0), 0) / 4,
  );
  for (const [k, v] of [2, 2, 0].entries()) expect(mean[k]).toBeCloseTo(v, 5);
});

test("the Gizmo reads the selected entities and their box once a change, not every frame", async () => {
  const { mainClient, agent, frame, of } = await viewportEditor({
    answers: { "render.bounds": () => ({ min: [1, 1, -1], max: [3, 3, 1] }) },
  });
  await mainClient.call("world.spawn_entity", {
    sceneId: "cube",
    components: { "icicle.Transform": { translation: [0, 2, 0] } },
  });
  for (let i = 0; i < 3; i++) await frame();
  await agent.call("editor.run_command", { id: "selection.set", args: { entities: ["cube"] } });
  for (let i = 0; i < 6; i++) await frame();
  expect(of("render.bounds")).toHaveLength(1);
  const reads = of("world.get_components").length;

  await mainClient.call("world.mutate_components", {
    entity: "cube",
    components: { "icicle.Transform": { translation: [0, 3, 0] } },
  });
  for (let i = 0; i < 6; i++) await frame();
  expect(of("render.bounds")).toHaveLength(2);
  expect(of("world.get_components").length).toBeGreaterThan(reads);
  const after = of("world.get_components").length;
  for (let i = 0; i < 6; i++) await frame();
  expect(of("world.get_components")).toHaveLength(after);
});

test("Shift at the start of a Gizmo drag duplicates the Selection and drags the copy, in one Undo Group", async () => {
  const { agent, mainClient, input, frame, translation } = await cubeSelected();
  const shift = { modifiers: InputModifier.Shift };
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]], shift));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1, ...shift }));
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1]], shift));
  await frame();
  await frame();
  expect(await translation()).toEqual([0, 2, 0]);
  const state = await agent.call("editor.state");
  const [copy] = state.selection.entities;
  expect(copy).toMatch(/^cube-\d+$/);
  expect(state.selection).toEqual({ entities: [copy], active: copy });
  const moved = (await mainClient.call("world.get_components", { entity: copy as string }))
    .components["icicle.Transform"] as { translation: number[] };
  expect(moved.translation[0]).toBeCloseTo(100 * METERS_PER_PIXEL, 2);
  expect(state.undo).toMatchObject({ depth: 1, undoLabel: "Move" });

  await agent.call("editor.run_command", { id: "edit.undo" });
  await expect(
    mainClient.call("world.get_components", { entity: copy as string }),
  ).rejects.toThrow();
  expect((await agent.call("editor.state")).selection.entities).toEqual(["cube"]);
});

test("a Shift drag of an Entity without a Scene Id drags its copy, selected by its number", async () => {
  const { agent, mainClient, input, frame } = await cubeSelected();
  const { entity } = await mainClient.call("world.get_components", { entity: "cube" });
  await mainClient.call("world.remove_components", { entity, components: ["icicle.SceneId"] });
  await agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: [`#${entity}`] },
  });
  await frame();
  await frame();
  const shift = { modifiers: InputModifier.Shift };
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]], shift));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1, ...shift }));
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1]], shift));
  await frame();
  await frame();
  const { entities } = await mainClient.call("world.query", { with: ["icicle.Transform"] });
  const xs = entities.map(({ components }) =>
    (components["icicle.Transform"] as { translation: number[] }).translation[0]?.toFixed(2),
  );
  expect(xs.sort()).toEqual(["0.00", (100 * METERS_PER_PIXEL).toFixed(2)]);
  const copy = entities.find((e) => e.entity !== entity)?.entity;
  expect((await agent.call("editor.state")).selection.entities).toEqual([`#${copy}`]);
});

test("Esc during a Shift drag takes the copy back and keeps the Selection", async () => {
  const { agent, mainClient, input, frame } = await cubeSelected();
  const shift = { modifiers: InputModifier.Shift };
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]], shift));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1, ...shift }));
  await frame();
  await input({ kind: "key", key: "Escape", code: "Escape" });
  await frame();
  await frame();
  const state = await agent.call("editor.state");
  expect(state.selection.entities).toEqual(["cube"]);
  expect(state.undo.depth).toBe(0);
  const { entities } = await mainClient.call("world.query", { with: ["icicle.Transform"] });
  expect(entities).toHaveLength(1);
});

test("a Gizmo drag main refuses to write tells of it with one Toast and leaves no Undo Group", async () => {
  const { agent, input, frame, translation } = await cubeSelected({
    "world.apply": () => {
      throw new Error("The World is busy.");
    },
  });
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]]));
  for (const dx of [100, 130, 160]) {
    await input(pointer("move", [cubeAt[0] + dx, cubeAt[1]], { buttons: 1 }));
    await frame();
  }
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1]]));
  await frame();
  expect(await translation()).toEqual([0, 2, 0]);
  const state = await agent.call("editor.state");
  expect(state.undo.depth).toBe(0);
  expect(state.toasts).toMatchObject([
    { kind: "error", text: "Couldn't run Move.", detail: "The World is busy." },
  ]);
});

test("a Shift drag one of whose copies cannot be made tells of it and leaves nothing behind, even if already let go of", async () => {
  const refused = Promise.withResolvers<never>();
  let copies = 0;
  const editor: Awaited<ReturnType<typeof cubeSelected>> = await cubeSelected({
    "world.duplicate": (params) =>
      copies++ === 0 ? editor.mainClient.call("world.duplicate", params as never) : refused.promise,
  });
  const { agent, mainClient, input, frame, translation } = editor;
  await mainClient.call("world.spawn_entity", {
    sceneId: "ball",
    components: { "icicle.Transform": { translation: [0, 2, 0] } },
  });
  await agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["ball", "cube"] },
  });
  await frame();
  await frame();
  const shift = { modifiers: InputModifier.Shift };
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]], shift));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1, ...shift }));
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1]], shift));
  expect((await mainClient.call("world.query", { with: [] })).entities).toHaveLength(3);
  refused.reject(new Error("The World is busy."));
  await frame();
  await frame();
  expect((await mainClient.call("world.query", { with: [] })).entities).toHaveLength(2);
  expect(await translation()).toEqual([0, 2, 0]);
  const state = await agent.call("editor.state");
  expect([state.undo.depth, state.selection.entities]).toEqual([0, ["ball", "cube"]]);
  expect(state.toasts).toMatchObject([{ kind: "error", detail: "The World is busy." }]);
});

test("a right press during a Gizmo drag puts the entity back and leaves no Undo Group", async () => {
  const { agent, input, frame, translation } = await cubeSelected();
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]]));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1 }));
  await frame();
  expect((await translation())[0]).toBeGreaterThan(0.5);
  await input(pointer("down", [cubeAt[0] + 160, cubeAt[1]], { button: 2, buttons: 3 }));
  await frame();
  expect(await translation()).toEqual([0, 2, 0]);
  await input(
    pointer("move", [cubeAt[0] + 200, cubeAt[1]], { buttons: 3 }),
    pointer("up", [cubeAt[0] + 200, cubeAt[1]], { button: 2, buttons: 1 }),
    pointer("up", [cubeAt[0] + 200, cubeAt[1]]),
  );
  await frame();
  expect(await translation()).toEqual([0, 2, 0]);
  const state = await agent.call("editor.state");
  expect(state.undo.depth).toBe(0);
  expect(state.selection.entities).toEqual(["cube"]);
});

test("dragging a parent and its child, both selected, moves the child once, with its parent", async () => {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const { mainClient, agent, input, frame } = await viewportEditor({ main });
  const parent = await mainClient.call("world.spawn_entity", {
    sceneId: "parent",
    components: { "icicle.Transform": { translation: [0, 2, 0] } },
  });
  await mainClient.call("world.spawn_entity", {
    sceneId: "child",
    components: {
      "icicle.Transform": { translation: [1, 0, 0] },
      "icicle.ChildOf": { parent: parent.entity },
    },
  });
  // The parent's GlobalTransform, which the Gizmo reads the child's parent space from.
  main.step(1 / 60);
  await agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["child", "parent"], active: "parent" },
  });
  await agent.call("editor.run_command", { id: "viewport.toggle-pivot", args: { active: true } });
  await frame();
  await frame();
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]]));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1 }));
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1]]));
  await frame();
  const translation = async (entity: string) =>
    (
      (await mainClient.call("world.get_components", { entity })).components[
        "icicle.Transform"
      ] as { translation: number[] }
    ).translation;
  expect((await translation("parent"))[0]).toBeCloseTo(100 * METERS_PER_PIXEL, 2);
  expect(await translation("child")).toEqual([1, 0, 0]);
});

test("a Shift drag of a parent and its child, both selected, copies the parent once and selects both copies", async () => {
  const main = await started(
    createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" }),
  );
  const { mainClient, agent, input, frame } = await viewportEditor({ main });
  const parent = await mainClient.call("world.spawn_entity", {
    sceneId: "parent",
    components: { "icicle.Transform": { translation: [0, 2, 0] } },
  });
  await mainClient.call("world.spawn_entity", {
    sceneId: "child",
    components: {
      "icicle.Transform": { translation: [1, 0, 0] },
      "icicle.ChildOf": { parent: parent.entity },
    },
  });
  main.step(1 / 60);
  await agent.call("editor.run_command", {
    id: "selection.set",
    args: { entities: ["child", "parent"], active: "parent" },
  });
  await agent.call("editor.run_command", { id: "viewport.toggle-pivot", args: { active: true } });
  await frame();
  await frame();
  await input(pointer("down", [cubeAt[0] + 60, cubeAt[1]], { modifiers: SHIFT }));
  await input(pointer("move", [cubeAt[0] + 160, cubeAt[1]], { buttons: 1, modifiers: SHIFT }));
  await input(pointer("up", [cubeAt[0] + 160, cubeAt[1]]));
  await frame();
  await frame();
  const { order } = await mainClient.call("world.hierarchy", {});
  const ids = await Promise.all(
    order.map(
      async (entity) => (await mainClient.call("world.get_components", { entity })).sceneId,
    ),
  );
  expect(ids).toEqual(["parent", "child", "parent-1", "child-1"]);
  expect((await agent.call("editor.state")).selection).toEqual({
    entities: ["child-1", "parent-1"],
    active: "parent-1",
  });
});

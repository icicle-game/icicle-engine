import {
  type App,
  AssetKindKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type ImportContext,
  ImporterKind,
  InputModifier,
  InspectionPlugin,
  type JsonObject,
  type JsonValue,
  memoryAssetSource,
  type Optional,
  parseToml,
  schema,
  serveInspection,
  tomlText,
} from "@icicle-engine/core";
import { UiRuntime, type UiTree } from "@icicle-engine/ui";
import { afterEach, expect, test } from "vitest";
import type { LayoutStore } from "../dock/dock.ts";
import { editorPlugin } from "../editor-plugin.ts";
import type { Locale } from "../i18n/locale.ts";
import { untranslated } from "../i18n/pseudo.ts";
import type { EditorUiNode } from "../protocol.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

const FOUNTAIN = `format = "icicle.vfx@1"

[[emitters]]
name = "jet"
capacity = 256

[emitters.spawn]
rate = 40.0

[emitters.shape]
kind = "cone"

[emitters.update.collision]
mode = "plane"

[emitters.render]
mode = "billboard"
blend = "additive"

[[emitters]]
name = "splash"

[emitters.spawn]
rate = 0.0
subEmitter = { source = 0, trigger = "onCollision", count = 2 }

[[emitters]]
name = "mist"

[emitters.spawn]
rate = 0.0
`;

/**
 * Stands for the render package's VFX Asset Kind: it holds the parsed document, which asset.info
 * shows, and authors JSON as TOML.
 */
const VfxStandIn = definePlugin({
  name: "icicle.vfxStandIn",
  build(app) {
    app.add(AssetKindKind, {
      id: "icicle.vfx",
      extensions: [".vfx.toml"],
      decode: (bytes: Uint8Array) => parseToml(new TextDecoder().decode(bytes)),
      describe: (doc: unknown) => doc as JsonValue,
      author: (json: JsonValue) => new TextEncoder().encode(tomlText(json as JsonObject)),
    });
    app.add(AssetKindKind, {
      id: "icicle.texture",
      decode: (bytes: Uint8Array) => bytes,
    });
    app.add(ImporterKind, {
      id: "icicle.image",
      version: 1,
      extensions: [".png"],
      produces: ["icicle.texture"],
      settings: schema.object({}),
      defaults: {},
      import: async (ctx: ImportContext<unknown>) => ({ "": await ctx.read(ctx.path) }),
    });
  },
});

const flat = (list: readonly EditorUiNode[]): EditorUiNode[] =>
  list.flatMap((n) => [n, ...flat(n.children ?? [])]);

/** A LayoutStore in memory. */
const memoryStore = (): LayoutStore & { text: Optional<string> } => {
  const store = {
    text: undefined as Optional<string>,
    read: async () => store.text,
    write: async (text: string) => {
      store.text = text;
    },
  };
  return store;
};

/**
 * An Editor App in a 1600 x 900 window on the VFX Layout, editing a `main` whose assets hold
 * `vfx/fountain.vfx.toml`; each frame steps both, so main's reloads take effect.
 */
async function vfxEditor(locale?: Locale) {
  const source = memoryAssetSource("game.files", {
    "vfx/fountain.vfx.toml": FOUNTAIN,
    "vfx/other.vfx.toml": FOUNTAIN.replace('"jet"', '"other"'),
    "textures/spark.png": "png",
    "@game/glow.vfx.toml": FOUNTAIN,
  });
  const main = createApp({
    plugins: [
      InspectionPlugin,
      VfxStandIn,
      definePlugin({ name: "game.assets", register: [source] }),
    ],
    mode: "edit",
  });
  apps.push(main);
  await main.start();
  const toMain = serveInspection(main);
  const mainClient = createInspectionClient(toMain);
  const store = memoryStore();
  const editor = createApp({
    plugins: [
      InspectionPlugin,
      editorPlugin({ connect: () => toMain, vfxGraph: store, ...(locale && { locale }) }),
    ],
  });
  apps.push(editor);
  await editor.start();
  const runtime = editor.world.resource(UiRuntime) as UiRuntime;
  const tree = runtime.windowSurface("main")?.tree as UiTree;
  tree.setViewport(1600, 900);
  const agent = createInspectionClient(serveInspection(editor));
  const settle = async (n = 6, dt = 1 / 60) => {
    for (let i = 0; i < n; i++) {
      main.step(dt);
      editor.step(dt);
      tree.layout(runtime.atlas.engine);
      await main.assets.settled();
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  };
  const run = async (id: string, args?: JsonValue) => {
    const r = await agent.call("editor.run_command", { id, ...(args !== undefined && { args }) });
    await settle();
    return r;
  };
  const nodes = async () => flat((await agent.call("editor.ui_tree", {})).nodes);
  const named = async (role: string, name: string) =>
    (await nodes()).filter((n) => n.role === role && n.name === name);
  /** The UI node whose id ends with `suffix`. */
  const byId = async (suffix: string) => {
    const found = (await nodes()).find((n) => n.id.endsWith(suffix));
    if (!found) throw new Error(`No UI node "…${suffix}" in the Editor.`);
    return found;
  };
  /** The cards of the nodes of `kind`, by emitter. */
  const cards = async (kind: string) =>
    (await nodes()).filter((n) => new RegExp(`/node:\\d+:${kind}$`).test(n.id));
  const center = ({ rect }: EditorUiNode) => [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const input = async (...events: readonly object[]) => {
    await agent.call("editor.input", { events: events as never });
    await settle();
  };
  const click = async (node: EditorUiNode, modifiers = 0) => {
    const [x, y] = center(node);
    await input(
      { kind: "pointer", phase: "down", x, y, modifiers },
      { kind: "pointer", phase: "up", x, y, modifiers },
    );
  };
  /** A left drag from `from` to `to` in steps, then the release. */
  const drag = async (from: readonly number[], to: readonly number[], button = 0) => {
    const [x0, y0] = from as [number, number];
    const [x1, y1] = to as [number, number];
    const buttons = 1 << button;
    await input(
      { kind: "pointer", phase: "down", x: x0, y: y0, button },
      { kind: "pointer", phase: "move", x: x0 + (x1 - x0) / 2, y: y0 + (y1 - y0) / 2, buttons },
      { kind: "pointer", phase: "move", x: x1, y: y1, buttons },
      { kind: "pointer", phase: "up", x: x1, y: y1, button },
    );
  };
  const key = (k: string, modifiers = 0) => input({ kind: "key", key: k, modifiers });
  const type = (text: string) => input({ kind: "text", text });
  /** The file as main's Asset Source holds it now. */
  const file = async (path = "vfx/fountain.vfx.toml") =>
    parseToml(new TextDecoder().decode(await source.read(path))) as {
      emitters: (JsonObject & { spawn?: JsonObject; update?: JsonObject })[];
    };
  /** The VFX Effect main runs: asset.info's details of it. */
  const running = async () =>
    (await mainClient.call("asset.info", { ref: "icicle.vfx:vfx/fountain.vfx.toml" })).details as {
      emitters: { spawn: { rate: number } }[];
    };
  await settle();
  await run("layout.apply", { id: "vfx" });
  return {
    editor,
    tree,
    agent,
    mainClient,
    source,
    store,
    settle,
    run,
    nodes,
    named,
    byId,
    cards,
    center,
    input,
    click,
    drag,
    key,
    type,
    file,
    running,
    state: () => agent.call("editor.state"),
  };
}

/** Within a pixel: cards stand on whole pixels. */
const near = (actual: number, expected: number) =>
  expect(Math.abs(actual - expected)).toBeLessThanOrEqual(1);

/** Opens the fountain and frames enough for main to load it and the view to fit it. */
async function fountain(locale?: Locale) {
  const s = await vfxEditor(locale);
  await s.run("vfx.open", { path: "vfx/fountain.vfx.toml" });
  await s.settle(10);
  return s;
}

test("the VFX Graph says no asset is open until vfx.open opens one, then shows a card per stage of each emitter", async () => {
  const s = await vfxEditor();
  expect(await s.named("group", "No VFX asset open.")).toHaveLength(1);
  expect(await s.named("button", "Open from Assets…")).toHaveLength(1);

  await s.run("vfx.open", { path: "vfx/fountain.vfx.toml" });
  await s.settle(10);
  expect(await s.named("group", "No VFX asset open.")).toHaveLength(0);
  expect((await s.cards("spawn")).map((c) => c.name)).toEqual(["Spawn", "Spawn", "Spawn"]);
  expect(await s.cards("output")).toHaveLength(3);
  // Only the jet collides.
  expect(await s.cards("collision")).toHaveLength(1);
  const graph = await s.byId("/vfx-canvas");
  // It opens at 100%, where its text reads, the first emitter's cards in the top left.
  expect((await s.byId("/vfx-canvas/tools/view/zoom")).name).toBe("Zoom");
  expect((await s.nodes()).some((n) => n.name === "100%")).toBe(true);
  const first = (await s.cards("spawn"))[0] as EditorUiNode;
  expect(first.rect.x).toBeGreaterThan(graph.rect.x);
  expect(first.rect.y).toBeGreaterThan(graph.rect.y);
  expect(first.rect.y + first.rect.height).toBeLessThan(graph.rect.y + graph.rect.height);
  // The wire from the jet's collisions into the splash's Spawn ends at a filled pin.
  expect((await s.byId("/node:1:spawn/pin:trigger")).states).toContain("checked");
  expect((await s.byId("/node:2:spawn/pin:trigger")).states).not.toContain("checked");
});

test("a selected node's fields show beside the graph; a typed value writes the file, main runs it at once, and undo writes it back", async () => {
  const s = await fountain();
  expect(await s.named("slider", "Rate")).toHaveLength(0);
  await s.click((await s.cards("spawn"))[0] as EditorUiNode);
  expect((await s.cards("spawn"))[0]?.states).toContain("selected");
  // A press puts the focus in the graph without a focus ring.
  const { states } = await s.byId("/vfx-canvas");
  expect([states.includes("focused"), states.includes("focusVisible")]).toEqual([true, false]);
  await s.click((await s.named("slider", "Rate"))[0] as EditorUiNode);
  await s.type("12");
  await s.key("Enter");
  expect((await s.file()).emitters[0]?.spawn).toMatchObject({ rate: 12 });
  await s.settle();
  expect((await s.running()).emitters[0]?.spawn.rate).toBe(12);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Change Rate", depth: 1 });
  // The card's summary follows.
  expect((await s.nodes()).some((n) => n.name === "12.0/s")).toBe(true);

  await s.run("edit.undo");
  expect((await s.file()).emitters[0]?.spawn).toMatchObject({ rate: 40 });
  await s.settle();
  expect((await s.running()).emitters[0]?.spawn.rate).toBe(40);
  expect((await s.nodes()).some((n) => n.name === "40.0/s")).toBe(true);
});

test("a dragged field previews the effect in main and writes the file once at its end; Esc shows the file again and leaves no Undo Group", async () => {
  const s = await fountain();
  await s.click((await s.cards("spawn"))[0] as EditorUiNode);
  const [x = 0, y = 0] = s.center((await s.named("slider", "Rate"))[0] as EditorUiNode);
  const hold = async () => {
    await s.input({ kind: "pointer", phase: "down", x, y });
    await s.input({ kind: "pointer", phase: "move", x: x + 4, y, buttons: 1 });
    await s.input({ kind: "pointer", phase: "move", x: x + 4, y, dx: 10, dy: 0, buttons: 1 });
    await s.settle();
  };
  await hold();
  expect((await s.running()).emitters[0]?.spawn.rate).toBeGreaterThan(40);
  expect((await s.file()).emitters[0]?.spawn).toMatchObject({ rate: 40 });
  await s.key("Escape");
  await s.input({ kind: "pointer", phase: "up", x: x + 4, y });
  await s.settle();
  expect((await s.running()).emitters[0]?.spawn.rate).toBe(40);
  const { previewed } = await s.mainClient.call("asset.info", {
    ref: "icicle.vfx:vfx/fountain.vfx.toml",
  });
  expect(previewed).toBeUndefined();
  expect((await s.state()).undo.depth).toBe(0);

  await hold();
  await s.input({ kind: "pointer", phase: "up", x: x + 4, y });
  await s.settle();
  expect((await s.file()).emitters[0]?.spawn?.rate).toBeGreaterThan(40);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Change Rate", depth: 1 });
  await s.run("edit.undo");
  expect((await s.file()).emitters[0]?.spawn).toMatchObject({ rate: 40 });
});

test("another asset opened during a drag of a field drops the drag, and nothing is written", async () => {
  const s = await fountain();
  const before = await s.file();
  await s.click((await s.cards("spawn"))[0] as EditorUiNode);
  const [x = 0, y = 0] = s.center((await s.named("slider", "Rate"))[0] as EditorUiNode);
  await s.input({ kind: "pointer", phase: "down", x, y });
  await s.input({ kind: "pointer", phase: "move", x: x + 4, y, buttons: 1 });
  await s.input({ kind: "pointer", phase: "move", x: x + 4, y, dx: 10, dy: 0, buttons: 1 });
  await s.run("vfx.open", { path: "vfx/other.vfx.toml" });
  await s.settle(10);
  await s.input({ kind: "pointer", phase: "up", x: x + 4, y });
  await s.settle();
  expect(await s.file()).toEqual(before);
  expect((await s.running()).emitters[0]?.spawn.rate).toBe(40);
  expect((await s.state()).undo.depth).toBe(0);
});

test("a drag from an event pin to a Spawn's trigger wires a sub-emitter, a drag between wrong pins tells why it can't, and a wire dragged off its trigger goes", async () => {
  const s = await fountain();
  const pin = async (node: string, name: string) =>
    s.center(await s.byId(`/node:${node}/pin:${name}`));
  await s.drag(await pin("0:forces", "death"), await pin("2:spawn", "trigger"));
  expect((await s.file()).emitters[2]?.spawn).toMatchObject({
    subEmitter: { source: 0, trigger: "onDeath" },
  });
  expect((await s.byId("/node:2:spawn/pin:trigger")).states).toContain("checked");
  expect((await s.state()).undo.undoLabel).toBe("Connect");

  await s.drag(await pin("0:shape", "out"), await pin("2:forces", "in"));
  expect((await s.state()).status).toBe("Particle wires follow the emitter's stages.");
  await s.drag(await pin("1:forces", "death"), await pin("0:spawn", "trigger"));
  expect((await s.state()).status).toBe(
    "That wire would make sub-emitters trigger each other in a loop.",
  );
  expect((await s.file()).emitters[0]?.spawn).not.toHaveProperty("subEmitter");

  const [x, y] = await pin("1:spawn", "trigger");
  await s.drag([x as number, y as number], [(x as number) - 60, (y as number) + 50]);
  expect((await s.file()).emitters[1]?.spawn).not.toHaveProperty("subEmitter");
  expect((await s.state()).undo.undoLabel).toBe("Disconnect");
  await s.run("edit.undo");
  expect((await s.file()).emitters[1]?.spawn).toMatchObject({
    subEmitter: { source: 0, trigger: "onCollision", count: 2 },
  });
});

test("Delete takes the selected Collision node off, Tab adds a node picked from a search at the pointer, and a box selects what it touches", async () => {
  const s = await fountain();
  await s.click((await s.cards("collision"))[0] as EditorUiNode);
  await s.key("Delete");
  const deleted = await s.file();
  expect(deleted.emitters[0]?.update).toMatchObject({ collision: { mode: "none" } });
  expect(deleted.emitters[1]?.spawn).not.toHaveProperty("subEmitter");
  expect(await s.cards("collision")).toHaveLength(0);
  // A Shape node is part of its emitter: Delete leaves it.
  await s.click((await s.cards("shape"))[1] as EditorUiNode);
  await s.key("Delete");
  expect(await s.file()).toEqual(deleted);

  const graph = await s.byId("/vfx-canvas");
  const at = { x: graph.rect.x + 200, y: graph.rect.y + graph.rect.height - 60 };
  await s.input({ kind: "pointer", phase: "move", ...at });
  await s.key("Tab");
  expect((await s.state()).focus.popup).toBe("quick-pick");
  await s.type("emitter");
  await s.key("Enter");
  await s.settle(10);
  expect((await s.file()).emitters.map((e) => e.name)).toEqual([
    "jet",
    "splash",
    "mist",
    "emitter_3",
  ]);
  const added = (await s.cards("spawn"))[3] as EditorUiNode;
  expect(added.rect.x).toBeCloseTo(at.x, -1);
  expect(added.rect.y).toBeCloseTo(at.y, -1);

  // A box from left of the first Shape, between the columns, to inside the second Forces.
  const [shape, forces] = [(await s.cards("shape"))[0], (await s.cards("forces"))[1]] as [
    EditorUiNode,
    EditorUiNode,
  ];
  await s.drag([shape.rect.x - 10, shape.rect.y + 4], [forces.rect.x + 4, forces.rect.y + 4]);
  const selected = (await s.nodes()).flatMap((n) =>
    n.states.includes("selected") ? (/\/node:(\d+:\w+)$/.exec(n.id)?.slice(1) ?? []) : [],
  );
  expect(selected.sort()).toEqual(["0:forces", "0:shape", "1:forces", "1:shape"]);
});

test("Ctrl+wheel zooms about the pointer, the wheel and a middle drag pan, and a dragged card stays where it was put", async () => {
  const s = await fountain();
  const rect = async () => ((await s.cards("shape"))[0] as EditorUiNode).rect;
  const before = await rect();
  const at = { x: before.x - 30, y: before.y + 10 };
  await s.input({ kind: "wheel", ...at, dx: 0, dy: -1, modifiers: InputModifier.Control });
  const zoomed = await rect();
  near(zoomed.x - at.x, (before.x - at.x) * 1.1);
  near(zoomed.y - at.y, (before.y - at.y) * 1.1);
  near(zoomed.width, before.width * 1.1);

  await s.input({ kind: "wheel", ...at, dx: 0, dy: 1 });
  expect((await rect()).y).toBeLessThan(zoomed.y);
  const panned = await rect();
  await s.drag([at.x, at.y], [at.x + 40, at.y + 20], 1);
  near((await rect()).x - panned.x, 40);
  near((await rect()).y - panned.y, 20);

  const card = await rect();
  const grab = [card.x + card.width / 2, card.y + card.height / 2];
  await s.drag(grab, [(grab[0] as number) + 30, (grab[1] as number) - 25]);
  near((await rect()).x - card.x, 30);
  near((await rect()).y - card.y, -25);
  // Moving a node changes the layout the Project keeps, not the asset, as one Undo Group.
  expect(Object.keys(parseToml(s.store.text ?? "")["vfx/fountain.vfx.toml"] as object)).toEqual([
    "0:shape",
  ]);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Move Nodes", depth: 1 });
  await s.run("edit.undo");
  near((await rect()).x, card.x);
  near((await rect()).y, card.y);
  await s.run("edit.redo");
  near((await rect()).x - card.x, 30);
});

test("an undone Delete of an emitter puts its moved nodes back where they stood", async () => {
  const s = await fountain();
  const spawn = async (i: number) => ((await s.cards("spawn"))[i] as EditorUiNode).rect;
  const [splash, mist] = [await spawn(1), await spawn(2)];
  const grab = [mist.x + mist.width / 2, mist.y + 8];
  await s.drag(grab, [(grab[0] as number) + 40, (grab[1] as number) + 30]);
  const moved = await spawn(2);
  await s.click((await s.cards("spawn"))[1] as EditorUiNode);
  await s.key("Delete");
  expect((await s.file()).emitters.map((e) => e.name)).toEqual(["jet", "mist"]);
  near((await spawn(1)).x, moved.x);

  await s.run("edit.undo");
  expect((await s.file()).emitters.map((e) => e.name)).toEqual(["jet", "splash", "mist"]);
  near((await spawn(1)).x, splash.x);
  near((await spawn(1)).y, splash.y);
  near((await spawn(2)).x, moved.x);
  near((await spawn(2)).y, moved.y);
});

test("a Delete or an added node whose write fails leaves the nodes where they stand and no Undo Group of their places", async () => {
  const s = await fountain();
  const spawn = async (i: number) => ((await s.cards("spawn"))[i] as EditorUiNode).rect;
  const splash = await spawn(1);
  const grab = [splash.x + splash.width / 2, splash.y + 8];
  await s.drag(grab, [(grab[0] as number) + 40, (grab[1] as number) + 30]);
  const [moved, kept] = [await spawn(1), s.store.text];
  near(moved.x, splash.x + 40);
  const { depth } = (await s.state()).undo;
  s.source.write = () => Promise.reject(new Error("The disk is full."));

  await s.click((await s.cards("spawn"))[0] as EditorUiNode);
  await s.key("Delete");
  await s.settle(10);
  expect((await s.file()).emitters).toHaveLength(3);
  expect(await spawn(1)).toEqual(moved);

  const graph = await s.byId("/vfx-canvas");
  await s.input({ kind: "pointer", phase: "move", x: graph.rect.x + 200, y: graph.rect.y + 300 });
  await s.key("Tab");
  await s.type("emitter");
  await s.key("Enter");
  await s.settle(10);
  expect(await s.cards("spawn")).toHaveLength(3);
  expect(s.store.text).toBe(kept);
  expect((await s.state()).undo.depth).toBe(depth);
});

test("an undone added node leaves no place behind: the next one stands where a new one does", async () => {
  const s = await fountain();
  const graph = await s.byId("/vfx-canvas");
  const wheel = { kind: "wheel", x: graph.rect.x + 1, y: graph.rect.y + 1, dx: 0 };
  await s.input({ ...wheel, dy: 10, modifiers: InputModifier.Control });
  await s.run("vfx.add-node", { node: "emitter" });
  const unplaced = ((await s.cards("spawn"))[3] as EditorUiNode).rect;
  await s.run("edit.undo");
  await s.click((await s.cards("spawn"))[0] as EditorUiNode);
  await s.input({ kind: "pointer", phase: "move", x: graph.rect.x + 500, y: graph.rect.y + 60 });
  await s.key("Tab");
  await s.type("emitter");
  await s.key("Enter");
  await s.settle(10);
  const placed = ((await s.cards("spawn"))[3] as EditorUiNode).rect;
  expect(placed).not.toEqual(unplaced);
  await s.run("edit.undo");
  await s.run("edit.redo");
  expect(((await s.cards("spawn"))[3] as EditorUiNode).rect).toEqual(placed);
  await s.run("edit.undo");
  await s.run("vfx.add-node", { node: "emitter" });
  expect(((await s.cards("spawn"))[3] as EditorUiNode).rect).toEqual(unplaced);
});

test("Open VFX Asset lists the Project's own effects", async () => {
  const s = await vfxEditor();
  await s.agent.call("editor.run_command", { id: "vfx.open", interactive: true });
  await s.settle();
  const listed = (await s.nodes()).filter(
    (n) => n.role === "listitem" && n.id.startsWith("shell/palette/"),
  );
  expect(listed.map((n) => n.name)).toEqual(["fountain, VFX Effect", "other, VFX Effect"]);
});

test("an Output node's fields follow its mode: a ribbon's width, a mesh's reference, and a texture picked from the Project", async () => {
  const s = await fountain();
  // Maximized, the graph shows its Output nodes at 100%.
  await s.run("dock.toggle-maximize", { panel: "vfx-graph" });
  await s.click((await s.cards("output"))[0] as EditorUiNode);
  const field = async (role: string, name: string) =>
    (await s.named(role, name))[0] as EditorUiNode;
  expect(await s.named("slider", "Ribbon Width")).toHaveLength(0);
  const texture = await field("button", "Texture: None, Texture");
  await s.click(texture);
  expect((await s.state()).focus.popup).toBe("quick-pick");
  // It opens below the button that asked, where there is room.
  const box = await s.byId("shell/palette/box");
  expect(box.rect.x).toBe(Math.min(texture.rect.x, 1600 - 8 - box.rect.width));
  await s.click(await field("listitem", "spark, Texture"));
  expect((await s.file()).emitters[0]?.render).toMatchObject({
    texture: "icicle.texture:textures/spark.png",
  });

  const mode = async (to: string) => {
    await s.click((await s.named("button", "Mode")).at(-1) as EditorUiNode);
    await s.click(await field("menuitem", to));
  };
  await mode("ribbon");
  await s.click(await field("slider", "Ribbon Width"));
  await s.type("0.4");
  await s.key("Enter");
  const render = (await s.file()).emitters[0]?.render as { mode: string; ribbon: JsonObject };
  expect(render.mode).toBe("ribbon");
  expect(render.ribbon.width).toBeCloseTo(0.4, 6);
  await mode("mesh");
  expect(await s.named("button", "Mesh: None, Mesh")).toHaveLength(1);
  expect(await s.named("slider", "Ribbon Width")).toHaveLength(0);
});

test("a Forces node edits the local force's center and axis, and its curves and a Spawn's bursts as lists of keys", async () => {
  const s = await fountain();
  // Maximized, the fields beside the graph fit without scrolling.
  await s.run("dock.toggle-maximize", { panel: "vfx-graph" });
  await s.click((await s.cards("forces"))[0] as EditorUiNode);
  expect(await s.named("slider", "Center X")).toHaveLength(0);
  await s.click((await s.named("button", "Local Force"))[0] as EditorUiNode);
  await s.click((await s.named("menuitem", "vortex"))[0] as EditorUiNode);
  await s.click((await s.named("slider", "Axis Z"))[0] as EditorUiNode);
  await s.type("1");
  await s.key("Enter");
  expect((await s.file()).emitters[0]?.update).toMatchObject({
    localForce: { kind: "vortex", axis: [0, 1, 1] },
  });

  await s.click((await s.named("button", "Add Size Key"))[0] as EditorUiNode);
  await s.click((await s.named("button", "Add Size Key"))[0] as EditorUiNode);
  expect((await s.file()).emitters[0]?.update?.sizeOverLife).toEqual([
    [0, 1],
    [1, 1],
  ]);
  await s.click((await s.named("slider", "Size"))[1] as EditorUiNode);
  await s.type("0");
  await s.key("Enter");
  await s.click((await s.named("button", "Add Color Key"))[0] as EditorUiNode);
  expect((await s.file()).emitters[0]?.update).toMatchObject({
    sizeOverLife: [
      [0, 1],
      [1, 0],
    ],
    colorOverLife: [[0, 1, 1, 1, 1]],
  });
  await s.click((await s.named("button", "Remove Size Key"))[0] as EditorUiNode);
  expect((await s.file()).emitters[0]?.update?.sizeOverLife).toEqual([[1, 0]]);

  await s.click((await s.cards("spawn"))[0] as EditorUiNode);
  await s.click((await s.named("button", "Add Burst"))[0] as EditorUiNode);
  expect((await s.file()).emitters[0]?.spawn?.bursts).toEqual([
    { time: 0, count: 10, cycles: 1, interval: 0 },
  ]);
  await s.click((await s.named("slider", "Count"))[0] as EditorUiNode);
  await s.type("24");
  await s.key("Enter");
  expect((await s.file()).emitters[0]?.spawn?.bursts).toEqual([
    { time: 0, count: 24, cycles: 1, interval: 0 },
  ]);
  expect((await s.state()).undo).toMatchObject({ undoLabel: "Change Count" });
});

test("a change another client writes to the open asset shows in the graph, and an undo over it tells of the conflict", async () => {
  const s = await vfxEditor();
  await s.run("assets.open", { path: "vfx/fountain.vfx.toml" });
  await s.settle(10);
  expect(await s.cards("spawn")).toHaveLength(3);
  await s.click((await s.cards("collision"))[0] as EditorUiNode);
  await s.key("Delete");
  const deleted = await s.file();

  await s.mainClient.call("asset.write", {
    path: "vfx/fountain.vfx.toml",
    json: { ...deleted, emitters: [...deleted.emitters, { name: "smoke" }] },
  });
  await s.settle(4, 0.5);
  expect(await s.cards("spawn")).toHaveLength(4);
  expect((await s.nodes()).some((n) => n.name === "smoke")).toBe(true);

  await s.run("edit.undo").catch(() => {});
  expect((await s.file()).emitters).toHaveLength(4);
  expect((await s.state()).toasts.at(-1)?.text).toMatch(/^Couldn't undo Delete/);
});

test("in the pseudo-locale every text of the VFX Graph comes from the catalog or is data", async () => {
  const s = await fountain("en-XA");
  await s.click((await s.cards("output"))[0] as EditorUiNode);
  const panel = s.tree.findKey("vfx-graph")?.node;
  expect(panel).toBeDefined();
  expect(untranslated(panel as never)).toEqual([]);
});

test("the open effect is followed where its file moves, its nodes staying where they were moved to", async () => {
  const s = await fountain();
  const rect = async () => (await s.cards("output"))[0]?.rect;
  const card = (await s.cards("output"))[0] as EditorUiNode;
  const [x, y] = [card.rect.x + 20, card.rect.y + 10];
  await s.drag([x, y], [x + 40, y + 60]);
  const moved = await rect();
  expect(moved?.y).toBe(card.rect.y + 60);
  await s.mainClient.call("asset.assign_ids", {});
  await s.settle(6, 0.1);
  await s.run("assets.rename", { path: "vfx/fountain.vfx.toml", name: "geyser" });
  await s.settle();
  expect(await s.named("button", "geyser, VFX Effect")).toHaveLength(1);
  expect(await rect()).toEqual(moved);
});

test("a texture field takes a pasted path, and tells of text that names no texture", async () => {
  const s = await fountain();
  await s.run("dock.toggle-maximize", { panel: "vfx-graph" });
  await s.click((await s.cards("output"))[0] as EditorUiNode);
  const runtime = s.editor.world.resource(UiRuntime) as UiRuntime;
  const surface = runtime.windowSurface("main");
  const paste = async (text: string) => {
    const field = (await s.nodes()).find((n) => n.name?.startsWith("Texture: ")) as EditorUiNode;
    surface?.copy(text);
    surface?.focus(field.id);
    await s.key("v", 2);
    await s.settle();
    return (await s.state()).status;
  };
  expect(await paste("vfx/other.vfx.toml")).toBe("That isn't a Texture of this project");
  await paste("textures/spark.png");
  expect((await s.file()).emitters[0]?.render).toMatchObject({
    texture: "icicle.texture:textures/spark.png",
  });
  expect(await s.named("button", "Texture: spark, Texture")).toHaveLength(1);
});

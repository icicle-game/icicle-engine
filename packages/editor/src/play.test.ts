import type { JsonObject } from "@icicle-engine/core";
import {
  builtinTheme,
  DEFAULT_THEME_ID,
  resolveDesignTokens,
  type ThemeDefinition,
  UiRuntime,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { projectEditor } from "./project-editor.fixture.ts";
import type { EditorInputEvent } from "./protocol.ts";

const glacier = builtinTheme(DEFAULT_THEME_ID) as ThemeDefinition;

test("play.toggle starts the Play App from main's World, whose frames advance while main's World stays as it was, and stops it again", async () => {
  const h = await projectEditor();
  const before = await h.main.call("world.hash", {});
  await h.run("play.toggle");
  expect(h.play()).toBeDefined();
  expect((await h.state()).play).toBe("running");
  const game = h.endpoint("play");
  expect((await game.call("app.info", {})).mode).toBe("play");
  expect((await game.call("scene.save", {})).scene?.entities.map((e) => e.id)).toEqual(["cube"]);
  await h.playFrames(5);
  expect((await game.call("app.info", {})).frame).toBe(5);
  expect((await h.main.call("world.hash", {})).hash).toBe(before.hash);

  await h.run("play.toggle");
  expect(h.play()).toBeUndefined();
  expect((await h.state()).play).toBe("stopped");
});

test("while playing an agent still reaches main, whose writes stay out of the Play App", async () => {
  const h = await projectEditor();
  await h.run("play.toggle");
  await h.main.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "lamp", components: { "icicle.Transform": {} } }],
  });
  expect(await h.sceneIds()).toEqual(["cube", "lamp"]);
  const game = h.endpoint("play");
  expect((await game.call("scene.save", {})).scene?.entities.map((e) => e.id)).toEqual(["cube"]);
});

test("play.pause pauses the Play App and resumes it; play.step pauses a running one and steps one frame; both wait for Play", async () => {
  const h = await projectEditor();
  const reason = async (id: string) =>
    (await h.agent.call("editor.commands", {})).find((c) => c.id === id)?.disabledReason;
  expect(await reason("play.pause")).toBe("Available while playing");
  expect(await reason("play.step")).toBe("Available while playing");

  await h.run("play.toggle");
  const game = h.endpoint("play");
  await h.run("play.pause");
  expect((await h.state()).play).toBe("paused");
  expect((await game.call("app.info", {})).paused).toBe(true);
  await h.run("play.pause");
  expect((await h.state()).play).toBe("running");
  expect((await game.call("app.info", {})).paused).toBe(false);

  await h.playFrames(2);
  await h.run("play.step");
  expect((await h.state()).play).toBe("paused");
  expect((await game.call("app.info", {})).frame).toBe(3);
  await h.run("play.step");
  expect((await game.call("app.info", {})).frame).toBe(4);
});

test("Play shows paused or running as the Play App is, whichever client paused it, resumed it or made it anew", async () => {
  const h = await projectEditor();
  await h.run("play.toggle");
  const game = h.endpoint("play");
  const shown = async () => {
    await h.frames(10);
    return (await h.state()).play;
  };
  await game.call("app.pause", {});
  expect(await shown()).toBe("paused");
  await game.call("app.resume", {});
  expect(await shown()).toBe("running");
  await h.run("play.pause");
  const host = h.endpoint("main");
  await host.call("host.dispose_app", { appId: "play" });
  await host.call("host.create_app", { appId: "play", mode: "play", sceneFrom: "main" });
  expect(await shown()).toBe("running");
});

test("while playing Undo and Redo are unavailable, and Play's button stops it", async () => {
  const h = await projectEditor();
  await h.run("entity.create-empty");
  await h.run("play.toggle");
  const commands = await h.agent.call("editor.commands", {});
  expect(commands.find((c) => c.id === "edit.undo")?.disabledReason).toBe(
    "Available while not playing",
  );
  expect(commands.find((c) => c.id === "edit.redo")?.disabledReason).toBe(
    "Available while not playing",
  );
  expect(commands.find((c) => c.id === "play.toggle")?.title).toBe("Stop");
  await h.frames();
  expect((await h.find("button", "Stop")).tooltip).toMatchObject({
    shortcut: "F5",
    description: "Return to Edit mode and discard changes made while playing",
  });
});

test("the canUndo and canRedo Context Keys follow the shown World's Undo: Play's while playing, main's again after Stop", async () => {
  const h = await projectEditor();
  await h.run("entity.create-empty");
  expect((await h.state()).context).toMatchObject({ canUndo: true, canRedo: false });
  await h.run("play.toggle");
  expect((await h.state()).context).toMatchObject({ canUndo: false, canRedo: false });
  await h.run("play.toggle");
  expect((await h.state()).context).toMatchObject({ canUndo: true, canRedo: false });
});

test("a Play App that fails to start leaves the Editor in Edit with an error Toast", async () => {
  const h = await projectEditor(
    {},
    {
      "host.create_app": () => {
        throw new Error("The Game threw in its start.");
      },
    },
  );
  await expect(h.run("play.toggle")).rejects.toMatchObject({ kind: "editor.command_failed" });
  const state = await h.state();
  expect(state.play).toBe("stopped");
  expect(state.toasts).toMatchObject([
    { kind: "error", text: "Couldn't run Play.", detail: "The Game threw in its start." },
  ]);
});

test("a Play App the Host dropped behind the Editor's back stops Play", async () => {
  const h = await projectEditor();
  await h.run("play.toggle");
  await h.endpoint("main").call("host.dispose_app", { appId: "play" });
  await h.frames(3);
  expect((await h.state()).play).toBe("stopped");
});

test("while playing the Console shows the Play App's log, and main's again after Stop", async () => {
  const h = await projectEditor();
  await h.run("panel.focus.console");
  await h.run("play.toggle");
  h.play()?.log.write("info", "game", "Jumped.");
  await h.frames(3);
  const rows = async () =>
    (await h.nodes()).filter((n) => n.role === "listitem").map((n) => n.name ?? "");
  expect((await rows()).some((name) => name.includes("Jumped."))).toBe(true);
  await h.run("play.toggle");
  await h.frames(3);
  expect((await rows()).some((name) => name.includes("Jumped."))).toBe(false);
});

test("Play shows in three places: the Play control and its clock, the edge of the Game's and the Viewport's pictures, and the status bar", async () => {
  const h = await projectEditor();
  const t = resolveDesignTokens({ theme: glacier, density: "default", reduceMotion: false });
  const edge = (key: string) => h.tree.findKey(key)?.node.style?.outline;
  expect(edge("viewport-cell-0")).toBeUndefined();
  await h.run("play.toggle");
  await h.playFrames(75);
  await h.frames(8);
  const label = await h.find("group", "Playing · 00:01.2");
  expect(label.rect).toMatchObject({
    x: 800 + 56,
    y: (t.size.header - t.type.body.lineHeight) / 2,
  });
  expect(await h.find("group", "Playing")).toBeDefined();
  expect(h.tree.findKey("play")?.node.style?.background).toEqual(t.color.accent.muted);
  expect(edge("game-picture")).toEqual({
    width: t.stroke.playEdge,
    offset: -t.stroke.playEdge,
    color: t.color.play.running,
  });
  // The tabs showing Play mark it with a neutral dot, so the Play color stays in those places.
  const tabDot = (panel: string) =>
    h.tree.findKey(`tab-${panel}`)?.node.children?.find((c) => c.key === "play")?.style?.background;
  expect(tabDot("hierarchy")).toEqual(t.color.text.secondary);

  await h.run("play.step");
  await h.run("panel.focus.viewport");
  await h.frames(8);
  expect(await h.find("group", "Paused · frame 76")).toBeDefined();
  expect(await h.find("group", "Paused")).toBeDefined();
  expect(edge("viewport-cell-0")).toEqual({
    width: t.stroke.playEdge,
    offset: -t.stroke.playEdge,
    color: t.color.play.paused,
  });
});

/** A camera at (0, 2, 5) looking down -Z: the column-major view matrix only translates. */
const sceneView = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, -2, -5, 1];
const sceneProjection = (() => {
  const [n, f, y] = [0.1, 100, 1 / Math.tan(Math.PI / 8)];
  return [y, 0, 0, 0, 0, y, 0, 0, 0, 0, n / (f - n), -1, 0, 0, (n * f) / (f - n), 0];
})();
/** What the Game Apps' renderers answer, for Apps without a GPU. */
const renderAnswers = (more: Record<string, (params: JsonObject) => unknown> = {}) => ({
  "render.view_info": () => ({
    views: [{ id: "camera-1", window: "main", view: sceneView, projection: sceneProjection }],
    windows: [{ id: "main", upscaling: { enabled: false, backend: "auto" } }],
  }),
  "render.add_window": () => null,
  "render.set_window_size": () => null,
  "render.set_enabled": () => null,
  "render.set_view_override": () => null,
  "render.bounds": () => null,
  "render.pick": () => null,
  ...more,
});

/** An Editor whose Viewport is in front, its camera read from main. */
async function viewportPlay(more?: Record<string, (params: JsonObject) => unknown>) {
  const h = await projectEditor({}, renderAnswers(more));
  await h.run("panel.focus.viewport");
  await h.frames(4);
  const source = () => h.tree.findKey("viewport-cell-0")?.node.image?.source;
  const sentTo = (appId: string, method: string) =>
    h.sent.filter((m) => m.appId === appId && m.method === method).map((m) => m.params);
  const toggle = async () => {
    await h.run("play.toggle");
    await h.run("panel.focus.viewport");
    await h.frames(4);
  };
  return { ...h, source, sentTo, toggle };
}

test("while playing the Viewport shows the Play App's viewport Window from the Editor's camera, main's cells stop drawing, and Stop brings main's camera back", async () => {
  const h = await viewportPlay();
  expect(h.source()).toEqual({ windowTexture: { app: "main", window: "main" } });
  const editing = (await h.state()).viewports;
  expect(editing).toMatchObject([{ app: "main", window: "main" }]);

  await h.toggle();
  expect(h.source()).toEqual({ windowTexture: { app: "play", window: "viewport" } });
  expect((await h.state()).viewports).toEqual([{ ...editing[0], app: "play", window: "viewport" }]);
  expect(h.sentTo("play", "render.add_window")).toMatchObject([{ window: "viewport" }]);
  expect(h.sentTo("main", "render.set_enabled").at(-1)).toEqual({
    window: "main",
    enabled: false,
  });
  await h.run("viewport.set-camera", { translation: [9, 9, 9] });
  await h.frames(2);
  expect(h.sentTo("play", "render.set_view_override").at(-1)).toMatchObject({
    window: "viewport",
    override: { transform: { translation: [9, 9, 9] } },
  });

  await h.toggle();
  expect(h.source()).toEqual({ windowTexture: { app: "main", window: "main" } });
  expect((await h.state()).viewports).toEqual(editing);
  expect(h.sentTo("main", "render.set_enabled").at(-1)).toEqual({ window: "main", enabled: true });
});

/** The middle of the Viewport's picture, or a point `dx` right of it, in the window's pixels. */
const middle = (h: Awaited<ReturnType<typeof viewportPlay>>, dx = 0): [number, number] => {
  const cell = h.tree.findKey("viewport-cell-0");
  if (!cell) throw new Error("No Viewport picture.");
  return [cell.x + cell.width / 2 + dx, cell.y + cell.height / 2];
};
const press = (
  phase: "down" | "move" | "up",
  [x, y]: readonly [number, number],
  extra: { buttons?: number; dx?: number; dy?: number } = {},
): EditorInputEvent => ({
  kind: "pointer",
  phase,
  x,
  y,
  ...extra,
});

test("while playing a click picks the Play App's viewport Window and selects the Play App's Entity, asking main nothing", async () => {
  let hit: unknown = null;
  const h = await viewportPlay({ "render.pick": () => hit });
  await h.toggle();
  const game = h.endpoint("play");
  const { entity } = await game.call("world.spawn_entity", { sceneId: "ball", components: {} });
  hit = { entity, sceneId: "ball" };
  const before = h.sent.length;
  const at = middle(h);
  await h.agent.call("editor.input", { events: [press("down", at), press("up", at)] });
  await h.frames(4);
  expect((await h.state()).selection).toEqual({ entities: ["ball"], active: "ball" });
  const picks = h.sent.slice(before).filter((m) => m.method === "render.pick");
  expect(picks.length).toBeGreaterThan(0);
  expect(picks.map((m) => m.appId)).toEqual(picks.map(() => "play"));
  expect(picks[0]?.params).toMatchObject({ window: "viewport" });
  expect(await h.sceneIds()).toEqual(["cube"]);
});

test("while playing a Gizmo drag moves the Play App's Entity, leaves main and its Undo as they were, and a cancel puts it back", async () => {
  const h = await viewportPlay();
  await h.main.call("world.apply", {
    ops: [
      {
        op: "mutate",
        entity: "cube",
        components: { "icicle.Transform": { translation: [0, 2, 0] } },
      },
    ],
  });
  await h.toggle();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const x = async (client: typeof h.main) =>
    (
      (await client.call("world.get_components", { entity: "cube" })).components[
        "icicle.Transform"
      ] as { translation: number[] }
    ).translation[0] ?? 0;
  const game = h.endpoint("play");
  const drag = async (end: EditorInputEvent) => {
    await h.agent.call("editor.input", { events: [press("down", middle(h, 60))] });
    await h.frames(1);
    await h.agent.call("editor.input", {
      events: [press("move", middle(h, 160), { buttons: 1 })],
    });
    await h.frames(2);
    await h.agent.call("editor.input", { events: [end] });
    await h.frames(3);
  };
  await drag(press("up", middle(h, 160)));
  expect(await x(game)).toBeGreaterThan(0.3);
  expect(await x(h.main)).toBe(0);
  expect((await h.state()).undo.depth).toBe(0);

  const moved = await x(game);
  await drag({ kind: "key", key: "Escape", code: "Escape" });
  expect(await x(game)).toBeCloseTo(moved, 5);
  expect(h.sent.filter((m) => m.method === "world.apply").at(-1)?.appId).toBe("play");
});

test("while playing the Hierarchy and Inspector show the Play App: a runtime Entity picked in the Viewport is its selected row, an Inspector edit writes the Play App only, and Stop gives main back its Selection", async () => {
  let hit: unknown = null;
  const h = await viewportPlay({ "render.pick": () => hit });
  await h.run("selection.set", { entities: ["cube"] });
  const rows = async () =>
    (await h.nodes()).filter((n) => n.role === "treeitem").map((n) => n.name);
  const tabs = async () => (await h.nodes()).filter((n) => n.role === "tab").map((n) => n.name);
  expect(await tabs()).toEqual(expect.arrayContaining(["Hierarchy", "Inspector"]));

  await h.toggle();
  const game = h.endpoint("play");
  const { entity } = await game.call("world.spawn_entity", {
    sceneId: "ball",
    components: { "icicle.Transform": {} },
  });
  await h.frames(4);
  expect(await rows()).toEqual(["cube", "ball"]);
  expect(await tabs()).toEqual(
    expect.arrayContaining(["Hierarchy, showing Play", "Inspector, showing Play"]),
  );

  hit = { entity, sceneId: "ball" };
  const at = middle(h);
  await h.agent.call("editor.input", { events: [press("down", at), press("up", at)] });
  await h.frames(4);
  expect((await h.state()).selection).toEqual({ entities: ["ball"], active: "ball" });
  expect((await h.find("treeitem", "ball")).states).toContain("selected");
  await h.click(await h.find("slider", "Position X"));
  await h.agent.call("editor.input", {
    events: [
      { kind: "text", text: "3" },
      { kind: "key", key: "Enter" },
    ],
  });
  await h.frames(4);
  const ball = await game.call("world.get_components", { entity: "ball" });
  expect((ball.components["icicle.Transform"] as { translation: number[] }).translation[0]).toBe(3);
  expect((await h.state()).undo.depth).toBe(0);

  await h.toggle();
  expect((await h.state()).selection).toEqual({ entities: ["cube"], active: "cube" });
  expect(await rows()).toEqual(["cube"]);
  expect(await tabs()).toEqual(expect.arrayContaining(["Hierarchy", "Inspector"]));
  expect(await h.sceneIds()).toEqual(["cube"]);
  expect((await h.state()).undo.depth).toBe(0);
});

test("Play hides in the Play App the Entities hidden in main's Hierarchy", async () => {
  const h = await viewportPlay({ "render.set_hidden": () => null });
  await h.run("hierarchy.toggle-hidden", { entities: ["cube"] });
  await h.frames(4);
  const inMain = (await h.main.call("world.get_components", { entity: "cube" })).entity;
  expect(h.sentTo("main", "render.set_hidden").at(-1)).toEqual({ entities: [inMain] });

  await h.toggle();
  const game = h.endpoint("play");
  const inPlay = (await game.call("world.get_components", { entity: "cube" })).entity;
  expect(h.sentTo("play", "render.set_hidden").at(-1)).toEqual({ entities: [inPlay] });
});

test("while playing a runtime Entity without a Scene Id is selected by its Entity Id: its row, its Inspector edits and its outline", async () => {
  const h = await viewportPlay({ "render.set_highlight": () => null });
  await h.toggle();
  const game = h.endpoint("play");
  const { entity } = await game.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
  });
  await h.frames(4);
  await h.click(await h.find("treeitem", `Entity ${entity}`));
  expect((await h.state()).selection).toEqual({ entities: [`#${entity}`], active: `#${entity}` });
  expect((await h.find("treeitem", `Entity ${entity}`)).states).toContain("selected");
  expect(h.sentTo("play", "render.set_highlight").at(-1)).toMatchObject({
    layer: "active",
    entities: [entity],
  });

  await h.click(await h.find("slider", "Position X"));
  await h.agent.call("editor.input", {
    events: [
      { kind: "text", text: "3" },
      { kind: "key", key: "Enter" },
    ],
  });
  await h.frames(4);
  const { components } = await game.call("world.get_components", { entity });
  expect((components["icicle.Transform"] as { translation: number[] }).translation[0]).toBe(3);
});

test("an Entity of main selected by its Entity Id is no other one of the Play App, and is selected again after Stop", async () => {
  const h = await projectEditor();
  const { entity } = await h.main.call("world.spawn_entity", { components: {} });
  await h.run("selection.set", { entities: [`#${entity}`, "cube"], active: `#${entity}` });
  await h.run("play.toggle");
  expect((await h.state()).selection).toEqual({ entities: ["cube"], active: "cube" });
  await h.run("play.toggle");
  expect((await h.state()).selection).toEqual({
    entities: [`#${entity}`, "cube"],
    active: `#${entity}`,
  });
});

test("an Inspector locked on an Entity by its number shows no other App's: it is unlocked in Play and locked again after Stop, and a lock made in Play goes with it", async () => {
  const h = await projectEditor();
  const locked = async () => (await h.find("button", "Lock Inspector")).states?.includes("checked");
  const read = (appId: string, entity: number) =>
    h.sent.some(
      (m) => m.appId === appId && m.method === "world.get_components" && m.params.entity === entity,
    );
  const { entity } = await h.main.call("world.spawn_entity", { components: {} });
  await h.run("selection.set", { entities: [`#${entity}`] });
  await h.run("inspector.toggle-lock");
  await h.frames(6);
  expect(read("main", entity)).toBe(true);
  await h.run("play.toggle");
  await h.endpoint("play").call("world.spawn_entity", { components: {} });
  await h.frames(6);
  expect(await locked()).toBeFalsy();
  expect(read("play", entity)).toBe(false);
  await h.run("play.toggle");
  await h.frames(6);
  expect(await locked()).toBe(true);

  await h.run("inspector.toggle-lock");
  await h.run("play.toggle");
  const inPlay = await h.endpoint("play").call("world.spawn_entity", { components: {} });
  await h.frames(6);
  await h.run("selection.set", { entities: [`#${inPlay.entity}`] });
  await h.run("inspector.toggle-lock");
  await h.frames(6);
  expect(await locked()).toBe(true);
  h.sent.length = 0;
  await h.run("play.toggle");
  await h.frames(6);
  expect(await locked()).toBeFalsy();
  expect(read("main", inPlay.entity)).toBe(false);
});

test("an Inspector locked on an Entity by its number and one by its Scene Id stays locked on the latter in Play and in a rebuilt main", async () => {
  const h = await projectEditor();
  const { entity } = await h.main.call("world.spawn_entity", { components: {} });
  await h.run("selection.set", { entities: [`#${entity}`, "cube"] });
  await h.run("inspector.toggle-lock");
  await h.frames(6);
  const title = async () => {
    const { id } = await h.find("textbox", "Name");
    return h.tree.findLayout(id)?.node.textInput?.value;
  };
  await h.run("play.toggle");
  await h.frames(6);
  expect(await title()).toBe("cube");
  await h.run("play.toggle");
  await h.frames(6);
  expect((await h.nodes()).some((n) => n.role === "textbox" && n.name === "Name")).toBe(false);
  await h.rebuildMain();
  await h.frames(6);
  expect(await title()).toBe("cube");
});

test("an Inspector locked on an Entity by its number is unlocked once main is rebuilt, also while playing", async () => {
  const h = await projectEditor();
  const locked = async () => (await h.find("button", "Lock Inspector")).states?.includes("checked");
  const { entity } = await h.main.call("world.spawn_entity", { components: {} });
  const lock = async () => {
    await h.run("selection.set", { entities: [`#${entity}`] });
    await h.run("inspector.toggle-lock");
    await h.frames(6);
    expect(await locked()).toBe(true);
  };
  await lock();
  await h.rebuildMain();
  await h.frames(6);
  expect(await locked()).toBeFalsy();

  await lock();
  await h.run("play.toggle");
  await h.frames(6);
  await h.rebuildMain();
  await h.run("play.toggle");
  await h.frames(6);
  expect(await locked()).toBeFalsy();
});

test("while playing a click in the Viewport selects a runtime Entity without a Scene Id, which leaves the Selection once despawned", async () => {
  let hit: unknown = null;
  const h = await viewportPlay({ "render.pick": () => hit });
  await h.toggle();
  const game = h.endpoint("play");
  const { entity } = await game.call("world.spawn_entity", {
    components: { "icicle.Transform": {} },
  });
  await h.frames(4);
  hit = { entity };
  const at = middle(h);
  await h.agent.call("editor.input", { events: [press("down", at), press("up", at)] });
  await h.frames(4);
  expect((await h.state()).selection).toEqual({ entities: [`#${entity}`], active: `#${entity}` });

  await game.call("world.apply", { ops: [{ op: "despawn", entity }] });
  await h.playFrames(1);
  await h.frames(4);
  expect((await h.state()).selection).toEqual({ entities: [], active: null });
});

test("Play again shows none of the last Play's Entities, not even on its first frame", async () => {
  const h = await viewportPlay();
  const rows = async () =>
    (await h.nodes()).filter((n) => n.role === "treeitem").map((n) => n.name);
  await h.toggle();
  await h.endpoint("play").call("world.spawn_entity", {
    sceneId: "ball",
    components: { "icicle.Transform": {} },
  });
  await h.frames(4);
  expect(await rows()).toEqual(["cube", "ball"]);
  await h.toggle();

  await h.run("play.toggle");
  h.editor.step(1 / 60);
  h.tree.layout((h.editor.world.resource(UiRuntime) as UiRuntime).atlas.engine);
  expect(await rows()).not.toContain("ball");
  await h.frames(4);
  expect(await rows()).toEqual(["cube"]);
});

/** Where the Entity `cube` of an App stands along X. */
const cubeX = async (client: Awaited<ReturnType<typeof viewportPlay>>["main"]) =>
  (
    (await client.call("world.get_components", { entity: "cube" })).components[
      "icicle.Transform"
    ] as { translation: number[] }
  ).translation[0] ?? 0;

/** The cube selected 2 m up, in the middle of the picture, and the pointer holding its X arrow. */
async function gizmoDrag(playing: boolean) {
  const h = await viewportPlay();
  await h.main.call("world.apply", {
    ops: [
      {
        op: "mutate",
        entity: "cube",
        components: { "icicle.Transform": { translation: [0, 2, 0] } },
      },
    ],
  });
  if (playing) await h.toggle();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const input = async (...events: EditorInputEvent[]) => {
    await h.agent.call("editor.input", { events });
    await h.frames(3);
  };
  await input(press("down", middle(h, 60)));
  await input(press("move", middle(h, 160), { buttons: 1 }));
  expect(await cubeX(playing ? h.endpoint("play") : h.main)).toBeGreaterThan(0.3);
  /** The pointer goes on and lets go, as if nothing had happened. */
  const goOn = async () => {
    await input(press("move", middle(h, 260), { buttons: 1 }));
    await input(press("up", middle(h, 260)));
  };
  /** A change of main by a command is an Undo Group of its own and marks the Scene changed. */
  const expectUndoWorks = async () => {
    const { scene, undo } = await h.state();
    expect([scene?.dirty, undo.depth]).toEqual([false, 0]);
    await h.run("entity.create-empty");
    const after = await h.state();
    expect([after.scene?.dirty, after.undo.depth]).toEqual([true, 1]);
    await h.run("edit.undo");
    expect(await h.sceneIds()).toEqual(["cube"]);
  };
  return { ...h, input, goOn, expectUndoWorks };
}

test("Play started during a Gizmo drag cancels it: main's Entity goes back before the Play App is made, and main's Undo works on after Stop", async () => {
  const h = await gizmoDrag(false);
  await h.toggle();
  expect([await cubeX(h.main), await cubeX(h.endpoint("play"))]).toEqual([0, 0]);
  await h.goOn();
  expect([await cubeX(h.main), await cubeX(h.endpoint("play"))]).toEqual([0, 0]);
  await h.run("play.toggle");
  expect((await h.state()).selection.entities).toEqual(["cube"]);
  await h.expectUndoWorks();
});

test("Stop during a Gizmo drag on the Play App ends the drag, and main's Undo works on", async () => {
  const h = await gizmoDrag(true);
  await h.toggle();
  await h.goOn();
  expect(await cubeX(h.main)).toBe(0);
  await h.expectUndoWorks();
});

test("a Play App gone during a Gizmo drag ends the drag, and main's Undo works on", async () => {
  const h = await gizmoDrag(true);
  await h.endpoint("main").call("host.dispose_app", { appId: "play" });
  // The Editor reads the Play clock ten times a second.
  await h.frames(10);
  expect((await h.state()).play).toBe("stopped");
  await h.goOn();
  expect(await cubeX(h.main)).toBe(0);
  await h.expectUndoWorks();
});

test("Play started during a drag of an Inspector field cancels it, and the pointer still held drags nothing on the Play App", async () => {
  const h = await viewportPlay();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(4);
  const { rect } = await h.find("slider", "Position X");
  const at = (dx: number) =>
    [rect.x + rect.width / 2 + dx, rect.y + rect.height / 2] as [number, number];
  const input = async (...events: EditorInputEvent[]) => {
    await h.agent.call("editor.input", { events });
    await h.frames(3);
  };
  await input(press("down", at(0)));
  await input(press("move", at(10), { buttons: 1 }));
  await input(press("move", at(60), { buttons: 1, dx: 50, dy: 0 }));
  expect(await cubeX(h.main)).not.toBe(0);
  await h.run("play.toggle");
  await input(press("move", at(120), { buttons: 1, dx: 60, dy: 0 }), press("up", at(120)));
  expect([await cubeX(h.main), await cubeX(h.endpoint("play"))]).toEqual([0, 0]);
  await h.run("play.toggle");
  expect((await h.state()).scene?.dirty).toBe(false);
  await h.run("entity.create-empty");
  expect((await h.state()).undo.depth).toBe(1);
});

test("a row hidden by its Entity's number is that App's alone: main's keeps to main, the Play App's goes with it", async () => {
  const h = await viewportPlay({ "render.set_hidden": () => null });
  // Both Apps have an Entity of this number.
  const { results } = await h.main.call("world.apply", {
    ops: [{ op: "spawn", components: { "icicle.Transform": {} } }],
  });
  const inMain = results[0]?.entity as number;
  await h.frames(4);
  await h.run("hierarchy.toggle-hidden", { entities: [`#${inMain}`] });
  await h.frames(4);
  expect(h.sentTo("main", "render.set_hidden").at(-1)).toEqual({ entities: [inMain] });

  for (let round = 0; round < 2; round++) {
    await h.toggle();
    await h.frames(4);
    expect(h.sentTo("play", "render.set_hidden").at(-1)).toEqual({ entities: [] });
    await h.run("hierarchy.toggle-hidden", { entities: [`#${inMain}`] });
    await h.frames(4);
    expect(h.sentTo("play", "render.set_hidden").at(-1)).toEqual({ entities: [inMain] });
    await h.toggle();
    await h.frames(4);
    expect(h.sentTo("main", "render.set_hidden").at(-1)).toEqual({ entities: [inMain] });
  }
});

test("a rename in the Play App keeps its row hidden there, and main's hidden once Play stops", async () => {
  const h = await viewportPlay({ "render.set_hidden": () => null });
  await h.run("hierarchy.toggle-hidden", { entities: ["cube"] });
  await h.toggle();
  const game = h.endpoint("play");
  await game.call("world.apply", {
    ops: [{ op: "insert", entity: "cube", components: { "icicle.SceneId": "box" } }],
  });
  await h.run("entity.create-empty");
  await h.frames(4);
  const box = await game.call("world.get_components", { entity: "box", components: [] });
  expect(h.sentTo("play", "render.set_hidden").at(-1)).toEqual({ entities: [box.entity] });
  await h.toggle();
  await h.frames(4);
  expect(await h.run("hierarchy.toggle-hidden", { entities: ["cube"] })).toEqual({
    result: { hidden: [] },
  });
});

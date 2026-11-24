// The test serves a real App to the commands' Session and stands in for the Host and the UI.
import {
  createApp,
  createInspectionClient,
  type Host,
  type HostApp,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { parse } from "smol-toml";
import { createRoot, flush } from "solid-js";
import { expect, onTestFinished, test, vi } from "vitest";
import type { AppSessions, Session } from "./app-sessions.ts";
import { assetBrowser } from "./asset-browser.ts";
import { type LoggedCall, logCalls } from "./call-log.ts";
import {
  type CommandContext,
  type CommandId,
  commandIds,
  createEditorCommands,
  filterCommands,
  type Menu,
  menus,
} from "./editor-commands.ts";
import { entityTree } from "./entity-tree.ts";
import type { GizmoMode } from "./gizmo.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { inspector } from "./inspector.ts";
import { attachKeymap, conflicts, type KeyOverrides, normalize } from "./keymap.ts";
import { defaultViewportLayout } from "./layout.ts";
import { profiler } from "./profiler.ts";
import { renderHidingOf } from "./render-hiding.ts";
import { sceneFile } from "./scene-file.ts";
import { state } from "./state.ts";
import type { Theme } from "./theme/choice.ts";
import { undoStack } from "./undo-stack.ts";
import { type UserFileName, type UserFileStore, userFiles } from "./user-files.ts";
import type { ViewMode } from "./viewport.ts";
import { snapPresets, viewportSettings } from "./viewport-settings.ts";

/** Commands on a Session of a real App, whose calls land in `calls`, beside a stand-in Host. */
async function setUp(more: Partial<CommandContext> = {}) {
  const files = new Map<string, Uint8Array>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    files: {
      read: async (path) => files.get(path) ?? Promise.reject(new Error(`No file ${path}.`)),
      write: async (path, bytes) => void files.set(path, bytes),
      list: async () => [...files.keys()],
    },
  };
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin], host });
  await app.start();
  const calls: LoggedCall[] = [];
  const client = createInspectionClient(logCalls(() => serveInspection(app), calls)());
  const report = vi.fn();
  /** The listener of each subscription the Session holds, by method. */
  const listeners = new Map<string, (result: unknown) => void>();
  const session: Session = {
    client,
    subscribe: (async (method: string, listener: (result: unknown) => void) => {
      listeners.set(method, listener);
      return () => listeners.delete(method);
    }) as Session["subscribe"],
    tree: entityTree(client),
    inspect: inspector(client),
    assets: assetBrowser(client),
    schemas: (await client.call("registry.schema")).components,
    undo: undoStack(client),
    scene: await sceneFile(client, undefined),
    report,
  };
  const play = state<HostApp | undefined>(undefined);
  const apps: AppSessions = {
    apps: () => [play.get()].flatMap((a) => a ?? []),
    shown: () => (play.get() ? "play" : "edit"),
    session: () => session,
    edit: () => session,
    playOutdated: () => false,
    open: vi.fn(),
    play: vi.fn(),
    stop: vi.fn(),
    control: vi.fn(),
    addWindow: vi.fn(),
  };
  const theme = state<Theme>("dark");
  const ctx: CommandContext = {
    apps,
    dock: {
      showPanel: vi.fn(),
      resetLayout: vi.fn(),
      toggleMaximize: vi.fn(),
      maximized: () => false,
      hasActiveGroup: () => true,
      togglePopout: vi.fn(),
      popped: () => false,
      canPopOut: () => true,
    },
    axes: state<"world" | "local">("world"),
    gizmo: state<GizmoMode>("translate"),
    stats: state(false),
    viewMode: state<ViewMode>("lit"),
    viewportLayout: state(defaultViewportLayout),
    viewport: () => undefined,
    console: { entries: () => [], clear: vi.fn(), clearOnPlay: state(true) },
    palette: { open: vi.fn() },
    menuBar: { focus: vi.fn() },
    mac: false,
    keyOverrides: state<KeyOverrides>({}),
    theme: { get: theme.get, choose: vi.fn(async (t: Theme) => theme.set(t)), load: vi.fn() },
    profiler: createRoot((dispose) => {
      onTestFinished(dispose);
      return profiler(apps.session);
    }),
    saveFile: vi.fn(),
    viewportSettings: viewportSettings(
      userFiles({ load: async () => undefined, save: vi.fn() }, report),
    ),
    report,
    ...more,
  };
  const commands = createEditorCommands(ctx);
  /** Runs the command and waits for what it calls. */
  const run = async (id: CommandId) => {
    calls.length = 0;
    await commands.get(id).run();
    return calls.map((c) => c.method);
  };
  const playing = (status: "running" | "paused") =>
    play.set({
      appId: "play",
      mode: "play",
      game: "src/game.ts",
      executor: "single",
      generation: 0,
      instance: "p",
      status,
    });
  return { app, client, session, ctx, commands, calls, run, report, playing, listeners };
}

/** A snap step's title is its kind's, the step its parameter. */
const camelCase = (id: string) =>
  id
    .replace(/^view\.snapStep\.(\w+)\..*$/, "snap.$1.step")
    .split(".")
    .map((part, i) => (i === 0 ? part : (part[0]?.toUpperCase() ?? "") + part.slice(1)))
    .join("");

const reserved = [
  "Escape",
  "Enter",
  "Space",
  "Tab",
  "Shift+Tab",
  "ArrowUp",
  "ArrowDown",
  "ArrowLeft",
  "ArrowRight",
  "Home",
  "End",
  "PageUp",
  "PageDown",
  "F2",
  "Shift+F10",
  "ContextMenu",
];
const textEditing = (mac: boolean) =>
  [
    "Mod+A",
    "Mod+C",
    "Mod+V",
    "Mod+X",
    "Mod+Z",
    "Mod+Shift+Z",
    ...(mac ? [] : ["Mod+Y"]),
    "Mod+Backspace",
    "Mod+Delete",
    "Mod+ArrowLeft",
    "Mod+ArrowRight",
    "Mod+ArrowUp",
    "Mod+ArrowDown",
    "Mod+Home",
    "Mod+End",
  ].map((k) => normalize(k, mac));

/** The Profiler's frame history steps by these keys, and nothing else in its panel moves by them. */
const profilerKeys = ["ArrowLeft", "ArrowRight", "End"];

test.each([false, true])("the default chords leave text editing alone (macOS: %s)", async (mac) => {
  const { commands } = await setUp({ mac });
  expect(conflicts(commands.list, mac)).toEqual([]);
  for (const c of commands.list) {
    for (const chord of commands.chords(c.id)) {
      const panelOwns = c.id.startsWith("profiler.") && profilerKeys.includes(chord);
      if (!panelOwns) expect(reserved, `${c.id} ${chord}`).not.toContain(chord);
      if (c.scope !== "global") continue;
      expect(chord, c.id).toMatch(/^(?:(?:Mod|Ctrl|Alt)\+.*|F(?:[1-9]|1[0-2]))$/);
      expect(textEditing(mac), `${c.id} ${chord}`).not.toContain(chord);
    }
  }
});

test("a command's chords are the user's where they set them, else its defaults on the platform, following each change", async () => {
  const keyOverrides = state<KeyOverrides>({ "scene.save": ["Mod+Alt+S"] });
  const { commands } = await setUp({ keyOverrides });
  expect(commands.chords("scene.save")).toEqual(["Mod+Alt+S"]);
  expect(commands.chords("edit.redo")).toEqual(["Mod+Shift+Z", "Mod+Y"]);
  keyOverrides.set({ "edit.redo": [] });
  expect(commands.chords("scene.save")).toEqual(["Mod+S"]);
  expect(commands.chords("edit.redo")).toEqual([]);
  const mac = await setUp({ mac: true });
  expect(mac.commands.chords("edit.redo")).toEqual(["Mod+Shift+Z"]);
});

test("each command's title is the message keyed by its id in camelCase, and each such message has its command", async () => {
  const { commands } = await setUp();
  expect([...new Set(commands.list.map((c) => camelCase(c.id)))].sort()).toEqual(
    Object.keys(enUS.commands).sort(),
  );
  expect(commands.get("scene.saveAs").title(enUS)).toBe("Save Scene As…");
});

test("each command id has its command, one per panel shows it, one per View Mode, split and camera preset sets it, and an id with none does not compile", async () => {
  const { commands } = await setUp();
  expect(commands.list.map((c) => c.id).sort()).toEqual(
    [
      ...commandIds,
      "view.showPanel.tree",
      "view.showPanel.viewport",
      "view.showPanel.inspector",
      "view.showPanel.assets",
      "view.showPanel.console",
      "view.showPanel.profiler",
      "view.mode.lit",
      "view.mode.unlit",
      "view.mode.lighting",
      "view.mode.wireframe",
      "view.mode.litWireframe",
      "view.mode.normals",
      "view.mode.depth",
      "view.mode.instances",
      "view.split.1",
      "view.split.2",
      "view.split.4",
      "view.camera.perspective",
      "view.camera.top",
      "view.camera.front",
      "view.camera.right",
      "theme.system",
      "theme.dark",
      "theme.light",
      "gizmo.none",
      "gizmo.translate",
      "gizmo.rotate",
      "gizmo.scale",
      ...(["translate", "rotate", "scale"] as const).flatMap((kind) =>
        snapPresets[kind].map((v) => `view.snapStep.${kind}.${v}`),
      ),
    ].sort(),
  );
  // @ts-expect-error: no command has this id.
  expect(() => commands.get("scene.nothing")).toThrow();
  // @ts-expect-error: menus hold command ids alone.
  const menu: Menu = { id: "file", title: () => "", items: ["scene.nothing"] };
  expect(menu.items).toHaveLength(1);
});

test("the palette finds commands by every word of the query in their menu, title or id", async () => {
  const { commands } = await setUp({ pickScene: async () => undefined });
  const found = (query: string) =>
    filterCommands(commands.list, query, enUS, "en-US").map((f) => f.label);
  expect(found("view ENT")).toEqual(["View: Entities"]);
  expect(found("scene.save")).toEqual(["File: Save Scene", "File: Save Scene As…"]);
  expect(found("run")).toEqual(["Run: Run", "Run: Pause", "Run: Step"]);
  expect(found("")).toHaveLength(commands.list.filter((c) => c.visible?.() ?? true).length);
});

test("the palette ranks labels that start with the query first, then keeps the list's order", async () => {
  const { commands } = await setUp();
  const found = filterCommands(commands.list, "focus", enUS, "en-US").map((f) => f.label);
  expect(found).toEqual(["Focus Menu Bar", "View: Focus Selection"]);
});

test("the palette lists neither hidden commands nor a Shell's commands without one", async () => {
  const { commands } = await setUp();
  const found = filterCommands(commands.list, "", enUS, "en-US").map((f) => f.command.id);
  expect(found).not.toContain("scene.open");
  expect(found).not.toContain("help.toggleDevTools");
});

test("a command runs only while it is enabled, and what goes wrong is reported", async () => {
  const { commands, ctx, report } = await setUp();
  commands.execute("view.maximizePanel");
  expect(ctx.dock.toggleMaximize).toHaveBeenCalledOnce();
  commands.execute("edit.undo");
  await vi.waitFor(() => expect(report).not.toHaveBeenCalled());

  const failing = vi.fn(() => {
    throw new Error("no layout");
  });
  const { commands: broken, report: reported } = await setUp({
    dock: { ...ctx.dock, resetLayout: failing },
  });
  broken.execute("view.resetLayout");
  await vi.waitFor(() => expect(reported).toHaveBeenCalledWith(new Error("no layout")));
});

test("a disabled command does not run", async () => {
  const { commands, ctx } = await setUp({
    dock: {
      showPanel: vi.fn(),
      resetLayout: vi.fn(),
      toggleMaximize: vi.fn(),
      maximized: () => false,
      hasActiveGroup: () => false,
      togglePopout: vi.fn(),
      popped: () => false,
      canPopOut: () => false,
    },
  });
  expect(commands.get("view.maximizePanel").enabled?.()).toBe(false);
  commands.execute("view.maximizePanel");
  expect(ctx.dock.toggleMaximize).not.toHaveBeenCalled();
});

test("commands reach the World through Inspection Methods alone", async () => {
  const { commands, run, session } = await setUp({
    pickScene: async () => ({ path: "scenes/a.scene.json" }),
  });
  expect(await run("entity.spawn")).toEqual(["world.apply", "world.get_components"]);
  expect(session.inspect.selected()?.sceneId).toBe("Transform-1");
  expect(await run("entity.despawn")).toEqual(["world.apply"]);
  expect(commands.get("edit.undo").enabled?.()).toBe(true);
  expect(await run("edit.undo")).toEqual(["world.apply"]);
  expect(await run("edit.redo")).toEqual(["world.apply"]);
  // An untitled Scene asks for a file to save to.
  expect(await run("scene.save")).toEqual(["scene.save", "world.hash"]);
  expect(session.scene.path()).toBe("scenes/a.scene.json");
  expect(await run("scene.new")).toEqual(["scene.load", "world.hash"]);
  expect(commands.get("edit.undo").enabled?.()).toBe(false);
});

test("Save with no Scene file and no way to pick one is disabled", async () => {
  const { commands } = await setUp();
  expect(commands.get("scene.save").enabled?.()).toBe(false);
  expect(commands.get("scene.saveAs").visible?.()).toBe(false);
});

test("a Scene file picked outside the Project is reported, not saved to", async () => {
  const { commands, report, calls } = await setUp({
    pickScene: async () => ({ outside: "/tmp/a.scene.json" }),
  });
  calls.length = 0;
  commands.execute("scene.saveAs");
  await vi.waitFor(() =>
    expect(report).toHaveBeenCalledWith(new Error("/tmp/a.scene.json is outside the Project.")),
  );
  expect(calls).toEqual([]);
});

test("Run plays the Edit World and stops it again, its title following", async () => {
  const { commands, ctx, playing } = await setUp();
  const toggle = commands.get("run.toggle");
  expect(toggle.title(enUS)).toBe("Run");
  await toggle.run();
  expect(ctx.apps.play).toHaveBeenCalledOnce();
  playing("running");
  expect(toggle.title(enUS)).toBe("Stop");
  await toggle.run();
  expect(ctx.apps.stop).toHaveBeenCalledOnce();
});

test("while Run or Stop is under way, Run is busy and every run command is disabled", async () => {
  const { commands, ctx, playing } = await setUp();
  let started!: () => void;
  vi.mocked(ctx.apps.play).mockReturnValue(new Promise<void>((resolve) => (started = resolve)));
  const ids = ["run.toggle", "run.togglePause", "run.step"] as const;
  const enabled = () => ids.map((id) => commands.get(id).enabled?.() ?? true);
  const toggle = commands.get("run.toggle");
  expect(toggle.busy?.()).toBe(false);
  commands.execute("run.toggle");
  playing("paused");
  expect(toggle.busy?.()).toBe(true);
  expect(enabled()).toEqual([false, false, false]);
  commands.execute("run.toggle");
  expect(ctx.apps.play).toHaveBeenCalledOnce();
  expect(ctx.apps.stop).not.toHaveBeenCalled();
  started();
  await vi.waitFor(() => expect(toggle.busy?.()).toBe(false));
  expect(enabled()).toEqual([true, true, true]);
});

test("Pause pauses the Play App's Driver and resumes it; Step steps it only while paused", async () => {
  const { commands, ctx, playing } = await setUp();
  const pause = commands.get("run.togglePause");
  expect(pause.enabled?.()).toBe(false);
  playing("running");
  expect(commands.get("run.step").enabled?.()).toBe(false);
  await pause.run();
  expect(ctx.apps.control).toHaveBeenLastCalledWith("app.pause");
  playing("paused");
  expect(pause.title(enUS)).toBe("Resume");
  await pause.run();
  expect(ctx.apps.control).toHaveBeenLastCalledWith("app.resume");
  await commands.get("run.step").run();
  expect(ctx.apps.control).toHaveBeenLastCalledWith("app.step");
});

test("Duplicate copies the Selection's subtree as one Undo Group and selects the copy", async () => {
  const { client, session, run } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "icicle.Transform": {} }, sceneId: "crate-1" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "crate-1" } }, sceneId: "lid" },
    ],
  });
  await session.tree.load();
  await session.inspect.select("crate-1");

  const methods = await run("entity.duplicate");
  // Copying is the engine's: one call, then the read that shows the copy in the Inspector.
  expect(methods).toEqual(["world.duplicate", "world.get_components"]);
  expect(session.inspect.selected()?.sceneId).toBe("crate-2");
  const lid = await client.call("world.get_components", { entity: "lid-1" });
  const copy = await client.call("world.get_components", { entity: "crate-2" });
  expect(lid.components["icicle.ChildOf"]).toEqual({ parent: copy.entity });

  await session.undo.undo();
  await expect(client.call("world.get_components", { entity: "crate-2" })).rejects.toThrow();
  await expect(client.call("world.get_components", { entity: "lid-1" })).rejects.toThrow();
});

test("Duplicate copies each selected subtree as one Undo Group and selects the copies", async () => {
  const { client, session, run } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "crate" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "crate" } }, sceneId: "lid" },
      { op: "spawn", components: {}, sceneId: "barrel" },
      { op: "spawn", components: {}, sceneId: "lamp" },
    ],
  });
  await session.tree.load();
  await session.inspect.select(["crate", "lid", "barrel", "lamp"]);

  const methods = await run("entity.duplicate");
  // The lid is copied with the crate, not again on its own.
  expect(methods.filter((m) => m === "world.duplicate")).toHaveLength(3);
  expect(session.inspect.selection().map((e) => e.sceneId)).toEqual([
    "crate-1",
    "barrel-1",
    "lamp-1",
  ]);
  expect(session.inspect.selected()?.sceneId).toBe("lamp-1");

  await session.undo.undo();
  for (const copy of ["crate-1", "lid-1", "barrel-1", "lamp-1"])
    await expect(client.call("world.get_components", { entity: copy })).rejects.toThrow();
  expect(session.undo.undoable()).toBe(false);
});

test("Delete despawns only the selected Entities no selected ancestor takes with it, as one Undo Group", async () => {
  const { client, session, run, calls } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "crate" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "crate" } }, sceneId: "lid" },
      { op: "spawn", components: {}, sceneId: "barrel" },
    ],
  });
  await session.tree.load();
  await session.inspect.select(["lid", "crate", "barrel"]);
  const before = await client.call("world.hash");

  expect(await run("entity.despawn")).toEqual(["world.apply"]);
  expect(calls[0]?.params).toEqual({
    ops: [
      { op: "despawn", entity: "crate" },
      { op: "despawn", entity: "barrel" },
    ],
  });

  await session.undo.undo();
  expect(await client.call("world.hash")).toEqual(before);
});

test("the panel and layout commands work the Dock, the Gizmo axes and the Console", async () => {
  const { commands, ctx } = await setUp({
    console: { entries: () => ["a"], clear: vi.fn(), clearOnPlay: state(true) },
  });
  commands.execute("view.showPanel.inspector");
  expect(ctx.dock.showPanel).toHaveBeenCalledWith("inspector");
  expect(commands.get("view.localAxes").checked?.()).toBe(false);
  commands.execute("view.localAxes");
  expect(ctx.axes.get()).toBe("local");
  expect(commands.get("view.localAxes").checked?.()).toBe(true);
  commands.execute("console.clear");
  expect(ctx.console.clear).toHaveBeenCalledOnce();
  commands.execute("palette.open");
  expect(ctx.palette.open).toHaveBeenCalledOnce();
});

test("Pop Out pops the active group out or returns it, and says why a group with a viewport stays", async () => {
  const popped = state(false);
  const canvas = state(false);
  const { commands, ctx } = await setUp();
  const { commands: popout } = await setUp({
    dock: { ...ctx.dock, popped: popped.get, canPopOut: () => !canvas.get() },
  });
  const command = popout.get("view.popOut");
  expect(command.title(enUS)).toBe("Pop Out to New Window");
  popout.execute("view.popOut");
  expect(ctx.dock.togglePopout).toHaveBeenCalledOnce();
  popped.set(true);
  expect(command.title(enUS)).toBe("Return to Main Window");

  canvas.set(true);
  expect(command.enabled?.()).toBe(false);
  expect(command.disabledReason?.(enUS)).toBe("Panels showing a viewport stay in the main window.");
  popout.execute("view.popOut");
  expect(ctx.dock.togglePopout).toHaveBeenCalledOnce();
  expect(commands.get("view.popOut").enabled?.()).toBe(true);
});

test("the theme commands choose the theme, one checked at a time, from the View menu", async () => {
  const { commands, ctx } = await setUp();
  const ids = ["theme.system", "theme.dark", "theme.light"] as const;
  const checked = () => ids.filter((id) => commands.get(id).checked?.());
  expect(ids.map((id) => commands.get(id).radio)).toEqual([true, true, true]);
  expect(ids.map((id) => commands.get(id).keys)).toEqual([undefined, undefined, undefined]);
  expect(menus.find((m) => m.id === "view")?.items.slice(-4)).toEqual(["-", ...ids]);
  expect(checked()).toEqual(["theme.dark"]);
  commands.execute("theme.light");
  expect(ctx.theme.choose).toHaveBeenLastCalledWith("light");
  expect(checked()).toEqual(["theme.light"]);
  commands.execute("theme.system");
  expect(checked()).toEqual(["theme.system"]);
});

test("Clear Console on Play toggles whether the Console is cleared as Play starts, and shows checked while on", async () => {
  const { commands, ctx } = await setUp();
  const clearOnPlay = commands.get("console.clearOnPlay");
  expect(clearOnPlay.title(enUS)).toBe("Clear Console on Play");
  expect(clearOnPlay.checked?.()).toBe(true);
  commands.execute("console.clearOnPlay");
  expect(ctx.console.clearOnPlay.get()).toBe(false);
  expect(clearOnPlay.checked?.()).toBe(false);
});

test("Q, W, E and R pick one Gizmo mode of four with focus in the viewport, in Edit and in Play, but not in a text field", async () => {
  const { commands, ctx, playing } = await setUp();
  document.body.innerHTML = `
    <div data-panel="viewport"><canvas id="canvas" tabindex="0"></canvas></div>
    <section data-panel="tree"><input id="name" type="text"></section>`;
  const detach = attachKeymap(document, commands, false, () => "edit");
  const press = (id: string, key: string) => {
    const target = document.getElementById(id) as HTMLElement;
    target.focus();
    target.dispatchEvent(
      new KeyboardEvent("keydown", { key, code: `Key${key}`, bubbles: true, cancelable: true }),
    );
  };
  const ids = ["gizmo.none", "gizmo.translate", "gizmo.rotate", "gizmo.scale"] as const;
  const checked = () => ids.filter((id) => commands.get(id).checked?.());
  try {
    expect(ids.map((id) => commands.get(id).radio)).toEqual([true, true, true, true]);
    for (const [key, id] of [
      ["E", "gizmo.rotate"],
      ["R", "gizmo.scale"],
      ["Q", "gizmo.none"],
      ["W", "gizmo.translate"],
    ] as const) {
      press("canvas", key.toLowerCase());
      await vi.waitFor(() => expect(checked()).toEqual([id]));
    }
    press("name", "e");
    await Promise.resolve();
    expect(ctx.gizmo.get()).toBe("translate");
    playing("paused");
    expect(ids.map((id) => commands.get(id).enabled?.() ?? true)).toEqual([true, true, true, true]);
    commands.execute("gizmo.scale");
    await vi.waitFor(() => expect(ctx.gizmo.get()).toBe("scale"));
  } finally {
    detach();
  }
});

/** User files in memory, beside the viewport's settings over them, not yet read. */
function settingsFiles(files: Partial<Record<UserFileName, string>> = {}) {
  const store: UserFileStore = {
    load: async (name) => files[name],
    save: async (name, text) => {
      files[name] = text;
    },
  };
  return { files, settings: viewportSettings(userFiles(store, vi.fn())) };
}

test("Snap and Ground Grid start off and on, and each toggle is kept in settings.toml's [viewport]", async () => {
  const { files, settings } = settingsFiles();
  const { commands } = await setUp({ viewportSettings: settings });
  await settings.load();
  const [snap, grid] = [commands.get("view.snap"), commands.get("view.grid")];
  expect([snap.title(enUS), grid.title(enUS)]).toEqual(["Snap", "Ground Grid"]);
  expect([snap.checked?.(), grid.checked?.()]).toEqual([false, true]);

  await snap.run();
  await grid.run();
  expect([snap.checked?.(), grid.checked?.()]).toEqual([true, false]);
  expect(parse(files["settings.toml"] ?? "")).toEqual({
    viewport: { grid: false, snap: { enabled: true } },
  });
});

test("a snap step picked from its menu is the one checked and is kept in settings.toml, the rest of the file as it was; a step the file has that the menu lacks checks none and still snaps", async () => {
  const { files, settings } = settingsFiles({
    "settings.toml": [
      'theme = "light"',
      "[viewport.snap]",
      "enabled = true",
      "translate = 0.5",
      "rotate = 7",
      "scale = -1",
      'later = "kept"',
    ].join("\n"),
  });
  const { commands } = await setUp({ viewportSettings: settings });
  await settings.load();
  const checked = (kind: keyof typeof snapPresets) =>
    snapPresets[kind].filter((v) =>
      commands.get(`view.snapStep.${kind}.${v}` as CommandId).checked?.(),
    );
  // A step that is no step at all is the default's.
  expect(settings.steps()).toEqual({ translate: 0.5, rotate: 7, scale: 0.1 });
  expect([checked("translate"), checked("rotate"), checked("scale")]).toEqual([[0.5], [], [0.1]]);
  const thirty = commands.get("view.snapStep.rotate.30");
  expect(thirty.radio).toBe(true);
  expect(thirty.title(enUS)).toBe("Rotate by 30°");
  expect(commands.get("view.snapStep.translate.0.25").title(enUS)).toBe("Move by 0.25 m");
  expect(commands.get("view.snapStep.scale.0.05").title(enUS)).toBe("Scale by 0.05");

  await thirty.run();
  expect(checked("rotate")).toEqual([30]);
  expect(settings.steps().rotate).toBe(30);
  expect(parse(files["settings.toml"] ?? "")).toEqual({
    theme: "light",
    viewport: { snap: { enabled: true, translate: 0.5, rotate: 30, scale: -1, later: "kept" } },
  });
});

test("Statistics toggles the viewport's statistics, in Edit and in Play alike", async () => {
  const { commands, ctx, playing } = await setUp();
  const stats = commands.get("view.stats");
  expect(stats.checked?.()).toBe(false);
  commands.execute("view.stats");
  expect(ctx.stats.get()).toBe(true);
  expect(stats.checked?.()).toBe(true);
  playing("running");
  expect(stats.enabled?.() ?? true).toBe(true);
  commands.execute("view.stats");
  expect(ctx.stats.get()).toBe(false);
});

test("H hides the Selection and shows it again, Shift+H isolates it until pressed again, Alt+H shows all; none touch the World", async () => {
  const { client, session, commands, calls, playing } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "crate" },
      { op: "spawn", components: {}, sceneId: "barrel" },
    ],
  });
  const hiding = renderHidingOf(session.undo);
  const ids = ["view.toggleHidden", "view.toggleIsolate", "view.showAll"] as const;
  const [hide, isolate] = ids.map((id) => commands.get(id));
  const enabled = () => ids.map((id) => commands.get(id).enabled?.() ?? true);
  expect(ids.map((id) => commands.get(id).keys)).toEqual([["H"], ["Shift+H"], ["Alt+H"]]);
  expect(enabled()).toEqual([false, false, false]);
  await session.inspect.select("crate");
  expect(enabled()).toEqual([true, true, false]);
  expect(hide?.title(enUS)).toBe("Hide Selection");
  calls.length = 0;

  commands.execute("view.toggleHidden");
  expect([...hiding.hidden()]).toEqual(["crate"]);
  expect(hide?.title(enUS)).toBe("Show Selection");
  expect(enabled()).toEqual([true, true, true]);
  commands.execute("view.toggleHidden");
  expect(hiding.hidden().size).toBe(0);

  expect(isolate?.checked?.()).toBe(false);
  commands.execute("view.toggleIsolate");
  expect([...(hiding.isolated() ?? [])]).toEqual(["crate"]);
  expect(isolate?.checked?.()).toBe(true);
  // Pressed again, it ends the isolation whatever is selected.
  await session.inspect.select(undefined);
  expect(enabled()).toEqual([false, true, true]);
  commands.execute("view.toggleIsolate");
  expect(hiding.isolated()).toBeUndefined();

  await session.inspect.select("barrel");
  commands.execute("view.toggleHidden");
  commands.execute("view.toggleIsolate");
  commands.execute("view.showAll");
  expect([hiding.hidden().size, hiding.isolated()]).toEqual([0, undefined]);
  // The selecting reads the Entity; hiding calls nothing.
  expect(calls.map((c) => c.method)).toEqual(["world.get_components"]);

  commands.execute("view.toggleHidden");
  playing("running");
  expect(enabled()).toEqual([false, false, false]);
  expect(hide?.disabledReason?.(enUS)).toBe(enUS.shell.editModeOnly);
});

test("H hides every selected Entity, or shows them all once all are hidden; Shift+H isolates them together", async () => {
  const { client, session, commands } = await setUp();
  await client.call("world.apply", {
    ops: ["crate", "barrel", "lamp"].map((sceneId) => ({
      op: "spawn" as const,
      components: {},
      sceneId,
    })),
  });
  const hiding = renderHidingOf(session.undo);
  hiding.toggle("barrel");
  await session.inspect.select(["crate", "barrel"]);
  expect(commands.get("view.toggleHidden").title(enUS)).toBe("Hide Selection");

  commands.execute("view.toggleHidden");
  expect([...hiding.hidden()].sort()).toEqual(["barrel", "crate"]);
  expect(commands.get("view.toggleHidden").title(enUS)).toBe("Show Selection");
  commands.execute("view.toggleHidden");
  expect(hiding.hidden().size).toBe(0);

  commands.execute("view.toggleIsolate");
  expect([...(hiding.isolated() ?? [])]).toEqual(["crate", "barrel"]);
});

test("a new Scene shows every Entity again", async () => {
  const { session, run } = await setUp();
  const hiding = renderHidingOf(session.undo);
  hiding.toggle("crate");
  hiding.isolate(["barrel"]);
  await run("scene.new");
  expect([hiding.hidden().size, hiding.isolated()]).toEqual([0, undefined]);
});

test("the Profiler's commands record, follow the latest frame, step through frames and clear them; ←, → and End work only with focus in the Profiler", async () => {
  const { commands, ctx, listeners } = await setUp();
  const p = ctx.profiler;
  const enabled = (id: CommandId) => commands.get(id).enabled?.() ?? true;
  const record = commands.get("profiler.toggleRecord");
  const frameIds = [
    "profiler.toggleLive",
    "profiler.previousFrame",
    "profiler.nextFrame",
    "profiler.latestFrame",
    "profiler.clear",
  ] as const;
  expect(record.title(enUS)).toBe("Record");
  expect(record.checked?.()).toBe(false);
  expect(frameIds.map(enabled)).toEqual([false, false, false, false, false]);

  commands.execute("profiler.toggleRecord");
  flush();
  await vi.waitFor(() => expect([...listeners.keys()]).toContain("render.gpu_profiles"));
  expect(record.checked?.()).toBe(true);
  expect(record.title(enUS)).toBe("Stop Recording");
  listeners.get("perf.profiles")?.({
    cursor: 3,
    profiles: [0, 1, 2].map((step) => ({ step, frame: 0, startMs: 0, wallMs: 1, schedules: [] })),
  });
  expect(p.selected()).toBe(2);
  expect(commands.get("profiler.toggleLive").checked?.()).toBe(true);
  expect(frameIds.map(enabled)).toEqual([true, true, false, true, true]);

  document.body.innerHTML = `
    <div data-panel="profiler"><button id="in"></button></div>
    <div data-panel="tree"><button id="out"></button></div>`;
  const detach = attachKeymap(document, commands, false, () => "edit");
  onTestFinished(detach);
  const press = (id: string, key: string) => {
    const target = document.getElementById(id) as HTMLElement;
    target.focus();
    target.dispatchEvent(new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true }));
    flush();
  };
  press("out", "ArrowLeft");
  expect([p.selected(), p.live.get()]).toEqual([2, true]);
  press("in", "ArrowLeft");
  expect([p.selected(), p.live.get()]).toEqual([1, false]);
  expect(enabled("profiler.nextFrame")).toBe(true);
  press("in", "ArrowLeft");
  expect(p.selected()).toBe(0);
  expect(enabled("profiler.previousFrame")).toBe(false);
  press("in", "ArrowRight");
  expect(p.selected()).toBe(1);
  press("in", "End");
  expect([p.selected(), p.live.get()]).toEqual([2, true]);

  commands.execute("profiler.toggleLive");
  flush();
  expect([p.selected(), p.live.get()]).toEqual([2, false]);
  commands.execute("profiler.clear");
  flush();
  expect(p.frames()).toEqual([]);
  expect(frameIds.map(enabled)).toEqual([false, false, false, false, false]);
});

test("Export Chrome Trace saves the recorded frames as Chrome Trace JSON named by the shown App, once there are frames", async () => {
  const saveFile = vi.fn<(name: string, data: Blob) => void>();
  const { commands, ctx, listeners, playing } = await setUp({ saveFile });
  const exporting = commands.get("profiler.export");
  expect(exporting.title(enUS)).toBe("Export Chrome Trace…");
  expect(exporting.enabled?.()).toBe(false);
  commands.execute("profiler.toggleRecord");
  flush();
  await vi.waitFor(() => expect([...listeners.keys()]).toContain("perf.profiles"));
  const profiles = [0, 1].map((step) => ({
    step,
    frame: 0,
    startMs: step * 10,
    wallMs: 1,
    schedules: [],
  }));
  listeners.get("perf.profiles")?.({ cursor: 2, profiles });
  expect(exporting.enabled?.()).toBe(true);

  commands.execute("profiler.export");
  playing("running");
  commands.execute("profiler.export");
  const saved = saveFile.mock.calls.map(([name]) => ({ name }));
  const blobs = saveFile.mock.calls.map(([, data]) => data);
  expect(saved[0]?.name).toMatch(/^icicle-profile-edit-\d{8}-\d{6}\.json$/);
  expect(saved[1]?.name).toMatch(/^icicle-profile-play-\d{8}-\d{6}\.json$/);
  expect(blobs[0]?.type).toBe("application/json");
  const trace = JSON.parse((await blobs[0]?.text()) ?? "");
  expect(trace.traceEvents[0].args.name).toBe("icicle Edit App");
  expect(trace.traceEvents.filter((e: { cat?: string }) => e.cat === "step")).toHaveLength(2);
  expect(JSON.parse((await blobs[1]?.text()) ?? "").traceEvents[0].args.name).toBe(
    "icicle Play App",
  );
  expect(ctx.profiler.frames()).toHaveLength(2);
});

test("GPU Pass Timing shows checked while on, and is disabled where the App's GPU cannot time its work", async () => {
  const { commands, ctx, listeners } = await setUp();
  const timing = commands.get("profiler.togglePassTiming");
  expect(timing.title(enUS)).toBe("GPU Pass Timing");
  expect([timing.enabled?.(), timing.checked?.()]).toEqual([true, false]);
  ctx.profiler.passTiming.set(true);
  expect(timing.checked?.()).toBe(true);
  commands.execute("profiler.toggleRecord");
  flush();
  await vi.waitFor(() => expect([...listeners.keys()]).toContain("render.gpu_profiles"));
  listeners.get("render.gpu_profiles")?.({
    cursor: 0,
    profiles: [],
    passTiming: true,
    gpuUnavailable: "unsupported",
  });
  expect(timing.enabled?.()).toBe(false);
});

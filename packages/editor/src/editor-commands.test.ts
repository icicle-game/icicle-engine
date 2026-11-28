// The test serves a real App to the commands' Session and stands in for the Host and the UI.
import {
  asset,
  createApp,
  createInspectionClient,
  defineAssetKind,
  defineComponent,
  definePlugin,
  type Host,
  type HostApp,
  InspectionPlugin,
  type Optional,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { parse } from "smol-toml";
import { createRoot, flush } from "solid-js";
import { expect, onTestFinished, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { assetBrowser } from "./asset-browser.ts";
import { type LoggedCall, logCalls } from "./call-log.ts";
import { componentClipboard, focusedComponent } from "./component-clipboard.ts";
import {
  type CommandContext,
  type CommandId,
  commandIds,
  createEditorCommands,
  filterCommands,
  type Menu,
  menus,
  treeRowMenu,
} from "./editor-commands.ts";
import { entityTree } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { type LanguagePreference, locale, setLocale } from "./i18n/i18n.ts";
import { inspector } from "./inspector.ts";
import { attachKeymap, conflicts, type KeyOverrides, normalize } from "./keymap.ts";
import { layoutPresets } from "./layout.ts";
import { namedLayouts } from "./named-layouts.ts";
import { profiler } from "./profiler.ts";
import { type RenderHiding, renderHiding } from "./render-hiding.ts";
import { sceneFile } from "./scene-file.ts";
import { state } from "./state.ts";
import {
  createTestCommandContext,
  type TestCommandContextOptions,
} from "./test/command-context.ts";
import type { QuickPickItem, QuickPickSpec } from "./ui/quick-pick.tsx";
import { undoStack } from "./undo-stack.ts";
import { type UserFileName, type UserFileStore, userFiles } from "./user-files.ts";
import { createUserSettings, snapPresets } from "./user-settings.ts";

/** Stands in for the Plugin that owns Materials and the Components that take them. */
const Materials = definePlugin({
  name: "icicle.materials",
  register: [
    defineAssetKind({
      id: "icicle.material",
      extensions: [".imaterial"],
      decode: () => ({}),
    }),
    defineComponent("icicle.MeshRenderer", { material: asset("icicle.material") }),
  ],
});

/** Commands on a Session of a real App, whose calls land in `calls`, beside a stand-in Host. */
async function setUp(more: TestCommandContextOptions = {}) {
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
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, Materials], host });
  await app.start();
  const calls: LoggedCall[] = [];
  const client = createInspectionClient(logCalls(() => serveInspection(app), calls)());
  const report = more.ui?.report ?? vi.fn();
  /** Stands in for the system clipboard. */
  const system = {
    text: "",
    writeText: async (text: string) => {
      system.text = text;
    },
    readText: async () => system.text,
  };
  const warn = vi.fn();
  /** The listener of each subscription the Session holds, by method. */
  const listeners = new Map<string, (result: unknown) => void>();
  const undo = undoStack(client);
  const hiding = renderHiding();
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
    undo,
    scene: await sceneFile(client, undefined),
    hiding,
    async replaceScene(load) {
      await session.timeline?.clear();
      await load();
      undo.clear();
      hiding.showAll();
    },
    report,
  };
  const play = state<Optional<HostApp>>(undefined);
  /** layouts.toml's text, none while there is no file. */
  const layouts: { text?: Optional<string> } = {};
  const layoutsFile: UserFileStore = {
    load: async () => layouts.text,
    save: async (_name, text) => {
      layouts.text = text;
    },
  };
  const ctx = createTestCommandContext({
    ...more,
    apps: {
      apps: () => [play.get()].flatMap((a) => a ?? []),
      shown: () => (play.get() ? "play" : "edit"),
      session: () => session,
      edit: () => session,
      ...more.apps,
    },
    layouts: more.layouts ?? namedLayouts(userFiles(layoutsFile, report)),
    clipboard: more.clipboard ?? componentClipboard(system, warn),
    profiler:
      more.profiler ??
      createRoot((dispose) => {
        onTestFinished(dispose);
        return profiler(() => session);
      }),
    ui: {
      focusedComponent: () => focusedComponent(document),
      report,
      ...more.ui,
    },
  });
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
  return {
    app,
    client,
    session,
    ctx,
    commands,
    calls,
    run,
    report,
    playing,
    system,
    warn,
    layouts,
    files,
    listeners,
  };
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
  const { commands } = await setUp({ keymap: { mac } });
  expect(conflicts(commands.list, mac)).toEqual([]);
  for (const c of commands.list) {
    for (const chord of commands.chords(c.id)) {
      // The timeline's transport keys are its own while it has the focus, as in a media player.
      if (c.id.startsWith("timeline.") && String(c.scope) === "timeline") continue;
      // F2 edits the focused row's name, as in file managers: renaming is what the asset panel binds.
      const panelOwns = c.id.startsWith("profiler.") && profilerKeys.includes(chord);
      if (!panelOwns && !(c.id === "assets.rename" && chord === "F2")) {
        expect(reserved, `${c.id} ${chord}`).not.toContain(chord);
      }
      if (c.scope !== "global") continue;
      expect(chord, c.id).toMatch(/^(?:(?:Mod|Ctrl|Alt)\+.*|F(?:[1-9]|1[0-2]))$/);
      expect(textEditing(mac), `${c.id} ${chord}`).not.toContain(chord);
    }
  }
});

test("a command's chords are the user's where they set them, else its defaults on the platform, following each change", async () => {
  const keyOverrides = state<KeyOverrides>({ "scene.save": ["Mod+Alt+S"] });
  const { commands } = await setUp({ keymap: { overrides: keyOverrides } });
  expect(commands.chords("scene.save")).toEqual(["Mod+Alt+S"]);
  expect(commands.chords("edit.redo")).toEqual(["Mod+Shift+Z", "Mod+Y"]);
  keyOverrides.set({ "edit.redo": [] });
  expect(commands.chords("scene.save")).toEqual(["Mod+S"]);
  expect(commands.chords("edit.redo")).toEqual([]);
  const mac = await setUp({ keymap: { mac: true } });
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
      "view.showPanel.game",
      "view.showPanel.profiler",
      "view.showPanel.timeline",
      "view.showPanel.vfx",
      "view.showPanel.keymap",
      "view.mode.lit",
      "view.mode.unlit",
      "view.mode.lighting",
      "view.mode.wireframe",
      "view.mode.litWireframe",
      "view.mode.normals",
      "view.mode.depth",
      "view.mode.instances",
      "view.mode.clusters",
      "view.mode.lod",
      "view.mode.triangles",
      "view.mode.giIrradiance",
      "view.mode.giProbes",
      "view.mode.globalSdf",
      "view.mode.motionVectors",
      "view.mode.reactiveMask",
      "view.upscaling.off",
      "view.upscaling.auto",
      "view.upscaling.wgslFsr",
      "view.upscaling.wgslFsr1",
      "view.upscaling.xess",
      "view.upscaling.dlss",
      "view.upscaling.fsr4",
      "view.upscaling.fsr3",
      "view.upscaling.directsr",
      "view.upscaling.metalfx",
      "view.upscalingQuality.nativeAA",
      "view.upscalingQuality.ultraQuality",
      "view.upscalingQuality.quality",
      "view.upscalingQuality.balanced",
      "view.upscalingQuality.performance",
      "view.upscalingQuality.ultraPerformance",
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
      "language.system",
      "language.enUS",
      "language.zhCN",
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

test("Mod+1… show the panels in order, the profiler on Mod+7; Keyboard Shortcuts, last in the View menu, has no chord", async () => {
  const { commands } = await setUp();
  const view = menus.find((menu) => menu.id === "view")?.items ?? [];
  const shows = view.filter((id) => id.startsWith("view.showPanel."));
  expect(shows.at(-1)).toBe("view.showPanel.keymap");
  expect(shows.map((id) => commands.chords(id as CommandId))).toEqual([
    ["Mod+1"],
    ["Mod+2"],
    ["Mod+3"],
    ["Mod+4"],
    ["Mod+5"],
    ["Mod+6"],
    ["Mod+7"],
    ["Mod+8"],
    ["Mod+9"],
    [],
  ]);
});

test("the palette finds commands by every word of the query in their menu, title or id", async () => {
  const { commands } = await setUp({ shell: { pickScene: async () => undefined } });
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
  expect(found).not.toContain("project.open");
  expect(found).not.toContain("project.close");
});

test("a command runs only while it is enabled, and what goes wrong is reported", async () => {
  const { commands, ctx, report } = await setUp();
  commands.execute("view.maximizePanel");
  expect(ctx.dock()?.toggleMaximize).toHaveBeenCalledOnce();
  commands.execute("edit.undo");
  await vi.waitFor(() => expect(report).not.toHaveBeenCalled());

  const failing = vi.fn(() => {
    throw new Error("no layout");
  });
  const { commands: broken, report: reported } = await setUp({
    dock: { applyPreset: failing },
  });
  broken.execute("view.resetLayout");
  await vi.waitFor(() => expect(reported).toHaveBeenCalledWith(new Error("no layout")));
});

test("a disabled command does not run", async () => {
  const { commands, ctx } = await setUp({
    dock: { hasActiveGroup: () => false, canPopOut: () => false },
  });
  expect(commands.get("view.maximizePanel").enabled?.()).toBe(false);
  commands.execute("view.maximizePanel");
  expect(ctx.dock()?.toggleMaximize).not.toHaveBeenCalled();
});

test("commands reach the World through Inspection Methods alone", async () => {
  const { commands, run, session } = await setUp({
    shell: { pickScene: async () => ({ path: "scenes/a.iscene" }) },
  });
  expect(await run("entity.spawn")).toEqual(["world.apply", "world.get_components"]);
  expect(session.inspect.selected()?.sceneId).toBe("Transform-1");
  expect(await run("entity.despawn")).toEqual(["world.apply"]);
  expect(commands.get("edit.undo").enabled?.()).toBe(true);
  expect(await run("edit.undo")).toEqual(["world.apply"]);
  expect(await run("edit.redo")).toEqual(["world.apply"]);
  // An untitled Scene asks for a file to save to.
  expect(await run("scene.save")).toEqual(["scene.save", "world.hash"]);
  expect(session.scene.path()).toBe("scenes/a.iscene");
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
    shell: { pickScene: async () => ({ outside: "/tmp/a.iscene" }) },
  });
  calls.length = 0;
  commands.execute("scene.saveAs");
  await vi.waitFor(() =>
    expect(report).toHaveBeenCalledWith(new Error("/tmp/a.iscene is outside the Project.")),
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
    console: { entries: () => ["a"] },
  });
  commands.execute("view.showPanel.inspector");
  expect(ctx.dock()?.showPanel).toHaveBeenCalledWith("inspector");
  expect(commands.get("view.localAxes").checked?.()).toBe(false);
  commands.execute("view.localAxes");
  expect(ctx.viewport.axes.get()).toBe("local");
  expect(commands.get("view.localAxes").checked?.()).toBe(true);
  commands.execute("console.clear");
  expect(ctx.console.clear).toHaveBeenCalledOnce();
  commands.execute("palette.open");
  expect(ctx.ui.openQuickPick).toHaveBeenCalledOnce();
  expect(ctx.ui.openQuickPick).toHaveBeenCalledWith();
});

test("before the Dock is laid out, dock commands are safely disabled and running layout commands does not throw", async () => {
  const { commands, report } = await setUp({ dock: () => undefined });
  expect(commands.get("view.maximizePanel").enabled?.()).toBe(false);
  expect(commands.get("view.maximizePanel").checked?.()).toBe(false);
  expect(commands.get("view.popOut").enabled?.()).toBe(false);
  expect(commands.get("view.popOut").title(enUS)).toBe("Pop Out to New Window");
  expect(commands.get("view.popOut").disabledReason?.(enUS)).toBeUndefined();
  commands.execute("view.showPanel.tree");
  commands.execute("view.resetLayout");
  expect(report).not.toHaveBeenCalled();
});

test("Pop Out pops the active group out or returns it, and says why a group with a viewport stays", async () => {
  const popped = state(false);
  const canvas = state(false);
  const togglePopout = vi.fn();
  const { commands } = await setUp();
  const { commands: popout } = await setUp({
    dock: { togglePopout, popped: popped.get, canPopOut: () => !canvas.get() },
  });
  const command = popout.get("view.popOut");
  expect(command.title(enUS)).toBe("Pop Out to New Window");
  popout.execute("view.popOut");
  expect(togglePopout).toHaveBeenCalledOnce();
  popped.set(true);
  expect(command.title(enUS)).toBe("Return to Main Window");

  canvas.set(true);
  expect(command.enabled?.()).toBe(false);
  expect(command.disabledReason?.(enUS)).toBe("Panels showing a viewport stay in the main window.");
  popout.execute("view.popOut");
  expect(togglePopout).toHaveBeenCalledOnce();
  expect(commands.get("view.popOut").enabled?.()).toBe(true);
});

test("the theme commands choose the theme, one checked at a time, from the View menu", async () => {
  const { files, settings } = settingsFiles();
  const { commands } = await setUp({ settings });
  const ids = ["theme.system", "theme.dark", "theme.light"] as const;
  const checked = () => ids.filter((id) => commands.get(id).checked?.());
  expect(ids.map((id) => commands.get(id).radio)).toEqual([true, true, true]);
  expect(ids.map((id) => commands.get(id).keys)).toEqual([undefined, undefined, undefined]);
  expect(menus.find((m) => m.id === "view")?.items.slice(-8, -4)).toEqual(["-", ...ids]);
  expect(checked()).toEqual(["theme.dark"]);
  await commands.get("theme.light").run();
  expect(checked()).toEqual(["theme.light"]);
  expect(parse(files["settings.toml"] ?? "")).toEqual({ theme: "light" });
  await commands.get("theme.system").run();
  expect(checked()).toEqual(["theme.system"]);
  expect(parse(files["settings.toml"] ?? "")).toEqual({ theme: "system" });
});

const languageIds = ["language.system", "language.enUS", "language.zhCN"] as const;

/** The language commands over user settings backed by an in-memory settings.toml. */
async function withLanguage(
  preference: LanguagePreference,
  system: readonly string[],
  save?: UserFileStore["save"],
) {
  const settingsText: Partial<Record<UserFileName, string>> = {
    "settings.toml": `locale = "${preference}"\n`,
  };
  const report = vi.fn();
  const store: UserFileStore = {
    load: async (name) => settingsText[name],
    save:
      save ??
      (async (name, text) => {
        settingsText[name] = text;
      }),
  };
  const settings = createUserSettings(userFiles(store, report), { systemLocales: system });
  await settings.load();
  return { ...(await setUp({ settings, ui: { report } })), settingsText, report };
}

test("the language commands are radio items at the end of the View menu, checked by the preference", async () => {
  try {
    const { commands } = await withLanguage("zh-CN", []);
    const checked = () => languageIds.filter((id) => commands.get(id).checked?.());
    expect(languageIds.map((id) => commands.get(id).radio)).toEqual([true, true, true]);
    expect(languageIds.map((id) => commands.get(id).visible?.() ?? true)).toEqual([
      true,
      true,
      true,
    ]);
    expect(menus.find((m) => m.id === "view")?.items.slice(-4)).toEqual(["-", ...languageIds]);
    expect(checked()).toEqual(["language.zhCN"]);
    expect(commands.get("language.zhCN").title(enUS)).toBe("Language: 简体中文");
  } finally {
    await setLocale("en-US");
  }
});

test("a language command switches the UI's locale, checks itself and keeps the preference", async () => {
  try {
    const { commands, settingsText } = await withLanguage("system", ["en-US"]);
    await commands.get("language.zhCN").run();
    expect(locale()).toBe("zh-CN");
    expect(parse(settingsText["settings.toml"] ?? "")).toEqual({ locale: "zh-CN" });
    expect(commands.get("language.zhCN").checked?.()).toBe(true);
    expect(commands.get("language.system").checked?.()).toBe(false);
  } finally {
    await setLocale("en-US");
  }
});

test("Language: System Default shows the system's first language shipped, en-US where Traditional Chinese is first", async () => {
  try {
    await setLocale("zh-CN");
    const { commands, settingsText } = await withLanguage("zh-CN", ["zh-TW", "en-US"]);
    await commands.get("language.system").run();
    expect(locale()).toBe("en-US");
    expect(parse(settingsText["settings.toml"] ?? "")).toEqual({ locale: "system" });
  } finally {
    await setLocale("en-US");
  }
});

test("a preference that can't be kept is reported, and the UI stays in the language picked", async () => {
  try {
    const save = vi.fn(async () => {
      throw new Error("disk full");
    });
    const { commands, report } = await withLanguage("en-US", [], save);
    commands.execute("language.zhCN");
    await vi.waitFor(() =>
      expect(report).toHaveBeenCalledWith(new Error("保存 settings.toml 失败：disk full")),
    );
    expect(locale()).toBe("zh-CN");
    expect(commands.get("language.zhCN").checked?.()).toBe(true);
  } finally {
    await setLocale("en-US");
  }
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
  const detach = attachKeymap(document, commands, false);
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
    expect(ctx.viewport.gizmo.get()).toBe("translate");
    playing("paused");
    expect(ids.map((id) => commands.get(id).enabled?.() ?? true)).toEqual([true, true, true, true]);
    commands.execute("gizmo.scale");
    await vi.waitFor(() => expect(ctx.viewport.gizmo.get()).toBe("scale"));
  } finally {
    detach();
  }
});

/** User files in memory, beside the user settings over them, not yet read. */
function settingsFiles(files: Partial<Record<UserFileName, string>> = {}) {
  const store: UserFileStore = {
    load: async (name) => files[name],
    save: async (name, text) => {
      files[name] = text;
    },
  };
  return { files, settings: createUserSettings(userFiles(store, vi.fn())) };
}

test("Snap and Ground Grid start off and on, and each toggle is kept in settings.toml's [viewport]", async () => {
  const { files, settings } = settingsFiles();
  const { commands } = await setUp({ settings });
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
  const { commands } = await setUp({ settings });
  await settings.load();
  const checked = (kind: keyof typeof snapPresets) =>
    snapPresets[kind].filter((v) =>
      commands.get(`view.snapStep.${kind}.${v}` as CommandId).checked?.(),
    );
  // A step that is no step at all is the default's.
  expect(settings.viewport.steps()).toEqual({ translate: 0.5, rotate: 7, scale: 0.1 });
  expect([checked("translate"), checked("rotate"), checked("scale")]).toEqual([[0.5], [], [0.1]]);
  const thirty = commands.get("view.snapStep.rotate.30");
  expect(thirty.radio).toBe(true);
  expect(thirty.title(enUS)).toBe("Rotate by 30°");
  expect(commands.get("view.snapStep.translate.0.25").title(enUS)).toBe("Move by 0.25 m");
  expect(commands.get("view.snapStep.scale.0.05").title(enUS)).toBe("Scale by 0.05");

  await thirty.run();
  expect(checked("rotate")).toEqual([30]);
  expect(settings.viewport.steps().rotate).toBe(30);
  expect(parse(files["settings.toml"] ?? "")).toEqual({
    theme: "light",
    viewport: { snap: { enabled: true, translate: 0.5, rotate: 30, scale: -1, later: "kept" } },
  });
});

test("each panel's show command has its place in the View menu, Mod through the timeline, then Keyboard Shortcuts with none", async () => {
  const { commands } = await setUp();
  const shows = commands.list.filter((c) => c.id.startsWith("view.showPanel."));
  expect(shows.map((c) => [c.id, c.keys])).toEqual([
    ["view.showPanel.tree", ["Mod+1"]],
    ["view.showPanel.viewport", ["Mod+2"]],
    ["view.showPanel.inspector", ["Mod+3"]],
    ["view.showPanel.assets", ["Mod+4"]],
    ["view.showPanel.console", ["Mod+5"]],
    ["view.showPanel.game", ["Mod+6"]],
    ["view.showPanel.profiler", ["Mod+7"]],
    ["view.showPanel.timeline", ["Mod+8"]],
    ["view.showPanel.vfx", ["Mod+9"]],
    ["view.showPanel.keymap", []],
  ]);
});

test("the timeline's commands play and move the Edit App's preview from keys in the timeline alone, and not in Play", async () => {
  const timeline = {
    playable: () => true,
    playing: vi.fn(() => false),
    settings: { loop: state(true) },
    play: vi.fn(),
    pause: vi.fn(),
    step: vi.fn(async () => {}),
    toStart: vi.fn(async () => {}),
    toEnd: vi.fn(async () => {}),
    previousKey: vi.fn(async () => {}),
    nextKey: vi.fn(async () => {}),
  };
  const { commands, session, playing } = await setUp();
  Object.assign(session, { timeline });
  const ids = [
    "timeline.playPause",
    "timeline.stepBack",
    "timeline.stepForward",
    "timeline.previousKey",
    "timeline.nextKey",
    "timeline.toStart",
    "timeline.toEnd",
    "timeline.toggleLoop",
  ] as const;
  expect(ids.map((id) => [commands.get(id).keys, commands.get(id).scope])).toEqual([
    [["Space"], ["timeline"]],
    [["ArrowLeft", ","], ["timeline"]],
    [["ArrowRight", "."], ["timeline"]],
    [["Shift+ArrowLeft"], ["timeline"]],
    [["Shift+ArrowRight"], ["timeline"]],
    [["Home"], ["timeline"]],
    [["End"], ["timeline"]],
    [undefined, ["timeline"]],
  ]);
  commands.execute("timeline.previousKey");
  commands.execute("timeline.nextKey");
  expect([timeline.previousKey, timeline.nextKey].map((f) => f.mock.calls.length)).toEqual([1, 1]);

  commands.execute("timeline.playPause");
  expect(timeline.play).toHaveBeenCalledOnce();
  timeline.playing.mockReturnValue(true);
  expect(commands.get("timeline.playPause").checked?.()).toBe(true);
  commands.execute("timeline.playPause");
  expect(timeline.pause).toHaveBeenCalledOnce();
  commands.execute("timeline.stepBack");
  commands.execute("timeline.stepForward");
  expect(timeline.step.mock.calls).toEqual([[-1], [1]]);
  commands.execute("timeline.toStart");
  commands.execute("timeline.toEnd");
  expect([timeline.toStart, timeline.toEnd].map((f) => f.mock.calls.length)).toEqual([1, 1]);
  expect(commands.get("timeline.toggleLoop").checked?.()).toBe(true);
  commands.execute("timeline.toggleLoop");
  expect(timeline.settings.loop.get()).toBe(false);

  playing("running");
  expect(ids.map((id) => commands.get(id).enabled?.())).toEqual(ids.map(() => false));
});

test("Statistics toggles the viewport's statistics, in Edit and in Play alike", async () => {
  const { commands, ctx, playing } = await setUp();
  const stats = commands.get("view.stats");
  expect(stats.checked?.()).toBe(false);
  commands.execute("view.stats");
  expect(ctx.viewport.stats.get()).toBe(true);
  expect(stats.checked?.()).toBe(true);
  playing("running");
  expect(stats.enabled?.() ?? true).toBe(true);
  commands.execute("view.stats");
  expect(ctx.viewport.stats.get()).toBe(false);
});

test("H hides the Selection and shows it again, Shift+H isolates it until pressed again, Alt+H shows all; none touch the World", async () => {
  const { client, session, commands, calls, playing } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "crate" },
      { op: "spawn", components: {}, sceneId: "barrel" },
    ],
  });
  const hiding = session.hiding as RenderHiding;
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
  const hiding = session.hiding as RenderHiding;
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
  const hiding = session.hiding as RenderHiding;
  hiding.toggle("crate");
  hiding.isolate(["barrel"]);
  await run("scene.new");
  expect([hiding.hidden().size, hiding.isolated()]).toEqual([0, undefined]);
});

/** Presses Ctrl and `key` with the focus on the element of id `id`. */
const pressMod = (id: string, key: "c" | "v") => {
  const target = document.getElementById(id) as HTMLElement;
  target.focus();
  target.dispatchEvent(
    new KeyboardEvent("keydown", {
      key,
      code: `Key${key.toUpperCase()}`,
      ctrlKey: true,
      bubbles: true,
      cancelable: true,
    }),
  );
};

test("Mod+C in the inspector copies the Component whose section has the focus, else every Component of the Active Entity, and leaves a text field to copy natively", async () => {
  const { client, session, commands, ctx, system, calls } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "icicle.Transform": {} }, sceneId: "crate" },
      {
        op: "spawn",
        components: {
          "icicle.Transform": { translation: [1, 2, 3] },
          "icicle.ChildOf": { parent: "crate" },
        },
        sceneId: "lid",
      },
    ],
  });
  await session.inspect.select("lid");
  document.body.innerHTML = `
    <section data-panel="inspector" id="panel" tabindex="-1">
      <fieldset data-component="icicle.ChildOf">
        <legend><button id="header" type="button"></button></legend>
        <input id="field" type="text">
      </fieldset>
    </section>`;
  const detach = attachKeymap(document, commands, false);
  try {
    pressMod("header", "c");
    await vi.waitFor(() => expect(ctx.clipboard.copied()).toEqual(["icicle.ChildOf"]));
    expect(system.text).toContain('[components."icicle.ChildOf"]');
    expect(system.text).not.toContain("icicle.Transform");

    pressMod("panel", "c");
    // icicle.ChildOf is the Entity tree's, so copying every Component leaves it out.
    await vi.waitFor(() => expect(ctx.clipboard.copied()).toEqual(["icicle.Transform"]));
    expect(system.text).toContain('[components."icicle.Transform"]');

    system.text = "typed";
    calls.length = 0;
    pressMod("field", "c");
    pressMod("field", "v");
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(system.text).toBe("typed");
    expect(calls).toEqual([]);
  } finally {
    detach();
    document.body.innerHTML = "";
  }
});

test("Paste Components pastes the snippet on the clipboard into every selected Entity as one Undo Group", async () => {
  const { client, session, commands, run, system } = await setUp();
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        components: { "icicle.Transform": { translation: [1, 2, 3] } },
        sceneId: "crate",
      },
      ...["a", "b", "c"].map((sceneId) => ({
        op: "spawn" as const,
        components: { "icicle.Transform": {} },
        sceneId,
      })),
    ],
  });
  await session.inspect.select("crate");
  await commands.get("inspector.copyComponents").run();
  expect(system.text).toContain("translation");
  await session.inspect.select(["a", "b", "c"]);
  const before = await client.call("world.hash");

  expect(await run("inspector.pasteComponents")).toEqual(["scene.paste_components"]);
  const translation = async (entity: string) =>
    (
      (await client.call("world.get_components", { entity })).components["icicle.Transform"] as {
        translation: number[];
      }
    ).translation;
  for (const e of ["a", "b", "c"]) expect(await translation(e)).toEqual([1, 2, 3]);

  await session.undo.undo();
  expect(await client.call("world.hash")).toEqual(before);
  expect(session.undo.undoable()).toBe(false);
});

test("pasting text that is no Component Snippet reports the engine's error and leaves the World as it was", async () => {
  const { client, session, commands, report, system } = await setUp();
  await client.call("world.apply", {
    ops: [{ op: "spawn", components: { "icicle.Transform": {} }, sceneId: "crate" }],
  });
  await session.inspect.select("crate");
  const before = await client.call("world.hash");
  system.text = "hello";
  commands.execute("inspector.pasteComponents");
  await vi.waitFor(() =>
    expect(report).toHaveBeenCalledWith(expect.objectContaining({ kind: "icicle.invalid_params" })),
  );
  expect(await client.call("world.hash")).toEqual(before);
  expect(session.undo.undoable()).toBe(false);
});

test("Copy and Paste Components need a Selection, show in the palette with their chords, and in no menu of the menu bar", async () => {
  const { commands, session, client } = await setUp();
  const ids = ["inspector.copyComponents", "inspector.pasteComponents"] as const;
  expect(ids.map((id) => commands.get(id).enabled?.())).toEqual([false, false]);
  await client.call("world.apply", { ops: [{ op: "spawn", components: {}, sceneId: "crate" }] });
  await session.inspect.select("crate");
  expect(ids.map((id) => commands.get(id).enabled?.())).toEqual([true, true]);
  expect(ids.map((id) => commands.chords(id))).toEqual([["Mod+C"], ["Mod+V"]]);
  expect(filterCommands(commands.list, "components", enUS, "en-US").map((f) => f.label)).toEqual([
    "Copy Components",
    "Paste Components",
  ]);
  expect(menus.flatMap((m) => m.items)).not.toContain("inspector.copyComponents");
  expect(menus.flatMap((m) => m.items)).not.toContain("inspector.pasteComponents");
});

/** The Quick Pick the command opened: each item's label and detail for a query, and picking one. */
async function picked(
  ctx: CommandContext,
  commands: { get(id: CommandId): { run(): unknown } },
  id: CommandId,
) {
  vi.mocked(ctx.ui.openQuickPick).mockClear();
  await commands.get(id).run();
  const spec = vi.mocked(ctx.ui.openQuickPick).mock.lastCall?.[0] as QuickPickSpec;
  const shown = (query: string) => spec.items(query).map((i) => [i.label, i.detail]);
  const pick = (query: string, label: string) => {
    const item = spec.items(query).find((i) => i.label === label) as QuickPickItem;
    spec.onPick(item, query);
  };
  return { spec, shown, pick };
}

test("Save Layout As saves the Dock's Layout under the name typed, trimmed, or replaces the one of that name; an empty name can't be saved, nor a too long one, which says why", async () => {
  const { commands, ctx, layouts } = await setUp({
    dock: { layout: () => 'version = 2\npanels = ["viewport"]\n' },
  });
  const save = await picked(ctx, commands, "layout.save");
  expect(save.spec.placeholder).toBe("Name this layout");
  expect(save.shown("")).toEqual([]);
  expect(save.shown("a".repeat(65))).toEqual([
    ["A layout name can be 64 characters long at most.", undefined],
  ]);
  expect(save.spec.items("a".repeat(65))[0]?.disabled).toBe(true);
  expect(save.shown(" 动画 ")).toEqual([["Save as “动画”", undefined]]);
  save.pick(" 动画 ", "Save as “动画”");
  await vi.waitFor(() =>
    expect(parse(layouts.text ?? "")).toEqual({
      layouts: [{ name: "动画", version: 2, panels: ["viewport"] }],
    }),
  );
  const again = await picked(ctx, commands, "layout.save");
  expect(again.shown("动画")).toEqual([["Replace “动画”", undefined]]);
});

test("Apply Layout lists the built-in presets, so marked, then the user's Layouts as layouts.toml has them now, and applies the one picked", async () => {
  const restore = vi.fn<(text: string) => boolean>(() => true);
  const { commands, ctx, layouts, report } = await setUp({ dock: { restore } });
  layouts.text = 'layouts = [{ name = "动画", version = 2 }, { name = "Old", version = 1 }]\n';
  const apply = await picked(ctx, commands, "layout.apply");
  expect(apply.spec.placeholder).toBe("Pick a layout to apply");
  expect(apply.shown("")).toEqual([
    ["Default", "Built-in"],
    ["Profiling", "Built-in"],
    ["Animation", "Built-in"],
    ["动画", undefined],
    ["Old", undefined],
  ]);
  expect(apply.shown("def")).toEqual([["Default", "Built-in"]]);
  apply.pick("", "Default");
  expect(ctx.dock()?.applyPreset).toHaveBeenCalledWith(layoutPresets[0]);
  apply.pick("", "动画");
  expect(parse(restore.mock.lastCall?.[0] ?? "")).toEqual({
    name: "动画",
    version: 2,
  });
  expect(report).not.toHaveBeenCalled();

  restore.mockReturnValue(false);
  apply.pick("", "Old");
  expect(report).toHaveBeenCalledWith(
    new Error("Layout “Old” can't be applied: it was saved by another version of the Editor."),
  );
});

test("Delete Layout lists the user's Layouts alone and deletes the one picked, saying so; with none it is disabled", async () => {
  const { commands, ctx, layouts } = await setUp();
  layouts.text = 'layouts = [{ name = "A" }, { name = "B" }]\n';
  const remove = await picked(ctx, commands, "layout.delete");
  expect(remove.shown("")).toEqual([
    ["A", undefined],
    ["B", undefined],
  ]);
  expect(commands.get("layout.delete").enabled?.()).toBe(true);
  remove.pick("", "A");
  await vi.waitFor(() => expect(ctx.ui.notify).toHaveBeenCalledWith("Layout “A” deleted"));
  expect(parse(layouts.text ?? "")).toEqual({ layouts: [{ name: "B" }] });
  remove.pick("", "B");
  await vi.waitFor(() => expect(commands.get("layout.delete").enabled?.()).toBe(false));
});

test("the Layout commands sit with Reset Layout in the View menu", () => {
  const view = menus.find((m) => m.id === "view")?.items ?? [];
  const at = view.indexOf("view.resetLayout");
  expect(view.slice(at - 3, at + 1)).toEqual([
    "layout.apply",
    "layout.save",
    "layout.delete",
    "view.resetLayout",
  ]);
});

test("Apply to Selection gives the selected Material to every selected Entity that takes one, as one Undo Group", async () => {
  const { client, session, run, files } = await setUp();
  files.set("materials/red.imaterial", new TextEncoder().encode("{}"));
  await client.call("world.apply", {
    ops: ["a", "b", "c"].map((sceneId) => ({
      op: "spawn" as const,
      components: { "icicle.MeshRenderer": {} },
      sceneId,
    })),
  });
  await client.call("world.spawn_entity", { components: {}, sceneId: "bare" });
  await session.tree.load();
  await session.inspect.select(["a", "bare", "b", "c"]);
  await session.assets.select("materials/red.imaterial");
  const material = async (entity: string) =>
    (await client.call("world.get_components", { entity })).components["icicle.MeshRenderer"];

  expect(await run("asset.applyToSelection")).toContain("world.apply");
  for (const e of ["a", "b", "c"])
    expect(await material(e)).toEqual({ material: "icicle.material:materials/red.imaterial" });
  await session.undo.undo();
  for (const e of ["a", "b", "c"]) expect(await material(e)).toEqual({ material: null });
  expect(session.undo.undoable()).toBe(false);
});

test("Apply to Selection with no selected Entity that takes the Asset says so", async () => {
  const { client, session, commands, files } = await setUp();
  files.set("materials/red.imaterial", new TextEncoder().encode("{}"));
  await client.call("world.spawn_entity", { components: {}, sceneId: "bare" });
  await session.tree.load();
  await session.inspect.select("bare");
  await session.assets.select("materials/red.imaterial");
  await expect(commands.get("asset.applyToSelection").run()).rejects.toThrow(
    enUS.assets.dropNoTarget,
  );
});

test("Place in Scene drops the selected file at the middle of the focused cell of the viewport", async () => {
  const place = vi.fn(async () => {});
  const { session, run, files, commands } = await setUp({
    viewport: { ready: () => true, place },
  });
  expect(commands.get("asset.place").enabled?.()).toBe(false);
  files.set("scenes/level.iscene", new TextEncoder().encode(""));
  await session.assets.select("scenes/level.iscene");
  expect(commands.get("asset.place").enabled?.()).toBe(true);
  await run("asset.place");
  expect(place).toHaveBeenCalledWith({
    ref: "icicle.scene:scenes/level.iscene",
    kind: "icicle.scene",
    name: "level",
  });
});

test("Alt+↑ ↓ → ← in the tree move the Selection up, down, into the sibling above and out of its parent, each as one Undo Group", async () => {
  const { client, session, commands, run, calls } = await setUp();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "shelf" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "shelf" } }, sceneId: "box" },
      { op: "spawn", components: {}, sceneId: "barrel" },
    ],
  });
  const ids = ["entity.moveUp", "entity.moveDown", "entity.indent", "entity.outdent"] as const;
  expect(ids.map((id) => [commands.get(id).keys, commands.get(id).scope])).toEqual([
    [["Alt+ArrowUp"], ["tree"]],
    [["Alt+ArrowDown"], ["tree"]],
    [["Alt+ArrowRight"], ["tree"]],
    [["Alt+ArrowLeft"], ["tree"]],
  ]);
  const enabled = () => ids.map((id) => commands.get(id).enabled?.() ?? true);
  /** Each Entity's Scene Id and its parent's, in the Hierarchy order. */
  const hierarchy = async () => {
    await session.tree.load();
    const { order } = await client.call("world.hierarchy", {});
    const entities = session.tree.entities();
    return order.map((e) => {
      const { sceneId, parent } = entities.get(e) ?? {};
      return [sceneId, parent === undefined ? null : entities.get(parent)?.sceneId];
    });
  };
  await session.tree.load();
  expect(enabled()).toEqual([false, false, false, false]);
  await session.inspect.select("shelf");
  expect(enabled()).toEqual([false, true, false, false]);

  expect(await run("entity.moveDown")).toEqual(["world.apply"]);
  expect(calls[0]?.params).toEqual({
    ops: [
      { op: "reparent", entity: "shelf", parent: null, before: null, keepWorldTransform: true },
    ],
  });
  expect(await hierarchy()).toEqual([
    ["barrel", null],
    ["shelf", null],
    ["box", "shelf"],
  ]);
  expect(enabled()).toEqual([true, false, true, false]);

  expect(await run("entity.indent")).toEqual(["world.apply"]);
  expect(await hierarchy()).toEqual([
    ["barrel", null],
    ["shelf", "barrel"],
    ["box", "shelf"],
  ]);
  expect(enabled()).toEqual([false, false, false, true]);

  await session.inspect.select("box");
  expect(await run("entity.outdent")).toEqual(["world.apply"]);
  expect(await hierarchy()).toEqual([
    ["barrel", null],
    ["shelf", "barrel"],
    ["box", "barrel"],
  ]);

  expect(await run("entity.moveUp")).toEqual(["world.apply"]);
  expect(await hierarchy()).toEqual([
    ["barrel", null],
    ["box", "barrel"],
    ["shelf", "barrel"],
  ]);
  await session.undo.undo();
  expect(await hierarchy()).toEqual([
    ["barrel", null],
    ["shelf", "barrel"],
    ["box", "barrel"],
  ]);
});

test("the tree's row menu offers moving the Selection up, down, in and out, after the other items", () => {
  expect(treeRowMenu.slice(-5)).toEqual([
    "-",
    "entity.moveUp",
    "entity.moveDown",
    "entity.indent",
    "entity.outdent",
  ]);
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
  const detach = attachKeymap(document, commands, false);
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
  const { commands, ctx, listeners, playing } = await setUp({ shell: { saveFile } });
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

test("Open Project and Close Project sit at the start of File, are hidden without a Shell, have no default keys, and flush recovery before calling the Shell", async () => {
  expect(menus.find((m) => m.id === "file")?.items.slice(0, 3)).toEqual([
    "project.open",
    "project.close",
    "-",
  ]);
  const without = await setUp();
  expect(without.commands.get("project.open").visible?.()).toBe(false);
  expect(without.commands.get("project.close").visible?.()).toBe(false);
  expect(without.commands.chords("project.open")).toEqual([]);
  expect(without.commands.chords("project.close")).toEqual([]);
  expect(without.commands.chords("scene.open")).toEqual(["Mod+O"]);

  const pickProject = vi.fn<
    (text: { title: string; filterName: string }) => Promise<Optional<string>>
  >(async () => undefined);
  const openProject = vi.fn<(dir: Optional<string>) => Promise<void>>(async () => {});
  const { commands, session } = await setUp({
    shell: { toggleDevTools: vi.fn(), pickProject, openProject },
  });
  expect(commands.get("project.open").visible?.()).toBe(true);
  expect(commands.get("project.close").visible?.()).toBe(true);

  const flushSpy = vi.spyOn(session.scene, "flush");
  // Cancelled pickProject calls neither flush nor openProject.
  await commands.get("project.open").run();
  expect(pickProject).toHaveBeenCalledWith({
    title: enUS.start.pickProjectTitle,
    filterName: enUS.start.projectFilter,
  });
  expect(flushSpy).not.toHaveBeenCalled();
  expect(openProject).not.toHaveBeenCalled();

  // Picked directory waits for flush to resolve before openProject(dir).
  const openGate = Promise.withResolvers<void>();
  flushSpy.mockReturnValueOnce(openGate.promise);
  pickProject.mockResolvedValueOnce("/games/other");
  const opening = commands.get("project.open").run();
  await vi.waitFor(() => expect(flushSpy).toHaveBeenCalledOnce());
  expect(openProject).not.toHaveBeenCalled();
  openGate.resolve();
  await opening;
  expect(openProject).toHaveBeenCalledWith("/games/other");

  // Close Project waits for flush to resolve before openProject(undefined).
  openProject.mockClear();
  flushSpy.mockClear();
  const closeGate = Promise.withResolvers<void>();
  flushSpy.mockReturnValueOnce(closeGate.promise);
  const closing = commands.get("project.close").run();
  await vi.waitFor(() => expect(flushSpy).toHaveBeenCalledOnce());
  expect(openProject).not.toHaveBeenCalled();
  closeGate.resolve();
  await closing;
  expect(openProject).toHaveBeenCalledWith(undefined);
});

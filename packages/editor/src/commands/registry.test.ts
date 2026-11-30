import { type Applied, type Optional, schema, type WorldOp } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { enUS } from "../i18n/en-US/index.ts";
import { NO_SELECTION } from "../selection/selection.ts";
import { createUndoStack } from "../undo.ts";
import {
  type CommandContext,
  commandCategory,
  createCommandRegistry,
  type EditorCommand,
  type EditorServices,
  type Toast,
} from "./registry.ts";

const selection = { current: NO_SELECTION, set() {} };
const services = (): EditorServices => ({
  selection,
  world: "main",
  call: () => Promise.resolve(null),
  quickPick: () => Promise.resolve(undefined),
  inputBox: () => Promise.resolve(undefined),
  status() {},
  toast() {},
});

const noApp = createUndoStack({ apply: () => Promise.reject(new Error("No App.")), selection });
const registryOf = (of: () => EditorServices = services, undo = noApp) =>
  createCommandRegistry({ services: of, undo: () => undo });

const command = (id: string, extra: Partial<EditorCommand<never>> = {}): EditorCommand<never> => ({
  id,
  title: () => id,
  run: () => undefined,
  ...extra,
});

test.each([
  ["scene.save", "file"],
  ["scene.save-as", "file"],
  ["selection.all", "edit"],
  ["palette.open", "help"],
  ["panel.focus.hierarchy", "window"],
  ["play.toggle", "play"],
  ["tool.move", "viewport"],
  ["viewport.frame-selection", "viewport"],
  ["hierarchy.filter", "hierarchy"],
  ["vfx.add-node", "vfx-graph"],
])("the Editor Command %s is in category %s", (id, category) => {
  expect(commandCategory(id)).toBe(category);
});

test.each([
  ["Scene.save", /id/],
  ["scene", /id/],
  ["scene.save_as", /id/],
  ["scene.save.as.copy", /id/],
  ["nowhere.go", /Namespace "nowhere"/],
])("registering the Editor Command %s throws", (id, message) => {
  const registry = registryOf();
  expect(() => registry.register(command(id))).toThrow(message);
});

test("registering an Editor Command twice, or with a When Clause or Shortcut that does not parse, throws", () => {
  const registry = registryOf();
  registry.register(command("scene.save"));
  expect(() => registry.register(command("scene.save"))).toThrow(/already/);
  expect(() => registry.register(command("scene.open", { when: "sceneOpen &&" }))).toThrow(
    /When Clause/,
  );
  for (const keys of [["ctrl+s"], ["Shift+Ctrl+S"], ["Ctrl+Shift"], ["Ctrl+F25"]]) {
    expect(() => registry.register(command("scene.close", { keys }))).toThrow(/Shortcut/);
  }
  registry.register(
    command("scene.close", { keys: ["Ctrl+Alt+Shift+Meta+F24", "Alt", "Ctrl+=", "Numpad7"] }),
  );
  expect(registry.list().map((c) => c.id)).toEqual(["scene.save", "scene.close"]);
});

test("running an Editor Command answers with its result, or says why it did not run", async () => {
  const contexts: CommandContext[] = [];
  const registry = registryOf();
  registry.register({
    id: "view.theme",
    title: () => "Theme",
    params: schema.object({ theme: schema.string() }),
    run: (ctx, { theme }: { theme: string }) => {
      contexts.push(ctx);
      return { theme };
    },
  });
  registry.register(
    command("scene.save", { enabled: () => (msg) => msg.commands.requiresProject }),
  );
  registry.register(
    command("scene.open", {
      run: () => {
        throw new Error("The disk is full.");
      },
    }),
  );
  registry.register(command("scene.close"));

  expect(await registry.run("view.theme", { theme: "basalt" }, "protocol", false)).toEqual({
    ok: true,
    result: { theme: "basalt" },
  });
  expect(contexts.map(({ source, interactive }) => ({ source, interactive }))).toEqual([
    { source: "protocol", interactive: false },
  ]);
  expect(await registry.run("scene.close", undefined, "key", true)).toEqual({ ok: true });
  expect(await registry.run("view.theme", {}, "protocol", false)).toEqual({
    ok: false,
    code: "editor.invalid_args",
    message: expect.stringContaining("theme"),
  });
  expect(await registry.run("scene.save", undefined, "protocol", false)).toEqual({
    ok: false,
    code: "editor.command_disabled",
    message: enUS.commands.requiresProject,
  });
  expect(await registry.run("scene.open", undefined, "protocol", false)).toEqual({
    ok: false,
    code: "editor.command_failed",
    message: "The disk is full.",
  });
  expect(await registry.run("scene.nope", undefined, "protocol", false)).toEqual({
    ok: false,
    code: "editor.unknown_command",
    message: expect.stringContaining("scene.nope"),
  });
});

test("an interactive run without args asks for them, answers at once with what it prompted, and runs with the answer", async () => {
  let pick: (value: Optional<{ theme: string }>) => void = () => {};
  const ran: string[] = [];
  const registry = registryOf(() => ({
    ...services(),
    quickPick: <T>() =>
      new Promise<Optional<T>>((resolve) => {
        pick = resolve as typeof pick;
      }),
  }));
  registry.register({
    id: "view.theme",
    title: () => "Theme",
    params: schema.object({ theme: schema.string() }),
    ask: (ctx) => ctx.quickPick({ placeholder: () => "Search themes", items: [] }),
    run: (_ctx, { theme }: { theme: string }) => void ran.push(theme),
  });
  registry.register({
    id: "scene.open",
    title: () => "Open Scene",
    params: schema.object({ path: schema.string() }),
    ask: (ctx) =>
      ctx.inputBox({ placeholder: () => "Enter path" }).then((path) => path && { path }),
    run: () => undefined,
  });

  expect(await registry.run("view.theme", undefined, "palette", true)).toEqual({
    ok: true,
    result: { prompted: "quick-pick" },
  });
  pick({ theme: "basalt" });
  await new Promise((resolve) => setTimeout(resolve, 0));
  expect(ran).toEqual(["basalt"]);
  expect(await registry.run("scene.open", undefined, "protocol", true)).toEqual({
    ok: true,
    result: { prompted: "input" },
  });
  expect(await registry.run("view.theme", undefined, "protocol", false)).toMatchObject({
    code: "editor.invalid_args",
  });
});

test("a failed run shows an error Toast naming the command, with the error as its detail", async () => {
  const toasts: Toast[] = [];
  const registry = registryOf(() => ({
    ...services(),
    toast: (toast) => void toasts.push(toast),
  }));
  registry.register(
    command("scene.save", {
      title: () => "Save Scene As…",
      run: () => {
        throw new Error("The disk is full.");
      },
    }),
  );
  await registry.run("scene.save", undefined, "protocol", false);
  expect(toasts.map((t) => ({ ...t, text: t.text(enUS) }))).toEqual([
    { kind: "error", text: "Couldn't run Save Scene As.", detail: "The disk is full." },
  ]);
});

test("a command takes its Shortcuts and When Clause from the default Keymap unless it gives its own", () => {
  const registry = registryOf();
  registry.register(command("scene.save"));
  registry.register(command("play.pause"));
  registry.register(command("edit.undo", { keys: ["Ctrl+Alt+Z"], when: "canUndo" }));
  registry.register(command("view.nothing"));
  expect(registry.list().map(({ id, keys, when }) => ({ id, keys, when }))).toEqual([
    { id: "scene.save", keys: ["Ctrl+S"], when: "sceneOpen" },
    { id: "play.pause", keys: ["F7"], when: undefined },
    { id: "edit.undo", keys: ["Ctrl+Alt+Z"], when: "canUndo" },
    { id: "view.nothing", keys: undefined, when: undefined },
  ]);
});

/** A registry over a World whose writes the Undo takes back, as the batches `applied` tells of. */
function withWorld() {
  const applied: (readonly WorldOp[])[] = [];
  let spawned = 0;
  const undo = createUndoStack({
    async apply(ops) {
      applied.push(ops);
      return { results: [], inverse: [] } as unknown as Applied;
    },
    selection,
  });
  const registry = registryOf(
    () => ({
      ...services(),
      call: () =>
        Promise.resolve({ inverse: [{ op: "despawn", entity: `e${++spawned}` }] } as never),
    }),
    undo,
  );
  const write = (ctx: CommandContext, world = "main") =>
    ctx.call(world, "world.apply", { ops: [] }).then(() => undefined);
  return { registry, undo, applied, write };
}
const despawn = (entity: string) => ({ op: "despawn", entity });

test("a slow command's Undo Group keeps its own writes alone, and one that never ends leaves the Undo to the others", async () => {
  const { registry, undo, applied, write } = withWorld();
  const { promise, resolve } = Promise.withResolvers<void>();
  registry.register(
    command("project.rebuild", {
      async run(ctx) {
        await promise;
        return write(ctx);
      },
    }),
  );
  registry.register(command("play.toggle", { run: () => new Promise(() => {}) }));
  registry.register(command("entity.delete", { run: (ctx) => write(ctx) }));
  const rebuilt = registry.run("project.rebuild", undefined, "key", true);
  void registry.run("play.toggle", undefined, "key", true);
  await registry.run("entity.delete", undefined, "key", true);
  expect([undo.depth, undo.undoLabel?.(enUS)]).toEqual([1, "entity.delete"]);
  resolve();
  await rebuilt;
  expect([undo.depth, undo.undoLabel?.(enUS)]).toEqual([2, "project.rebuild"]);
  await undo.undo();
  await undo.undo();
  expect(applied).toEqual([[despawn("e2")], [despawn("e1")]]);
});

test("a run's writes to another App than the shown one are not undoable, nor are those a context outside a run makes", async () => {
  const { registry, undo, write } = withWorld();
  registry.register(command("entity.delete", { run: (ctx) => write(ctx, "play") }));
  expect(await registry.run("entity.delete", undefined, "key", true)).toEqual({ ok: true });
  await write(registry.context("button", true));
  expect(undo.depth).toBe(0);
});

test("the commands a drop runs are one Undo Group, without what else runs meanwhile", async () => {
  const { registry, undo, applied, write } = withWorld();
  registry.register(command("assets.place", { run: (ctx) => write(ctx) }));
  registry.register(command("entity.delete", { run: (ctx) => write(ctx) }));
  await registry.group(
    () => "Drop",
    "drop",
    async (run) => {
      await run("assets.place", undefined);
      await registry.run("entity.delete", undefined, "key", true);
      await run("assets.place", undefined);
    },
  );
  expect([undo.depth, undo.undoLabel?.(enUS)]).toEqual([2, "Drop"]);
  await undo.undo();
  expect(applied).toEqual([[despawn("e3"), despawn("e1")]]);
});

test("a command a drop runs once another World shows goes on the Undo of that World, not in the drop's group", async () => {
  const [main, game] = [withWorld(), withWorld()];
  let shown = main.undo;
  const registry = createCommandRegistry({
    services: () => ({
      ...services(),
      call: () => Promise.resolve({ inverse: [despawn("e")] } as never),
    }),
    undo: () => shown,
  });
  registry.register(command("entity.duplicate", { run: (ctx) => main.write(ctx) }));
  registry.register(command("entity.move-to", { run: (ctx) => main.write(ctx) }));
  await registry.group(
    () => "Duplicate",
    "drop",
    async (run) => {
      await run("entity.duplicate", undefined);
      shown = game.undo;
      await run("entity.move-to", undefined);
    },
  );
  expect([main.undo.depth, game.undo.depth]).toEqual([1, 1]);
  await main.undo.undo();
  expect(main.applied).toEqual([[despawn("e")]]);
});

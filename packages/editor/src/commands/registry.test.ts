import { type Optional, schema } from "@icicle-engine/core";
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
  undo: createUndoStack({ apply: () => Promise.reject(new Error("No App.")), selection }),
  world: "main",
  call: () => Promise.resolve(null),
  quickPick: () => Promise.resolve(undefined),
  inputBox: () => Promise.resolve(undefined),
  status() {},
  toast() {},
});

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
  const registry = createCommandRegistry(services);
  expect(() => registry.register(command(id))).toThrow(message);
});

test("registering an Editor Command twice, or with a When Clause or Shortcut that does not parse, throws", () => {
  const registry = createCommandRegistry(services);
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
  const registry = createCommandRegistry(services);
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
    command("scene.save", { enabled: () => (msg) => msg.commands.requiresOpenScene }),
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
    message: enUS.commands.requiresOpenScene,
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
  const registry = createCommandRegistry(() => ({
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
  const registry = createCommandRegistry(() => ({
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
  const registry = createCommandRegistry(services);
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

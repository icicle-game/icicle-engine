import { ComponentKind, defineComponent, definePlugin, type JsonObject } from "@icicle-engine/core";
import { expect, onTestFinished, test, vi } from "vitest";
import { type ProjectEditor, projectEditor } from "./project-editor.fixture.ts";

/** The Game after its code changed: it has the Component `game.Turret`. */
const changed = [
  definePlugin({
    name: "game.more",
    build: (app) => void app.add(ComponentKind, defineComponent("game.Turret", {})),
  }),
];
const hasTurret = async (h: ProjectEditor, appId = "main") => {
  const report = await h.endpoint(appId).call("registry.schema", {});
  return JSON.stringify(report).includes("game.Turret");
};
const rebuilds = (h: ProjectEditor) => h.sent.filter((m) => m.method === "host.rebuild_app").length;
/** Frames enough for the Editor to hear of a change and react. */
const react = (h: ProjectEditor) => h.frames(40);

test("a saved change of the Game's code rebuilds main once, its unsaved Scene and Undo kept, and the status bar says so", async () => {
  const h = await projectEditor();
  await h.run("entity.create-empty");
  const before = await h.sceneIds();
  h.saveCode(changed);
  await react(h);
  expect(rebuilds(h)).toBe(1);
  expect(await hasTurret(h)).toBe(true);
  expect(await h.sceneIds()).toEqual(before);
  expect(await h.state()).toMatchObject({
    scene: { dirty: true },
    undo: { depth: 1 },
    status: "Rebuilt the Game with its changed code",
    toasts: [],
  });
});

test("code that changes while playing is built once Play stops", async () => {
  const h = await projectEditor();
  await h.run("play.toggle");
  h.saveCode(changed);
  await react(h);
  expect(rebuilds(h)).toBe(0);
  await h.run("play.toggle");
  await react(h);
  expect(rebuilds(h)).toBe(1);
  expect(await hasTurret(h)).toBe(true);
});

test("Play pressed right after a change runs the new code", async () => {
  const h = await projectEditor();
  h.saveCode(changed);
  await h.run("play.toggle");
  const order = h.sent.map((m) => m.method).filter((m) => /rebuild|create_app/.test(m));
  expect(order).toEqual(["host.rebuild_app", "host.create_app"]);
  expect((await h.state()).play).toBe("running");
});

test("code that does not build leaves main as it is, with one error Toast until another change", async () => {
  const h = await projectEditor();
  const { instance } = await h.main.call("app.info", {});
  h.saveCode(new Error("no fuel"));
  await react(h);
  await react(h);
  expect(rebuilds(h)).toBe(1);
  expect((await h.main.call("app.info", {})).instance).toBe(instance);
  expect((await h.state()).toasts).toMatchObject([
    {
      kind: "error",
      text: "Couldn't rebuild the Game, so its earlier build keeps running.",
      detail: expect.stringContaining("no fuel"),
      actions: ["project.rebuild"],
    },
  ]);
  // Play runs what there is.
  await h.run("play.toggle");
  await h.run("play.toggle");
  expect(rebuilds(h)).toBe(1);
  h.saveCode(changed);
  await react(h);
  expect(rebuilds(h)).toBe(2);
  expect(await hasTurret(h)).toBe(true);
  expect((await h.state()).toasts).toEqual([]);
});

test("project.rebuild rebuilds main at once, not while playing, and fails with the same Toast", async () => {
  const h = await projectEditor();
  const { instance } = await h.main.call("app.info", {});
  await h.run("project.rebuild");
  await react(h);
  expect((await h.main.call("app.info", {})).instance).not.toBe(instance);
  expect(rebuilds(h)).toBe(1);
  h.saveCode(new Error("no fuel"));
  await expect(h.run("project.rebuild")).rejects.toMatchObject({ kind: "editor.command_failed" });
  expect((await h.state()).toasts[0]?.text).toBe(
    "Couldn't rebuild the Game, so its earlier build keeps running.",
  );
  await h.run("play.toggle");
  const command = (await h.agent.call("editor.commands", {})).find(
    (c) => c.id === "project.rebuild",
  );
  expect(command?.disabledReason).toBe("Available while not playing");
});

test("a rebuild another client overtook tells nothing", async () => {
  const h = await projectEditor(
    {},
    {
      "host.rebuild_app": () => {
        throw new Error('The App "main" changed during rebuild.');
      },
    },
  );
  h.saveCode(changed);
  await react(h);
  expect(rebuilds(h)).toBe(1);
  expect((await h.state()).toasts).toEqual([]);
});

test("a drag under way holds the rebuild off until it ends", async () => {
  const h = await projectEditor();
  await h.run("selection.set", { entities: ["cube"] });
  await h.frames(6);
  const { rect } = await h.find("slider", "Position X");
  const [x, y] = [rect.x + rect.width / 2, rect.y + rect.height / 2];
  const input = (...events: JsonObject[]) =>
    h.agent.call("editor.input", { events: events as never });
  await input({ kind: "pointer", phase: "down", x, y });
  await input({ kind: "pointer", phase: "move", x: x + 60, y, dx: 60, dy: 0, buttons: 1 });
  h.saveCode(changed);
  await react(h);
  expect(rebuilds(h)).toBe(0);
  await input({ kind: "pointer", phase: "up", x: x + 60, y });
  await react(h);
  expect(rebuilds(h)).toBe(1);
  expect((await h.state()).undo.depth).toBe(1);
});

test("a rebuild that never ends holds up neither the next change's nor, for long, Play", async () => {
  const starts: (() => void)[] = [];
  const h = await projectEditor(
    {},
    { "host.rebuild_app": () => new Promise<void>((resolve) => starts.push(resolve)) },
  );
  h.saveCode(changed);
  await react(h);
  h.saveCode(changed);
  await react(h);
  expect(starts).toHaveLength(2);

  vi.useFakeTimers({ toFake: ["setTimeout"] });
  onTestFinished(() => void vi.useRealTimers());
  const playing = h.run("play.toggle");
  await new Promise((resolve) => setImmediate(resolve));
  expect(h.play()).toBeUndefined();
  vi.advanceTimersByTime(5000);
  await playing;
  expect(h.play()).toBeDefined();
});

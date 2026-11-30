import {
  type App,
  createApp,
  createInspectionClient,
  type IcicleError,
  type InspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
  type WorldOp,
} from "@icicle-engine/core";
import { afterEach, expect, test } from "vitest";
import { enUS } from "./i18n/en-US/index.ts";
import { NO_SELECTION, type Selection, selectionOf } from "./selection/selection.ts";
import { createUndoStack } from "./undo.ts";

const apps: App[] = [];
afterEach(async () => {
  await Promise.all(apps.splice(0).map((app) => app.dispose()));
});

/** An edited App, the Editor's Undo Stack on it, and an agent writing to the same App. */
async function stackOnMain() {
  const main = createApp({ plugins: [InspectionPlugin, TransformPlugin], mode: "edit" });
  apps.push(main);
  await main.start();
  const editor = createInspectionClient(serveInspection(main));
  const agent: InspectionClient = createInspectionClient(serveInspection(main));
  let selection: Selection = NO_SELECTION;
  /** How many times the stack set the Selection. */
  let sets = 0;
  /** Each batch the stack wrote. */
  const sent: (readonly WorldOp[])[] = [];
  const stack = createUndoStack({
    apply(ops) {
      sent.push(ops);
      return editor.call("world.apply", { ops });
    },
    selection: {
      get current() {
        return selection;
      },
      set(next) {
        sets++;
        selection = next;
      },
    },
  });
  /** A write of the Editor inside the open Undo Group. */
  const write = async (...ops: WorldOp[]) => {
    stack.record(await editor.call("world.apply", { ops }));
  };
  const x = async (sceneId: string) => {
    const { components } = await agent.call("world.get_components", { entity: sceneId });
    return (components["icicle.Transform"] as { translation: number[] }).translation[0];
  };
  const exists = (sceneId: string) =>
    agent.call("world.get_components", { entity: sceneId }).then(
      () => true,
      () => false,
    );
  return {
    stack,
    sent,
    write,
    agent,
    x,
    exists,
    sets: () => sets,
    selection: {
      get: () => selection.ids,
      set: (ids: readonly string[]) => {
        selection = selectionOf(ids);
      },
    },
  };
}

const label = (text: string) => () => text;
const move = (sceneId: string, x: number): WorldOp => ({
  op: "mutate",
  entity: sceneId,
  components: { "icicle.Transform": { translation: [x, 0, 0] } },
});

test("an Undo Group undoes and redoes every write made while it was open, and the Selection with it", async () => {
  const { stack, write, exists, selection } = await stackOnMain();
  expect(stack).toMatchObject({ canUndo: false, canRedo: false, depth: 0 });

  await stack.group(label("Create Empty Entity"), async () => {
    await write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
    await write({ op: "spawn", sceneId: "b", components: { "icicle.Transform": {} } });
    selection.set(["b"]);
  });
  expect(stack).toMatchObject({ canUndo: true, canRedo: false, depth: 1 });
  expect(stack.undoLabel?.(enUS)).toBe("Create Empty Entity");

  expect((await stack.undo())?.(enUS)).toBe("Create Empty Entity");
  expect([await exists("a"), await exists("b")]).toEqual([false, false]);
  expect(selection.get()).toEqual([]);
  expect(stack).toMatchObject({ canUndo: false, canRedo: true, depth: 0 });
  expect(stack.redoLabel?.(enUS)).toBe("Create Empty Entity");

  expect((await stack.redo())?.(enUS)).toBe("Create Empty Entity");
  expect([await exists("a"), await exists("b")]).toEqual([true, true]);
  expect(selection.get()).toEqual(["b"]);
  expect(stack).toMatchObject({ canUndo: true, canRedo: false, depth: 1 });

  await stack.undo();
  expect(await exists("a")).toBe(false);
});

test("a drag is one Undo Group whose undo is one write from the last frame's values back to the first's", async () => {
  const { stack, write, x, sent } = await stackOnMain();
  await stack.group(label("Create"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  stack.begin(label("Move"));
  for (const at of [1, 2, 2, 3]) await write(move("a", at));
  stack.end();
  expect(stack.depth).toBe(2);

  sent.length = 0;
  await stack.undo();
  expect(await x("a")).toBe(0);
  expect(sent).toEqual([[expect.objectContaining({ op: "insert", entity: "a" })]]);

  await stack.redo();
  expect(await x("a")).toBe(3);
});

test("a group begun with the join key of the last group, still on top, joins it; any other key starts a new one", async () => {
  const { stack, write, x } = await stackOnMain();
  await stack.group(label("Create"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  for (const at of [1, 2, 3]) {
    await stack.group(label("Change Position"), () => write(move("a", at)), "a/position");
  }
  expect(stack.depth).toBe(2);
  await stack.group(label("Change Position"), () => write(move("a", 4)), "a/scale");
  expect(stack.depth).toBe(3);

  await stack.undo();
  await stack.undo();
  expect(await x("a")).toBe(0);
  await stack.redo();
  // After an undo or redo a group never joins the one before.
  await stack.group(label("Change Position"), () => write(move("a", 5)), "a/position");
  expect(stack.depth).toBe(3);
});

test("a cancelled drag puts back the values it started from and leaves no Undo Group", async () => {
  const { stack, write, x } = await stackOnMain();
  await stack.group(label("Create"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  stack.begin(label("Move"));
  for (const at of [1, 2]) await write(move("a", at));
  await stack.cancel();
  expect(await x("a")).toBe(0);
  expect(stack.depth).toBe(1);
  expect(stack.undoLabel?.(enUS)).toBe("Create");
});

test("a new Undo Group clears the redos, and one without writes leaves the stack as it was", async () => {
  const { stack, write } = await stackOnMain();
  await stack.group(label("Create A"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  await stack.undo();
  await stack.group(label("Nothing"), () => {});
  expect(stack.redoLabel?.(enUS)).toBe("Create A");

  await stack.group(label("Create B"), () =>
    write({ op: "spawn", sceneId: "b", components: { "icicle.Transform": {} } }),
  );
  expect(stack).toMatchObject({ canRedo: false, depth: 1 });
  expect(stack.undoLabel?.(enUS)).toBe("Create B");
});

test("undo reverts only the Editor's own group around an agent's writes, and fails with icicle.conflict when the agent changed what it would revert", async () => {
  const { stack, write, agent, x, exists } = await stackOnMain();
  await stack.group(label("Create"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  await agent.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "agent", components: { "icicle.Transform": {} } }],
  });
  await stack.group(label("Move"), () => write(move("a", 1)));
  await agent.call("world.apply", { ops: [move("agent", 5)] });

  await stack.undo();
  expect([await x("a"), await x("agent")]).toEqual([0, 5]);

  await agent.call("world.apply", { ops: [move("a", 7)] });
  const error = await stack.undo().catch((e: IcicleError) => e);
  expect(error).toMatchObject({ kind: "icicle.conflict" });
  expect([await exists("a"), stack.depth, stack.undoLabel?.(enUS)]).toEqual([true, 1, "Create"]);

  await stack.undo(true);
  expect([await exists("a"), await exists("agent"), stack.canRedo]).toEqual([false, true, true]);
});

test("the stack keeps the last 256 Undo Groups", async () => {
  const { stack, write } = await stackOnMain();
  for (let i = 0; i < 257; i++) {
    await stack.group(label(`Create ${i}`), () =>
      write({ op: "spawn", sceneId: `e${i}`, components: {} }),
    );
  }
  expect(stack.depth).toBe(256);
  for (let i = 0; i < 256; i++) await stack.undo();
  expect([stack.canUndo, stack.redoLabel?.(enUS)]).toEqual([false, "Create 1"]);
});

test("the stack's position names the state of the groups: undo and redo come back to it, a new group never does, and clear starts over", async () => {
  const { stack, write } = await stackOnMain();
  const spawn = (sceneId: string) =>
    stack.group(label("Create"), () =>
      write({ op: "spawn", sceneId, components: { "icicle.Transform": {} } }),
    );
  const empty = stack.position;
  await spawn("a");
  const saved = stack.position;
  expect(saved).not.toBe(empty);
  await stack.undo();
  expect(stack.position).toBe(empty);
  await stack.redo();
  expect(stack.position).toBe(saved);
  await stack.undo();
  await spawn("b");
  expect([empty, saved]).not.toContain(stack.position);
  stack.clear();
  expect(stack).toMatchObject({ canUndo: false, canRedo: false, depth: 0 });
  expect(stack.position).not.toBe(saved);
});

test("a group of only writes outside the World, such as of an Asset file, leaves the position as it was, and its undo the Selection", async () => {
  const { stack, write, selection, sets } = await stackOnMain();
  await stack.group(label("Create"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  const saved = stack.position;
  selection.set(["a"]);
  await stack.group(label("Change Roughness"), () =>
    stack.recordAction({ undo: async () => {}, redo: async () => {} }),
  );
  expect(stack.position).toBe(saved);
  await stack.undo();
  await stack.redo();
  expect(stack.position).toBe(saved);
  // The Selection is what it was, so it is not set again and the Inspector stays on the Asset.
  expect(sets()).toBe(0);
});

test("a write outside the World joins the group as an action: undo runs its undo, then the World's inverse; redo runs the World first, then its redo; a failing one keeps the stack", async () => {
  const { stack, write, sent, x } = await stackOnMain();
  await stack.group(label("Create"), () =>
    write({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } }),
  );
  const ran: string[] = [];
  let fail = false;
  await stack.group(label("Move Keys"), async () => {
    await write(move("a", 1));
    stack.recordAction({
      async undo(force) {
        ran.push(`undo force=${force} world x=${await x("a")}`);
        if (fail) throw new Error("The file changed.");
      },
      async redo(force) {
        ran.push(`redo force=${force} world x=${await x("a")}`);
      },
    });
  });
  expect(stack.undoLabel?.(enUS)).toBe("Move Keys");

  fail = true;
  await expect(stack.undo()).rejects.toThrow("The file changed.");
  expect([stack.undoLabel?.(enUS), await x("a")]).toEqual(["Move Keys", 1]);
  fail = false;
  await stack.undo(true);
  expect(await x("a")).toBe(0);
  await stack.redo();
  expect(ran).toEqual([
    "undo force=false world x=1",
    "undo force=true world x=1",
    "redo force=false world x=1",
  ]);

  // A group of only actions sends the World nothing.
  const batches = sent.length;
  await stack.group(label("Delete Keys"), () =>
    stack.recordAction({ undo: async () => void ran.push("u"), redo: async () => {} }),
  );
  await stack.undo();
  expect([sent.length, ran.at(-1)]).toEqual([batches, "u"]);
  // An action outside any group is not undoable.
  stack.recordAction({ undo: async () => {}, redo: async () => {} });
  expect(stack.undoLabel?.(enUS)).toBe("Move Keys");
});

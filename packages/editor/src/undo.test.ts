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
  /** What the stack's batches wait for. */
  let held: Promise<void> = Promise.resolve();
  const stack = createUndoStack({
    async apply(ops) {
      sent.push(ops);
      await held;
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
  /** A write of the Editor the caller records. */
  const unrecorded = (...ops: WorldOp[]) => editor.call("world.apply", { ops });
  /** A write of the Editor as the Undo Group `name`, which joins the last one with the key `join`. */
  const edit = (name: string, op: WorldOp, join?: string) =>
    stack.group(label(name), async (group) => group.record(await unrecorded(op)), join);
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
    edit,
    unrecorded,
    /** Makes the stack's batches wait until the function it answers is called. */
    hold() {
      const { promise, resolve } = Promise.withResolvers<void>();
      held = promise;
      return resolve;
    },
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
  const { stack, unrecorded, exists, selection } = await stackOnMain();
  expect(stack).toMatchObject({ canUndo: false, canRedo: false, depth: 0 });

  await stack.group(label("Create Empty Entity"), async (group) => {
    for (const sceneId of ["a", "b"]) {
      group.record(
        await unrecorded({ op: "spawn", sceneId, components: { "icicle.Transform": {} } }),
      );
    }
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
  const { stack, edit, unrecorded, x, sent } = await stackOnMain();
  await edit("Create", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  const drag = stack.begin(label("Move"));
  for (const at of [1, 2, 2, 3]) drag.record(await unrecorded(move("a", at)));
  drag.end();
  expect(stack.depth).toBe(2);

  sent.length = 0;
  await stack.undo();
  expect(await x("a")).toBe(0);
  expect(sent).toEqual([[expect.objectContaining({ op: "insert", entity: "a" })]]);

  await stack.redo();
  expect(await x("a")).toBe(3);
});

test("a group begun with the join key of the last group, still on top, joins it; any other key starts a new one", async () => {
  const { stack, edit, x } = await stackOnMain();
  await edit("Create", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  for (const at of [1, 2, 3]) {
    await edit("Change Position", move("a", at), "a/position");
  }
  expect(stack.depth).toBe(2);
  await edit("Change Position", move("a", 4), "a/scale");
  expect(stack.depth).toBe(3);

  await stack.undo();
  await stack.undo();
  expect(await x("a")).toBe(0);
  await stack.redo();
  // After an undo or redo a group never joins the one before.
  await edit("Change Position", move("a", 5), "a/position");
  expect(stack.depth).toBe(3);
});

test("a cancelled drag puts back the values and the Selection it started from and leaves no Undo Group", async () => {
  const { stack, edit, unrecorded, x, selection } = await stackOnMain();
  await edit("Create", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  selection.set(["a"]);
  const drag = stack.begin(label("Move"));
  for (const at of [1, 2]) drag.record(await unrecorded(move("a", at)));
  selection.set(["copy"]);
  await drag.cancel();
  expect([await x("a"), selection.get()]).toEqual([0, ["a"]]);
  expect(stack.depth).toBe(1);
  expect(stack.undoLabel?.(enUS)).toBe("Create");
});

test("a new Undo Group clears the redos, and one without writes leaves the stack as it was", async () => {
  const { stack, edit } = await stackOnMain();
  await edit("Create A", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  await stack.undo();
  await stack.group(label("Nothing"), () => {});
  expect(stack.redoLabel?.(enUS)).toBe("Create A");

  await edit("Create B", { op: "spawn", sceneId: "b", components: { "icicle.Transform": {} } });
  expect(stack).toMatchObject({ canRedo: false, depth: 1 });
  expect(stack.undoLabel?.(enUS)).toBe("Create B");
});

test("undo reverts only the Editor's own group around an agent's writes, and fails with icicle.conflict when the agent changed what it would revert", async () => {
  const { stack, edit, agent, x, exists } = await stackOnMain();
  await edit("Create", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  await agent.call("world.apply", {
    ops: [{ op: "spawn", sceneId: "agent", components: { "icicle.Transform": {} } }],
  });
  await edit("Move", move("a", 1));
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
  const { stack, edit } = await stackOnMain();
  for (let i = 0; i < 257; i++) {
    await edit(`Create ${i}`, { op: "spawn", sceneId: `e${i}`, components: {} });
  }
  expect(stack.depth).toBe(256);
  for (let i = 0; i < 256; i++) await stack.undo();
  expect([stack.canUndo, stack.redoLabel?.(enUS)]).toEqual([false, "Create 1"]);
});

test("the stack's position names the state of the groups: undo and redo come back to it, a new group never does, and clear starts over", async () => {
  const { stack, edit } = await stackOnMain();
  const spawn = (sceneId: string) =>
    edit("Create", { op: "spawn", sceneId, components: { "icicle.Transform": {} } });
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
  const { stack, edit, selection, sets } = await stackOnMain();
  await edit("Create", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  const saved = stack.position;
  selection.set(["a"]);
  await stack.group(label("Change Roughness"), (group) =>
    group.record({ undo: async () => {}, redo: async () => {} }),
  );
  expect(stack.position).toBe(saved);
  await stack.undo();
  await stack.redo();
  expect(stack.position).toBe(saved);
  // The Selection is what it was, so it is not set again and the Inspector stays on the Asset.
  expect(sets()).toBe(0);
});

test("a write outside the World joins the group as an action: undo runs its undo, then the World's inverse; redo runs the World first, then its redo; a failing one keeps the stack", async () => {
  const { stack, edit, unrecorded, sent, x } = await stackOnMain();
  await edit("Create", { op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  const ran: string[] = [];
  let fail = false;
  await stack.group(label("Move Keys"), async (group) => {
    group.record(await unrecorded(move("a", 1)));
    group.record({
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
  await stack.group(label("Delete Keys"), (group) =>
    group.record({ undo: async () => void ran.push("u"), redo: async () => {} }),
  );
  await stack.undo();
  expect([sent.length, ran.at(-1)]).toEqual([batches, "u"]);
  expect(stack.undoLabel?.(enUS)).toBe("Move Keys");
});

/** A stack on an App with the Entity `a` at 0, and nothing to undo. */
async function withA() {
  const s = await stackOnMain();
  await s.unrecorded({ op: "spawn", sceneId: "a", components: { "icicle.Transform": {} } });
  return s;
}
const gesture = { stop: () => {} };

test("a gesture's group outlasts a command run beside it, and closes once however often it ends", async () => {
  const { stack, unrecorded, x } = await withA();
  const drag = stack.begin(label("Move"), gesture);
  await stack.group(label("Play"), () => {});
  expect(stack.depth).toBe(0);
  drag.record(await unrecorded(move("a", 1)));
  drag.end();
  drag.end();
  expect([stack.depth, stack.undoLabel?.(enUS)]).toEqual([1, "Move"]);
  // Its group is closed: it neither adds to it nor takes it back.
  drag.record(await unrecorded(move("a", 2)));
  await drag.cancel();
  expect([stack.depth, await x("a")]).toEqual([1, 2]);
});

test("cancelling a stack's gestures stops each, waits for the writes under way and takes them back, while a new gesture begins", async () => {
  const { stack, unrecorded, x } = await withA();
  let stopped = 0;
  const sending = Promise.withResolvers<void>();
  const drag = stack.begin(label("Move"), {
    stop() {
      stopped++;
      return sending.promise;
    },
  });
  drag.record(await unrecorded(move("a", 1)));
  const cancelled = stack.cancel();
  expect(stopped).toBe(1);
  const next = stack.begin(label("Create"), gesture);
  next.record(await unrecorded({ op: "spawn", sceneId: "b", components: {} }));
  drag.record(await unrecorded(move("a", 2)));
  sending.resolve();
  await cancelled;
  expect(await x("a")).toBe(0);
  drag.end();
  await drag.cancel();
  expect([stack.depth, stopped]).toEqual([0, 1]);
  next.end();
  expect([stack.depth, stack.undoLabel?.(enUS)]).toEqual([1, "Create"]);
});

test("groups open at once each keep only their own writes, and go on the stack as they close", async () => {
  const { stack, edit, unrecorded, x, exists } = await withA();
  const slow = stack.begin(label("Place"));
  const never = stack.begin(label("Rebuild"));
  await edit("Move", move("a", 1));
  expect([stack.depth, stack.undoLabel?.(enUS)]).toEqual([1, "Move"]);
  slow.record(await unrecorded({ op: "spawn", sceneId: "b", components: {} }));
  slow.end();
  expect([stack.depth, stack.undoLabel?.(enUS)]).toEqual([2, "Place"]);
  await stack.undo();
  expect([await exists("b"), await x("a")]).toEqual([false, 1]);
  await stack.undo();
  expect(await x("a")).toBe(0);
  never.end();
  expect([stack.depth, stack.redoLabel?.(enUS)]).toEqual([0, "Move"]);
});

test("cancelling a stack's gestures takes back each from the last begun, and leaves a command under way what it wrote", async () => {
  const { stack, unrecorded, x, selection } = await withA();
  selection.set(["a"]);
  const command = stack.begin(label("Play"));
  command.record(await unrecorded(move("a", 1)));
  const drag = stack.begin(label("Move"), gesture);
  drag.record(await unrecorded(move("a", 2)));
  selection.set(["b"]);
  const other = stack.begin(label("Scale"), gesture);
  other.record(await unrecorded(move("a", 3)));
  await stack.cancel();
  expect([await x("a"), selection.get(), stack.depth]).toEqual([1, ["a"], 0]);
  command.record(await unrecorded(move("a", 5)));
  command.end();
  expect([stack.depth, stack.undoLabel?.(enUS)]).toEqual([1, "Play"]);
  await stack.undo();
  expect(await x("a")).toBe(0);
});

test("a gesture let go of with a last write stays open for it, taken back by its own cancel alone", async () => {
  const { stack, unrecorded, x } = await withA();
  const drag = async (to: number) => {
    const { promise, resolve } = Promise.withResolvers<void>();
    const group = stack.begin(label("Move"), gesture);
    group.end(promise.then(async () => group.record(await unrecorded(move("a", to)))));
    await stack.cancel();
    return { group, resolve };
  };
  const kept = await drag(1);
  kept.resolve();
  await expect.poll(() => stack.depth).toBe(1);

  const dropped = await drag(2);
  dropped.group.record(await unrecorded(move("a", 3)));
  await dropped.group.cancel();
  expect([await x("a"), stack.depth]).toEqual([1, 1]);
});

test("until a group that joins the last one closes, the last one can be undone, and then they do not join", async () => {
  const { stack, edit, unrecorded, x } = await withA();
  await edit("Nudge", move("a", 1), "nudge");
  const next = stack.begin(label("Nudge"), { join: "nudge" });
  expect(stack.depth).toBe(1);
  await stack.undo();
  next.record(await unrecorded(move("a", 2)));
  next.end();
  expect([stack.depth, stack.canRedo]).toEqual([1, false]);
  await stack.undo();
  expect(await x("a")).toBe(0);
});

test("a cancelled gesture whose values another client changed stays on the stack, so the Scene still counts as changed", async () => {
  const { stack, unrecorded, agent, x } = await withA();
  const position = stack.position;
  const drag = stack.begin(label("Move"), gesture);
  drag.record(await unrecorded(move("a", 1)));
  await agent.call("world.apply", { ops: [move("a", 7)] });
  await drag.cancel();
  expect([await x("a"), stack.depth]).toEqual([7, 1]);
  expect(stack.position).not.toBe(position);
  await stack.undo(true);
  expect(await x("a")).toBe(0);
});

test("clear stops the gestures under way without writing anything back, and no write of theirs lands on the stack after", async () => {
  const { stack, edit, unrecorded, sent } = await withA();
  let stopped = 0;
  const drag = stack.begin(label("Move"), { stop: () => void stopped++ });
  drag.record(await unrecorded(move("a", 1)));
  stack.clear();
  drag.record(await unrecorded(move("a", 2)));
  drag.end();
  await drag.cancel();
  expect([stopped, sent.length, stack.depth]).toEqual([1, 0, 0]);
  await edit("Move", move("a", 3));
  expect(stack.depth).toBe(1);
});

test("a clear while a cancelled gesture waits for its writes drops what it would write back", async () => {
  const { stack, unrecorded, sent } = await withA();
  const sending = Promise.withResolvers<void>();
  const drag = stack.begin(label("Move"), { stop: () => sending.promise });
  drag.record(await unrecorded(move("a", 1)));
  const cancelled = drag.cancel();
  stack.clear();
  sending.resolve();
  await cancelled;
  expect([sent.length, stack.depth]).toEqual([0, 0]);
});

test("an undo asked while another is under way undoes the group before it, never the same one twice", async () => {
  const { stack, edit, sent, hold, x } = await withA();
  for (const at of [1, 2, 3]) {
    await edit(`Move ${at}`, move("a", at));
  }
  const go = hold();
  const undone = [stack.undo(), stack.undo(), stack.redo()];
  go();
  expect((await Promise.all(undone)).map((l) => l?.(enUS))).toEqual(["Move 3", "Move 2", "Move 2"]);
  expect([sent.length, stack.depth, await x("a")]).toEqual([3, 2, 2]);
});

test("a group that closes while an undo is under way goes on the stack after it and never joins the one undone", async () => {
  const { stack, edit, hold } = await withA();
  await edit("Move", move("a", 1), "a");
  const go = hold();
  const undone = stack.undo();
  await Promise.resolve();
  await edit("Create", { op: "spawn", sceneId: "b", components: {} }, "a");
  go();
  await undone;
  await stack.cancel();
  expect([stack.depth, stack.undoLabel?.(enUS), stack.canRedo]).toEqual([1, "Create", false]);
});

test("a stack with another for its file writes keeps those there: a gesture ends and is cancelled on both", async () => {
  const main = await withA();
  const play = createUndoStack({
    apply: () => Promise.reject(new Error("The Play App is gone.")),
    selection: { current: NO_SELECTION, set: () => {} },
    files: main.stack,
  });
  const ran: string[] = [];
  const action = (name: string) => ({
    undo: async () => void ran.push(`undo ${name}`),
    redo: async () => {},
  });
  const kept = play.begin(label("Change Roughness"), gesture);
  kept.record(action("kept"));
  kept.end();
  expect([play.depth, main.stack.depth]).toEqual([0, 1]);

  const dropped = play.begin(label("Change Roughness"), gesture);
  dropped.record(action("dropped"));
  await play.cancel();
  dropped.end();
  expect([ran, main.stack.depth]).toEqual([["undo dropped"], 1]);
});

test("after a clear, undos work on though one before it never got its answer", async () => {
  const { stack, edit, hold, x } = await withA();
  await edit("Move", move("a", 1));
  hold();
  void stack.undo();
  await Promise.resolve();
  stack.clear();
  hold()();
  await edit("Move", move("a", 2));
  expect((await stack.undo())?.(enUS)).toBe("Move");
  await stack.cancel();
  expect(await x("a")).toBe(1);
});

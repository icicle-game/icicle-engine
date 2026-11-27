// The Entity tree laid out and dragged by Chromium, beside an App the test builds and serves.
import {
  type Changes,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type Optional,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { cleanup, render, screen } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import { userEvent } from "vitest/browser";
import type { Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { entityTree } from "./entity-tree.ts";
import { inspector } from "./inspector.ts";
import { attachKeymap } from "./keymap.ts";
import type { CommandUi } from "./menu.tsx";
import { state } from "./state.ts";
import { themeCss } from "./theme/tokens.ts";
import { TreePanel } from "./tree-panel.tsx";
import { undoStack } from "./undo-stack.ts";

let detach = () => {};
afterEach(() => {
  detach();
  cleanup();
});

/**
 * The tree, keys bound, of roots `a`, `b` and `p`, each placed apart, and `p` turned with `c1`
 * and `c2` under it.
 */
async function showTree() {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const updates: Promise<void>[] = [];
  const client = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        updates.push(session.tree.apply(JSON.parse(message).params.result as Changes));
      },
    }),
  );
  const placed = (translation: number[], rotation = [0, 0, 0, 1]) => ({
    "icicle.Transform": { translation, rotation, scale: [1, 1, 1] },
  });
  const quarterTurn = [0, Math.SQRT1_2, 0, Math.SQRT1_2];
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: placed([1, 0, 0]), sceneId: "a" },
      { op: "spawn", components: placed([0, 2, 0]), sceneId: "b" },
      { op: "spawn", components: placed([5, 0, 0], quarterTurn), sceneId: "p" },
      {
        op: "spawn",
        components: { ...placed([0, 0, 1]), "icicle.ChildOf": { parent: "p" } },
        sceneId: "c1",
      },
      {
        op: "spawn",
        components: { ...placed([0, 0, 2]), "icicle.ChildOf": { parent: "p" } },
        sceneId: "c2",
      },
    ],
  });
  app.step(0);
  const session = {
    client,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as Session;
  await session.tree.load();
  await client.call("rpc.subscribe", { method: "world.changes" });
  const commands = createEditorCommands({
    apps: { session: () => session, edit: () => session, shown: () => "edit", apps: () => [] },
    dock: {},
    mac: false,
    keyOverrides: state({}),
    report: session.report,
  } as unknown as CommandContext);
  const ui: CommandUi = { commands, mac: false };
  render(() => (
    <div
      class="dockview-theme-icicle"
      data-panel="tree"
      style={{ width: "300px", height: "400px", display: "flex" }}
    >
      <style>{themeCss()}</style>
      <TreePanel session={session} ui={ui} />
    </div>
  ));
  detach = attachKeymap(document, commands, false);
  /** Each Entity's Scene Id and its parent's, in the Hierarchy order. */
  const hierarchy = async () => {
    await Promise.all(updates.splice(0));
    const { order } = await client.call("world.hierarchy", {});
    return Promise.all(
      order.map(async (entity) => {
        const { sceneId, components } = await client.call("world.get_components", { entity });
        const parent = (components["icicle.ChildOf"] as Optional<{ parent: number }>)?.parent;
        const up = parent && (await client.call("world.get_components", { entity: parent }));
        return [sceneId, up ? up.sceneId : null];
      }),
    );
  };
  /** Where `name` is in the world, a Step from now. */
  const world = async (name: string) => {
    app.step(0);
    const { components } = await client.call("world.get_components", { entity: name });
    return (components["icicle.GlobalTransform"] as { matrix: number[] }).matrix;
  };
  return { session, hierarchy, world };
}

const row = (name: string) => screen.getByRole("treeitem", { name });

function expectNear(got: readonly number[], want: readonly number[]) {
  for (const [i, x] of got.entries()) expect(x).toBeCloseTo(want[i] as number, 5);
}

test("over the top quarter of a row the insertion line sits on its top edge, indented to its level", async () => {
  await showTree();
  const data = new DataTransfer();
  row("a").dispatchEvent(new DragEvent("dragstart", { bubbles: true, dataTransfer: data }));
  const box = row("c2").getBoundingClientRect();
  row("c2").dispatchEvent(
    new DragEvent("dragover", {
      bubbles: true,
      cancelable: true,
      clientX: box.left + 40,
      clientY: box.top + 2,
      dataTransfer: data,
    }),
  );
  flush();
  const line = document.querySelector(".icicle-tree-drop-line")?.getBoundingClientRect();
  const twisty = row("c2").querySelector(".icicle-tree-twisty")?.getBoundingClientRect();
  expect(line?.height).toBe(2);
  expect(Math.abs((line?.top ?? 0) + 1 - box.top)).toBeLessThanOrEqual(1);
  expect(Math.abs((line?.left ?? 0) - (twisty?.left ?? 0))).toBeLessThanOrEqual(1);
  row("a").dispatchEvent(new DragEvent("dragend", { bubbles: true, dataTransfer: data }));
  flush();
  expect(document.querySelector(".icicle-tree-drop-line")).toBeNull();
});

test("two selected rows dragged between two children of another parent land there in their order, where they were in the world, as one Undo Group", async () => {
  const { session, hierarchy, world } = await showTree();
  const was = { a: await world("a"), b: await world("b") };
  await session.inspect.select(["b", "a"]);

  await userEvent.dragAndDrop(row("a"), row("c2"), { targetPosition: { x: 40, y: 2 } });

  await vi.waitFor(async () =>
    expect(await hierarchy()).toEqual([
      ["p", null],
      ["c1", "p"],
      ["a", "p"],
      ["b", "p"],
      ["c2", "p"],
    ]),
  );
  expectNear(await world("a"), was.a);
  expectNear(await world("b"), was.b);

  await session.undo.undo();
  expect(await hierarchy()).toEqual([
    ["a", null],
    ["b", null],
    ["p", null],
    ["c1", "p"],
    ["c2", "p"],
  ]);
  expect(session.undo.undoable()).toBe(false);
});

test("Alt+↓, Alt+← and Alt+↑ on a row move its Entity down among its siblings, out of its parent and up, and the row keeps the focus", async () => {
  const { session, hierarchy } = await showTree();
  await userEvent.click(row("c1"));
  await vi.waitFor(() => expect(session.inspect.selected()?.sceneId).toBe("c1"));
  expect(document.activeElement).toBe(row("c1"));

  await userEvent.keyboard("{Alt>}{ArrowDown}{/Alt}");

  await vi.waitFor(async () =>
    expect(await hierarchy()).toEqual([
      ["a", null],
      ["b", null],
      ["p", null],
      ["c2", "p"],
      ["c1", "p"],
    ]),
  );
  await vi.waitFor(() => expect(document.activeElement).toBe(row("c1")));

  await userEvent.keyboard("{Alt>}{ArrowLeft}{/Alt}");

  await vi.waitFor(async () =>
    expect(await hierarchy()).toEqual([
      ["a", null],
      ["b", null],
      ["p", null],
      ["c2", "p"],
      ["c1", null],
    ]),
  );
  await vi.waitFor(() => expect(document.activeElement).toBe(row("c1")));

  await userEvent.keyboard("{Alt>}{ArrowUp}{/Alt}");

  await vi.waitFor(async () =>
    expect(await hierarchy()).toEqual([
      ["a", null],
      ["b", null],
      ["c1", null],
      ["p", null],
      ["c2", "p"],
    ]),
  );
  await vi.waitFor(() => expect(document.activeElement).toBe(row("c1")));
});

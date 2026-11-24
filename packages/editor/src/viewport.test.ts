import { createRoot, flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { state } from "./state.ts";
import { showSelection } from "./viewport.ts";

let dispose = () => {};
afterEach(() => dispose());

/** A Session whose Selection is `selection`, and the calls `showSelection` makes on it. */
function setUp(windows?: string[]) {
  const calls: { method: string; params: unknown }[] = [];
  const selection = state<readonly { entity: number }[]>([]);
  const session = {
    client: {
      call: vi.fn(async (method: string, params: unknown) => {
        calls.push({ method, params });
        return null;
      }),
    },
    inspect: { selection: selection.get },
    undo: {},
    tree: { entities: () => new Map<number, TreeEntity>() },
    report: (e: Error) => expect.unreachable(e.message),
  } as unknown as Session;
  dispose = createRoot((d) => {
    showSelection(session, windows);
    return d;
  });
  flush();
  return { calls, selection };
}

test("the Highlight follows the Selection on every Window, and the Render Hiding is sent", async () => {
  const { calls, selection } = setUp();
  selection.set([{ entity: 7 }]);
  flush();
  expect(calls).toEqual([
    { method: "render.set_highlight", params: { entities: [] } },
    { method: "render.set_hidden", params: { entities: [] } },
    { method: "render.set_highlight", params: { entities: [7] } },
  ]);
});

test("given Windows, as during Play, the Highlight goes to those Windows alone and the Render Hiding is left as it is", async () => {
  const { calls, selection } = setUp(["viewport"]);
  selection.set([{ entity: 7 }]);
  flush();
  expect(calls).toEqual([
    { method: "render.set_highlight", params: { entities: [], windows: ["viewport"] } },
    { method: "render.set_highlight", params: { entities: [7], windows: ["viewport"] } },
  ]);
});

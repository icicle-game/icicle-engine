import type { Optional, WorldOp } from "@icicle-engine/core/protocol-client";
import { createRoot, flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { defaultCamera } from "./editor-camera.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { renderHiding } from "./render-hiding.ts";
import { state } from "./state.ts";
import { controlViewport, showSelection, type ViewportControl } from "./viewport.ts";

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
    hiding: windows ? undefined : renderHiding(),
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

test("a Viewport whose Window has no View yet, as a paused App's before its next Redraw, looks again until it has one and then draws the ground grid", async () => {
  vi.useFakeTimers();
  try {
    const calls: { method: string; params: unknown }[] = [];
    let views: object[] = [];
    const session = {
      client: {
        call: vi.fn(async (method: string, params: unknown) => {
          calls.push({ method, params });
          return method === "render.view_info" ? { views, windows: [] } : null;
        }),
      },
      inspect: { selected: () => undefined, selection: () => [], values: () => new Map() },
      tree: { entities: () => new Map() },
      undo: {},
      report: (e: Error) => expect.unreachable(e.message),
    } as unknown as Session;
    dispose = createRoot((d) => {
      controlViewport(session, document.createElement("canvas"), {
        window: "viewport",
        mac: false,
        axes: () => "world",
        mode: () => "translate",
        preset: () => "perspective",
        viewMode: () => "lit",
        snap: () => undefined,
        grid: () => true,
        carried: defaultCamera,
      });
      return d;
    });
    flush();
    await vi.advanceTimersByTimeAsync(50);
    const grid = {
      method: "render.set_grid",
      params: { window: "viewport", grid: { plane: "xz" } },
    };
    expect(calls).not.toContainEqual(grid);
    views = [
      {
        window: "viewport",
        override: true,
        path: "icicle.forwardPlus",
        viewport: [0, 0, 300, 150],
        view: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1],
        projection: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0],
      },
    ];
    await vi.advanceTimersByTimeAsync(1000);
    expect(calls).toContainEqual(grid);
  } finally {
    vi.useRealTimers();
  }
});

test("an Asset placed on a Viewport whose Window got its View since the last look, as when a long first frame ended, lands by that View", async () => {
  vi.useFakeTimers();
  try {
    const calls: { method: string; params: unknown }[] = [];
    let views: object[] = [];
    /** The ops of each undo group applied. */
    const applied: WorldOp[][] = [];
    const session = {
      client: {
        call: vi.fn(async (method: string, params: unknown) => {
          calls.push({ method, params });
          return method === "render.view_info" ? { views, windows: [] } : null;
        }),
      },
      inspect: {
        selected: () => undefined,
        selection: () => [],
        values: () => new Map(),
        select: async () => {},
      },
      undo: {
        apply: async (ops: WorldOp[]) => {
          applied.push(ops);
          return { results: [{ entity: 9 }] };
        },
      },
      tree: {
        entities: () => new Map<number, TreeEntity>(),
        freshSceneId: (name: string) => `${name}-1`,
      },
      schemas: { "icicle.SceneInstance": {} },
      scene: { path: () => "scenes/main.iscene" },
      report: (e: Error) => expect.unreachable(e.message),
    } as unknown as Session;
    let control: Optional<ViewportControl>;
    dispose = createRoot((d) => {
      control = controlViewport(session, document.createElement("canvas"), {
        window: "viewport",
        mac: false,
        axes: () => "world",
        mode: () => "translate",
        preset: () => "perspective",
        viewMode: () => "lit",
        snap: () => undefined,
        grid: () => true,
        carried: defaultCamera,
      });
      return d;
    });
    flush();
    // A perspective View 5 m up +Y looking straight down over 400×300 pixels: its middle sees the origin.
    views = [
      {
        window: "viewport",
        override: true,
        path: "icicle.forwardPlus",
        viewport: [0, 0, 400, 300],
        view: [1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, -5, 1],
        projection: [
          1.8106601717798212, 0, 0, 0, 0, 2.414213562373095, 0, 0, 0, 0, 0.001001001001001001, -1,
          0, 0, 0.1001001001001001, 0,
        ],
      },
    ];
    await control?.place({
      ref: "icicle.scene:models/tri.glb#scene",
      kind: "icicle.scene",
      name: "tri",
    });
    expect(calls).toContainEqual({
      method: "render.pick",
      params: { window: "viewport", x: 200, y: 150 },
    });
    expect(applied).toHaveLength(1);
    const [op] = applied[0] as [
      {
        op: string;
        sceneId: string;
        components: { "icicle.Transform": { translation: number[] } };
      },
    ];
    expect(op).toMatchObject({ op: "spawn", sceneId: "tri-1" });
    op.components["icicle.Transform"].translation.forEach((v, i) => {
      expect(v).toBeCloseTo([0, 0, 0][i] as number, 5);
    });
  } finally {
    vi.useRealTimers();
  }
});

import {
  type HostApp,
  IcicleError,
  type Optional,
  type WorldOp,
} from "@icicle-engine/core/protocol-client";
import { fireEvent } from "@solidjs/testing-library";
import { createRoot, flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import type { TreeEntity } from "./entity-tree.ts";
import { defaultGameSettings, type GameSettings } from "./game-view.ts";
import { defaultViewportLayout } from "./layout.ts";
import { renderHiding } from "./render-hiding.ts";
import { defaultSnap } from "./snap.ts";
import { state } from "./state.ts";
import { createViewportHost, type ViewportHost } from "./viewport-host.ts";

let dispose = () => {};
afterEach(() => {
  dispose();
  dispose = () => {};
  document.body.replaceChildren();
});

const hostApp = (appId: string, more: Partial<HostApp> = {}): HostApp => ({
  appId,
  mode: appId === "play" ? "play" : "edit",
  game: "src/game.ts",
  executor: "worker",
  generation: 0,
  instance: `${appId}-1`,
  status: "running",
  ...more,
});

interface RecordedCall {
  readonly method: string;
  readonly params: unknown;
}

interface FakeSession {
  readonly session: Session;
  readonly calls: RecordedCall[];
  readonly applied: WorldOp[][];
  readonly selection: ReturnType<typeof state<readonly { entity: number; sceneId?: string }[]>>;
  views: object[];
  bounds: { min: number[]; max: number[] };
}

function fakeSession(
  report: (e: Error) => void,
  options: {
    views?: object[];
    frameStats?: object;
    perf?: object;
  } = {},
): FakeSession {
  const calls: RecordedCall[] = [];
  const applied: WorldOp[][] = [];
  const selection = state<readonly { entity: number; sceneId?: string }[]>([]);
  const values = state(new Map<number, Record<string, unknown>>());
  const fake: FakeSession = {
    calls,
    applied,
    selection,
    views: options.views ?? [],
    bounds: { min: [0, 0, 0], max: [2, 2, 2] },
    session: {
      client: {
        call: vi.fn(async (method: string, params: unknown) => {
          calls.push({ method, params });
          if (method === "render.view_info") return { views: fake.views, windows: [] };
          if (method === "render.bounds") return fake.bounds;
          if (method === "render.pick") return { entity: null };
          if (method === "render.frame_stats") return options.frameStats ?? { completedFps: 60 };
          if (method === "perf.read") {
            return (
              options.perf ?? {
                timings: { schedules: { update: 3.5 } },
                counters: { "icicle.render.draws": 12, "icicle.entities": 42 },
              }
            );
          }
          return null;
        }),
      },
      inspect: {
        selection: selection.get,
        selected: () => selection.get().at(-1),
        values: values.get,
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
      hiding: renderHiding(),
      report,
    } as unknown as Session,
  };
  return fake;
}

function setUp(options: { addWindow?: (appId: string, window: string) => Promise<void> } = {}) {
  const appsList = state<readonly HostApp[]>([]);
  const editSession = state<Optional<Session>>(undefined);
  const playSession = state<Optional<Session>>(undefined);
  const openError = state<Optional<string>>(undefined);
  const viewportVisible = state(true);
  const gameVisible = state(true);
  const gameSettings = state<GameSettings>(defaultGameSettings);
  const report = vi.fn();
  const shown = () => (appsList.get().some((a) => a.appId === "play") ? "play" : "edit");

  let host!: ViewportHost;
  const addWindow = vi.fn(
    options.addWindow ??
      (async (appId: string, window: string) => {
        host.canvas(appId, window);
      }),
  );

  host = createViewportHost(document, {
    apps: {
      apps: appsList.get,
      shown,
      edit: editSession.get,
      session: () => (shown() === "play" ? playSession.get() : editSession.get()),
      addWindow,
    },
    settings: {
      snap: () => false,
      steps: () => defaultSnap,
      grid: () => true,
    },
    gameSettings: gameSettings.get,
    panelShown: (panel) => (panel === "viewport" ? viewportVisible.get() : gameVisible.get()),
    openError: openError.get,
    mac: false,
    report,
  });

  document.body.append(host.viewportElement, host.gameElement);
  dispose = createRoot((d) => {
    host.attach();
    return d;
  });
  flush();

  const cell = (i: number) =>
    host.viewportElement.querySelector(`[data-cell="${i}"]`) as HTMLElement;
  const shownCells = () =>
    [0, 1, 2, 3]
      .filter((i) => !cell(i).hidden)
      .map((i) => ("focused" in cell(i).dataset ? `${i}*` : `${i}`));

  return {
    host,
    cell,
    shownCells,
    appsList,
    editSession,
    playSession,
    openError,
    viewportVisible,
    gameVisible,
    gameSettings,
    addWindow,
    report,
  };
}

test("canvases mount in their cells or Game View, follow split and App visibility, and pointer or focus changes the focused cell", () => {
  const { host, cell, shownCells, appsList } = setUp();
  const main = host.canvas("edit", "main");
  const second = host.canvas("edit", "viewport-2");
  const playViewport = host.canvas("play", "viewport");
  const playMain = host.canvas("play", "main");

  expect(main?.parentElement).toBe(cell(0));
  expect(second?.parentElement).toBe(cell(1));
  expect(cell(3).dataset.window).toBe("viewport-4");
  expect(playViewport?.parentElement).toBe(host.viewportElement);
  expect(playMain?.parentElement).toBe(host.gameElement);
  expect(playMain?.tabIndex).toBe(0);
  expect(host.canvas("edit", "viewport-9")).toBeUndefined();
  expect(host.canvas("edit", "viewport")).toBeUndefined();
  expect(host.canvas("play", "viewport-2")).toBeUndefined();

  // While no App is listed, canvases stay hidden while cells keep their layout places.
  expect([main?.hidden, playViewport?.hidden, playMain?.hidden]).toEqual([true, true, true]);
  expect(shownCells()).toEqual(["0"]);

  // Replacing an earlier canvas removes the previous one.
  const replaced = host.canvas("edit", "viewport-2");
  expect([...cell(1).querySelectorAll("canvas")]).toEqual([replaced]);

  // Listing Edit shows Edit canvases and the split's cells.
  appsList.set([hostApp("edit")]);
  flush();
  expect(shownCells()).toEqual(["0"]);
  expect([main?.hidden, playViewport?.hidden, playMain?.hidden]).toEqual([false, true, true]);

  host.layout.set({ ...defaultViewportLayout, split: 4, focused: 2 });
  flush();
  expect(shownCells()).toEqual(["0", "1", "2*", "3"]);
  expect(host.viewportElement.dataset.split).toBe("4");

  // Pointer press or focus inside a cell focuses it.
  const third = host.canvas("edit", "viewport-3") as HTMLCanvasElement;
  expect(third.hidden).toBe(false);
  fireEvent.pointerDown(third, { button: 2 });
  flush();
  expect(host.layout.get().focused).toBe(2);
  fireEvent.focusIn(cell(3));
  flush();
  expect(host.layout.get().focused).toBe(3);
  expect(shownCells()).toEqual(["0", "1", "2", "3*"]);

  // Listing Play hides cells and Edit canvases and shows Play's canvases.
  appsList.set([hostApp("edit"), hostApp("play")]);
  flush();
  expect(shownCells()).toEqual([]);
  expect([main?.hidden, playViewport?.hidden, playMain?.hidden]).toEqual([true, false, false]);

  // Stopping Play returns to the split's cells.
  appsList.set([hostApp("edit")]);
  flush();
  expect(shownCells()).toEqual(["0", "1", "2", "3*"]);
  expect([main?.hidden, playViewport?.hidden, playMain?.hidden]).toEqual([false, true, true]);
});

test("splitting 1 to 2 to 4 adds each Edit Window once and toggles render.set_enabled as cells or the Viewport panel hide", async () => {
  const { host, appsList, editSession, viewportVisible, addWindow, report } = setUp();
  const edit = fakeSession(report);
  host.canvas("edit", "main");
  appsList.set([hostApp("edit")]);
  editSession.set(edit.session);
  flush();

  const enabledCalls = () =>
    edit.calls
      .filter((c) => c.method === "render.set_enabled")
      .map((c) => c.params as { window: string; enabled: boolean });

  expect(addWindow).not.toHaveBeenCalled();
  expect(enabledCalls()).toEqual([{ window: "main", enabled: true }]);

  // Split 1 -> 2 adds viewport-2 and enables both.
  edit.calls.length = 0;
  host.layout.set({ ...defaultViewportLayout, split: 2, focused: 0 });
  flush();
  await vi.waitFor(() =>
    expect(enabledCalls()).toContainEqual({ window: "viewport-2", enabled: true }),
  );
  expect(addWindow).toHaveBeenCalledTimes(1);
  expect(addWindow).toHaveBeenCalledWith("edit", "viewport-2");

  // Split 2 -> 4 adds viewport-3 and viewport-4 without re-adding viewport-2.
  edit.calls.length = 0;
  host.layout.set({ ...defaultViewportLayout, split: 4, focused: 0 });
  flush();
  await vi.waitFor(() => {
    expect(enabledCalls()).toContainEqual({ window: "viewport-3", enabled: true });
    expect(enabledCalls()).toContainEqual({ window: "viewport-4", enabled: true });
  });
  expect(addWindow.mock.calls).toEqual([
    ["edit", "viewport-2"],
    ["edit", "viewport-3"],
    ["edit", "viewport-4"],
  ]);

  // Collapsing back to 1 (focused cell 2) disables the hidden cells while keeping cell 2 enabled.
  edit.calls.length = 0;
  host.layout.set({ ...defaultViewportLayout, split: 1, focused: 2 });
  flush();
  expect(enabledCalls()).toEqual([
    { window: "main", enabled: false },
    { window: "viewport-2", enabled: false },
    { window: "viewport-3", enabled: true },
    { window: "viewport-4", enabled: false },
  ]);

  // Hiding the Viewport panel disables rendering on every added Edit Window.
  edit.calls.length = 0;
  viewportVisible.set(false);
  flush();
  expect(enabledCalls()).toEqual([
    { window: "main", enabled: false },
    { window: "viewport-2", enabled: false },
    { window: "viewport-3", enabled: false },
    { window: "viewport-4", enabled: false },
  ]);

  // Showing the Viewport panel again re-enables only the shown cell.
  edit.calls.length = 0;
  viewportVisible.set(true);
  flush();
  expect(enabledCalls()).toEqual([
    { window: "main", enabled: false },
    { window: "viewport-2", enabled: false },
    { window: "viewport-3", enabled: true },
    { window: "viewport-4", enabled: false },
  ]);
  expect(report).not.toHaveBeenCalled();
});

test("addWindow ignores icicle.bad_state during a rebuild and reports other failures", async () => {
  let rejectWith: Error = new IcicleError("icicle.bad_state", "rebuilding");
  const { host, appsList, editSession, report } = setUp({
    addWindow: async () => {
      throw rejectWith;
    },
  });
  const edit = fakeSession(report);
  host.canvas("edit", "main");
  appsList.set([hostApp("edit")]);
  editSession.set(edit.session);
  host.layout.set({ ...defaultViewportLayout, split: 2, focused: 0 });
  flush();
  await Promise.resolve();
  expect(report).not.toHaveBeenCalled();

  rejectWith = new Error("canvas failed");
  host.layout.set({ ...defaultViewportLayout, split: 4, focused: 0 });
  flush();
  await vi.waitFor(() => expect(report).toHaveBeenCalledWith(rejectWith));
});

const viewOn = (window: string) => ({
  window,
  override: true,
  path: "icicle.forwardPlus",
  viewport: [0, 0, 400, 300],
  view: [1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 0, -5, 1],
  projection: [
    1.8106601717798212, 0, 0, 0, 0, 2.414213562373095, 0, 0, 0, 0, 0.001001001001001001, -1, 0, 0,
    0.1001001001001001, 0,
  ],
});

test("View Mode, cell labels, Focus Selection and Place act on the focused cell alone, and Edit sends unscoped Highlight and Render Hiding", async () => {
  const { host, cell, appsList, editSession, report } = setUp();
  const edit = fakeSession(report, {
    views: [viewOn("main"), viewOn("viewport-2")],
  });
  host.canvas("edit", "main");
  appsList.set([hostApp("edit")]);
  editSession.set(edit.session);
  host.layout.set({ ...defaultViewportLayout, split: 2, focused: 0 });
  flush();
  await vi.waitFor(() => expect(host.ready()).toBe(true));

  // Wait for viewport-2 to be added and controlled.
  fireEvent.pointerDown(cell(1));
  flush();
  await vi.waitFor(() => expect(host.ready()).toBe(true));

  // Edit sends unscoped Highlight and Render Hiding.
  edit.selection.set([{ entity: 7 }]);
  flush();
  expect(edit.calls).toContainEqual({
    method: "render.set_highlight",
    params: { entities: [7] },
  });
  expect(edit.calls).toContainEqual({
    method: "render.set_hidden",
    params: { entities: [] },
  });

  // View Mode changes cell 1 alone and updates its label.
  edit.calls.length = 0;
  host.viewMode.set("wireframe");
  flush();
  expect(edit.calls).toContainEqual({
    method: "render.set_view_mode",
    params: { window: "viewport-2", mode: "wireframe" },
  });
  expect(edit.calls).not.toContainEqual({
    method: "render.set_view_mode",
    params: { window: "main", mode: "wireframe" },
  });
  expect(cell(0).querySelector(".cell-label")?.textContent).toBe("Perspective · Lit");
  expect(cell(1).querySelector(".cell-label")?.textContent).toBe("Top · Wireframe");

  // Focus Selection moves cell 1's camera alone.
  edit.calls.length = 0;
  await host.focusSelection();
  await vi.waitFor(() =>
    expect(
      edit.calls.some(
        (c) =>
          c.method === "render.set_view_override" &&
          (c.params as { window: string }).window === "viewport-2",
      ),
    ).toBe(true),
  );
  expect(
    edit.calls.some(
      (c) =>
        c.method === "render.set_view_override" &&
        (c.params as { window: string }).window === "main",
    ),
  ).toBe(false);

  // Place drops on cell 1's Window.
  edit.calls.length = 0;
  await host.place({
    ref: "icicle.scene:models/box.glb#scene",
    kind: "icicle.scene",
    name: "box",
  });
  expect(edit.calls).toContainEqual({
    method: "render.pick",
    params: { window: "viewport-2", x: 200, y: 150 },
  });
  expect(edit.applied).toHaveLength(1);

  // Focusing cell 0 reads cell 0's View Mode.
  fireEvent.pointerDown(cell(0));
  flush();
  expect(host.viewMode.get()).toBe("lit");
  expect(report).not.toHaveBeenCalled();
});

test("rebuilding the Edit App carries over each cell's editor camera to the new Session", async () => {
  const { host, appsList, editSession, report } = setUp();
  const first = fakeSession(report, {
    views: [viewOn("main"), viewOn("viewport-2")],
  });
  first.selection.set([{ entity: 1 }]);
  first.bounds = { min: [20, 4, -2], max: [22, 6, 0] };

  host.canvas("edit", "main");
  appsList.set([hostApp("edit", { instance: "edit-1" })]);
  editSession.set(first.session);
  flush();
  await vi.waitFor(() => expect(host.ready()).toBe(true));

  // Move cell 0's camera by focusing the Entity at [21, 5, -1].
  await host.focusSelection();
  const sentOverride = (calls: RecordedCall[], window: string) =>
    calls
      .filter(
        (c) =>
          c.method === "render.set_view_override" &&
          (c.params as { window: string }).window === window,
      )
      .map(
        (c) =>
          (c.params as { override: { position: number[]; projection: { kind: string } } }).override,
      )
      .at(-1);

  await vi.waitFor(() => expect(sentOverride(first.calls, "main")).toBeDefined());
  const movedMain = sentOverride(first.calls, "main");

  // Split to 2: cell 1 starts at cell 0's pivot through its Top (orthographic) preset.
  host.layout.set({ ...defaultViewportLayout, split: 2, focused: 0 });
  flush();
  await vi.waitFor(() => expect(sentOverride(first.calls, "viewport-2")).toBeDefined());
  const movedSecond = sentOverride(first.calls, "viewport-2");
  expect(movedSecond?.projection.kind).toBe("orthographic");

  // Rebuild Edit App: new canvases + new Session carry over both cells' cameras.
  const rebuilt = fakeSession(report, {
    views: [viewOn("main"), viewOn("viewport-2")],
  });
  host.canvas("edit", "main");
  appsList.set([hostApp("edit", { instance: "edit-2", generation: 1 })]);
  editSession.set(rebuilt.session);
  flush();

  await vi.waitFor(() => {
    expect(sentOverride(rebuilt.calls, "main")).toEqual(movedMain);
    expect(sentOverride(rebuilt.calls, "viewport-2")).toEqual(movedSecond);
  });
  expect(report).not.toHaveBeenCalled();
});

test("entering Play adds the viewport Window, carries over the focused Edit camera, scopes Highlight to viewport alone, and resets on Stop", async () => {
  const { host, appsList, editSession, playSession, addWindow, report } = setUp();
  const edit = fakeSession(report, { views: [viewOn("main")] });
  edit.selection.set([{ entity: 3 }]);
  edit.bounds = { min: [8, 0, 0], max: [10, 2, 2] };

  host.canvas("edit", "main");
  appsList.set([hostApp("edit")]);
  editSession.set(edit.session);
  flush();
  await vi.waitFor(() => expect(host.ready()).toBe(true));

  const lastOverride = (calls: RecordedCall[], window: string) =>
    calls
      .filter(
        (c) =>
          c.method === "render.set_view_override" &&
          (c.params as { window: string }).window === window,
      )
      .map((c) => (c.params as { override: { position: number[] } }).override)
      .at(-1);

  await host.focusSelection();
  await vi.waitFor(() => expect(lastOverride(edit.calls, "main")).toBeDefined());
  const editCamera = lastOverride(edit.calls, "main");

  // Start Play: adds `viewport` Window, carries over focused Edit cell's camera, scopes Highlight.
  const play1 = fakeSession(report, { views: [viewOn("viewport")] });
  play1.selection.set([{ entity: 5 }]);
  play1.bounds = { min: [-30, 0, 0], max: [-28, 2, 2] };
  host.canvas("play", "main");
  appsList.set([hostApp("edit"), hostApp("play", { instance: "play-1" })]);
  playSession.set(play1.session);
  flush();

  await vi.waitFor(() => expect(lastOverride(play1.calls, "viewport")).toEqual(editCamera));
  expect(addWindow).toHaveBeenCalledWith("play", "viewport");
  expect(play1.calls).toContainEqual({
    method: "render.set_highlight",
    params: { entities: [5], windows: ["viewport"] },
  });
  expect(play1.calls.some((c) => c.method === "render.set_hidden")).toBe(false);

  // View Mode during Play updates Play's viewport through the focused cell's View Mode, and
  // Focus Selection acts on Play's viewport Window alone.
  play1.calls.length = 0;
  host.viewMode.set("normals");
  flush();
  expect(play1.calls).toContainEqual({
    method: "render.set_view_mode",
    params: { window: "viewport", mode: "normals" },
  });

  edit.calls.length = 0;
  await host.focusSelection();
  await vi.waitFor(() => expect(lastOverride(play1.calls, "viewport")).toBeDefined());
  const playMoved = lastOverride(play1.calls, "viewport");
  expect(playMoved).not.toEqual(editCamera);
  expect(edit.calls).toEqual([]);

  // Rebuilding Play carries over Play's moved camera.
  const play2 = fakeSession(report, { views: [viewOn("viewport")] });
  host.canvas("play", "main");
  appsList.set([hostApp("edit"), hostApp("play", { instance: "play-2", generation: 1 })]);
  playSession.set(play2.session);
  flush();
  await vi.waitFor(() => expect(lastOverride(play2.calls, "viewport")).toEqual(playMoved));

  // Stopping Play and starting Play again resets to the Edit cell's camera.
  playSession.set(undefined);
  appsList.set([hostApp("edit")]);
  flush();

  const play3 = fakeSession(report, { views: [viewOn("viewport")] });
  host.canvas("play", "main");
  appsList.set([hostApp("edit"), hostApp("play", { instance: "play-3" })]);
  playSession.set(play3.session);
  flush();
  await vi.waitFor(() => expect(lastOverride(play3.calls, "viewport")).toEqual(editCamera));
  expect(report).not.toHaveBeenCalled();
});

test("during Play, hiding the Game or Viewport panel disables only its Window, and Game View sizing updates gamePercent", async () => {
  vi.useFakeTimers();
  try {
    const { host, appsList, playSession, viewportVisible, gameVisible, gameSettings, report } =
      setUp();
    Object.defineProperty(host.gameElement, "clientWidth", { value: 640, configurable: true });
    Object.defineProperty(host.gameElement, "clientHeight", { value: 360, configurable: true });

    const play = fakeSession(report, { views: [viewOn("viewport")] });
    host.canvas("play", "main");
    appsList.set([hostApp("edit"), hostApp("play")]);
    playSession.set(play.session);
    flush();

    const enabledCalls = () =>
      play.calls
        .filter((c) => c.method === "render.set_enabled")
        .map((c) => c.params as { window: string; enabled: boolean });

    await vi.waitFor(() =>
      expect(enabledCalls()).toContainEqual({ window: "viewport", enabled: true }),
    );
    expect(enabledCalls()).toContainEqual({ window: "main", enabled: true });

    // Hiding the Game panel disables main alone.
    play.calls.length = 0;
    gameVisible.set(false);
    flush();
    expect(enabledCalls()).toEqual([
      { window: "main", enabled: false },
      { window: "viewport", enabled: true },
    ]);

    // Hiding the Viewport panel disables viewport too.
    play.calls.length = 0;
    viewportVisible.set(false);
    flush();
    expect(enabledCalls()).toEqual([
      { window: "main", enabled: false },
      { window: "viewport", enabled: false },
    ]);

    // Fixed 1280x720 fitted into a 640x360 Game panel yields 50% and resizes the main Window.
    play.calls.length = 0;
    gameSettings.set({ size: "1280x720", scale: "fit" });
    flush();
    await vi.advanceTimersByTimeAsync(150);
    expect(host.gamePercent()).toBe(50);
    expect(play.calls).toContainEqual({
      method: "render.set_window_size",
      params: { window: "main", width: 1280, height: 720 },
    });
    expect(report).not.toHaveBeenCalled();
  } finally {
    vi.useRealTimers();
  }
});

test("overlayState tracks opening, open failure, edit, play running/paused, and gone; overlayError shows only the shown App's last error", () => {
  const { host, appsList, openError } = setUp();
  expect(host.overlayState()).toEqual({ kind: "opening" });
  expect(host.overlayError()).toBeUndefined();

  openError.set("no project.iproject");
  flush();
  expect(host.overlayState()).toEqual({ kind: "failed", message: "no project.iproject" });

  openError.set(undefined);
  appsList.set([hostApp("edit", { lastError: "SyntaxError: boom" })]);
  flush();
  expect(host.overlayState()).toEqual({ kind: "edit" });
  expect(host.overlayError()).toEqual({ appId: "edit", message: "SyntaxError: boom" });

  appsList.set([
    hostApp("edit", { lastError: "SyntaxError: boom" }),
    hostApp("play", { status: "running" }),
  ]);
  flush();
  expect(host.overlayState()).toEqual({ kind: "play", status: "running" });
  expect(host.overlayError()).toBeUndefined();

  appsList.set([
    hostApp("edit"),
    hostApp("play", { status: "paused", lastError: "RangeError: bad" }),
  ]);
  flush();
  expect(host.overlayState()).toEqual({ kind: "play", status: "paused" });
  expect(host.overlayError()).toEqual({ appId: "play", message: "RangeError: bad" });

  // Leaving the list after Edit was listed makes the overlay state gone.
  appsList.set([]);
  flush();
  expect(host.overlayState()).toEqual({ kind: "gone" });
  expect(host.overlayError()).toBeUndefined();
});

test("overlayState reports gone even if the Edit App left the list before overlayState was read", () => {
  const { host, appsList } = setUp();
  appsList.set([hostApp("edit")]);
  flush();
  appsList.set([]);
  flush();
  expect(host.overlayState()).toEqual({ kind: "gone" });
});

test("shownStats polls the shown App's Session while stats is on and switches across Play", async () => {
  const { host, appsList, editSession, playSession, report } = setUp();
  const edit = fakeSession(report, {
    frameStats: { completedFps: 60, gpuFrameMs: 2.5, tier: "T2" },
  });
  const play = fakeSession(report, {
    frameStats: { completedFps: 30, gpuFrameMs: 8.0, tier: "T2" },
  });
  host.canvas("edit", "main");
  appsList.set([hostApp("edit")]);
  editSession.set(edit.session);
  flush();

  expect(host.shownStats()).toBeUndefined();
  host.stats.set(true);
  flush();
  await vi.waitFor(() =>
    expect(host.shownStats()).toMatchObject({ fps: 60, gpuMs: 2.5, draws: 12, entities: 42 }),
  );

  // Switching to Play polls the Play Session instead.
  host.canvas("play", "main");
  appsList.set([hostApp("edit"), hostApp("play")]);
  playSession.set(play.session);
  flush();
  await vi.waitFor(() => expect(host.shownStats()).toMatchObject({ fps: 30, gpuMs: 8.0 }));

  host.stats.set(false);
  flush();
  expect(host.shownStats()).toBeUndefined();
});

test("hides, replaces and rebinds live DOM clones when the Host swaps taken canvases on dispose or rebuild", async () => {
  const { host, appsList, editSession, playSession, report } = setUp();
  const playViewportSelector = 'canvas[data-app="play"][data-window="viewport"]';
  const playMainSelector = 'canvas[data-app="play"][data-window="main"]';
  const edit1 = fakeSession(report);
  const editCanvas1 = host.canvas("edit", "main") as HTMLCanvasElement;
  appsList.set([hostApp("edit")]);
  editSession.set(edit1.session);
  flush();

  // Play adds main and viewport canvases; when Play stops, the Host replaces taken canvases in place with clones.
  const play1 = fakeSession(report);
  const playMain1 = host.canvas("play", "main") as HTMLCanvasElement;
  appsList.set([hostApp("edit"), hostApp("play")]);
  playSession.set(play1.session);
  flush();
  const playViewport1 = await vi.waitFor(() => {
    const found = host.viewportElement.querySelector<HTMLCanvasElement>(playViewportSelector);
    expect(found).not.toBeNull();
    return found as HTMLCanvasElement;
  });
  const playViewportClone = playViewport1.cloneNode() as HTMLCanvasElement;
  playViewport1.replaceWith(playViewportClone);
  const playMainClone = playMain1.cloneNode() as HTMLCanvasElement;
  playMain1.replaceWith(playMainClone);

  // Stopping Play must hide live clones in both containers, and starting Play again must remove them.
  playSession.set(undefined);
  appsList.set([hostApp("edit")]);
  flush();
  expect(playViewportClone.hidden).toBe(true);
  expect(playMainClone.hidden).toBe(true);

  const playViewport2 = host.canvas("play", "viewport") as HTMLCanvasElement;
  const playMain2 = host.canvas("play", "main") as HTMLCanvasElement;
  expect(host.viewportElement.querySelectorAll(playViewportSelector)).toHaveLength(1);
  expect(host.gameElement.querySelectorAll(playMainSelector)).toHaveLength(1);
  expect(playViewport2.isConnected).toBe(true);
  expect(playViewportClone.isConnected).toBe(false);
  expect(playMain2.isConnected).toBe(true);
  expect(playMainClone.isConnected).toBe(false);

  // Rebuilding Edit swaps the main canvas in place with a clone; the new Session binds listeners to the live clone.
  const editClone = editCanvas1.cloneNode() as HTMLCanvasElement;
  editCanvas1.replaceWith(editClone);
  const edit2 = fakeSession(report);
  editSession.set(edit2.session);
  flush();
  const contextMenu = new MouseEvent("contextmenu", { cancelable: true });
  editClone.dispatchEvent(contextMenu);
  expect(contextMenu.defaultPrevented).toBe(true);
});

test("rejecting an unavailable upscaler reverts selection, surfaces an overlay error, and clears on valid re-selection", async () => {
  const { host, appsList, editSession, report } = setUp();
  const edit = fakeSession(report);
  const baseCall = edit.session.client.call;
  edit.session.client.call = vi.fn(async (method: string, params: unknown) => {
    if (method === "render.set_upscaling" && (params as { backend?: string }).backend === "xess") {
      throw new IcicleError(
        "icicle.bad_state",
        'Upscaler "xess" is unavailable. Please choose another upscaler.',
      );
    }
    return baseCall(method, params as never);
  }) as unknown as typeof baseCall;

  host.canvas("edit", "main");
  appsList.set([hostApp("edit")]);
  editSession.set(edit.session);
  flush();

  // First select a valid backend and let its RPC settle.
  host.upscaling.set({ backend: "wgslFsr", quality: "quality" });
  flush();
  await vi.waitFor(() =>
    expect(edit.calls.some((c) => c.method === "render.set_upscaling")).toBe(true),
  );
  await new Promise((r) => setTimeout(r, 0));
  expect(host.upscaling.get()).toEqual({ backend: "wgslFsr", quality: "quality" });
  expect(host.overlayError()).toBeUndefined();

  // Now select an unavailable native backend: must revert to wgslFsr and show the error without falling back.
  host.upscaling.set({ backend: "xess", quality: "quality" });
  flush();
  await vi.waitFor(() => {
    expect(host.upscaling.get()).toEqual({ backend: "wgslFsr", quality: "quality" });
    expect(host.overlayError()).toMatchObject({
      appId: "edit",
      message: 'Upscaler "xess" is unavailable. Please choose another upscaler.',
    });
  });
  const firstErrorId = host.overlayError()?.id;
  expect(firstErrorId).toBeTypeOf("number");
  expect(report).toHaveBeenCalledWith(
    expect.objectContaining({ message: expect.stringContaining("xess") }),
  );

  // Re-selecting the same unavailable backend emits a fresh error id so a dismissed banner re-opens.
  host.upscaling.set({ backend: "xess", quality: "quality" });
  flush();
  await vi.waitFor(() => {
    expect(host.upscaling.get()).toEqual({ backend: "wgslFsr", quality: "quality" });
    expect(host.overlayError()?.id).toBeGreaterThan(firstErrorId as number);
  });

  // Re-selecting a supported backend clears the overlay error.
  host.upscaling.set({ backend: "wgslFsr1", quality: "balanced" });
  flush();
  await vi.waitFor(() => {
    expect(host.upscaling.get()).toEqual({ backend: "wgslFsr1", quality: "balanced" });
    expect(host.overlayError()).toBeUndefined();
  });
});

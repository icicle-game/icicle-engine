import { fireEvent } from "@solidjs/testing-library";
import { afterEach, expect, test, vi } from "vitest";
import type { AppSessions } from "./app-sessions.ts";
import { createEditorCommands } from "./editor-commands.ts";
import { defaultViewportLayout } from "./layout.ts";
import { namedLayouts } from "./named-layouts.ts";
import { state } from "./state.ts";
import { userFiles } from "./user-files.ts";
import type { ViewportControl } from "./viewport.ts";
import { viewportCells } from "./viewport-cells.ts";
import { viewportSettings } from "./viewport-settings.ts";

afterEach(() => {
  document.body.replaceChildren();
});

function setUp() {
  const cells = viewportCells(document);
  document.body.append(cells.element);
  const cell = (i: number) => cells.element.querySelector(`[data-cell="${i}"]`) as HTMLElement;
  /** The cells shown, and the focused one marked. */
  const shown = () =>
    [0, 1, 2, 3]
      .filter((i) => !cell(i).hidden)
      .map((i) => ("focused" in cell(i).dataset ? `${i}*` : `${i}`));
  return { cells, cell, shown };
}

test("each cell holds the canvas of its Window of the Edit App; another App's canvas fills the viewport", () => {
  const { cells, cell } = setUp();
  const main = cells.canvas("edit", "main");
  const second = cells.canvas("edit", "viewport-2");
  const play = cells.canvas("play", "main");
  expect(main?.parentElement).toBe(cell(0));
  expect(second?.parentElement).toBe(cell(1));
  expect(cell(3).dataset.window).toBe("viewport-4");
  expect(play?.parentElement).toBe(cells.element);
  expect([main?.dataset.window, play?.dataset.app]).toEqual(["main", "play"]);
  // A canvas the App had before, left by its earlier build, gives way to the new one.
  const again = cells.canvas("edit", "viewport-2");
  expect([...cell(1).querySelectorAll("canvas")]).toEqual([again]);
  expect(cells.canvas("edit", "viewport-9")).toBeUndefined();
  expect(cells.canvas("play", "viewport-2")).toBeUndefined();
});

test("the split shows its cells, one cell the focused one alone; Play shows the Play App's canvas alone", () => {
  const { cells, shown } = setUp();
  const edit = cells.canvas("edit", "main") as HTMLCanvasElement;
  const play = cells.canvas("play", "main") as HTMLCanvasElement;
  cells.show("edit");
  expect(shown()).toEqual(["0"]);
  expect([edit.hidden, play.hidden]).toEqual([false, true]);
  cells.layout.set({ ...defaultViewportLayout, split: 4, focused: 2 });
  cells.show("edit");
  expect(shown()).toEqual(["0", "1", "2*", "3"]);
  expect(cells.element.dataset.split).toBe("4");
  cells.layout.set({ ...defaultViewportLayout, split: 2, focused: 1 });
  cells.show("edit");
  expect(shown()).toEqual(["0", "1*"]);
  cells.layout.set({ ...defaultViewportLayout, split: 1, focused: 3 });
  cells.show("edit");
  expect(shown()).toEqual(["3"]);

  cells.show("play");
  expect(shown()).toEqual([]);
  expect([edit.hidden, play.hidden]).toEqual([true, false]);
  // Neither canvas while the App shown is not listed, as while the Edit App opens; the cells keep
  // their places, so a canvas made then is made at its cell's size.
  cells.show(undefined);
  expect([edit.hidden, play.hidden]).toEqual([true, true]);
  expect(shown()).toEqual(["3"]);
});

test("a canvas made for a Window of the App shown shows at once, one of another App only when it shows", () => {
  const { cells } = setUp();
  cells.layout.set({ ...defaultViewportLayout, split: 2, focused: 0 });
  cells.show("edit");
  expect(cells.canvas("edit", "viewport-2")?.hidden).toBe(false);
  expect(cells.canvas("play", "main")?.hidden).toBe(true);
});

test("a press in a cell or the focus moving into it focuses the cell", () => {
  const { cells, cell, shown } = setUp();
  cells.layout.set({ ...defaultViewportLayout, split: 4, focused: 0 });
  const canvas = cells.canvas("edit", "viewport-3") as HTMLCanvasElement;
  fireEvent.pointerDown(canvas, { button: 2 });
  expect(cells.layout.get()).toEqual({ ...defaultViewportLayout, split: 4, focused: 2 });
  fireEvent.focusIn(cell(3));
  expect(cells.layout.get()).toEqual({ ...defaultViewportLayout, split: 4, focused: 3 });
  cells.show("edit");
  expect(shown()).toEqual(["0", "1", "2", "3*"]);
});

test("the viewport commands act on the focused cell: Focus Selection moves its camera alone, and the View Mode is its own", async () => {
  const { cells, cell } = setUp();
  const control = (): ViewportControl => ({
    camera: () => undefined,
    looking: () => undefined,
    perspective: () => undefined,
    focusSelection: vi.fn(async () => {}),
    resized: () => {},
  });
  cells.controls[0] = control();
  cells.controls[1] = control();
  const apps = {
    apps: () => [],
    shown: () => "edit",
    session: () => ({ inspect: { selected: () => ({ entity: 1 }) } }),
    edit: () => ({}),
    playOutdated: () => false,
  } as unknown as AppSessions;
  const commands = createEditorCommands({
    apps,
    dock: {
      showPanel: vi.fn(),
      applyPreset: vi.fn(),
      layout: () => undefined,
      restore: vi.fn(() => true),
      toggleMaximize: vi.fn(),
      maximized: () => false,
      hasActiveGroup: () => true,
      togglePopout: vi.fn(),
      popped: () => false,
      canPopOut: () => true,
    },
    axes: state<"world" | "local">("world"),
    gizmo: state<"none" | "translate" | "rotate" | "scale">("translate"),
    stats: state(false),
    viewMode: cells.viewMode,
    viewportLayout: cells.layout,
    viewport: cells.control,
    console: { entries: () => [], clear: vi.fn(), clearOnPlay: state(true) },
    palette: { open: vi.fn() },
    quickPick: { open: vi.fn() },
    layouts: namedLayouts(userFiles({ load: async () => undefined, save: vi.fn() }, vi.fn())),
    notify: vi.fn(),
    menuBar: { focus: vi.fn() },
    mac: false,
    keyOverrides: state({}),
    theme: { get: () => "dark", choose: vi.fn(), load: vi.fn() },
    viewportSettings: viewportSettings(
      userFiles({ load: async () => undefined, save: vi.fn() }, vi.fn()),
    ),
    clipboard: {} as never,
    focusedComponent: () => undefined,
    focusedMaterial: () => undefined,
    report: vi.fn(),
  });
  await commands.get("view.split.2").run();
  fireEvent.pointerDown(cell(1));

  await commands.get("view.focusSelection").run();
  expect(cells.controls[1]?.focusSelection).toHaveBeenCalledOnce();
  expect(cells.controls[0]?.focusSelection).not.toHaveBeenCalled();
  await commands.get("view.mode.wireframe").run();
  expect(cells.viewModes.map((m) => m.get())).toEqual(["lit", "wireframe", "lit", "lit"]);
  expect(commands.get("view.mode.wireframe").checked?.()).toBe(true);
  fireEvent.pointerDown(cell(0));
  expect(commands.get("view.mode.lit").checked?.()).toBe(true);
});

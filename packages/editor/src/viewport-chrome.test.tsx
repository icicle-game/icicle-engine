import type { HostApp } from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";
import type { AppSessions } from "./app-sessions.ts";
import { createEditorCommands } from "./editor-commands.ts";
import type { GizmoMode } from "./gizmo.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { attachKeymap } from "./keymap.ts";
import { defaultViewportLayout, type ViewportLayout } from "./layout.ts";
import type { CommandUi } from "./menu.tsx";
import { namedLayouts } from "./named-layouts.ts";
import { state } from "./state.ts";
import { userFiles } from "./user-files.ts";
import type { ViewMode } from "./viewport.ts";
import { ViewportHeaderActions, ViewportOverlay } from "./viewport-chrome.tsx";
import { viewportSettings } from "./viewport-settings.ts";
import type { ViewportState } from "./viewport-state.ts";
import type { ViewportStats } from "./viewport-stats.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

type Shown = { appId: string; message: string } | undefined;

function overlay(initial: ViewportState, error?: Shown, stats?: ViewportStats) {
  const [viewport, setViewport] = createSignal<ViewportState>(initial);
  const [shownError, setError] = createSignal<Shown>(error);
  const [shownStats, setStats] = createSignal<ViewportStats | undefined>(stats);
  const showConsole = vi.fn();
  const { container } = render(() => (
    <ViewportOverlay
      state={viewport()}
      error={shownError()}
      stats={shownStats()}
      onShowConsole={showConsole}
    />
  ));
  return {
    container,
    showConsole,
    setStats: (s: ViewportStats | undefined) => {
      setStats(() => s);
      flush();
    },
    setViewport: (s: ViewportState) => {
      setViewport(s);
      flush();
    },
    setError: (e: Shown) => {
      setError(e);
      flush();
    },
  };
}

test("during Play the viewport's badge says whether the Game is playing or paused", () => {
  const { setViewport } = overlay({ kind: "play", status: "running" });
  expect(screen.getByRole("status").textContent).toBe("Playing");
  setViewport({ kind: "play", status: "paused" });
  expect(screen.getByRole("status").textContent).toBe("Paused");
  setViewport({ kind: "edit" });
  expect(screen.queryByRole("status")).toBeNull();
});

test("the viewport says it is opening, why the Project failed to open, or that the Edit App is gone", () => {
  const { setViewport, showConsole } = overlay({ kind: "opening" });
  expect(screen.getByRole("status").textContent).toBe("Opening the Project…");
  setViewport({ kind: "failed", message: "no project.iproject" });
  screen.getByText("The Project couldn't be opened.");
  screen.getByText("no project.iproject");
  fireEvent.click(screen.getByRole("button", { name: "Show in Console" }));
  expect(showConsole).toHaveBeenCalled();
  setViewport({ kind: "gone" });
  screen.getByText("The Edit App has stopped. Reopen the Project to keep editing.");
});

test("an App's last error is an alert that expands only when it runs past two lines", () => {
  const { setError } = overlay({ kind: "edit" }, { appId: "edit", message: "one\ntwo" });
  const alert = screen.getByRole("alert");
  expect(alert.textContent).toContain("Edit App error");
  expect(alert.textContent).toContain("one\ntwo");
  expect(screen.queryByRole("button", { name: "Expand" })).toBeNull();

  setError({ appId: "edit", message: "one\ntwo\nthree" });
  const expand = screen.getByRole("button", { name: "Expand" });
  expect(expand.getAttribute("aria-expanded")).toBe("false");
  fireEvent.click(expand);
  flush();
  expect(screen.getByRole("button", { name: "Collapse" }).getAttribute("aria-expanded")).toBe(
    "true",
  );
  expect(screen.getByRole("alert").textContent).toContain("one\ntwo\nthree");
});

test("a dismissed error stays hidden until the App reports another", () => {
  const { setError } = overlay({ kind: "edit" }, { appId: "edit", message: "boom" });
  fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
  flush();
  expect(screen.queryByRole("alert")).toBeNull();
  setError({ appId: "edit", message: "boom" });
  expect(screen.queryByRole("alert")).toBeNull();
  setError({ appId: "edit", message: "boom again" });
  expect(screen.getByRole("alert").textContent).toContain("boom again");
});

test("a Play App's error is titled as the Play App's", () => {
  overlay({ kind: "play", status: "running" }, { appId: "play", message: "boom" });
  expect(screen.getByRole("alert").textContent).toContain("Play App error");
});

/** The statistics' rows as label and value. */
const statRows = () =>
  [...screen.getByLabelText("Statistics").querySelectorAll("dt")].map((dt) => [
    dt.textContent,
    dt.nextElementSibling?.textContent,
  ]);

test("the statistics show the frame rate, GPU and CPU time, draws and Entities in the locale's format", () => {
  const { setStats } = overlay({ kind: "edit" });
  expect(screen.queryByLabelText("Statistics")).toBeNull();
  setStats({ fps: 59.6, gpuMs: 4.25, cpuMs: 12, draws: 1234, entities: 56789 });
  expect(statRows()).toEqual([
    ["FPS", "60"],
    ["GPU", "4.3 ms"],
    ["CPU", "12.0 ms"],
    ["Draws", "1,234"],
    ["Entities", "56,789"],
  ]);
  setStats(undefined);
  expect(screen.queryByLabelText("Statistics")).toBeNull();
});

test("a statistic the App could not give shows a dash", () => {
  overlay({ kind: "edit" }, undefined, { fps: 30, draws: 2 });
  expect(statRows()).toEqual([
    ["FPS", "30"],
    ["GPU", "—"],
    ["CPU", "—"],
    ["Draws", "2"],
    ["Entities", "—"],
  ]);
});

test("the frame rate shows the rate the Driver asked for only while the GPU falls behind it", () => {
  const { setStats } = overlay({ kind: "edit" }, undefined, { fps: 25, requestedFps: 60 });
  expect(statRows()[0]).toEqual(["FPS", "25 / 60"]);
  setStats({ fps: 58, requestedFps: 60 });
  expect(statRows()[0]).toEqual(["FPS", "58"]);
});

/** The viewport's header actions over Apps listed as `listed`, with the Edit App's Session open. */
function header(listed: HostApp[]) {
  const [apps, setApps] = createSignal(listed);
  const shown = () => (apps().some((a) => a.appId === "play") ? "play" : "edit");
  const sessions: Pick<AppSessions, "apps" | "shown" | "session" | "edit"> = {
    apps,
    shown,
    session: () => ({ inspect: { selected: () => ({ entity: 1 }) } }) as never,
    edit: () => ({}) as never,
  };
  const axes = state<"world" | "local">("world");
  const gizmo = state<GizmoMode>("translate");
  const stats = state(false);
  const viewMode = state<ViewMode>("lit");
  const layout = state<ViewportLayout>(defaultViewportLayout);
  const settings = viewportSettings(
    userFiles({ load: async () => undefined, save: vi.fn() }, vi.fn()),
  );
  const commands = createEditorCommands({
    apps: { ...sessions, playOutdated: () => false } as AppSessions,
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
    axes,
    gizmo,
    stats,
    viewMode,
    viewportLayout: layout,
    viewport: () => undefined,
    console: { entries: () => [], clear: vi.fn(), clearOnPlay: state(true) },
    palette: { open: vi.fn() },
    quickPick: { open: vi.fn() },
    layouts: namedLayouts(userFiles({ load: async () => undefined, save: vi.fn() }, vi.fn())),
    notify: vi.fn(),
    menuBar: { focus: vi.fn() },
    mac: false,
    keyOverrides: state({}),
    theme: { get: () => "dark", choose: vi.fn(), load: vi.fn() },
    viewportSettings: settings,
    clipboard: {} as never,
    focusedComponent: () => undefined,
    focusedMaterial: () => undefined,
    report: vi.fn(),
  });
  const ui: CommandUi = { commands, mac: false };
  const { container } = render(() => <ViewportHeaderActions ui={ui} />);
  return {
    container,
    settings,
    commands,
    axes,
    gizmo,
    stats,
    viewMode,
    layout,
    setApps: (a: HostApp[]) => {
      setApps(a);
      flush();
    },
  };
}

const hostApp = (appId: string): HostApp => ({
  appId,
  mode: appId === "play" ? "play" : "edit",
  game: "src/game.ts",
  executor: "worker",
  generation: 0,
  instance: `${appId}-1`,
  status: "running",
});

test("the viewport's header toggles the Gizmo's local axes and focuses the Selection, in Edit alone", () => {
  const { axes, setApps } = header([hostApp("edit")]);
  const local = screen.getByRole("button", { name: "Local Gizmo Axes" });
  const focus = screen.getByRole("button", { name: "Focus Selection" });
  expect(local.getAttribute("aria-pressed")).toBe("false");
  fireEvent.click(local);
  flush();
  expect(axes.get()).toBe("local");
  expect(local.getAttribute("aria-pressed")).toBe("true");
  expect(focus.getAttribute("aria-disabled")).toBeNull();

  setApps([hostApp("edit"), hostApp("play")]);
  expect(local.getAttribute("aria-disabled")).toBe("true");
  expect(focus.getAttribute("aria-disabled")).toBe("true");
  fireEvent.click(local);
  flush();
  expect(axes.get()).toBe("local");
});

test("the viewport header's first buttons pick the Gizmo mode, one pressed at a time, in Edit and in Play, then toggle its local axes", () => {
  const { container, gizmo, setApps } = header([hostApp("edit")]);
  const names = ["Select", "Move", "Rotate", "Scale", "Local Gizmo Axes"];
  const buttons = [...container.querySelectorAll("button")].slice(0, 5);
  expect(buttons.map((b) => b.getAttribute("aria-label"))).toEqual(names);
  const pressed = () => buttons.slice(0, 4).map((b) => b.getAttribute("aria-pressed"));
  expect(pressed()).toEqual(["false", "true", "false", "false"]);
  fireEvent.click(screen.getByRole("button", { name: "Rotate" }));
  flush();
  expect(gizmo.get()).toBe("rotate");
  expect(pressed()).toEqual(["false", "false", "true", "false"]);

  setApps([hostApp("edit"), hostApp("play")]);
  fireEvent.click(screen.getByRole("button", { name: "Select" }));
  flush();
  expect(gizmo.get()).toBe("none");
  expect(pressed()).toEqual(["true", "false", "false", "false"]);
});

test("after the local axes, the viewport header's Snap menu says whether snapping is on, toggles it and picks each kind's step; the Ground Grid button after it toggles the grid", async () => {
  const { container, settings } = header([hostApp("edit")]);
  const buttons = [...container.querySelectorAll("button")];
  const button = screen.getByRole("button", { name: "Snap: Off" });
  const grid = screen.getByRole("button", { name: "Ground Grid" });
  expect(buttons.slice(5, 8)).toEqual([
    button,
    grid,
    screen.getByRole("button", { name: "Focus Selection" }),
  ]);
  expect(button.getAttribute("aria-haspopup")).toBe("menu");

  fireEvent.click(button);
  flush();
  const menu = screen.getByRole("menu", { name: "Snap" });
  expect(screen.getByRole("menuitemcheckbox", { name: "Snap" }).getAttribute("aria-checked")).toBe(
    "false",
  );
  const checked = screen
    .getAllByRole("menuitemradio")
    .filter((i) => i.getAttribute("aria-checked") === "true")
    .map((i) => i.getAttribute("aria-label"));
  expect(checked).toEqual(["Move by 1 m", "Rotate by 15°", "Scale by 0.1"]);
  expect(screen.getAllByRole("menuitemradio")).toHaveLength(19);
  expect(menu.querySelectorAll("hr")).toHaveLength(3);
  fireEvent.click(screen.getByRole("menuitemradio", { name: "Rotate by 45°" }));
  await vi.waitFor(() => expect(settings.steps().rotate).toBe(45));

  fireEvent.click(button);
  flush();
  fireEvent.click(screen.getByRole("menuitemcheckbox", { name: "Snap" }));
  await vi.waitFor(() => expect(settings.snap()).toBe(true));
  flush();
  expect(button.getAttribute("aria-label")).toBe("Snap: On");

  expect(grid.getAttribute("aria-pressed")).toBe("true");
  fireEvent.click(grid);
  flush();
  expect(settings.grid()).toBe(false);
  expect(grid.getAttribute("aria-pressed")).toBe("false");
});

test("the viewport header's last button toggles the statistics, in Edit and in Play", () => {
  const { container, stats, setApps } = header([hostApp("edit")]);
  const toggle = screen.getByRole("button", { name: "Statistics" });
  expect([...container.querySelectorAll("button")].at(-1)).toBe(toggle);
  expect(toggle.getAttribute("aria-pressed")).toBe("false");
  fireEvent.click(toggle);
  flush();
  expect(stats.get()).toBe(true);
  expect(toggle.getAttribute("aria-pressed")).toBe("true");
  setApps([hostApp("edit"), hostApp("play")]);
  expect(toggle.getAttribute("aria-disabled")).toBeNull();
});

test("the viewport header's View Mode menu, before the statistics, shows the mode and sets another", () => {
  const { container, viewMode } = header([hostApp("edit")]);
  const button = screen.getByRole("button", { name: "View Mode: Lit" });
  const buttons = [...container.querySelectorAll("button")];
  expect(buttons.indexOf(button as HTMLButtonElement)).toBe(buttons.length - 2);
  expect(button.getAttribute("aria-haspopup")).toBe("menu");
  expect(button.textContent).toBe("Lit");

  fireEvent.click(button);
  flush();
  const menu = screen.getByRole("menu", { name: "View Mode" });
  const items = screen.getAllByRole("menuitemradio");
  expect(items.map((i) => [i.getAttribute("aria-label"), i.getAttribute("aria-checked")])).toEqual([
    ["Lit", "true"],
    ["Unlit", "false"],
    ["Lighting Only", "false"],
    ["Wireframe", "false"],
    ["Lit Wireframe", "false"],
    ["Normals", "false"],
    ["Depth", "false"],
    ["Instances", "false"],
  ]);
  expect(menu.querySelectorAll("hr")).toHaveLength(2);
  expect(items[0]?.getAttribute("aria-keyshortcuts")).toBe("Alt+1");
  const normals = screen.getByRole("menuitemradio", { name: "Normals" });
  expect(normals.title).toBe("Vertex normals, without normal maps");

  fireEvent.click(normals);
  flush();
  expect(viewMode.get()).toBe("normals");
  expect(screen.queryByRole("menu")).toBeNull();
  expect(button.getAttribute("aria-label")).toBe("View Mode: Normals");
  fireEvent.click(button);
  flush();
  expect(screen.getByRole("menuitemradio", { name: "Normals" }).getAttribute("aria-checked")).toBe(
    "true",
  );
});

test("the viewport header's Layout menu, before the Camera's, shows the split and sets another, in Edit alone", () => {
  const { container, layout, setApps } = header([hostApp("edit")]);
  const button = screen.getByRole("button", { name: "Viewport Layout: One Viewport" });
  const buttons = [...container.querySelectorAll("button")];
  expect(buttons.indexOf(button as HTMLButtonElement)).toBe(buttons.length - 4);
  expect(button.getAttribute("aria-haspopup")).toBe("menu");

  fireEvent.click(button);
  flush();
  screen.getByRole("menu", { name: "Viewport Layout" });
  const items = screen.getAllByRole("menuitemradio");
  expect(items.map((i) => [i.getAttribute("aria-label"), i.getAttribute("aria-checked")])).toEqual([
    ["One Viewport", "true"],
    ["Two Viewports", "false"],
    ["Four Viewports", "false"],
  ]);
  layout.set({ ...defaultViewportLayout, split: 4, focused: 3 });
  fireEvent.click(screen.getByRole("menuitemradio", { name: "Two Viewports" }));
  flush();
  expect(layout.get()).toEqual({ ...defaultViewportLayout, split: 2, focused: 0 });
  expect(button.getAttribute("aria-label")).toBe("Viewport Layout: Two Viewports");

  setApps([hostApp("edit"), hostApp("play")]);
  expect(button.getAttribute("aria-disabled")).toBe("true");
  expect(button.title).toBe("Viewport Layout: Two Viewports — Available in Edit mode");
  fireEvent.click(button);
  flush();
  expect(screen.queryByRole("menu")).toBeNull();
});

test("the viewport header's Camera menu, between the Layout's and the View Mode's, shows the focused cell's preset and sets it, in Edit alone", () => {
  const { container, layout, setApps } = header([hostApp("edit")]);
  const button = screen.getByRole("button", { name: "Camera: Perspective" });
  const buttons = [...container.querySelectorAll("button")];
  expect(buttons.indexOf(button as HTMLButtonElement)).toBe(buttons.length - 3);
  expect(button.textContent).toBe("Perspective");

  layout.set({ ...defaultViewportLayout, split: 4, focused: 2 });
  flush();
  expect(button.getAttribute("aria-label")).toBe("Camera: Front");
  fireEvent.click(button);
  flush();
  screen.getByRole("menu", { name: "Camera" });
  const items = screen.getAllByRole("menuitemradio");
  expect(
    items.map((i) => [
      i.getAttribute("aria-label"),
      i.getAttribute("aria-checked"),
      i.getAttribute("aria-keyshortcuts"),
    ]),
  ).toEqual([
    ["Perspective", "false", "5"],
    ["Top", "false", "7"],
    ["Front", "true", "1"],
    ["Right", "false", "3"],
  ]);
  fireEvent.click(screen.getByRole("menuitemradio", { name: "Top" }));
  flush();
  expect(layout.get().presets).toEqual(["perspective", "top", "top", "right"]);
  expect(button.getAttribute("aria-label")).toBe("Camera: Top");

  setApps([hostApp("edit"), hostApp("play")]);
  expect(button.getAttribute("aria-disabled")).toBe("true");
  expect(button.title).toBe("Camera: Top — Available in Edit mode");
});

test("5, 7, 1 and 3 set the focused cell's camera preset with the focus in the viewport, in Edit alone", () => {
  const { commands, layout, setApps } = header([hostApp("edit")]);
  const panel = document.createElement("div");
  panel.dataset.panel = "viewport";
  const canvas = panel.appendChild(document.createElement("canvas"));
  canvas.tabIndex = 0;
  document.body.append(panel);
  const shown = () => (commands.get("view.mode.lit").enabled?.() ? "edit" : "play");
  const detach = attachKeymap(document, commands, false, shown);
  onTestFinished(() => {
    detach();
    panel.remove();
  });
  const press = (target: HTMLElement, digit: number) =>
    fireEvent.keyDown(target, { key: String(digit), code: `Digit${digit}` });
  const preset = () => layout.get().presets[layout.get().focused];

  press(document.body, 7);
  expect(preset()).toBe("perspective");
  press(canvas, 7);
  expect(preset()).toBe("top");
  press(canvas, 3);
  expect(preset()).toBe("right");
  press(canvas, 5);
  expect(preset()).toBe("perspective");
  setApps([hostApp("edit"), hostApp("play")]);
  press(canvas, 1);
  expect(preset()).toBe("perspective");
});

test("Alt+1 to Alt+8 set the View Mode with the focus in the viewport, in Edit alone, which the menu's button says", () => {
  const { commands, viewMode, setApps } = header([hostApp("edit")]);
  const panel = document.createElement("div");
  panel.dataset.panel = "viewport";
  const canvas = panel.appendChild(document.createElement("canvas"));
  canvas.tabIndex = 0;
  document.body.append(panel);
  const shown = () => (commands.get("view.mode.lit").enabled?.() ? "edit" : "play");
  const detach = attachKeymap(document, commands, false, shown);
  onTestFinished(() => {
    detach();
    panel.remove();
  });
  const press = (target: HTMLElement, digit: number) =>
    fireEvent.keyDown(target, { key: String(digit), code: `Digit${digit}`, altKey: true });

  press(document.body, 4);
  expect(viewMode.get()).toBe("lit");
  press(canvas, 4);
  expect(viewMode.get()).toBe("wireframe");
  press(canvas, 8);
  expect(viewMode.get()).toBe("instances");

  setApps([hostApp("edit"), hostApp("play")]);
  press(canvas, 1);
  expect(viewMode.get()).toBe("instances");
  const button = screen.getByRole("button", { name: "View Mode: Instances" });
  expect(button.getAttribute("aria-disabled")).toBe("true");
  expect(button.title).toBe("View Mode: Instances — Available in Edit mode");
  fireEvent.click(button);
  flush();
  expect(screen.queryByRole("menu")).toBeNull();
});

test("in the pseudo locale the viewport's chrome has no text left untranslated", async () => {
  await setLocale("en-XA");
  const play = overlay({ kind: "play", status: "paused" }, { appId: "play", message: "a\nb\nc" });
  expect(untranslated(play.container)).toEqual([]);
  cleanup();
  const failed = overlay({ kind: "failed", message: "no project.iproject" });
  expect(untranslated(failed.container)).toEqual([]);
  cleanup();
  const stats = overlay({ kind: "edit" }, undefined, { fps: 25, requestedFps: 60, gpuMs: 4 });
  expect(untranslated(stats.container)).toEqual([]);
  cleanup();
  const { container } = header([hostApp("edit")]);
  expect(untranslated(container)).toEqual([]);
  for (const menu of container.querySelectorAll<HTMLElement>("[aria-haspopup=menu]")) {
    fireEvent.click(menu);
    flush();
    expect(untranslated(screen.getByRole("menu"))).toEqual([]);
    fireEvent.click(menu);
    flush();
  }
});

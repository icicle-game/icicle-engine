import type { HostApp } from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { AppSessions } from "./app-sessions.ts";
import { createEditorCommands } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import type { CommandUi } from "./menu.tsx";
import { state } from "./state.ts";
import { ViewportHeaderActions, ViewportOverlay } from "./viewport-chrome.tsx";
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
  setViewport({ kind: "failed", message: "no icicle.json" });
  screen.getByText("The Project couldn't be opened.");
  screen.getByText("no icicle.json");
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
  const stats = state(false);
  const commands = createEditorCommands({
    apps: { ...sessions, playOutdated: () => false } as AppSessions,
    dock: {
      showPanel: vi.fn(),
      resetLayout: vi.fn(),
      toggleMaximize: vi.fn(),
      maximized: () => false,
      hasActiveGroup: () => true,
    },
    axes,
    stats,
    viewport: () => undefined,
    console: { entries: () => [], clear: vi.fn() },
    palette: { open: vi.fn() },
    menuBar: { focus: vi.fn() },
    report: vi.fn(),
  });
  const ui: CommandUi = { commands, mac: false };
  const { container } = render(() => <ViewportHeaderActions ui={ui} />);
  return {
    container,
    axes,
    stats,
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

test("in the pseudo locale the viewport's chrome has no text left untranslated", async () => {
  await setLocale("en-XA");
  const play = overlay({ kind: "play", status: "paused" }, { appId: "play", message: "a\nb\nc" });
  expect(untranslated(play.container)).toEqual([]);
  cleanup();
  const failed = overlay({ kind: "failed", message: "no icicle.json" });
  expect(untranslated(failed.container)).toEqual([]);
  cleanup();
  const stats = overlay({ kind: "edit" }, undefined, { fps: 25, requestedFps: 60, gpuMs: 4 });
  expect(untranslated(stats.container)).toEqual([]);
  cleanup();
  expect(untranslated(header([hostApp("edit")]).container)).toEqual([]);
});

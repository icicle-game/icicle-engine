import {
  IcicleError,
  type StepProfileEntry,
  type StepProfileSpan,
} from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { createRoot, flush } from "solid-js";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";
import type { AppSessions, Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import type { CommandUi } from "./menu.tsx";
import { type GpuFrameProfile, profiler } from "./profiler.ts";
import {
  historyWindow,
  ProfilerActions,
  ProfilerPanel,
  type ProfilerTab,
} from "./profiler-panel.tsx";
import { state } from "./state.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

const span = (
  system: string,
  startMs: number,
  endMs: number,
  thread: "app" | number = "app",
): StepProfileSpan => ({
  schedule: "icicle.update",
  iteration: 0,
  system,
  position: 0,
  thread,
  startMs,
  endMs,
});

/** Step 0 runs game.move on two threads and game.spin; step 1 runs game.spin longer. */
const frames: StepProfileEntry[] = [
  {
    step: 0,
    frame: 10,
    startMs: 0,
    wallMs: 4,
    schedules: [],
    spans: [span("game.move", 0, 1), span("game.move", 0, 2, 1), span("game.spin", 2, 2.5)],
  },
  {
    step: 1,
    frame: 11,
    startMs: 20,
    wallMs: 5.25,
    schedules: [],
    spans: [span("game.spin", 20, 26)],
  },
];

/** The Profiler panel and its header on a stand-in Session, whose reads the test delivers. */
async function setUp(options: { gpuError?: Error; app?: "edit" | "play" } = {}) {
  const listeners = new Map<string, (result: unknown) => void>();
  const calls: unknown[] = [];
  const session = {
    subscribe: async (method: string, listener: (result: unknown) => void) => {
      if (method === "render.gpu_profiles" && options.gpuError) throw options.gpuError;
      listeners.set(method, listener);
      return () => listeners.delete(method);
    },
    client: {
      call: async (method: string, params: unknown) => {
        calls.push({ method, params });
        return {};
      },
    },
    report: vi.fn(),
  } as unknown as Session;
  const p = createRoot((dispose) => {
    onTestFinished(dispose);
    return profiler(() => session);
  });
  const commands = createEditorCommands({
    apps: { session: () => session } as unknown as AppSessions,
    dock: {},
    profiler: p,
    mac: false,
    keyOverrides: state({}),
    report: vi.fn(),
  } as unknown as CommandContext);
  const ui: CommandUi = { commands, mac: false };
  const tab = state<ProfilerTab>("systems");
  const { container } = render(() => (
    <>
      <div data-testid="actions">
        <ProfilerActions profiler={p} ui={ui} app={options.app ?? "edit"} />
      </div>
      <div data-testid="panel">
        <ProfilerPanel profiler={p} ui={ui} tab={tab} />
      </div>
    </>
  ));
  const panel = () => within(screen.getByTestId("panel"));
  const record = async () => {
    fireEvent.click(panel().getByRole("button", { name: "Record" }));
    flush();
    await vi.waitFor(() => expect(p.recording.get()).toBe(true));
    await vi.waitFor(() => expect(listeners.size).toBe(options.gpuError ? 1 : 2));
  };
  const cpu = (entries: StepProfileEntry[]) => {
    listeners.get("perf.profiles")?.({ cursor: 0, profiles: entries });
    flush();
  };
  const gpu = (result: { profiles: GpuFrameProfile[]; gpuUnavailable?: "unsupported" }) => {
    listeners.get("render.gpu_profiles")?.({ cursor: 0, passTiming: false, ...result });
    flush();
  };
  const summary = () => container.querySelector(".icicle-profiler-summary")?.textContent;
  const table = () =>
    [...container.querySelectorAll("[role=tabpanel] tbody tr")].map((row) =>
      [...row.children].map((cell) => cell.textContent),
    );
  return {
    p,
    calls,
    container,
    record,
    cpu,
    gpu,
    summary,
    table,
    tab,
    panel,
    actions: within(screen.getByTestId("actions")),
  };
}

test("with no frames the panel asks to record, and its Record button starts recording", async () => {
  const { record, actions } = await setUp();
  screen.getByText("Record to see this App's frames.");
  expect(actions.getByText("Edit")).toBeTruthy();
  const button = actions.getByRole("button", { name: "Record" });
  expect(button.getAttribute("aria-pressed")).toBe("false");
  await record();
  expect(actions.getByRole("button", { name: "Stop Recording" }).getAttribute("aria-pressed")).toBe(
    "true",
  );
});

test("the header names the App the frames are of", async () => {
  const { actions } = await setUp({ app: "play" });
  expect(actions.getByText("Play")).toBeTruthy();
});

test("the summary shows the selected frame's Step, Frame, CPU and GPU times, a dash where the GPU's are missing", async () => {
  const { p, record, cpu, gpu, summary } = await setUp();
  await record();
  cpu(frames);
  expect(summary()).toBe("Step 1 · Frame 11 · CPU 5.3 ms · GPU —");
  gpu({ profiles: [{ step: 0, ms: 3.14 }] });
  p.select(0);
  flush();
  expect(summary()).toBe("Step 0 · Frame 10 · CPU 4.0 ms · GPU 3.1 ms");
});

test("the Systems table shows the selected frame's Systems or all frames', sorted by a column's header", async () => {
  const { p, record, cpu, table } = await setUp();
  await record();
  cpu(frames);
  p.select(0);
  flush();
  expect(table()).toEqual([
    ["game.move", "icicle.update", "1", "3.00 ms", "3.00 ms", "3.00 ms"],
    ["game.spin", "icicle.update", "1", "0.50 ms", "0.50 ms", "0.50 ms"],
  ]);

  fireEvent.change(screen.getByRole("combobox", { name: "Over" }), { target: { value: "all" } });
  flush();
  expect(table()).toEqual([
    ["game.spin", "icicle.update", "2", "6.50 ms", "3.25 ms", "6.00 ms"],
    ["game.move", "icicle.update", "1", "3.00 ms", "3.00 ms", "3.00 ms"],
  ]);
  const header = (name: string) => screen.getByRole("columnheader", { name });
  expect(header("Total").getAttribute("aria-sort")).toBe("descending");

  fireEvent.click(within(header("System")).getByRole("button"));
  flush();
  expect(table().map((r) => r[0])).toEqual(["game.move", "game.spin"]);
  expect(header("System").getAttribute("aria-sort")).toBe("ascending");
  expect(header("Total").getAttribute("aria-sort")).toBeNull();
  fireEvent.click(within(header("System")).getByRole("button"));
  flush();
  expect(table().map((r) => r[0])).toEqual(["game.spin", "game.move"]);
  expect(header("System").getAttribute("aria-sort")).toBe("descending");
});

test("the tabs are one Tab stop, the selected one; the arrows, Home and End select and focus another; each controls the tab panel", async () => {
  const { record, cpu, tab } = await setUp();
  await record();
  cpu(frames);
  const tabs = () => screen.getAllByRole("tab");
  const panel = screen.getByRole("tabpanel");
  expect(tabs().map((t) => t.getAttribute("aria-controls"))).toEqual(Array(3).fill(panel.id));
  expect(panel.id).not.toBe("");
  expect(tabs().map((t) => t.tabIndex)).toEqual([-1, 0, -1]);

  const press = (key: string) => {
    fireEvent.keyDown(document.activeElement as Element, { key });
    flush();
    return [tab.get(), document.activeElement?.textContent];
  };
  tabs()[1]?.focus();
  expect(press("ArrowRight")).toEqual(["gpu", "GPU Passes"]);
  expect(tabs().map((t) => t.tabIndex)).toEqual([-1, -1, 0]);
  expect(press("ArrowRight")).toEqual(["timeline", "Timeline"]);
  expect(press("ArrowLeft")).toEqual(["gpu", "GPU Passes"]);
  expect(press("Home")).toEqual(["timeline", "Timeline"]);
  expect(press("End")).toEqual(["gpu", "GPU Passes"]);
});

test("the GPU Passes tab asks for pass timing, says when a frame was not timed, and shows the passes with a warning where timestamps are rounded", async () => {
  const { p, calls, record, cpu, gpu, table, container, panel } = await setUp();
  await record();
  cpu(frames);
  fireEvent.click(screen.getByRole("tab", { name: "GPU Passes" }));
  flush();
  expect(screen.getByRole("tab", { name: "GPU Passes" }).getAttribute("aria-selected")).toBe(
    "true",
  );
  screen.getByText("Turn on GPU Pass Timing to time each pass.");
  fireEvent.click(panel().getByRole("button", { name: "GPU Pass Timing" }));
  flush();
  expect(p.passTiming.get()).toBe(true);
  expect(calls).toContainEqual({ method: "render.set_pass_timing", params: { enabled: true } });

  screen.getByText("This frame's GPU work was not timed.");
  const passes = [
    { id: "shadow", feature: "icicle.shadow", view: "main", startMs: 0, ms: 0.5 },
    { id: "forward", feature: "icicle.forward", view: "main", startMs: 0.5, ms: 1.5 },
  ];
  gpu({ profiles: [{ step: 1, ms: 2, passes }] });
  expect(table()).toEqual([
    ["shadow", "icicle.shadow", "main", "0.50 ms", "25%"],
    ["forward", "icicle.forward", "main", "1.50 ms", "75%"],
  ]);
  expect(container.querySelector("[role=status]")).toBeNull();

  gpu({ profiles: [{ step: 1, ms: 2, quantized: true, passes }] });
  expect(screen.getByRole("status").textContent).toContain("rounds its timestamps");
});

test("the Timeline tab comes first and names a track for each thread of the selected frame and one for the GPU, which says where its times start", async () => {
  const { p, record, cpu, tab, container } = await setUp();
  await record();
  cpu(frames);
  expect(screen.getAllByRole("tab").map((t) => t.textContent)).toEqual([
    "Timeline",
    "Systems",
    "GPU Passes",
  ]);
  fireEvent.click(screen.getByRole("tab", { name: "Timeline" }));
  flush();
  expect(tab.get()).toBe("timeline");
  const tracks = () =>
    [...container.querySelectorAll(".icicle-profiler-track")].map((t) => t.textContent);
  expect(tracks()).toEqual(["App Thread", "GPU"]);
  p.select(0);
  flush();
  expect(tracks()).toEqual(["App Thread", "Worker 1", "GPU"]);
  screen.getByTitle(
    "GPU times run on the GPU's clock; the GPU track starts where the frame was submitted.",
  );
});

test("the header's Export Chrome Trace button is there once frames are", async () => {
  const { record, cpu, actions } = await setUp();
  const button = () => actions.getByRole("button", { name: "Export Chrome Trace…" });
  expect(button().getAttribute("aria-disabled")).toBe("true");
  await record();
  cpu(frames);
  expect(button().getAttribute("aria-disabled")).toBeNull();
});

test("the GPU Passes tab says so where the App has no GPU, or one that cannot time its work", async () => {
  const none = await setUp({ gpuError: new IcicleError("icicle.bad_state", "No GPU.") });
  await none.record();
  none.cpu(frames);
  none.tab.set("gpu");
  flush();
  screen.getByText("This App has no GPU.");
  cleanup();

  const unsupported = await setUp();
  await unsupported.record();
  unsupported.cpu(frames);
  unsupported.gpu({ profiles: [], gpuUnavailable: "unsupported" });
  unsupported.tab.set("gpu");
  flush();
  screen.getByText("This GPU cannot time its work.");
});

test("in another locale the panel's own words change and the Systems' names stay as they are", async () => {
  const { p, record, cpu, gpu, container, tab } = await setUp();
  await record();
  cpu(frames);
  p.passTiming.set(true);
  gpu({
    profiles: [
      {
        step: 1,
        ms: 2,
        quantized: true,
        passes: [{ id: "forward", feature: "icicle.forward", view: "main", startMs: 0, ms: 1 }],
      },
    ],
  });
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
  expect(container.textContent).toContain("game.spin");
  tab.set("gpu");
  flush();
  expect(untranslated(container)).toEqual([]);
  expect(container.textContent).toContain("icicle.forward");
  p.select(0);
  tab.set("timeline");
  flush();
  expect(untranslated(container)).toEqual([]);
});

test("the history shows the newest frames while live, and otherwise keeps the selected frame in view, moving only as far as it must", () => {
  // 10 frames, room for 4.
  expect(historyWindow({ count: 10, room: 4, selected: 9, live: true, end: 3 })).toEqual({
    start: 6,
    end: 10,
  });
  expect(historyWindow({ count: 10, room: 4, selected: 7, live: false, end: 10 })).toEqual({
    start: 6,
    end: 10,
  });
  expect(historyWindow({ count: 10, room: 4, selected: 2, live: false, end: 10 })).toEqual({
    start: 2,
    end: 6,
  });
  expect(historyWindow({ count: 10, room: 4, selected: 8, live: false, end: 6 })).toEqual({
    start: 5,
    end: 9,
  });
  // Fewer frames than room, or none selected.
  expect(historyWindow({ count: 3, room: 4, selected: 1, live: false, end: 3 })).toEqual({
    start: 0,
    end: 3,
  });
  expect(historyWindow({ count: 10, room: 4, selected: -1, live: false, end: 12 })).toEqual({
    start: 6,
    end: 10,
  });
});

// The Profiler's canvases laid out and drawn by Chromium, and its export downloaded there.
import type { Optional } from "@icicle-engine/core/protocol-client";
import { cleanup, render, screen } from "@solidjs/testing-library";
import { createRoot, flush } from "solid-js";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";
import type { AppSessions, Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands, download } from "./editor-commands.ts";
import type { CommandUi } from "./menu.tsx";
import { profiler } from "./profiler.ts";
import { ProfilerActions, ProfilerPanel, type ProfilerTab } from "./profiler-panel.tsx";
import { state } from "./state.ts";

afterEach(cleanup);

test("clicking a bar of the history selects its frame and stops following the latest; hovering one names it", async () => {
  let deliver: Optional<(result: unknown) => void>;
  const session = {
    subscribe: async (method: string, listener: (result: unknown) => void) => {
      if (method === "perf.profiles") deliver = listener;
      return () => {};
    },
    client: { call: async () => ({}) },
    report: vi.fn(),
  } as unknown as Session;
  const p = createRoot((dispose) => {
    onTestFinished(dispose);
    return profiler(() => session);
  });
  p.recording.set(true);
  flush();
  await vi.waitFor(() => expect(deliver).toBeDefined());
  deliver?.({
    cursor: 5,
    profiles: [0, 1, 2, 3, 4].map((step) => ({
      step,
      frame: step,
      startMs: step * 20,
      wallMs: 10 + step,
      schedules: [{ schedule: "icicle.update", wallMs: 10 + step }],
    })),
  });
  const ui = { commands: { execute: vi.fn() }, mac: false } as unknown as CommandUi;
  const { container } = render(() => (
    <div style={{ width: "400px" }}>
      <ProfilerPanel profiler={p} ui={ui} tab={state<ProfilerTab>("systems")} />
    </div>
  ));
  flush();
  const summary = () => container.querySelector(".icicle-profiler-summary")?.textContent;
  expect(summary()).toMatch(/^Step 4 /);

  const history = screen.getByRole("group", { name: "Frame history" });
  const canvas = history.querySelector("canvas") as HTMLCanvasElement;
  // Drawn at its laid-out width, once the next display frame comes.
  await vi.waitFor(() =>
    expect(canvas.width).toBe(Math.round(canvas.clientWidth * devicePixelRatio)),
  );
  const box = canvas.getBoundingClientRect();
  expect(box.height).toBe(72);
  // Newest right, 4 px a frame: step 2's bar is the third from the right edge.
  const at = { clientX: box.right - 2 * 4 - 2, clientY: box.bottom - 2, bubbles: true };
  canvas.dispatchEvent(new MouseEvent("mousemove", at));
  flush();
  expect(history.title).toBe("Step 2 · CPU 12.0 ms · GPU —");
  canvas.dispatchEvent(new MouseEvent("click", at));
  flush();
  expect(p.live.get()).toBe(false);
  expect(summary()).toBe("Step 2 · Frame 2 · CPU 12.0 ms · GPU —");
});

/** A Profiler recording a stand-in Session, the panel with its header, and delivery of Step Profiles. */
async function recorded(profiles: unknown[]) {
  let deliver: Optional<(result: unknown) => void>;
  const session = {
    subscribe: async (method: string, listener: (result: unknown) => void) => {
      if (method === "perf.profiles") deliver = listener;
      return () => {};
    },
    client: { call: async () => ({}) },
    report: vi.fn(),
  } as unknown as Session;
  const p = createRoot((dispose) => {
    onTestFinished(dispose);
    return profiler(() => session);
  });
  const commands = createEditorCommands({
    apps: { session: () => session, shown: () => "play" } as unknown as AppSessions,
    dock: {},
    profiler: p,
    saveFile: (name: string, data: Blob) => download(document, name, data),
    mac: false,
    keyOverrides: state({}),
    report: vi.fn(),
  } as unknown as CommandContext);
  const ui: CommandUi = { commands, mac: false };
  p.recording.set(true);
  flush();
  await vi.waitFor(() => expect(deliver).toBeDefined());
  deliver?.({ cursor: profiles.length, profiles });
  render(() => (
    <div style={{ width: "596px" }}>
      <ProfilerActions profiler={p} ui={ui} app="play" />
      <ProfilerPanel profiler={p} ui={ui} tab={state<ProfilerTab>("timeline")} />
    </div>
  ));
  flush();
  return p;
}

const span = (system: string, startMs: number, endMs: number) => ({
  schedule: "icicle.update",
  iteration: 0,
  system,
  position: 0,
  thread: "app",
  startMs,
  endMs,
});

test("the Timeline zooms about the cursor with the wheel, pans by a drag, fits again on a double-click or another frame, and names the span under the cursor", async () => {
  // Each frame: 5 ms of game.early, then 5 ms of game.late.
  const p = await recorded(
    [0, 1].map((step) => ({
      step,
      frame: step,
      startMs: step * 100,
      wallMs: 10,
      schedules: [],
      spans: [
        span("game.early", step * 100, step * 100 + 5),
        span("game.late", step * 100 + 5, step * 100 + 10),
      ],
    })),
  );
  const canvas = screen.getByRole("img", {
    name: "The selected frame's timeline",
  }) as HTMLCanvasElement;
  const lanes = canvas.parentElement as HTMLElement;
  await vi.waitFor(() =>
    expect(canvas.width).toBe(Math.round(canvas.clientWidth * devicePixelRatio)),
  );
  const box = canvas.getBoundingClientRect();
  const at = (fraction: number) => ({
    clientX: box.left + box.width * fraction,
    clientY: box.top + 9,
    bubbles: true,
    cancelable: true,
  });
  /** The tooltip at `fraction` of the way across the App Thread's track. */
  const nameAt = (fraction: number) => {
    canvas.dispatchEvent(new PointerEvent("pointermove", at(fraction)));
    flush();
    return lanes.title.split(" · ")[0];
  };
  expect(lanes.title).toBe("");
  expect(nameAt(0.75)).toBe("game.late");
  expect(lanes.title).toBe("game.late · icicle.update · App Thread · 5.00 ms");

  // e times in about 9 ms, which stays under the cursor: from 5.7 ms on, all game.late.
  const zoomIn = () => {
    const wheel = new WheelEvent("wheel", { ...at(0.9), deltaY: -500 });
    canvas.dispatchEvent(wheel);
    flush();
    return wheel;
  };
  expect(zoomIn().defaultPrevented).toBe(true);
  expect(nameAt(0.9)).toBe("game.late");
  expect(nameAt(0.2)).toBe("game.late");

  // Dragged right its whole width, 3.7 ms back: from 2 ms on. Leaving the canvas on the way, the
  // drag goes on.
  // The mouse, always an active pointer, which the canvas captures.
  canvas.dispatchEvent(
    new PointerEvent("pointerdown", { ...at(0), button: 0, buttons: 1, pointerId: 1 }),
  );
  canvas.dispatchEvent(new PointerEvent("pointerleave", at(-0.1)));
  canvas.dispatchEvent(new PointerEvent("pointermove", { ...at(1), buttons: 1 }));
  canvas.dispatchEvent(new PointerEvent("pointerup", at(1)));
  flush();
  expect(nameAt(0.2)).toBe("game.early");
  expect(nameAt(0.75)).toBe("game.early");

  canvas.dispatchEvent(new MouseEvent("dblclick", at(0.5)));
  flush();
  expect(nameAt(0.75)).toBe("game.late");

  zoomIn();
  expect(nameAt(0.2)).toBe("game.late");
  p.select(0);
  flush();
  expect(nameAt(0.2)).toBe("game.early");
});

test("Export Chrome Trace downloads the recorded frames as JSON that Perfetto opens: named threads and complete events in µs", async () => {
  await recorded([
    {
      step: 3,
      frame: 1,
      startMs: 50,
      wallMs: 2,
      schedules: [],
      spans: [span("game.move", 50.5, 51)],
    },
  ]);
  const blobs: Blob[] = [];
  const createObjectURL = URL.createObjectURL.bind(URL);
  const created = vi.spyOn(URL, "createObjectURL").mockImplementation((blob) => {
    blobs.push(blob as Blob);
    return createObjectURL(blob);
  });
  onTestFinished(() => created.mockRestore());
  const names: string[] = [];
  // The download's link, clicked: kept from saving a file.
  const keep = (e: Event) => {
    if (!(e.target instanceof HTMLAnchorElement)) return;
    names.push(e.target.download);
    e.preventDefault();
  };
  document.addEventListener("click", keep);
  onTestFinished(() => document.removeEventListener("click", keep));

  screen.getByRole("button", { name: "Export Chrome Trace…" }).click();
  expect(names).toHaveLength(1);
  expect(names[0]).toMatch(/^icicle-profile-play-\d{8}-\d{6}\.json$/);
  const trace = JSON.parse(await (blobs[0] as Blob).text());
  expect(trace.displayTimeUnit).toBe("ms");
  expect(trace.traceEvents).toContainEqual({
    ph: "M",
    pid: 1,
    tid: 0,
    name: "thread_name",
    args: { name: "App Thread" },
  });
  expect(trace.traceEvents).toContainEqual({
    ph: "X",
    pid: 1,
    tid: 0,
    cat: "icicle.update",
    name: "game.move",
    ts: 500,
    dur: 500,
    args: { iteration: 0 },
  });
});

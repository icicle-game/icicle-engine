// The Profiler's frame history laid out and drawn by Chromium: a click on a bar selects its frame.
import { cleanup, render, screen } from "@solidjs/testing-library";
import { createRoot, flush } from "solid-js";
import { afterEach, expect, onTestFinished, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import type { CommandUi } from "./menu.tsx";
import { profiler } from "./profiler.ts";
import { ProfilerPanel, type ProfilerTab } from "./profiler-panel.tsx";
import { state } from "./state.ts";

afterEach(cleanup);

test("clicking a bar of the history selects its frame and stops following the latest; hovering one names it", async () => {
  let deliver: ((result: unknown) => void) | undefined;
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

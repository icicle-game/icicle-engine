import {
  IcicleError,
  type ScheduleProfile,
  type StepProfileEntry,
  type StepProfileSpan,
} from "@icicle-engine/core/protocol-client";
import { createRoot, flush } from "solid-js";
import { expect, onTestFinished, test } from "vitest";
import type { Session } from "./app-sessions.ts";
import {
  chromeTrace,
  cpuGroups,
  type GpuFrameProfile,
  type ProfiledFrame,
  profiler,
  systemRows,
} from "./profiler.ts";
import { state } from "./state.ts";

/** A Session that records what the profiler asks of it; the test delivers each read itself. */
function fakeSession(options: { gpuError?: Error; callError?: Error } = {}) {
  const listeners = new Map<string, (result: unknown) => void>();
  const log: string[] = [];
  const calls: unknown[] = [];
  const reported: Error[] = [];
  const session = {
    subscribe: async (method: string, listener: (result: unknown) => void, params?: object) => {
      if (method === "render.gpu_profiles" && options.gpuError) throw options.gpuError;
      log.push(`subscribe ${method} ${JSON.stringify(params)}`);
      listeners.set(method, listener);
      return () => {
        log.push(`unsubscribe ${method}`);
        listeners.delete(method);
      };
    },
    client: {
      call: async (method: string, params: unknown) => {
        calls.push({ method, params });
        if (options.callError) throw options.callError;
        return {};
      },
    },
    report: (e: Error) => reported.push(e),
  } as unknown as Session;
  return {
    session,
    log,
    calls,
    reported,
    subscribed: () => [...listeners.keys()],
    cpu: (...steps: number[]) =>
      listeners.get("perf.profiles")?.({
        cursor: (steps.at(-1) ?? 0) + 1,
        profiles: steps.map((step) => entry(step)),
      }),
    gpu: (result: { profiles: GpuFrameProfile[]; gpuUnavailable?: "unsupported" }) =>
      listeners.get("render.gpu_profiles")?.({ cursor: 0, passTiming: false, ...result }),
  };
}

const entry = (step: number, more: Partial<StepProfileEntry> = {}): StepProfileEntry => ({
  step,
  frame: 0,
  startMs: step * 20,
  wallMs: 5,
  schedules: [],
  ...more,
});

/** Lets the profiler's effects run and its calls settle. */
async function settle(): Promise<void> {
  flush();
  for (let i = 0; i < 5; i++) await new Promise((resolve) => setTimeout(resolve));
}

/** A profiler that follows whichever Session `target` holds, until the test ends. */
function profilerOn(initial: Session | undefined) {
  const target = state<Session | undefined>(initial);
  const p = createRoot((dispose) => {
    onTestFinished(dispose);
    return profiler(target.get);
  });
  return { p, target };
}

async function recording(s: Session) {
  const { p, target } = profilerOn(s);
  p.recording.set(true);
  await settle();
  return { p, target };
}

test("recording subscribes to the Step Profiles with their spans, then to the GPU Frame Profiles; stopping unsubscribes and keeps the history", async () => {
  const s = fakeSession();
  const { p } = profilerOn(s.session);
  await settle();
  expect(s.log).toEqual([]);

  p.recording.set(true);
  await settle();
  expect(s.log).toEqual([
    'subscribe perf.profiles {"spans":true}',
    "subscribe render.gpu_profiles {}",
  ]);
  s.cpu(0, 1, 2);
  expect(p.frames().map((f) => f.step)).toEqual([0, 1, 2]);

  p.recording.set(false);
  await settle();
  expect(s.subscribed()).toEqual([]);
  expect(p.frames().map((f) => f.step)).toEqual([0, 1, 2]);
});

test("each Step is kept once, even when a read gives it again", async () => {
  const s = fakeSession();
  const { p } = await recording(s.session);
  s.cpu(0, 1);
  s.cpu(1, 2);
  expect(p.frames().map((f) => f.step)).toEqual([0, 1, 2]);
});

test("a GPU Frame Profile joins the frame of its Step, and one whose frame is not kept is dropped", async () => {
  const s = fakeSession();
  const { p } = await recording(s.session);
  s.gpu({ profiles: [{ step: 0, ms: 9 }] });
  s.cpu(0, 1, 2);
  s.gpu({ profiles: [{ step: 1, ms: 3 }] });
  s.gpu({ profiles: [{ step: 7, ms: 4 }] });
  expect(p.frames().map((f) => f.gpu?.ms)).toEqual([undefined, 3, undefined]);
});

test("past 2000 frames the oldest go", async () => {
  const s = fakeSession();
  const { p } = await recording(s.session);
  s.cpu(...Array.from({ length: 2005 }, (_, i) => i));
  expect(p.frames()).toHaveLength(2000);
  expect(p.frames()[0]?.step).toBe(5);
});

test("a new target App clears the history, and while recording subscribes to it and turns its pass timing on again", async () => {
  const edit = fakeSession();
  const play = fakeSession();
  const { p, target } = await recording(edit.session);
  p.passTiming.set(true);
  edit.cpu(0, 1);
  await settle();

  target.set(play.session);
  await settle();
  expect(p.frames()).toEqual([]);
  expect(edit.subscribed()).toEqual([]);
  expect(play.subscribed()).toEqual(["perf.profiles", "render.gpu_profiles"]);
  expect(play.calls).toEqual([{ method: "render.set_pass_timing", params: { enabled: true } }]);
  play.cpu(0);
  expect(p.frames().map((f) => f.step)).toEqual([0]);
});

test("a new target App clears the history while not recording too, and subscribes to nothing", async () => {
  const edit = fakeSession();
  const play = fakeSession();
  const { p, target } = await recording(edit.session);
  edit.cpu(0, 1);
  p.recording.set(false);
  await settle();

  target.set(play.session);
  await settle();
  expect(p.frames()).toEqual([]);
  expect(play.log).toEqual([]);
});

test("turning pass timing on or off tells the target App; a failure is reported and the switch goes back", async () => {
  const s = fakeSession();
  const { p } = profilerOn(s.session);
  p.passTiming.set(true);
  p.passTiming.set(false);
  await settle();
  expect(s.calls).toEqual([
    { method: "render.set_pass_timing", params: { enabled: true } },
    { method: "render.set_pass_timing", params: { enabled: false } },
  ]);

  const failing = fakeSession({ callError: new Error("gone") });
  const other = profilerOn(failing.session).p;
  other.passTiming.set(true);
  await settle();
  expect(other.passTiming.get()).toBe(false);
  expect(failing.reported.map((e) => e.message)).toEqual(["gone"]);
});

test("an App with no GPU, or one that cannot time its work, says why, and nothing is reported", async () => {
  const none = fakeSession({ gpuError: new IcicleError("icicle.bad_state", "No GPU.") });
  const a = await recording(none.session);
  expect(a.p.gpu()).toBe("none");
  expect(none.reported).toEqual([]);
  none.cpu(0);
  expect(a.p.frames()).toHaveLength(1);

  const unsupported = fakeSession();
  const b = await recording(unsupported.session);
  expect(b.p.gpu()).toBeUndefined();
  unsupported.gpu({ profiles: [], gpuUnavailable: "unsupported" });
  expect(b.p.gpu()).toBe("unsupported");
  expect(unsupported.reported).toEqual([]);
});

test("the selection follows the newest frame while live; selecting a frame stops following", async () => {
  const s = fakeSession();
  const { p } = await recording(s.session);
  expect(p.selected()).toBeUndefined();
  s.cpu(0, 1);
  expect(p.selected()).toBe(1);

  p.select(0);
  s.cpu(2);
  expect(p.live.get()).toBe(false);
  expect(p.selected()).toBe(0);

  p.live.set(true);
  expect(p.selected()).toBe(2);
  p.clear();
  expect(p.frames()).toEqual([]);
  expect(p.selected()).toBeUndefined();
});

test("once the frames are cleared, or a new target App clears them, the selection follows the newest frame again", async () => {
  const edit = fakeSession();
  const play = fakeSession();
  const { p, target } = await recording(edit.session);
  edit.cpu(0, 1, 2);
  p.select(1);
  p.clear();
  edit.cpu(3);
  expect([p.live.get(), p.selected()]).toEqual([true, 3]);

  p.select(3);
  target.set(play.session);
  await settle();
  play.cpu(0, 1, 2, 3, 4);
  expect([p.live.get(), p.selected()]).toEqual([true, 4]);
});

const schedule = (name: string, wallMs: number): ScheduleProfile => ({
  schedule: name,
  wallMs,
  workMs: wallMs,
  concurrency: 1,
  criticalPathMs: wallMs,
  criticalPath: [],
});

test("cpuGroups puts Fixed Update apart, Extract and Render together, and every other Schedule in Simulation", () => {
  expect(
    cpuGroups(
      entry(0, {
        schedules: [
          schedule("icicle.fixedUpdate", 1),
          schedule("icicle.update", 2),
          schedule("game.ai", 0.5),
          schedule("icicle.extract", 3),
          schedule("icicle.render", 4),
        ],
      }),
    ),
  ).toEqual({ fixed: 1, simulation: 2.5, render: 7 });
});

const span = (
  step: number,
  more: Partial<StepProfileSpan> & { startMs: number; endMs: number },
): StepProfileSpan => ({
  schedule: "icicle.update",
  iteration: 0,
  system: "game.move",
  position: 0,
  thread: "app",
  ...more,
  startMs: step * 100 + more.startMs,
  endMs: step * 100 + more.endMs,
});

test("systemRows counts a run spread over threads once, sums its work, and sorts by total", () => {
  const frames = [
    entry(0, {
      spans: [
        // One run on two Workers.
        span(0, { thread: 1, startMs: 0, endMs: 2 }),
        span(0, { thread: 2, startMs: 0, endMs: 1 }),
        span(0, { system: "game.spin", startMs: 2, endMs: 2.5 }),
      ],
    }),
    entry(1, {
      spans: [
        span(1, { startMs: 0, endMs: 1 }),
        span(1, { schedule: "icicle.fixedUpdate", iteration: 0, startMs: 1, endMs: 2 }),
        span(1, { schedule: "icicle.fixedUpdate", iteration: 1, startMs: 2, endMs: 4 }),
      ],
    }),
    entry(2),
  ];
  expect(systemRows(frames)).toEqual([
    {
      system: "game.move",
      schedule: "icicle.update",
      calls: 2,
      totalMs: 4,
      averageMs: 2,
      maxMs: 3,
    },
    {
      system: "game.move",
      schedule: "icicle.fixedUpdate",
      calls: 2,
      totalMs: 3,
      averageMs: 1.5,
      maxMs: 2,
    },
    {
      system: "game.spin",
      schedule: "icicle.update",
      calls: 1,
      totalMs: 0.5,
      averageMs: 0.5,
      maxMs: 0.5,
    },
  ]);
});

test("chromeTrace names the threads, gives times in µs from the first frame, and puts GPU work where the frame was submitted", () => {
  const frames: ProfiledFrame[] = [
    {
      step: 7,
      frame: 3,
      startMs: 1000,
      wallMs: 5.21,
      schedules: [],
      spans: [
        {
          schedule: "icicle.update",
          iteration: 0,
          system: "game.move",
          position: 0,
          thread: 1,
          startMs: 1000.12,
          endMs: 1000.46,
        },
        {
          schedule: "icicle.render",
          iteration: 0,
          system: "icicle.render.frame",
          position: 0,
          thread: "app",
          startMs: 1003,
          endMs: 1004.9,
        },
      ],
      gpu: {
        step: 7,
        ms: 3.1,
        passes: [
          { id: "forward", feature: "icicle.forward", view: "main", startMs: 0.05, ms: 1.8 },
        ],
      },
    },
    // No spans and a quantized GPU frame: it starts at the end of the Step.
    {
      step: 8,
      frame: 4,
      startMs: 1010,
      wallMs: 2,
      schedules: [],
      gpu: { step: 8, ms: 1, quantized: true },
    },
  ];
  expect(chromeTrace(frames, "play")).toEqual({
    displayTimeUnit: "ms",
    traceEvents: [
      { ph: "M", pid: 1, name: "process_name", args: { name: "icicle Play App" } },
      { ph: "M", pid: 1, tid: 0, name: "thread_name", args: { name: "App Thread" } },
      { ph: "M", pid: 1, tid: 1, name: "thread_name", args: { name: "Worker 1" } },
      { ph: "M", pid: 1, tid: 1000, name: "thread_name", args: { name: "GPU" } },
      {
        ph: "X",
        pid: 1,
        tid: 0,
        cat: "step",
        name: "Step 7",
        ts: 0,
        dur: 5210,
        args: { frame: 3 },
      },
      {
        ph: "X",
        pid: 1,
        tid: 1,
        cat: "icicle.update",
        name: "game.move",
        ts: 120,
        dur: 340,
        args: { iteration: 0 },
      },
      {
        ph: "X",
        pid: 1,
        tid: 0,
        cat: "icicle.render",
        name: "icicle.render.frame",
        ts: 3000,
        dur: 1900,
        args: { iteration: 0 },
      },
      {
        ph: "X",
        pid: 1,
        tid: 1000,
        cat: "gpu",
        name: "GPU frame",
        ts: 4900,
        dur: 3100,
        args: { quantized: false },
      },
      {
        ph: "X",
        pid: 1,
        tid: 1000,
        cat: "gpu",
        name: "forward",
        ts: 4950,
        dur: 1800,
        args: { feature: "icicle.forward", view: "main" },
      },
      {
        ph: "X",
        pid: 1,
        tid: 0,
        cat: "step",
        name: "Step 8",
        ts: 10000,
        dur: 2000,
        args: { frame: 4 },
      },
      {
        ph: "X",
        pid: 1,
        tid: 1000,
        cat: "gpu",
        name: "GPU frame",
        ts: 12000,
        dur: 1000,
        args: { quantized: true },
      },
    ],
  });
  expect(chromeTrace([], "edit").traceEvents[0]).toEqual({
    ph: "M",
    pid: 1,
    name: "process_name",
    args: { name: "icicle Edit App" },
  });
});

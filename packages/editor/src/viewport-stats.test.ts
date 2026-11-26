import type { InspectionClient } from "@icicle-engine/core/protocol-client";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { pollStats, type ViewportStats } from "./viewport-stats.ts";

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

const frameStats = {
  sampleMs: 1000,
  completedFps: 58.6,
  inFlight: 1,
  gpuFrameMs: 4.25,
  gpuSamples: 50,
  tier: "T2",
};
const perf = {
  frame: 7,
  counters: { "icicle.entities": 12, "icicle.render.draws": 30 },
  timings: { schedules: { Update: 1.5, PostUpdate: 0.75 }, systems: { a: 9 } },
};

/** A client whose answers to each method come from `answers`, recording each call as it starts. */
function fakeClient(answers: Record<string, () => Promise<unknown>>) {
  const calls: string[] = [];
  const client: InspectionClient = {
    call: (method: string) => {
      calls.push(method);
      return (answers[method] as () => Promise<unknown>)() as never;
    },
  };
  return { client, calls };
}

test("each round reads Frame Stats and the perf counters, then reads them again 500 ms after both answered", async () => {
  let answer: (value: unknown) => void = () => {};
  const { client, calls } = fakeClient({
    "render.frame_stats": () => new Promise((resolve) => (answer = resolve)),
    "perf.read": async () => perf,
  });
  const seen: ViewportStats[] = [];
  pollStats(client, (s) => seen.push(s));
  expect(calls).toEqual(["render.frame_stats", "perf.read"]);

  // A round still waiting on an answer does not start the next.
  await vi.advanceTimersByTimeAsync(2000);
  expect(calls).toHaveLength(2);

  answer(frameStats);
  await vi.advanceTimersByTimeAsync(0);
  expect(seen).toEqual([
    { fps: 58.6, gpuMs: 4.25, cpuMs: 2.25, draws: 30, entities: 12, tier: "T2" },
  ]);
  await vi.advanceTimersByTimeAsync(499);
  expect(calls).toHaveLength(2);
  await vi.advanceTimersByTimeAsync(1);
  expect(calls).toHaveLength(4);
});

test("a Frame Stats with the Driver's requested rate passes it on", async () => {
  const { client } = fakeClient({
    "render.frame_stats": async () => ({ ...frameStats, requestedFps: 60 }),
    "perf.read": async () => perf,
  });
  const seen: ViewportStats[] = [];
  pollStats(client, (s) => seen.push(s));
  await vi.advanceTimersByTimeAsync(0);
  expect(seen[0]?.requestedFps).toBe(60);
});

test("a call that fails leaves its values undefined and reports nothing", async () => {
  const { client } = fakeClient({
    "render.frame_stats": async () => {
      throw new Error("no GPU");
    },
    "perf.read": async () => ({ ...perf, timings: {} }),
  });
  const seen: ViewportStats[] = [];
  pollStats(client, (s) => seen.push(s));
  await vi.advanceTimersByTimeAsync(0);
  expect(seen).toEqual([
    {
      fps: undefined,
      requestedFps: undefined,
      gpuMs: undefined,
      cpuMs: undefined,
      draws: 30,
      entities: 12,
      tier: undefined,
    },
  ]);
});

test("once stopped it calls nothing more and drops the answers of the round under way", async () => {
  let answer: (value: unknown) => void = () => {};
  const { client, calls } = fakeClient({
    "render.frame_stats": () => new Promise((resolve) => (answer = resolve)),
    "perf.read": async () => perf,
  });
  const onStats = vi.fn();
  const stop = pollStats(client, onStats);
  stop();
  answer(frameStats);
  await vi.advanceTimersByTimeAsync(5000);
  expect(onStats).not.toHaveBeenCalled();
  expect(calls).toHaveLength(2);
});

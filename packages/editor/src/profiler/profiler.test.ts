import { describe, expect, test } from "vitest";
import type { AppSession } from "../app-session.ts";
import { createProfiler } from "./profiler.ts";

describe("Editor Profiler Panel", () => {
  test("polls perf.profiles and render.gpu_profiles, merges by step, and triggers rebuild", async () => {
    let rebuilds = 0;
    const calls: string[] = [];
    const fakeSession = {
      id: "main",
      async call(method: string) {
        calls.push(method);
        if (method === "perf.profiles") {
          return {
            cursor: 3,
            profiles: [
              {
                step: 1,
                frame: 1,
                startMs: 0,
                wallMs: 4.5,
                schedules: [
                  {
                    schedule: "Update",
                    wallMs: 2.1,
                    workMs: 2.1,
                    concurrency: 1,
                    criticalPathMs: 2.1,
                    criticalPath: [],
                  },
                ],
              },
              {
                step: 2,
                frame: 2,
                startMs: 16,
                wallMs: 8.2,
                schedules: [],
              },
            ],
          };
        }
        if (method === "render.gpu_profiles") {
          return {
            cursor: 3,
            passTiming: true,
            profiles: [
              {
                step: 1,
                ms: 3.1,
                passes: [
                  {
                    id: "main/opaque",
                    feature: "icicle.opaque",
                    view: "main",
                    startMs: 0,
                    ms: 2.0,
                  },
                ],
              },
            ],
          };
        }
        return {};
      },
    } as unknown as AppSession;

    const panel = createProfiler({
      world: () => fakeSession,
      isOpen: () => true,
      rebuild: () => {
        rebuilds++;
      },
    });

    await panel.poll();
    expect(rebuilds).toBe(1);
    const snap = panel.snapshot();
    expect(snap.frames).toHaveLength(2);
    expect(snap.frames[0]?.step).toBe(1);
    expect(snap.frames[0]?.cpuMs).toBeCloseTo(4.5, 4);
    expect(snap.frames[0]?.gpuMs).toBeCloseTo(3.1, 4);
    expect(snap.frames[0]?.gpuPasses).toEqual([{ id: "main/opaque", ms: 2.0 }]);
    expect(snap.passTiming).toBe(true);
    expect(calls).toEqual(["perf.profiles", "render.gpu_profiles"]);

    await panel.opened?.();
    expect(panel.snapshot().frames).toHaveLength(0);
  });
});

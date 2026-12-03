import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import type { FrameStats } from "@icicle-engine/gpu";
import { connect, openProject } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

test("when the GPU is slower than the frames, the real-time Driver keeps at most 2 frames in flight and steps no faster than the GPU completes them", {
  timeout: 240_000,
}, async () => {
  const view = Object.assign(document.createElement("canvas"), { width: 512, height: 512 });
  document.body.append(view);
  await openProject({ root: "/test/gpu-bound-project/", canvas: () => view });
  const host = createInspectionClient(connect());
  await host.call("host.create_app", { appId: "play", mode: "play" });
  const app = createInspectionClient(connect("play"));
  const stats = () => app.call("render.frame_stats") as Promise<FrameStats>;

  // Scales the fragment loop until a frame takes the GPU over 25 ms and it falls behind the frames
  // asked of it; adaptive jumps keep fast discrete GPUs within timeout without overshooting.
  let iterations = 64;
  for (;;) {
    expect(iterations).toBeLessThanOrEqual(64 * 2 ** 18);
    await app.call("acme.set_iterations", { iterations });
    let s: FrameStats;
    do {
      // The mean covers the last second; frames already queued ran the shorter loop. Without one
      // timed in it, how long a frame takes is not known yet, or it takes over a second.
      await sleep(1500);
      s = await stats();
      expect(s.inFlight).toBeLessThanOrEqual(2);
    } while (s.gpuFrameMs === undefined);
    if (s.gpuFrameMs > 25 && (s.requestedFps ?? 0) > 1.2 * s.completedFps) break;
    const factor = s.gpuFrameMs > 0.25 ? Math.min(8, Math.max(2, Math.ceil(35 / s.gpuFrameMs))) : 4;
    iterations *= factor;
  }

  const perfFrame = async () => (await app.call("perf.read", { names: [] })).frame;
  // The App Worker answers both calls back to back, so the Step count and the stats are of one
  // moment, which is between `sent` and `at`.
  const sample = async () => {
    const sent = performance.now();
    const [frame, s] = await Promise.all([perfFrame(), stats()]);
    return { sent, at: performance.now(), frame, ...s };
  };
  const first = await sample();
  let last = first;
  const samples = [first];
  // completedFps counts the frames completed in the last second, so the Steps it bounds are those
  // of the same second: the GPU's pace changes from second to second on a busy machine.
  const inLastSecond = () => samples.find((s) => s !== last && s.sent >= last.at - 1000);
  while (last.at - first.at < 3000 || !inLastSecond()) {
    await sleep(100);
    last = await sample();
    expect(last.inFlight).toBeLessThanOrEqual(2);
    samples.push(last);
  }
  const { completedFps, requestedFps = 0 } = last;
  expect(last.frame - (inLastSecond() ?? last).frame).toBeLessThanOrEqual(completedFps * 1.15 + 2);
  expect(requestedFps).toBeGreaterThan(completedFps);
});

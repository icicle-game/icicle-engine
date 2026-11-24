import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import type { FrameStats } from "@icicle-engine/gpu";
import { connect, openProject } from "@icicle-engine/host-browser";
import { expect, test } from "vitest";

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

test("when the GPU is slower than the frames, the real-time Driver keeps at most 2 frames in flight and steps no faster than the GPU completes them", {
  timeout: 120_000,
}, async () => {
  const view = Object.assign(document.createElement("canvas"), { width: 512, height: 512 });
  document.body.append(view);
  await openProject({ root: "/test/gpu-bound-project/", canvas: () => view });
  const host = createInspectionClient(connect());
  await host.call("host.create_app", { appId: "play", mode: "play" });
  const app = createInspectionClient(connect("play"));
  const stats = () => app.call("render.frame_stats") as Promise<FrameStats>;

  // Doubles the fragment loop until a frame takes the GPU over 25 ms.
  let iterations = 64;
  let gpuFrameMs = 0;
  for (let i = 0; i <= 12 && !(gpuFrameMs > 25); i++, iterations *= 2) {
    await app.call("acme.set_iterations", { iterations });
    // The mean covers the last second; frames already queued ran the shorter loop.
    await sleep(1500);
    gpuFrameMs = (await stats()).gpuFrameMs ?? 0;
  }
  expect(gpuFrameMs).toBeGreaterThan(25);

  const perfFrame = async () => (await app.call("perf.read", { names: [] })).frame;
  // The App Worker answers both calls back to back, so the Step count and the stats are of one moment.
  const sample = async () => {
    const [frame, s] = await Promise.all([perfFrame(), stats()]);
    return { at: performance.now(), frame, ...s };
  };
  const first = await sample();
  let last = first;
  const samples = [first];
  while (last.at - first.at < 3000) {
    await sleep(100);
    last = await sample();
    expect(last.inFlight).toBeLessThanOrEqual(2);
    samples.push(last);
  }
  // completedFps counts the frames completed in the last second, so the Steps it bounds are those
  // of the same second: the GPU's pace changes from second to second on a busy machine.
  const secondAgo = samples.find((s) => s.at >= last.at - 1000) ?? last;
  const { completedFps, requestedFps = 0 } = last;
  expect(last.frame - secondAgo.frame).toBeLessThanOrEqual(completedFps * 1.15 + 2);
  expect(requestedFps).toBeGreaterThan(completedFps);
});

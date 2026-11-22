import { expect, test } from "vitest";
import { commands } from "vitest/browser";
import type { PhysicsPageRuns } from "./physics-page/main.ts";

declare module "vitest/browser" {
  interface BrowserCommands {
    runPhysicsPage(
      serve: "dev" | "build",
      isolated: boolean,
      csp?: string,
    ): Promise<PhysicsPageRuns>;
  }
}

const pages = [
  { serve: "dev", isolated: true, build: "multithread", executor: "parallel" },
  { serve: "build", isolated: true, build: "multithread", executor: "parallel" },
  { serve: "build", isolated: false, build: "singlethread", executor: "single" },
] as const;

for (const { serve, isolated, build, executor } of pages) {
  const page = `${serve === "dev" ? "the dev server" : "a production build"}, ${isolated ? "cross-origin isolated" : "not isolated"}`;
  // Each run loads Jolt's Wasm and starts the App's Workers; slow on a software-rendered CI runner.
  test(`on ${page}, the Jolt ${build} build drops a box to rest, stacks 2D boxes, hits the box with a raycast, and repeats each run's World Hash`, {
    timeout: 180_000,
  }, async () => {
    const { fall, stack } = await commands.runPhysicsPage(serve, isolated);
    for (const run of [...fall, ...stack]) {
      expect(run).toMatchObject({ build, executor });
      // A running Jolt worker thread has imported the contact collector from its data: URL.
      expect(run.workerThreads > 0).toBe(build === "multithread");
    }

    const [first, second] = fall;
    expect(second?.worldHash).toBe(first?.worldHash);
    const box = first?.entities.find((e) => e.sceneId === "box");
    expect(box?.translation[1]).toBeCloseTo(0.5, 1);
    expect(first?.activeBodies).toBe(0);
    // The box's top is at y = 1, nine below the ray's origin.
    expect(first?.ray.hits[0]).toMatchObject({
      entity: box?.entity,
      distance: expect.closeTo(9, 1),
    });

    expect(stack[1]?.worldHash).toBe(stack[0]?.worldHash);
    const heights = ["box-0", "box-1", "box-2"].map(
      (id) => stack[0]?.entities.find((e) => e.sceneId === id)?.translation[1],
    );
    expect(heights).toEqual([0.5, 1.5, 2.5].map((y) => expect.closeTo(y, 1)));
  });
}

test("on a production build whose Content Security Policy forbids data: imports, Jolt worker threads cannot load the contact collector, so none runs", {
  timeout: 180_000,
}, async () => {
  const csp = "script-src 'self' 'wasm-unsafe-eval'";
  const { fall } = await commands.runPhysicsPage("build", true, csp);
  expect(fall[0]).toMatchObject({ build: "multithread", workerThreads: 0 });
});

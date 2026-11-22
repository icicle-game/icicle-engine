import {
  type AppOptions,
  createApp,
  type Host,
  importPlugin,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { FaultKind, TaskFault } from "./fixtures/faults.ts";
import { Crossings } from "./fixtures/swarm.ts";
import { nodeHost } from "./node-host.ts";

const swarm = {
  module: new URL("./fixtures/swarm.ts", import.meta.url).href,
  export: "SwarmPlugin",
};

/** Runs the swarm for 40 Steps; returns the World Hash and how many Entities there are. */
async function runSwarm(options: Omit<AppOptions, "plugins">) {
  const app = createApp({ plugins: [await importPlugin(swarm)], ...options });
  await app.start();
  try {
    for (let i = 0; i < 40; i++) app.step(1 / 60);
    const entities = app.world.archetypes.reduce(
      (n, a) => n + a.chunks.reduce((m, c) => m + c.length, 0),
      0,
    );
    return {
      executor: app.registryReport().executor.kind,
      hash: worldHash(app.world).hash,
      entities,
      crossings: app.world.resource(Crossings).count,
    };
  } finally {
    await app.dispose();
  }
}

test("a Task Pool Worker whose rebuild registers something else fails start", async () => {
  const twoFaced = await importPlugin({
    module: new URL("./fixtures/two-faced.ts", import.meta.url).href,
    export: "TwoFacedPlugin",
  });
  const app = createApp({ plugins: [twoFaced], host: nodeHost(), workers: 1 });
  expect(app.registryReport().executor.kind).toBe("parallel");
  await expect(app.start()).rejects.toThrow(
    /^A Task Pool Worker could not start: The Registry hash here is [0-9a-f]{16} but [0-9a-f]{16} on the App Thread; every Plugin's build must register the same things on every thread\.$/,
  );
  await app.dispose();
});

test("a Node Host reporting no shared memory, or a thread that cannot block, gets the Single-Thread Executor", async () => {
  const root = await importPlugin(swarm);
  const kind = (host: Host) => createApp({ plugins: [root], host }).registryReport().executor;
  expect(kind(nodeHost({ sharedMemory: false })).kind).toBe("single");
  expect(kind(nodeHost({ canBlock: false })).kind).toBe("single");
  expect(kind(nodeHost({ threads: false })).kind).toBe("single");
  const app = createApp({ plugins: [root], host: nodeHost(), workers: 1 });
  expect(app.registryReport().executor.kind).toBe("parallel");
  await app.dispose();
});

// Two Task Pools, each Worker importing the swarm and rebuilding its Plugins, take about 3 s on a two-core runner.
test("the swarm, Transform hierarchy included, reaches the same World Hash on 1 thread and on Task Pools of 1 and 3 Workers", {
  timeout: 20_000,
}, async () => {
  const single = await runSwarm({ executor: "single" });
  const one = await runSwarm({ host: nodeHost(), executor: "parallel", workers: 1 });
  const three = await runSwarm({ host: nodeHost(), executor: "parallel", workers: 3 });
  // Slices spawned markers through Commands and wrote Messages that a Pinned System counted.
  expect(single.entities).toBeGreaterThan(2000);
  expect(single.crossings).toBeGreaterThan(0);
  expect([one.executor, three.executor]).toEqual(["parallel", "parallel"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);
});

test("a sliced System that throws something other than an Error on a Task Pool Worker fails the Step, naming the System and the Worker, instead of blocking it", {
  timeout: 10_000,
}, async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "FaultsPlugin",
  });
  const app = createApp({ plugins: [faults], host: nodeHost(), workers: 1 });
  await app.start();
  try {
    app.world.spawn([TaskFault, { kind: FaultKind.throwNonError }]);
    expect(() => app.step(1 / 60)).toThrow(
      'System "faults.task" failed on Task Pool Worker 1: undefined',
    );
  } finally {
    await app.dispose();
  }
});

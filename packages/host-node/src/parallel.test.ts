import {
  type AppOptions,
  createApp,
  type Host,
  importPlugin,
  serveTaskWorker,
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

test("a Task Pool Worker that dies after finishing its slices fails only the next Step that needs it", async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "FaultsPlugin",
  });
  let dieAfterTask = false;
  // Served on this thread and answering at once, so it dies before the App Thread looks at it.
  const host: Host = {
    sharedMemory: true,
    threads: true,
    canBlock: true,
    coreBudget: 2,
    spawnTaskWorker() {
      const toApp: ((message: unknown) => void)[] = [];
      let toWorker: (message: unknown) => void = () => {};
      const died = serveTaskWorker({
        postMessage: (message) => {
          for (const l of toApp) l(message);
        },
        onMessage: (listener) => {
          toWorker = listener;
        },
      });
      return {
        postMessage(message) {
          toWorker(message);
          if (dieAfterTask) died("it exited after its task");
        },
        onMessage: (listener) => toApp.push(listener),
        terminate() {},
      };
    },
  };
  const app = createApp({ plugins: [faults], host, workers: 1 });
  await app.start();
  try {
    const fault = app.world.spawn([TaskFault, { kind: FaultKind.nothing }]);
    dieAfterTask = true;
    app.step(1 / 60);
    // Its slice's despawn arrived.
    expect(app.world.alive(fault)).toBe(false);

    app.world.spawn([TaskFault, { kind: FaultKind.nothing }]);
    expect(() => app.step(1 / 60)).toThrow(
      'System "faults.task" failed: Task Pool Worker 1 died: it exited after its task',
    );
  } finally {
    await app.dispose();
  }
});

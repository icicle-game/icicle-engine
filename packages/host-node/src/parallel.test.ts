import { execFile } from "node:child_process";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import {
  AnimationTarget,
  type AppOptions,
  ChildOf,
  createApp,
  type Entity,
  type ExecutorFactory,
  type Host,
  importPlugin,
  query,
  read,
  type SystemRun,
  serveTaskWorker,
  type TaskPoolRunner,
  type TaskWorker,
  Transform,
  Update,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { FaultKind, TaskFault } from "./fixtures/faults.ts";
import { Age, Brood, Counted } from "./fixtures/kin.ts";
import { Crossings } from "./fixtures/swarm.ts";
import { Where } from "./fixtures/where.ts";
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
    let crossings = 0;
    app.world.query(query([read(Crossings)])).forEach((c) => {
      crossings += c.count;
    });
    const update = app.scheduleReport().schedules.find((s) => s.id === Update);
    const at = update?.systems.findIndex((s) => s.id === "swarm.count") as number;
    return {
      executor: app.registryReport().executor.kind,
      hash: worldHash(app.world).hash,
      entities,
      crossings,
      /** Where `swarm.count` is in the Schedule, and whether it is Pinned. */
      count: { at: `${Update}#${at}`, pinned: update?.systems[at]?.pinned },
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

// Two Task Pools, each Worker importing the swarm and rebuilding its Plugins: about 3 s of CPU,
// which takes up to 36 s at load 80.
test("the swarm, Transform hierarchy included, reaches the same World Hash on 1 thread and on Task Pools of 1 and 3 Workers", {
  timeout: 60_000,
}, async () => {
  const single = await runSwarm({ executor: "single" });
  const one = await runSwarm({ host: nodeHost(), executor: "parallel", workers: 1 });
  const three = await runSwarm({ host: nodeHost(), executor: "parallel", workers: 3 });
  // Slices spawned markers through Commands and wrote Messages that a sliced reader counted.
  expect(single.entities).toBeGreaterThan(2000);
  expect(single.crossings).toBeGreaterThan(0);
  expect([one.executor, three.executor]).toEqual(["parallel", "parallel"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);
});

/** Steps 6 Chunks of parents with 0 to 3 children each, then again after reparenting some children. */
async function runKin(options: Omit<AppOptions, "plugins">) {
  const kin = { module: new URL("./fixtures/kin.ts", import.meta.url).href, export: "KinPlugin" };
  const app = createApp({ plugins: [await importPlugin(kin)], ...options });
  await app.start();
  try {
    const { world } = app;
    const parents = Array.from({ length: 6 * 256 }, () => world.spawn([Brood], [Counted]));
    const last = parents.map((parent, i) => {
      let child: Entity | undefined;
      for (let k = 1; k <= i % 4; k++)
        child = world.spawn([Age, { years: k }], [ChildOf, { parent }]);
      return child;
    });
    app.step(1 / 60);
    // The last child of each parent of 3 moves to the next parent, which had none.
    parents.forEach((_, i) => {
      const next = parents[i + 1];
      if (i % 4 === 3 && next !== undefined)
        world.insert(last[i] as Entity, ChildOf, { parent: next });
    });
    app.step(1 / 60);
    const threads = new Set<number>();
    world.query(query([read(Counted)])).forEach((c) => void threads.add(c.thread));
    return {
      executor: app.registryReport().executor.kind,
      hash: worldHash(world).hash,
      years: parents.slice(0, 9).map((p) => world.get(p, Brood)?.years),
      threads,
    };
  } finally {
    await app.dispose();
  }
}

/** Runs the dancers for 60 Steps once their clips are ready; returns the World Hash and a sampled pose. */
async function runDancers(options: Omit<AppOptions, "plugins">) {
  const dancers = {
    module: new URL("./fixtures/dancers.ts", import.meta.url).href,
    export: "DancersPlugin",
  };
  const app = createApp({ plugins: [await importPlugin(dancers)], ...options });
  await app.start();
  try {
    app.step(1 / 60);
    await app.assets.settled();
    for (let i = 0; i < 60; i++) app.step(1 / 60);
    const unbound: number[] = [];
    const poses: number[][] = [];
    app.world.query(query([read(AnimationTarget), read(Transform)])).forEach((target, t) => {
      if (!app.world.alive(target.player)) unbound.push(target.id);
      poses.push([...t.translation, ...t.rotation]);
    });
    return {
      executor: app.registryReport().executor.kind,
      hash: worldHash(app.world).hash,
      unbound,
      poses,
    };
  } finally {
    await app.dispose();
  }
}

test("a sliced System reads children through the Hierarchy on Task Pool Workers, reaching the single-thread World Hash on 1 and 3 Workers", {
  timeout: 30_000,
}, async () => {
  const single = await runKin({ executor: "single" });
  const one = await runKin({ host: nodeHost(), executor: "parallel", workers: 1 });
  const three = await runKin({ host: nodeHost(), executor: "parallel", workers: 3 });
  expect(single.years).toEqual([0, 1, 3, 3, 3, 1, 3, 3, 3]);
  expect([one.executor, three.executor]).toEqual(["parallel", "parallel"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);
  // The main thread is 0.
  expect([...single.threads]).toEqual([0]);
  expect([one.threads.size, one.threads.has(0)]).toEqual([1, false]);
  expect([three.threads.size, three.threads.has(0)]).toEqual([3, false]);
});

// Two Task Pools, each Worker importing the dancers and rebuilding its Plugins: about 16 s at load 95.
test("animated targets, bound and sampled in Chunks, reach the same World Hash on 1 thread and on Task Pools of 1 and 3 Workers", {
  timeout: 60_000,
}, async () => {
  const single = await runDancers({ executor: "single" });
  const one = await runDancers({ host: nodeHost(), executor: "parallel", workers: 1 });
  const three = await runDancers({ host: nodeHost(), executor: "parallel", workers: 3 });
  // Every target found its Player, and the clips moved them.
  expect(single.unbound).toEqual([]);
  expect(single.poses).toHaveLength(800);
  expect(new Set(single.poses.map((p) => p.join())).size).toBeGreaterThan(100);
  expect([one.executor, three.executor]).toEqual(["parallel", "parallel"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);
});

test("the swarm's sliced Message reader is not Pinned, and its Slices on the Workers read the Messages the App Thread wrote", {
  timeout: 30_000,
}, async () => {
  const host = nodeHost();
  const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
  const ran = new Set<string>();
  host.spawnTaskWorker = (lifeline) => {
    const worker = spawn(lifeline);
    return {
      postMessage(message) {
        const m = message as { type: string; schedule?: string; position?: number };
        if (m.type === "run") ran.add(`${m.schedule}#${m.position}`);
        worker.postMessage(message);
      },
      onMessage: (listener) => worker.onMessage(listener),
      terminate: () => worker.terminate(),
    };
  };
  const single = await runSwarm({ executor: "single" });
  const three = await runSwarm({ host, executor: "parallel", workers: 3 });
  expect(three.count.pinned).toBe(false);
  expect(ran.has(three.count.at)).toBe(true);
  expect(single.crossings).toBeGreaterThan(0);
  expect(three.crossings).toBe(single.crossings);
});

test("a process that runs an App on a Task Pool exits by itself once the App is disposed", {
  timeout: 20_000,
}, async () => {
  const { stdout } = await promisify(execFile)(
    process.execPath,
    [fileURLToPath(new URL("./fixtures/one-step.ts", import.meta.url))],
    // Killed, it fails the test.
    { timeout: 15_000 },
  );
  expect(stdout).toBe("1\n");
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

test("a Task Pool Worker terminated without running its exit handlers fails the Step that waits for it, naming the System and the Worker, instead of blocking it", async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "FaultsPlugin",
  });
  const host = nodeHost();
  const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
  const spawned: TaskWorker[] = [];
  host.spawnTaskWorker = (lifeline) => {
    const worker = spawn(lifeline);
    spawned.push(worker);
    return worker;
  };
  const app = createApp({ plugins: [faults], host, workers: 1 });
  await app.start();
  try {
    // Its thread stops some time after this returns, and may finish a Step's task before then:
    // Steps go on until one waits for it.
    spawned[0]?.terminate();
    const stepUntilItFails = () => {
      for (;;) {
        app.world.spawn([TaskFault, { kind: FaultKind.nothing }]);
        app.step(1 / 60);
      }
    };
    expect(stepUntilItFails).toThrow(
      'System "faults.task" failed: Task Pool Worker 1 died: its thread exited with code 1',
    );
  } finally {
    await app.dispose();
  }
});

test("a Task Pool Worker that runs out of memory fails the Step that waits for it, naming the System and the Worker, instead of blocking it", {
  timeout: 10_000,
}, async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "FaultsPlugin",
  });
  const host = nodeHost({ taskWorkerLimits: { maxOldGenerationSizeMb: 32 } });
  const app = createApp({ plugins: [faults], host, workers: 1 });
  await app.start();
  try {
    app.world.spawn([TaskFault, { kind: FaultKind.outOfMemory }]);
    expect(() => app.step(1 / 60)).toThrow(
      'System "faults.task" failed: Task Pool Worker 1 died: Worker terminated due to reaching memory limit: JS heap out of memory',
    );
  } finally {
    await app.dispose();
  }
});

/** A third-party Executor written from scratch: back to front as conflicts allow, each sliced, unpinned System Run on the App's Task Pool. */
const pooled: ExecutorFactory = (ctx) => {
  const pool = ctx.taskPool();
  return {
    kind: "test.pooled",
    run(schedule) {
      const s = ctx.begin(schedule);
      const done = new Set<number>();
      while (done.size < s.systems.length) {
        for (let i = s.systems.length - 1; i >= 0; i--) {
          const r = s.systems[i] as SystemRun;
          if (done.has(i) || !r.after.every((j) => done.has(j))) continue;
          if (r.sliced && !r.access.pinned) {
            r.start();
            pool.run(r);
            r.finish();
          } else r.run();
          done.add(i);
        }
      }
      s.end();
    },
    start: async () => {},
    dispose() {},
  };
};

const where = {
  module: new URL("./fixtures/where.ts", import.meta.url).href,
  export: "WherePlugin",
};

/** Steps an App of `where` with `executor` over 6 Chunks of Entities. */
async function whereApp(options: Omit<AppOptions, "plugins">) {
  const app = createApp({ plugins: [await importPlugin(where)], host: nodeHost(), ...options });
  await app.start();
  for (let i = 0; i < 6 * 256; i++) app.world.spawn([Where, { thread: 0 }]);
  return app;
}

// Four Task Pools, each Worker importing its Plugins, take a few seconds on a two-core runner.
test("a third-party Executor giving sliced System Runs to the App's Task Pool reaches the Single-Thread Executor's World Hash on 1 and 3 Workers, its Slices running on the Workers", {
  timeout: 30_000,
}, async () => {
  const single = await runSwarm({ executor: "single" });
  const one = await runSwarm({ host: nodeHost(), executor: pooled, workers: 1 });
  const three = await runSwarm({ host: nodeHost(), executor: pooled, workers: 3 });
  expect([one.executor, three.executor]).toEqual(["test.pooled", "test.pooled"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);

  const threads = async (workers: number) => {
    const app = await whereApp({ executor: pooled, workers });
    try {
      app.step(1 / 60);
      const seen = new Set<number>();
      app.world.query(query([read(Where)])).forEach((w) => void seen.add(w.thread));
      return seen;
    } finally {
      await app.dispose();
    }
  };
  const [onOne, onThree] = [await threads(1), await threads(3)];
  // The main thread is 0.
  expect([onOne.size, onOne.has(0)]).toEqual([1, false]);
  expect([onThree.size, onThree.has(0)]).toEqual([3, false]);
});

test("giving the Task Pool a Pinned, unsliced, unstarted or partly run System Run fails the Step, naming the Executor and the System", {
  timeout: 10_000,
}, async () => {
  let misuse: [string, (r: SystemRun, pool: TaskPoolRunner) => void] = ["", () => {}];
  const app = await whereApp({
    executor: (ctx) => {
      const pool = ctx.taskPool();
      return {
        kind: "test.misuse",
        run(schedule) {
          const s = ctx.begin(schedule);
          for (const r of s.systems) {
            if (r.id === misuse[0]) misuse[1](r, pool);
            else r.run();
          }
          s.end();
        },
        start: async () => {},
        dispose() {},
      };
    },
    workers: 1,
  });
  const step = (id: string, how: (r: SystemRun, pool: TaskPoolRunner) => void) => {
    misuse = [id, how];
    return () => app.step(1 / 60);
  };
  try {
    const startThenPool = (r: SystemRun, pool: TaskPoolRunner) => {
      r.start();
      pool.run(r);
    };
    expect(step("where.pinned", startThenPool)).toThrow(
      'Executor "test.misuse" gave Pinned System "where.pinned" to the Task Pool; it runs only on the App Thread.',
    );
    expect(step("where.whole", startThenPool)).toThrow(
      'Executor "test.misuse" gave System "where.whole", which is not sliced, to the Task Pool.',
    );
    expect(step("where.record", (r, pool) => pool.run(r))).toThrow(
      'Executor "test.misuse" gave System "where.record" to the Task Pool outside its start() and finish().',
    );
    expect(
      step("where.record", (r, pool) => {
        r.start();
        r.runSlices(0, 1);
        pool.run(r);
      }),
    ).toThrow(
      'Executor "test.misuse" gave System "where.record" to the Task Pool after 1 of its Slices ran; the Task Pool runs all of them.',
    );
  } finally {
    await app.dispose();
  }
});

test("a Task Pool Worker whose thread exits during a third-party Executor's System Run fails the Step, naming the System and the Worker", {
  timeout: 10_000,
}, async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "FaultsPlugin",
  });
  const app = createApp({ plugins: [faults], host: nodeHost(), executor: pooled, workers: 1 });
  await app.start();
  try {
    app.world.spawn([TaskFault, { kind: FaultKind.exit }]);
    expect(() => app.step(1 / 60)).toThrow(
      'System "faults.task" failed: Task Pool Worker 1 died: its thread exited with code 1',
    );
  } finally {
    await app.dispose();
  }
});

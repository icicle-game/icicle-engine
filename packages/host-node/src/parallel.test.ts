import { execFile } from "node:child_process";
import { createHash } from "node:crypto";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import {
  AnimationTarget,
  type App,
  type AppOptions,
  type AssetStore,
  addressedInspectionPlugin,
  ChildOf,
  createApp,
  createInspectionClient,
  type Entity,
  type ExecutorFactory,
  GlobalTransform,
  type Host,
  importPlugin,
  type Optional,
  PostUpdate,
  query,
  read,
  ScreenMessages,
  SpringChain,
  SpringCollider,
  SpringJoint,
  type SystemRun,
  serveInspection,
  serveTaskWorker,
  type TaskPoolRunner,
  type TaskWorker,
  Transform,
  Update,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { FAIL, SLOW, Voice } from "./fixtures/chatter.ts";
import { driveChurn } from "./fixtures/churn.ts";
import { strideClip } from "./fixtures/dancers.ts";
import { FaultKind, Slowed, SlowFault, TaskFault } from "./fixtures/faults.ts";
import { Ear } from "./fixtures/flood.ts";
import { Culled, Seen } from "./fixtures/herd.ts";
import { Age, Brood, Counted } from "./fixtures/kin.ts";
import { Meet, MetA, MetB } from "./fixtures/meet.ts";
import { Quotient } from "./fixtures/nans.ts";
import { Crossings } from "./fixtures/swarm.ts";
import { Last, Where, Whole } from "./fixtures/where.ts";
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

test("a Task Pool Worker whose Plugin's module throws fails start, its stack naming where the module threw", async () => {
  const root = await importPlugin({
    module: new URL("./fixtures/main-thread-only.ts", import.meta.url).href,
    export: "MainThreadOnlyPlugin",
  });
  const app = createApp({ plugins: [root], host: nodeHost(), workers: 1 });
  const failed = await app.start().then(
    () => undefined,
    (e: Error) => e,
  );
  expect(failed?.message).toBe(
    "A Task Pool Worker could not start: This module loads on the main thread only.",
  );
  expect(failed?.stack).toMatch(/main-thread-only\.ts:4:\d+/);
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

test("where this thread, or a Task Pool Worker, may not run WebAssembly the swarm reaches the same World Hash", {
  timeout: 60_000,
}, async () => {
  const { hash } = await runSwarm({ executor: "single" });
  const host = nodeHost();
  const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
  let refused = 0;
  host.spawnTaskWorker = (lifeline) => {
    const worker = spawn(lifeline);
    return {
      ...worker,
      postMessage(m) {
        const thread = (m as { thread?: number }).thread;
        // A Worker without memory of its own runs no WebAssembly.
        if (thread !== undefined) refused++;
        worker.postMessage(thread === undefined ? m : { ...(m as object), thread: undefined });
      },
    };
  };
  const without = await runSwarm({ host, executor: "parallel", workers: 3 });
  expect(refused).toBe(3);
  const flag = globalThis as { ICICLE_NO_WASM?: boolean };
  flag.ICICLE_NO_WASM = true;
  try {
    const none = await runSwarm({ host: nodeHost(), executor: "parallel", workers: 3 });
    expect([without.hash, none.hash]).toEqual([hash, hash]);
  } finally {
    delete flag.ICICLE_NO_WASM;
  }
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
      let child: Optional<Entity>;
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

/**
 * Runs the dancers for 60 Steps once their clips are ready, reloading the walk as another clip
 * halfway; returns the World Hash, a sampled pose, and which threads ran each animation System
 * in the last Step.
 */
async function runDancers(options: Omit<AppOptions, "plugins">) {
  const dancers = {
    module: new URL("./fixtures/dancers.ts", import.meta.url).href,
    export: "DancersPlugin",
  };
  const app = createApp({
    plugins: [await importPlugin(dancers), addressedInspectionPlugin],
    ...options,
  });
  await app.start();
  try {
    app.step(1 / 60);
    await app.assets.settled();
    for (let i = 0; i < 30; i++) app.step(1 / 60);
    await (app.assets as AssetStore).write("walk.clip", strideClip);
    app.assets.reload("icicle.animationClip:walk.clip");
    await app.assets.settled();
    for (let i = 0; i < 30; i++) app.step(1 / 60);
    const { spans } = await createInspectionClient(serveInspection(app)).call("perf.profile");
    const threads: Record<string, Set<number | "app">> = {};
    for (const { system, thread } of spans) {
      if (!system.startsWith("icicle.animation.")) continue;
      threads[system] = (threads[system] ?? new Set()).add(thread);
    }
    const postUpdate = app.scheduleReport().schedules.find((s) => s.id === PostUpdate);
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
      threads,
      pinned: postUpdate?.systems.filter((s) => s.pinned).map((s) => s.id),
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
test("400 Players driving 1200 targets, a clip reloaded on the way, reach the same World Hash on 1 thread and on Task Pools of 1 and 3 Workers, none of the animation Systems Pinned and apply's Slices on several Workers", {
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
  expect(three.pinned?.filter((id) => id.startsWith("icicle.animation."))).toEqual([]);
  const apply = three.threads["icicle.animation.apply.icicle.Transform"] ?? new Set();
  expect([apply.size > 1, apply.has("app")]).toEqual([true, false]);
});

/**
 * The dancers' World Hash after each of 10 Steps, with 3 Redraws after the fifth when `redraws`;
 * then where a hips target is placed after it moved and the App redrew.
 */
async function redrawnDancers(options: Omit<AppOptions, "plugins">, redraws: boolean) {
  const dancers = {
    module: new URL("./fixtures/dancers.ts", import.meta.url).href,
    export: "DancersPlugin",
  };
  const app = createApp({ plugins: [await importPlugin(dancers)], ...options });
  await app.start();
  try {
    app.step(1 / 60);
    await app.assets.settled();
    const hashes: string[] = [];
    for (let i = 0; i < 10; i++) {
      if (i === 5 && redraws) for (let k = 0; k < 3; k++) app.redraw();
      app.step(1 / 60);
      hashes.push(worldHash(app.world).hash);
    }
    let hips: Optional<Entity>;
    app.world.query(query([read(AnimationTarget)], { with: [Transform] })).forEach((_, e) => {
      hips ??= e;
    });
    app.world.insert(hips as Entity, Transform, { translation: [4, 5, 6] });
    app.redraw();
    const matrix = app.world.get(hips as Entity, GlobalTransform)?.matrix ?? [];
    return {
      executor: app.registryReport().executor.kind,
      hashes,
      placed: [matrix[3], matrix[7], matrix[11]],
    };
  } finally {
    await app.dispose();
  }
}

test("Redraws between Steps leave the dancers' World Hash after every later Step unchanged, and place moved Transforms, on 1 thread and on a Task Pool of 3 Workers", {
  timeout: 60_000,
}, async () => {
  const single = await redrawnDancers({ executor: "single" }, false);
  const runs = [
    await redrawnDancers({ executor: "single" }, true),
    await redrawnDancers({ host: nodeHost(), executor: "parallel", workers: 3 }, false),
    await redrawnDancers({ host: nodeHost(), executor: "parallel", workers: 3 }, true),
  ];
  // The clips keep moving the targets, so the Steps themselves change the World.
  expect(new Set(single.hashes).size).toBe(10);
  expect(runs.map((r) => r.executor)).toEqual(["single", "parallel", "parallel"]);
  expect(runs.map((r) => r.hashes)).toEqual([single.hashes, single.hashes, single.hashes]);
  expect([single, ...runs].map((r) => r.placed)).toEqual(Array(4).fill([4, 5, 6]));
});

/** Runs the springs for 90 Steps, moving every model on Step 60. */
async function runSprings(options: Omit<AppOptions, "plugins">) {
  const springs = {
    module: new URL("./fixtures/springs.ts", import.meta.url).href,
    export: "SpringsPlugin",
  };
  const app = createApp({ plugins: [await importPlugin(springs)], ...options });
  await app.start();
  try {
    for (let i = 0; i < 90; i++) {
      if (i === 60) {
        app.world.query(query([read(SpringCollider)])).forEach(({ model }) => {
          const [x, y, z] = app.world.get(model, Transform)?.translation ?? [0, 0, 0];
          app.world.insert(model, Transform, { translation: [x, y + 0.5, z + 1] });
        });
      }
      app.step(1 / 60);
    }
    const statuses = new Set<string>();
    app.world.query(query([read(SpringChain)])).forEach((c) => void statuses.add(c.status));
    let solved = 0;
    app.world.query(query([read(SpringJoint)])).forEach(({ rest }) => {
      if (rest.some((value) => value !== 0)) solved++;
    });
    const placed = createHash("sha256");
    app.world.query(query([read(GlobalTransform)])).forEach(({ matrix }) => {
      placed.update(new Float32Array(matrix));
    });
    return {
      executor: app.registryReport().executor.kind,
      hash: worldHash(app.world).hash,
      placed: placed.digest("hex").slice(0, 16),
      statuses,
      solved,
    };
  } finally {
    await app.dispose();
  }
}

test("Spring Bone chains, simulated a Chunk per Slice, reach the same World Hash on 1 thread and on Task Pools of 1 and 3 Workers", {
  timeout: 60_000,
}, async () => {
  const single = await runSprings({ executor: "single" });
  const one = await runSprings({ host: nodeHost(), executor: "parallel", workers: 1 });
  const three = await runSprings({ host: nodeHost(), executor: "parallel", workers: 3 });
  expect([...single.statuses]).toEqual(["active"]);
  expect(single.solved).toBe(1600);
  expect([one.executor, three.executor]).toEqual(["parallel", "parallel"]);
  for (const run of [single, one, three]) {
    expect([run.hash, run.placed]).toEqual(["12174e73a0726a28", "9c500312535c3bd2"]);
  }
});

test("what `any` answers in Slices, after Commands and in an Exclusive System that changes the World is the same on 1 thread and on Task Pools of 1 and 3 Workers", {
  timeout: 60_000,
}, async () => {
  const run = async (options: Omit<AppOptions, "plugins">) => {
    const module = new URL("./fixtures/herd.ts", import.meta.url).href;
    const app = createApp({
      plugins: [await importPlugin({ module, export: "HerdPlugin" })],
      ...options,
    });
    await app.start();
    try {
      const seen: string[] = [];
      for (let i = 0; i < 14; i++) {
        app.step(1 / 60);
        const last = new Set<number>();
        app.world.query(query([read(Seen)])).forEach((s) => {
          last.add(s.last);
        });
        seen.push(`${[...last]}/${app.world.resource(Culled).last}`);
      }
      return { seen, hash: worldHash(app.world).hash };
    } finally {
      await app.dispose();
    }
  };
  const single = await run({ executor: "single" });
  // The first run sees every Chunk as changed; from then on "looked/culled" by frame.
  expect(single.seen.join(" ")).toBe("1/2 0/2 0/2 1/2 0/7 7/2 7/2 0/2 0/2 1/2 0/7 7/2 7/2 0/2");
  expect(await run({ host: nodeHost(), executor: "parallel", workers: 1 })).toEqual(single);
  expect(await run({ host: nodeHost(), executor: "parallel", workers: 3 })).toEqual(single);
});

/** Runs a fixture for `steps` Steps from what `spawn` makes; returns the World Hash after each. */
async function hashes(
  plugin: { module: string; export: string },
  options: Omit<AppOptions, "plugins">,
  steps: number,
  spawn: (app: App) => void,
) {
  const app = createApp({ plugins: [await importPlugin(plugin)], ...options });
  await app.start();
  try {
    spawn(app);
    const found: string[] = [];
    for (let i = 0; i < steps; i++) {
      app.step(1 / 60);
      found.push(worldHash(app.world).hash);
    }
    return found;
  } finally {
    await app.dispose();
  }
}

test("a sliced System on Task Pool Workers reads the Messages that earlier Systems of the same Schedule Run wrote into memory the log had not had, and goes on once it gave that back", {
  timeout: 60_000,
}, async () => {
  const flood = {
    module: new URL("./fixtures/flood.ts", import.meta.url).href,
    export: "FloodPlugin",
  };
  const spawn = (app: App) => {
    for (let i = 0; i < 3 * 256; i++) app.world.spawn([Ear]);
  };
  const single = await hashes(flood, { executor: "single" }, 14, spawn);
  expect(new Set(single).size).toBe(14);
  const on = (executor: "parallel" | ExecutorFactory, workers: number) =>
    hashes(flood, { host: nodeHost(), executor, workers }, 14, spawn);
  expect(await on("parallel", 1)).toEqual(single);
  expect(await on("parallel", 3)).toEqual(single);
  expect(await on(overlapping(), 3)).toEqual(single);
});

test("a Task Pool Worker that could not take the World's layout fails the Step and gets it again in the next", async () => {
  const host = nodeHost();
  const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
  let garble = false;
  host.spawnTaskWorker = (lifeline) => {
    const worker = spawn(lifeline);
    return {
      ...worker,
      postMessage(message) {
        const { layout } = message as { layout?: Float64Array };
        // One Page more than the Worker has.
        const garbled = garble ? layout?.slice() : undefined;
        if (garbled) garbled[1] = (garbled[1] as number) + 1;
        worker.postMessage(garbled ? { ...(message as object), layout: garbled } : message);
      },
    };
  };
  const app = createApp({ plugins: [await importPlugin(where)], host, workers: 1 });
  await app.start();
  try {
    app.world.spawn([Where, { thread: 0 }]);
    const e = app.world.spawn([Where, { thread: 0 }]);
    garble = true;
    expect(() => app.step(1 / 60)).toThrow("failed on Task Pool Worker 1");
    garble = false;
    app.step(1 / 60);
    expect(app.world.get(e, Where)?.thread).toBeGreaterThan(0);
  } finally {
    await app.dispose();
  }
});

test("a layout that a Task Pool Worker with a task out may still read stays as it is; once none is, the next layout goes in the same memory", {
  timeout: 10_000,
}, async () => {
  const host = nodeHost();
  const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
  const sent: { layout: Float64Array; copy: number[] }[] = [];
  host.spawnTaskWorker = (lifeline) => {
    const worker = spawn(lifeline);
    return {
      ...worker,
      postMessage(message) {
        const { layout } = message as { layout?: Float64Array };
        if (layout) sent.push({ layout, copy: [...layout] });
        worker.postMessage(message);
      },
    };
  };
  const module = new URL("./fixtures/flood.ts", import.meta.url).href;
  const plugins = [await importPlugin({ module, export: "SlowFloodPlugin" })];
  const app = createApp({ plugins, host, executor: "parallel", workers: 2 });
  await app.start();
  try {
    app.world.spawn([Ear]);
    app.step(1 / 60);
    // flood.slow was out throughout.
    const layouts = new Set(sent.map((s) => s.layout));
    expect(layouts.size).toBe(2);
    for (const { layout, copy } of sent) expect([...layout]).toEqual(copy);
    app.world.spawn([Ear]);
    const before = sent.length;
    app.step(1 / 60);
    expect(layouts).toContain(sent[before]?.layout);
  } finally {
    await app.dispose();
  }
});

test("the NaNs that Slices on Task Pool Workers record in Commands and Messages give the single-thread World Hash", {
  timeout: 60_000,
}, async () => {
  const nans = {
    module: new URL("./fixtures/nans.ts", import.meta.url).href,
    export: "NansPlugin",
  };
  const spawn = (app: App) => {
    for (let i = 0; i < 300; i++) app.world.spawn([Quotient, { a: 0, b: 0 }]);
  };
  const single = await hashes(nans, { executor: "single" }, 2, spawn);
  expect(
    await hashes(nans, { host: nodeHost(), executor: "parallel", workers: 2 }, 2, spawn),
  ).toEqual(single);
});

test("a task on a Task Pool Worker that records more than 4 MiB of Commands gives the single-thread World Hash", async () => {
  const heap = await importPlugin({
    module: new URL("./fixtures/heap.ts", import.meta.url).href,
    export: "HeapPlugin",
  });
  const hashes = [];
  for (const options of [{}, { host: nodeHost(), workers: 1 }]) {
    const app = createApp({ plugins: [heap], ...options });
    await app.start();
    for (let i = 0; i < 2; i++) app.step(1 / 60);
    const threads = app.profile.spans.map((s) => s.thread);
    if ("workers" in options) expect(threads).toContain(1);
    hashes.push(worldHash(app.world).hash);
    await app.dispose();
  }
  expect(hashes[1]).toBe(hashes[0]);
});

// Each Task Pool Worker imports the churn; the World Hash of some thousand Entities after every Step.
test("every change to the World's structure, between Systems, Steps and Redraws and around Steps that fail, gives the Pages the bits they have on 1 thread, under any legal order on Task Pools of 1 and 3 Workers", {
  timeout: 120_000,
}, async () => {
  const module = new URL("./fixtures/churn.ts", import.meta.url).href;
  const run = async (options: Omit<AppOptions, "plugins">) => {
    const plugins = [await importPlugin({ module, export: "ChurnPlugin" })];
    const app = createApp({ plugins, ...options });
    await app.start();
    try {
      return driveChurn(app, 1, 32);
    } finally {
      await app.dispose();
    }
  };
  const single = await run({ executor: "single" });
  for (const error of ["on a Slice", "on the App Thread", "halfway"])
    expect(single.some((line) => line.endsWith(error))).toBe(true);
  for (const [executor, workers] of [
    ["parallel", 1],
    ["parallel", 3],
    [shuffled(1), 3],
  ] as const) {
    expect(await run({ host: nodeHost(), executor, workers })).toEqual(single);
  }
});

// Two Task Pools, each Worker importing the churn.
test("two Apps on one thread, each on a Task Pool two of whose Workers get their first task late, each have the bits they have alone on 1 thread", {
  timeout: 60_000,
}, async () => {
  const module = new URL("./fixtures/churn.ts", import.meta.url).href;
  const start = async (options: Omit<AppOptions, "plugins">) => {
    const plugins = [await importPlugin({ module, export: "ChurnPlugin" })];
    const app = createApp({ plugins, ...options });
    await app.start();
    return app;
  };
  const firstTasks: string[] = [];
  /** Gives everything to the first Worker for 20 Schedule Runs, then Slices to all. */
  const late: ExecutorFactory = (ctx) => {
    const pool = ctx.taskPool();
    let runs = 0;
    return {
      kind: "test.late",
      run(schedule) {
        const s = ctx.begin(schedule);
        runs++;
        for (const r of s.systems) {
          if (r.access.pinned) r.run();
          else {
            const slices = r.start();
            if (runs > 20) pool.run(r);
            else {
              pool.submit(r, 0, slices);
              while (!pool.completed(true).includes(r));
            }
            r.finish();
          }
        }
        s.end();
      },
      start: async () => {},
      dispose() {},
    };
  };
  const hostOf = (name: string) => {
    const host = nodeHost();
    const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
    host.spawnTaskWorker = (lifeline) => {
      const worker = spawn(lifeline);
      let tasks = 0;
      return {
        ...worker,
        postMessage(message) {
          if ((message as { type: string }).type === "run" && tasks++ === 0) firstTasks.push(name);
          worker.postMessage(message);
        },
      };
    };
    return host;
  };
  const drive = (apps: App[]) => {
    const seen = apps.map((): string[] => []);
    for (let i = 0; i < 12; i++) {
      apps.forEach((app, a) => void seen[a]?.push(...driveChurn(app, 100 * a + i, 1)));
    }
    return seen;
  };
  const alone = [await start({ executor: "single" }), await start({ executor: "single" })];
  const pooled = [
    await start({ host: hostOf("a"), executor: late, workers: 3 }),
    await start({ host: hostOf("b"), executor: late, workers: 3 }),
  ];
  try {
    expect(drive(pooled)).toEqual(drive(alone));
    // After both Apps ran on one Worker each.
    expect(firstTasks).toEqual(["a", "b", "a", "a", "b", "b"]);
  } finally {
    for (const app of [...alone, ...pooled]) await app.dispose();
  }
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
  // Only faults.task goes to the Task Pool, so the Worker's one task in the first Step is its.
  const app = createApp({ plugins: [faults], host, executor: pooled, workers: 1 });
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
  // Only faults.task goes to the Task Pool.
  const app = createApp({ plugins: [faults], host, executor: pooled, workers: 1 });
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

test("giving the Task Pool a Pinned or unstarted System Run, Slices it lacks or already got, or finishing one before its tasks are all given and completed fails the Step, naming the Executor and the System", {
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
    const started =
      (how: (r: SystemRun, pool: TaskPoolRunner) => void) =>
      (r: SystemRun, pool: TaskPoolRunner) => {
        r.start();
        how(r, pool);
      };
    const gave = 'Executor "test.misuse" gave';
    expect(
      step(
        "where.pinned",
        started((r, pool) => pool.submit(r)),
      ),
    ).toThrow(
      `${gave} Pinned System "where.pinned" to the Task Pool; it runs only on the App Thread.`,
    );
    expect(
      step(
        "where.pinned",
        started((r, pool) => pool.run(r)),
      ),
    ).toThrow(
      `${gave} Pinned System "where.pinned" to the Task Pool; it runs only on the App Thread.`,
    );
    expect(step("where.record", (r, pool) => pool.submit(r))).toThrow(
      `${gave} System "where.record" to the Task Pool outside its start() and finish().`,
    );
    expect(step("where.record", (r, pool) => pool.run(r))).toThrow(
      `${gave} System "where.record" to the Task Pool outside its start() and finish().`,
    );
    expect(
      step(
        "where.record",
        started((r, pool) => {
          r.runSlices(0, 1);
          pool.submit(r, 1, 6);
        }),
      ),
    ).toThrow(
      `${gave} System "where.record" to the Task Pool after it ran 1 of its Slices on the App Thread; its Slices run all on the App Thread or all on the Task Pool.`,
    );
    expect(
      step(
        "where.record",
        started((r, pool) => {
          pool.submit(r, 0, 1);
          r.runSlices(1, 6);
        }),
      ),
    ).toThrow(
      'Executor "test.misuse" ran Slices [1, 6) of System "where.record" on the App Thread after giving it to the Task Pool; its Slices run all on the App Thread or all on the Task Pool.',
    );
    expect(
      step(
        "where.record",
        started((r, pool) => pool.submit(r, 4, 7)),
      ),
    ).toThrow(
      `${gave} Slices [4, 7) of System "where.record" to the Task Pool; it has Slices [0, 6).`,
    );
    expect(
      step(
        "where.record",
        started((r, pool) => pool.submit(r, 3, 2)),
      ),
    ).toThrow(
      `${gave} Slices [3, 2) of System "where.record" to the Task Pool; it has Slices [0, 6).`,
    );
    expect(
      step(
        "where.record",
        started((r, pool) => {
          pool.submit(r, 0, 3);
          pool.submit(r, 2, 6);
        }),
      ),
    ).toThrow(
      `${gave} Slices [2, 6) of System "where.record" to the Task Pool, overlapping Slices [0, 3) it gave before.`,
    );
    expect(
      step(
        "where.whole",
        started((r, pool) => {
          pool.submit(r);
          pool.submit(r);
        }),
      ),
    ).toThrow(
      `${gave} System "where.whole", which is not sliced, to the Task Pool other than once and whole.`,
    );
    expect(
      step(
        "where.whole",
        started((r, pool) => pool.submit(r, 0, 1)),
      ),
    ).toThrow(
      `${gave} System "where.whole", which is not sliced, to the Task Pool other than once and whole.`,
    );
    expect(
      step(
        "where.record",
        started((r, pool) => {
          pool.submit(r, 0, 2);
          pool.submit(r, 4, 6);
          while (pool.completed(true).length > 0);
          r.finish();
        }),
      ),
    ).toThrow(
      'Executor "test.misuse" finished System "where.record" after giving 4 of its 6 Slices to the Task Pool.',
    );
    expect(
      step(
        "where.record",
        started((r, pool) => {
          pool.submit(r);
          r.finish();
        }),
      ),
    ).toThrow(
      'Executor "test.misuse" finished System "where.record" before completed() handed it back from the Task Pool.',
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

/**
 * A third-party Executor written from scratch that overlaps System Runs: whenever a System Run's
 * conflicting predecessors finished, a Pinned one runs here and any other goes to the Task Pool,
 * a sliced one cut into two tasks per Worker given back to front, so later Slices tend to finish
 * first. `submitted` lists what it gave the Task Pool.
 */
const overlapping =
  (submitted: string[] = []): ExecutorFactory =>
  (ctx) => {
    const pool = ctx.taskPool();
    return {
      kind: "test.overlap",
      run(schedule) {
        const s = ctx.begin(schedule);
        const started = new Set<SystemRun>();
        const finished = new Set<SystemRun>();
        while (finished.size < s.systems.length) {
          let startedAny = false;
          for (const r of s.systems) {
            if (started.has(r) || !r.after.every((i) => finished.has(s.systems[i] as SystemRun)))
              continue;
            started.add(r);
            startedAny = true;
            const slices = r.start();
            if (r.access.pinned) {
              r.runSlices(0, slices);
              r.finish();
              finished.add(r);
              continue;
            }
            submitted.push(r.id);
            if (!r.sliced) pool.submit(r);
            const tasks = 2 * pool.workers;
            for (let k = tasks - 1; r.sliced && k >= 0; k--) {
              pool.submit(
                r,
                Math.floor((k * slices) / tasks),
                Math.floor(((k + 1) * slices) / tasks),
              );
            }
          }
          if (startedAny) continue;
          for (const r of pool.completed(true)) {
            r.finish();
            finished.add(r);
          }
        }
        s.end();
      },
      start: async () => {},
      dispose() {},
    };
  };

test("a third-party Executor submitting two non-conflicting System Runs to the Task Pool runs them at the same time on two Workers", {
  timeout: 30_000,
}, async () => {
  const meet = await importPlugin({
    module: new URL("./fixtures/meet.ts", import.meta.url).href,
    export: "MeetPlugin",
  });
  const app = createApp({
    plugins: [meet, addressedInspectionPlugin],
    host: nodeHost(),
    executor: overlapping(),
    workers: 2,
  });
  await app.start();
  try {
    app.world.spawn([Meet, { arrived: 0 }]);
    app.step(1 / 60);
    const [a, b] = [app.world.resource(MetA), app.world.resource(MetB)];
    expect([a.met, b.met, a.thread === b.thread, a.thread === 0, b.thread === 0]).toEqual([
      1,
      1,
      false,
      false,
      false,
    ]);
    const client = createInspectionClient(serveInspection(app));
    const { spans } = await client.call("perf.profile");
    const workers = spans.filter((s) => s.system === "meet.a" || s.system === "meet.b");
    expect(workers).toHaveLength(2);
    const [left, right] = workers as [(typeof workers)[number], (typeof workers)[number]];
    expect([left.thread, right.thread].sort()).toEqual([1, 2]);
    expect(left.startMs).toBeLessThan(right.endMs);
    expect(right.startMs).toBeLessThan(left.endMs);
  } finally {
    await app.dispose();
  }
});

// Three Task Pools, each Worker importing the swarm.
test("a third-party Executor overlapping System Runs on the Task Pool, unsliced ones writing POD Resources and Commands included, reaches the Single-Thread Executor's World Hash on 1 and 3 Workers", {
  timeout: 60_000,
}, async () => {
  const single = await runSwarm({ executor: "single" });
  const submitted: string[] = [];
  const one = await runSwarm({ host: nodeHost(), executor: overlapping(submitted), workers: 1 });
  const three = await runSwarm({ host: nodeHost(), executor: overlapping(), workers: 3 });
  // Unsliced and unpinned: it draws from the Rng Resource and spawns the swarm through Commands.
  expect(submitted).toContain("swarm.seed");
  expect([one.executor, three.executor]).toEqual(["test.overlap", "test.overlap"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);

  const app = await whereApp({ executor: overlapping(), workers: 1 });
  try {
    const chunks = app.world.archetypes.find((a) => a.has(Where))?.chunks ?? [];
    const lastSlice = chunks.at(-1)?.entities[0];
    app.step(1 / 60);
    expect(app.world.resource(Whole).thread === 0).toBe(false);
    // The later Slices finished first, yet their Commands replay in Slice order.
    expect([chunks.length, app.world.get(0, Last)?.by]).toEqual([6, lastSlice]);
  } finally {
    await app.dispose();
  }
});

test("a Task Pool Worker whose thread exits during one of two tasks out fails the Step, naming the System and the Worker, only once the other task ended", {
  timeout: 10_000,
}, async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "SlowFaultsPlugin",
  });
  const app = createApp({
    plugins: [faults],
    host: nodeHost(),
    executor: overlapping(),
    workers: 2,
  });
  await app.start();
  try {
    app.world.spawn([TaskFault, { kind: FaultKind.exit }]);
    app.world.spawn([SlowFault]);
    // faults.app is Pinned; in linear order faults.task takes Worker 1 and faults.slow Worker 2.
    expect(() => app.step(1 / 60)).toThrow(
      'System "faults.task" failed: Task Pool Worker 1 died: its thread exited with code 1',
    );
    // faults.slow ends half a second after the exit.
    expect(app.world.resource(Slowed).count).toBe(1);
  } finally {
    await app.dispose();
  }
});

test("a Step waits for tasks already submitted when an Executor returns without ending its Schedule Run", async () => {
  const faults = await importPlugin({
    module: new URL("./fixtures/faults.ts", import.meta.url).href,
    export: "SlowFaultsPlugin",
  });
  const app = createApp({
    plugins: [faults],
    host: nodeHost(),
    workers: 1,
    executor(ctx) {
      const single = ctx.single();
      const pool = ctx.taskPool();
      return {
        ...single,
        kind: "test.earlyReturn",
        run(schedule) {
          if (schedule !== Update) return single.run(schedule);
          const run = ctx.begin(schedule).systems.find((r) => r.id === "faults.slow") as SystemRun;
          run.start();
          pool.submit(run);
        },
      };
    },
  });
  await app.start();
  try {
    app.world.spawn([SlowFault]);
    expect(() => app.step(0)).toThrow(/must begin and end exactly one/);
    expect(app.world.resource(Slowed).count).toBe(1);
  } finally {
    await app.dispose();
  }
});

test("a Task Pool Worker gets a message with its first task only, then letters, as the layout stays in the same memory", {
  timeout: 10_000,
}, async () => {
  const host = nodeHost();
  const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
  const sent = { messages: 0, layouts: 0 };
  let mail: Int32Array = new Int32Array(1);
  const tasks = () => Atomics.load(mail, 0);
  host.spawnTaskWorker = (lifeline) => {
    const worker = spawn(lifeline);
    return {
      ...worker,
      postMessage(message) {
        const m = message as { type: string; layout?: unknown };
        if (m.type === "init")
          mail = new Int32Array((message as { mail: SharedArrayBuffer }).mail, 0, 2);
        if (m.type === "run") sent.messages++;
        if (m.type === "run" && m.layout) sent.layouts++;
        worker.postMessage(message);
      },
    };
  };
  const app = createApp({
    plugins: [await importPlugin(where)],
    host,
    workers: 1,
    // Each Slice of where.record is a task of its own.
    executor: (ctx) => {
      const pool = ctx.taskPool();
      return {
        kind: "test.slicewise",
        run(schedule) {
          const s = ctx.begin(schedule);
          for (const r of s.systems) {
            if (r.id !== "where.record") {
              r.run();
              continue;
            }
            const slices = r.start();
            for (let i = 0; i < slices; i++) pool.submit(r, i, i + 1);
            while (pool.completed(true).length === 0);
            r.finish();
          }
          s.end();
        },
        start: async () => {},
        dispose() {},
      };
    },
  });
  await app.start();
  try {
    for (let i = 0; i < 6 * 256; i++) app.world.spawn([Where, { thread: 0 }]);
    app.step(1 / 60);
    app.step(1 / 60);
    // A task a Chunk: 6, then 7 once where.last moved Entity 0 to an Archetype of its own.
    expect(tasks()).toBe(13);
    app.step(1 / 60);
    app.world.insert(0 as Entity, Where, { thread: 0 });
    app.step(1 / 60);
    expect(tasks()).toBe(27);
    app.world.despawn(0 as Entity);
    app.step(1 / 60);
    expect(sent).toEqual({ messages: 1, layouts: 1 });
  } finally {
    await app.dispose();
  }
});

/**
 * A third-party Executor that, seeded, starts a random System Run among those whose conflicting
 * predecessors finished, or waits for the Task Pool. A Pinned one runs here; an unsliced one runs
 * here or goes to the Task Pool at random; a sliced one goes to the Task Pool in random pieces given
 * in random order.
 */
const shuffled =
  (seed: number): ExecutorFactory =>
  (ctx) => {
    const pool = ctx.taskPool();
    let state = seed;
    // mulberry32
    const random = () => {
      state = (state + 0x6d2b79f5) | 0;
      let t = Math.imul(state ^ (state >>> 15), 1 | state);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
    };
    const pick = <T>(from: readonly T[]): T => from[Math.floor(random() * from.length)] as T;
    return {
      kind: "test.shuffled",
      run(schedule) {
        const s = ctx.begin(schedule);
        const started = new Set<SystemRun>();
        const finished = new Set<SystemRun>();
        let out = 0;
        while (finished.size < s.systems.length) {
          const ready = s.systems.filter(
            (r) => !started.has(r) && r.after.every((i) => finished.has(s.systems[i] as SystemRun)),
          );
          if (ready.length === 0 || (out > 0 && random() < 0.5)) {
            for (const r of pool.completed(true)) {
              r.finish();
              finished.add(r);
              out--;
            }
            continue;
          }
          const r = pick(ready);
          started.add(r);
          const slices = r.start();
          if (r.access.pinned || (!r.sliced && random() < 0.5)) {
            r.runSlices(0, slices);
            r.finish();
            finished.add(r);
            continue;
          }
          out++;
          if (!r.sliced) pool.submit(r);
          const cuts = [0, slices];
          for (let k = 0; k < 3; k++) cuts.push(Math.floor(random() * (slices + 1)));
          cuts.sort((a, b) => a - b);
          const pieces = cuts.slice(1).map((to, k) => [cuts[k] as number, to] as const);
          while (r.sliced && pieces.length > 0) {
            const [from, to] = pieces.splice(Math.floor(random() * pieces.length), 1)[0] as [
              number,
              number,
            ];
            pool.submit(r, from, to);
          }
        }
        s.end();
      },
      start: async () => {},
      dispose() {},
    };
  };

const chatter = {
  module: new URL("./fixtures/chatter.ts", import.meta.url).href,
  export: "ChatterPlugin",
};

const voices = Array.from({ length: 6 * 256 }, (_, i) => i);

/** Among the data each `second` record of the chatter holds. */
const said = ["#NaN", "##", -0, "#-0"];

/** Steps an App of the chatter, its sliced System over a Chunk for each 256 `voices`, and reads back the log. */
async function chatterLog(options: Omit<AppOptions, "plugins">, spawn = voices) {
  const app = createApp({ plugins: [await importPlugin(chatter)], ...options });
  await app.start();
  try {
    for (const n of spawn) app.world.spawn([Voice, { n }]);
    let error: Optional<string>;
    try {
      for (let i = 0; i < 4; i++) app.step(1 / 60);
    } catch (e) {
      error = (e as Error).message;
    }
    const printed = app.world
      .resource(ScreenMessages)
      ?.read()
      .map((m) => m.text);
    return { records: app.log.read().records, printed, error };
  } finally {
    await app.dispose();
  }
}

// Three Task Pools, each Worker importing the chatter.
test("records and screen prints of non-conflicting Systems, sliced ones on Task Pool Workers included, read back in the Single-Thread Executor's order under a random legal order, with their System as source and their frame", {
  timeout: 30_000,
}, async () => {
  const single = await chatterLog({ executor: "single" });
  const sliced = (frame: number) =>
    [0, 1, 2, 3, 4, 5].map((k) => ({
      frame,
      level: "debug",
      source: "chatter.voices",
      msg: "voices",
      data: { first: 256 * k, count: 256 },
    }));
  const say = (frame: number, id: string) => [
    { frame, level: "info", source: id, msg: `${id} first` },
    { frame, level: "warn", source: id, msg: `${id} second`, data: { "#": id, said } },
  ];
  expect(single.records).toEqual(
    [0, 1, 2, 3].flatMap((f) => [...say(f, "chatter.a"), ...sliced(f), ...say(f, "chatter.b")]),
  );
  expect(single.printed).toEqual([0, 1, 2, 3, 4, 5].map((k) => `${256 * k} of 256`));
  for (const [seed, workers] of [
    [1, 1],
    [2, 3],
    [3, 3],
  ] as const) {
    const shuffledLog = await chatterLog({ host: nodeHost(), executor: shuffled(seed), workers });
    expect(shuffledLog.records).toEqual(single.records);
    expect(shuffledLog.printed).toEqual(single.printed);
  }
});

test("when a sliced System throws on a Task Pool Worker, the records its Slices and the other Systems wrote in that Schedule Run still reach the log, by position, Slice and record", {
  timeout: 30_000,
}, async () => {
  // The first Slice sleeps; a seventh Chunk of its own holds the Entity that makes it throw.
  const spawn = [SLOW, ...voices.slice(1), FAIL];
  const single = await chatterLog({ executor: "single" }, spawn);
  const failing = { frame: 0, level: "error", source: "chatter.voices", msg: "failing" };
  expect([single.error, single.records.length, single.records.at(-1)]).toEqual([
    `voice ${FAIL} failed`,
    2 + 6 + 1,
    failing,
  ]);
  // test.pooled runs chatter.b first, then chatter.voices as two tasks out at once, Slices [0, 3)
  // and [3, 7): the second throws in its last Slice while the first, asleep, ends only after
  // that. chatter.a never runs.
  const onPool = await chatterLog({ host: nodeHost(), executor: pooled, workers: 2 }, spawn);
  expect(onPool.error).toMatch(
    new RegExp(`^System "chatter.voices" failed on Task Pool Worker \\d: voice ${FAIL} failed$`),
  );
  expect(onPool.records).toEqual([
    ...single.records.filter((r) => r.source === "chatter.voices"),
    { frame: 0, level: "info", source: "chatter.b", msg: "chatter.b first" },
    {
      frame: 0,
      level: "warn",
      source: "chatter.b",
      msg: "chatter.b second",
      data: { "#": "chatter.b", said },
    },
  ]);
});

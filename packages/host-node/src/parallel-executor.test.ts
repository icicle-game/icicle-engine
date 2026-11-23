import {
  type App,
  type AppOptions,
  addressedInspectionPlugin,
  createApp,
  createInspectionClient,
  type ExecutorFactory,
  First,
  importPlugin,
  query,
  read,
  SceneId,
  type SystemRun,
  serveInspection,
  Update,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { FAN_ENTITIES, Watched } from "./fixtures/fan.ts";
import { Named, Where } from "./fixtures/where.ts";
import { nodeHost } from "./node-host.ts";

const fan = { module: new URL("./fixtures/fan.ts", import.meta.url).href, export: "FanPlugin" };

async function fanApp(options: Omit<AppOptions, "plugins">) {
  const app = createApp({
    plugins: [await importPlugin(fan), addressedInspectionPlugin],
    ...options,
  });
  await app.start();
  return app;
}

test("the built-in parallel Executor runs the fan's non-conflicting System Runs at the same time on 3 Workers", {
  timeout: 30_000,
}, async () => {
  const app = await fanApp({ host: nodeHost(), executor: "parallel", workers: 3 });
  try {
    const client = createInspectionClient(serveInspection(app));
    // Timings depend on the machine's load: the last of up to 50 Steps, stopping at one that shows it.
    let seen = { concurrency: 0, overlapping: false };
    for (let i = 0; i < 50 && !(seen.concurrency > 1 && seen.overlapping); i++) {
      app.step(1 / 60);
      const { timings } = await client.call("perf.read");
      const { spans } = await client.call("perf.profile");
      const update = spans.filter((s) => s.schedule === Update);
      seen = {
        concurrency: timings.concurrency?.[Update] ?? 0,
        overlapping: update.some((a) =>
          update.some((b) => a.system !== b.system && a.startMs < b.endMs && b.startMs < a.endMs),
        ),
      };
    }
    expect(seen.concurrency).toBeGreaterThan(1);
    expect(seen.overlapping).toBe(true);
  } finally {
    await app.dispose();
  }
});

/** Steps the fan; `jump` may move the World tick between Steps. Returns the World Hash and how many times `fan.watch` saw a Seed changed. */
async function runFan(options: Omit<AppOptions, "plugins">, jump?: (app: App) => void) {
  const app = await fanApp(options);
  try {
    for (let i = 0; i < 3; i++) app.step(1 / 60);
    jump?.(app);
    for (let i = 0; i < 3; i++) app.step(0);
    let watched = 0;
    app.world.query(query([read(Watched)])).forEach((w) => {
      watched += w.n;
    });
    return {
      executor: app.registryReport().executor.kind,
      hash: worldHash(app.world).hash,
      watched,
    };
  } finally {
    await app.dispose();
  }
}

test("the fan reaches the same World Hash on 1 thread and under the built-in parallel Executor on 1 and 3 Workers", {
  timeout: 30_000,
}, async () => {
  const single = await runFan({ executor: "single" });
  const one = await runFan({ host: nodeHost(), executor: "parallel", workers: 1 });
  const three = await runFan({ host: nodeHost(), executor: "parallel", workers: 3 });
  // fan.watch saw every Seed changed in its first run only.
  expect(single.watched).toBe(FAN_ENTITIES);
  expect([one.executor, three.executor]).toEqual(["parallel", "parallel"]);
  expect([one.hash, three.hash]).toEqual([single.hash, single.hash]);
});

test("old change ticks are clamped before a Schedule Run whose ticks reach the clamping boundary, so System Runs running at once see the same changes as on 1 thread", {
  timeout: 30_000,
}, async () => {
  // The Pinned fan.spin, last in Update, runs at the boundary 2^31; step(0) runs First, then Update.
  const jump = (app: App) => {
    const systems = (id: string) =>
      app.scheduleReport().schedules.find((s) => s.id === id)?.systems ?? [];
    const spin = systems(Update).findIndex((s) => s.id === "fan.spin");
    app.world.tick = 2 ** 31 - (systems(First).length + 1) - (spin + 1);
  };
  const single = await runFan({ executor: "single" }, jump);
  const three = await runFan({ host: nodeHost(), executor: "parallel", workers: 3 }, jump);
  // Seeds written at tick 0 stay unchanged for fan.watch, whose previous run is 2^31 ticks back.
  expect(single.watched).toBe(FAN_ENTITIES);
  expect(three.watched).toBe(FAN_ENTITIES);
  expect(three.hash).toBe(single.hash);
});

/**
 * A third-party Executor that, from `seed`, picks at random among the legal moves: start any System
 * Run whose conflicting predecessors finished, running it here or giving an unpinned one to the Task
 * Pool in Slice ranges of random size and order, or wait for the Task Pool.
 */
const randomly =
  (seed: number): ExecutorFactory =>
  (ctx) => {
    const pool = ctx.taskPool();
    let state = seed;
    // mulberry32
    const below = (n: number) => {
      state = (state + 0x6d2b79f5) | 0;
      let t = Math.imul(state ^ (state >>> 15), 1 | state);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return Math.floor((((t ^ (t >>> 14)) >>> 0) / 2 ** 32) * n);
    };
    return {
      kind: "test.random",
      run(schedule) {
        const s = ctx.begin(schedule);
        const started = new Set<SystemRun>();
        const finished = new Set<SystemRun>();
        let out = 0;
        while (finished.size < s.systems.length) {
          const startable = s.systems.filter(
            (r) => !started.has(r) && r.after.every((i) => finished.has(s.systems[i] as SystemRun)),
          );
          const pick = below(startable.length + (out > 0 ? 1 : 0));
          const r = startable[pick];
          if (!r) {
            for (const done of pool.completed(true)) {
              done.finish();
              finished.add(done);
              out--;
            }
            continue;
          }
          started.add(r);
          const slices = r.start();
          if (r.access.pinned || below(2) === 0) {
            r.runSlices(0, slices);
            r.finish();
            finished.add(r);
            continue;
          }
          out++;
          if (!r.sliced) pool.submit(r);
          const cuts = [0, slices];
          for (let k = below(4); r.sliced && k > 0; k--) cuts.push(below(slices + 1));
          cuts.sort((a, b) => a - b);
          const ranges = cuts.slice(1).map((to, i) => [cuts[i] as number, to] as const);
          while (r.sliced && ranges.length > 0) {
            const [from, to] = ranges.splice(below(ranges.length), 1)[0] as readonly [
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

const swarm = {
  module: new URL("./fixtures/swarm.ts", import.meta.url).href,
  export: "SwarmPlugin",
};

test("a third-party Executor picking legal orders and threads at random reaches the Single-Thread Executor's World Hash for 20 seeds", {
  timeout: 120_000,
}, async () => {
  const hash = async (options: Omit<AppOptions, "plugins">) => {
    const app = createApp({ plugins: [await importPlugin(swarm)], ...options });
    await app.start();
    try {
      for (let i = 0; i < 20; i++) app.step(1 / 60);
      return worldHash(app.world).hash;
    } finally {
      await app.dispose();
    }
  };
  const single = await hash({ executor: "single" });
  const seeds: string[] = [];
  for (let seed = 1; seed <= 20; seed++) {
    seeds.push(await hash({ host: nodeHost(), executor: randomly(seed), workers: 2 }));
  }
  expect(seeds).toEqual(Array(20).fill(single));
});

test("an unsliced System on a Task Pool Worker spawns an Entity with a SceneId, an Object Component that has a Serializer, through Commands", {
  timeout: 10_000,
}, async () => {
  const where = {
    module: new URL("./fixtures/where.ts", import.meta.url).href,
    export: "WherePlugin",
  };
  const app = createApp({ plugins: [await importPlugin(where)], host: nodeHost(), workers: 1 });
  await app.start();
  try {
    app.step(1 / 60);
    const [e] = app.world.archetypes.find((a) => a.has(SceneId))?.chunks[0]?.entities ?? [];
    expect([
      app.world.resource(Named).thread === 0,
      e !== undefined && app.world.get(e, SceneId),
    ]).toEqual([false, "named"]);
  } finally {
    await app.dispose();
  }
});

test("a Task Pool Worker runs the next task given to it while the App Thread is busy elsewhere", {
  timeout: 10_000,
}, async () => {
  const where = {
    module: new URL("./fixtures/where.ts", import.meta.url).href,
    export: "WherePlugin",
  };
  let handedBack: string[] = [];
  const app = createApp({
    plugins: [await importPlugin(where)],
    host: nodeHost(),
    workers: 1,
    // where.record's Slices as two tasks, then 200 ms busy here before looking at the Task Pool.
    executor: (ctx) => {
      const pool = ctx.taskPool();
      return {
        kind: "test.busy",
        run(schedule) {
          const s = ctx.begin(schedule);
          for (const r of s.systems) {
            if (r.id !== "where.record") {
              r.run();
              continue;
            }
            const slices = r.start();
            pool.submit(r, 0, 1);
            pool.submit(r, 1, slices);
            for (const until = performance.now() + 200; performance.now() < until; );
            handedBack = pool.completed(false).map((done) => done.id);
            while (handedBack.length === 0 && pool.completed(true).length === 0);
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
    expect(handedBack).toEqual(["where.record"]);
  } finally {
    await app.dispose();
  }
});

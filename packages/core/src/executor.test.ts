import type { Optional } from "@icicle-engine/types";
import { expect, test } from "vitest";
import { type AppOptions, createApp } from "./app.ts";
import { ComponentKind, defineComponent, type Entity, f32 } from "./component.ts";
import type { ExecutorContext, ExecutorFactory, ScheduleRun, SystemRun } from "./executor.ts";
import { defineMessage, MessageKind } from "./message.ts";
import { definePlugin, type Host, importPlugin } from "./plugin.ts";
import { parallelQuery, query, read, write } from "./query.ts";
import type { AppBuildError } from "./registry.ts";
import { defineResource, ResourceKind } from "./resource.ts";
import { worldHash } from "./scene.ts";
import { FixedUpdate, PostUpdate, Startup, Update } from "./schedule.ts";
import {
  commands,
  defineSystem,
  type Params,
  readMessages,
  res,
  resMut,
  type System,
  world,
  writeMessages,
} from "./system.ts";
import { Time } from "./time.ts";
import { TransformPlugin } from "./transform.ts";

const Position = defineComponent("game.Position", { x: f32 });

function appWith(systems: readonly System[]) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Position).addSystems(Update, systems);
    },
  });
  return createApp({ plugins: [game] });
}

test("a sliced System runs once per Chunk of its sliced Query, each run seeing only that Chunk", async () => {
  const runs: number[] = [];
  const move = defineSystem({
    id: "game.move",
    params: { q: parallelQuery([write(Position)]) },
    run: ({ q }) => {
      let rows = 0;
      q.forEach((p) => {
        p.x += 1;
        rows++;
      });
      runs.push(rows);
    },
  });
  const app = appWith([move]);
  await app.start();
  for (let i = 0; i < 600; i++) app.world.spawn([Position, { x: i }]);
  app.step(0);
  expect(runs).toEqual([256, 256, 88]);
  expect(app.world.get(599, Position)).toEqual({ x: 600 });
});

test("each slice records into its own Commands, replayed in slice order", async () => {
  const spawner = defineSystem({
    id: "game.spawner",
    params: { q: parallelQuery([write(Position)]), cmd: commands() },
    run: ({ q, cmd }) => {
      for (const chunk of q.chunks()) {
        const first = chunk.entities[0] as number;
        const temp = cmd.spawn([Position, { x: -1 - first }]);
        cmd.insert(temp, Position, { x: 1000 + first + temp });
      }
    },
  });
  const app = appWith([spawner]);
  await app.start();
  for (let i = 0; i < 300; i++) app.world.spawn([Position, { x: i }]);
  app.step(0);
  // Temporary Entities count from -1 in every slice.
  expect([300, 301].map((e) => app.world.get(e, Position))).toEqual([{ x: 999 }, { x: 1255 }]);
});

const threaded: Host = {
  sharedMemory: true,
  threads: true,
  canBlock: true,
  coreBudget: 4,
  // A Worker that never answers: these Apps are never started.
  spawnTaskWorker: () => ({ postMessage() {}, onMessage() {}, terminate() {} }),
};
const transformAddress = {
  module: new URL("./transform.ts", import.meta.url).href,
  export: "TransformPlugin",
};

test("importPlugin imports a Plugin by module and export, keeping the address for Task Pool Workers", async () => {
  const addressed = await importPlugin({ ...transformAddress, config: {} });
  expect(addressed).toEqual({ ...transformAddress, config: {}, plugin: TransformPlugin });
  await expect(importPlugin({ ...transformAddress, export: "Transform" })).rejects.toThrow(
    `Module "${transformAddress.module}" has no Plugin export "Transform".`,
  );
});

test("auto picks the Parallel Executor only with shared memory, blocking, threads and addressed roots", async () => {
  const root = await importPlugin(transformAddress);
  const executor = (
    options: Omit<AppOptions, "plugins">,
    plugins: AppOptions["plugins"] = [root],
  ) => createApp({ plugins, ...options }).registryReport().executor;
  expect(executor({})).toEqual({
    kind: "single",
    reason: "The Host cannot share memory between threads.",
  });
  expect(executor({ host: { ...threaded, canBlock: false } })).toEqual({
    kind: "single",
    reason: "The App Thread cannot block to wait for the Task Pool.",
  });
  const { spawnTaskWorker, ...unspawning } = threaded;
  expect(executor({ host: unspawning })).toEqual({
    kind: "single",
    reason: "The Host cannot start Task Pool Workers.",
  });
  expect(executor({ host: threaded }, [TransformPlugin])).toEqual({
    kind: "single",
    reason:
      'Root Plugin "icicle.transform" is not given by address, so Task Pool Workers cannot rebuild the App.',
  });
  expect(executor({ host: threaded, executor: "single" })).toEqual({
    kind: "single",
    reason: "The App options ask for it.",
  });
  const parallel = createApp({ plugins: [root], host: threaded });
  expect(parallel.registryReport().executor).toEqual({
    kind: "parallel",
    reason: "The Host can share memory and start threads, and every root Plugin is addressed.",
    workers: 2,
  });
  await parallel.dispose();
});

/** A third-party Executor that runs on the reference one, taking the App's Task Pool while it is made when `pooled`. */
const thirdParty =
  (pooled: boolean): ExecutorFactory =>
  (ctx) => {
    if (pooled) ctx.taskPool();
    return { ...ctx.single(), kind: "game.third" };
  };

test("the Registry Report gives the Task Pool's Workers for the Parallel Executor and for a third-party Executor that takes the Task Pool, and none otherwise", async () => {
  const root = await importPlugin(transformAddress);
  const executor = (options: Omit<AppOptions, "plugins">) => {
    const app = createApp({ plugins: [root], host: threaded, ...options });
    void app.dispose();
    return [app.registryReport().executor, app.threads];
  };
  expect(executor({ executor: "parallel", workers: 3 })).toEqual([
    { kind: "parallel", reason: expect.any(String), workers: 3 },
    3,
  ]);
  expect(executor({ executor: thirdParty(true), workers: 3 })).toEqual([
    { kind: "game.third", reason: "The App options give it.", workers: 3 },
    3,
  ]);
  expect(executor({ executor: thirdParty(false), workers: 3 })).toEqual([
    { kind: "game.third", reason: "The App options give it." },
    1,
  ]);
  expect(executor({ executor: "single", workers: 3 })).toEqual([
    { kind: "single", reason: "The App options ask for it." },
    1,
  ]);
});

const buildIssues = (options: AppOptions) => {
  try {
    createApp(options);
  } catch (e) {
    return (e as AppBuildError).issues;
  }
};

test("asking for the Parallel Executor with an in-memory root Plugin, or on a Host without threads, fails the build clearly", async () => {
  const root = await importPlugin(transformAddress);
  expect(buildIssues({ plugins: [root], executor: "parallel" })).toEqual([
    {
      code: "executor/unsupported-host",
      kind: "executor",
      id: "parallel",
      plugins: [],
      message: "The Host cannot share memory between threads.",
      hint: "Use the Single-Thread Executor on this Host.",
    },
  ]);
  const issues = buildIssues({ plugins: [TransformPlugin], host: threaded, executor: "parallel" });
  expect(issues).toEqual([
    {
      code: "executor/not-rebuildable",
      kind: "executor",
      id: "parallel",
      plugins: ["icicle.transform"],
      message:
        'Root Plugin "icicle.transform" is not given by address, so Task Pool Workers cannot rebuild the App.',
      hint: "Give each root Plugin as await importPlugin({ module, export, config }), or use the Single-Thread Executor.",
    },
  ]);
});

test("a third-party Executor taking the Task Pool on a Host without threads, or with an in-memory root Plugin, fails the build clearly", async () => {
  const root = await importPlugin(transformAddress);
  expect(buildIssues({ plugins: [root], executor: thirdParty(true) })).toEqual([
    {
      code: "executor/unsupported-host",
      kind: "executor",
      id: "taskPool",
      plugins: [],
      message: "The Host cannot share memory between threads.",
      hint: "Use the Single-Thread Executor on this Host.",
    },
  ]);
  expect(
    buildIssues({ plugins: [TransformPlugin], host: threaded, executor: thirdParty(true) }),
  ).toEqual([
    {
      code: "executor/not-rebuildable",
      kind: "executor",
      id: "taskPool",
      plugins: ["icicle.transform"],
      message:
        'Root Plugin "icicle.transform" is not given by address, so Task Pool Workers cannot rebuild the App.',
      hint: "Give each root Plugin as await importPlugin({ module, export, config }), or use the Single-Thread Executor.",
    },
  ]);
});

test("a third-party Executor that first takes the Task Pool after the App is built gets an error saying when to take it", async () => {
  const app = createApp({
    plugins: [TransformPlugin],
    executor: (ctx) => ({
      ...ctx.single(),
      kind: "game.late",
      start: async () => void ctx.taskPool(),
    }),
  });
  await expect(app.start()).rejects.toThrow(
    'Executor "game.late" took the App\'s Task Pool after the App was built; take it while the Executor factory runs.',
  );
});

test("a sliced System that names no Query, writes a Resource or takes the World fails the build", () => {
  const Score = defineResource("game.Score", { value: f32 });
  const sliced = (id: string, params: Params, parallel: string): System => ({
    ...defineSystem({ id, params, run: () => {} }),
    parallel,
  });
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Position).add(ResourceKind, Score);
      app.addSystems(Update, [
        sliced("game.unknown", { q: query([write(Position)]) }, "p"),
        sliced("game.notQuery", { cmd: commands() }, "cmd"),
        sliced("game.score", { q: query([write(Position)]), s: resMut(Score) }, "q"),
        sliced("game.world", { q: query([write(Position)]), w: world() }, "q"),
        sliced("game.reads", { q: query([write(Position)]), s: res(Score) }, "q"),
      ]);
    },
  });
  expect(buildIssues({ plugins: [game] })?.map((i) => [i.code, i.id, i.message])).toEqual([
    [
      "system/parallel",
      "game.unknown",
      `System "game.unknown" is sliced by "p", which is not one of its Query parameters.`,
    ],
    [
      "system/parallel",
      "game.notQuery",
      `System "game.notQuery" is sliced by "cmd", which is not one of its Query parameters.`,
    ],
    [
      "system/parallel",
      "game.score",
      `Sliced System "game.score" writes Resource "game.Score"; slices may run at once, so it may write only through its Queries, Commands and Messages.`,
    ],
    [
      "system/parallel",
      "game.world",
      `Sliced System "game.world" takes the World; slices may run at once, so it may write only through its Queries, Commands and Messages.`,
    ],
  ]);
});

test("a third-party Executor given in the App options reaches the Single-Thread Executor's World Hash and shows in the Registry Report", async () => {
  const move = defineSystem({
    id: "game.move",
    params: { q: parallelQuery([write(Position)]), cmd: commands() },
    run: ({ q, cmd }) => {
      q.forEach((p) => {
        p.x += 1;
      });
      for (const chunk of q.chunks()) cmd.spawn([Position, { x: -(chunk.entities[0] as number) }]);
    },
  });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(ComponentKind, Position).addSystems(Update, [move]),
  });
  const ran: string[] = [];
  /** Runs every Schedule on the reference Executor, recording which ran. */
  const recording: AppOptions["executor"] = ({ single }) => {
    const reference = single();
    return {
      ...reference,
      kind: "game.recording",
      run(schedule) {
        ran.push(schedule);
        reference.run(schedule);
      },
    };
  };
  const after3Steps = async (executor: AppOptions["executor"]) => {
    const app = createApp({ plugins: [game], ...(executor && { executor }) });
    await app.start();
    for (let i = 0; i < 300; i++) app.world.spawn([Position, { x: i }]);
    for (let i = 0; i < 3; i++) app.step(1 / 60);
    return { executor: app.registryReport().executor, hash: worldHash(app.world).hash };
  };
  const { hash } = await after3Steps("single");
  expect(await after3Steps(recording)).toEqual({
    executor: { kind: "game.recording", reason: "The App options give it." },
    hash,
  });
  expect(ran.filter((s) => s === Update)).toHaveLength(3);
});

const Velocity = defineComponent("game.Velocity", { v: f32 });
const Spin = defineComponent("game.Spin", { a: f32 });
const Crossed = defineMessage("game.Crossed", { at: f32 });
const Tally = defineResource("game.Tally", { crossed: f32, changed: f32, culled: f32 });

/** Startup, Commands with temporary Entities, Messages, a `changed` filter, an Exclusive System and two sliced Systems. */
const scenario = definePlugin({
  name: "game",
  build(app) {
    const seed = defineSystem({
      id: "game.seed",
      params: { cmd: commands() },
      run: ({ cmd }) => {
        for (let i = 0; i < 700; i++) {
          const e = cmd.spawn([Position, { x: i % 90 }]);
          cmd.insert(e, Velocity, { v: (i % 7) - 3 });
          if (i % 2) cmd.insert(e, Spin, { a: i });
        }
      },
    });
    const integrate = defineSystem({
      id: "game.integrate",
      params: {
        q: parallelQuery([write(Position), read(Velocity)]),
        crossed: writeMessages(Crossed),
        cmd: commands(),
      },
      run: ({ q, crossed, cmd }) => {
        q.forEach((p, v) => {
          const x = p.x + v.v;
          if (x > 100 !== p.x > 100) {
            crossed.write({ at: x });
            const marker = cmd.spawn([Spin, { a: -1 }]);
            cmd.insert(marker, Position, { x: -x });
          }
          p.x = x;
        });
      },
    });
    const spin = defineSystem({
      id: "game.spin",
      params: { q: parallelQuery([write(Spin)], { changed: [Velocity] }) },
      run: ({ q }) => {
        q.forEach((s) => {
          s.a = (s.a * 1.5) % 1000;
        });
      },
    });
    const steer = defineSystem({
      id: "game.steer",
      params: { q: query([write(Velocity), read(Position)], { without: [Spin] }) },
      run: ({ q }) => {
        q.forEach((v, p) => {
          if (Math.abs(p.x) > 120) v.v = -v.v;
        });
      },
    });
    const tally = defineSystem({
      id: "game.tally",
      params: { crossed: readMessages(Crossed), t: resMut(Tally) },
      run: ({ crossed, t }) => {
        for (const { at } of crossed) t.crossed += at > 0 ? 1 : 2;
      },
    });
    const cull = defineSystem({
      id: "game.cull",
      params: { w: world(), t: resMut(Tally) },
      run: ({ w, t }) => {
        const doomed: Entity[] = [];
        w.query(query([read(Position)], { without: [Velocity] })).forEach((p, e) => {
          if (p.x < -100) doomed.push(e);
        });
        for (const e of doomed) w.despawn(e);
        t.culled += doomed.length;
      },
    });
    const boost = defineSystem({
      id: "game.boost",
      params: { q: query([write(Velocity)], { with: [Spin] }), time: res(Time) },
      run: ({ q, time }) => {
        if (time.frame % 3 === 0)
          q.forEach((v) => {
            v.v *= 1.25;
          });
      },
    });
    const watch = defineSystem({
      id: "game.watch",
      params: { q: query([read(Position)], { changed: [Velocity] }), t: resMut(Tally) },
      run: ({ q, t }) => {
        q.forEach(() => {
          t.changed += 1;
        });
      },
    });
    app
      .add(ComponentKind, Position)
      .add(ComponentKind, Velocity)
      .add(ComponentKind, Spin)
      .add(MessageKind, Crossed)
      .add(ResourceKind, Tally)
      .addSystems(Startup, [seed])
      .addSystems(FixedUpdate, [integrate, spin, steer])
      .addSystems(Update, [tally, cull, boost, watch]);
  },
});

/** Runs, from the back, every System Run whose conflicting predecessors are done, taking turns over their Slices. */
const reversed =
  (slices: string[]): ExecutorFactory =>
  (ctx) => ({
    kind: "test.reversed",
    run(schedule) {
      const s = ctx.begin(schedule);
      const done = new Set<number>();
      while (done.size < s.systems.length) {
        // None of these conflict: a later one conflicting with an earlier one would list it in `after`.
        const ready = [...s.systems.keys()]
          .reverse()
          .filter((i) => !done.has(i) && s.systems[i]?.after.every((j) => done.has(j)));
        const runs = ready.map((i) => s.systems[i] as SystemRun);
        const counts = runs.map((r) => r.start());
        for (let k = 0; k < Math.max(...counts); k++) {
          runs.forEach((r, i) => {
            if (k >= (counts[i] as number)) return;
            slices.push(`${r.id}:${k}`);
            r.runSlices(k, k + 1);
          });
        }
        for (const r of runs) {
          if (!r.sliced) r.runSlices(0, 0);
          r.finish();
        }
        for (const i of ready) done.add(i);
      }
      s.end();
    },
    start: async () => {},
    dispose() {},
  });

async function scenarioRun(executor: AppOptions["executor"]) {
  const app = createApp({ plugins: [scenario], ...(executor && { executor }) });
  await app.start();
  for (let i = 0; i < 12; i++) app.step(3 / 60);
  return { hash: worldHash(app.world).hash, tally: { ...app.world.resource(Tally) } };
}

test("a third-party Executor written from scratch, running System Runs back to front and interleaving two sliced Systems' Slices, reaches the Single-Thread Executor's World Hash", async () => {
  const single = await scenarioRun("single");
  const slices: string[] = [];
  expect(await scenarioRun(reversed(slices))).toEqual(single);
  expect(single.tally.crossed).toBeGreaterThan(0);
  expect(single.tally.changed).toBeGreaterThan(0);
  expect(single.tally.culled).toBeGreaterThan(0);
  expect(slices.slice(0, 4)).toEqual([
    "game.spin:0",
    "game.integrate:0",
    "game.spin:1",
    "game.integrate:1",
  ]);
});

const writer = defineSystem({
  id: "game.writer",
  params: { q: query([write(Position)]) },
  run: ({ q }) => {
    q.forEach((p) => {
      p.x += 1;
    });
  },
});
const reader = defineSystem({
  id: "game.reader",
  params: { q: query([read(Position)]) },
  run: () => {},
});

/** A started App whose Executor runs Update with `update`, and every other Schedule as the Single-Thread Executor does. */
async function appRunningUpdate(
  update: (ctx: ExecutorContext) => void,
  systems: readonly System[],
) {
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(ComponentKind, Position).addSystems(Update, systems),
  });
  const app = createApp({
    plugins: [game],
    executor: (ctx) => ({
      ...ctx.single(),
      kind: "test.rogue",
      run: (schedule) => (schedule === Update ? update(ctx) : ctx.single().run(schedule)),
    }),
  });
  await app.start();
  app.world.spawn([Position, { x: 0 }]);
  return app;
}

test("starting a System Run before an earlier one it conflicts with finished fails the Step, naming the Executor and both Systems", async () => {
  const app = await appRunningUpdate(
    (ctx) => {
      const s = ctx.begin(Update);
      for (const r of [...s.systems].reverse()) r.run();
      s.end();
    },
    [writer, reader],
  );
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" started System "game.reader" before System "game.writer", which it conflicts with, finished.',
  );
});

test("running a System Run's Slices out of order on the App Thread, or finishing it before all ran, fails the Step, naming the Executor and the System", async () => {
  const move = defineSystem({
    id: "game.move",
    params: { q: parallelQuery([write(Position)]) },
    run: ({ q }) => {
      q.forEach((p) => {
        p.x += 1;
      });
    },
  });
  let misstep = (_r: SystemRun): void => {};
  const app = await appRunningUpdate(
    (ctx) => {
      const s = ctx.begin(Update);
      const r = s.systems[0] as SystemRun;
      expect(r.start()).toBe(3);
      misstep(r);
      s.end();
    },
    [move],
  );
  for (let i = 0; i < 600; i++) app.world.spawn([Position, { x: i }]);
  misstep = (r) => {
    r.runSlices(0, 1);
    r.runSlices(2, 3);
  };
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" ran Slices [2, 3) of System "game.move" out of order: on the App Thread Slice 1 runs next.',
  );
  misstep = (r) => {
    r.runSlices(0, 2);
    r.finish();
  };
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" finished System "game.move" after running 2 of its 3 Slices.',
  );
});

test("ending a Schedule Run before every System Run finished, or running one twice, fails the Step, naming the Executor and the System", async () => {
  let misstep = (_s: ScheduleRun): void => {};
  const app = await appRunningUpdate(
    (ctx) => {
      const s = ctx.begin(Update);
      misstep(s);
      s.end();
    },
    [writer, reader],
  );
  misstep = (s) => s.systems[0]?.run();
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" ended the Schedule Run of "icicle.update" before System "game.reader" finished.',
  );
  misstep = (s) => {
    for (const r of s.systems) r.run();
    s.systems[1]?.run();
  };
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" started System "game.reader" twice in one Schedule Run.',
  );
});

test("running a Schedule without beginning and ending exactly one Schedule Run of it fails the Step, naming the Executor", async () => {
  let misstep = (_ctx: ExecutorContext): void => {};
  const app = await appRunningUpdate((ctx) => misstep(ctx), [writer]);
  const fails = (began: number, ended: number) =>
    expect(() => app.step(0)).toThrow(
      `Executor "test.rogue" returned from running Schedule "icicle.update" after beginning ${began} and ending ${ended} Schedule Runs of it; it must begin and end exactly one.`,
    );
  fails(0, 0);
  misstep = (ctx) => void ctx.begin(Update);
  fails(1, 0);
  // A wrapper that runs the reference, then runs the Schedule again itself.
  misstep = (ctx) => {
    ctx.single().run(Update);
    const s = ctx.begin(Update);
    for (const r of s.systems) r.run();
    s.end();
  };
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" began another Schedule Run of "icicle.update" after ending the one requested by the App.',
  );
  misstep = (ctx) => {
    ctx.begin(Update);
    ctx.begin(Update);
  };
  expect(() => app.step(0)).toThrow(
    'Executor "test.rogue" began a Schedule Run of "icicle.update" before the one of "icicle.update" ended.',
  );
  misstep = (ctx) => ctx.single().run(Update);
  app.step(0);
});

test("an Executor can only open the Schedule Run its App requested during the Step", async () => {
  let ctx: Optional<ExecutorContext>;
  const app = await appRunningUpdate(
    (context) => {
      ctx = context;
      ctx.single().run(Update);
      ctx.single().run(PostUpdate);
    },
    [writer],
  );
  expect(() => app.step(0)).toThrow(/icicle\.postUpdate.*icicle\.update/);
  expect(() => ctx?.single().run(PostUpdate)).toThrow(/outside a Step/);
});

test("in Edit Mode a Schedule Run has no System Runs of Simulation Systems", async () => {
  const gizmo = defineSystem({ id: "game.gizmo", edit: "run", run: () => {} });
  const game = definePlugin({
    name: "game",
    build: (app) => void app.add(ComponentKind, Position).addSystems(Update, [writer, gizmo]),
  });
  const seen: string[][] = [];
  const app = createApp({
    plugins: [game],
    mode: "edit",
    executor: (ctx) => ({
      ...ctx.single(),
      kind: "test.seeing",
      run(schedule) {
        const s = ctx.begin(schedule);
        if (schedule === Update) seen.push(s.systems.map((r) => r.id));
        for (const r of s.systems) r.run();
        s.end();
      },
    }),
  });
  await app.start();
  app.step(0);
  expect(seen).toEqual([["game.gizmo"]]);
});

import { expect, test } from "vitest";
import { type AppOptions, createApp } from "./app.ts";
import { ComponentKind, component, f32 } from "./component.ts";
import { definePlugin, type Host, importPlugin } from "./plugin.ts";
import { query, write } from "./query.ts";
import type { AppBuildError } from "./registry.ts";
import { ResourceKind, resource } from "./resource.ts";
import { worldHash } from "./scene.ts";
import { Update } from "./schedule.ts";
import { commands, type Params, res, resMut, type System, system, world } from "./system.ts";
import { TransformPlugin } from "./transform.ts";

const Position = component("game.Position", 1, { x: f32 });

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
  const move = system(
    "game.move",
    { q: query([write(Position)]) },
    ({ q }) => {
      let rows = 0;
      q.forEach((p) => {
        p.x += 1;
        rows++;
      });
      runs.push(rows);
    },
    { parallel: "q" },
  );
  const app = appWith([move]);
  await app.start();
  for (let i = 0; i < 600; i++) app.world.spawn([Position, { x: i }]);
  app.step(0);
  expect(runs).toEqual([256, 256, 88]);
  expect(app.world.get(599, Position)).toEqual({ x: 600 });
});

test("each slice records into its own Commands, replayed in slice order", async () => {
  const spawner = system(
    "game.spawner",
    { q: query([write(Position)]), cmd: commands() },
    ({ q, cmd }) => {
      for (const chunk of q.chunks()) {
        const first = chunk.entities[0] as number;
        const temp = cmd.spawn([Position, { x: -1 - first }]);
        cmd.insert(temp, Position, { x: 1000 + first + temp });
      }
    },
    { parallel: "q" },
  );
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
  });
  await parallel.dispose();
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

test("a sliced System that names no Query, writes a Resource or takes the World fails the build", () => {
  const Score = resource("game.Score", 1, { value: f32 });
  const sliced = (id: string, params: Params, parallel: string) =>
    system(id, params, () => {}, { parallel });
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
  const move = system(
    "game.move",
    { q: query([write(Position)]), cmd: commands() },
    ({ q, cmd }) => {
      q.forEach((p) => {
        p.x += 1;
      });
      for (const chunk of q.chunks()) cmd.spawn([Position, { x: -(chunk.entities[0] as number) }]);
    },
    { parallel: "q" },
  );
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
      run(schedule, ms) {
        ran.push(schedule);
        reference.run(schedule, ms);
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

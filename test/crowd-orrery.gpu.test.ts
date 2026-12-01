/** The `crowd` and `orrery` examples: driven through the `icicle` CLI, and by the keys a player presses. */
import { spawn } from "node:child_process";
import { mkdtemp } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import {
  type AnyComponent,
  type AnyPlugin,
  createApp,
  createHostInputQueue,
  createInspectionClient,
  type Entity,
  InspectionPlugin,
  importPlugin,
  type Nullable,
  query,
  read,
  serveInspection,
  Transform,
  type World,
} from "@icicle-engine/core";
import { nodeHost } from "@icicle-engine/host-node";
import { expect, test } from "vitest";
import crowd, { Agent, Crowd } from "../examples/crowd/src/game.ts";
import orrery, { Orrery, Turn } from "../examples/orrery/src/game.ts";

const root = fileURLToPath(new URL("..", import.meta.url));
const bin = join(root, "packages/cli/src/bin.ts");

// biome-ignore lint/suspicious/noExplicitAny: the CLI prints untyped JSON.
async function icicle(...args: string[]): Promise<{ code: Nullable<number>; out: any }> {
  const child = spawn(process.execPath, [bin, ...args], { cwd: root });
  let stdout = "";
  child.stdout.on("data", (chunk) => (stdout += chunk));
  child.stderr.resume();
  const code = await new Promise<Nullable<number>>((resolve) => child.on("close", resolve));
  return { code, out: JSON.parse(stdout) };
}

test.each(["crowd", "orrery"])(
  "%s passes its checks, matches its Golden Images and reaches the same World Hash on both Executors, without a warning",
  async (name) => {
    const project = `examples/${name}`;
    const shots = await mkdtemp(join(tmpdir(), `icicle-${name}-`));
    const run = (executor: string, ...flags: string[]) =>
      icicle(
        ...["run", project, "--seed", "7", "--script", `${project}/checks.run`],
        ...["--shot", "10:start", "--shot", "120:end", "--golden", `${project}/__golden__`],
        ...["--out", join(shots, executor), "--executor", executor, ...flags],
      );
    const [single, parallel] = await Promise.all([
      run("single"),
      run("parallel", "--threads", "2"),
    ]);
    for (const { code, out } of [single, parallel]) {
      expect(out.errors).toEqual([]);
      expect(out.expects.filter((e: { ok: boolean }) => !e.ok)).toEqual([]);
      expect(out.logCounts).toMatchObject({ warn: 0, error: 0 });
      for (const shot of out.shots) {
        expect(shot.likelyBlank).toBe(false);
        expect(shot).not.toHaveProperty("failedPipelines");
        expect(shot.golden.status).toMatch(/^(match|updated)$/);
      }
      expect(code).toBe(0);
    }
    expect(single.out.frames).toBe(120);
    expect(parallel.out.worldHash).toBe(single.out.worldHash);
  },
  240_000,
);

/** The Game with what `fill` spawns in its World, its keys, and the texts over its picture. */
async function played(game: AnyPlugin, fill: (world: World) => void) {
  const input = createHostInputQueue();
  let now = 0;
  const app = createApp({
    plugins: [InspectionPlugin, game],
    host: {
      ...{ sharedMemory: false, threads: false, canBlock: true, coreBudget: 1 },
      now: () => now,
      input,
    },
  });
  await app.start();
  fill(app.world);
  const client = createInspectionClient(serveInspection(app));
  const key = (code: string, phase: "down" | "up") =>
    ({ kind: "key", window: "main", phase, code, key: code, repeat: false, modifiers: 0 }) as const;
  const steps = (n: number) => {
    for (let i = 0; i < n; i++) {
      now += 1000 / 60;
      app.step(1 / 60);
    }
  };
  return {
    app,
    steps,
    press(code: string) {
      input.push(key(code, "down"), key(code, "up"));
      steps(2);
    },
    count(c: AnyComponent) {
      let n = 0;
      app.world.query(query([read(c)])).forEach(() => void n++);
      return n;
    },
    texts: async () => (await client.call("screen.read", {})).messages.map((m) => m.text),
  };
}

test("crowd: Up and Down add and remove ten characters, between ten and three hundred, and the screen tells how many", async () => {
  const { steps, press, count, texts } = await played(
    crowd,
    (world) => void world.spawn([Crowd, { count: 20 }]),
  );
  steps(2);
  expect(count(Agent)).toBe(20);
  press("ArrowUp");
  expect(count(Agent)).toBe(30);
  for (let i = 0; i < 3; i++) press("ArrowDown");
  expect(count(Agent)).toBe(10);
  for (let i = 0; i < 40; i++) press("Equal");
  expect(count(Agent)).toBe(300);
  steps(60);
  expect(await texts()).toEqual([
    expect.stringMatching(/^300 characters/),
    expect.stringMatching(/^Frame 16\.7 ms .*step \d+\.\d ms$/),
    expect.stringMatching(/Up.*Down/),
  ]);
});

test("crowd: no two characters stand in one spot while they wander", async () => {
  const { app, steps } = await played(crowd, (world) => void world.spawn([Crowd, { count: 120 }]));
  steps(1200);
  const at: (readonly [number, number])[] = [];
  app.world.query(query([read(Agent)])).forEach((a) => void at.push([a.at[0], a.at[1]]));
  expect(at).toHaveLength(120);
  const nearest = at.map((a, i) =>
    Math.min(...at.flatMap((b, j) => (i === j ? [] : [Math.hypot(a[0] - b[0], a[1] - b[1])]))),
  );
  expect(nearest.filter((d) => d < 0.35)).toEqual([]);
});

test("crowd: a character spawned where it is going walks on", async () => {
  let e: Entity = 0;
  const { app, steps } = await played(crowd, (world) => {
    e = world.spawn([Crowd, { count: 10 }], [Agent, { index: 5 }], [Transform]);
  });
  steps(30);
  const at = app.world.get(e, Agent)?.at;
  expect(Math.hypot(...(at ?? [NaN]))).toBeGreaterThan(0.1);
});

test("orrery: Up and Down add and remove planets with all they carry, and the screen tells how many nodes turn", async () => {
  const { steps, press, count, texts } = await played(
    orrery,
    (world) => void world.spawn([Orrery, { planets: 2 }]),
  );
  steps(2);
  const two = count(Turn);
  press("ArrowUp");
  expect(count(Turn)).toBeGreaterThan(two + 100);
  press("ArrowDown");
  expect(count(Turn)).toBe(two);
  for (let i = 0; i < 20; i++) press("Minus");
  const one = count(Turn);
  expect(one).toBeGreaterThan(0);
  steps(60);
  expect(await texts()).toEqual([
    expect.stringMatching(/^1 planet, [\d,]+ nodes$/),
    expect.stringMatching(/^Frame 16\.7 ms .*step \d+\.\d ms$/),
    expect.stringMatching(/Up.*Down/),
  ]);
});

test("orrery: with the eight planets of its Scene more than ten thousand nodes turn", async () => {
  const { steps, count } = await played(
    orrery,
    (world) => void world.spawn([Orrery, { planets: 8 }]),
  );
  steps(2);
  expect(count(Turn)).toBeGreaterThan(10_000);
});

test("orrery: all the planets it may have come in one Step on a Task Pool", async () => {
  const module = new URL("../examples/orrery/src/game.ts", import.meta.url).href;
  const plugins = [await importPlugin({ module, export: "default" })];
  const app = createApp({ plugins, host: nodeHost(), executor: "parallel", workers: 1 });
  await app.start();
  try {
    app.world.spawn([Orrery, { planets: 14 }]);
    app.step(1 / 60);
    let nodes = 0;
    app.world.query(query([read(Turn)])).forEach(() => void nodes++);
    expect(nodes).toBeGreaterThan(20_000);
  } finally {
    await app.dispose();
  }
});

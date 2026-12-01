import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, defineComponent, type Entity, entity, f32 } from "./component.ts";
import { definePlugin } from "./plugin.ts";
import { parallelQuery, query, read } from "./query.ts";
import { PostUpdate, Update } from "./schedule.ts";
import { commands, defineSystem, type System, world } from "./system.ts";

const Position = defineComponent("game.Position", { x: f32 });
const Target = defineComponent("game.Target", { of: entity });

async function appWith(schedules: Readonly<Record<string, readonly System[]>>) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(ComponentKind, Position).add(ComponentKind, Target);
      for (const [schedule, systems] of Object.entries(schedules))
        app.addSystems(schedule, systems);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return app;
}

const positions = (q: { forEach(fn: (p: { x: number }) => void): void }): number[] => {
  const xs: number[] = [];
  q.forEach((p) => {
    xs.push(p.x);
  });
  return xs;
};

test("Entities spawned through Commands appear at the end of the Schedule, not within it", async () => {
  const seen: string[] = [];
  const spawner = defineSystem({
    id: "game.spawner",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      cmd.spawn([Position, { x: 1 }]);
    },
  });
  const look = (id: string) =>
    defineSystem({
      id,
      params: { q: query([read(Position)]) },
      run: ({ q }) => {
        seen.push(`${id}: ${positions(q).join(",")}`);
      },
    });
  const app = await appWith({
    [Update]: [spawner, look("game.sameSchedule")],
    [PostUpdate]: [look("game.nextSchedule")],
  });
  app.step(0);
  expect(seen).toEqual(["game.sameSchedule: ", "game.nextSchedule: 1"]);
});

test("a temporary Entity from spawn is replaced at replay, as a target and inside entity fields", async () => {
  const spawned: Entity[] = [];
  const spawner = defineSystem({
    id: "game.spawner",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      const a = cmd.spawn([Position, { x: 1 }]);
      const b = cmd.spawn([Target, { of: a }]);
      cmd.insert(a, Target, { of: b });
      cmd.insert(b, Position, { x: 2 });
      spawned.push(a, b);
    },
  });
  const app = await appWith({ [Update]: [spawner] });
  app.step(0);
  expect(spawned).toEqual([-1, -2]);
  const found: [number, Entity, Entity][] = [];
  app.world.query(query([read(Position), read(Target)])).forEach((p, t, e) => {
    found.push([p.x, t.of, e]);
  });
  const [a, b] = [found[0]?.[2] as Entity, found[1]?.[2] as Entity];
  expect(found).toEqual([
    [1, b, a],
    [2, a, b],
  ]);
  expect(a).toBeGreaterThanOrEqual(0);
  expect(b).toBeGreaterThanOrEqual(0);
});

test("replay follows the Systems' linear order, then record order", async () => {
  const spawnAt = (id: string, xs: number[]) =>
    defineSystem({
      id,
      params: { cmd: commands() },
      run: ({ cmd }) => {
        for (const x of xs) cmd.spawn([Position, { x }]);
      },
    });
  const run = async () => {
    let steps = 0;
    const despawnAll = defineSystem({
      id: "game.despawnAll",
      params: { cmd: commands(), q: query([read(Position)]) },
      run: ({ cmd, q }) => {
        if (steps++ > 0) return;
        // Despawning twice is harmless: the second record finds its target gone and is skipped.
        q.forEach((_, e) => {
          cmd.despawn(e);
          cmd.despawn(e);
        });
      },
    });
    const app = await appWith({
      [Update]: [spawnAt("game.first", [1, 2]), spawnAt("game.second", [3])],
      [PostUpdate]: [despawnAll],
    });
    app.step(0);
    app.step(0);
    const entities: [Entity, number][] = [];
    app.world.query(query([read(Position)])).forEach((p, e) => {
      entities.push([e, p.x]);
    });
    return entities;
  };
  const once = await run();
  // The second Step reuses indices 0..2, freed in despawn order, first in, first out.
  expect(once).toEqual([
    [0 + 2 ** 32, 1],
    [1 + 2 ** 32, 2],
    [2 + 2 ** 32, 3],
  ]);
  expect(await run()).toEqual(once);
});

test("an Exclusive System has a Sync Point before and after it", async () => {
  const seen: string[] = [];
  const count = (id: string) =>
    defineSystem({
      id,
      params: { q: query([read(Position)]) },
      run: ({ q }) => {
        seen.push(`${id}: ${positions(q).join(",")}`);
      },
    });
  const exclusive = defineSystem({
    id: "game.exclusive",
    params: { w: world(), cmd: commands() },
    run: ({ w, cmd }) => {
      seen.push(`game.exclusive: ${positions(w.query(query([read(Position)]))).join(",")}`);
      cmd.spawn([Position, { x: 2 }]);
    },
  });
  const app = await appWith({
    [Update]: [
      defineSystem({
        id: "game.spawner",
        params: { cmd: commands() },
        run: ({ cmd }) => {
          cmd.spawn([Position, { x: 1 }]);
        },
      }),
      count("game.before"),
      exclusive,
      count("game.after"),
    ],
  });
  app.step(0);
  expect(seen).toEqual(["game.before: ", "game.exclusive: 1", "game.after: 1,2"]);
});

test("the next Step does not replay Commands left by a failed Schedule Run", async () => {
  const count: number[] = [];
  const exclusive = defineSystem({
    id: "game.exclusive",
    params: { w: world() },
    run: ({ w }) => {
      count.push(positions(w.query(query([read(Position)]))).length);
    },
  });
  let first = true;
  const flaky = defineSystem({
    id: "game.flaky",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      if (!first) return;
      first = false;
      cmd.spawn([Position, { x: 1 }]);
      throw new Error("System interrupted");
    },
  });
  const app = await appWith({ [Update]: [exclusive, flaky] });
  expect(() => app.step(0)).toThrow("System interrupted");
  app.step(0);
  expect(count).toEqual([0, 0]);
});

test("an unknown temporary Entity fails replay", async () => {
  const bad = defineSystem({
    id: "game.bad",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      cmd.despawn(-5);
    },
  });
  const app = await appWith({ [Update]: [bad] });
  expect(() => app.step(0)).toThrow(
    "Entity -5 is not a temporary Entity spawned by these Commands.",
  );
});

test("each Slice has temporary Entities of its own, whose Commands replay in the order of the Slices", async () => {
  const seed = defineSystem({
    id: "game.seed",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      for (let x = 1; x <= 600; x++) cmd.spawn([Position, { x }]);
    },
  });
  const twins = defineSystem({
    id: "game.twins",
    params: { q: parallelQuery([read(Position)], { without: [Target] }), cmd: commands() },
    run: ({ q, cmd }) =>
      q.forEach((p, of) => {
        if (p.x % 200 !== 0) return;
        const twin = cmd.spawn([Position, { x: -p.x }]);
        cmd.insert(twin, Target, { of });
        cmd.despawn(cmd.spawn([Position, { x: 0.5 }]));
      }),
  });
  const app = await appWith({ [Update]: [seed], [PostUpdate]: [twins] });
  app.step(0);
  const pairs: number[][] = [];
  app.world.query({ terms: [read(Position), read(Target)], filters: {} }).forEach((p, t) => {
    pairs.push([p.x, app.world.get(t.of, Position)?.x as number]);
  });
  // 200, then 400, then 600: one in each of three Chunks.
  expect(pairs).toEqual([
    [-200, 200],
    [-400, 400],
    [-600, 600],
  ]);
  expect(positions(app.world.query(query([read(Position)]))).filter((x) => x === 0.5)).toEqual([]);
});

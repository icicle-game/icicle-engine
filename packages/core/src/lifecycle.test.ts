import { expect, test } from "vitest";
import { type AppOptions, createApp } from "./app.ts";
import { ComponentKind, defineComponent, defineTag, type Entity, f32 } from "./component.ts";
import { added, removed } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { FixedUpdate, PostUpdate, Update } from "./schedule.ts";
import { commands, defineSystem, readMessages, type System } from "./system.ts";

const Health = defineComponent("game.Health", { hp: f32 }, { track: true });
const Armor = defineTag("game.Armor", { requires: [Health] });
const Position = defineComponent("game.Position", { x: f32 });

async function appWith(
  schedules: Readonly<Record<string, readonly System[]>>,
  options: Partial<AppOptions> = {},
) {
  const game = definePlugin({
    name: "game",
    build(app) {
      for (const c of [Health, Armor, Position]) app.add(ComponentKind, c);
      for (const [schedule, systems] of Object.entries(schedules))
        app.addSystems(schedule, systems);
    },
  });
  const app = createApp({ ...options, plugins: [game] });
  await app.start();
  return app;
}

const log = (seen: string[]) =>
  defineSystem({
    id: "game.log",
    params: { added: readMessages(added(Health)), removed: readMessages(removed(Health)) },
    run: (m) => {
      for (const { entity } of m.added) seen.push(`added ${entity}`);
      for (const { entity } of m.removed) seen.push(`removed ${entity}`);
    },
  });

test("replay writes added and removed Lifecycle Messages for tracked Components", async () => {
  let step = 0;
  const seen: string[] = [];
  const script = defineSystem({
    id: "game.script",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      // The Entities step 1 spawns, in spawn order.
      const a: Entity = 0;
      const b: Entity = 1;
      const c: Entity = 2;
      seen.push(`step ${step}`);
      if (step === 1) {
        cmd.spawn([Health]);
        cmd.spawn([Position]);
        cmd.spawn([Armor]);
      } else if (step === 2) {
        cmd.insert(b, Health, { hp: 1 });
        cmd.insert(a, Health, { hp: 2 });
        cmd.insert(a, Position);
      } else if (step === 3) {
        cmd.remove(b, Health);
        cmd.remove(b, Health);
        cmd.despawn(c);
        cmd.despawn(a);
      }
    },
  });
  const app = await appWith({ [Update]: [script], [PostUpdate]: [log(seen)] });
  for (step = 1; step <= 3; step++) app.step(0);
  expect(seen).toEqual([
    "step 1",
    "added 0",
    "added 2",
    "step 2",
    "added 1",
    "step 3",
    "removed 1",
    "removed 2",
    "removed 0",
  ]);
});

test("Lifecycle Messages from one fixed update iteration are read in the next", async () => {
  const seen: string[] = [];
  const spawner = defineSystem({
    id: "game.spawner",
    params: { cmd: commands() },
    run: ({ cmd }) => {
      seen.push("iteration");
      cmd.spawn([Health]);
    },
  });
  const app = await appWith(
    { [FixedUpdate]: [log(seen), spawner] },
    { configure: { "icicle.app": { fixedStep: 1 / 64 } } },
  );
  app.step(3 / 64);
  expect(seen).toEqual(["iteration", "added 0", "iteration", "added 1", "iteration"]);
});

test("changing the World directly between Steps writes Lifecycle Messages too", async () => {
  const seen: string[] = [];
  const app = await appWith({ [Update]: [log(seen)] });
  const e = app.world.spawn([Health]);
  app.world.remove(e, Health);
  app.step(0);
  expect(seen).toEqual([`added ${e}`, `removed ${e}`]);
});

test("an untracked Component has no Lifecycle Messages", () => {
  expect(() => added(Position)).toThrow(
    'Component "game.Position" is not tracked, so it has no Lifecycle Messages.',
  );
});

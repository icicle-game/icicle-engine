import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { entity, f32 } from "./component.ts";
import { MessageKind, message } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { First, PostUpdate, Update } from "./schedule.ts";
import { readMessages, type System, system, writeMessages } from "./system.ts";

const Hit = message("game.Hit", { target: entity, damage: f32 });

async function appWith(schedules: Readonly<Record<string, readonly System[]>>) {
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(MessageKind, Hit);
      for (const [schedule, systems] of Object.entries(schedules))
        app.addSystems(schedule, systems);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  return app;
}

test("a Message is readable from its write until the end of the next Step, once per reader", async () => {
  let step = 0;
  const seen: string[] = [];
  /** A reader that only looks during the given Steps; messages it does not look at stay unread. */
  const reader = (id: string, schedule: string, steps: number[]) => [
    schedule,
    system(id, { hits: readMessages(Hit) }, ({ hits }) => {
      if (!steps.includes(step)) return;
      for (const h of hits) seen.push(`step ${step} ${id}: ${h.target} ${h.damage}`);
    }),
  ];
  const writer = system("game.writer", { hits: writeMessages(Hit) }, ({ hits }) => {
    if (step === 1) hits.write({ target: 7, damage: 1.5 });
    if (step === 2) hits.write({ damage: 2 });
  });
  const readers = [
    reader("game.everyStep", PostUpdate, [1, 2, 3]),
    reader("game.beforeWriter", First, [1, 2, 3]),
    reader("game.stepTwo", PostUpdate, [2]),
    reader("game.stepThree", PostUpdate, [3]),
  ];
  const app = await appWith({
    [Update]: [writer],
    ...Object.fromEntries(
      [First, PostUpdate].map((s) => [
        s,
        readers.filter(([at]) => at === s).map(([, r]) => r as System),
      ]),
    ),
  });
  for (step = 1; step <= 3; step++) app.step(0);
  expect(seen).toEqual([
    "step 1 game.everyStep: 7 1.5",
    "step 2 game.beforeWriter: 7 1.5",
    "step 2 game.everyStep: 0 2",
    "step 2 game.stepTwo: 7 1.5",
    "step 2 game.stepTwo: 0 2",
    "step 3 game.beforeWriter: 0 2",
    "step 3 game.stepThree: 0 2",
  ]);
});

test("Systems that write a Message type conflict with each other and with its readers", async () => {
  const nop = () => {};
  const app = await appWith({
    [Update]: [
      system("game.a", { hits: writeMessages(Hit) }, nop),
      system("game.b", { hits: writeMessages(Hit) }, nop),
      system("game.c", { hits: readMessages(Hit) }, nop),
      system("game.d", { hits: readMessages(Hit) }, nop),
    ],
  });
  const update = app.scheduleReport().schedules.find((s) => s.id === Update);
  expect(update?.systems.map(({ id, read, write }) => ({ id, read, write }))).toEqual([
    { id: "game.a", read: [], write: ["game.Hit"] },
    { id: "game.b", read: [], write: ["game.Hit"] },
    { id: "game.c", read: ["game.Hit"], write: [] },
    { id: "game.d", read: ["game.Hit"], write: [] },
  ]);
  expect(update?.conflicts).toEqual([
    ["game.a", "game.b"],
    ["game.a", "game.c"],
    ["game.a", "game.d"],
    ["game.b", "game.c"],
    ["game.b", "game.d"],
  ]);
});

test("an unregistered Message fails the build", () => {
  const Stray = message("game.Stray", {});
  const game = definePlugin({
    name: "game",
    build(app) {
      app.addSystems(Update, [system("game.s", { m: readMessages(Stray) }, () => {})]);
    },
  });
  expect(() => createApp({ plugins: [game] })).toThrow('Message "game.Stray" is not registered.');
});

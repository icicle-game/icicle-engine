import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import { ComponentKind, defineComponent, entity, f32, u32 } from "./component.ts";
import { H, HEADER } from "./kernels.ts";
import { defineMessage, MessageKind } from "./message.ts";
import { definePlugin } from "./plugin.ts";
import { parallelQuery, write } from "./query.ts";
import { First, PostUpdate, Update } from "./schedule.ts";
import { defineSystem, readMessages, type System, writeMessages } from "./system.ts";
import type { WorldData } from "./world.ts";

const Hit = defineMessage("game.Hit", { target: entity, damage: f32 });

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
    defineSystem({
      id,
      params: { hits: readMessages(Hit) },
      run: ({ hits }) => {
        if (!steps.includes(step)) return;
        for (const h of hits) seen.push(`step ${step} ${id}: ${h.target} ${h.damage}`);
      },
    }),
  ];
  const writer = defineSystem({
    id: "game.writer",
    params: { hits: writeMessages(Hit) },
    run: ({ hits }) => {
      if (step === 1) hits.write({ target: 7, damage: 1.5 });
      if (step === 2) hits.write({ damage: 2 });
    },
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
      defineSystem({ id: "game.a", params: { hits: writeMessages(Hit) }, run: nop }),
      defineSystem({ id: "game.b", params: { hits: writeMessages(Hit) }, run: nop }),
      defineSystem({ id: "game.c", params: { hits: readMessages(Hit) }, run: nop }),
      defineSystem({ id: "game.d", params: { hits: readMessages(Hit) }, run: nop }),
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
  const Stray = defineMessage("game.Stray", {});
  const game = definePlugin({
    name: "game",
    build(app) {
      app.addSystems(Update, [
        defineSystem({ id: "game.s", params: { m: readMessages(Stray) }, run: () => {} }),
      ]);
    },
  });
  expect(() => createApp({ plugins: [game] })).toThrow('Message "game.Stray" is not registered.');
});

test("every Slice of a sliced reader sees the same Messages", async () => {
  const Seen = defineComponent("game.Seen", { hits: u32 });
  const writer = defineSystem({
    id: "game.writer",
    params: { hits: writeMessages(Hit) },
    run: ({ hits }) => {
      for (let i = 0; i < 3; i++) hits.write({ damage: i });
    },
  });
  const reader = defineSystem({
    id: "game.reader",
    params: { q: parallelQuery([write(Seen)]), hits: readMessages(Hit) },
    run: ({ q, hits }) => {
      const n = [...hits].length;
      q.forEach((s) => {
        s.hits += n;
      });
    },
  });
  const game = definePlugin({
    name: "game",
    build(app) {
      app.add(MessageKind, Hit).add(ComponentKind, Seen).addSystems(Update, [writer, reader]);
    },
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  // Three Chunks, so three Slices.
  for (let i = 0; i < 600; i++) app.world.spawn([Seen]);
  app.step(0);
  app.step(0);
  expect([0, 300, 599].map((e) => app.world.get(e, Seen))).toEqual([
    { hits: 6 },
    { hits: 6 },
    { hits: 6 },
  ]);
});

test("a System that reads and writes a Message type reads its own writes in its next run", async () => {
  const seen: number[][] = [];
  let run = 0;
  const echo = defineSystem({
    id: "game.echo",
    params: { out: writeMessages(Hit), in: readMessages(Hit) },
    run: ({ out, in: hits }) => {
      out.write({ damage: ++run });
      seen.push([...hits].map((h) => h.damage));
    },
  });
  const app = await appWith({ [Update]: [echo] });
  for (let i = 0; i < 3; i++) app.step(0);
  expect(seen).toEqual([[], [1], [2]]);
});

test("thousands of Messages a Step read back as written, and the memory of expired ones is used again", async () => {
  let step = 0;
  const seen: number[][] = [];
  const writer = defineSystem({
    id: "game.writer",
    params: { hits: writeMessages(Hit) },
    run: ({ hits }) => {
      for (let i = 0; i < 5000; i++) hits.write({ target: step, damage: i });
    },
  });
  const reader = defineSystem({
    id: "game.reader",
    params: { hits: readMessages(Hit) },
    run: ({ hits }) => {
      let wrong = 0;
      let i = 0;
      for (const h of hits) if (h.target !== step || h.damage !== i++) wrong++;
      seen.push([i, wrong]);
    },
  });
  const app = await appWith({ [Update]: [writer], [PostUpdate]: [reader] });
  const { memory } = (app.world as WorldData).kernels;
  const heap = () => new Uint32Array(memory.buffer, HEADER)[H.heap];
  for (step = 1; step <= 2; step++) app.step(0);
  const early = heap();
  for (; step <= 30; step++) app.step(0);
  expect(seen).toEqual(Array.from({ length: 30 }, () => [5000, 0]));
  expect(heap()).toBe(early);
});

test("spreading a reader gives each Message as an object of its own", async () => {
  let spread: unknown[] = [];
  const writer = defineSystem({
    id: "game.writer",
    params: { hits: writeMessages(Hit) },
    run: ({ hits }) => {
      hits.write({ target: 1, damage: 1 });
      hits.write({ target: 2, damage: 2 });
    },
  });
  const reader = defineSystem({
    id: "game.reader",
    params: { hits: readMessages(Hit) },
    run: ({ hits }) => {
      spread = [...hits];
    },
  });
  const app = await appWith({ [Update]: [writer, reader] });
  app.step(0);
  expect(spread).toEqual([
    { target: 1, damage: 1 },
    { target: 2, damage: 2 },
  ]);
});

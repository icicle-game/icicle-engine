import {
  type ComponentOf,
  defineComponent,
  defineMessage,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  parallelQuery,
  readMessages,
  res,
  type System,
  Time,
  Update,
  u32,
  write,
  writeMessages,
} from "@icicle-engine/core";

const Drop = defineMessage("flood.Drop", { n: u32, weight: f32 });

/** Sums what the Systems of each Update wrote: `early` by the first, `heard` by both. */
export const Ear: ComponentOf<{ woken: number; early: number; heard: number; weight: number }> =
  defineComponent("flood.Ear", { woken: u32, early: u32, heard: u32, weight: f32 });

/** How many Messages one System writes in one Step: none, a few, or more than a Segment holds. */
const drops = (frame: number, seed: number) => [0, 3, 2500, 1, 4100, 900][(frame + seed) % 6] ?? 0;

// Every Worker has a task, and so the World's layout, before the first Message.
const wake = defineSystem({
  id: "flood.wake",
  on: Update,
  params: { q: parallelQuery([write(Ear)]) },
  run: ({ q }) =>
    q.forEach((ear) => {
      ear.woken++;
    }),
});
const pour = (id: string, seed: number, pinned: boolean): System =>
  defineSystem({
    id,
    pinned,
    params: { out: writeMessages(Drop), time: res(Time) },
    run({ out, time }) {
      const n = drops(time.frame, seed);
      for (let i = 0; i < n; i++) out.write({ n: i + 1, weight: 1 / (i + 1) });
    },
  });
const hear = (id: string, field: "early" | "heard"): System =>
  defineSystem({
    id,
    params: { q: parallelQuery([write(Ear)]), drops: readMessages(Drop) },
    run({ q, drops }) {
      let sum = 0;
      let weight = 0;
      for (const d of drops) {
        sum = (sum + d.n) >>> 0;
        weight += d.weight;
      }
      q.forEach((ear) => {
        ear[field] = (ear[field] + sum) >>> 0;
        ear.weight += weight;
      });
    },
  });

const slow = defineSystem({
  id: "flood.slow",
  on: Update,
  run() {
    for (const until = Date.now() + 300; Date.now() < until; );
  },
});

/** While a slow System is on a Worker, another writes Messages on the App Thread and a third reads them. */
export const SlowFloodPlugin: Plugin = definePlugin({
  name: "flood",
  register: [Ear, Drop, slow],
  build(app) {
    app.addSystems(Update, [pour("flood.app", 2, true)]);
    app.addSystems(Update, [hear("flood.late", "heard")]);
  },
});

/** Systems of one Update write Messages, on the App Thread and on a Worker, that its later sliced ones read. */
export const FloodPlugin: Plugin = definePlugin({
  name: "flood",
  register: [Ear, Drop, wake],
  build(app) {
    app.addSystems(Update, [pour("flood.app", 2, true)]);
    app.addSystems(Update, [hear("flood.early", "early")]);
    app.addSystems(Update, [pour("flood.worker", 0, false)]);
    app.addSystems(Update, [hear("flood.late", "heard")]);
  },
});

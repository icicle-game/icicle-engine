import { threadId } from "node:worker_threads";
import {
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineSystem,
  hierarchy,
  type Plugin,
  parallelQuery,
  query,
  read,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

export const Age: ComponentOf<{ years: number }> = defineComponent("kin.Age", { years: u32 });
/** On a parent: the sum of its children's Ages. */
export const Brood: ComponentOf<{ years: number }> = defineComponent("kin.Brood", { years: u32 });
/** The thread that last ran the Slice holding this parent; the main thread is 0. */
export const Counted: ComponentOf<{ thread: number }> = defineComponent(
  "kin.Counted",
  { thread: u32 },
  { derived: true },
);

const count = defineSystem({
  id: "kin.count",
  on: Update,
  params: {
    parents: parallelQuery([write(Brood), write(Counted)]),
    ages: query([read(Age)]),
    h: hierarchy(),
  },
  run: ({ parents, ages, h }) =>
    parents.forEach((brood, counted, e) => {
      brood.years = h.children(e).reduce((n, c) => n + (ages.get(c)?.[0].years ?? 0), 0);
      counted.thread = threadId;
    }),
});

/** Sums each parent's children's Ages in Slices of `kin.count`, recording where each Slice ran. */
export const KinPlugin: Plugin = definePlugin({
  name: "kin",
  register: [Age, Brood, Counted, count],
});

import { threadId } from "node:worker_threads";
import {
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Field,
  hierarchy,
  type Plugin,
  query,
  read,
  system,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

export const Age: Component<{ years: Field<number> }> = component("kin.Age", 1, { years: u32 });
/** On a parent: the sum of its children's Ages. */
export const Brood: Component<{ years: Field<number> }> = component("kin.Brood", 1, {
  years: u32,
});
/** The thread that last ran the Slice holding this parent; the main thread is 0. */
export const Counted: Component<{ thread: Field<number> }> = component(
  "kin.Counted",
  1,
  { thread: u32 },
  { derived: true },
);

const count = system(
  "kin.count",
  { parents: query([write(Brood), write(Counted)]), ages: query([read(Age)]), h: hierarchy() },
  ({ parents, ages, h }) =>
    parents.forEach((brood, counted, e) => {
      brood.years = h.children(e).reduce((n, c) => n + (ages.get(c)?.[0].years ?? 0), 0);
      counted.thread = threadId;
    }),
  { parallel: "parents" },
);

/** Sums each parent's children's Ages in Slices of `kin.count`, recording where each Slice ran. */
export const KinPlugin: Plugin = definePlugin({
  name: "kin",
  build: (app) =>
    void app
      .add(ComponentKind, Age)
      .add(ComponentKind, Brood)
      .add(ComponentKind, Counted)
      .addSystems(Update, [count]),
});

import {
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineSystem,
  type Plugin,
  parallelQuery,
  query,
  read,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

/** How often each System ran, and how many timers had fired on the thread it ran on. */
export const Runs: ComponentOf<{ few: number; timers: number }> = defineComponent("letters.Runs", {
  few: u32,
  timers: u32,
});
export const ManyRuns: ComponentOf<{ many: number }> = defineComponent("letters.ManyRuns", {
  many: u32,
});

/** Called by each Slice of `letters.few`, when a test runs it on its own thread. */
export const hook: { few?: () => void } = {};
let timers = 0;
let started = false;

const few = defineSystem({
  id: "letters.few",
  on: Update,
  params: { q: parallelQuery([write(Runs)]) },
  run({ q }) {
    if (!started) setInterval(() => timers++, 1);
    started = true;
    hook.few?.();
    q.forEach((r) => {
      r.few++;
      r.timers = timers;
    });
  },
});
/** Has more Queries than a letter has room for. */
const many = defineSystem({
  id: "letters.many",
  on: Update,
  params: {
    q: parallelQuery([write(ManyRuns)]),
    ...(Object.fromEntries(
      Array.from({ length: 60 }, (_, i) => [`q${i}`, query([read(ManyRuns)])]),
    ) as object),
  },
  run({ q }) {
    q.forEach((r) => {
      r.many++;
    });
  },
});

export const LettersPlugin: Plugin = definePlugin({
  name: "letters",
  register: [Runs, ManyRuns, few, many],
});

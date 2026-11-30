import {
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineSystem,
  logger,
  type Optional,
  type Plugin,
  parallelQuery,
  read,
  screen,
  Update,
  u32,
} from "@icicle-engine/core";

/**
 * Each Slice of `chatter.voices` logs its first `n` and its count, and prints them on the screen; an Entity with `n` = `FAIL`
 * makes it log that and throw, one with `n` = `SLOW` makes it sleep 300 ms first.
 */
export const Voice: ComponentOf<{ n: number }> = defineComponent("chatter.Voice", { n: u32 });
export const FAIL = 1_000_000;
export const SLOW = 2_000_000;

const say = (id: string) =>
  defineSystem({
    id,
    on: Update,
    params: { log: logger() },
    run({ log }) {
      log.info(`${id} first`);
      // Both look like the tags that carry NaN and -0 from a Task Pool Worker.
      log.warn(`${id} second`, { "#": id, said: ["#NaN", "##", -0, "#-0"] });
    },
  });

const voices = defineSystem({
  id: "chatter.voices",
  on: Update,
  params: { q: parallelQuery([read(Voice)]), log: logger(), screen: screen() },
  run({ q, log, screen }) {
    let first: Optional<number>;
    let count = 0;
    q.forEach((v) => {
      if (v.n === FAIL) {
        log.error("failing");
        throw new Error(`voice ${v.n} failed`);
      }
      if (v.n === SLOW) Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 300);
      first ??= v.n;
      count++;
    });
    log.debug("voices", { first: first ?? -1, count });
    screen.print(`${first} of ${count}`, { key: `voice ${first}`, duration: null });
  },
});

/** Three Systems that only log and print and so conflict with nothing: two unsliced, one sliced over `Voice`. */
export const ChatterPlugin: Plugin = definePlugin({
  name: "chatter",
  register: [Voice, say("chatter.a"), voices, say("chatter.b")],
});

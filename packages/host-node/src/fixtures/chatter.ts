import {
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Field,
  logger,
  type Optional,
  type Plugin,
  query,
  read,
  system,
  Update,
  u32,
} from "@icicle-engine/core";

/**
 * Each Slice of `chatter.voices` logs its first `n` and its count; an Entity with `n` = `FAIL`
 * makes it log that and throw, one with `n` = `SLOW` makes it sleep 300 ms first.
 */
export const Voice: Component<{ n: Field<number> }> = component("chatter.Voice", 1, { n: u32 });
export const FAIL = 1_000_000;
export const SLOW = 2_000_000;

const say = (id: string) =>
  system(id, { log: logger() }, ({ log }) => {
    log.info(`${id} first`);
    log.warn(`${id} second`, { by: id });
  });

const voices = system(
  "chatter.voices",
  { q: query([read(Voice)]), log: logger() },
  ({ q, log }) => {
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
  },
  { parallel: "q" },
);

/** Three Systems that only log and so conflict with nothing: two unsliced, one sliced over `Voice`. */
export const ChatterPlugin: Plugin = definePlugin({
  name: "chatter",
  build: (app) =>
    void app
      .add(ComponentKind, Voice)
      .addSystems(Update, [say("chatter.a"), voices, say("chatter.b")]),
});

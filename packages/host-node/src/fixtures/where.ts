import { threadId } from "node:worker_threads";
import {
  type ComponentOf,
  commands,
  defineComponent,
  definePlugin,
  defineResource,
  defineSystem,
  type Entity,
  type Plugin,
  parallelQuery,
  type ResourceOf,
  read,
  resMut,
  SceneId,
  Startup,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

/** The thread that last ran the Slice holding this Entity; the main thread is 0. */
export const Where: ComponentOf<{ thread: number }> = defineComponent("where.Where", {
  thread: u32,
});

const record = defineSystem({
  id: "where.record",
  on: Update,
  params: { q: parallelQuery([write(Where)]) },
  run: ({ q }) =>
    q.forEach((w) => {
      w.thread = threadId;
    }),
});
const pinned = defineSystem({
  id: "where.pinned",
  on: Update,
  params: { q: parallelQuery([read(Where)]) },
  pinned: true,
  run() {},
});
/** Put on Entity 0 by every Slice of `where.last`: the first Entity of the Slice whose Commands replayed last. */
export const Last: ComponentOf<{ by: number }> = defineComponent("where.Last", { by: u32 });
const last = defineSystem({
  id: "where.last",
  on: Update,
  params: { q: parallelQuery([read(Where)]), cmd: commands() },
  run({ q, cmd }) {
    let first = true;
    q.forEach((_w, e) => {
      if (first) cmd.insert(0 as Entity, Last, { by: e });
      first = false;
    });
  },
});

/** The thread `where.whole` last ran on. */
export const Whole: ResourceOf<{ thread: number }> = defineResource("where.Whole", {
  thread: u32,
});
const whole = defineSystem({
  id: "where.whole",
  on: Update,
  params: { at: resMut(Whole) },
  run({ at }) {
    at.thread = threadId;
  },
});

/** The thread `where.named` ran on. */
export const Named: ResourceOf<{ thread: number }> = defineResource("where.Named", {
  thread: u32,
});
/** Not sliced: spawns an Entity named "named" through Commands. */
const named = defineSystem({
  id: "where.named",
  on: Startup,
  params: { at: resMut(Named), cmd: commands() },
  run({ at, cmd }) {
    at.thread = threadId;
    cmd.spawn([SceneId, "named"]);
  },
});

/** Records where each Slice of `where.record` ran and, through `where.last`, which Slice's Commands replayed last; `where.pinned` is Pinned and `where.whole`, not sliced, records where it ran. */
export const WherePlugin: Plugin = definePlugin({
  name: "where",
  register: [Where, Last, Whole, Named, named, record, pinned, whole, last],
});

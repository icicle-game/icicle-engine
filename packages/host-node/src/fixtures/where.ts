import { threadId } from "node:worker_threads";
import {
  type Component,
  ComponentKind,
  commands,
  component,
  definePlugin,
  type Entity,
  type Field,
  type Plugin,
  query,
  type Resource,
  ResourceKind,
  read,
  resMut,
  resource,
  SceneId,
  Startup,
  system,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

/** The thread that last ran the Slice holding this Entity; the main thread is 0. */
export const Where: Component<{ thread: Field<number> }> = component("where.Where", 1, {
  thread: u32,
});

const record = system(
  "where.record",
  { q: query([write(Where)]) },
  ({ q }) =>
    q.forEach((w) => {
      w.thread = threadId;
    }),
  { parallel: "q" },
);
const pinned = system("where.pinned", { q: query([read(Where)]) }, () => {}, {
  parallel: "q",
  pinned: true,
});
/** Put on Entity 0 by every Slice of `where.last`: the first Entity of the Slice whose Commands replayed last. */
export const Last: Component<{ by: Field<number> }> = component("where.Last", 1, { by: u32 });
const last = system(
  "where.last",
  { q: query([read(Where)]), cmd: commands() },
  ({ q, cmd }) => {
    let first = true;
    q.forEach((_w, e) => {
      if (first) cmd.insert(0 as Entity, Last, { by: e });
      first = false;
    });
  },
  { parallel: "q" },
);

/** The thread `where.whole` last ran on. */
export const Whole: Resource<{ thread: Field<number> }> = resource("where.Whole", 1, {
  thread: u32,
});
const whole = system("where.whole", { at: resMut(Whole) }, ({ at }) => {
  at.thread = threadId;
});

/** The thread `where.named` ran on. */
export const Named: Resource<{ thread: Field<number> }> = resource("where.Named", 1, {
  thread: u32,
});
/** Not sliced: spawns an Entity named "named" through Commands. */
const named = system("where.named", { at: resMut(Named), cmd: commands() }, ({ at, cmd }) => {
  at.thread = threadId;
  cmd.spawn([SceneId, "named"]);
});

/** Records where each Slice of `where.record` ran and, through `where.last`, which Slice's Commands replayed last; `where.pinned` is Pinned and `where.whole`, not sliced, records where it ran. */
export const WherePlugin: Plugin = definePlugin({
  name: "where",
  build: (app) =>
    void app
      .add(ComponentKind, Where)
      .add(ComponentKind, Last)
      .add(ResourceKind, Whole)
      .add(ResourceKind, Named)
      .addSystems(Startup, [named])
      .addSystems(Update, [record, pinned, whole, last]),
});

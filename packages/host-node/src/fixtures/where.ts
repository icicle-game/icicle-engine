import { threadId } from "node:worker_threads";
import {
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Field,
  type Plugin,
  query,
  read,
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
const whole = system("where.whole", { q: query([read(Where)]) }, () => {});

/** Records where each Slice of `where.record` ran; `where.pinned` is Pinned and `where.whole` is not sliced. */
export const WherePlugin: Plugin = definePlugin({
  name: "where",
  build: (app) => void app.add(ComponentKind, Where).addSystems(Update, [record, pinned, whole]),
});

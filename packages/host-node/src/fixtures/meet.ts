import { threadId } from "node:worker_threads";
import {
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Field,
  type Plugin,
  query,
  type Resource,
  ResourceKind,
  read,
  resMut,
  resource,
  system,
  Update,
  u32,
} from "@icicle-engine/core";

/** Spawn one: its words are where `meet.a` and `meet.b` count their arrivals. */
export const Meet: Component<{ arrived: Field<number> }> = component("meet.Meet", 1, {
  arrived: u32,
});

type Met = Resource<{ met: Field<number>; thread: Field<number> }>;
/** Whether `meet.a` saw `meet.b` arrive while it waited, and the thread it ran on (0 is the main one). */
export const MetA: Met = resource("meet.MetA", 1, { met: u32, thread: u32 });
export const MetB: Met = resource("meet.MetB", 1, { met: u32, thread: u32 });

/**
 * Counts itself in on the shared words and waits up to 10 s for the other System to do the same,
 * so `met` is 1 only when both ran at once. Both only read Meet, so they do not conflict.
 */
const arrive = (id: string, out: Met) =>
  system(id, { q: query([read(Meet)]), out: resMut(out) }, ({ q, out }) => {
    for (const chunk of q.chunks()) {
      const column = chunk.column(Meet);
      if (!column || chunk.length === 0) continue;
      const words = column.i32;
      const at = column.at.arrived as number;
      Atomics.add(words, at, 1);
      Atomics.notify(words, at);
      const until = Date.now() + 10_000;
      for (let seen = Atomics.load(words, at); seen < 2 && Date.now() < until; ) {
        Atomics.wait(words, at, seen, until - Date.now());
        seen = Atomics.load(words, at);
      }
      out.met = Atomics.load(words, at) >= 2 ? 1 : 0;
      out.thread = threadId;
      for (const finish = performance.now() + 20; performance.now() < finish; );
    }
  });

/** Two unsliced, unpinned Systems that meet only when they run at the same time on two threads. */
export const MeetPlugin: Plugin = definePlugin({
  name: "meet",
  build: (app) =>
    void app
      .add(ComponentKind, Meet)
      .add(ResourceKind, MetA)
      .add(ResourceKind, MetB)
      .addSystems(Update, [arrive("meet.a", MetA), arrive("meet.b", MetB)]),
});

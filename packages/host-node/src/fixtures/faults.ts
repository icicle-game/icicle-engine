import {
  type ComponentOf,
  commands,
  defineComponent,
  definePlugin,
  defineResource,
  defineSystem,
  defineTag,
  type Plugin,
  parallelQuery,
  query,
  type ResourceOf,
  read,
  resMut,
  type Tag,
  Update,
  u32,
} from "@icicle-engine/core";

/** What an Entity with `AppFault` or `TaskFault` makes go wrong, once. */
export const FaultKind = {
  /** An error thrown from a timer, outside any Step or task. */
  throwLater: 0,
  /** A Promise rejected with nothing to handle it. */
  reject: 1,
  /** The System throws an Error. */
  throw: 2,
  /** The System throws something that is not an Error. */
  throwNonError: 3,
  /** The thread ends: a browser Worker calls `close()`, a Node one exits. Only for Task Pool Workers. */
  exit: 4,
  /** Nothing goes wrong; the System just runs. */
  nothing: 5,
  /** The System fills the JS heap until the engine runs out of memory. Only for Task Pool Workers given a memory limit. */
  outOfMemory: 6,
} as const;

type Kind = (typeof FaultKind)[keyof typeof FaultKind];
type FaultComponent = ComponentOf<{ kind: number }>;

/** Goes wrong on the App Thread. */
export const AppFault: FaultComponent = defineComponent("faults.AppFault", { kind: u32 });
/** Goes wrong on a Task Pool Worker: its System is sliced. */
export const TaskFault: FaultComponent = defineComponent("faults.TaskFault", { kind: u32 });

function goWrong(kind: Kind, where: string): void {
  if (kind === FaultKind.throwLater) {
    setTimeout(() => {
      throw new Error(`thrown later on ${where}`);
    });
  } else if (kind === FaultKind.reject) {
    void Promise.reject(new Error(`rejected on ${where}`));
  } else if (kind === FaultKind.throw) {
    throw new Error(`thrown by a System on ${where}`);
  } else if (kind === FaultKind.nothing) {
    return;
  } else if (kind === FaultKind.outOfMemory) {
    const hoard: number[][] = [];
    for (;;) hoard.push(new Array(1024).fill(hoard.length));
  } else if (kind === FaultKind.exit) {
    const { close } = globalThis as { close?: () => void };
    if (close) close();
    else process.exit(1);
  } else {
    throw undefined;
  }
}

const onApp = defineSystem({
  id: "faults.app",
  on: Update,
  params: { q: query([read(AppFault)]), cmd: commands() },
  pinned: true,
  run: ({ q, cmd }) =>
    q.forEach((f, e) => {
      cmd.despawn(e);
      goWrong(f.kind as Kind, "the App Thread");
    }),
});

const onTask = defineSystem({
  id: "faults.task",
  on: Update,
  params: { q: parallelQuery([read(TaskFault)]), cmd: commands() },
  run: ({ q, cmd }) =>
    q.forEach((f, e) => {
      cmd.despawn(e);
      goWrong(f.kind as Kind, "a Task Pool Worker");
    }),
});

/** Each Entity with it makes `faults.slow`, which is not sliced, take half a second and count it in `Slowed`. */
export const SlowFault: Tag = defineTag("faults.SlowFault");
export const Slowed: ResourceOf<{ count: number }> = defineResource("faults.Slowed", {
  count: u32,
});

const slow = defineSystem({
  id: "faults.slow",
  on: Update,
  params: { q: query([read(SlowFault)]), slowed: resMut(Slowed) },
  run: ({ q, slowed }) =>
    q.forEach(() => {
      for (const until = Date.now() + 500; Date.now() < until; );
      slowed.count += 1;
    }),
});

/**
 * Goes wrong on demand: spawn an Entity with `AppFault` or `TaskFault` and step. Only `faults.task`
 * runs on the Task Pool, so it is the System that meets a dying Worker.
 */
export const FaultsPlugin: Plugin = definePlugin({
  name: "faults",
  register: [AppFault, TaskFault, onApp, onTask],
});

/** Adds `faults.slow`, after the faults' Systems. */
export const SlowFaultsPlugin: Plugin = definePlugin({
  name: "faults.slow",
  requires: [FaultsPlugin],
  register: [SlowFault, Slowed, slow],
});

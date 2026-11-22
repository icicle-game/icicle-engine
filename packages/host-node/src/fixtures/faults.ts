import {
  type Component,
  ComponentKind,
  commands,
  component,
  definePlugin,
  type Field,
  type Plugin,
  query,
  read,
  system,
  u32,
  Update,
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
} as const;

type Kind = (typeof FaultKind)[keyof typeof FaultKind];
type FaultComponent = Component<{ kind: Field<number> }>;

/** Goes wrong on the App Thread. */
export const AppFault: FaultComponent = component("faults.AppFault", 1, { kind: u32 });
/** Goes wrong on a Task Pool Worker: its System is sliced. */
export const TaskFault: FaultComponent = component("faults.TaskFault", 1, { kind: u32 });

function goWrong(kind: Kind, where: string): void {
  if (kind === FaultKind.throwLater) {
    setTimeout(() => {
      throw new Error(`thrown later on ${where}`);
    });
  } else if (kind === FaultKind.reject) {
    void Promise.reject(new Error(`rejected on ${where}`));
  } else if (kind === FaultKind.throw) {
    throw new Error(`thrown by a System on ${where}`);
  } else {
    throw undefined;
  }
}

const onApp = system(
  "faults.app",
  { q: query([read(AppFault)]), cmd: commands() },
  ({ q, cmd }) =>
    q.forEach((f, e) => {
      cmd.despawn(e);
      goWrong(f.kind as Kind, "the App Thread");
    }),
);

const onTask = system(
  "faults.task",
  { q: query([read(TaskFault)]), cmd: commands() },
  ({ q, cmd }) =>
    q.forEach((f, e) => {
      cmd.despawn(e);
      goWrong(f.kind as Kind, "a Task Pool Worker");
    }),
  { parallel: "q" },
);

/** Goes wrong on demand: spawn an Entity with `AppFault` or `TaskFault` and step. */
export const FaultsPlugin: Plugin = definePlugin({
  name: "faults",
  build: (app) =>
    void app
      .add(ComponentKind, AppFault)
      .add(ComponentKind, TaskFault)
      .addSystems(Update, [onApp, onTask]),
});

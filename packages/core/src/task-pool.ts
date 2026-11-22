import type { AssembleOptions, ExecutorChoice } from "./app.ts";
import { type CommandRecord, createCommandBuffer, type Pair } from "./commands.ts";
import { type AnyComponent, ComponentKind, type Entity } from "./component.ts";
import type { Message } from "./message.ts";
import type { PluginAddress, TaskWorker } from "./plugin.ts";
import type { BoundParams, System } from "./system.ts";
import type { WorldData, WorldLayout } from "./world.ts";

/** What a Task Pool Worker gets first: how to rebuild the App, and the hashes the rebuild must match. */
export interface TaskPoolInit {
  readonly roots: readonly (PluginAddress | string)[];
  readonly options: AssembleOptions;
  readonly executor: ExecutorChoice;
  readonly registryHash: string;
  readonly scheduleHash: string;
}

export interface InitMessage extends TaskPoolInit {
  readonly type: "init";
  /** One Int32: Workers still running the current task. */
  readonly control: SharedArrayBuffer;
  /** Where the Worker writes each task's result. */
  readonly result: SharedArrayBuffer;
  /** Where the Worker writes why its thread ended: a length word, then UTF-8. */
  readonly death: SharedArrayBuffer;
}

/** Runs slices [from, to) of the System at `position` in the Schedule. */
export interface RunMessage {
  readonly type: "run";
  /** Pages this Worker has not got yet, in allocation order. */
  readonly pages: readonly ArrayBufferLike[];
  readonly layout: WorldLayout;
  readonly schedule: string;
  readonly position: number;
  readonly tick: number;
  readonly lastRuns: Readonly<Record<string, number | undefined>>;
  readonly from: number;
  readonly to: number;
}

/** A Component as its registered id, with its value. */
type EncodedPair = readonly [string, unknown?];
export type EncodedRecord =
  | readonly ["spawn", readonly EncodedPair[]]
  | readonly ["insert", Entity, EncodedPair]
  | readonly ["remove", Entity, string]
  | readonly ["despawn", Entity];

/** What one slice recorded: each Commands buffer's records, and Message writes in order. */
export interface SliceResult {
  readonly commands: readonly (readonly EncodedRecord[])[];
  readonly messages: readonly (readonly [string, unknown])[];
}

/** Bytes of each Worker's result buffer, after a status word and a length word. */
export const RESULT_BYTES: number = 4 * 2 ** 20;
export const OK = 1;
export const FAILED = 2;
/** Bytes of each Worker's death buffer, after its length word. */
export const DEATH_BYTES = 1024;

/** JSON keeps every number bit-exact: -0, NaN and the infinities are tagged. */
export const numberReplacer = (_key: string, v: unknown): unknown =>
  typeof v === "number" && (!Number.isFinite(v) || Object.is(v, -0))
    ? { "#": Object.is(v, -0) ? "-0" : String(v) }
    : v;
const numberReviver = (_key: string, v: unknown): unknown =>
  v !== null && typeof v === "object" && typeof (v as { "#"?: unknown })["#"] === "string"
    ? Number((v as { "#": string })["#"])
    : v;

export function encodeRecord(record: CommandRecord): EncodedRecord {
  const pair = ([c, value]: Pair): EncodedPair => {
    if (c.object) {
      throw new Error(
        `Object Component "${c.id}" cannot pass through Commands on the Task Pool; declare the System pinned.`,
      );
    }
    return value === undefined ? [c.id] : [c.id, value];
  };
  if (record[0] === "spawn") return ["spawn", record[1].map(pair)];
  if (record[0] === "insert") return ["insert", record[1], pair(record[2])];
  if (record[0] === "remove") return ["remove", record[1], record[2].id];
  return record;
}

export interface TaskPool {
  /** Resolves once every Worker rebuilt the App and matched its hashes. */
  readonly ready: Promise<void>;
  /**
   * Runs slices [0, count) of the System on the Workers, blocking until all finish, then adds
   * their Commands to `params.commands` and writes their Messages, in slice order.
   */
  run(
    world: WorldData,
    schedule: string,
    position: number,
    system: System,
    params: BoundParams,
    count: number,
  ): void;
  terminate(): void;
}

/** Starts `size` Workers with `spawn`; each rebuilds the App from `init`. */
export function createTaskPool(
  spawn: () => TaskWorker,
  size: number,
  init: TaskPoolInit,
): TaskPool {
  const control = new Int32Array(new SharedArrayBuffer(4));
  const workers = Array.from({ length: size }, (_, i) => {
    const worker = spawn();
    const result = new SharedArrayBuffer(8 + RESULT_BYTES);
    const death = new SharedArrayBuffer(4 + DEATH_BYTES);
    const ready = new Promise<void>((resolve, reject) => {
      worker.onMessage((message) => {
        const m = message as { type: string; message?: string };
        if (m.type === "ready") resolve();
        else if (m.type === "error")
          reject(new Error(`A Task Pool Worker could not start: ${m.message}`));
      });
    });
    const message: InitMessage = { type: "init", ...init, control: control.buffer, result, death };
    worker.postMessage(message);
    const status = new Int32Array(result, 0, 1);
    return { worker, n: i + 1, result, status, death: new Int32Array(death), ready, pages: 0 };
  });
  // Neither delivered this task's result nor died.
  const busy = (w: (typeof workers)[number]) =>
    Atomics.load(w.status, 0) === 0 && Atomics.load(w.death, 0) === 0;
  const ready = Promise.all(workers.map((w) => w.ready)).then(() => {});
  // An App that is never started never awaits this.
  ready.catch(() => {});

  let components: Map<string, AnyComponent> | undefined;
  const decoder = new TextDecoder();
  return {
    ready,
    run(world, schedule, position, system, params, count) {
      components ??= new Map(world.registry.entries(ComponentKind).map((e) => [e.id, e.value]));
      const layout = world.layout();
      const lastRuns = params.lastRuns();
      Atomics.store(control, 0, size);
      workers.forEach((w, i) => {
        const message: RunMessage = {
          type: "run",
          pages: world.pageBuffers(w.pages),
          layout,
          schedule,
          position,
          tick: world.tick,
          lastRuns,
          from: Math.floor((i * count) / size),
          to: Math.floor(((i + 1) * count) / size),
        };
        w.pages = layout.pages;
        Atomics.store(w.status, 0, 0);
        w.worker.postMessage(message);
      });
      // A Worker changes the count and wakes this wait once it delivered its result or wrote why it
      // died, so the healthy path needs no timeout.
      // shortcut: a thread killed without running its exit hooks (out of memory) still blocks this
      // forever; add a timed wait and a liveness probe if a Host ever reports such deaths.
      for (
        let left = Atomics.load(control, 0);
        workers.some(busy);
        left = Atomics.load(control, 0)
      ) {
        Atomics.wait(control, 0, left);
      }
      // Only a Worker that died before delivering fails this Step; one that died after fails the next.
      const died = workers.find((w) => Atomics.load(w.status, 0) === 0);
      if (died) {
        const { buffer } = died.death;
        const why = decoder.decode(new Uint8Array(buffer, 4, died.death[0]).slice());
        throw new Error(`System "${system.id}" failed: Task Pool Worker ${died.n} died: ${why}`);
      }

      const messages = new Map<string, Message>();
      for (const p of Object.values(system.params)) {
        if ("type" in p && p.type === "messages" && p.write) messages.set(p.message.id, p.message);
      }
      const component = (id: string) => components?.get(id) as AnyComponent;
      const pair = ([id, value]: EncodedPair): Pair => [component(id), value];
      for (const { n, result } of workers) {
        const [status, length] = new Int32Array(result, 0, 2) as unknown as [number, number];
        // TextDecoder does not take views of shared memory.
        const text = decoder.decode(new Uint8Array(result, 8, length).slice());
        if (status !== OK) {
          throw new Error(`System "${system.id}" failed on Task Pool Worker ${n}: ${text}`);
        }
        for (const slice of JSON.parse(text, numberReviver) as SliceResult[]) {
          for (const records of slice.commands) {
            const buffer = createCommandBuffer();
            // Recording again numbers temporary Entities as the Worker did.
            const untyped = buffer as unknown as {
              spawn(...inits: Pair[]): void;
              insert(e: Entity, ...init: Pair): void;
            };
            for (const r of records) {
              if (r[0] === "spawn") untyped.spawn(...r[1].map(pair));
              else if (r[0] === "insert") untyped.insert(r[1], ...pair(r[2]));
              else if (r[0] === "remove") buffer.remove(r[1], component(r[2]));
              else buffer.despawn(r[1]);
            }
            params.commands.push(buffer);
          }
          for (const [id, value] of slice.messages) {
            world.messages.write(messages.get(id) as Message, value);
          }
        }
      }
    },
    terminate() {
      for (const { worker } of workers) worker.terminate();
    },
  };
}

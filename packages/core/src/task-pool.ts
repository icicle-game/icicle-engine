import type { Optional } from "@icicle-engine/types";
import type { AssembleOptions, ExecutorChoice } from "./app.ts";
import {
  type CommandBuffer,
  type CommandRecord,
  createWordCommands,
  encoderOf,
  type Pair,
  Recorded,
} from "./commands.ts";
import { type AnyComponent, ComponentKind, type Entity } from "./component.ts";
import type { Message } from "./message.ts";
import type { PluginAddress, TaskWorker } from "./plugin.ts";
import type { JsonValue, StepProfileSpan } from "./protocol-client.ts";
import type { BoundParams, LogRecords, System, Window } from "./system.ts";
import type { WorldData } from "./world.ts";

/** What a Task Pool Worker gets first: how to rebuild the App, and the hashes the rebuild must match. */
export interface TaskPoolInit {
  readonly roots: readonly (PluginAddress | string)[];
  readonly options: AssembleOptions;
  readonly executor: ExecutorChoice;
  readonly registryHash: string;
  readonly scheduleHash: string;
  readonly profileTimeOrigin?: number;
  /** What the Pages are in, and each Worker's own part of it. */
  readonly memory?: WebAssembly.Memory;
  readonly threads?: readonly number[];
}

/** Where a Task Pool Worker's death is written: by its own thread as it ends, or by one that saw it end. */
export interface TaskWorkerLifeline {
  /** One Int32 counting tasks delivered and Workers died; each change wakes the App Thread. */
  readonly control: SharedArrayBuffer;
  /** Why the Worker's thread ended: a length word, then UTF-8. */
  readonly death: SharedArrayBuffer;
}

export interface InitMessage extends TaskPoolInit, TaskWorkerLifeline {
  readonly type: "init";
  /** Where the Worker writes each task's result, by the lane the task names. */
  readonly results: readonly SharedArrayBuffer[];
  readonly thread?: Optional<number>;
  /** Where tasks are written that need no message of their own. */
  readonly mail: SharedArrayBuffer;
}

/**
 * A Worker that has run a task waits a while for the next here, as a message costs far more. Two
 * Int32, how many tasks it was given and whether it waits, then a letter for each task it can hold:
 * Float64, LETTER of them.
 */
export const GIVEN = 0;
export const WAITS = 1;
export const LETTER = 64;
export const MAIL_HEADER_BYTES = 8;
/** A task's letter holds these, then each Query's previous run, NaN for none, then each window's two ends. */
export const KIND = 0;
export const SCHEDULE = 1;
export const POSITION = 2;
export const TICK = 3;
export const FROM = 4;
export const TO = 5;
export const LANE = 6;
/** 1 when the layout it was last sent is another by now. */
export const RELAID = 7;
export const LISTS = 8;
/** What a letter's KIND says: the task is in a message, or in the letter. */
export const IN_MESSAGE = 0;
export const IN_LETTER = 1;
/** How often a thread looks before it waits asleep, which takes longer to end. */
const SPINS = 1000;
const pause = (Atomics as { pause?: (n?: number) => void }).pause ?? (() => {});
/** Looks for another value than `seen` for a while; whether there was one. */
export function spin(words: Int32Array, at: number, seen: number): boolean {
  for (let i = 0; i < SPINS; i++) {
    if (Atomics.load(words, at) !== seen) return true;
    pause();
  }
  return false;
}

/** Runs Slices [from, to) of the System at `position` in the Schedule, or all of it when it is not sliced. */
export interface RunMessage {
  readonly type: "run";
  /** Pages this Worker has not got yet, in allocation order. */
  readonly pages?: readonly ArrayBufferLike[];
  /** Only when it changed since this Worker's last task; it stays as it is until this task ended. */
  readonly layout?: Float64Array;
  readonly schedule: string;
  readonly position: number;
  readonly tick: number;
  readonly lastRuns: Readonly<Record<string, Optional<number>>>;
  /** Each Message reader's window by parameter name. */
  readonly windows: Readonly<Record<string, Window>>;
  readonly from: number;
  readonly to: number;
  /** The result buffer to write to. */
  readonly lane: number;
  /** What letters call the Schedule. */
  readonly scheduleNumber: number;
  /** How many tasks it was given before. */
  readonly task: number;
}

/** Tells a Worker that there is a letter. */
export interface WakeMessage {
  readonly type: "wake";
}

/** Tasks a Worker holds at once: the one it runs and the next, so it never waits for the App Thread between them. */
export const LANES = 2;

/** A Component as its registered id, with its value. */
type EncodedPair = readonly [string, unknown?];
export type EncodedRecord =
  | readonly ["spawn", readonly EncodedPair[]]
  | readonly ["insert", Entity, EncodedPair]
  | readonly ["remove", Entity, string]
  | readonly ["despawn", Entity];

/** What one slice recorded: Message writes in order, the Message readers it iterated, and its log records. */
export interface SliceResult {
  /** Commands buffers of all the task's Slices, with the first: how many words follow the result, temporary Entities, records without words. */
  readonly words?: readonly (readonly [number, number, readonly EncodedRecord[]])[];
  readonly messages: readonly (readonly [string, unknown])[];
  readonly read: readonly string[];
  readonly logs: LogRecords;
}

/** What a task that failed returns: why, and the log records of the Slices it ran, by Slice. */
interface TaskFailure {
  readonly error: string;
  readonly logs: readonly LogRecords[];
}

/** Result header: status word, length word, then two Float64 timestamps when profiling. */
export const RESULT_HEADER_BYTES = 24;
/** Bytes the encoded Slice results may grow to; a result buffer reserves that much address space, not memory. */
export const RESULT_BYTES: number = 2 ** 26;
/** Bytes a result buffer starts with for them. */
const FIRST_RESULT_BYTES = 2 ** 16;
export const OK = 1;
export const FAILED = 2;
/** Bytes of each Worker's death buffer, after its length word. */
const DEATH_BYTES = 1024;

/**
 * What a Worker hands back, 0 for a Slice that recorded nothing, as JSON that keeps every value:
 * numbers JSON lacks are tagged strings, and a string that would look tagged is tagged itself.
 */
export const encodeResult = (result: readonly (SliceResult | 0)[] | TaskFailure): string =>
  JSON.stringify(result, (_key, v: unknown) =>
    typeof v === "number" && (!Number.isFinite(v) || Object.is(v, -0))
      ? `#${Object.is(v, -0) ? "-0" : v}`
      : typeof v === "string" && v.startsWith("#")
        ? `#${v}`
        : v,
  );
const untag = (_key: string, v: unknown): unknown =>
  typeof v !== "string" || !v.startsWith("#")
    ? v
    : v.startsWith("##")
      ? v.slice(1)
      : Number(v.slice(1));
/** A reviver costs more than the parse, so only text with what may be a tagged string gets it. */
const decodeResult = (text: string): unknown =>
  JSON.parse(text, text.includes('"#') ? untag : undefined);

const encoder = new TextEncoder();

/**
 * Records why a Task Pool Worker's thread ended and wakes the App Thread waiting for it; only the
 * first reason counts. Any thread may call it: the dying Worker or one that saw it end.
 */
export function taskWorkerDied(lifeline: TaskWorkerLifeline, reason: string): void {
  const length = new Int32Array(lifeline.death, 0, 1);
  if (Atomics.load(length, 0) !== 0) return;
  // Browsers' encodeInto refuses shared memory.
  const bytes = encoder.encode(reason || "unknown").subarray(0, DEATH_BYTES);
  new Uint8Array(lifeline.death, 4).set(bytes);
  Atomics.store(length, 0, bytes.length);
  const control = new Int32Array(lifeline.control);
  Atomics.add(control, 0, 1);
  Atomics.notify(control, 0);
}

export function encodeRecord(record: CommandRecord): EncodedRecord {
  const pair = ([c, value]: Pair): EncodedPair => {
    if (c.object && !c.serialize) {
      throw new Error(
        `Object Component "${c.id}" cannot pass through Commands on the Task Pool; declare the System pinned.`,
      );
    }
    if (c.object) return [c.id, c.serialize?.save(value)];
    if (value instanceof Recorded) {
      const { words, at, encoder } = value;
      return [c.id, [...words.u32.subarray(at, at + encoder.stride)]];
    }
    return value === undefined ? [c.id] : [c.id, value];
  };
  if (record[0] === "spawn") return ["spawn", record[1].map(pair)];
  if (record[0] === "insert") return ["insert", record[1], pair(record[2])];
  if (record[0] === "remove") return ["remove", record[1], record[2].id];
  return record;
}

/** What one Slice recorded, back on the App Thread: its Commands, Message writes in order, the Message readers it iterated, and its log records. */
export interface TaskSlice {
  readonly commands: readonly CommandBuffer[];
  readonly messages: readonly (readonly [Message, unknown])[];
  readonly read: readonly string[];
  readonly logs: LogRecords;
}

/** Slices [from, to) of a System Run, or the whole of an unsliced one, for one Worker. */
export interface Task {
  readonly schedule: string;
  readonly position: number;
  readonly system: System;
  readonly params: BoundParams;
  readonly tick: number;
  readonly from: number;
  readonly to: number;
  /**
   * Takes what each Slice recorded, in Slice order, undefined for one that recorded nothing; one
   * entry for an unsliced System, none when no Slice recorded anything.
   */
  done(slices: readonly Optional<TaskSlice>[], timing?: TaskTiming): void;
  /** Takes the log records of the Slices a failed task ran, in Slice order, the one that threw last. */
  failed(logs: readonly LogRecords[]): void;
}

export type TaskTiming = Pick<StepProfileSpan, "startMs" | "endMs"> & { thread: number };

export interface TaskPool {
  /** Resolves once every Worker rebuilt the App and matched its hashes. */
  readonly ready: Promise<void>;
  /** Queues the task; the first Worker free since the last poll or idle takes it. Never blocks. */
  submit(world: WorldData, task: Task): void;
  /** Workers without a task. */
  idle(): number;
  /**
   * Hands each delivered task's result to its `done`; with `wait`, first blocks until one is
   * delivered, unless none is out. Throws once a task failed or its Worker died; settle() then.
   */
  poll(wait: boolean): void;
  /**
   * Waits for every task out to end, dropping their results, the queued tasks and any failure;
   * never throws. A failed Step calls it, so no Worker writes the Pages after the Step failed.
   */
  settle(): void;
  terminate(): void;
}

/** Starts `size` Workers with `spawn`; each rebuilds the App from `init`. */
export function createTaskPool(
  spawn: (lifeline: TaskWorkerLifeline) => TaskWorker,
  size: number,
  init: TaskPoolInit,
): TaskPool {
  const control = new Int32Array(new SharedArrayBuffer(4));
  const workers = Array.from({ length: size }, (_, i) => {
    const results = Array.from(
      { length: LANES },
      () =>
        new SharedArrayBuffer(RESULT_HEADER_BYTES + FIRST_RESULT_BYTES, {
          maxByteLength: RESULT_HEADER_BYTES + RESULT_BYTES,
        }),
    );
    const death = new SharedArrayBuffer(4 + DEATH_BYTES);
    const mail = new SharedArrayBuffer(MAIL_HEADER_BYTES + LANES * LETTER * 8);
    const worker = spawn({ control: control.buffer, death });
    const ready = new Promise<void>((resolve, reject) => {
      worker.onMessage((message) => {
        const m = message as { type: string; message?: string; stack?: string };
        if (m.type === "ready") resolve();
        else if (m.type === "error") {
          const error = new Error(`A Task Pool Worker could not start: ${m.message}`);
          // Where the Worker threw, not where it is reported here.
          if (m.stack) error.stack = `Error: ${error.message}\nIn the Worker: ${m.stack}`;
          reject(error);
        }
      });
    });
    const message: InitMessage = {
      type: "init",
      ...init,
      control: control.buffer,
      results,
      death,
      thread: init.threads?.[i],
      mail,
    };
    worker.postMessage(message);
    const lanes = results.map((result) => ({
      result,
      head: new Int32Array(result, 0, 2),
      clock: init.profileTimeOrigin === undefined ? undefined : new Float64Array(result, 8, 2),
    }));
    const fixed = {
      worker,
      n: i + 1,
      lanes,
      death: new Int32Array(death),
      ready,
      mail: new Int32Array(mail, 0, 2),
      letters: Array.from(
        { length: LANES },
        (_, k) => new Float64Array(mail, MAIL_HEADER_BYTES + k * LETTER * 8, LETTER),
      ),
      /** The Schedules whose numbers it knows. */
      schedules: new Set<string>(),
    };
    /** Tasks given and not yet harvested, in the order the Worker runs them. */
    const out: { task: Task; lane: (typeof lanes)[number] }[] = [];
    const sent = undefined as Optional<Float64Array>;
    return { ...fixed, pages: 0, structure: -1, sent, out };
  });
  type Slot = (typeof workers)[number];
  // Neither delivered the result of its oldest task nor died.
  const busy = (w: Slot) =>
    w.out.length > 0 &&
    Atomics.load(w.out[0]?.lane.head as Int32Array, 0) === 0 &&
    Atomics.load(w.death, 0) === 0;
  const ready = Promise.all(workers.map((w) => w.ready)).then(() => {});
  // An App that is never started never awaits this.
  ready.catch(() => {});

  let world: Optional<WorldData>;
  let components: Optional<Map<string, AnyComponent>>;
  let layout: Optional<{ structure: number; words: Float64Array }>;
  const queue: Task[] = [];
  /** What letters call the Schedules. */
  const scheduleNumbers = new Map<string, number>();
  let failure: Optional<Error>;
  const decoder = new TextDecoder();

  /** Gives queued tasks to Workers without one first, then a next one to each busy Worker. */
  const dispatch = (on: WorldData) => {
    for (let depth = 1; depth <= LANES; depth++) {
      for (const w of workers) if (w.out.length < depth && !give(on, w)) return;
    }
  };
  /** Gives the Worker the first queued task; returns whether there was one. */
  const give = (on: WorldData, w: Slot): boolean => {
    const task = queue.shift();
    if (!task) return false;
    const { structure } = on;
    const fresh = w.structure !== structure;
    if (fresh && layout?.structure !== structure) {
      // A Worker with a task out may be reading the last one, or be about to.
      const unread = workers.every(({ out }) => out.length === 0);
      layout = { structure, words: on.layout(unread ? layout?.words : undefined) };
    }
    const pages = fresh ? on.pageBuffers(w.pages) : [];
    const free = w.lanes.findIndex((l) => !w.out.some((o) => o.lane === l));
    const lane = w.lanes[free] as Slot["lanes"][number];
    const { params } = task;
    const lastRuns = params.lastRuns();
    const windows = params.windows();
    let number = scheduleNumbers.get(task.schedule);
    if (number === undefined) {
      number = scheduleNumbers.size;
      scheduleNumbers.set(task.schedule, number);
    }
    const given = w.mail[GIVEN] as number;
    const letter = w.letters[given & (LANES - 1)] as Float64Array;
    const relaid = fresh && layout;
    const runs = Object.values(lastRuns);
    const ends = Object.values(windows);
    const lettered =
      pages.length === 0 &&
      w.schedules.has(task.schedule) &&
      !(relaid && w.sent !== relaid.words) &&
      LISTS + runs.length + ends.length * 2 <= LETTER;
    letter[KIND] = lettered ? IN_LETTER : IN_MESSAGE;
    if (lettered) {
      letter[SCHEDULE] = number;
      letter[POSITION] = task.position;
      letter[TICK] = task.tick;
      letter[FROM] = task.from;
      letter[TO] = task.to;
      letter[LANE] = free;
      letter[RELAID] = relaid ? 1 : 0;
      let at = LISTS;
      for (const run of runs) letter[at++] = run ?? NaN;
      for (const [from, to] of ends) {
        letter[at++] = from;
        letter[at++] = to;
      }
    }
    w.pages += pages.length;
    w.structure = structure;
    w.out.push({ task, lane });
    Atomics.store(lane.head, 0, 0);
    Atomics.store(w.mail, GIVEN, (given + 1) | 0);
    if (!lettered) {
      w.schedules.add(task.schedule);
      if (relaid) w.sent = relaid.words;
      const message: RunMessage = {
        type: "run",
        ...(pages.length > 0 && { pages }),
        ...(relaid && { layout: relaid.words }),
        schedule: task.schedule,
        position: task.position,
        tick: task.tick,
        lastRuns,
        windows,
        from: task.from,
        to: task.to,
        lane: free,
        scheduleNumber: number,
        task: given,
      };
      w.worker.postMessage(message);
    }
    // It looks once more after it said that it waits no longer.
    if (Atomics.load(w.mail, WAITS) === 1) Atomics.notify(w.mail, GIVEN);
    else if (lettered) w.worker.postMessage({ type: "wake" } satisfies WakeMessage);
    return true;
  };

  const decode = (task: Task, text: string, tail: Uint32Array): Optional<TaskSlice>[] => {
    let tailAt = 0;
    if (text === "") return [];
    const messages = new Map<string, Message>();
    for (const p of Object.values(task.system.params)) {
      if ("type" in p && p.type === "messages" && p.write) messages.set(p.message.id, p.message);
    }
    const component = (id: string) => components?.get(id) as AnyComponent;
    const pair = ([id, value]: EncodedPair): Pair => {
      const c = component(id);
      if (c.object) return [c, c.serialize?.load(value as JsonValue)];
      const info = (world as WorldData).infoFor(c);
      if (value === undefined || !info || !Array.isArray(value)) return [c, value];
      const u32 = Uint32Array.from(value as number[]);
      const words = {
        u32,
        f32: new Float32Array(u32.buffer),
        i32: new Int32Array(u32.buffer),
      };
      return [c, new Recorded(words, 0, encoderOf(info))];
    };
    const record = (r: EncodedRecord): CommandRecord => {
      if (r[0] === "spawn") return ["spawn", r[1].map(pair)];
      if (r[0] === "insert") return ["insert", r[1], pair(r[2])];
      if (r[0] === "remove") return ["remove", r[1], component(r[2])];
      return r;
    };
    const slices = decodeResult(text) as (SliceResult | 0)[];
    const decoded = (slice: SliceResult): TaskSlice => ({
      commands: (slice.words ?? []).map(([used, spawned, side]) => {
        const u32 = tail.slice(tailAt, tailAt + used);
        tailAt += used;
        const words = {
          u32,
          f32: new Float32Array(u32.buffer),
          i32: new Int32Array(u32.buffer),
        };
        return createWordCommands(world as WorldData, {
          words,
          used,
          spawned,
          side: side.map(record),
        });
      }),
      messages: slice.messages.map(([id, value]) => [messages.get(id) as Message, value] as const),
      read: slice.read,
      logs: slice.logs,
    });
    return slices.map((slice) => (slice === 0 ? undefined : decoded(slice)));
  };

  /** Takes every delivered result, then gives out queued tasks; returns whether any task ended. */
  const harvest = (): boolean => {
    let ended = false;
    for (const w of workers) {
      // A Worker delivers in the order it got its tasks; a dead one fails each that is left.
      while (w.out.length > 0 && !busy(w)) harvestOne(w);
    }
    if (!failure && world) dispatch(world);
    return ended;

    function harvestOne(w: Slot): void {
      const { task, lane } = w.out.shift() as Slot["out"][number];
      ended = true;
      const [status, length] = lane.head as unknown as [number, number];
      if (status === 0) {
        // Only a Worker that died before delivering fails its task; one that died after fails its next.
        const why = decoder.decode(new Uint8Array(w.death.buffer, 4, w.death[0]).slice());
        failure ??= new Error(
          `System "${task.system.id}" failed: Task Pool Worker ${w.n} died: ${why}`,
        );
        return;
      }
      // TextDecoder does not take views of shared memory.
      const text = decoder.decode(new Uint8Array(lane.result, RESULT_HEADER_BYTES, length).slice());
      if (status !== OK) {
        const { error, logs } = decodeResult(text) as TaskFailure;
        failure ??= new Error(
          `System "${task.system.id}" failed on Task Pool Worker ${w.n}: ${error}`,
        );
        task.failed(logs);
        // It may have failed before it had taken the layout.
        w.structure = -1;
        w.sent = undefined;
      } else {
        // Even once a task failed, so the log keeps what its Slices wrote.
        const startMs = lane.clock?.[0];
        const timing =
          startMs === undefined || Number.isNaN(startMs)
            ? undefined
            : { thread: w.n, startMs, endMs: lane.clock?.[1] as number };
        const at = RESULT_HEADER_BYTES + Math.ceil(length / 4) * 4;
        const tail = new Uint32Array(lane.result, at, (lane.result.byteLength - at) >> 2);
        task.done(decode(task, text, tail), timing);
      }
    }
  };

  const settle = () => {
    queue.length = 0;
    for (const w of workers) {
      // A Worker changes the count and wakes this wait once it delivered its result or wrote why it
      // died; for a thread killed before it could write, the Host's thread that saw it end writes.
      // So the healthy path needs no timeout.
      for (
        let seen = Atomics.load(control, 0);
        w.out.some(({ lane }) => Atomics.load(lane.head, 0) === 0) &&
        Atomics.load(w.death, 0) === 0;
        seen = Atomics.load(control, 0)
      ) {
        Atomics.wait(control, 0, seen);
      }
    }
    // Every task out has ended: hand on their log records; none is queued to dispatch.
    harvest();
    failure = undefined;
  };

  return {
    ready,
    submit(on, task) {
      world = on;
      components ??= new Map(on.registry.entries(ComponentKind).map((e) => [e.id, e.value]));
      queue.push(task);
      // No harvest: Workers free up only at poll and idle, so tasks submitted together spread out.
      if (!failure) dispatch(on);
    },
    idle() {
      harvest();
      return workers.filter((w) => w.out.length === 0).length;
    },
    poll(wait) {
      for (let seen = Atomics.load(control, 0); ; seen = Atomics.load(control, 0)) {
        if (harvest() || failure || !wait || !workers.some((w) => w.out.length > 0)) break;
        if (!spin(control, 0, seen)) Atomics.wait(control, 0, seen);
      }
      if (failure) throw failure;
    },
    settle,
    terminate() {
      for (const { worker } of workers) worker.terminate();
    },
  };
}

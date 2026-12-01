import type { Optional } from "@icicle-engine/types";
import { assemble, makeRegistryReport } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/app.ts";
import type { WordCommands } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/commands.ts";
import { createKernels } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/kernels.ts";
import { importPlugin, type TaskPort } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/plugin.ts";
import type { Slice } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/query.ts";
import type { FrozenSchedule } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/schedule.ts";
import {
  type BoundParams,
  bindParams,
  type LogRecords,
  type System,
  type Window,
} from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/system.ts";
import {
  type EncodedRecord,
  encodeRecord,
  encodeResult,
  FAILED,
  FROM,
  GIVEN,
  IN_LETTER,
  IN_MESSAGE,
  type InitMessage,
  KIND,
  LANE,
  LANES,
  LETTER,
  LISTS,
  MAIL_HEADER_BYTES,
  OK,
  POSITION,
  RELAID,
  RESULT_HEADER_BYTES,
  type RunMessage,
  SCHEDULE,
  type SliceResult,
  spin,
  TICK,
  TO,
  taskWorkerDied,
  WAITS,
  type WakeMessage,
} from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/task-pool.ts";
import { createWorld, type WorldData } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/world.ts";

interface Served {
  readonly schedules: readonly FrozenSchedule[];
  readonly world: WorldData;
  readonly pages: ArrayBufferLike[];
  readonly bound: Map<
    string,
    { system: System; params: BoundParams; written: [string, unknown][] }
  >;
  readonly control: Int32Array;
  readonly results: readonly SharedArrayBuffer[];
  readonly now?: () => number;
  readonly death: SharedArrayBuffer;
  readonly mail: Int32Array;
  readonly letters: readonly Float64Array[];
  /** How many tasks it has run. */
  ran: number;
  /** The Schedules by what letters call them, and the layout it was last sent. */
  readonly scheduleNames: string[];
  layout: Optional<Float64Array>;
  /** Where a message has it go on, once the thread did what else there was. */
  readonly rest: MessagePort;
  /** Set once the thread is ending. */
  dead?: true;
}

/**
 * Serves a Task Pool Worker on this thread: rebuilds the App it is sent, then runs its Systems,
 * one task at a time. The Host's Worker entry calls the returned function as the thread ends,
 * with why, so the App Thread fails its Step instead of waiting for this Worker forever.
 * The Host may pass the Worker's monotonic clock and epoch time origin to record task spans.
 */
export function serveTaskWorker(
  port: TaskPort,
  timer?: Pick<Performance, "now" | "timeOrigin">,
): (reason: string) => void {
  let served: Optional<Served>;
  port.onMessage((message) => {
    const m = message as InitMessage | RunMessage | WakeMessage;
    if (m.type === "init") {
      rebuild(m, timer).then(
        (s) => {
          served = s;
          port.postMessage({ type: "ready" });
        },
        (e: unknown) =>
          port.postMessage({
            type: "error",
            message: (e as Error).message ?? e,
            stack: (e as Error).stack,
          }),
      );
    } else {
      const s = served as Served;
      if (m.type === "run") {
        s.scheduleNames[m.scheduleNumber] = m.schedule;
        if (m.layout) s.layout = m.layout;
        s.ran = (s.ran + 1) | 0;
        run(s, m);
      }
      serveLetters(s);
    }
  });
  return (reason) => {
    if (!served || served.dead) return;
    served.dead = true;
    // Not the result buffer: the App Thread may still be reading the last task's result.
    taskWorkerDied(
      { control: served.control.buffer as SharedArrayBuffer, death: served.death },
      reason,
    );
  };
}

/** How long it waits for a letter asleep, in milliseconds. */
const NAP = 50;
/** After how many tasks it lets the thread do what else there is, such as end on a rejection, at the next chance or at once. */
const STINT = 4;
const LONG_STINT = 64;

/** Runs the tasks in letters, until none came for a while or the next is in a message. */
function serveLetters(s: Served): void {
  const { mail } = s;
  let rests = false;
  for (let stay = true; stay; ) {
    Atomics.store(mail, WAITS, 1);
    for (let tasks = 0; ; ) {
      const given = Atomics.load(mail, GIVEN);
      if (given !== s.ran) {
        const letter = s.letters[s.ran & (LANES - 1)] as Float64Array;
        if (letter[KIND] === IN_MESSAGE) break;
        rests = tasks === LONG_STINT;
        if (rests) break;
        tasks++;
        s.ran = (s.ran + 1) | 0;
        run(s, opened(s, letter));
        continue;
      }
      if (spin(mail, GIVEN, given)) continue;
      rests = tasks >= STINT;
      if (rests || Atomics.wait(mail, GIVEN, given, NAP) === "timed-out") break;
    }
    Atomics.store(mail, WAITS, 0);
    if (rests) { const pend = Atomics.load(mail, GIVEN) !== s.ran;
      for (const t = performance.now() + +(process.env.DELAY ?? 0) / 1000; performance.now() < t; );
      if (pend && process.env.TRACE) (globalThis as any).fsw(`rest with a letter pending; given-ran=${Atomics.load(mail, GIVEN) - s.ran} next KIND=${s.letters[(s.ran+1)&1]![KIND]}\n`);
      s.rest.postMessage(0);
      return;
    }
    // One may have been given meanwhile, by a thread that took this one to wait still.
    const given = Atomics.load(mail, GIVEN);
    stay = given !== s.ran && s.letters[s.ran & (LANES - 1)]?.[KIND] === IN_LETTER;
  }
}

/** The task in a letter. */
function opened(s: Served, letter: Float64Array): Omit<RunMessage, "scheduleNumber"> {
  const schedule = s.scheduleNames[letter[SCHEDULE] as number] as string;
  const position = letter[POSITION] as number;
  const params = boundFor(s, schedule, position).params;
  let at = LISTS;
  const lastRuns: Record<string, Optional<number>> = {};
  for (const name of params.queryNames) {
    const run = letter[at++] as number;
    lastRuns[name] = Number.isNaN(run) ? undefined : run;
  }
  const windows: Record<string, Window> = {};
  for (const name of params.readerNames) {
    windows[name] = [letter[at++] as number, letter[at++] as number];
  }
  return {
    type: "run",
    ...(letter[RELAID] === 1 && s.layout && { layout: s.layout }),
    schedule,
    position,
    tick: letter[TICK] as number,
    lastRuns,
    windows,
    from: letter[FROM] as number,
    to: letter[TO] as number,
    lane: letter[LANE] as number,
  };
}

function boundFor(
  s: Served,
  schedule: string,
  position: number,
): { system: System; params: BoundParams; written: [string, unknown][] } {
  const key = `${schedule}#${position}`;
  let bound = s.bound.get(key);
  if (!bound) {
    const system = s.schedules.find((f) => f.id === schedule)?.systems[position]?.entry.value;
    if (!system) throw new Error(`No System at ${position} in Schedule "${schedule}".`);
    const written: [string, unknown][] = [];
    const sink = {
      write: (msg: { id: string }, value: unknown) =>
        written.push([msg.id, { ...(value as object) }]),
    };
    bound = { system, params: bindParams(system, s.world, sink), written };
    s.bound.set(key, bound);
  }
  return bound;
}

async function rebuild(
  init: InitMessage,
  timer: Optional<Pick<Performance, "now" | "timeOrigin">>,
): Promise<Served> {
  const roots = await Promise.all(
    init.roots.map((r) => (typeof r === "string" ? r : importPlugin(r))),
  );
  const { resolution, registry, schedules, report } = assemble(roots, init.options);
  const registryHash = makeRegistryReport(
    registry,
    resolution.plugins,
    resolution.backends,
    init.executor,
  ).hash;
  const differs = (what: string, mine: string, theirs: string) =>
    new Error(
      `The ${what} hash here is ${mine} but ${theirs} on the App Thread; every Plugin's build must register the same things on every thread.`,
    );
  if (registryHash !== init.registryHash)
    throw differs("Registry", registryHash, init.registryHash);
  if (report.hash !== init.scheduleHash) throw differs("Schedule", report.hash, init.scheduleHash);
  let now: Served["now"];
  if (timer && init.profileTimeOrigin !== undefined) {
    const offset = timer.timeOrigin - init.profileTimeOrigin;
    now = () => offset + timer.now();
  } else if (init.profileTimeOrigin !== undefined) {
    for (const result of init.results) new Float64Array(result, 8, 2)[0] = NaN;
  }
  const world = createWorld(registry, {
    memory: init.memory,
    attached: init.memory !== undefined,
  }) as WorldData;
  if (init.memory && init.thread !== undefined) {
    try {
      world.kernels = createKernels(init.memory, init.thread);
    } catch {
      // Not allowed here: this Worker does it in TypeScript.
    }
  }
  const { port1: rest, port2: rested } = new MessageChannel();
  const s: Served = {
    schedules,
    world,
    pages: [],
    bound: new Map(),
    control: new Int32Array(init.control),
    results: init.results,
    ...(now && { now }),
    death: init.death,
    mail: new Int32Array(init.mail, 0, 2),
    letters: Array.from(
      { length: LANES },
      (_, k) => new Float64Array(init.mail, MAIL_HEADER_BYTES + k * LETTER * 8, LETTER),
    ),
    ran: 0,
    scheduleNames: [],
    layout: undefined,
    rest,
  };
  rested.onmessage = () => {
    if (!s.dead) serveLetters(s);
  };
  return s;
}

const encoder = new TextEncoder();

/** A failed task's result; log data JSON cannot encode drops the records rather than the result. */
function failed(error: string, logs: readonly LogRecords[]): string {
  try {
    return encodeResult({ error, logs });
  } catch {
    return encodeResult({ error, logs: [] });
  }
}

/** Grows the result buffer to `size` bytes if need be; false when it cannot. */
function fits(result: SharedArrayBuffer, size: number): boolean {
  if (size <= result.byteLength) return true;
  if (size > result.maxByteLength) return false;
  try {
    result.grow(Math.min(size * 2, result.maxByteLength));
    return true;
  } catch {
    // Out of memory: this task fails, and the Worker goes on.
    return false;
  }
}

function run(s: Served, m: Omit<RunMessage, "scheduleNumber">): void {
  let status = OK;
  let text: string;
  /** This task's log records by Slice, the one that threw included. */
  let logs: readonly LogRecords[] = [];
  /** The words of Commands, after the result. */
  const tail: Uint32Array[] = [];
  try {
    if (m.pages) s.pages.push(...m.pages);
    if (m.layout) s.world.adopt(m.layout, s.pages);
    s.world.tick = m.tick;
    const { system, params, written } = boundFor(s, m.schedule, m.position);
    params.resume(m.lastRuns, m.windows);
    const slices = params.slicesIn(m.from, m.to);
    logs = params.logs;
    const out: (SliceResult | 0)[] = [];
    const runOne = (slice?: Slice) => {
      const before = params.commands.length;
      written.length = 0;
      system.run(params.values(slice));
      const commands = s.world.kernels
        ? []
        : params.commands
            .slice(before)
            .flatMap(({ records }) => (records.length > 0 ? [records.map(encodeRecord)] : []));
      const read = params.iterated();
      const logs = params.logs.at(-1) ?? [];
      const some = commands.length + written.length + read.length + logs.length > 0;
      out.push(some ? { commands, messages: [...written], read, logs } : 0);
    };
    const { now } = s;
    const times = now && new Float64Array(s.results[m.lane] as SharedArrayBuffer, 8, 2);
    if (times && now) times[0] = now();
    if (system.parallel === undefined) runOne();
    else if (system.runSlices) system.runSlices(params.values(), slices);
    else for (const slice of slices) runOne(slice);
    if (s.world.kernels) {
      // All that the Slices recorded, in their order, goes with the first.
      const words: [number, number, EncodedRecord[]][] = [];
      for (const { used, spawned, side, words: own } of params.commands as WordCommands[]) {
        if (used === 0) continue;
        words.push([used, spawned, side.map(encodeRecord)]);
        tail.push(own.u32.subarray(0, used));
      }
      const none = { commands: [], messages: [], read: [], logs: [] };
      if (words.length > 0) out[0] = { ...(out[0] || none), words };
    }
    if (times && now) times[1] = now();
    text = out.some((slice) => slice !== 0) ? encodeResult(out) : "";
  } catch (e) {
    status = FAILED;
    // Anything thrown, not only an Error: a throw from here would leave the App Thread waiting forever.
    text = failed(e instanceof Error ? e.message : String(e), logs);
  }
  const result = s.results[m.lane] as SharedArrayBuffer;
  let bytes = encoder.encode(text);
  if (status === FAILED) tail.length = 0;
  const tailBytes = tail.reduce((n, t) => n + t.byteLength, 0);
  if (!fits(result, RESULT_HEADER_BYTES + Math.ceil(bytes.length / 4) * 4 + tailBytes)) {
    status = FAILED;
    tail.length = 0;
    bytes = encoder.encode(
      failed(
        `its slices recorded ${bytes.length + tailBytes} bytes, over what a Worker can return.`,
        [],
      ),
    );
  }
  // A Worker that died during the task has already counted itself done.
  if (s.dead) return;
  const head = new Int32Array(result, 0, 2);
  head[1] = bytes.length;
  new Uint8Array(result, RESULT_HEADER_BYTES, bytes.length).set(bytes);
  let at = RESULT_HEADER_BYTES + Math.ceil(bytes.length / 4) * 4;
  for (const t of tail) {
    new Uint32Array(result, at, t.length).set(t);
    at += t.byteLength;
  }
  // Last, so the App Thread reading a status finds the whole result.
  Atomics.store(head, 0, status);
  Atomics.add(s.control, 0, 1);
  Atomics.notify(s.control, 0);
}

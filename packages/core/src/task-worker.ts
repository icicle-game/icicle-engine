import { assemble, makeRegistryReport } from "./app.ts";
import { createLog } from "./log.ts";
import { importPlugin, type TaskPort } from "./plugin.ts";
import type { FrozenSchedule } from "./schedule.ts";
import { type BoundParams, bindParams } from "./system.ts";
import {
  DEATH_BYTES,
  encodeRecord,
  FAILED,
  type InitMessage,
  numberReplacer,
  OK,
  RESULT_BYTES,
  type RunMessage,
  type SliceResult,
} from "./task-pool.ts";
import { createWorld, type WorldData } from "./world.ts";

interface Served {
  readonly schedules: readonly FrozenSchedule[];
  readonly world: WorldData;
  readonly pages: ArrayBufferLike[];
  readonly bound: Map<string, { params: BoundParams; written: [string, unknown][] }>;
  readonly control: Int32Array;
  readonly result: SharedArrayBuffer;
  readonly death: SharedArrayBuffer;
  /** Set once the thread is ending. */
  dead?: true;
}

/**
 * Serves a Task Pool Worker on this thread: rebuilds the App it is sent, then runs slices of its
 * Systems. The Host's Worker entry calls the returned function as the thread ends, with why, so
 * the App Thread fails its Step instead of waiting for this Worker forever.
 */
export function serveTaskWorker(port: TaskPort): (reason: string) => void {
  let served: Served | undefined;
  port.onMessage((message) => {
    const m = message as InitMessage | RunMessage;
    if (m.type === "init") {
      rebuild(m).then(
        (s) => {
          served = s;
          port.postMessage({ type: "ready" });
        },
        (e: unknown) => port.postMessage({ type: "error", message: (e as Error).message ?? e }),
      );
    } else run(served as Served, m);
  });
  return (reason) => {
    if (!served || served.dead) return;
    served.dead = true;
    // Not the result buffer: the App Thread may still be reading the last task's result.
    // Browsers' encodeInto refuses shared memory.
    const bytes = encoder.encode(reason || "unknown").subarray(0, DEATH_BYTES);
    new Uint8Array(served.death, 4).set(bytes);
    Atomics.store(new Int32Array(served.death, 0, 1), 0, bytes.length);
    Atomics.sub(served.control, 0, 1);
    Atomics.notify(served.control, 0);
  };
}

async function rebuild(init: InitMessage): Promise<Served> {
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
  return {
    schedules,
    world: createWorld(registry) as WorldData,
    pages: [],
    bound: new Map(),
    control: new Int32Array(init.control),
    result: init.result,
    death: init.death,
  };
}

const noLog = createLog(() => 0);
const encoder = new TextEncoder();

function run(s: Served, m: RunMessage): void {
  let status = OK;
  let text: string;
  try {
    s.pages.push(...m.pages);
    s.world.adopt(m.layout, s.pages);
    s.world.tick = m.tick;
    const system = s.schedules.find((f) => f.id === m.schedule)?.systems[m.position]?.entry.value;
    if (!system) throw new Error(`No System at ${m.position} in Schedule "${m.schedule}".`);
    const key = `${m.schedule}#${m.position}`;
    let bound = s.bound.get(key);
    if (!bound) {
      const written: [string, unknown][] = [];
      const sink = {
        write: (msg: { id: string }, value: unknown) =>
          written.push([msg.id, { ...(value as object) }]),
      };
      bound = { params: bindParams(system, s.world, noLog, sink), written };
      s.bound.set(key, bound);
    }
    const { params, written } = bound;
    const slices = params.resume(m.lastRuns);
    const out: SliceResult[] = [];
    for (let i = m.from; i < m.to; i++) {
      const before = params.commands.length;
      written.length = 0;
      system.run(params.values(slices[i]));
      out.push({
        commands: params.commands.slice(before).map((b) => b.records.map(encodeRecord)),
        messages: [...written],
      });
    }
    text = JSON.stringify(out, numberReplacer);
  } catch (e) {
    status = FAILED;
    // Anything thrown, not only an Error: a throw from here would leave the App Thread waiting forever.
    text = e instanceof Error ? e.message : String(e);
  }
  let bytes = encoder.encode(text);
  if (bytes.length > RESULT_BYTES) {
    status = FAILED;
    // shortcut: one task's Commands and Messages must fit the fixed result buffer; grow it on demand if Games outgrow it.
    bytes = encoder.encode(
      `its slices recorded ${bytes.length} bytes, over the ${RESULT_BYTES} a Worker can return.`,
    );
  }
  // A Worker that died during the task has already counted itself done.
  if (s.dead) return;
  const head = new Int32Array(s.result, 0, 2);
  head[1] = bytes.length;
  new Uint8Array(s.result, 8, bytes.length).set(bytes);
  // Last, so the App Thread reading a status finds the whole result.
  Atomics.store(head, 0, status);
  Atomics.sub(s.control, 0, 1);
  Atomics.notify(s.control, 0);
}

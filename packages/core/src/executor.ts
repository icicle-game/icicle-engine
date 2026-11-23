import type { Log } from "./log.ts";
import { MAX_TICK_AGE, type Slice } from "./query.ts";
import { AppBuildError } from "./registry.ts";
import type { FrozenSchedule } from "./schedule.ts";
import { type Access, type BoundParams, bindParams, conflicts, type System } from "./system.ts";
import type { TaskPool } from "./task-pool.ts";
import type { World, WorldData } from "./world.ts";

/**
 * Decides when, and on which thread, each System Run of a Schedule Run runs. Every Executor gives
 * the World the Single-Thread Executor gives; the engine fixes ticks and Commands replay order.
 */
export interface Executor {
  /** `single` and `parallel` are the built-in ones; the Registry Report shows it. */
  readonly kind: string;
  /** Runs one Schedule Run: ctx.begin(schedule), its System Runs, then end(). */
  run(schedule: string): void;
  /** Resolves once the Executor can run. */
  start(): Promise<void>;
  dispose(): void;
}

/** What a third-party Executor is made from. */
export interface ExecutorContext {
  readonly world: World;
  /**
   * Opens a Schedule Run: fixes every System Run's tick from its position. Edit Mode and
   * disabled Systems are already left out.
   */
  begin(schedule: string): ScheduleRun;
  /** The App's Single-Thread Executor, for Executors that wrap it. */
  single(): Executor;
  /**
   * The App's Task Pool, started with the App; take it while the factory runs. Throws AppBuildError
   * (executor/unsupported-host, executor/not-rebuildable) when it cannot run.
   */
  taskPool(): TaskPoolRunner;
}

/** One run of a Schedule, ended by its Sync Point. */
export interface ScheduleRun {
  readonly schedule: string;
  /** In linear order. */
  readonly systems: readonly SystemRun[];
  /** The last Sync Point; throws when a System Run has not finished. */
  end(): void;
}

/** One System's run within a Schedule Run. */
export interface SystemRun {
  readonly id: string;
  /** Position in the Schedule's linear order. */
  readonly position: number;
  readonly access: Access;
  readonly sliced: boolean;
  /** Indices in `systems` of earlier System Runs it conflicts with; they must finish before it starts. */
  readonly after: readonly number[];
  /** Starts it at its tick (Sync Point first when Exclusive); returns its Slice count, 0 when not sliced. */
  start(): number;
  /** Runs Slices [from, to) on this thread, in order; an unsliced System runs whole with (0, 0). */
  runSlices(from: number, to: number): void;
  /** Ends it (Sync Point after when Exclusive) and records its milliseconds. */
  finish(): void;
  /** start, every Slice here, finish. */
  run(): void;
}

/** Makes a third-party Executor for an App; give it as the App's `executor` option. */
export type ExecutorFactory = (ctx: ExecutorContext) => Executor;

/** Where an ExecutorFactory is exported: a module the importing thread can import, and the export's name. */
export interface ExecutorAddress {
  /** An absolute URL, or a specifier the importing thread resolves. */
  readonly module: string;
  readonly export: string;
}

/** Imports the ExecutorFactory at the address; give it as the App's `executor` option. */
export async function importExecutor(address: ExecutorAddress): Promise<ExecutorFactory> {
  const id = `${address.module}#${address.export}`;
  const fail = (reason: string) =>
    new AppBuildError([
      {
        code: "executor/bad-address",
        kind: "executor",
        id,
        plugins: [],
        message: `Cannot import the Executor "${id}": ${reason}.`,
        hint: "Export an ExecutorFactory, a function (ctx) => Executor, from the module under that name.",
      },
    ]);
  let module: Record<string, unknown>;
  try {
    module = await import(/* @vite-ignore */ address.module);
  } catch (e) {
    throw fail(e instanceof Error ? e.message : String(e));
  }
  if (!(address.export in module)) throw fail(`its module has no export "${address.export}"`);
  const factory = module[address.export];
  if (typeof factory !== "function")
    throw fail(`its export is a ${typeof factory}, not a function`);
  return factory as ExecutorFactory;
}

/** The App's Task Pool, as an Executor uses it. */
export interface TaskPoolRunner {
  readonly workers: number;
  /** Runs every Slice of a started, sliced, unpinned System Run on the Workers, blocking until done. */
  run(r: SystemRun): void;
}

export interface ScheduleRunOptions {
  /** Only Systems that run in Edit Mode run. */
  readonly edit: boolean;
  readonly log: Log;
  readonly now: (() => number) | undefined;
  /** Where System Runs add their milliseconds. */
  readonly ms: () => Record<string, number>;
  /** The App's Executor, which errors name. */
  readonly kind: () => string;
}

/** The engine's side of Schedule Runs: opens them, and runs Slices on a Task Pool. */
export interface ScheduleRuns {
  begin(schedule: string): ScheduleRun;
  /** Has the Executor run the Schedule; throws unless it began and ended exactly one Schedule Run of it. */
  run(executor: Executor, schedule: string): void;
  /** `pool` gives the Task Pool once the App made it. */
  pool(pool: () => TaskPool, workers: number): TaskPoolRunner;
}

/** How many ticks pass between clamping old change ticks. */
const CLAMP_EVERY = 2 ** 28;

class Run implements SystemRun {
  readonly id: string;
  readonly sliced: boolean;
  tick = 0;
  slices: Slice[] = [];
  started = 0;
  state: "ready" | "started" | "finished" = "ready";
  /** Slices run so far; 1 once an unsliced System ran whole. */
  next = 0;
  readonly owner: Schedule;
  readonly system: System;
  readonly params: BoundParams;
  readonly position: number;
  readonly access: Access;
  readonly after: readonly number[];
  constructor(
    owner: Schedule,
    system: System,
    params: BoundParams,
    position: number,
    access: Access,
    after: readonly number[],
  ) {
    this.owner = owner;
    this.system = system;
    this.params = params;
    this.position = position;
    this.access = access;
    this.after = after;
    this.id = system.id;
    this.sliced = system.parallel !== undefined;
  }
  start(): number {
    const { world, systems, options } = this.owner;
    if (this.state !== "ready") {
      throw new Error(
        `Executor "${options.kind()}" started System "${this.id}" twice in one Schedule Run.`,
      );
    }
    for (const i of this.after) {
      const before = systems[i] as Run;
      if (before.state !== "finished") {
        throw new Error(
          `Executor "${options.kind()}" started System "${this.id}" before System "${before.id}", which it conflicts with, finished.`,
        );
      }
    }
    this.state = "started";
    world.tick = this.tick;
    if (this.tick % CLAMP_EVERY === 0) clampTicks(world);
    if (this.access.exclusive) this.owner.sync();
    this.slices = this.params.begin();
    const { now } = this.owner.options;
    if (now) this.started = now();
    return this.slices.length;
  }
  runSlices(from: number, to: number): void {
    const { slices } = this;
    if (this.state !== "started" || from !== this.next || to < from || to > slices.length) {
      throw new Error(
        `Executor "${this.owner.options.kind()}" ran Slices [${from}, ${to}) of System "${this.id}" out of order: on the App Thread Slice ${this.next} runs next.`,
      );
    }
    this.next = this.sliced ? to : 1;
    this.owner.world.tick = this.tick;
    if (!this.sliced) this.system.run(this.params.values());
    for (let i = from; i < to; i++) this.system.run(this.params.values(slices[i]));
  }
  finish(): void {
    const count = this.sliced ? this.slices.length : 1;
    if (this.next !== count) {
      throw new Error(
        `Executor "${this.owner.options.kind()}" finished System "${this.id}" after running ${this.next} of its ${count} Slices.`,
      );
    }
    const { now } = this.owner.options;
    if (now) {
      const ms = this.owner.options.ms();
      ms[this.id] = (ms[this.id] ?? 0) + now() - this.started;
    }
    this.state = "finished";
    if (this.access.exclusive) this.owner.sync();
  }
  run(): void {
    this.runSlices(0, this.start());
    this.finish();
  }
}

class Schedule implements ScheduleRun {
  readonly systems: Run[] = [];
  base = 0;
  /** Schedule Runs of it begun and ended since the App last asked its Executor to run it. */
  began = 0;
  ended = 0;
  readonly schedule: string;
  readonly world: WorldData;
  readonly options: ScheduleRunOptions;
  constructor(schedule: string, world: WorldData, options: ScheduleRunOptions) {
    this.schedule = schedule;
    this.world = world;
    this.options = options;
  }
  /** Replays every System Run's Commands in linear order, then slice order. */
  sync(): void {
    for (const { params } of this.systems)
      for (const buffer of params.commands) buffer.replay(this.world);
  }
  open(): this {
    this.base = this.world.tick;
    this.systems.forEach((r, i) => {
      r.tick = (this.base + i + 1) >>> 0;
      r.state = "ready";
      r.next = 0;
    });
    return this;
  }
  end(): void {
    const unfinished = this.systems.find((r) => r.state !== "finished");
    if (unfinished) {
      throw new Error(
        `Executor "${this.options.kind()}" ended the Schedule Run of "${this.schedule}" before System "${unfinished.id}" finished.`,
      );
    }
    // Commands, and writes until the next System Run, get a tick newer than every System's last run.
    this.world.tick = (this.base + this.systems.length + 1) >>> 0;
    if (this.world.tick % CLAMP_EVERY === 0) clampTicks(this.world);
    this.sync();
    this.ended++;
  }
}

export function createScheduleRuns(
  world: WorldData,
  schedules: readonly FrozenSchedule[],
  options: ScheduleRunOptions,
): ScheduleRuns {
  const { edit, log } = options;
  const runs = new Map(
    schedules.map((s) => {
      const run = new Schedule(s.id, world, options);
      s.systems.forEach(({ entry, access, enabled, edit: policy }, position) => {
        if (!enabled || (edit && policy !== "run")) return;
        const after = run.systems.flatMap((r, i) => (conflicts(r.access, access) ? [i] : []));
        const params = bindParams(entry.value, world, log);
        run.systems.push(new Run(run, entry.value, params, position, access, after));
      });
      return [s.id, run] as const;
    }),
  );
  let open: Schedule | undefined;
  const named = (schedule: string): Schedule => {
    const run = runs.get(schedule);
    if (!run) throw new Error(`No Schedule is named "${schedule}".`);
    return run;
  };
  return {
    begin(schedule) {
      if (open && open.ended < open.began) {
        throw new Error(
          `Executor "${options.kind()}" began a Schedule Run of "${schedule}" before the one of "${open.schedule}" ended.`,
        );
      }
      open = named(schedule);
      open.began++;
      return open.open();
    },
    run(executor, schedule) {
      const run = named(schedule);
      open = undefined;
      run.began = run.ended = 0;
      executor.run(schedule);
      if (run.began !== 1 || run.ended !== 1) {
        throw new Error(
          `Executor "${executor.kind}" returned from running Schedule "${schedule}" after beginning ${run.began} and ending ${run.ended} Schedule Runs of it; it must begin and end exactly one.`,
        );
      }
    },
    pool: (pool, workers) => ({
      workers,
      run(r) {
        const run = r as Run;
        const gave = `Executor "${options.kind()}" gave`;
        if (run.access.pinned) {
          throw new Error(
            `${gave} Pinned System "${run.id}" to the Task Pool; it runs only on the App Thread.`,
          );
        }
        if (!run.sliced) {
          throw new Error(`${gave} System "${run.id}", which is not sliced, to the Task Pool.`);
        }
        if (run.state !== "started") {
          throw new Error(
            `${gave} System "${run.id}" to the Task Pool outside its start() and finish().`,
          );
        }
        if (run.next !== 0) {
          throw new Error(
            `${gave} System "${run.id}" to the Task Pool after ${run.next} of its Slices ran; the Task Pool runs all of them.`,
          );
        }
        world.tick = run.tick;
        pool().run(
          world,
          run.owner.schedule,
          run.position,
          run.system,
          run.params,
          run.slices.length,
        );
        run.next = run.slices.length;
      },
    }),
  };
}

/** The built-in Executors: System Runs in linear order, each sliced, unpinned one's Slices on `pool` when given. */
export function builtInExecutor(ctx: ExecutorContext, pool?: TaskPoolRunner): Executor {
  return {
    kind: pool ? "parallel" : "single",
    run(schedule) {
      const s = ctx.begin(schedule);
      for (const r of s.systems) {
        const slices = r.start();
        if (pool && slices > 0 && !r.access.pinned) pool.run(r);
        else r.runSlices(0, slices);
        r.finish();
      }
      s.end();
    },
    start: async () => {},
    dispose() {},
  };
}

/** Moves change ticks older than MAX_TICK_AGE up to that age, so a wrapped comparison never sees them as new. */
function clampTicks(world: WorldData): void {
  const oldest = (world.tick - MAX_TICK_AGE) >>> 0;
  for (const archetype of world.archetypes) {
    for (const chunk of archetype.chunks) {
      chunk.ticks.forEach((t, slot) => {
        if ((world.tick - t) >>> 0 > MAX_TICK_AGE) chunk.ticks[slot] = oldest;
      });
    }
  }
}

import type { Log } from "./log.ts";
import { MAX_TICK_AGE, type Slice } from "./query.ts";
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

/** Runs every Slice of a started, sliced, unpinned System Run on the Task Pool's Workers, blocking until done. */
export interface TaskPoolRunner {
  run(r: SystemRun): void;
}

export interface ScheduleRunOptions {
  /** Only Systems that run in Edit Mode run. */
  readonly edit: boolean;
  readonly log: Log;
  readonly now: (() => number) | undefined;
  /** Where System Runs add their milliseconds. */
  readonly ms: () => Record<string, number>;
}

/** The engine's side of Schedule Runs: opens them, and runs Slices on a Task Pool. */
export interface ScheduleRuns {
  begin(schedule: string): ScheduleRun;
  pool(pool: TaskPool): TaskPoolRunner;
}

/** How many ticks pass between clamping old change ticks. */
const CLAMP_EVERY = 2 ** 28;

class Run implements SystemRun {
  readonly id: string;
  readonly sliced: boolean;
  tick = 0;
  slices: Slice[] = [];
  started = 0;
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
    const { world } = this.owner;
    world.tick = this.tick;
    if (this.tick % CLAMP_EVERY === 0) clampTicks(world);
    if (this.access.exclusive) this.owner.sync();
    this.slices = this.params.begin();
    if (this.owner.now) this.started = this.owner.now();
    return this.slices.length;
  }
  runSlices(from: number, to: number): void {
    this.owner.world.tick = this.tick;
    if (!this.sliced) this.system.run(this.params.values());
    for (let i = from; i < to; i++) this.system.run(this.params.values(this.slices[i]));
  }
  finish(): void {
    const { now } = this.owner;
    if (now) {
      const ms = this.owner.ms();
      ms[this.id] = (ms[this.id] ?? 0) + now() - this.started;
    }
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
  readonly schedule: string;
  readonly world: WorldData;
  readonly now: (() => number) | undefined;
  readonly ms: () => Record<string, number>;
  constructor(
    schedule: string,
    world: WorldData,
    now: (() => number) | undefined,
    ms: () => Record<string, number>,
  ) {
    this.schedule = schedule;
    this.world = world;
    this.now = now;
    this.ms = ms;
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
    });
    return this;
  }
  end(): void {
    // Commands, and writes until the next System Run, get a tick newer than every System's last run.
    this.world.tick = (this.base + this.systems.length + 1) >>> 0;
    if (this.world.tick % CLAMP_EVERY === 0) clampTicks(this.world);
    this.sync();
  }
}

export function createScheduleRuns(
  world: WorldData,
  schedules: readonly FrozenSchedule[],
  { edit, log, now, ms }: ScheduleRunOptions,
): ScheduleRuns {
  const runs = new Map(
    schedules.map((s) => {
      const run = new Schedule(s.id, world, now, ms);
      s.systems.forEach(({ entry, access, enabled, edit: policy }, position) => {
        if (!enabled || (edit && policy !== "run")) return;
        const after = run.systems.flatMap((r, i) => (conflicts(r.access, access) ? [i] : []));
        const params = bindParams(entry.value, world, log);
        run.systems.push(new Run(run, entry.value, params, position, access, after));
      });
      return [s.id, run] as const;
    }),
  );
  return {
    begin(schedule) {
      const run = runs.get(schedule);
      if (!run) throw new Error(`No Schedule is named "${schedule}".`);
      return run.open();
    },
    pool: (pool) => ({
      run(r) {
        const { owner, system, params, position, slices } = r as Run;
        world.tick = (r as Run).tick;
        pool.run(world, owner.schedule, position, system, params, slices.length);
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

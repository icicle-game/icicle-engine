import type { Optional } from "@icicle-engine/types";
import type { Log } from "./log.ts";
import type { StepProfile, StepProfileSpan } from "./protocol-client.ts";
import { MAX_TICK_AGE, type Slice } from "./query.ts";
import { AppBuildError } from "./registry.ts";
import type { FrozenSchedule } from "./schedule.ts";
import type { ScreenPrinter } from "./screen.ts";
import { type Access, type BoundParams, bindParams, conflicts, type System } from "./system.ts";
import type { TaskPool, TaskSlice } from "./task-pool.ts";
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
  /** The most recent completed Step Profile, available for the next scheduling decision. */
  readonly profile: StepProfile;
  /**
   * Opens the Schedule Run requested by the App, once per call to run(): fixes every
   * System Run's tick from its position. Edit Mode and disabled Systems are already left out, and
   * so are the Systems a Redraw skips.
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

/** The App's Task Pool, as an Executor uses it: each Worker runs one task at a time. */
export interface TaskPoolRunner {
  readonly workers: number;
  /** Workers without a task. */
  readonly idle: number;
  /**
   * Gives Slices [from, to) of a started, unpinned System Run to a Worker as one task and returns at
   * once; an unsliced one goes whole, as submit(r). Its tasks may split its Slices any way, each
   * Slice once; all of them must be given before it finishes.
   */
  submit(r: SystemRun, from?: number, to?: number): void;
  /**
   * The System Runs, each handed back once, whose Slices were all given and whose tasks all
   * completed: they may finish(). With `wait`, blocks until there is one, unless no task is out.
   */
  completed(wait: boolean): SystemRun[];
  /**
   * Submits all of it, a sliced one as one task per Worker, then blocks until it completed and
   * hands it back.
   */
  run(r: SystemRun): void;
}

export interface ScheduleRunOptions {
  /** Only Systems that run in Edit Mode run. */
  readonly edit: boolean;
  readonly log: Log;
  readonly screen: ScreenPrinter;
  readonly now: Optional<() => number>;
  /** Where System Runs add their milliseconds. */
  readonly ms: () => Record<string, number>;
  /** The App's Executor, which errors name. */
  readonly kind: () => string;
}

/** The engine's side of Schedule Runs: opens them, and runs Slices on a Task Pool. */
export interface ScheduleRuns {
  begin(schedule: string): ScheduleRun;
  /**
   * Has the Executor run the Schedule; throws unless it began and ended exactly one Schedule Run of
   * it. With `editOnly`, the Schedule Run leaves out every System that Edit Mode skips.
   */
  run(
    executor: Executor,
    schedule: string,
    recording?: ScheduleRecording,
    editOnly?: boolean,
  ): void;
  /** `pool` gives the Task Pool once the App made it. */
  pool(pool: () => TaskPool, workers: number): TaskPoolRunner;
}

/** Accumulates the Profile of all iterations of one Schedule in a Step. */
export interface ScheduleRecording {
  readonly spans: StepProfileSpan[];
  iteration: number;
  workMs: number;
  criticalPathMs: number;
  readonly criticalPath: string[];
}

/** How many ticks pass between clamping old change ticks. */
const CLAMP_EVERY = 2 ** 28;

class Run implements SystemRun {
  readonly id: string;
  readonly sliced: boolean;
  tick = 0;
  slices: Slice[] = [];
  started = 0;
  firstSpan = Infinity;
  lastSpan = -Infinity;
  pathMs = 0;
  predecessor: Optional<Run>;
  state: "ready" | "started" | "finished" = "ready";
  /** Slices run so far; 1 once an unsliced System ran whole. */
  next = 0;
  /** Slice ranges given to the Task Pool; undefined until one is. */
  given: Optional<[number, number][]>;
  /** Slices given to the Task Pool; 1 once an unsliced System went whole. */
  covered = 0;
  /** Tasks given and not yet completed. */
  out = 0;
  /** What each Slice recorded on a Worker, by Slice index. */
  results: TaskSlice[] = [];
  /** completed() handed it back. */
  handed = false;
  readonly owner: Schedule;
  readonly system: System;
  readonly params: BoundParams;
  readonly position: number;
  readonly access: Access;
  readonly editRuns: boolean;
  /** `after` among every System Run, and among only those Edit Mode runs. */
  readonly afterAll: readonly number[];
  readonly afterEdit: readonly number[];
  constructor(
    owner: Schedule,
    system: System,
    params: BoundParams,
    position: number,
    access: Access,
    editRuns: boolean,
  ) {
    this.owner = owner;
    this.system = system;
    this.params = params;
    this.position = position;
    this.access = access;
    this.editRuns = editRuns;
    const indices = (runs: readonly Run[]) =>
      runs.flatMap((r, i) => (conflicts(r.access, access) ? [i] : []));
    this.afterAll = indices(owner.all);
    this.afterEdit = editRuns ? indices(owner.edit) : [];
    this.id = system.id;
    this.sliced = system.parallel !== undefined;
  }
  get after(): readonly number[] {
    return this.owner.editOnly ? this.afterEdit : this.afterAll;
  }
  start(): number {
    const { world, systems, options } = this.owner;
    this.owner.assertOpen();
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
    if (this.access.exclusive) this.owner.sync();
    this.slices = this.params.begin();
    const { now } = this.owner.options;
    if (now) this.started = now();
    return this.slices.length;
  }
  get count(): number {
    return this.sliced ? this.slices.length : 1;
  }
  runSlices(from: number, to: number): void {
    this.owner.assertOpen();
    const { slices } = this;
    if (this.given) {
      throw new Error(
        `Executor "${this.owner.options.kind()}" ran Slices [${from}, ${to}) of System "${this.id}" on the App Thread after giving it to the Task Pool; its Slices run all on the App Thread or all on the Task Pool.`,
      );
    }
    if (this.state !== "started" || from !== this.next || to < from || to > slices.length) {
      throw new Error(
        `Executor "${this.owner.options.kind()}" ran Slices [${from}, ${to}) of System "${this.id}" out of order: on the App Thread Slice ${this.next} runs next.`,
      );
    }
    this.next = this.sliced ? to : 1;
    this.owner.world.tick = this.tick;
    const { recording, options } = this.owner;
    const clock = recording && (!this.sliced || from < to) ? options.now : undefined;
    const startMs = clock?.();
    if (!this.sliced) this.system.run(this.params.values());
    for (let i = from; i < to; i++) this.system.run(this.params.values(slices[i]));
    if (clock && startMs !== undefined) this.recordSpan("app", startMs, clock());
  }
  recordSpan(thread: StepProfileSpan["thread"], startMs: number, endMs: number): void {
    const { recording, schedule } = this.owner;
    if (!recording) return;
    this.firstSpan = Math.min(this.firstSpan, startMs);
    this.lastSpan = Math.max(this.lastSpan, endMs);
    recording.workMs += endMs - startMs;
    recording.spans.push({
      schedule,
      iteration: recording.iteration,
      system: this.id,
      position: this.position,
      thread,
      startMs,
      endMs,
    });
  }
  finish(): void {
    this.owner.assertOpen();
    if (this.state !== "started") {
      throw new Error(
        `Executor "${this.owner.options.kind()}" finished System "${this.id}" outside its start() and finish().`,
      );
    }
    const { count } = this;
    if (this.given && !this.handed) {
      const kind = this.owner.options.kind();
      throw new Error(
        this.covered < count
          ? `Executor "${kind}" finished System "${this.id}" after giving ${this.covered} of its ${count} Slices to the Task Pool.`
          : `Executor "${kind}" finished System "${this.id}" before completed() handed it back from the Task Pool.`,
      );
    }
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
  /** Every System Run, and those Edit Mode runs; `systems` is the list this Schedule Run runs. */
  readonly all: Run[] = [];
  readonly edit: Run[] = [];
  systems: Run[] = this.all;
  editOnly = false;
  recording: Optional<ScheduleRecording>;
  base = 0;
  began = false;
  ended = false;
  readonly schedule: string;
  readonly world: WorldData;
  readonly options: ScheduleRunOptions;
  /** Shared by every Schedule of the World: changes whenever its structure may have. */
  readonly shape: { structure: number };
  constructor(
    schedule: string,
    world: WorldData,
    options: ScheduleRunOptions,
    shape: { structure: number },
  ) {
    this.schedule = schedule;
    this.world = world;
    this.options = options;
    this.shape = shape;
  }
  /** Replays every System Run's Commands in linear order, then slice order. */
  sync(): void {
    this.shape.structure++;
    for (const { params } of this.all)
      for (const buffer of params.commands) buffer.replay(this.world);
  }
  open(): this {
    // Anything may have changed the World since the last Schedule Run.
    this.shape.structure++;
    this.base = this.world.tick;
    // Never while System Runs run: its ticks, the end's included, reach the next boundary.
    if ((this.base % CLAMP_EVERY) + this.all.length + 1 >= CLAMP_EVERY) {
      clampTicks(this.world, (this.base + 1) >>> 0);
    }
    // Ticks go by position among every System Run, so a Redraw's runs get the ticks a Step's would.
    this.systems = this.editOnly ? this.edit : this.all;
    this.all.forEach((r, i) => {
      r.tick = (this.base + i + 1) >>> 0;
      r.state = "ready";
      r.next = r.covered = r.out = 0;
      r.given = undefined;
      r.results = [];
      r.handed = false;
      if (this.recording) {
        r.firstSpan = Infinity;
        r.lastSpan = -Infinity;
      }
    });
    return this;
  }
  end(): void {
    this.assertOpen();
    const unfinished = this.systems.find((r) => r.state !== "finished");
    if (unfinished) {
      throw new Error(
        `Executor "${this.options.kind()}" ended the Schedule Run of "${this.schedule}" before System "${unfinished.id}" finished.`,
      );
    }
    // Commands, and writes until the next System Run, get a tick newer than every System's last run.
    this.world.tick = (this.base + this.all.length + 1) >>> 0;
    this.sync();
    this.flushLogs();
    this.ended = true;
  }
  assertOpen(): void {
    if (!this.began || this.ended) {
      throw new Error(
        `Executor "${this.options.kind()}" used the Schedule Run of "${this.schedule}" outside begin() and end().`,
      );
    }
  }
  abort(): void {
    this.flushLogs();
    for (const { params } of this.all) params.commands.length = 0;
  }
  /** Writes the log records and screen prints buffered so far by position, Slice, record, and forgets them. */
  flushLogs(): void {
    for (const { id, params, results } of this.all) {
      // Results not handed back are what Workers delivered before the Step failed; flatMap skips
      // the Slices they did not.
      for (const records of [...params.logs, ...results.flatMap((r) => [r.logs])]) {
        const { log, screen } = this.options;
        for (const record of records) {
          if (record[0] === "print") screen.print(record[1], record[2]);
          else if (record[0] === "clear") screen.clear(record[1]);
          else log.write(record[0], id, record[1], record[2]);
        }
      }
      params.logs.length = 0;
    }
  }
  recordCriticalPath(recording: ScheduleRecording): void {
    let last: Optional<Run>;
    for (const run of this.systems) {
      // The after indices are already in topological order. A sliced Run's duration is the
      // elapsed time from its first task starting to its last task ending.
      let predecessor: Optional<Run>;
      for (const before of run.after) {
        const candidate = this.systems[before] as Run;
        if (candidate.pathMs > (predecessor?.pathMs ?? 0)) predecessor = candidate;
      }
      run.predecessor = predecessor;
      run.pathMs = (predecessor?.pathMs ?? 0) + Math.max(0, run.lastSpan - run.firstSpan);
      if (run.pathMs > (last?.pathMs ?? 0)) last = run;
    }
    if (!last) return;
    recording.criticalPathMs += last.pathMs;
    const chain: string[] = [];
    for (let run: Optional<Run> = last; run; run = run.predecessor) chain.push(run.id);
    for (let i = chain.length - 1; i >= 0; i--) recording.criticalPath.push(chain[i] as string);
  }
}

export function createScheduleRuns(
  world: WorldData,
  schedules: readonly FrozenSchedule[],
  options: ScheduleRunOptions,
): ScheduleRuns {
  const { edit } = options;
  const shape = { structure: 0 };
  const runs = new Map(
    schedules.map((s) => {
      const run = new Schedule(s.id, world, options, shape);
      s.systems.forEach(({ entry, access, enabled, edit: policy }, position) => {
        if (!enabled || (edit && policy !== "run")) return;
        const params = bindParams(entry.value, world);
        const r = new Run(run, entry.value, params, position, access, policy === "run");
        run.all.push(r);
        if (r.editRuns) run.edit.push(r);
      });
      return [s.id, run] as const;
    }),
  );
  let active: Optional<Schedule>;
  /** Waits out the Task Pool's tasks once a Schedule Run failed. */
  let settle = () => {};
  const named = (schedule: string): Schedule => {
    const run = runs.get(schedule);
    if (!run) throw new Error(`No Schedule is named "${schedule}".`);
    return run;
  };
  return {
    begin(schedule) {
      if (!active) {
        throw new Error(
          `Executor "${options.kind()}" began a Schedule Run of "${schedule}" outside a Step.`,
        );
      }
      if (active.schedule !== schedule) {
        throw new Error(
          `Executor "${options.kind()}" began a Schedule Run of "${schedule}" while asked to run "${active.schedule}".`,
        );
      }
      if (active.ended) {
        throw new Error(
          `Executor "${options.kind()}" began another Schedule Run of "${schedule}" after ending the one requested by the App.`,
        );
      }
      if (active.began) {
        throw new Error(
          `Executor "${options.kind()}" began a Schedule Run of "${schedule}" before the one of "${schedule}" ended.`,
        );
      }
      active.began = true;
      return active.open();
    },
    run(executor, schedule, recording, editOnly = false) {
      const run = named(schedule);
      active = run;
      run.recording = recording;
      run.editOnly = editOnly;
      try {
        executor.run(schedule);
        if (!run.ended) {
          throw new Error(
            `Executor "${executor.kind}" returned from running Schedule "${schedule}" after beginning ${Number(run.began)} and ending 0 Schedule Runs of it; it must begin and end exactly one.`,
          );
        }
      } catch (e) {
        // No Worker may still write the Pages once the Step failed.
        settle();
        if (run.began) run.abort();
        throw e;
      } finally {
        active = undefined;
        run.began = run.ended = false;
        run.recording = undefined;
      }
      if (recording) run.recordCriticalPath(recording);
    },
    pool(pool, workers) {
      /** Given to the Task Pool and not yet handed back. */
      let pending: Run[] = [];
      settle = () => {
        pending = [];
        pool().settle();
      };
      const complete = (r: Run) => !r.handed && r.out === 0 && r.covered === r.count;
      const handBack = (found: Run[]): Run[] => {
        for (const r of found) {
          // In Slice order, whichever Worker finished first.
          for (const { commands, messages, read, logs } of r.results) {
            r.params.commands.push(...commands);
            r.params.logs.push(logs);
            r.params.iteratedElsewhere(read);
            for (const [m, value] of messages) world.messages.write(m, value);
          }
          r.results = [];
          r.next = r.count;
          r.handed = true;
        }
        pending = pending.filter((r) => !r.handed);
        return found;
      };
      const submit = (r: SystemRun, from = 0, to = r.sliced ? (r as Run).slices.length : 0) => {
        const run = r as Run;
        run.owner.assertOpen();
        const gave = `Executor "${options.kind()}" gave`;
        if (run.access.pinned) {
          throw new Error(
            `${gave} Pinned System "${run.id}" to the Task Pool; it runs only on the App Thread.`,
          );
        }
        if (run.state !== "started") {
          throw new Error(
            `${gave} System "${run.id}" to the Task Pool outside its start() and finish().`,
          );
        }
        if (!run.given && run.next !== 0) {
          throw new Error(
            `${gave} System "${run.id}" to the Task Pool after it ran ${run.next} of its Slices on the App Thread; its Slices run all on the App Thread or all on the Task Pool.`,
          );
        }
        const given = run.given ?? [];
        if (!run.sliced && (from !== 0 || to !== 0 || given.length > 0)) {
          throw new Error(
            `${gave} System "${run.id}", which is not sliced, to the Task Pool other than once and whole.`,
          );
        }
        const n = run.slices.length;
        if (
          run.sliced &&
          !(Number.isInteger(from) && Number.isInteger(to) && 0 <= from && from <= to && to <= n)
        ) {
          throw new Error(
            `${gave} Slices [${from}, ${to}) of System "${run.id}" to the Task Pool; it has Slices [0, ${n}).`,
          );
        }
        const overlap = given.find(([f, t]) => from < t && f < to);
        if (overlap) {
          throw new Error(
            `${gave} Slices [${from}, ${to}) of System "${run.id}" to the Task Pool, overlapping Slices [${overlap[0]}, ${overlap[1]}) it gave before.`,
          );
        }
        if (!run.given) pending.push(run);
        run.given = [...given, [from, to]];
        run.covered += run.sliced ? to - from : 1;
        if (run.sliced && from === to) return;
        run.out++;
        pool().submit(world, {
          schedule: run.owner.schedule,
          position: run.position,
          system: run.system,
          params: run.params,
          tick: run.tick,
          from,
          to,
          structure: shape.structure,
          done(slices, timing) {
            slices.forEach((slice, i) => {
              run.results[from + i] = slice;
            });
            run.out--;
            if (timing) run.recordSpan(timing.thread, timing.startMs, timing.endMs);
          },
          failed(logs) {
            logs.forEach((records, i) => {
              run.results[from + i] = { commands: [], messages: [], read: [], logs: records };
            });
          },
        });
      };
      return {
        workers,
        get idle() {
          return pool().idle();
        },
        submit,
        completed(wait) {
          pool().poll(false);
          while (wait && !pending.some(complete) && pending.some((r) => r.out > 0)) {
            pool().poll(true);
          }
          return handBack(pending.filter(complete));
        },
        run(r) {
          const n = (r as Run).slices.length;
          if (!r.sliced) submit(r);
          for (let k = 0; r.sliced && k < workers; k++) {
            submit(r, Math.floor((k * n) / workers), Math.floor(((k + 1) * n) / workers));
          }
          while (!complete(r as Run)) pool().poll(true);
          handBack([r as Run]);
        },
      };
    },
  };
}

/**
 * The built-in Executors. Without `pool`, System Runs in linear order. With it, a System Run is
 * ready once its conflicting predecessors finished, and ready ones go earliest position first:
 * unpinned sliced ones to `pool` as one task per Worker, unpinned unsliced ones to an idle Worker,
 * Pinned ones here; an unsliced one runs here when no Worker is idle and no Pinned one is ready.
 */
export function builtInExecutor(ctx: ExecutorContext, pool?: TaskPoolRunner): Executor {
  return {
    kind: pool ? "parallel" : "single",
    run(schedule) {
      const s = ctx.begin(schedule);
      if (!pool) {
        for (const r of s.systems) r.run();
        s.end();
        return;
      }
      const { systems } = s;
      const waiting = systems.map((r) => r.after.length);
      const next: number[][] = systems.map(() => []);
      systems.forEach((r, i) => {
        for (const j of r.after) next[j]?.push(i);
      });
      /** Indices in `systems`, ascending. */
      let ready = systems.flatMap((_, i) => (waiting[i] === 0 ? [i] : []));
      let finished = 0;
      const finish = (r: SystemRun) => {
        r.finish();
        finished++;
        for (const i of next[systems.indexOf(r)] ?? []) {
          if (--(waiting[i] as number) === 0) ready.push(i);
        }
        ready.sort((a, b) => a - b);
      };
      while (finished < systems.length) {
        for (const r of pool.completed(false)) finish(r);
        const held: number[] = [];
        const empty: SystemRun[] = [];
        // Enough tasks to keep every Worker busy, and no more: each costs the App Thread a round trip.
        const sliced = ready.filter((i) => systems[i]?.sliced && !systems[i]?.access.pinned).length;
        const tasks = Math.ceil(pool.workers / Math.max(1, sliced));
        for (const i of ready) {
          const r = systems[i] as SystemRun;
          if (r.access.pinned || (!r.sliced && pool.idle === 0)) {
            held.push(i);
            continue;
          }
          const slices = r.start();
          if (!r.sliced) pool.submit(r);
          else if (slices === 0) empty.push(r);
          for (let k = 0; slices > 0 && k < tasks; k++) {
            const [from, to] = [k, k + 1].map((w) => Math.floor((w * slices) / tasks));
            pool.submit(r, from, to);
          }
        }
        ready = held;
        for (const r of empty) finish(r);
        if (empty.length > 0) continue;
        const here = ready.find((i) => systems[i]?.access.pinned) ?? ready[0];
        if (here !== undefined) {
          ready = ready.filter((i) => i !== here);
          const r = systems[here] as SystemRun;
          r.runSlices(0, r.start());
          finish(r);
        } else for (const r of pool.completed(true)) finish(r);
      }
      s.end();
    },
    start: async () => {},
    dispose() {},
  };
}

/**
 * Moves change ticks older than MAX_TICK_AGE before `tick` up to that age, so a wrapped comparison
 * never sees them as new; `tick` is the earliest a System Run compares them at.
 */
function clampTicks(world: WorldData, tick: number): void {
  const oldest = (tick - MAX_TICK_AGE) >>> 0;
  for (const archetype of world.archetypes) {
    for (const chunk of archetype.chunks) {
      chunk.ticks.forEach((t, slot) => {
        if ((tick - t) >>> 0 > MAX_TICK_AGE) chunk.ticks[slot] = oldest;
      });
    }
  }
}

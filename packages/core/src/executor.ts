import type { Log } from "./log.ts";
import { MAX_TICK_AGE } from "./query.ts";
import type { FrozenSchedule } from "./schedule.ts";
import { type BoundParams, bindParams, type System } from "./system.ts";
import type { TaskPool } from "./task-pool.ts";
import type { World, WorldData } from "./world.ts";

/**
 * Runs Systems for an App. Every Executor gives the World the Single-Thread Executor gives:
 * Systems in each Schedule's linear order, Commands replayed in that order at Sync Points.
 */
export interface Executor {
  /** `single` and `parallel` are the built-in ones; the Registry Report shows it. */
  readonly kind: string;
  /** Runs a Schedule's Systems once, then its Sync Point; adds each System's milliseconds to `ms`. */
  run(schedule: string, ms: Record<string, number>): void;
  /** Resolves once the Executor can run. */
  start(): Promise<void>;
  dispose(): void;
}

/** What a third-party Executor is made from. */
export interface ExecutorContext {
  readonly world: World;
  /** Makes the App's Single-Thread Executor: the reference every Executor must match. */
  single(): Executor;
}

/** Makes a third-party Executor for an App; give it as the App's `executor` option. */
export type ExecutorFactory = (ctx: ExecutorContext) => Executor;

export interface ExecutorOptions {
  /** Only Systems that run in Edit Mode run. */
  readonly edit: boolean;
  readonly log: Log;
  readonly now: (() => number) | undefined;
  /** Runs the slices of sliced, unpinned Systems; without it every slice runs on the App Thread. */
  readonly pool?: TaskPool;
}

interface Bound {
  readonly system: System;
  /** Position in the Schedule's linear order, disabled Systems included. */
  readonly position: number;
  readonly exclusive: boolean;
  readonly pinned: boolean;
  readonly params: BoundParams;
}

/** How many System runs pass between clamping old change ticks. */
const CLAMP_EVERY = 2 ** 28;

export function createExecutor(
  world: WorldData,
  schedules: readonly FrozenSchedule[],
  { edit, log, now, pool }: ExecutorOptions,
): Executor {
  const runs = new Map(
    schedules.map((s) => {
      const systems = s.systems.flatMap(({ entry, access, enabled, edit: policy }, position) =>
        enabled && (!edit || policy === "run")
          ? [
              {
                system: entry.value,
                position,
                exclusive: access.exclusive,
                pinned: access.pinned,
                params: bindParams(entry.value, world, log),
              },
            ]
          : [],
      );
      return [s.id, systems] as const;
    }),
  );
  const advanceTick = (): void => {
    world.tick = (world.tick + 1) >>> 0;
    if (world.tick % CLAMP_EVERY === 0) clampTicks(world);
  };
  const runOne = (schedule: string, b: Bound): void => {
    const slices = b.params.begin();
    if (b.system.parallel === undefined) b.system.run(b.params.values());
    else if (pool && !b.pinned && slices.length > 0) {
      pool.run(world, schedule, b.position, b.system, b.params, slices.length);
    } else for (const slice of slices) b.system.run(b.params.values(slice));
  };
  return {
    kind: pool ? "parallel" : "single",
    run(id, ms) {
      const systems = runs.get(id) ?? [];
      // In linear order, so this replays Commands sorted by System position, then slice.
      const sync = (): void => {
        for (const { params } of systems)
          for (const buffer of params.commands) buffer.replay(world);
      };
      for (const b of systems) {
        advanceTick();
        if (b.exclusive) sync();
        if (!now) runOne(id, b);
        else {
          const start = now();
          runOne(id, b);
          ms[b.system.id] = (ms[b.system.id] ?? 0) + now() - start;
        }
        if (b.exclusive) sync();
      }
      // Commands, and writes until the next System run, get a tick newer than every System's last run.
      advanceTick();
      sync();
    },
    start: async () => pool?.ready,
    dispose: () => pool?.terminate(),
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

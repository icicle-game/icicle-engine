import type { CommandBuffer } from "./commands.ts";
import { ComponentKind, type JsonObject } from "./component.ts";
import { hash64 } from "./hash.ts";
import { ChildOf, Hierarchy } from "./hierarchy.ts";
import { createLog, type Log } from "./log.ts";
import {
  type AppBuilder,
  definePlugin,
  type Host,
  type Plugin,
  type PluginContext,
  type PluginRef,
  type ResolvedPlugin,
  resolvePlugins,
} from "./plugin.ts";
import { MAX_TICK_AGE } from "./query.ts";
import { createRegistryBuilder, type Registry } from "./registry.ts";
import { ResourceKind } from "./resource.ts";
import { SceneId } from "./scene.ts";
import {
  type AmbiguityPolicy,
  buildSchedules,
  FixedUpdate,
  mainSchedules,
  type Placement,
  ScheduleKind,
  type ScheduleReport,
  Startup,
  Update,
} from "./schedule.ts";
import { bindParams, resourceCursor, SystemKind } from "./system.ts";
import { FixedTime, Rng, Time } from "./time.ts";
import { createWorld, type World, type WorldData } from "./world.ts";

export interface AppOptions {
  /** Root Plugins, Plugin Groups and Backend contract ids, in order. */
  readonly plugins: readonly PluginRef[];
  readonly host?: Host;
  /** Only the Single-Thread Executor exists so far; `auto` picks it. */
  readonly executor?: "auto" | "single";
  /** Plugins to leave out, unless a remaining Plugin requires them. */
  readonly without?: readonly string[];
  /** Config by Plugin name; it is outer to every Plugin, so it wins. */
  readonly configure?: Readonly<Record<string, JsonObject>>;
  /** `error` fails the build when conflicting Systems are ordered only by registration order. */
  readonly ambiguity?: AmbiguityPolicy;
  /** `edit` builds an App whose Steps skip Simulation Systems and leave time alone; `play` by default. */
  readonly mode?: AppMode;
}

/** Edit Mode edits a World; Play Mode runs the game. */
export type AppMode = "edit" | "play";

export interface RegistryReport {
  /** In registration order. */
  readonly plugins: readonly {
    readonly name: string;
    readonly config: JsonObject;
    readonly defaults: JsonObject;
    readonly requires: readonly string[];
    readonly provides: string | null;
    readonly addedBy: string;
  }[];
  readonly kinds: readonly { readonly id: string; readonly verbs: readonly string[] }[];
  readonly entries: readonly {
    readonly kind: string;
    readonly id: string;
    readonly plugin: string;
    readonly enabled: boolean;
    readonly overriddenBy: string | null;
    /** The replacing value's own id, when it differs from the entry's. */
    readonly replacement?: string;
    readonly before: readonly string[];
    readonly after: readonly string[];
  }[];
  readonly executor: "single";
  /** Provider of each Backend contract. */
  readonly backends: Readonly<Record<string, string>>;
  /** Changes whenever the resolved Plugins, their configs or the Registry would. */
  readonly hash: string;
}

/** An engine instance: the caller owns it and advances it with `step`. */
export interface App {
  readonly mode: AppMode;
  readonly registry: Registry;
  /** Read and change it directly between Steps. */
  readonly world: World;
  /** Systems write to it through their `logger()` param, the Host directly with source `host`. */
  readonly log: Log;
  /** Milliseconds the last Step spent in each Schedule and System; empty when the Host has no clock. */
  readonly timings: Readonly<Record<string, Readonly<Record<string, number>>>>;
  /** True while a Step runs. */
  readonly stepping: boolean;
  /** Runs each Plugin's `start` in Plugin order; the App steps only after this. */
  start(): Promise<void>;
  /** Advances one frame by `dt` seconds. */
  step(dt: number): void;
  /** Runs `dispose` of each started Plugin in reverse order. */
  dispose(): Promise<void>;
  registryReport(): RegistryReport;
  scheduleReport(): ScheduleReport;
}

type AppConfig = { seed: number; fixedStep: number; maxFixedSteps: number };

/** Registers what every App has: the Step's main sequence and the time and random Resources. */
const AppPlugin: Plugin<AppConfig> = definePlugin({
  name: "icicle.app",
  defaults: { seed: 0, fixedStep: 1 / 60, maxFixedSteps: 4 },
  build(app) {
    mainSchedules.forEach((id, i) => {
      const simulation = id === Startup || id === FixedUpdate || id === Update;
      app.add(ScheduleKind, simulation ? { id, edit: "skip" } : { id });
      const previous = mainSchedules[i - 1];
      if (previous) app.order(ScheduleKind, id, { after: [previous] });
    });
    app.add(ResourceKind, Time).add(ResourceKind, FixedTime).add(ResourceKind, Rng);
    app.add(ComponentKind, ChildOf).add(ResourceKind, Hierarchy).add(ComponentKind, SceneId);
  },
});

const noHost: Host = { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1 };

/** How many System runs pass between clamping old change ticks. */
const CLAMP_EVERY = 2 ** 28;

/** Resolves the Plugins, runs every `build`, and freezes the Registry and schedules; throws AppBuildError. */
export function createApp(options: AppOptions): App {
  const host = options.host ?? noHost;
  const mode = options.mode ?? "play";
  const edit = mode === "edit";
  const resolution = resolvePlugins([AppPlugin, ...options.plugins], options);
  const builder = createRegistryBuilder({ requires: resolution.graph });
  const placements = new Map<string, Placement>();
  for (const { plugin, config } of resolution.plugins) {
    const name = plugin.name;
    const app: AppBuilder = {
      add(kind, value) {
        builder.add(name, kind, value);
        return app;
      },
      replace(kind, id, value) {
        builder.replace(name, kind, id, value);
        return app;
      },
      disable(kind, id) {
        builder.disable(name, kind, id);
        return app;
      },
      order(kind, id, anchors) {
        builder.order(name, kind, id, anchors);
        return app;
      },
      addSystems(schedule, systems, { in: sets = [], ...anchors } = {}) {
        for (const s of systems) {
          builder.add(name, SystemKind, s);
          if (!placements.has(s.id)) placements.set(s.id, { schedule, sets });
          if (anchors.before || anchors.after) builder.order(name, SystemKind, s.id, anchors);
        }
        return app;
      },
    };
    plugin.build(app, config);
  }
  const registry = builder.build();
  const { schedules, report } = buildSchedules(registry, placements, options.ambiguity ?? "warn");
  const world = createWorld(registry) as WorldData;

  const appConfig = (resolution.plugins[0] as ResolvedPlugin).config as AppConfig;
  world.insertResource(FixedTime, { step: appConfig.fixedStep, maxSteps: appConfig.maxFixedSteps });
  world.insertResource(Rng, { state: appConfig.seed });
  const time = resourceCursor(world, Time, true);
  const fixed = resourceCursor(world, FixedTime, true);
  const log = createLog(() => time.frame);

  const runs = new Map(
    schedules.map((s) => {
      // Bound in linear order, so replaying the buffers in order sorts Commands by System position.
      const buffers: CommandBuffer[] = [];
      const systems = s.systems
        .filter((f) => f.enabled && (!edit || f.edit === "run"))
        .map(({ entry, access }) => ({
          system: entry.value,
          exclusive: access.exclusive,
          params: bindParams(entry.value, world, buffers, log),
        }));
      return [s.id, { systems, buffers }];
    }),
  );
  const now = host.now?.bind(host);
  let scheduleMs: Record<string, number> = {};
  let systemMs: Record<string, number> = {};
  const advanceTick = (): void => {
    world.tick = (world.tick + 1) >>> 0;
    if (world.tick % CLAMP_EVERY === 0) clampTicks(world);
  };
  // The Single-Thread Executor: Systems one by one in linear order.
  const run = (id: string): void => {
    const { systems, buffers } = runs.get(id) ?? { systems: [], buffers: [] };
    const sync = (): void => {
      for (const buffer of buffers) buffer.replay(world);
    };
    for (const { system, exclusive, params } of systems) {
      advanceTick();
      if (exclusive) sync();
      if (!now) system.run(params());
      else {
        const start = now();
        system.run(params());
        systemMs[system.id] = (systemMs[system.id] ?? 0) + now() - start;
      }
      if (exclusive) sync();
    }
    // Commands, and writes until the next System run, get a tick newer than every System's last run.
    advanceTick();
    sync();
  };

  const ctx: PluginContext = { registry, world, host };
  let state: "created" | "starting" | "started" | "disposed" = "created";
  const started: ResolvedPlugin[] = [];
  let stepping = false;
  let ranStartup = false;
  const registryReport = makeRegistryReport(registry, resolution.plugins, resolution.backends);

  return {
    mode,
    registry,
    world,
    log,
    get timings() {
      return now ? { schedules: scheduleMs, systems: systemMs } : {};
    },
    get stepping() {
      return stepping;
    },
    async start() {
      if (state !== "created") throw new Error("The App has already been started.");
      state = "starting";
      for (const resolved of resolution.plugins) {
        await resolved.plugin.start?.(ctx, resolved.config);
        started.push(resolved);
      }
      state = "started";
    },
    step(dt) {
      if (stepping)
        throw new Error("A Step is already running; Systems cannot step their own App.");
      if (state !== "started") throw new Error(`The App cannot step: it is ${state}, not started.`);
      if (!(Number.isFinite(dt) && dt >= 0)) {
        throw new RangeError(`dt must be a finite number of seconds >= 0, not ${dt}.`);
      }
      stepping = true;
      scheduleMs = {};
      systemMs = {};
      try {
        // Time is World state, so Edit Mode never moves it.
        if (!edit) {
          time.dt = dt;
          time.elapsed += dt;
        }
        for (const { id } of schedules) {
          const start = now?.() ?? 0;
          if (id === Startup) {
            if (!ranStartup) run(id);
          } else if (id === FixedUpdate) {
            if (edit) continue;
            fixed.accumulator += dt;
            time.dt = fixed.step;
            for (let n = 0; fixed.step > 0 && fixed.accumulator >= fixed.step; n++) {
              // Whole fixed steps past the limit are dropped; the partial one carries over.
              if (n === fixed.maxSteps) fixed.accumulator %= fixed.step;
              else {
                fixed.accumulator -= fixed.step;
                run(id);
              }
            }
            time.dt = dt;
          } else run(id);
          if (now) scheduleMs[id] = now() - start;
        }
        world.messages.endStep();
        ranStartup = true;
        if (!edit) time.frame += 1;
      } finally {
        stepping = false;
      }
    },
    async dispose() {
      state = "disposed";
      for (const resolved of started.reverse()) {
        await resolved.plugin.dispose?.(ctx, resolved.config);
      }
      started.length = 0;
    },
    registryReport: () => registryReport,
    scheduleReport: () => report,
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

function makeRegistryReport(
  registry: Registry,
  plugins: readonly ResolvedPlugin[],
  backends: Readonly<Record<string, string>>,
): RegistryReport {
  const kinds = registry.kinds();
  const body = {
    plugins: plugins.map(({ plugin, config, requires, addedBy }) => ({
      name: plugin.name,
      config,
      defaults: plugin.defaults ?? {},
      requires,
      provides: plugin.provides ?? null,
      addedBy,
    })),
    kinds: kinds.map((k) => ({ id: k.id, verbs: k.verbs })),
    entries: kinds.flatMap((kind) =>
      registry.entries<{ id: string }>(kind).map((e) => ({
        kind: kind.id,
        id: e.id,
        plugin: e.plugin,
        enabled: e.enabled,
        overriddenBy: e.overriddenBy,
        ...(e.value.id !== e.id && { replacement: e.value.id }),
        before: e.before,
        after: e.after,
      })),
    ),
    executor: "single" as const,
    backends,
  };
  return { ...body, hash: hash64(JSON.stringify(body)) };
}

import type { Optional } from "@icicle-engine/types";
import { AssetEvent, type Assets, AssetsResource, applyAssetLoads, createAssets } from "./asset.ts";
import { ScriptAssetKind, ShaderAssetKind } from "./code-kinds.ts";
import type { JsonObject } from "./component.ts";
import { FramePacing, pausedOf, RedrawRequest } from "./driver.ts";
import {
  builtInExecutor,
  createScheduleRuns,
  type ExecutorContext,
  type ExecutorFactory,
  type ScheduleRecording,
  type TaskPoolRunner,
} from "./executor.ts";
import { createFeed, type Feed } from "./feed.ts";
import { hash64 } from "./hash.ts";
import { ChildOf } from "./hierarchy.ts";
import { pageMemory } from "./kernels.ts";
import { createLog, type Log } from "./log.ts";
import { StepNumber } from "./perf.ts";
import {
  type AddressedPlugin,
  type AnyPlugin,
  type AppBuilder,
  definePlugin,
  type Host,
  type Plugin,
  type PluginContext,
  type PluginRef,
  type Resolution,
  type ResolvedPlugin,
  resolvePlugins,
  type TaskWorker,
} from "./plugin.ts";
import type {
  ExecutorChoice,
  RegistryReport,
  StepProfile,
  StepProfileEntry,
} from "./protocol-client.ts";
import {
  AppBuildError,
  applyRegistrable,
  type BuildIssue,
  createRegistryBuilder,
  idOf,
  type RegisterItem,
  type Registrable,
  type Registry,
} from "./registry.ts";
import { SceneId } from "./scene-id.ts";
import {
  SceneAssetKind,
  SceneInstance,
  SpawnedScene,
  spawnSceneInstances,
} from "./scene-instance.ts";
import {
  type AmbiguityPolicy,
  buildSchedules,
  defineSchedule,
  FixedUpdate,
  type FrozenSchedule,
  mainSchedules,
  type Placement,
  type ScheduleReport,
  Startup,
  Update,
} from "./schedule.ts";
import { createScreen, ScreenMessages } from "./screen.ts";
import { resourceCursor, SystemKind } from "./system.ts";
import { createTaskPool, type TaskPool, type TaskWorkerLifeline } from "./task-pool.ts";
import { FixedTime, Rng, Time } from "./time.ts";
import { createWorld, type World, type WorldData } from "./world.ts";

export type { ExecutorChoice, RegistryReport } from "./protocol-client.ts";

export interface AppOptions {
  /** Root Plugins, Plugin Groups and Backend contract ids, in order. */
  readonly plugins: readonly PluginRef[];
  readonly host?: Host;
  /**
   * `auto` picks the Parallel Executor when the Host can share memory, block and start Task Pool
   * Workers, and every root Plugin is addressed; the Registry Report says what it picked and why.
   * A factory gives a third-party Executor instead.
   */
  readonly executor?: "auto" | "single" | "parallel" | ExecutorFactory;
  /** Workers of the App's Task Pool, when its Executor takes one; max(1, coreBudget − 2) by default. */
  readonly workers?: number;
  /** Collect the Step Profile when the Host has a clock; on by default. */
  readonly profile?: boolean;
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

/** An engine instance: the caller owns it and advances it with `step`. */
export interface App {
  readonly mode: AppMode;
  /**
   * The Instance Id: random, and new for every App built, so a client tells an App built again
   * under the same appId from the one it reached before.
   */
  readonly instance: string;
  /** What the Host provides; a single-threaded Host without a GPU or files by default. */
  readonly host: Host;
  /** Threads the Executor runs Systems on: the Task Pool Workers, or 1 when the App has no Task Pool. */
  readonly threads: number;
  readonly registry: Registry;
  /** Read and change it directly between Steps. */
  readonly world: World;
  /** Loads requested between Steps take effect at the start of a later Step. */
  readonly assets: Assets;
  /** Systems write to it through their `logger()` param, the Host directly with source `host`. */
  readonly log: Log;
  /** Timings and concurrency ratios from the last completed Step; empty without a Host clock. */
  readonly timings: Readonly<Record<string, Readonly<Record<string, number>>>>;
  readonly profile: StepProfile;
  /** The Step Profiles of the last 300 Steps by Step number; a Step that threw or went unprofiled has none. */
  readonly profiles: Feed<StepProfileEntry>;
  /** True while a Step runs. */
  readonly stepping: boolean;
  /** Starts Plugins in order. A failed start disposes the App before rejecting. */
  start(): Promise<void>;
  /** Advances one frame by `dt` seconds. */
  step(dt: number): void;
  /**
   * Redraws without a Step: runs once the Systems an Edit Mode Step runs, startup aside, leaving
   * Time, fixed update, Messages and the Step Profile alone. False, running nothing, before the
   * first Step.
   */
  redraw(): boolean;
  /** Calls `listener` after every Step or Redraw that completes from now on. */
  onStep(listener: () => void): void;
  /** Stops startup and disposes started Plugins in reverse order, then the Executor and Task Pool. */
  dispose(): Promise<void>;
  registryReport(): RegistryReport;
  scheduleReport(): ScheduleReport;
}

type AppConfig = { seed: number; fixedStep: number; maxFixedSteps: number };

const mainScheduleEntries = mainSchedules.map((id, i) => {
  const simulation = id === Startup || id === FixedUpdate || id === Update;
  const previous = mainSchedules[i - 1];
  return defineSchedule(id, {
    ...(simulation && { edit: "skip" }),
    ...(previous && { after: [previous] }),
  });
});

/** Registers what every App has: the Step's main sequence and the time and random Resources. */
const AppPlugin: Plugin<AppConfig> = definePlugin({
  name: "icicle.app",
  defaults: { seed: 0, fixedStep: 1 / 60, maxFixedSteps: 4 },
  register: [
    mainScheduleEntries,
    Time,
    FixedTime,
    Rng,
    FramePacing,
    StepNumber,
    RedrawRequest,
    ScreenMessages,
    ChildOf,
    SceneId,
    AssetsResource,
    AssetEvent,
    SceneAssetKind,
    ScriptAssetKind,
    ShaderAssetKind,
    SceneInstance,
    SpawnedScene,
    applyAssetLoads,
    spawnSceneInstances,
  ],
});

const noHost: Host = { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1 };
/** The App options a Task Pool Worker rebuilds the Registry and schedules with. */
export type AssembleOptions = Pick<AppOptions, "without" | "configure" | "ambiguity">;

function expandItems(app: AppBuilder, items: readonly RegisterItem[]): void {
  for (const item of items) {
    if (!item) continue;
    if (Array.isArray(item)) expandItems(app, item);
    else applyRegistrable(item as Registrable, app);
  }
}

/** Resolves the Plugins, runs every `build`, and freezes the Registry and schedules. */
export function assemble(
  plugins: readonly PluginRef[],
  options: AssembleOptions,
): {
  resolution: Resolution;
  registry: Registry;
  schedules: FrozenSchedule[];
  report: ScheduleReport;
} {
  const resolution = resolvePlugins([AppPlugin, ...plugins], options);
  const builder = createRegistryBuilder({ requires: resolution.graph });
  const placements = new Map<string, Placement>();
  const added = new Map<unknown, unknown[]>();
  const builders = resolution.plugins.map(({ plugin }) => {
    const name = plugin.name;
    const app: AppBuilder = {
      add(kind, value) {
        builder.add(name, kind, value);
        added.set(kind, [...(added.get(kind) ?? []), value]);
        return app;
      },
      added: (kind) => (added.get(kind) ?? []) as never,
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
        const scheduleId = idOf(schedule);
        const setIds = sets.map(idOf);
        for (const s of systems) {
          builder.add(name, SystemKind, s);
          if (!placements.has(s.id)) placements.set(s.id, { schedule: scheduleId, sets: setIds });
          if (anchors.before || anchors.after) builder.order(name, SystemKind, s.id, anchors);
        }
        return app;
      },
      register(...items) {
        expandItems(app, items);
        return app;
      },
    };
    return app;
  });
  for (const [i, { plugin, config }] of resolution.plugins.entries()) {
    plugin.build(builders[i] as AppBuilder, config);
  }
  for (const [i, { plugin, config }] of resolution.plugins.entries()) {
    plugin.finish?.(builders[i] as AppBuilder, config);
  }
  const registry = builder.build();
  const built = buildSchedules(registry, placements, options.ambiguity ?? "warn");
  return { resolution, registry, ...built };
}

/** Resolves the Plugins, runs every `build`, and freezes the Registry and schedules; throws AppBuildError. */
export function createApp(options: AppOptions): App {
  const host = options.host ?? noHost;
  const mode = options.mode ?? "play";
  const edit = mode === "edit";
  const custom = typeof options.executor === "function" ? options.executor : undefined;
  const choice = custom ? undefined : chooseExecutor(options, host);
  const { resolution, registry, schedules, report } = assemble(options.plugins, options);
  const parallel = choice?.kind === "parallel";
  // A third-party Executor may take the Task Pool, which needs the World in shared memory.
  const shared = parallel || (!!custom && parallelIssues("taskPool", options, host).length === 0);
  const world = createWorld(registry, { shared, memory: pageMemory() }) as WorldData;

  const appConfig = (resolution.plugins[0] as ResolvedPlugin).config as AppConfig;
  world.insertResource(FixedTime, { step: appConfig.fixedStep, maxSteps: appConfig.maxFixedSteps });
  world.insertResource(Rng, { state: appConfig.seed });
  const assets = createAssets(registry, {
    ...(host.files && { files: host.files }),
    get assignIds() {
      return host.assignIds;
    },
    warn: (message) => log.write("warn", "icicle.assets", message),
  });
  world.insertResource(AssetsResource, assets);
  const stepNumber: StepNumber = { value: -1 };
  world.insertResource(StepNumber, stepNumber);
  const time = resourceCursor(world, Time, true);
  const fixed = resourceCursor(world, FixedTime, true);
  const log = createLog(() => time.frame);
  const now = host.now?.bind(host);
  const screen = createScreen({
    now,
    driven: () => pausedOf(app) !== undefined,
    realTime: () => (edit ? pausedOf(app) !== undefined : pausedOf(app) === true),
    changed: () => {
      if (!stepping) world.resource(RedrawRequest)?.request();
    },
  });
  world.insertResource(ScreenMessages, screen);
  const collectProfile = now !== undefined && options.profile !== false;
  let profile: StepProfile = { spans: [], schedules: [] };
  // shortcut: keeps the last 300 Steps; raise it if a panel needs more history.
  const profiles = createFeed<StepProfileEntry>(300);
  let systemMs: Record<string, number> = {};
  const runs = createScheduleRuns(world, schedules, {
    edit,
    log,
    screen,
    now,
    ms: () => systemMs,
    kind: () => executor.kind,
  });
  const workers = options.workers ?? Math.max(1, host.coreBudget - 2);
  if (!(Number.isInteger(workers) && workers >= 1)) {
    throw new RangeError(`workers must be a whole number >= 1, not ${workers}.`);
  }
  let pool: Optional<TaskPool>;
  let poolRunner: Optional<TaskPoolRunner>;
  let built = false;
  const executorContext: ExecutorContext = {
    world,
    get profile() {
      return profile;
    },
    begin: runs.begin,
    single: () => builtInExecutor(executorContext),
    taskPool() {
      if (poolRunner) return poolRunner;
      // The Registry Report, which Task Pool Workers check, gives the Workers, so the pool is fixed at build.
      if (built) {
        throw new Error(
          `Executor "${executor.kind}" took the App's Task Pool after the App was built; take it while the Executor factory runs.`,
        );
      }
      const issues = parallelIssues("taskPool", options, host);
      if (issues.length > 0) throw new AppBuildError(issues);
      poolRunner = runs.pool(() => pool as TaskPool, workers);
      return poolRunner;
    },
  };
  const executor =
    custom?.(executorContext) ??
    builtInExecutor(executorContext, parallel ? executorContext.taskPool() : undefined);
  built = true;

  const registryReport = makeRegistryReport(registry, resolution.plugins, resolution.backends, {
    ...(choice ?? { kind: executor.kind, reason: "The App options give it." }),
    ...(poolRunner && { workers }),
  });
  pool = poolRunner
    ? createTaskPool(
        host.spawnTaskWorker?.bind(host) as (l: TaskWorkerLifeline) => TaskWorker,
        workers,
        {
          roots: options.plugins.map((r) => {
            if (typeof r === "string") return r;
            const { plugin, ...address } = r as AddressedPlugin;
            return address;
          }),
          options: {
            ...(options.without && { without: options.without }),
            ...(options.configure && { configure: options.configure }),
            ...(options.ambiguity && { ambiguity: options.ambiguity }),
          },
          executor: registryReport.executor,
          registryHash: registryReport.hash,
          scheduleHash: report.hash,
          ...(collectProfile &&
            host.timeOrigin !== undefined && {
              profileTimeOrigin: host.timeOrigin,
            }),
          ...(world.kernels && {
            memory: world.kernels.memory,
            threads: Array.from({ length: workers }, () => world.threadMemory()),
          }),
        },
      )
    : undefined;
  let scheduleMs: Record<string, number> = {};
  const run = (id: string, recording?: ScheduleRecording, editOnly?: boolean): void =>
    runs.run(executor, id, recording, editOnly);

  const stepListeners: (() => void)[] = [];
  const onStep = (listener: () => void): void => void stepListeners.push(listener);
  const ctx: PluginContext = { registry, world, host, onStep };
  let state: "created" | "starting" | "started" | "disposed" = "created";
  const started: ResolvedPlugin[] = [];
  const stopStarting = Promise.withResolvers<void>();
  let starting: Optional<Promise<void>>;
  let disposing: Optional<Promise<void>>;
  let stepping = false;
  let ranStartup = false;
  const assertNotStepping = () => {
    if (stepping) throw new Error("A Step is already running; Systems cannot step their own App.");
  };

  const assertStarting = () => {
    if (state === "disposed") throw new Error("The App was disposed during startup.");
  };
  async function startApp(): Promise<void> {
    // Disposing can stop waiting for a Worker to start. Hooks already running must complete.
    await Promise.race([pool?.ready, stopStarting.promise]);
    assertStarting();
    await executor.start();
    assertStarting();
    await assets.startIds();
    for (const resolved of resolution.plugins) {
      assertStarting();
      await resolved.plugin.start?.(ctx, resolved.config);
      started.push(resolved);
    }
    assertStarting();
    state = "started";
  }
  async function disposeStarted(): Promise<void> {
    await starting?.catch(() => {});
    const cleanup = [
      ...started.reverse().map(
        ({ plugin, config }) =>
          () =>
            plugin.dispose?.(ctx, config),
      ),
      () => executor.dispose(),
      () => pool?.terminate(),
      () => assets.dispose(),
      () => screen.dispose(),
    ];
    started.length = 0;
    const errors: unknown[] = [];
    for (const release of cleanup) {
      try {
        await release();
      } catch (error) {
        errors.push(error);
      }
    }
    if (errors.length === 1) throw errors[0];
    if (errors.length > 1) throw new AggregateError(errors, "Multiple App cleanup steps failed.");
  }
  function dispose(): Promise<void> {
    if (disposing === undefined) {
      state = "disposed";
      stopStarting.resolve();
      disposing = disposeStarted();
    }
    return disposing;
  }

  const app: App = {
    mode,
    // getRandomValues, unlike randomUUID, works outside a secure context too.
    instance: Array.from(crypto.getRandomValues(new Uint8Array(8)), (b) =>
      b.toString(16).padStart(2, "0"),
    ).join(""),
    host,
    threads: pool ? workers : 1,
    registry,
    world,
    assets,
    log,
    get timings() {
      if (!now) return {};
      return {
        schedules: scheduleMs,
        systems: systemMs,
        ...(collectProfile && {
          concurrency: Object.fromEntries(
            profile.schedules.map((s) => [s.schedule, s.concurrency]),
          ),
          criticalPath: Object.fromEntries(
            profile.schedules.map((s) => [s.schedule, s.criticalPathMs]),
          ),
        }),
      };
    },
    get profile() {
      return profile;
    },
    profiles,
    get stepping() {
      return stepping;
    },
    async start() {
      if (state !== "created") throw new Error("The App has already been started.");
      state = "starting";
      starting = startApp();
      try {
        await starting;
      } catch (error) {
        await dispose().catch((cleanup) => {
          log.write("error", "icicle.app", `App cleanup after startup failed: ${cleanup}`);
        });
        throw error;
      }
    },
    step(dt) {
      assertNotStepping();
      if (state !== "started") throw new Error(`The App cannot step: it is ${state}, not started.`);
      if (!(Number.isFinite(dt) && dt >= 0)) {
        throw new RangeError(`dt must be a finite number of seconds >= 0, not ${dt}.`);
      }
      stepping = true;
      // A failed Step keeps its number, so no two Steps share one.
      const step = ++stepNumber.value;
      const timeFrame = time.frame;
      const previousScheduleMs = scheduleMs;
      const previousSystemMs = systemMs;
      scheduleMs = {};
      systemMs = {};
      const frame: Optional<{
        spans: StepProfile["spans"][number][];
        schedules: StepProfile["schedules"][number][];
      }> = collectProfile ? { spans: [], schedules: [] } : undefined;
      const startMs = frame && now ? now() : 0;
      let entry: Optional<StepProfileEntry>;
      try {
        screen.step(edit ? 0 : dt);
        // Time is World state, so Edit Mode never moves it.
        if (!edit) {
          time.dt = dt;
          time.elapsed += dt;
        }
        for (const { id } of schedules) {
          const start = now?.() ?? 0;
          const recording = frame
            ? { spans: frame.spans, iteration: 0, workMs: 0, criticalPathMs: 0, criticalPath: [] }
            : undefined;
          if (id === Startup) {
            if (!ranStartup) run(id, recording);
          } else if (id === FixedUpdate) {
            if (edit) continue;
            fixed.accumulator += dt;
            time.dt = fixed.step;
            for (let n = 0; fixed.step > 0 && fixed.accumulator >= fixed.step; n++) {
              // Whole fixed steps past the limit are dropped; the partial one carries over.
              if (n === fixed.maxSteps) fixed.accumulator %= fixed.step;
              else {
                fixed.accumulator -= fixed.step;
                if (recording) recording.iteration = n;
                run(id, recording);
              }
            }
            time.dt = dt;
          } else run(id, recording);
          if (now) {
            const wallMs = now() - start;
            scheduleMs[id] = wallMs;
            if (frame && recording) {
              const { workMs, criticalPathMs, criticalPath } = recording;
              frame.schedules.push({
                schedule: id,
                wallMs,
                workMs,
                concurrency: wallMs > 0 ? workMs / wallMs : 0,
                criticalPathMs,
                criticalPath,
              });
            }
          }
        }
        world.messages.endStep();
        ranStartup = true;
        if (!edit) time.frame += 1;
        if (frame && now) {
          profile = frame;
          const wallMs = now() - startMs;
          entry = { step, frame: timeFrame, startMs, wallMs, ...frame };
        }
      } catch (error) {
        scheduleMs = previousScheduleMs;
        systemMs = previousSystemMs;
        throw error;
      } finally {
        // Every Step takes a cursor, so a cursor is a Step number.
        profiles.push(entry);
        stepping = false;
      }
      for (const listener of stepListeners) listener();
    },
    redraw() {
      assertNotStepping();
      if (state !== "started" || !ranStartup) return false;
      stepping = true;
      // System milliseconds stay those of the last Step.
      const stepSystemMs = systemMs;
      systemMs = {};
      try {
        for (const { id } of schedules) {
          if (id !== Startup && id !== FixedUpdate) run(id, undefined, true);
        }
      } finally {
        systemMs = stepSystemMs;
        stepping = false;
      }
      for (const listener of stepListeners) listener();
      return true;
    },
    onStep,
    dispose,
    registryReport: () => registryReport,
    scheduleReport: () => report,
  };
  return app;
}

/** Picks the Executor before the Plugins resolve; throws AppBuildError when the Parallel Executor is asked for and cannot run. */
function chooseExecutor(options: AppOptions, host: Host): ExecutorChoice {
  const asked = options.executor ?? "auto";
  if (asked === "single") return { kind: "single", reason: "The App options ask for it." };
  const issues = parallelIssues("parallel", options, host);
  if (asked === "parallel" && issues.length > 0) throw new AppBuildError(issues);
  const problem = issues[0]?.message;
  if (problem) return { kind: "single", reason: problem };
  return {
    kind: "parallel",
    reason: "The Host can share memory and start threads, and every root Plugin is addressed.",
  };
}

/** Why a Task Pool cannot run on `host` with these root Plugins; `id` names what asked for it. */
function parallelIssues(id: string, options: AppOptions, host: Host): BuildIssue[] {
  const hostProblem = !host.sharedMemory
    ? "The Host cannot share memory between threads."
    : !host.canBlock
      ? "The App Thread cannot block to wait for the Task Pool."
      : !(host.threads && host.spawnTaskWorker)
        ? "The Host cannot start Task Pool Workers."
        : undefined;
  const loose = options.plugins.find((r) => typeof r !== "string" && !("module" in r));
  const looseName = loose && (Array.isArray(loose) ? loose[0].name : (loose as AnyPlugin).name);
  const rootProblem =
    looseName &&
    `Root Plugin "${looseName}" is not given by address, so Task Pool Workers cannot rebuild the App.`;
  const issue = (code: string, message: string, plugins: string[], hint: string) => ({
    code,
    kind: "executor",
    id,
    plugins,
    message,
    hint,
  });
  return [
    ...(hostProblem
      ? [
          issue(
            "executor/unsupported-host",
            hostProblem,
            [],
            "Use the Single-Thread Executor on this Host.",
          ),
        ]
      : []),
    ...(rootProblem
      ? [
          issue(
            "executor/not-rebuildable",
            rootProblem,
            [looseName],
            "Give each root Plugin as await importPlugin({ module, export, config }), or use the Single-Thread Executor.",
          ),
        ]
      : []),
  ];
}

/** The Registry Report of a built App; a Task Pool Worker rebuilds it to check it got the same Registry. */
export function makeRegistryReport(
  registry: Registry,
  plugins: readonly ResolvedPlugin[],
  backends: Readonly<Record<string, string>>,
  executor: ExecutorChoice,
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
    executor,
    backends,
  };
  return { ...body, hash: hash64(JSON.stringify(body)) };
}

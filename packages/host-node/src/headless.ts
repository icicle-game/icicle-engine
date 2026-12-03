import { readFile, stat } from "node:fs/promises";
import { join, relative, resolve, sep } from "node:path";
import {
  type AddressedPlugin,
  type AnyPlugin,
  type App,
  AppBuildError,
  type AppMode,
  addressedInspectionPlugin,
  createApp,
  createInspectionClient,
  createScriptRunner,
  type Difference,
  diffWorlds,
  type ExecutorAddress,
  IcicleError,
  type InspectionMethods,
  importExecutor,
  type JsonObject,
  type LogLevel,
  loadScene,
  NotFoundError,
  type Nullable,
  type OpenedProject,
  type Optional,
  openProject as openProjectFiles,
  type PluginRef,
  type RunScript,
  readRunScript,
  readScene,
  type Scene,
  SceneError,
  type ScriptRunner,
  type StepOutcome,
  saveScene,
  sceneText,
  serveInspection,
  type WorldDifference,
  worldDetail,
  worldHash,
} from "@icicle-engine/core";
import { assetIdScanner, writeWhole } from "@icicle-engine/node-io";
import {
  type AssetMount,
  assetDirectories,
  bakedDirectories,
  bakedMounts,
  projectMounts,
  rootMount,
} from "./file-asset-source.ts";
import { moduleUrl } from "./game-revision.ts";
import { expectGolden, type GoldenResult, type Tolerance } from "./golden.ts";
import type { NodeGpuOptions } from "./node-gpu.ts";
import { nodeHost, type SharedHostFields } from "./node-host.ts";
import { decodePng } from "./png.ts";

export interface RunOptions {
  /**
   * The Game's Plugin, the path of a module whose default export is it, or a Project directory,
   * whose directories are then mounted and whose start Scene is the default of `scene`.
   */
  readonly game: AnyPlugin | string;
  /**
   * A Scene, or the path of a Scene file, from the Project directory or else `root`, loaded before
   * the first Step.
   */
  readonly scene?: Scene | string;
  /** Steps to run; by default the Run Script's last frame, or 1 without one. */
  readonly frames?: number;
  /** Seconds per Step; 1/60 by default. */
  readonly dt?: number;
  readonly seed?: number;
  /**
   * `parallel` needs the Game by path, so Task Pool Workers can rebuild the App. An address
   * imports a third-party ExecutorFactory.
   */
  readonly executor?: "auto" | "single" | "parallel" | ExecutorAddress;
  /** Task Pool Workers, when the Executor takes a Task Pool. */
  readonly workers?: number;
  readonly mode?: AppMode;
  /** Plugins to leave out, unless a remaining Plugin requires them. */
  readonly without?: readonly string[];
  /** Config by Plugin name; `seed` wins over `icicle.app`'s. */
  readonly configure?: Readonly<Record<string, JsonObject>>;
  /**
   * A directory served as the Asset Source `icicle.files`, mounted at the root; for a Project, the
   * directory of its assets.
   */
  readonly assets?: string;
  /** The directories Asset Sources serve, in place of `assets`. */
  readonly mounts?: readonly AssetMount[];
  /** Whether `mounts` hold what `icicle bake` wrote. */
  readonly baked?: boolean;
  /** The root of Host IO, such as `scene.save`'s path: the Project directory; the working directory by default. */
  readonly root?: string;
  /** The GPU adapter; `software` (lavapipe) by default. */
  readonly gpu?: NodeGpuOptions["adapter"];
  /** A Run Script, or the path of one. */
  readonly script?: RunScript | string;
  /** Screenshots, each a `render.screenshot` call; named `frame-<frame>` by default. */
  readonly shots?: readonly { frame: number; name?: string; tolerance?: Tolerance }[];
  /** Where shots are written, from the Project root; `.icicle/out` by default. */
  readonly out?: string;
  /** The directory of Golden Images, `<name>.png`, that shots are compared with. */
  readonly golden?: string;
  /** For every shot that sets none itself. */
  readonly tolerance?: Tolerance;
  /** The World Hash the run must end with. */
  readonly expectHash?: string;
  /** Records the World Hash of every N-th frame, from frame 0, in the Run Result's `hashes`. */
  readonly hashEvery?: number;
  /** Where to write the end Scene. */
  readonly save?: string;
  /** Refuses write and control Run Script calls (and `save`) with `icicle.forbidden`. */
  readonly readOnly?: Optional<boolean>;
  /** Receives each log record as one JSON line; stderr by default. */
  readonly log?: { write(line: string): unknown };
}

/** An IcicleError as JSON. */
export type RunError = NonNullable<StepOutcome["error"]>;

export interface RunResult {
  /** True when exitCode is 0. */
  readonly ok: boolean;
  /** 0 success, 1 failed assertion, 2 bad input, 3 runtime error, 4 environment error. */
  readonly exitCode: 0 | 1 | 2 | 3 | 4;
  /** The module path, or the Plugin's name. */
  readonly game: string;
  readonly seed: number;
  readonly dt: number;
  /** Steps run. */
  readonly frames: number;
  /** Null when the run stopped on an error before its end. */
  readonly worldHash: Nullable<string>;
  /** With `hashEvery`: the World Hash of each N-th frame, after that frame's Run Script calls. */
  readonly hashes?: readonly { frame: number; hash: string }[];
  /** With `hashEvery`: what replays the run, paths made absolute, for `diffRuns`. */
  readonly inputs?: RunInputs;
  readonly uncovered: readonly string[];
  /** Successful shots: what `render.screenshot` returned, and the Golden Image comparison. */
  readonly shots: readonly (Record<string, unknown> & { golden?: GoldenResult })[];
  /** Run Script steps with an expect, then the expected hash. */
  readonly expects: readonly { index: number; ok: boolean; diff?: readonly Difference[] }[];
  readonly errors: readonly RunError[];
  readonly logCounts: Readonly<Record<LogLevel, number>>;
  /** `perf.read` at the end; null when the App never started. */
  readonly perf: Nullable<InspectionMethods["perf.read"]["result"]>;
  /** The Executor the App ran on, as `app.info` names it; null when the App never started. */
  readonly executor: Nullable<string>;
  /** The threads that Executor ran Systems on; null when the App never started. */
  readonly threads: Nullable<number>;
}

/** The options that decide a run's World, and so replay it. */
export type RunInputs = AppInputs & Pick<RunOptions, "script">;
const replayed = [
  "game",
  "scene",
  "seed",
  "executor",
  "workers",
  "gpu",
  "mode",
  "without",
  "configure",
  "assets",
  "mounts",
  "baked",
  "root",
  "script",
] as const;
const paths: readonly string[] = ["game", "scene", "assets", "root", "script"];

function inputsOf(options: RunOptions): RunInputs {
  const given = replayed.filter((key) => options[key] !== undefined);
  return Object.fromEntries(
    given.map((key) => {
      const value = options[key];
      return [key, paths.includes(key) && typeof value === "string" ? resolve(value) : value];
    }),
  ) as RunInputs;
}

const inputKinds = [
  "icicle.invalid_input",
  "icicle.invalid_scene",
  "icicle.invalid_script",
  "icicle.method_not_found",
  "icicle.invalid_params",
];
/** The exit code of an error kind: 2 bad input, 4 environment, 3 anything else. */
export const exitCodeOf = (kind: string): 2 | 3 | 4 =>
  kind === "icicle.gpu" ? 4 : inputKinds.includes(kind) ? 2 : 3;

/** Any thrown value as the JSON of an IcicleError. */
export function toRunError(e: unknown): RunError {
  const error =
    e instanceof IcicleError
      ? e
      : e instanceof SceneError
        ? new IcicleError("icicle.invalid_scene", `Invalid Scene: ${e.message}.`, {
            path: e.path,
            ...(e.candidates && { candidates: e.candidates }),
            ...(e.hint && { hint: e.hint }),
          })
        : e instanceof AppBuildError
          ? new IcicleError("icicle.build_failed", e.message, { details: e.issues })
          : new IcicleError("icicle.runtime_error", e instanceof Error ? e.message : String(e));
  const { code, kind, message, hint, path, candidates, details } = error;
  return JSON.parse(JSON.stringify({ code, kind, message, hint, path, candidates, details }));
}

async function readJson<T>(
  source: T | string,
  what: string,
  parse: (text: string) => unknown = JSON.parse,
): Promise<T> {
  if (typeof source !== "string") return source;
  try {
    return parse(await readFile(source, "utf8")) as T;
  } catch (e) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Cannot read the ${what} "${source}": ${(e as Error).message}`,
    );
  }
}

/**
 * The Game Plugin itself, or the default export of the module at its path, loaded from its files
 * anew for a `revision` not loaded yet.
 */
export async function loadGame(
  game: AnyPlugin | string,
  revision?: Optional<number>,
): Promise<AnyPlugin> {
  if (typeof game !== "string") return game;
  try {
    const plugin = (await import(moduleUrl(game, revision))).default as AnyPlugin;
    if (typeof plugin?.build !== "function") throw new Error("its default export is not a Plugin");
    return plugin;
  } catch (e) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Cannot load the Game "${game}": ${(e as Error).message}`,
    );
  }
}

/**
 * The Project whose root is `dir`, or nothing when `dir` is not a directory; with `baked` false,
 * not what `icicle bake` made of it.
 */
export async function openProject(
  dir: string,
  options?: { readonly baked?: boolean },
): Promise<Optional<OpenedProject>> {
  if (!(await stat(dir).catch(() => undefined))?.isDirectory()) return undefined;
  const root = resolve(dir);
  const read = (path: string) =>
    readFile(join(root, path), "utf8").catch((e: NodeJS.ErrnoException) => {
      throw e.code === "ENOENT" ? new NotFoundError(e.message) : e;
    });
  const ids = (dirs: readonly string[], authored: readonly string[]) =>
    assetIdScanner(root, dirs)(authored);
  return openProjectFiles(root, read, { ...options, ids });
}

/** The file to read for the Scene at `path`, absolute or from the Project root. */
export function sceneFileOf(project: OpenedProject, path: string): string {
  const { root } = project;
  const inProject = relative(root, resolve(root, path)).replaceAll(sep, "/");
  return resolve(root, project.sceneFile(inProject));
}

/**
 * `inputs` with a Project directory in `game` swapped for the Project's Game, mounts and start
 * Scene, and a Scene's path made the absolute one of the file to read, baked when the Project is.
 * A Project given `assets` runs on those, baked or not.
 */
export async function projectInputs<T extends AppInputs>(inputs: T): Promise<T> {
  return (await openInputs(inputs)).inputs;
}

async function projectAppInputs<T extends AppInputs>(
  project: OpenedProject,
  game: T["game"],
  inputs: T,
): Promise<T> {
  const { root, manifest, baked } = project;
  const scene = inputs.scene ?? (await project.startScene());
  return {
    ...inputs,
    game,
    assets: undefined,
    mounts: baked
      ? bakedMounts(root, manifest)
      : projectMounts(root, manifest, inputs.assets && resolve(inputs.assets)),
    ...(baked && { baked }),
    root: inputs.root ?? root,
    ...(scene && { scene: typeof scene === "string" ? sceneFileOf(project, scene) : scene }),
  };
}

/** `projectInputs` and the Project they open, if any. */
export async function openInputs<T extends AppInputs>(
  inputs: T,
): Promise<{ readonly inputs: T; readonly project: Optional<OpenedProject> }> {
  const { game, scene: given, assets } = inputs;
  const project =
    typeof game === "string" ? await openProject(game, { baked: assets === undefined }) : undefined;
  if (!project) {
    if (typeof given !== "string") return { inputs, project };
    return { inputs: { ...inputs, scene: resolve(inputs.root ?? ".", given) }, project };
  }
  const swapped = await projectAppInputs(
    project,
    join(project.root, await project.game()) as T["game"],
    inputs,
  );
  return { inputs: swapped, project };
}

/**
 * Opens a packaged Project directory with its statically bundled `game` Plugin, preserving its
 * Asset mounts, Baked Data, root, and start Scene without loading its Game module from disk.
 */
export async function openBundledProject(
  dir: string,
  game: AnyPlugin,
  inputs: Omit<AppInputs, "game"> = {},
): Promise<AppInputs> {
  const project = await openProject(dir, { baked: inputs.assets === undefined });
  if (!project) {
    throw new IcicleError("icicle.invalid_input", `"${resolve(dir)}" is not a Project.`);
  }
  return projectAppInputs(project, game, { ...inputs, game });
}

/** What an App is built and started from. */
export type AppInputs = Pick<
  RunOptions,
  | "game"
  | "scene"
  | "seed"
  | "executor"
  | "workers"
  | "gpu"
  | "mode"
  | "without"
  | "configure"
  | "assets"
  | "mounts"
  | "baked"
  | "root"
>;

/** What a Host's Game Apps are built and started from; without `game` it has none until a Project opens. */
export type LaunchInputs = Omit<AppInputs, "game"> & {
  /** The Game or Project `main` runs. */
  readonly game?: Optional<AppInputs["game"]>;
};

/** What an App Host adds to an App it starts. */
export interface StartOptions {
  readonly extra?: readonly AddressedPlugin[];
  /** Hears each error a Task Pool Worker does not catch, after the App's log. */
  readonly onUncaught?: (message: string) => void;
  /** What an App Host lends the App besides. */
  readonly shared?: SharedHostFields;
  /** The load of the Game's module to run; Node's own, of the first, without one. */
  readonly revision?: Optional<number>;
}

/**
 * Builds the Game's App with the Inspection Protocol and `extra` Plugins on the Node Host, starts
 * it and loads the Scene.
 */
export async function startApp(
  inputs: AppInputs,
  { extra = [], onUncaught, shared = {}, revision }: StartOptions = {},
): Promise<App> {
  const {
    game,
    scene,
    seed = 0,
    executor,
    workers,
    gpu,
    mode,
    without,
    configure,
    assets,
    mounts = assets === undefined ? [] : [rootMount(resolve(assets))],
    baked,
    root,
  } = await projectInputs(inputs);
  const plugin = await loadGame(game, revision);
  const loaded =
    typeof scene === "string" ? await readScene(scene, () => readFile(scene, "utf8")) : scene;
  // Task Pool Workers import the roots again, so the Parallel Executor and a third-party one, which
  // may take the Task Pool, get them by address. The Game is addressed only then, so `auto` keeps a
  // Headless run on the App Thread.
  const gameRef: PluginRef =
    (executor === "parallel" || typeof executor === "object") && typeof game === "string"
      ? { module: moduleUrl(game, revision), plugin }
      : plugin;
  const factory = typeof executor === "object" ? await importExecutor(executor) : executor;
  const app = createApp({
    plugins: [
      addressedInspectionPlugin,
      ...extra,
      ...(mounts.length > 0 ? [(baked ? bakedDirectories : assetDirectories)(mounts)] : []),
      gameRef,
    ],
    host: nodeHost({
      ...shared,
      ...(gpu && { adapter: gpu }),
      ...(root && { root }),
      onUncaught(message) {
        app.log.write("error", "host", message);
        onUncaught?.(message);
      },
    }),
    configure: { ...configure, "icicle.app": { ...configure?.["icicle.app"], seed } },
    ...(factory && { executor: factory }),
    ...(workers && { workers }),
    ...(mode && { mode }),
    ...(without && { without }),
  });
  await app.start();
  try {
    if (loaded) loadScene(app.world, loaded);
    return app;
  } catch (e) {
    await app.dispose();
    throw e;
  }
}

const emptyScript: RunScript = { format: "icicle.run@1", steps: [] };

/**
 * A Headless run: builds the Game's App on the Node Host, loads the Scene, runs the Run Script,
 * shots and Steps, and reports everything as a Run Result. It never throws.
 */
export async function runHeadless(options: RunOptions): Promise<RunResult> {
  const { dt = 1 / 60, seed = 0, out = ".icicle/out", log = process.stderr } = options;
  const errors: RunError[] = [];
  const logCounts = { debug: 0, info: 0, warn: 0, error: 0 };
  const shots: (Record<string, unknown> & { golden?: GoldenResult })[] = [];
  const expects: { index: number; ok: boolean; diff?: readonly Difference[] }[] = [];
  let app: Optional<App>;
  let runner: Optional<ScriptRunner>;
  let cursor = 0;
  const flushLog = () => {
    const { records, cursor: next } = (app as App).log.read({ since: cursor });
    cursor = next;
    for (const r of records) {
      logCounts[r.level]++;
      log.write(`${JSON.stringify(r)}\n`);
    }
  };
  let end: Optional<{ hash: string; uncovered: readonly string[] }>;
  const hashes: { frame: number; hash: string }[] = [];
  const every = options.hashEvery;
  const record = (frame: number) => {
    if (every && frame % every === 0)
      hashes.push({ frame, hash: worldHash((app as App).world).hash });
  };
  let perf: RunResult["perf"] = null;
  let inputs = options;
  try {
    const script = options.script
      ? await readJson(options.script, "Run Script", readRunScript)
      : emptyScript;
    // The Host writes shots under the root of its IO, the Project directory of a Project run.
    inputs = await projectInputs(options);
    const { root = "." } = inputs;
    app = await startApp(inputs);

    if (options.readOnly && options.save) {
      throw new IcicleError("icicle.forbidden", "save is not allowed in readOnly mode.");
    }
    const shotSteps = (options.shots ?? []).map(({ frame, name = `frame-${frame}` }) => ({
      frame,
      call: "render.screenshot",
      params: { name, path: join(out, `${name}.png`) },
    }));
    const combined: RunScript = {
      ...script,
      steps: Array.isArray(script.steps) ? [...script.steps, ...shotSteps] : script.steps,
    };
    runner = createScriptRunner(app, combined, { dt, readOnly: options.readOnly });
    const lastStep =
      combined.steps.length > 0 ? Math.max(...combined.steps.map((s) => s.frame)) : 0;
    const frames = Math.max(options.frames ?? (combined.steps.length > 0 ? lastStep : 1), lastStep);
    // Copies the log out after every Step, so it streams and never overflows.
    const report = await runner.runTo(frames, {
      beforeStep: record,
      afterStep: flushLog,
    });

    const first = script.steps.length;
    for (const step of report.steps) {
      if (step.error) errors.push(step.error);
      if (step.expect) expects.push({ index: step.index, ...step.expect });
      const shot = options.shots?.[step.index - first];
      if (!shot || step.result === undefined) continue;
      const result = step.result as Record<string, unknown> & { name: string; path: string };
      const golden =
        options.golden &&
        (await expectGolden(
          decodePng(await readFile(resolve(root, result.path))),
          join(options.golden, `${result.name}.png`),
          shot.tolerance ?? options.tolerance,
        ));
      shots.push(golden ? { ...result, golden } : result);
    }
    record(runner.frame);
    end = worldHash(app.world);
    if (options.expectHash !== undefined) {
      const ok = end.hash === options.expectHash;
      const diff = [{ path: "hash", expected: options.expectHash, actual: end.hash }];
      expects.push({ index: combined.steps.length, ok, ...(!ok && { diff }) });
    }
    if (options.save) {
      const text = sceneText(saveScene(app.world).scene, app.registry);
      await writeWhole(options.save, new TextEncoder().encode(text));
    }
  } catch (e) {
    errors.push(toRunError(e));
  }
  if (app) {
    flushLog();
    perf = await createInspectionClient(serveInspection(app)).call("perf.read", {});
    await app.dispose().catch((e) => errors.push(toRunError(e)));
  }
  const failed =
    expects.some((x) => !x.ok) ||
    shots.some((s) => s.golden && !["match", "updated"].includes(s.golden.status));
  const exitCode = Math.max(
    failed ? 1 : 0,
    ...errors.map((e) => exitCodeOf(e.kind)),
  ) as RunResult["exitCode"];
  return {
    ok: exitCode === 0,
    exitCode,
    game: typeof options.game === "string" ? options.game : options.game.name,
    seed,
    dt,
    frames: runner?.frame ?? 0,
    worldHash: end?.hash ?? null,
    ...(every !== undefined && { hashes, inputs: inputsOf(inputs) }),
    uncovered: end?.uncovered ?? [],
    shots,
    expects,
    errors,
    logCounts,
    perf,
    executor: app?.registryReport().executor.kind ?? null,
    threads: app?.threads ?? null,
  };
}

/** Where two runs first part. */
export interface RunDivergence {
  /** The first frame whose World Hash differs between the runs; null when none does. */
  readonly frame: Nullable<number>;
  /** What differs at that frame; null when replaying both runs here does not diverge. */
  readonly differences: Nullable<readonly WorldDifference[]>;
}

/**
 * Compares two runs made with `hashEvery`. Their hashes give the first recorded frame that
 * differs; both runs are then replayed side by side in this process, hashed every frame after
 * the last that matched, and their Worlds compared at the first frame that differs.
 */
export async function diffRuns(
  a: RunResult | string,
  b: RunResult | string,
): Promise<RunDivergence> {
  const runs = [await readJson(a, "Run Result"), await readJson(b, "Run Result")];
  const [ha, hb] = runs.map((run, i) => {
    if (!run.hashes || !run.inputs) {
      const which = i === 0 ? "first" : "second";
      throw new IcicleError(
        "icicle.invalid_input",
        `The ${which} Run Result has no hashes; make it with --hash-every.`,
      );
    }
    const end = run.worldHash === null ? [] : [{ frame: run.frames, hash: run.worldHash }];
    return new Map([...run.hashes, ...end].map((h) => [h.frame, h.hash]));
  }) as [Map<number, string>, Map<number, string>];
  let matched = -1;
  let parted: Optional<number>;
  for (const frame of [...ha.keys()].filter((f) => hb.has(f)).sort((x, y) => x - y)) {
    if (ha.get(frame) !== hb.get(frame)) {
      parted = frame;
      break;
    }
    matched = frame;
  }
  if (parted === undefined) return { frame: null, differences: [] };

  const apps: App[] = [];
  try {
    for (const run of runs) apps.push(await startApp(run.inputs as RunInputs));
    const runners = await Promise.all(
      runs.map(async (run, i) => {
        const { script } = run.inputs as RunInputs;
        const loaded = script ? await readJson(script, "Run Script", readRunScript) : emptyScript;
        return createScriptRunner(apps[i] as App, loaded, { dt: run.dt });
      }),
    );
    const start = (runners[0] as ScriptRunner).frame;
    for (let frame = start; frame <= parted; frame++) {
      for (const runner of runners) {
        if (frame === start) await runner.runTo(start);
        else await runner.stepFrame();
      }
      const [x, y] = apps.map((app) => app.world) as [App["world"], App["world"]];
      if (frame > matched && worldHash(x).hash !== worldHash(y).hash)
        return { frame, differences: diffWorlds(worldDetail(x), worldDetail(y)) };
    }
    return { frame: parted, differences: null };
  } finally {
    await Promise.all(apps.map((app) => app.dispose()));
  }
}

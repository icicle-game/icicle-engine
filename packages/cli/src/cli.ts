import { closeSync, mkdirSync, openSync, writeSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import {
  type AppOptions,
  closest,
  createApp,
  createInspectionClient,
  IcicleError,
  InspectionPlugin,
  type Optional,
  serveInspection,
  type UpscaleQuality,
  type UpscalerKind,
} from "@icicle-engine/core";
import { type RunDesktopAppOptions, runDesktopApp } from "@icicle-engine/host-desktop";
import {
  appFlags,
  bake,
  connectHttp,
  diffRuns,
  exitCodeOf,
  loadGame,
  type Migration,
  migrateProject,
  parseAppInputs,
  projectInputs,
  type RunOptions,
  runHeadless,
  type ServeOptions,
  serve,
  serveAppFlags,
  type Tolerance,
  toRunError,
} from "@icicle-engine/host-node";
import { copyProjectTemplate, writeWhole } from "@icicle-engine/node-io";
import { BUILTIN_THEMES, createPieEditorSession } from "@icicle-engine/ui";
import { editorShot } from "./editor-shot.ts";

export interface Io {
  readonly stdout: { write(text: string): unknown };
  readonly stderr: { write(text: string): unknown };
}

const usage = (message: string) => new IcicleError("icicle.invalid_input", message);

/** Runs one `icicle` command and resolves to its exit code. */
export async function main(args: readonly string[], io: Io): Promise<number> {
  const [command = "", ...rest] = args;
  try {
    if (command === "run") return await run(rest, io);
    if (command === "schema") return await schema(rest, io);
    if (command === "serve") return await serveCommand(rest, io);
    if (command === "rpc") return await rpc(rest, io);
    if (command === "diff") return await diff(rest, io);
    if (command === "migrate") return await migrate(rest, io);
    if (command === "bake") return await bakeCommand(rest, io);
    if (command === "new") return await newProject(rest, io);
    if (command === "desktop") return await desktopCommand(rest, io, false);
    if (command === "editor") return await desktopCommand(rest, io, true);
    if (command === "editor-shot") return await editorShot(rest, io);
    throw usage(
      `Unknown command "${command}"; use run, serve, rpc, schema, diff, migrate, bake, new, desktop, editor or editor-shot.`,
    );
  } catch (e) {
    const parseFailed = String((e as { code?: unknown }).code).startsWith("ERR_PARSE_ARGS");
    const error = toRunError(parseFailed ? usage((e as Error).message) : e);
    const exitCode = exitCodeOf(error.kind);
    io.stdout.write(`${JSON.stringify({ ok: false, exitCode, errors: [error] })}\n`);
    return exitCode;
  }
}

function integer(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  if (!/^\d+$/.test(text)) throw usage(`--${flag} must be a whole number, not "${text}".`);
  return Number(text);
}

function gameOf(positionals: string[]): string {
  const [game, ...extra] = positionals;
  if (game === undefined)
    throw usage("Name the Game module or Project directory, as in `icicle run game.ts`.");
  if (extra.length > 0) throw usage(`Unexpected arguments after the Game: ${extra.join(" ")}.`);
  return game;
}

/** `<frame>[:name]`. */
function shot(text: string): { frame: number; name?: string } {
  const [, frame, name] = /^(\d+)(?::(.+))?$/.exec(text) ?? [];
  if (frame === undefined) throw usage(`--shot takes <frame>[:name], not "${text}".`);
  return name === undefined ? { frame: Number(frame) } : { frame: Number(frame), name };
}

/** `<threshold>,<ratio>`. */
function tolerance(text: string): Tolerance {
  const [threshold, ratio, ...extra] = text.split(",").map(Number);
  if (
    threshold === undefined ||
    ratio === undefined ||
    extra.length > 0 ||
    !(threshold >= 0 && ratio >= 0)
  )
    throw usage(`--tolerance takes <threshold>,<ratio>, not "${text}".`);
  return { threshold, ratio };
}

/** A positive number of seconds, such as `0.02` or `1/60`. */
function seconds(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  const [, a, b = "1"] = /^(\d*\.?\d+)(?:\/(\d*\.?\d+))?$/.exec(text) ?? [];
  const value = Number(a) / Number(b);
  if (!(value > 0 && Number.isFinite(value)))
    throw usage(`--${flag} must be a positive number or fraction, not "${text}".`);
  return value;
}

function oneOf<T extends string>(flag: string, text: Optional<string>, choices: readonly T[]) {
  if (text === undefined || choices.includes(text as T)) return text as Optional<T>;
  throw usage(`--${flag} must be one of ${choices.join(", ")}, not "${text}".`);
}

/** Leaves out the keys whose value is undefined. */
const defined = <T extends object>(o: { [K in keyof T]: Optional<T[K]> }): T =>
  Object.fromEntries(Object.entries(o).filter(([, v]) => v !== undefined)) as T;

/** Opens `path` for writing, creating its directory. */
function fileWriter(path: string): { write(text: string): void; close(): void } {
  mkdirSync(dirname(path), { recursive: true });
  const fd = openSync(path, "w");
  return { write: (text) => writeSync(fd, text), close: () => closeSync(fd) };
}

async function run(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: {
      ...serveAppFlags,
      frames: { type: "string" },
      dt: { type: "string" },
      script: { type: "string" },
      shot: { type: "string", multiple: true },
      out: { type: "string" },
      golden: { type: "string" },
      tolerance: { type: "string" },
      "expect-hash": { type: "string" },
      "hash-every": { type: "string" },
      save: { type: "string" },
      gpu: { type: "string" },
      log: { type: "string" },
      report: { type: "string" },
    },
  });
  const gpu = oneOf("gpu", values.gpu, ["lavapipe", "hardware"]);
  const hashEvery = integer("hash-every", values["hash-every"]);
  if (hashEvery === 0) throw usage("--hash-every must be at least 1.");
  const options = defined<RunOptions>({
    ...parseAppInputs(values, gameOf(positionals)),
    frames: integer("frames", values.frames),
    dt: seconds("dt", values.dt),
    script: values.script,
    shots: values.shot?.map(shot),
    out: values.out,
    golden: values.golden,
    tolerance: values.tolerance === undefined ? undefined : tolerance(values.tolerance),
    expectHash: values["expect-hash"],
    hashEvery,
    save: values.save,
    gpu: gpu && (gpu === "lavapipe" ? "software" : "hardware"),
    log: undefined,
  });
  const log = values.log === undefined ? undefined : fileWriter(values.log);
  const result = await runHeadless({ ...options, log: log ?? io.stderr });
  log?.close();
  const json = `${JSON.stringify(result)}\n`;
  if (values.report !== undefined) {
    await writeWhole(values.report, new TextEncoder().encode(json));
  }
  io.stdout.write(json);
  return result.exitCode;
}

/** Exits 1 when the two runs diverge, naming the first frame that differs and what differs there. */
async function diff(args: string[], io: Io): Promise<number> {
  const { positionals } = parseArgs({ args, allowPositionals: true, options: {} });
  const [a, b, ...extra] = positionals;
  if (a === undefined || b === undefined || extra.length > 0)
    throw usage("Name two Run Results made with --hash-every, as in `icicle diff a.json b.json`.");
  const result = await diffRuns(a, b);
  const exitCode = result.frame === null ? 0 : 1;
  io.stdout.write(`${JSON.stringify({ ok: exitCode === 0, exitCode, ...result })}\n`);
  return exitCode;
}

/**
 * Converts a Project's JSON files to TOML ones, printing `old → new` per file, then the lines of
 * Game code that still mention an old name; exits 1 at the first file it cannot convert.
 */
async function migrate(args: string[], io: Io): Promise<number> {
  const { positionals } = parseArgs({ args, allowPositionals: true, options: {} });
  const [dir = ".", ...extra] = positionals;
  if (extra.length > 0) throw usage(`Unexpected arguments after the Project: ${extra.join(" ")}.`);
  let migration: Migration;
  try {
    migration = await migrateProject(dir);
  } catch (e) {
    io.stderr.write(`${(e as Error).message}\n`);
    return 1;
  }
  const { moved, mentions } = migration;
  const lines =
    moved.length > 0 ? moved.map(([from, to]) => `${from} → ${to}`) : ["Nothing to migrate."];
  if (mentions.length > 0)
    lines.push("mentions:", ...mentions.map((m) => `  ${m.file}:${m.line}: ${m.text}`));
  io.stdout.write(`${lines.join("\n")}\n`);
  return 0;
}

/**
 * Bakes a Project for release into `--out` (`<dir>/dist` by default), after `vite build`; exits 1
 * listing each problem on stderr when a reference is broken or an import fails.
 */
async function bakeCommand(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: { out: { type: "string" } },
  });
  const [dir = ".", ...extra] = positionals;
  if (extra.length > 0) throw usage(`Unexpected arguments after the Project: ${extra.join(" ")}.`);
  const out = values.out ?? join(dir, "dist");
  const { problems, assets } = await bake(dir, { out });
  if (problems.length > 0) {
    io.stderr.write(`${problems.join("\n")}\n`);
    return 1;
  }
  io.stdout.write(`Baked ${assets} Assets into ${join(out, "baked")}.\n`);
  return 0;
}

/** `--http` alone serves on the default port; it may name `[host:]port`. */
function withHttpDefault(args: string[]): string[] {
  return args.map((arg, i) =>
    arg === "--http" && !/^[\w.[\]:-]*:\d+$|^\d+$/.test(args[i + 1] ?? "") ? "--http=15710" : arg,
  );
}

async function serveCommand(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    options: {
      ...serveAppFlags,
      stdio: { type: "boolean" },
      http: { type: "string" },
      "read-only": { type: "boolean" },
    },
  });
  if (values.stdio && values.http !== undefined) throw usage("Pick one of --stdio and --http.");
  const port = values.http === undefined ? undefined : /(?:^|:)(\d+)$/.exec(values.http)?.[1];
  if (values.http !== undefined && port === undefined)
    throw usage(`--http takes [host:]port, not "${values.http}".`);
  const serving = await serve(
    defined<ServeOptions>({
      ...parseAppInputs(values, gameOf(positionals)),
      http: port === undefined ? undefined : { port: Number(port) },
      readOnly: values["read-only"],
      input: undefined,
      output: undefined,
    }),
  );
  if (serving.url) {
    const record = {
      level: "info",
      source: "cli",
      msg: `Serving at ${serving.url}`,
      url: serving.url,
    };
    io.stderr.write(`${JSON.stringify(record)}\n`);
  }
  const close = () => void serving.close();
  process.once("SIGINT", close).once("SIGTERM", close);
  await serving.closed;
  process.off("SIGINT", close).off("SIGTERM", close);
  return 0;
}

async function rpc(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: {
      url: { type: "string", default: "http://127.0.0.1:15710/__icicle/rpc" },
      project: { type: "string", default: "." },
      timeout: { type: "string" },
    },
  });
  const [method, paramsJson = "{}"] = positionals;
  if (method === undefined) throw usage("Name the method, as in `icicle rpc app.info`.");
  let params: unknown;
  try {
    params = JSON.parse(paramsJson);
  } catch (e) {
    throw usage(`The params are not JSON: ${(e as Error).message}`);
  }
  const timeout = integer("timeout", values.timeout);
  const client = createInspectionClient(
    connectHttp(values.url, { project: values.project }),
    defined({ timeout }),
  );
  const result = await client.call(method, params as never);
  io.stdout.write(`${JSON.stringify(result)}\n`);
  return 0;
}

/** Builds the App without starting it, so no Plugin reaches for a GPU. */
async function schema(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({ args, allowPositionals: true, options: appFlags });
  const { game, mode, without, configure } = parseAppInputs(values, gameOf(positionals));
  const plugins = [InspectionPlugin, await loadGame((await projectInputs({ game })).game)];
  const app = createApp(defined<AppOptions>({ plugins, mode, without, configure }));
  const client = createInspectionClient(serveInspection(app));
  const registry = await client.call("registry.schema");
  const scene = await client.call("scene.schema");
  io.stdout.write(`${JSON.stringify({ registry, scene })}\n`);
  return 0;
}

const defaultTemplateRoots: readonly string[] = [
  fileURLToPath(new URL("../../../templates/", import.meta.url)),
  fileURLToPath(new URL("../../../examples/", import.meta.url)),
];

/**
 * Creates a Project at `<dir>` by copying a Project Template there, `3d` unless `--template` names
 * another of the templates in `from`.
 */
export async function newProject(
  args: string[],
  io: Io,
  from: string | readonly string[] = defaultTemplateRoots,
): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: { template: { type: "string", default: "3d" } },
  });
  const [given, ...extra] = positionals;
  if (given === undefined)
    throw usage("Name the new Project's directory, as in `icicle new my-game`.");
  if (extra.length > 0) throw usage(`Unexpected arguments after the Project: ${extra.join(" ")}.`);
  const { template } = values;
  const copied = await copyProjectTemplate(from, template, given);
  if (!copied.ok) {
    if (copied.reason === "not-empty") throw usage(`"${given}" is not empty.`);
    const near = closest(template, [...copied.available]);
    const choices = near.length > 0 ? near : copied.available;
    const list =
      choices.length > 2
        ? `${choices.slice(0, -1).join(", ")} or ${choices.at(-1)}`
        : choices.join(" or ");
    throw usage(`Unknown template "${template}"; use ${list}.`);
  }
  const next = "Open it in the Editor, which also writes .icicle/tsconfig.json for IDE typing.";
  io.stdout.write(`${JSON.stringify({ ok: true, dir: copied.dir, template, next })}\n`);
  return 0;
}

const desktopUpscalerChoices = [
  "auto",
  "none",
  "wgsl-fsr1",
  "wgsl-fsr",
  "dlss",
  "fsr3",
  "fsr4",
  "xess",
  "directsr",
  "metalfx",
] as const;

const desktopUpscaleQualityChoices = [
  "nativeAA",
  "ultraQuality",
  "quality",
  "balanced",
  "performance",
  "ultraPerformance",
] as const;

async function desktopCommand(args: string[], io: Io, withEditor: boolean): Promise<number> {
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    options: {
      ...serveAppFlags,
      adapter: { type: "string" },
      headless: { type: "boolean" },
      upscaler: { type: "string" },
      quality: { type: "string" },
      sharpness: { type: "string" },
      frames: { type: "string" },
      dt: { type: "string" },
      width: { type: "string" },
      height: { type: "string" },
      title: { type: "string" },
      theme: { type: "string" },
      "ui-scale": { type: "string" },
      http: { type: "string" },
      "read-only": { type: "boolean" },
    },
  });
  const adapter = oneOf("adapter", values.adapter, ["hardware", "software"]);
  const theme = oneOf(
    "theme",
    values.theme,
    BUILTIN_THEMES.map((t) => t.id),
  );
  const upscaler = oneOf("upscaler", values.upscaler, desktopUpscalerChoices) as Optional<
    "auto" | UpscalerKind
  >;
  const upscaleQuality = oneOf(
    "quality",
    values.quality,
    desktopUpscaleQualityChoices,
  ) as Optional<UpscaleQuality>;
  let upscaleSharpness: Optional<number>;
  if (values.sharpness !== undefined) {
    const parsed = Number(values.sharpness);
    if (!(Number.isFinite(parsed) && parsed >= 0 && parsed <= 1)) {
      throw usage(`--sharpness must be a number in [0, 1], not "${values.sharpness}".`);
    }
    upscaleSharpness = parsed;
  }
  let uiScale: Optional<number>;
  if (values["ui-scale"] !== undefined) {
    const parsed = Number(values["ui-scale"]);
    if (!(Number.isFinite(parsed) && parsed >= 0.75 && parsed <= 1.75)) {
      throw usage(`--ui-scale must be a number in [0.75, 1.75], not "${values["ui-scale"]}".`);
    }
    uiScale = parsed;
  }
  const port = values.http === undefined ? undefined : /(?:^|:)(\d+)$/.exec(values.http)?.[1];
  if (values.http !== undefined && port === undefined) {
    throw usage(`--http takes [host:]port, not "${values.http}".`);
  }
  const appInputs = parseAppInputs(values, gameOf(positionals));
  const controller = new AbortController();
  const stop = () => controller.abort();
  process.once("SIGINT", stop).once("SIGTERM", stop);
  try {
    const result = await runDesktopApp(
      defined<RunDesktopAppOptions>({
        game: appInputs.game,
        scene: appInputs.scene,
        seed: appInputs.seed,
        mode: appInputs.mode,
        without: appInputs.without,
        configure: appInputs.configure,
        assets: appInputs.assets,
        baked: appInputs.baked,
        root: appInputs.root,
        adapter,
        headless: values.headless,
        upscaler,
        upscaleQuality,
        upscaleSharpness,
        maxFrames: integer("frames", values.frames),
        fixedDt: seconds("dt", values.dt),
        width: integer("width", values.width),
        height: integer("height", values.height),
        decorated: !withEditor,
        title: values.title ?? (withEditor ? "Icicle GPU Editor" : undefined),
        sessionFactory: withEditor
          ? ({ plugins, host, scene, configure, without, beforeSwitchTarget }) =>
              createPieEditorSession({
                plugins,
                host,
                ...(scene !== undefined ? { scene } : {}),
                configure,
                ...(without !== undefined ? { without } : {}),
                editor: defined({ theme, uiScale }),
                beforeSwitchTarget,
              })
          : undefined,
        http: port === undefined ? undefined : { port: Number(port) },
        readOnly: values["read-only"],
        signal: controller.signal,
        onListening(url) {
          io.stderr.write(
            `${JSON.stringify({ level: "info", source: "cli", msg: `Desktop inspection at ${url}`, url })}\n`,
          );
        },
      }),
    );
    io.stdout.write(`${JSON.stringify(result)}\n`);
    return 0;
  } finally {
    process.off("SIGINT", stop).off("SIGTERM", stop);
  }
}

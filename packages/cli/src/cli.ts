import { closeSync, mkdirSync, openSync, writeSync } from "node:fs";
import { cp, readdir } from "node:fs/promises";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { parseArgs } from "node:util";
import {
  type AppOptions,
  closest,
  createApp,
  createInspectionClient,
  IcicleError,
  InspectionPlugin,
  type JsonObject,
  type Send,
  serveInspection,
} from "@icicle-engine/core";
import {
  type AppInputs,
  bake,
  diffRuns,
  endpointUrl,
  exitCodeOf,
  loadGame,
  type Migration,
  migrateProject,
  projectInputs,
  type RunOptions,
  runHeadless,
  type ServeOptions,
  serve,
  type Tolerance,
  toRunError,
  writeWhole,
} from "@icicle-engine/host-node";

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
    throw usage(
      `Unknown command "${command}"; use run, serve, rpc, schema, diff, migrate, bake or new.`,
    );
  } catch (e) {
    const parseFailed = String((e as { code?: unknown }).code).startsWith("ERR_PARSE_ARGS");
    const error = toRunError(parseFailed ? usage((e as Error).message) : e);
    const exitCode = exitCodeOf(error.kind);
    io.stdout.write(`${JSON.stringify({ ok: false, exitCode, errors: [error] })}\n`);
    return exitCode;
  }
}

function integer(flag: string, text: string | undefined): number | undefined {
  if (text === undefined) return undefined;
  if (!/^\d+$/.test(text)) throw usage(`--${flag} must be a whole number, not "${text}".`);
  return Number(text);
}

/**
 * `--executor` and `--threads`; more than one thread asks for the Parallel Executor unless
 * `--executor` says otherwise. `<module>#<export>` names a third-party ExecutorFactory, the module
 * by its path from the working directory.
 */
function executorFlags(values: { executor?: string; threads?: string }) {
  const workers = integer("threads", values.threads);
  if (workers === 0) throw usage("--threads must be at least 1.");
  const given = values.executor;
  const [, path, name] = /^(.+)#([^#]+)$/.exec(given ?? "") ?? [];
  const builtIn = given === "auto" || given === "single" || given === "parallel";
  if (given !== undefined && !builtIn && !(path && name))
    throw usage(`--executor must be auto, single, parallel or <module>#<export>, not "${given}".`);
  const executor: AppInputs["executor"] =
    path && name
      ? { module: pathToFileURL(resolve(path)).href, export: name }
      : (given as "auto" | "single" | "parallel" | undefined);
  return {
    executor: executor ?? (workers !== undefined && workers > 1 ? "parallel" : undefined),
    workers,
  };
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
function seconds(flag: string, text: string | undefined): number | undefined {
  if (text === undefined) return undefined;
  const [, a, b = "1"] = /^(\d*\.?\d+)(?:\/(\d*\.?\d+))?$/.exec(text) ?? [];
  const value = Number(a) / Number(b);
  if (!(value > 0 && Number.isFinite(value)))
    throw usage(`--${flag} must be a positive number or fraction, not "${text}".`);
  return value;
}

function oneOf<T extends string>(flag: string, text: string | undefined, choices: readonly T[]) {
  if (text === undefined || choices.includes(text as T)) return text as T | undefined;
  throw usage(`--${flag} must be one of ${choices.join(", ")}, not "${text}".`);
}

/** Leaves out the keys whose value is undefined. */
const defined = <T extends object>(o: { [K in keyof T]: T[K] | undefined }): T =>
  Object.fromEntries(Object.entries(o).filter(([, v]) => v !== undefined)) as T;

/** Opens `path` for writing, creating its directory. */
function fileWriter(path: string): { write(text: string): void; close(): void } {
  mkdirSync(dirname(path), { recursive: true });
  const fd = openSync(path, "w");
  return { write: (text) => writeSync(fd, text), close: () => closeSync(fd) };
}

/** Flags every command that builds an App takes. */
const appFlags = {
  mode: { type: "string" },
  without: { type: "string", multiple: true },
  config: { type: "string", multiple: true },
} as const;

/** Each `--config <plugin>=<json object>` by Plugin name. */
function configs(texts: readonly string[] | undefined): Record<string, JsonObject> | undefined {
  if (!texts) return undefined;
  return Object.fromEntries(
    texts.map((text) => {
      const at = text.indexOf("=");
      let config: unknown;
      try {
        config = at > 0 && JSON.parse(text.slice(at + 1));
      } catch {}
      if (typeof config !== "object" || config === null || Array.isArray(config))
        throw usage(`--config takes <plugin>=<JSON object>, not "${text}".`);
      return [text.slice(0, at), config as JsonObject];
    }),
  );
}

function appInputs(
  values: { mode?: string; without?: string[]; config?: string[] },
  positionals: string[],
) {
  return {
    game: gameOf(positionals),
    mode: oneOf("mode", values.mode, ["edit", "play"]),
    without: values.without,
    configure: configs(values.config),
  };
}

async function run(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: {
      ...appFlags,
      scene: { type: "string" },
      assets: { type: "string" },
      frames: { type: "string" },
      dt: { type: "string" },
      seed: { type: "string" },
      script: { type: "string" },
      shot: { type: "string", multiple: true },
      out: { type: "string" },
      golden: { type: "string" },
      tolerance: { type: "string" },
      "expect-hash": { type: "string" },
      "hash-every": { type: "string" },
      save: { type: "string" },
      executor: { type: "string" },
      threads: { type: "string" },
      gpu: { type: "string" },
      log: { type: "string" },
      report: { type: "string" },
    },
  });
  const gpu = oneOf("gpu", values.gpu, ["lavapipe", "hardware"]);
  const hashEvery = integer("hash-every", values["hash-every"]);
  if (hashEvery === 0) throw usage("--hash-every must be at least 1.");
  const options = defined<RunOptions>({
    ...appInputs(values, positionals),
    scene: values.scene,
    assets: values.assets,
    frames: integer("frames", values.frames),
    dt: seconds("dt", values.dt),
    seed: integer("seed", values.seed),
    script: values.script,
    shots: values.shot?.map(shot),
    out: values.out,
    golden: values.golden,
    tolerance: values.tolerance === undefined ? undefined : tolerance(values.tolerance),
    expectHash: values["expect-hash"],
    hashEvery,
    save: values.save,
    ...executorFlags(values),
    gpu: gpu && (gpu === "lavapipe" ? "software" : "hardware"),
    log: undefined,
  });
  const log = values.log === undefined ? undefined : fileWriter(values.log);
  const result = await runHeadless({ ...options, log: log ?? io.stderr });
  log?.close();
  const json = `${JSON.stringify(result)}\n`;
  if (values.report !== undefined) {
    mkdirSync(dirname(values.report), { recursive: true });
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

/** The flags `icicle serve` builds its App from; `icicle-mcp` takes them too. */
export const serveAppFlags = {
  mode: { type: "string" },
  without: { type: "string", multiple: true },
  config: { type: "string", multiple: true },
  scene: { type: "string" },
  assets: { type: "string" },
  seed: { type: "string" },
  executor: { type: "string" },
  threads: { type: "string" },
} as const;

/** The App inputs of `serveAppFlags` for the Game or Project `game`; throws `icicle.invalid_input` on a bad flag. */
export function serveAppInputs(
  values: {
    mode?: string;
    without?: string[];
    config?: string[];
    scene?: string;
    assets?: string;
    seed?: string;
    executor?: string;
    threads?: string;
  },
  game: string,
): AppInputs {
  return defined<AppInputs>({
    ...appInputs(values, [game]),
    scene: values.scene,
    assets: values.assets,
    seed: integer("seed", values.seed),
    ...executorFlags(values),
  });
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
      ...serveAppInputs(values, gameOf(positionals)),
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
  const url = await endpointUrl(values.url, values.project);
  const send: Send = async (message, signal) => {
    const response = await fetch(url, {
      method: "POST",
      body: message,
      signal: signal ?? null,
    }).catch((e: Error) => {
      throw usage(
        `Cannot reach an App at ${url}: ${(e.cause as Error | undefined)?.message ?? e.message}`,
      );
    });
    const text = await response.text();
    if (!response.ok) throw usage(`${url} answered ${response.status}: ${text}`);
    return text;
  };
  const client = createInspectionClient(send, defined({ timeout }));
  const result = await client.call(method, params as never);
  io.stdout.write(`${JSON.stringify(result)}\n`);
  return 0;
}

/** Builds the App without starting it, so no Plugin reaches for a GPU. */
async function schema(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({ args, allowPositionals: true, options: appFlags });
  const { game, ...options } = appInputs(values, positionals);
  const plugins = [InspectionPlugin, await loadGame((await projectInputs({ game })).game)];
  const app = createApp(defined<AppOptions>({ plugins, ...options }));
  const client = createInspectionClient(serveInspection(app));
  const registry = await client.call("registry.schema");
  const scene = await client.call("scene.schema");
  io.stdout.write(`${JSON.stringify({ registry, scene })}\n`);
  return 0;
}

const templates = fileURLToPath(new URL("../../../templates/", import.meta.url));
/** A template's own file: not what the Editor or a release build left in the template. */
const templateFile = (path: string) =>
  !path.split(sep).some((part) => part === ".icicle" || part === "dist" || part === "node_modules");

/**
 * Creates a Project at `<dir>` by copying a Project Template there, `3d` unless `--template` names
 * another of the templates in `from`.
 */
export async function newProject(
  args: string[],
  io: Io,
  from: string = templates,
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
  const ids = (await readdir(from, { withFileTypes: true }))
    .filter((d) => d.isDirectory())
    .map((d) => d.name)
    .sort();
  if (!ids.includes(template)) {
    const near = closest(template, ids);
    throw usage(
      `Unknown template "${template}"; use ${(near.length > 0 ? near : ids).join(" or ")}.`,
    );
  }
  const dir = resolve(given);
  const there = await readdir(dir).catch(() => []);
  if (there.length > 0) throw usage(`"${given}" is not empty.`);
  // Never overwrites: the directory was empty a moment ago.
  const templateDir = join(from, template);
  await cp(templateDir, dir, {
    recursive: true,
    force: false,
    filter: (src) => templateFile(relative(templateDir, src)),
  });
  const next = "Open it in the Editor, which also writes .icicle/tsconfig.json for IDE typing.";
  io.stdout.write(`${JSON.stringify({ ok: true, dir, template, next })}\n`);
  return 0;
}

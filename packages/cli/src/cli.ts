import { closeSync, mkdirSync, openSync, writeSync } from "node:fs";
import { dirname } from "node:path";
import { parseArgs } from "node:util";
import { IcicleError, type JsonObject } from "@icicle-engine/core";
import {
  exitCodeOf,
  type RunOptions,
  runHeadless,
  type Tolerance,
  toRunError,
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
    throw usage(`Unknown command "${command}"; use run, serve, rpc or schema.`);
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

function gameOf(positionals: string[]): string {
  const [game] = positionals;
  if (game === undefined) throw usage("Name the Game module, as in `icicle run game.ts`.");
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
      frames: { type: "string" },
      dt: { type: "string" },
      seed: { type: "string" },
      script: { type: "string" },
      shot: { type: "string", multiple: true },
      out: { type: "string" },
      golden: { type: "string" },
      tolerance: { type: "string" },
      "expect-hash": { type: "string" },
      save: { type: "string" },
      executor: { type: "string" },
      gpu: { type: "string" },
      log: { type: "string" },
      report: { type: "string" },
    },
  });
  const gpu = oneOf("gpu", values.gpu, ["lavapipe", "hardware"]);
  const options = defined<RunOptions>({
    ...appInputs(values, positionals),
    scene: values.scene,
    frames: integer("frames", values.frames),
    dt: seconds("dt", values.dt),
    seed: integer("seed", values.seed),
    script: values.script,
    shots: values.shot?.map(shot),
    out: values.out,
    golden: values.golden,
    tolerance: values.tolerance === undefined ? undefined : tolerance(values.tolerance),
    expectHash: values["expect-hash"],
    save: values.save,
    executor: oneOf("executor", values.executor, ["auto", "single"]),
    gpu: gpu && (gpu === "lavapipe" ? "software" : "hardware"),
    log: undefined,
  });
  const log = values.log === undefined ? undefined : fileWriter(values.log);
  const result = await runHeadless({ ...options, log: log ?? io.stderr });
  log?.close();
  const json = `${JSON.stringify(result)}\n`;
  if (values.report !== undefined) {
    const report = fileWriter(values.report);
    report.write(json);
    report.close();
  }
  io.stdout.write(json);
  return result.exitCode;
}

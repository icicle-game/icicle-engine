import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { IcicleError, type JsonObject, type Optional } from "@icicle-engine/core";
import { type AppInputs, exitCodeOf, toRunError } from "./headless.ts";

/** One flag, as parseArgs takes it, with the `value` it takes and what it does for `--help`. */
export interface Flag {
  readonly type: "string" | "boolean";
  readonly multiple?: boolean;
  readonly value?: string;
  readonly help: string;
}
export type StringFlag = Flag & { readonly type: "string"; readonly multiple?: false };
export type BooleanFlag = Flag & { readonly type: "boolean"; readonly multiple?: false };
export type ListFlag = Flag & { readonly type: "string"; readonly multiple: true };

/** A command line that does not parse: `icicle.invalid_input`. */
export const usageError = (message: string): IcicleError =>
  new IcicleError("icicle.invalid_input", message);

/** The flags as `--help` lists them, one a line. */
export function flagsUsage(flags: Readonly<Record<string, Flag>>): string {
  const lines = Object.entries(flags).map(([name, { multiple, value, help }]) => ({
    flag: `--${name}${value === undefined ? "" : ` ${value}`}${multiple ? " ..." : ""}`,
    help,
  }));
  const width = Math.max(...lines.map((l) => l.flag.length)) + 2;
  return lines.map((l) => `  ${l.flag.padEnd(width)}${l.help}`).join("\n");
}

export function wholeNumber(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  if (!/^\d+$/.test(text)) throw usageError(`--${flag} must be a whole number, not "${text}".`);
  return Number(text);
}

export function oneOf<T extends string>(
  flag: string,
  text: Optional<string>,
  choices: readonly T[],
): Optional<T> {
  if (text === undefined || choices.includes(text as T)) return text as Optional<T>;
  throw usageError(`--${flag} must be one of ${choices.join(", ")}, not "${text}".`);
}

/** Leaves out keys whose value is undefined. */
export const defined = <T extends object>(o: { [K in keyof T]: Optional<T[K]> }): T =>
  Object.fromEntries(Object.entries(o).filter(([, v]) => v !== undefined)) as T;

/** A positive number of seconds, such as `0.02` or `1/60`. */
export function seconds(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  const [, a, b = "1"] = /^(\d*\.?\d+)(?:\/(\d*\.?\d+))?$/.exec(text) ?? [];
  const value = Number(a) / Number(b);
  if (!(value > 0 && Number.isFinite(value))) {
    throw usageError(`--${flag} must be a positive number or fraction, not "${text}".`);
  }
  return value;
}

export function numberIn(flag: string, text: string, min: number, max: number): number {
  const value = Number(text);
  if (text.trim() === "" || !(value >= min && value <= max)) {
    throw usageError(`--${flag} must be a number in [${min}, ${max}], not "${text}".`);
  }
  return value;
}

/** `--http` alone serves on the default port; it may name `[host:]port`. */
export function withHttpDefault(args: readonly string[]): string[] {
  return args.map((arg, i) =>
    arg === "--http" && !/^(\S*:)?\d+$/.test(args[i + 1] ?? "") ? "--http=15710" : arg,
  );
}

/** Shared HTTP Inspection Protocol server flags (`--http`, `--read-only`). */
export const httpFlags: Record<"http", StringFlag> & Record<"read-only", BooleanFlag> = {
  http: {
    type: "string",
    value: "[[host:]port]",
    help: "Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one",
  },
  "read-only": { type: "boolean", help: "Refuses write and control methods over the protocol" },
};

/** Parses `--http` and `--read-only` flag values into server options. */
export function parseHttpFlags(values: {
  readonly http?: Optional<string>;
  readonly "read-only"?: Optional<boolean>;
}): {
  readonly http: Optional<{ readonly port: number }>;
  readonly readOnly: Optional<boolean>;
} {
  return {
    http: httpPort(values.http),
    readOnly: values["read-only"],
  };
}

/** Formats any CLI or `parseArgs` failure into the standard JSON error envelope and exit code. */
export function formatCliError(e: unknown): { readonly exitCode: number; readonly json: string } {
  const parseFailed = String((e as { code?: unknown }).code).startsWith("ERR_PARSE_ARGS");
  const error = toRunError(parseFailed ? usageError((e as Error).message) : e);
  const exitCode = exitCodeOf(error.kind);
  return {
    exitCode,
    json: `${JSON.stringify({ ok: false, exitCode, errors: [error] })}\n`,
  };
}

/** `--http [host:]port`; the server only ever binds 127.0.0.1. */
export function httpPort(text: Optional<string>): Optional<{ readonly port: number }> {
  if (text === undefined) return undefined;
  const [, host, port] = /^(?:(.*):)?(\d+)$/.exec(text) ?? [];
  if (port === undefined || Number(port) > 65535)
    throw usageError(`--http takes [host:]port, not "${text}".`);
  if (host && host !== "127.0.0.1" && host !== "localhost")
    throw usageError(`--http serves only this machine, at 127.0.0.1, not "${host}".`);
  return { port: Number(port) };
}

/** Each `--config <plugin>=<json object>` by Plugin name. */
function parseConfigs(texts: Optional<readonly string[]>): Optional<Record<string, JsonObject>> {
  if (!texts) return undefined;
  return Object.fromEntries(
    texts.map((text) => {
      const at = text.indexOf("=");
      let config: unknown;
      try {
        config = at > 0 && JSON.parse(text.slice(at + 1));
      } catch {}
      if (typeof config !== "object" || config === null || Array.isArray(config))
        throw usageError(`--config takes <plugin>=<JSON object>, not "${text}".`);
      return [text.slice(0, at), config as JsonObject];
    }),
  );
}

/**
 * `--executor` and `--threads`; more than one thread asks for the Parallel Executor unless
 * `--executor` says otherwise. `<module>#<export>` names a third-party ExecutorFactory, the module
 * by its path from the working directory.
 */
function parseExecutor(values: {
  readonly executor?: Optional<string>;
  readonly threads?: Optional<string>;
}): { readonly executor: Optional<AppInputs["executor"]>; readonly workers: Optional<number> } {
  const workers = wholeNumber("threads", values.threads);
  if (workers === 0) throw usageError("--threads must be at least 1.");
  const given = values.executor;
  const [, path, name] = /^(.+)#([^#]+)$/.exec(given ?? "") ?? [];
  const builtIn = given === "auto" || given === "single" || given === "parallel";
  if (given !== undefined && !builtIn && !(path && name))
    throw usageError(
      `--executor must be auto, single, parallel or <module>#<export>, not "${given}".`,
    );
  const executor: AppInputs["executor"] =
    path && name
      ? { module: pathToFileURL(resolve(path)).href, export: name }
      : (given as Optional<"auto" | "single" | "parallel">);
  return {
    executor: executor ?? (workers !== undefined && workers > 1 ? "parallel" : undefined),
    workers,
  };
}

/** Flags shared by every command that builds an App (even without starting it). */
export const appFlags: Record<"mode", StringFlag> & Record<"without" | "config", ListFlag> = {
  mode: { type: "string", value: "edit|play", help: "Runs Simulation Systems in play only" },
  without: {
    type: "string",
    multiple: true,
    value: "<plugin>",
    help: "Leaves a Plugin out",
  },
  config: {
    type: "string",
    multiple: true,
    value: "<plugin>=<JSON object>",
    help: "A Plugin's config",
  },
};

/** Flags shared by every command that starts an App: `icicle run`, `serve`, `desktop` and `editor`, and `icicle-mcp`. */
export const startFlags: typeof appFlags &
  Record<"scene" | "assets" | "seed" | "executor" | "threads" | "adapter", StringFlag> = {
  ...appFlags,
  scene: {
    type: "string",
    value: "<file>",
    help: "A Scene file from the Project root, or the working directory for a Game module; the start Scene by default",
  },
  assets: {
    type: "string",
    value: "<dir>",
    help: "The directory of the assets, from the working directory; the Project's by default",
  },
  seed: { type: "string", value: "<n>", help: "The random seed; 0 by default" },
  executor: {
    type: "string",
    value: "<executor>",
    help: "auto, single, parallel or <module>#<export>, the module from the working directory",
  },
  threads: {
    type: "string",
    value: "<n>",
    help: "Task Pool Workers; more than 1 picks the Parallel Executor",
  },
  adapter: {
    type: "string",
    value: "software|hardware",
    help: "The GPU; hardware by default in a native window, else software",
  },
};

export type AppFlagValues = {
  readonly [K in keyof typeof startFlags]?: Optional<
    K extends "without" | "config" ? readonly string[] : string
  >;
};

/** Parses `appFlags` / `startFlags` values and `game` into `AppInputs`; throws `icicle.invalid_input` on a bad flag. */
export function parseAppInputs<G extends Optional<AppInputs["game"]>>(
  values: AppFlagValues,
  game: G,
): Omit<AppInputs, "game"> & { readonly game: G } {
  const mode = oneOf("mode", values.mode, ["edit", "play"]);
  const configure = parseConfigs(values.config);
  const seed = wholeNumber("seed", values.seed);
  const { executor, workers } = parseExecutor(values);
  const gpu = oneOf("adapter", values.adapter, ["software", "hardware"]);
  return {
    game,
    ...(mode !== undefined && { mode }),
    ...(values.without !== undefined && { without: values.without }),
    ...(configure !== undefined && { configure }),
    ...(values.scene !== undefined && { scene: values.scene }),
    ...(values.assets !== undefined && { assets: values.assets }),
    ...(seed !== undefined && { seed }),
    ...(executor !== undefined && { executor }),
    ...(workers !== undefined && { workers }),
    ...(gpu !== undefined && { gpu }),
  };
}

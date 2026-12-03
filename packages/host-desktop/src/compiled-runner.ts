import { parseArgs } from "node:util";
import type { AnyPlugin, Optional, UpscaleQuality, UpscalerKind } from "@icicle-engine/core";
import {
  type AppInputs,
  type BooleanFlag,
  exitCodeOf,
  flagsUsage,
  httpPort,
  oneOf,
  openBundledProject,
  parseAppInputs,
  type StringFlag,
  startFlags,
  toRunError,
  untilSignal,
  usageError,
  wholeNumber,
} from "@icicle-engine/host-node";
import { type RunDesktopAppOptions, runDesktopApp } from "./desktop-driver.ts";

/** Output streams used by a compiled standalone desktop executable. */
export interface CompiledDesktopIo {
  readonly stdout: { write(text: string): unknown };
  readonly stderr: { write(text: string): unknown };
}

/** The native window options parsed from a compiled desktop executable's command line. */
export type CompiledWindowLaunch = Pick<
  RunDesktopAppOptions,
  | "headless"
  | "upscaler"
  | "upscaleQuality"
  | "upscaleSharpness"
  | "maxFrames"
  | "fixedDt"
  | "width"
  | "height"
  | "title"
>;

/** Parsed command-line options for a compiled standalone desktop executable. */
export interface CompiledDesktopLaunch {
  readonly app: Omit<AppInputs, "game">;
  readonly window: CompiledWindowLaunch;
  readonly http: Optional<{ readonly port: number }>;
  readonly readOnly: Optional<boolean>;
}

const httpFlags: Record<"http", StringFlag> & Record<"read-only", BooleanFlag> = {
  http: {
    type: "string",
    value: "[[host:]port]",
    help: "Serves the Inspection Protocol on this machine; port 15710 by default, 0 picks a free one",
  },
  "read-only": { type: "boolean", help: "Refuses write and control methods over the protocol" },
};

const windowFlags: Record<
  "upscaler" | "quality" | "sharpness" | "frames" | "dt" | "width" | "height" | "title",
  StringFlag
> &
  Record<"headless", BooleanFlag> = {
  headless: { type: "boolean", help: "Hides the native window" },
  upscaler: {
    type: "string",
    value: "<upscaler>",
    help: "auto, none, wgsl-fsr1, wgsl-fsr, dlss, fsr3, fsr4, xess, directsr or metalfx",
  },
  quality: {
    type: "string",
    value: "<preset>",
    help: "nativeAA, ultraQuality, quality, balanced, performance or ultraPerformance",
  },
  sharpness: { type: "string", value: "<0..1>", help: "The upscaler's sharpening" },
  frames: { type: "string", value: "<n>", help: "Closes after n frames" },
  dt: { type: "string", value: "<seconds>", help: "Seconds per frame; real time by default" },
  width: { type: "string", value: "<pixels>", help: "The window's width" },
  height: { type: "string", value: "<pixels>", help: "The window's height" },
  title: { type: "string", value: "<text>", help: "The window's title" },
};

const compiledDesktopFlags: typeof startFlags & typeof windowFlags & typeof httpFlags = {
  ...startFlags,
  ...windowFlags,
  ...httpFlags,
};

const defined = <T extends object>(o: { [K in keyof T]: Optional<T[K]> }): T =>
  Object.fromEntries(Object.entries(o).filter(([, v]) => v !== undefined)) as T;

const withHttpDefault = (args: readonly string[]): string[] =>
  args.map((arg, i) =>
    arg === "--http" && !/^(\S*:)?\d+$/.test(args[i + 1] ?? "") ? "--http=15710" : arg,
  );

function seconds(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  const [, a, b = "1"] = /^(\d*\.?\d+)(?:\/(\d*\.?\d+))?$/.exec(text) ?? [];
  const value = Number(a) / Number(b);
  if (!(value > 0 && Number.isFinite(value))) {
    throw usageError(`--${flag} must be a positive number or fraction, not "${text}".`);
  }
  return value;
}

function numberIn(flag: string, text: string, min: number, max: number): number {
  const value = Number(text);
  if (text.trim() === "" || !(value >= min && value <= max)) {
    throw usageError(`--${flag} must be a number in [${min}, ${max}], not "${text}".`);
  }
  return value;
}

/** Parses CLI flags for a compiled standalone desktop executable (no positional Project argument). */
export function parseCompiledDesktopArgs(args: readonly string[]): CompiledDesktopLaunch {
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    options: compiledDesktopFlags,
  });
  if (positionals.length > 0) {
    throw usageError(`Unexpected arguments: ${positionals.join(" ")}.`);
  }
  const { game: _unused, ...parsedApp } = parseAppInputs(values, undefined);
  const app: Omit<AppInputs, "game"> = { gpu: "hardware", ...parsedApp };
  const { sharpness } = values;
  const window = defined<CompiledWindowLaunch>({
    headless: values.headless,
    upscaler: oneOf<"auto" | UpscalerKind>("upscaler", values.upscaler, [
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
    ]),
    upscaleQuality: oneOf<UpscaleQuality>("quality", values.quality, [
      "nativeAA",
      "ultraQuality",
      "quality",
      "balanced",
      "performance",
      "ultraPerformance",
    ]),
    upscaleSharpness: sharpness === undefined ? undefined : numberIn("sharpness", sharpness, 0, 1),
    maxFrames: wholeNumber("frames", values.frames),
    fixedDt: seconds("dt", values.dt),
    width: wholeNumber("width", values.width),
    height: wholeNumber("height", values.height),
    title: values.title,
  });
  return {
    app,
    window,
    http: httpPort(values.http),
    readOnly: values["read-only"],
  };
}

/**
 * Boots a compiled desktop Game against its sibling `project/` directory, runs the native desktop
 * loop until the window closes or a signal arrives, and returns the process exit code.
 */
export async function runCompiledDesktop(
  game: AnyPlugin,
  projectDir: string,
  args: readonly string[],
  io: CompiledDesktopIo = process,
): Promise<number> {
  if (args.includes("--help") || args.includes("-h")) {
    io.stdout.write(`Usage: <app> [flags]\n${flagsUsage(compiledDesktopFlags)}\n`);
    return 0;
  }
  try {
    const { app: flagInputs, window, http, readOnly } = parseCompiledDesktopArgs(args);
    const app = await openBundledProject(projectDir, game, flagInputs);
    const controller = new AbortController();
    const result = await untilSignal(
      runDesktopApp({
        app,
        ...window,
        http,
        readOnly,
        signal: controller.signal,
        onListening: (url) => {
          io.stderr.write(
            `${JSON.stringify({ level: "info", source: "desktop", msg: `Desktop inspection at ${url}`, url })}\n`,
          );
        },
      }),
      () => controller.abort(),
    );
    io.stdout.write(`${JSON.stringify(result)}\n`);
    return 0;
  } catch (e) {
    const parseFailed = String((e as { code?: unknown }).code).startsWith("ERR_PARSE_ARGS");
    const error = toRunError(parseFailed ? usageError((e as Error).message) : e);
    const exitCode = exitCodeOf(error.kind);
    io.stdout.write(`${JSON.stringify({ ok: false, exitCode, errors: [error] })}\n`);
    return exitCode;
  }
}

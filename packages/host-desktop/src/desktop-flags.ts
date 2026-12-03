import { parseArgs } from "node:util";
import {
  type Optional,
  UPSCALE_PREFERENCES,
  UPSCALE_QUALITIES,
  type UpscaleQuality,
  type UpscalerKind,
} from "@icicle-engine/core";
import {
  type AppInputs,
  type BooleanFlag,
  defined,
  httpFlags,
  numberIn,
  oneOf,
  parseAppInputs,
  parseHttpFlags,
  type StringFlag,
  seconds,
  startFlags,
  untilSignal,
  usageError,
  wholeNumber,
  withHttpDefault,
} from "@icicle-engine/host-node";
import { type RunDesktopAppOptions, runDesktopApp } from "./desktop-driver.ts";

/** Output streams used by a desktop CLI command or compiled desktop executable. */
export interface DesktopSessionIo {
  readonly stdout: { write(text: string): unknown };
  readonly stderr: { write(text: string): unknown };
}

/** The native window's part of `runDesktopApp`'s options. */
export type WindowLaunch = Pick<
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

const orList = (choices: readonly string[]): string =>
  choices.length <= 1
    ? (choices[0] ?? "")
    : `${choices.slice(0, -1).join(", ")} or ${choices.at(-1)}`;

/** Native window CLI flags shared by `icicle desktop`, `icicle editor`, and compiled desktop executables. */
export const windowFlags: Record<
  "upscaler" | "quality" | "sharpness" | "frames" | "dt" | "width" | "height" | "title",
  StringFlag
> &
  Record<"headless", BooleanFlag> = {
  headless: { type: "boolean", help: "Hides the native window" },
  upscaler: {
    type: "string",
    value: "<upscaler>",
    help: orList(UPSCALE_PREFERENCES),
  },
  quality: {
    type: "string",
    value: "<preset>",
    help: orList(UPSCALE_QUALITIES),
  },
  sharpness: { type: "string", value: "<0..1>", help: "The upscaler's sharpening" },
  frames: { type: "string", value: "<n>", help: "Closes after n frames" },
  dt: { type: "string", value: "<seconds>", help: "Seconds per frame; real time by default" },
  width: { type: "string", value: "<pixels>", help: "The window's width" },
  height: { type: "string", value: "<pixels>", help: "The window's height" },
  title: { type: "string", value: "<text>", help: "The window's title" },
};

/** Full flag set shared by `icicle desktop` and compiled standalone desktop executables. */
export const desktopFlags: typeof startFlags & typeof windowFlags & typeof httpFlags = {
  ...startFlags,
  ...windowFlags,
  ...httpFlags,
};

export type WindowFlagValues = {
  readonly [K in keyof typeof windowFlags]?: Optional<
    (typeof windowFlags)[K] extends BooleanFlag ? boolean : string
  >;
};

/** Parses `windowFlags` values into `WindowLaunch`; throws `icicle.invalid_input` on bad values. */
export function parseWindowFlags(values: WindowFlagValues): WindowLaunch {
  const { sharpness } = values;
  return defined<WindowLaunch>({
    headless: values.headless,
    upscaler: oneOf<"auto" | UpscalerKind>("upscaler", values.upscaler, UPSCALE_PREFERENCES),
    upscaleQuality: oneOf<UpscaleQuality>("quality", values.quality, UPSCALE_QUALITIES),
    upscaleSharpness: sharpness === undefined ? undefined : numberIn("sharpness", sharpness, 0, 1),
    maxFrames: wholeNumber("frames", values.frames),
    fixedDt: seconds("dt", values.dt),
    width: wholeNumber("width", values.width),
    height: wholeNumber("height", values.height),
    title: values.title,
  });
}

/** Parsed desktop CLI arguments before binding the positional Game/Project. */
export interface ParsedDesktopFlags {
  readonly positionals: readonly string[];
  readonly app: Omit<AppInputs, "game">;
  readonly window: WindowLaunch;
  readonly http: Optional<{ readonly port: number }>;
  readonly readOnly: Optional<boolean>;
}

/**
 * Parses `desktopFlags` from CLI `args`. When `positional` is `"none"`, rejects any positional
 * arguments (compiled executable mode); otherwise returns `positionals` for the caller.
 */
export function parseDesktopFlags(
  args: readonly string[],
  options: {
    readonly positional?: "none" | "allow";
    readonly defaultGpu?: "hardware" | "software";
  } = {},
): ParsedDesktopFlags {
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    options: desktopFlags,
  });
  if (options.positional === "none" && positionals.length > 0) {
    throw usageError(`Unexpected arguments: ${positionals.join(" ")}.`);
  }
  const { game: _unused, ...parsedApp } = parseAppInputs(values, undefined);
  const app: Omit<AppInputs, "game"> =
    options.defaultGpu !== undefined ? { gpu: options.defaultGpu, ...parsedApp } : parsedApp;
  return {
    positionals,
    app,
    window: parseWindowFlags(values),
    ...parseHttpFlags(values),
  };
}

/**
 * Runs a Desktop Host session under SIGINT/SIGTERM cancellation, reports its HTTP inspection URL
 * on `io.stderr`, writes the JSON `RunDesktopAppResult` to `io.stdout`, and resolves to exit code 0.
 */
export async function runDesktopSession(
  options: Omit<RunDesktopAppOptions, "signal" | "onListening">,
  io: DesktopSessionIo,
  hooks: { readonly onListening?: (url: string) => void } = {},
): Promise<number> {
  const controller = new AbortController();
  const result = await untilSignal(
    runDesktopApp({
      ...options,
      signal: controller.signal,
      onListening:
        hooks.onListening ??
        ((url) => {
          io.stderr.write(
            `${JSON.stringify({ level: "info", source: "desktop", msg: `Desktop inspection at ${url}`, url })}\n`,
          );
        }),
    }),
    () => controller.abort(),
  );
  io.stdout.write(`${JSON.stringify(result)}\n`);
  return 0;
}

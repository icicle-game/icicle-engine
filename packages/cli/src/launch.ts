import { parseArgs } from "node:util";
import type { Optional, UpscaleQuality, UpscalerKind } from "@icicle-engine/core";
import { type EditorPluginOptions, LOCALES } from "@icicle-engine/editor";
import type { RunDesktopAppOptions } from "@icicle-engine/host-desktop";
import {
  type BooleanFlag,
  httpPort,
  type LaunchInputs,
  type ListFlag,
  oneOf,
  parseAppInputs,
  type RunOptions,
  type StringFlag,
  startFlags,
  type Tolerance,
  usageError,
  wholeNumber,
} from "@icicle-engine/host-node";
import { themeIds } from "./theme.ts";

/** Leaves out the keys whose value is undefined. */
export const defined = <T extends object>(o: { [K in keyof T]: Optional<T[K]> }): T =>
  Object.fromEntries(Object.entries(o).filter(([, v]) => v !== undefined)) as T;

/** The Project directory, if one is given. */
export function projectDir(positionals: readonly string[]): Optional<string> {
  const [dir, ...extra] = positionals;
  if (extra.length > 0)
    throw usageError(`Unexpected arguments after the Project: ${extra.join(" ")}.`);
  return dir;
}

export function gameOf(positionals: readonly string[]): string {
  const [game, ...extra] = positionals;
  if (game === undefined)
    throw usageError("Name the Game module or Project directory, as in `icicle run game.ts`.");
  if (extra.length > 0)
    throw usageError(`Unexpected arguments after the Game: ${extra.join(" ")}.`);
  return game;
}

/** `<frame>[:name]`. */
function shot(text: string): { frame: number; name?: string } {
  const [, frame, name] = /^(\d+)(?::(.+))?$/.exec(text) ?? [];
  if (frame === undefined) throw usageError(`--shot takes <frame>[:name], not "${text}".`);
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
    throw usageError(`--tolerance takes <threshold>,<ratio>, not "${text}".`);
  return { threshold, ratio };
}

/** A positive number of seconds, such as `0.02` or `1/60`. */
function seconds(flag: string, text: Optional<string>): Optional<number> {
  if (text === undefined) return undefined;
  const [, a, b = "1"] = /^(\d*\.?\d+)(?:\/(\d*\.?\d+))?$/.exec(text) ?? [];
  const value = Number(a) / Number(b);
  if (!(value > 0 && Number.isFinite(value)))
    throw usageError(`--${flag} must be a positive number or fraction, not "${text}".`);
  return value;
}

function numberIn(flag: string, text: string, min: number, max: number): number {
  const value = Number(text);
  if (text.trim() === "" || !(value >= min && value <= max))
    throw usageError(`--${flag} must be a number in [${min}, ${max}], not "${text}".`);
  return value;
}

/** A UI scale: any factor between the Editor's smallest and largest. */
export const uiScaleOf = (flag: string, text: string): number => numberIn(flag, text, 0.75, 2);

export const runFlags: typeof startFlags &
  Record<
    | "frames"
    | "dt"
    | "script"
    | "out"
    | "golden"
    | "tolerance"
    | "expect-hash"
    | "hash-every"
    | "save"
    | "log"
    | "report",
    StringFlag
  > &
  Record<"shot", ListFlag> = {
  ...startFlags,
  frames: {
    type: "string",
    value: "<n>",
    help: "Steps to run; the Run Script's last frame by default, or 1",
  },
  dt: { type: "string", value: "<seconds>", help: "Seconds per Step; 1/60 by default" },
  script: { type: "string", value: "<file>", help: "A Run Script" },
  shot: {
    type: "string",
    multiple: true,
    value: "<frame>[:name]",
    help: "Screenshots a frame",
  },
  out: {
    type: "string",
    value: "<dir>",
    help: "Where shots are written; .icicle/out by default",
  },
  golden: { type: "string", value: "<dir>", help: "The Golden Images shots are compared with" },
  tolerance: {
    type: "string",
    value: "<threshold>,<ratio>",
    help: "How far a shot may be from its Golden Image",
  },
  "expect-hash": {
    type: "string",
    value: "<hash>",
    help: "The World Hash the run must end with",
  },
  "hash-every": {
    type: "string",
    value: "<n>",
    help: "Records the World Hash of every n-th frame, for icicle diff",
  },
  save: { type: "string", value: "<file>", help: "Where to write the end Scene" },
  log: { type: "string", value: "<file>", help: "Where to write the log; stderr by default" },
  report: { type: "string", value: "<file>", help: "Where to copy the Run Result to" },
};

/** `icicle run`'s launch description, and the files its log and Run Result go to. */
export function parseRun(args: readonly string[]): {
  readonly options: RunOptions;
  readonly log: Optional<string>;
  readonly report: Optional<string>;
} {
  const { values, positionals } = parseArgs({
    args: [...args],
    allowPositionals: true,
    options: runFlags,
  });
  const hashEvery = wholeNumber("hash-every", values["hash-every"]);
  if (hashEvery === 0) throw usageError("--hash-every must be at least 1.");
  const options = defined<RunOptions>({
    ...parseAppInputs(values, gameOf(positionals)),
    frames: wholeNumber("frames", values.frames),
    dt: seconds("dt", values.dt),
    script: values.script,
    shots: values.shot?.map(shot),
    out: values.out,
    golden: values.golden,
    tolerance: values.tolerance === undefined ? undefined : tolerance(values.tolerance),
    expectHash: values["expect-hash"],
    hashEvery,
    save: values.save,
    log: undefined,
  });
  return { options, log: values.log, report: values.report };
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

const studioFlags: Record<"theme" | "density" | "locale" | "ui-scale", StringFlag> = {
  theme: { type: "string", value: "<id>", help: "The Editor's Theme, for this session" },
  density: {
    type: "string",
    value: "default|compact",
    help: "The Editor's density, for this session",
  },
  locale: {
    type: "string",
    value: "<tag>",
    help: `The Editor's language, for this session: ${LOCALES.join(", ")}`,
  },
  "ui-scale": {
    type: "string",
    value: "<0.75..2>",
    help: "The Editor's UI scale, for this session",
  },
};

export const serveFlags: typeof startFlags & typeof httpFlags & Record<"stdio", BooleanFlag> = {
  ...startFlags,
  ...httpFlags,
  stdio: { type: "boolean", help: "Serves over stdio, as without --http" },
};
export const desktopFlags: typeof startFlags & typeof windowFlags & typeof httpFlags = {
  ...startFlags,
  ...windowFlags,
  ...httpFlags,
};
const headlessEditorFlags: typeof startFlags &
  typeof httpFlags &
  typeof studioFlags &
  Record<"serve", BooleanFlag> = {
  ...startFlags,
  ...httpFlags,
  ...studioFlags,
  serve: {
    type: "boolean",
    help: "Serves the Editor over HTTP without a window, so it takes no window flags",
  },
};
export const editorFlags: typeof headlessEditorFlags & typeof windowFlags = {
  ...headlessEditorFlags,
  ...windowFlags,
};

/** The Editor's appearance for one session, as the flags give it. */
export type StudioLaunch = Pick<EditorPluginOptions, "theme" | "density" | "locale" | "uiScale">;

/** What a served or windowed command starts: the Apps' inputs whole, and the server beside them. */
export interface Launch<App extends LaunchInputs = LaunchInputs> {
  readonly app: App;
  readonly http: Optional<{ readonly port: number }>;
  readonly readOnly: Optional<boolean>;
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

/** `--http` alone serves on the default port; it may name `[host:]port`. */
const withHttpDefault = (args: readonly string[]): string[] =>
  args.map((arg, i) =>
    arg === "--http" && !/^(\S*:)?\d+$/.test(args[i + 1] ?? "") ? "--http=15710" : arg,
  );

type Values<F> = {
  readonly [K in keyof F]?: Optional<F[K] extends BooleanFlag ? boolean : string>;
};

const server = (values: Values<typeof httpFlags>): Omit<Launch, "app"> => ({
  http: httpPort(values.http),
  readOnly: values["read-only"],
});

function windowOf(values: Values<typeof windowFlags>): WindowLaunch {
  const { sharpness } = values;
  return defined<WindowLaunch>({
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
}

async function studioOf(values: Values<typeof studioFlags>): Promise<StudioLaunch> {
  const { theme, "ui-scale": uiScale } = values;
  return defined<StudioLaunch>({
    theme: theme === undefined ? undefined : oneOf("theme", theme, await themeIds(theme)),
    density: oneOf("density", values.density, ["default", "compact"] as const),
    locale: oneOf("locale", values.locale, LOCALES),
    uiScale: uiScale === undefined ? undefined : uiScaleOf("ui-scale", uiScale),
  });
}

/** `icicle serve`: over stdio without `http`. */
export function parseServe(
  args: readonly string[],
): Launch<LaunchInputs & { readonly game: string }> {
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    options: serveFlags,
  });
  if (values.stdio && values.http !== undefined)
    throw usageError("Pick one of --stdio and --http.");
  return { app: parseAppInputs(values, gameOf(positionals)), ...server(values) };
}

/** `icicle desktop`. */
export function parseDesktop(args: readonly string[]): Launch & { readonly window: WindowLaunch } {
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    options: desktopFlags,
  });
  return {
    app: parseAppInputs(values, gameOf(positionals)),
    window: windowOf(values),
    ...server(values),
  };
}

/** `icicle editor`, whose `main` is in Edit Mode unless `--mode` says otherwise; without a `window` with `--serve`. */
export async function parseEditor(args: readonly string[]): Promise<
  Launch<LaunchInputs & { readonly game: Optional<string> }> & {
    readonly studio: StudioLaunch;
    readonly window: Optional<WindowLaunch>;
  }
> {
  const serve = args.includes("--serve");
  const { values, positionals } = parseArgs({
    args: withHttpDefault(args),
    allowPositionals: true,
    // Without a window its flags are unknown, so each of their values is absent.
    options: serve ? (headlessEditorFlags as typeof editorFlags) : editorFlags,
  });
  const { http, readOnly } = server(values);
  return {
    app: { mode: "edit", ...parseAppInputs(values, projectDir(positionals)) },
    http: http ?? (serve ? { port: 15710 } : undefined),
    readOnly,
    studio: await studioOf(values),
    window: serve ? undefined : windowOf(values),
  };
}

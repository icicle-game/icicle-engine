import { parseArgs } from "node:util";
import type { Optional } from "@icicle-engine/core";
import { type EditorPluginOptions, LOCALES } from "@icicle-engine/editor";
import {
  desktopFlags,
  parseDesktopFlags,
  parseWindowFlags,
  type WindowLaunch,
  windowFlags,
} from "@icicle-engine/host-desktop";
import {
  type BooleanFlag,
  defined,
  httpFlags,
  type LaunchInputs,
  type ListFlag,
  numberIn,
  oneOf,
  parseAppInputs,
  parseHttpFlags,
  type RunOptions,
  type StringFlag,
  seconds,
  startFlags,
  type Tolerance,
  usageError,
  wholeNumber,
  withHttpDefault,
} from "@icicle-engine/host-node";
import { themeIds } from "./theme.ts";

export { defined, desktopFlags, type WindowLaunch };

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
export const editorFlags: typeof headlessEditorFlags &
  typeof windowFlags &
  Record<"no-http", BooleanFlag> = {
  ...headlessEditorFlags,
  ...windowFlags,
  "no-http": {
    type: "boolean",
    help: "Disables the local HTTP inspection endpoint in windowed mode",
  },
};

/** The Editor's appearance for one session, as the flags give it. */
export type StudioLaunch = Pick<EditorPluginOptions, "theme" | "density" | "locale" | "uiScale">;

/** What a served or windowed command starts: the Apps' inputs whole, and the server beside them. */
export interface Launch<App extends LaunchInputs = LaunchInputs> {
  readonly app: App;
  readonly http: Optional<{ readonly port: number }>;
  readonly readOnly: Optional<boolean>;
}

type Values<F> = {
  readonly [K in keyof F]?: Optional<F[K] extends BooleanFlag ? boolean : string>;
};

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
  return { app: parseAppInputs(values, gameOf(positionals)), ...parseHttpFlags(values) };
}

/** `icicle desktop`. */
export function parseDesktop(args: readonly string[]): Launch & { readonly window: WindowLaunch } {
  const { positionals, app, window, http, readOnly } = parseDesktopFlags(args);
  return {
    app: { ...app, game: gameOf(positionals) },
    window,
    http,
    readOnly,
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
  const { http, readOnly } = parseHttpFlags(values);
  const window = serve ? undefined : parseWindowFlags(values);
  const noHttp = !serve && Boolean((values as { "no-http"?: boolean })["no-http"]);
  if (noHttp && http !== undefined) throw usageError("Pick one of --http and --no-http.");
  const defaultHttp = serve
    ? { port: 15710 }
    : noHttp || window?.headless
      ? undefined
      : { port: 0 };
  return {
    app: { mode: "edit", ...parseAppInputs(values, projectDir(positionals)) },
    http: http ?? defaultHttp,
    readOnly,
    studio: await studioOf(values),
    window,
  };
}

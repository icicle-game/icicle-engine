import {
  closeSync,
  existsSync,
  mkdirSync,
  openSync,
  realpathSync,
  statSync,
  writeSync,
} from "node:fs";
import { dirname, join, resolve } from "node:path";
import { parseArgs } from "node:util";
import {
  type AppOptions,
  closest,
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type Optional,
  projectManifestFile,
  serveInspection,
} from "@icicle-engine/core";
import { type EditorPluginOptions, editorPlugin } from "@icicle-engine/editor";
import { type RunDesktopAppOptions, runDesktopApp } from "@icicle-engine/host-desktop";
import {
  type AppHost,
  appFlags,
  assignProjectIds,
  bake,
  checkProjectIds,
  connectHttp,
  diffRuns,
  exitCodeOf,
  type Flag,
  flagsUsage,
  listAssetIds,
  loadGame,
  parseAppInputs,
  projectInputs,
  runHeadless,
  type Serving,
  serve,
  toRunError,
  untilSignal,
  usageError,
  wholeNumber,
} from "@icicle-engine/host-node";
import {
  copyProjectTemplate,
  createUserPreferenceStore,
  systemLanguages,
  type TemplateRoots,
  userConfigDir,
  writeWhole,
} from "@icicle-engine/node-io";
import { editorShot, editorShotFlags } from "./editor-shot.ts";
import {
  defined,
  desktopFlags,
  editorFlags,
  gameOf,
  type Launch,
  parseDesktop,
  parseEditor,
  parseRun,
  parseServe,
  projectDir,
  runFlags,
  type StudioLaunch,
  serveFlags,
  type WindowLaunch,
} from "./launch.ts";
import { startPreviewServer } from "./preview.ts";
import {
  projectFiles,
  projectSession,
  projectTemplates,
  shippedTemplates,
  startTemplates,
  writeProjectTsconfig,
} from "./project-session.ts";
import { type PublishTarget, publishProject } from "./publish.ts";
import { themeCommand, themeFlags } from "./theme.ts";

export interface Io {
  readonly stdout: { write(text: string): unknown };
  readonly stderr: { write(text: string): unknown };
}

const bakeFlags = {
  out: { type: "string", value: "<dir>", help: "Where to bake into; <dir>/dist by default" },
} as const;
const publishFlags = {
  target: {
    type: "string",
    default: "desktop",
    value: "<desktop|web>",
    help: "desktop or web; desktop by default",
  },
  out: {
    type: "string",
    value: "<dir>",
    help: "Where to write the published bundle; <projectDir>/release by default",
  },
  name: {
    type: "string",
    value: "<name>",
    help: "Name of the published bundle; the Project folder name by default",
  },
  "no-bake": {
    type: "boolean",
    help: "Skip baking Assets before publishing",
  },
} as const;
const previewFlags = {
  port: { type: "string", default: "4173", value: "<port>", help: "Port to bind; 4173 by default" },
  host: {
    type: "string",
    default: "127.0.0.1",
    value: "<host>",
    help: "Host to bind; 127.0.0.1 by default",
  },
} as const;
const idsFlags = {
  list: { type: "boolean", help: "Print the Asset Id of each file instead" },
  check: {
    type: "boolean",
    help: "Write nothing: list what is left to settle, broken references too, and exit 1 if any is",
  },
  fix: {
    type: "boolean",
    help: "Let the file with the shortest path keep an Asset Id several files came with",
  },
} as const;
const rpcFlags = {
  url: {
    type: "string",
    default: "http://127.0.0.1:15710/__icicle/rpc",
    value: "<endpoint>",
    help: "The App's endpoint, or auto[/<appId>] for the Project's Endpoint File's; port 15710 by default",
  },
  project: {
    type: "string",
    default: ".",
    value: "<dir>",
    help: "The Project --url auto reads; the working directory by default",
  },
  timeout: { type: "string", value: "<ms>", help: "How long to wait for the answer" },
} as const;
const newFlags = {
  template: {
    type: "string",
    default: "3d",
    value: "<name>",
    help: `${orList(projectTemplates)}; 3d by default`,
  },
} as const;

interface Command {
  /** What the command takes after its name, a line of what it does, and its flags. */
  readonly usage: readonly [args: string, summary: string, flags?: Readonly<Record<string, Flag>>];
  readonly run: (args: string[], io: Io) => Promise<number>;
}

const commands: Readonly<Record<string, Command>> = {
  run: {
    usage: [
      "<game.ts | projectDir> [flags]",
      "Runs a Game headless and prints its Run Result.",
      runFlags,
    ],
    run,
  },
  serve: {
    usage: [
      "<game.ts | projectDir> [flags]",
      "Serves a Game's Inspection Protocol over stdio, or HTTP with --http; it starts paused.",
      serveFlags,
    ],
    run: serveCommand,
  },
  rpc: {
    usage: ["<method> [params JSON] [flags]", "Calls one method of a served App.", rpcFlags],
    run: rpc,
  },
  schema: {
    usage: [
      "<game.ts | projectDir> [flags]",
      "Prints a Game's Registry and Scene schemas.",
      appFlags,
    ],
    run: schema,
  },
  diff: {
    usage: ["<a.json> <b.json>", "Names the first frame two Run Results of --hash-every part at."],
    run: diff,
  },
  bake: {
    usage: ["[projectDir] [flags]", "Bakes a Project for release, after vite build.", bakeFlags],
    run: bakeCommand,
  },
  publish: {
    usage: [
      "[projectDir] [flags]",
      "Publishes a Project as a standalone desktop bundle or a static web bundle.",
      publishFlags,
    ],
    run: publishCommand,
  },
  preview: {
    usage: [
      "[dir] [flags]",
      "Serves a published Web bundle over HTTP with COOP/COEP headers for SharedArrayBuffer.",
      previewFlags,
    ],
    run: previewCommand,
  },
  ids: {
    usage: [
      "[projectDir] [--list | --check | --fix]",
      "Gives each file of a Project an Asset Id, and refers by it where a file refers by path.",
      idsFlags,
    ],
    run: idsCommand,
  },
  new: {
    usage: ["<dir> [flags]", "Creates a Project from a Project Template.", newFlags],
    run: newProject,
  },
  desktop: {
    usage: ["<game.ts | projectDir> [flags]", "Runs a Game in a native window.", desktopFlags],
    run: desktopCommand,
  },
  editor: {
    usage: [
      "[projectDir | game.ts] [flags]",
      "Opens the Editor, main in Edit Mode, on the Start Screen without a Project.\nInput methods work on X11 only: not on native Wayland (GLFW_PLATFORM=wayland), Windows or macOS.",
      editorFlags,
    ],
    run: editorCommand,
  },
  "editor-shot": {
    usage: [
      "<projectDir> | --demo --out <dir> [flags]",
      `Runs main and the Editor App on a headless App Host, sets each state by protocol calls such as
editor.run_command, and writes the Editor App's render.screenshot, text by the Text Engine's
bundled fonts, to <out>/<theme>-<state>.png, or <out>/<locale>-<theme>-<state>.png in a locale
other than en-US. Unlike a real window: no pointer, so no hover.`,
      editorShotFlags,
    ],
    run: editorShot,
  },
  theme: {
    usage: [
      "list [--json] | check <id | file.toml> [--json]",
      "Lists the Themes, or checks one.",
      themeFlags,
    ],
    run: themeCommand,
  },
};

/** `a, b or c`. */
function orList(choices: readonly string[]): string {
  const first = choices.slice(0, -1).join(", ");
  return first === "" ? (choices[0] ?? "") : `${first} or ${choices.at(-1)}`;
}

function usageOf(name: string, { usage: [args, summary, flags] }: Command): string {
  return `Usage: icicle ${name} ${args}\n${summary}\n${flags ? `${flagsUsage(flags)}\n` : ""}`;
}

/** Runs one `icicle` command and resolves to its exit code. */
export async function main(args: readonly string[], io: Io): Promise<number> {
  const [name = "", ...rest] = args;
  try {
    if (name === "--help") {
      io.stdout.write(
        Object.entries(commands)
          .map(([n, { usage }]) => `icicle ${n} ${usage[0]}\n  ${usage[1]}\n`)
          .join(""),
      );
      return 0;
    }
    const command = Object.hasOwn(commands, name) ? commands[name] : undefined;
    if (!command)
      throw usageError(`Unknown command "${name}"; use ${orList(Object.keys(commands))}.`);
    if (rest.includes("--help")) {
      io.stdout.write(usageOf(name, command));
      return 0;
    }
    return await command.run(rest, io);
  } catch (e) {
    const parseFailed = String((e as { code?: unknown }).code).startsWith("ERR_PARSE_ARGS");
    const error = toRunError(parseFailed ? usageError((e as Error).message) : e);
    const exitCode = exitCodeOf(error.kind);
    io.stdout.write(`${JSON.stringify({ ok: false, exitCode, errors: [error] })}\n`);
    return exitCode;
  }
}

/** Opens `path` for writing, creating its directory. */
function fileWriter(path: string): { write(text: string): void; close(): void } {
  mkdirSync(dirname(path), { recursive: true });
  const fd = openSync(path, "w");
  return { write: (text) => writeSync(fd, text), close: () => closeSync(fd) };
}

async function run(args: string[], io: Io): Promise<number> {
  const { options, log: logFile, report } = parseRun(args);
  const log = logFile === undefined ? undefined : fileWriter(logFile);
  const result = await runHeadless({ ...options, log: log ?? io.stderr });
  log?.close();
  const json = `${JSON.stringify(result)}\n`;
  if (report !== undefined) await writeWhole(report, new TextEncoder().encode(json));
  io.stdout.write(json);
  return result.exitCode;
}

/** Exits 1 when the two runs diverge, naming the first frame that differs and what differs there. */
async function diff(args: string[], io: Io): Promise<number> {
  const { positionals } = parseArgs({ args, allowPositionals: true, options: {} });
  const [a, b, ...extra] = positionals;
  if (a === undefined || b === undefined || extra.length > 0)
    throw usageError(
      "Name two Run Results made with --hash-every, as in `icicle diff a.json b.json`.",
    );
  const result = await diffRuns(a, b);
  const exitCode = result.frame === null ? 0 : 1;
  io.stdout.write(`${JSON.stringify({ ok: exitCode === 0, exitCode, ...result })}\n`);
  return exitCode;
}

/**
 * Bakes a Project for release into `--out` (`<dir>/dist` by default), after `vite build`; exits 1
 * listing each problem on stderr when a reference is broken or an import fails.
 */
async function bakeCommand(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: bakeFlags,
  });
  const dir = projectDir(positionals) ?? ".";
  const out = values.out ?? join(dir, "dist");
  const { problems, assets } = await bake(dir, { out });
  if (problems.length > 0) {
    io.stderr.write(`${problems.join("\n")}\n`);
    return 1;
  }
  io.stdout.write(`Baked ${assets} Assets into ${join(out, "baked")}.\n`);
  return 0;
}

/** Publishes a Project as a standalone Desktop bundle or static Web bundle. */
async function publishCommand(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: publishFlags,
  });
  const target = values.target;
  if (target !== "desktop" && target !== "web") {
    throw usageError(`Unknown publish target "${target}"; use desktop or web.`);
  }
  const dir = projectDir(positionals) ?? ".";
  const outDir = values.out ?? join(dir, "release");
  const result = await publishProject({
    projectDir: dir,
    target: target as PublishTarget,
    outDir,
    name: values.name,
    bake: !values["no-bake"],
  });
  io.stdout.write(`${JSON.stringify({ ok: true, ...result })}\n`);
  return 0;
}

/** Gives a Project's files Asset Ids; exits 1 listing on stderr what is left to settle. */
async function idsCommand(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({ args, allowPositionals: true, options: idsFlags });
  const dir = projectDir(positionals) ?? ".";
  if (Object.keys(values).length > 1) throw usageError("Give one of --list, --check and --fix.");
  if (values.list) {
    for (const [id, path] of await listAssetIds(dir)) io.stdout.write(`${id} ${path}\n`);
    return 0;
  }
  const { changes, problems } = values.check
    ? { changes: [], problems: await checkProjectIds(dir) }
    : await assignProjectIds(dir, { fix: values.fix ?? false });
  for (const line of changes) io.stdout.write(`${line}\n`);
  for (const line of problems) io.stderr.write(`${line}\n`);
  return problems.length > 0 ? 1 : 0;
}

/** The Editor's preferences in the user config directory. */
const userPreferences = () => createUserPreferenceStore(userConfigDir());

/**
 * What `icicle editor [dir]` opens: the Project at `dir`, with its Layout, Hierarchy and recovery
 * files and the Start Screen's Project Session; the Start Screen alone without `dir` or when it is
 * no Project; a Game module as it is, with neither.
 */
async function editorTarget(given: Optional<string>) {
  const isDir = given !== undefined && statSync(given, { throwIfNoEntry: false })?.isDirectory();
  if (given !== undefined && !isDir) return { game: given, options: {}, session: false };
  if (given === undefined || !existsSync(join(given, projectManifestFile))) {
    return {
      game: undefined,
      options: given === undefined ? {} : { notAProject: resolve(given) },
      session: true,
    };
  }
  const root = realpathSync(given);
  await writeProjectTsconfig(root);
  const { path, ...files } = projectFiles(root);
  return { game: root, options: { project: path, ...files }, session: true };
}

/** The Editor App's Plugin on `appHost` for what `icicle editor` opens, with the user's preferences. */
async function editorOf(
  target: Awaited<ReturnType<typeof editorTarget>>,
  scene: Launch["app"]["scene"],
  studio: StudioLaunch,
) {
  const project = "project" in target.options ? target.options.project : undefined;
  const templates = target.session ? await startTemplates(shippedTemplates) : [];
  return (appHost: AppHost) =>
    editorPlugin(
      defined<EditorPluginOptions>({
        connect: appHost.connect,
        preferences: userPreferences(),
        systemLanguages: systemLanguages(),
        ...studio,
        scene:
          typeof scene === "string" && project !== undefined ? resolve(project, scene) : undefined,
        ...target.options,
        projects: target.session ? projectSession(appHost, shippedTemplates, templates) : undefined,
      }),
    );
}

/** `msg` and the endpoint as a log record on stderr. */
const serving = (io: Io, msg: string, url: string) =>
  io.stderr.write(
    `${JSON.stringify({ level: "info", source: "cli", msg: `${msg} ${url}`, url })}\n`,
  );

/** Serves until the transport ends or a signal closes it. */
async function untilClosed(io: Io, served: Serving): Promise<number> {
  if (served.url) serving(io, "Serving at", served.url);
  await untilSignal(served.closed, served.close);
  return 0;
}

async function previewCommand(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: previewFlags,
  });
  const dir = positionals[0] ?? ".";
  const port = wholeNumber("port", values.port) ?? 4173;
  const server = await startPreviewServer({ dir, host: values.host, port });
  serving(io, "Previewing at", server.url);
  await untilSignal(server.closed, server.close);
  return 0;
}

async function serveCommand(args: string[], io: Io): Promise<number> {
  const { app, http, readOnly } = parseServe(args);
  return untilClosed(io, await serve({ ...app, http, readOnly }));
}

/** `icicle editor`: `main` and the Editor App in a native window, or over HTTP only with `--serve`. */
async function editorCommand(args: string[], io: Io): Promise<number> {
  const { app: given, http, readOnly, studio, window } = await parseEditor(args);
  const target = await editorTarget(given.game);
  const app = { ...given, game: target.game };
  const editor = await editorOf(target, app.scene, studio);
  if (window === undefined) {
    return untilClosed(io, await serve({ ...app, http, readOnly, editor }));
  }
  const title = window.title ?? "Icicle GPU Editor";
  return inWindow({ app, http, readOnly, window: { ...window, title } }, io, {
    editor,
    decorated: false,
  });
}

async function rpc(args: string[], io: Io): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: rpcFlags,
  });
  const [method, paramsJson = "{}"] = positionals;
  if (method === undefined) throw usageError("Name the method, as in `icicle rpc app.info`.");
  let params: unknown;
  try {
    params = JSON.parse(paramsJson);
  } catch (e) {
    throw usageError(`The params are not JSON: ${(e as Error).message}`);
  }
  const timeout = wholeNumber("timeout", values.timeout);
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

/**
 * Creates a Project at `<dir>` by copying a Project Template there, `3d` unless `--template` names
 * another of the `offered` templates in `from`.
 */
export async function newProject(
  args: string[],
  io: Io,
  from: TemplateRoots = shippedTemplates,
  offered: readonly string[] = projectTemplates,
): Promise<number> {
  const { values, positionals } = parseArgs({
    args,
    allowPositionals: true,
    options: newFlags,
  });
  const given = projectDir(positionals);
  if (given === undefined)
    throw usageError("Name the new Project's directory, as in `icicle new my-game`.");
  const { template } = values;
  const available = await startTemplates(from, offered);
  const copied = available.includes(template)
    ? await copyProjectTemplate(from, template, given)
    : ({ ok: false, reason: "bad-template", available } as const);
  if (!copied.ok) {
    if (copied.reason === "not-empty") throw usageError(`"${given}" is not empty.`);
    const near = closest(template, [...copied.available]);
    const choices = near.length > 0 ? near : copied.available;
    throw usageError(`Unknown template "${template}"; use ${orList(choices)}.`);
  }
  const next = "Open it in the Editor, which also writes .icicle/tsconfig.json for IDE typing.";
  io.stdout.write(`${JSON.stringify({ ok: true, dir: copied.dir, template, next })}\n`);
  return 0;
}

async function desktopCommand(args: string[], io: Io): Promise<number> {
  return inWindow(parseDesktop(args), io);
}

/** Runs the launched Apps in a native window until it closes, then prints the result. */
async function inWindow(
  { app, http, readOnly, window }: Launch & { readonly window: WindowLaunch },
  io: Io,
  extra: Pick<RunDesktopAppOptions, "editor" | "decorated"> = {},
): Promise<number> {
  const controller = new AbortController();
  const result = await untilSignal(
    runDesktopApp({
      app,
      ...window,
      ...extra,
      http,
      readOnly,
      signal: controller.signal,
      onListening: (url) => void serving(io, "Desktop inspection at", url),
    }),
    () => controller.abort(),
  );
  io.stdout.write(`${JSON.stringify(result)}\n`);
  return 0;
}

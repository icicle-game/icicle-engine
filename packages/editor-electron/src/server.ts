import { randomUUID } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { mkdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import type { IncomingMessage, ServerResponse } from "node:http";
import { createRequire } from "node:module";
import { homedir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { projectManifestFile } from "@icicle-engine/core";
import { icicle } from "@icicle-engine/vite";
import solid from "@solidjs/vite-plugin";
import {
  type Alias,
  createServer,
  normalizePath,
  type Plugin,
  type ResolverFunction,
  type Rollup,
  type ViteDevServer,
} from "vite";
import { engineModule, engineRoot, engineTsconfig } from "./engine-resolve.ts";
import { popoutPath } from "./popout-window.ts";
import { userConfigDir } from "./user-dir.ts";

/** Where the dev server serves the Editor page. */
export const editorPath = "/__icicle/editor/";
/** Where the Editor page reads and writes the user's own Editor files, by name. */
const userPath = `${editorPath}user/`;
const userFileNames = new Set(["settings.toml", "keymap.toml", "layouts.toml"]);
const maxUserFile = 1024 * 1024;
/**
 * The popout window's page, which dockview fills from the Editor page: not through Vite, whose
 * client would reload the window, panels and all, on a full reload.
 */
const popoutHtml =
  '<!doctype html><html><head><meta charset="utf-8"><title></title></head><body></body></html>';

const pageDir = fileURLToPath(new URL("./page/", import.meta.url));
const editorModule = vitePath(engineModule("@icicle-engine/editor") as URL);
const editorSrc = dirname(editorModule);

/**
 * Solid as the Project has it, else as the Editor page has it: the Solid plugin pre-bundles it by
 * name from the Project root, which need not have it.
 */
const solidOfEditor: Alias = {
  find: /^(?:solid-js|@solidjs\/web)(?:\/.*)?$/,
  replacement: "$&",
  // Vite awaits it, though its type says the resolver is synchronous.
  customResolver: resolveSolid as unknown as ResolverFunction,
};

async function resolveSolid(
  this: Rollup.PluginContext,
  source: string,
  importer: string | undefined,
  options: Rollup.ResolveIdExtraOptions,
) {
  const next = { ...options, skipSelf: true };
  return (await this.resolve(source, importer, next)) ?? this.resolve(source, editorModule, next);
}

export interface EditorPageOptions {
  /**
   * The directory of the user's own Editor files (`settings.toml`, `keymap.toml`, `layouts.toml`):
   * `editor/` in the user's config directory by default.
   */
  readonly userDir?: string | undefined;
}

/**
 * Serves the Editor page at `/__icicle/editor/` from this package, next to the Project's own files,
 * with the Editor's TSX compiled by Solid; the Game's modules and the Project's pages are left as
 * they are. The page reads and writes the user's own Editor files at `/__icicle/editor/user/<name>`.
 */
export function editorPage({
  userDir = join(userConfigDir(process.env, process.platform, homedir()), "editor"),
}: EditorPageOptions = {}): Plugin[] {
  const page: Plugin = {
    name: "icicle-editor",
    config: () => ({
      // The Project root ("." is Vite's root), and the Bundled Engine, which holds the page's
      // modules and the engine's.
      server: { fs: { allow: [".", fileURLToPath(engineRoot)] } },
      resolve: { alias: [solidOfEditor] },
      // Pre-bundles the page's dependencies at start, like the Project's own pages: one found
      // mid-session would re-bundle them all and fail the App Worker importing the Game.
      optimizeDeps: { entries: [normalizePath(join(pageDir, "index.html"))] },
    }),
    configureServer(server) {
      server.middlewares.use((req, res, next) => {
        if (!req.url?.startsWith(userPath)) return next();
        userFile(userDir, req, res).catch(next);
      });
      server.middlewares.use((req, res, next) => {
        if (req.url?.split("?")[0] !== popoutPath) return next();
        // The Editor page's headers: cross-origin isolated alike, or the two could not reach each other.
        for (const [name, value] of Object.entries(server.config.server.headers ?? {})) {
          if (value !== undefined) res.setHeader(name, value);
        }
        res.setHeader("Content-Type", "text/html; charset=utf-8");
        res.end(popoutHtml);
      });
      // Vite then serves the page's files itself, with the Project's headers and HMR client.
      server.middlewares.use((req, _res, next) => {
        if (req.url?.startsWith(editorPath)) {
          req.url = editorPageUrl(pageDir, req.url.slice(editorPath.length));
        }
        next();
      });
    },
  };
  return [
    bundledEngine(),
    page,
    dockviewCss(),
    // Performance tracks would go into every page the server serves, the Project's too.
    ...solid({
      // @lucide/solid is published as uncompiled JSX for Solid to compile.
      include: [`${editorSrc}/**/*.tsx`, "**/node_modules/@lucide/solid/dist/source/**/*.jsx"],
      performanceTracks: false,
      refresh: false,
    }),
  ];
}

/** A GET or PUT of one of the user's Editor files, from this server's own pages alone. */
async function userFile(dir: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const name = req.url?.slice(userPath.length).split("?")[0] ?? "";
  const { origin, host } = req.headers;
  const reply = (status: number) => {
    res.statusCode = status;
    res.end();
  };
  if (origin !== undefined && origin !== `http://${host}`) return reply(403);
  if (!userFileNames.has(name)) return reply(404);
  const file = join(dir, name);
  if (req.method === "GET") {
    // Only a missing file is a 404: the page writes over what it takes for none.
    const text = await readFile(file, "utf8").catch((e: NodeJS.ErrnoException) => {
      if (e.code === "ENOENT") return undefined;
      throw e;
    });
    if (text === undefined) return reply(404);
    res.setHeader("Content-Type", "text/plain; charset=utf-8");
    return void res.end(text);
  }
  if (req.method !== "PUT") return reply(405);
  const chunks: Buffer[] = [];
  let size = 0;
  for await (const chunk of req as AsyncIterable<Buffer>) {
    size += chunk.length;
    if (size > maxUserFile) return reply(413);
    chunks.push(chunk);
  }
  await mkdir(dir, { recursive: true });
  // Whole or not at all: a reader never sees half a file.
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, Buffer.concat(chunks));
    await rename(temp, file);
  } catch (e) {
    await rm(temp, { force: true });
    throw e;
  }
  reply(204);
}

/**
 * The `/@fs/` URL Vite serves a file of the Editor page from, for `file` (a path with its query)
 * under `/__icicle/editor/`: a Windows directory has a drive letter and backslashes, which Vite
 * reads only as `/@fs/C:/…`.
 */
export function editorPageUrl(dir: string, file: string): string {
  const path = dir.replaceAll("\\", "/").replace(/^\//, "");
  return `/@fs/${path}${file === "" || file.startsWith("?") ? `index.html${file}` : file}`;
}

/**
 * Resolves `@icicle-engine/*` to the Bundled Engine, whatever the Project's own node_modules hold:
 * the page, the App Worker, the Task Pool Workers and the Game then share one engine, with one set
 * of Registry kinds and Components.
 */
function bundledEngine(): Plugin {
  return {
    name: "icicle-bundled-engine",
    enforce: "pre",
    resolveId(source) {
      const url = engineModule(source);
      return url && vitePath(url);
    },
  };
}

/** The Vite id of the file at `url`: its path, with a Windows drive letter and forward slashes. */
export function vitePath(url: URL, windows: boolean = process.platform === "win32"): string {
  return fileURLToPath(url, { windows }).replaceAll("\\", "/");
}

/**
 * dockview's stylesheet as `virtual:dockview.css`: dockview-core ships no `.css` file, only the
 * stylesheet as a string its UMD bundle injects itself.
 */
function dockviewCss(): Plugin {
  const id = "virtual:dockview.css";
  return {
    name: "icicle-dockview-css",
    resolveId: (source) => (source === id ? `\0${id}` : undefined),
    load(source) {
      if (source !== `\0${id}`) return;
      const umd = createRequire(editorModule).resolve("dockview-core/dist/dockview-core.js");
      const css = /s\.textContent = ("(?:[^"\\]|\\.)*");/.exec(readFileSync(umd, "utf8"))?.[1];
      // Found on upgrading dockview, not as a page without its styles.
      if (!css) throw new Error(`${umd} no longer holds dockview's stylesheet.`);
      return JSON.parse(css) as string;
    },
  };
}

/**
 * What `dir` holds: a Project, a Project in an older format `icicle migrate` converts (one with
 * `icicle.json`), or neither. Only whether its manifest file is there; the Editor opens no dev
 * server on a directory that is no Project.
 */
export function projectDirState(dir: string): "project" | "old" | "none" {
  if (existsSync(join(dir, projectManifestFile))) return "project";
  return existsSync(join(dir, "icicle.json")) ? "old" : "none";
}

/**
 * Gets the Project at `dir` ready for its dev server: writes the tsconfig the Project's own
 * `tsconfig.json` extends, which types its Game against this Editor's engine, unless the same
 * text is there. Nothing here keeps a Project from opening: what fails is warned of, once.
 */
export async function prepareProject(dir: string, _userDir: string): Promise<void> {
  const file = join(dir, ".icicle", "tsconfig.json");
  try {
    const tsconfig = engineTsconfig();
    // Only a missing file is taken for none: one there but unreadable is an error, not written over.
    const current = await readFile(file, "utf8").catch((e: NodeJS.ErrnoException) => {
      if (e.code === "ENOENT") return undefined;
      throw e;
    });
    if (current === tsconfig) return;
    await mkdir(join(dir, ".icicle"), { recursive: true });
    await writeFile(file, tsconfig);
  } catch (e) {
    console.warn(`The Editor could not write ${file}, so an IDE lacks the engine's types:`, e);
  }
}

/** Starts a dev server on the Project directory that serves the Editor page; local clients only. */
export async function serveProject(
  projectDir: string,
  options: EditorPageOptions = {},
): Promise<ViteDevServer> {
  const server = await createServer({
    root: projectDir,
    configFile: false,
    plugins: [icicle(), editorPage(options)],
    server: { host: "127.0.0.1", port: 0 },
  });
  return server.listen();
}

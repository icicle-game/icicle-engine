import { existsSync, readFileSync } from "node:fs";
import type { AddressInfo } from "node:net";
import { dirname, isAbsolute, join, relative, resolve } from "node:path";
import {
  type AssetManifest,
  assetIdsSeenFile,
  NotFoundError,
  type Optional,
  type ProjectManifest,
  projectDirs,
  projectFile,
  projectManifestFile,
  projectManifestOf,
  projectText,
} from "@icicle-engine/core";
import {
  assetIdScanner,
  createEndpointFile,
  isWriteTemp,
  localInspectionMiddleware,
  rootFs,
} from "@icicle-engine/node-io";
import {
  type EnvironmentModuleNode,
  normalizePath,
  type Plugin,
  type Rolldown,
  type ViteDevServer,
} from "vite";

/** The Page Bridge's end of the HMR channel: its client object stays the same while it is connected. */
type PageClient = { send(event: string, payload?: unknown): void };

// Shared memory, and so the Task Pool, needs a cross-origin isolated page.
const isolation = {
  "Cross-Origin-Opener-Policy": "same-origin",
  "Cross-Origin-Embedder-Policy": "require-corp",
};

export interface IcicleOptions {
  /** Lets agents call only `read` methods; the others fail with `icicle.forbidden`. */
  readonly readOnly?: boolean;
  /** Milliseconds the Relay waits for an App's answer before failing with `icicle.timeout`; 30 s by default. */
  readonly timeout?: number;
}

/**
 * The Project Manifest of the Project at `root`, or nothing when `root` is no Project; throws for one
 * that is not valid.
 */
function manifestOf(root: string): Optional<ProjectManifest> {
  const file = join(root, projectManifestFile);
  if (!existsSync(file)) return undefined;
  try {
    return projectManifestOf(readFileSync(file, "utf8"));
  } catch (e) {
    throw new Error(`The Project Manifest "${file}" is not valid: ${(e as Error).message}`);
  }
}

const warned = new Set<string>();

/** manifestOf for the dev server: one that is not valid is warned of, once, and counts as none. */
function servedManifestOf(root: string): Optional<ProjectManifest> {
  try {
    return manifestOf(root);
  } catch (e) {
    const { message } = e as Error;
    if (!warned.has(message)) console.warn(`[icicle] ${message}`);
    warned.add(message);
    return undefined;
  }
}

/**
 * Why the tsconfig.json at `root` cannot load: an `extends` naming a file that is not there;
 * undefined when it can, as far as its own relative `extends` tell.
 */
function tsconfigProblem(root: string): Optional<string> {
  let text: string;
  try {
    text = readFileSync(join(root, "tsconfig.json"), "utf8");
  } catch {
    return undefined;
  }
  // tsconfig.json may hold comments and trailing commas, so only the value is parsed.
  const value = /"extends"\s*:\s*("(?:[^"\\]|\\.)*"|\[[^\]]*\])/.exec(text)?.[1] ?? "[]";
  let specs: string[];
  try {
    specs = [JSON.parse(value.replace(/,\s*\]$/, "]"))].flat();
  } catch {
    return undefined;
  }
  for (const spec of specs) {
    // shortcut: a package's tsconfig is left to Vite to find; resolve it here too if those break opaquely.
    if (!/^\.\.?\//.test(spec) && !isAbsolute(spec)) continue;
    const file = resolve(root, spec);
    if (!existsSync(file) && !existsSync(`${file}.json`)) {
      return `The Project's tsconfig.json extends "${spec}", which does not exist; fix or remove its "extends".`;
    }
  }
  return undefined;
}

/** The directories of the Project at `root` its Assets are in; none without a valid Project Manifest. */
function dirsOf(root: string): readonly string[] {
  const manifest = servedManifestOf(root);
  return manifest ? projectDirs(manifest) : [];
}

/** The id scanner of each Project `root`'s directories `dirs` and authored endings. */
const scanners = new Map<string, ReturnType<typeof assetIdScanner>>();

/** The Asset Ids in the directories `dirs` of `root`: of its code and of files ending in one of `authored`. */
function idsIn(
  root: string,
  dirs: readonly string[],
  authored: readonly string[],
): (readonly [path: string, id: string])[] {
  // A scanner forgets what it read of the files it passes over.
  const key = JSON.stringify([root, dirs, authored]);
  const scan = scanners.get(key) ?? assetIdScanner(root, dirs);
  scanners.set(key, scan);
  return scan(authored);
}

/** The text of the last-seen cache of the Project at `root`. */
function seenIn(root: string): string {
  try {
    return readFileSync(join(root, assetIdsSeenFile), "utf8");
  } catch {
    return "";
  }
}

/** The Game module of the Project at `root`, or nothing without a valid Project Manifest or when no file is it. */
function gameOf(root: string, manifest: Optional<ProjectManifest>): Optional<string> {
  const ids = manifest && idsIn(root, projectDirs(manifest), []);
  const path =
    ids && (projectFile(manifest.game, ids) ?? projectFile(manifest.game, ids, seenIn(root)));
  return path === undefined ? undefined : normalizePath(resolve(root, path));
}

/** Whether one of `games` is among the modules or what imports them, directly or not. */
function imports(games: ReadonlySet<string>, modules: Iterable<EnvironmentModuleNode>): boolean {
  const seen = new Set<EnvironmentModuleNode>();
  const stack = [...modules];
  for (let m = stack.pop(); m; m = stack.pop()) {
    if (m.file !== null && games.has(m.file)) return true;
    if (seen.has(m)) continue;
    seen.add(m);
    stack.push(...m.importers);
  }
  return false;
}

/**
 * The icicle Vite plugin: cross-origin isolation headers, and the Relay that lets agents call the
 * dev server page's Apps at `POST /__icicle/rpc[/<appId>]` (without one, the latest App, or the
 * Host when there is none), list them with their Instance Ids at `GET /__icicle/apps`, and lets
 * the page write files under the Project root (the Vite root). While the dev server of a Project
 * runs, the Project's Endpoint File names the Relay and its Apps. A change to the code of the Project's Game module
 * reaches pages as the `icicle:game-changed` event instead of an update or reload. A production
 * build keeps the page, its Workers and its Games in one module graph (see `oneModuleGraph`),
 * and ships a Project's Game and Project Manifest with it; `icicle bake` adds its Assets after.
 */
export function icicle({ readOnly = false, timeout = 30_000 }: IcicleOptions = {}): Plugin {
  let building = false;
  let root = "";
  /** The Project being built, and the reference to its Game's chunk. */
  let project: Optional<{ manifest: ProjectManifest; game: string }>;
  /** The Endpoint File of the Project the dev server serves. */
  let endpoint: Optional<ReturnType<typeof endpointRecord>>;
  /** Where the Project's Game is, and was: a page that loaded it there is no less of it after it moved. */
  const games = new Set<string>();
  return {
    name: "icicle",
    closeServer: () => endpoint?.close(),
    // Ahead of Vite's own Worker and asset handling of `new URL(..., import.meta.url)`.
    enforce: "pre",
    config: ({ root = "", cacheDir, optimizeDeps }, { command }) => {
      building = command === "build";
      const at = resolve(root);
      const game = gameOf(at, building ? manifestOf(at) : servedManifestOf(at));
      if (game !== undefined) games.add(game);
      return {
        // Not the nearest package.json's: dev servers for other roots under it would replace the
        // dependencies this one serves. Not node_modules: a Project without dependencies has none.
        ...(cacheDir === undefined && { cacheDir: join(resolve(root), ".icicle", "vite") }),
        // Tells the page it can ask this dev server.
        ...(!building && { define: { "import.meta.env.ICICLE_RELAY": "true" } }),
        // The Import Cache and Editor state change there; no page needs to hear of it.
        server: { headers: isolation, watch: { ignored: ["**/.icicle/**"] } },
        preview: { headers: isolation },
        optimizeDeps: {
          // Jolt finds its Wasm and pthread script by import.meta.url, beside its own module.
          exclude: ["jolt-physics"],
          // Every thread's dependencies, pre-bundled at start: otherwise a Worker's first import of
          // one nobody pre-bundled re-bundles them all mid-run, failing the imports on their way.
          rolldownOptions: { plugins: [scanThreads] },
          // The Project's Game too, which a page loads by the Project Manifest's path; the page may
          // even come from elsewhere, like the Editor's.
          ...(game !== undefined &&
            optimizeDeps?.entries === undefined && {
              entries: ["**/*.html", normalizePath(relative(resolve(root), game))],
            }),
        },
        // Vite's preload helper reads `document`, which Workers lack.
        build: { modulePreload: false },
      };
    },
    configResolved(config) {
      root = config.root;
    },
    buildStart() {
      const manifest = building ? manifestOf(root) : undefined;
      if (!manifest) return;
      const id = gameOf(root, manifest);
      if (id === undefined) {
        throw new Error(
          `The Game "${manifest.game}" of ${projectManifestFile} names no file, or several.`,
        );
      }
      const game = this.emitFile({ type: "chunk", id, preserveSignature: "allow-extension" });
      project = { manifest, game };
    },
    transform(code, id) {
      // Ahead of Vite's own TypeScript transform, whose error names neither tsconfig.json nor the fix.
      if (/\.[cm]?tsx?$/.test(id) && id.startsWith(`${root}/`) && !id.includes("/node_modules/")) {
        const problem = tsconfigProblem(root);
        if (problem) this.error(problem);
      }
      if (building) return oneModuleGraph(this, code, id);
    },
    generateBundle(_, bundle) {
      if (!project) return;
      // A Project ships Baked Data, which needs no importing; only the Importers' own code loads it.
      for (const [name, file] of Object.entries(bundle)) {
        if (file.type !== "asset") continue;
        if (file.originalFileNames.some((f) => /importers\/wasm\/icicle-import\.wasm$/.test(f)))
          delete bundle[name];
      }
      const { manifest, game } = project;
      const source = projectText(manifest);
      this.emitFile({ type: "asset", fileName: projectManifestFile, source });
      // The page finds the Game at run time by what this says; `icicle bake` adds the Assets.
      const assets: AssetManifest = {
        format: "icicle.assetManifest@1",
        game: this.getFileName(game),
        assets: {},
        ids: {},
      };
      this.emitFile({
        type: "asset",
        fileName: "baked/manifest.json",
        source: `${JSON.stringify(assets, null, 2)}\n`,
      });
    },
    hotUpdate({ file, modules, timestamp, server }) {
      if (this.environment.name !== "client") return;
      const game = gameOf(server.config.root, servedManifestOf(server.config.root));
      if (game !== undefined) games.add(game);
      if (!imports(games, modules)) return;
      // App Workers load the Game anew on a rebuild, so they must get the changed code.
      const invalidated = new Set<EnvironmentModuleNode>();
      for (const m of modules) {
        this.environment.moduleGraph.invalidateModule(m, invalidated, timestamp, true);
      }
      const path = normalizePath(relative(server.config.root, file));
      this.environment.hot.send({
        type: "custom",
        event: "icicle:game-changed",
        data: { file: path },
      });
      return [];
    },
    configureServer(server) {
      const root = server.config.root;
      // appId → the page that has it and the App's Instance Id; Map order is registration order,
      // so the last is the latest.
      const apps = new Map<string, { page: PageClient; instance: string }>();
      // The pages that host a Project, latest last.
      const hosts = new Set<PageClient>();
      const pending = new Map<number, { page: PageClient; done(reply: RpcReply): void }>();
      let next = 0;

      if (servedManifestOf(root)) endpoint = endpointRecord(server, () => [...apps.keys()]);
      tellFilesChanged(server);
      const forget = (page: PageClient) => {
        for (const [appId, owner] of apps) if (owner.page === page) apps.delete(appId);
        hosts.delete(page);
        endpoint?.write();
      };
      server.ws.on(
        "icicle:apps",
        (
          announced: { apps: { appId: string; instance: string }[]; host?: boolean },
          page: PageClient,
        ) => {
          forget(page);
          for (const { appId, instance } of announced.apps) {
            apps.delete(appId);
            apps.set(appId, { page, instance });
          }
          if (announced.host) hosts.add(page);
          endpoint?.write();
        },
      );
      server.ws.on("vite:client:disconnect", (_: unknown, page: PageClient) => {
        forget(page);
        for (const [id, p] of pending) {
          if (p.page !== page) continue;
          pending.delete(id);
          p.done({ id, error: "The page closed before it answered." });
        }
      });
      server.ws.on("icicle:rpc", (reply: RpcReply) => {
        pending.get(reply.id)?.done(reply);
        pending.delete(reply.id);
      });
      const files = rootFs(root, {
        label: "Project root",
        pruneStop: () => [...dirsOf(root), ""].map((dir) => join(root, dir)),
      });

      server.ws.on("icicle:file", async (request: FileRequest, page: PageClient) => {
        try {
          if (request.op === "list") {
            page.send("icicle:file", { id: request.id, paths: await files.list(request.path) });
            return;
          }
          if (request.op === "ids") {
            const ids = idsIn(root, dirsOf(root), request.authored);
            page.send("icicle:file", { id: request.id, ids, ...(readOnly && { readOnly }) });
            return;
          }
          if (request.op === "write") {
            await files.write(request.path, Buffer.from(request.base64, "base64"));
          } else if (request.op === "move") {
            await files.move(request.path, request.to);
          } else if (request.op === "remove") {
            await files.remove(request.path);
          } else {
            throw new Error(
              `Unknown file operation "${String((request as { op?: unknown }).op)}".`,
            );
          }
          page.send("icicle:file", { id: request.id });
        } catch (e) {
          page.send("icicle:file", { id: request.id, ...failure(e) });
        }
      });

      const inspection = localInspectionMiddleware({
        apps: () => [...apps].map(([appId, { instance }]) => ({ appId, instance })),
        async rpc(requestedAppId, message) {
          const appId = requestedAppId ?? [...apps.keys()].at(-1);
          const page = appId === undefined ? [...hosts].at(-1) : apps.get(appId)?.page;
          if (!page) {
            const detail =
              appId === undefined ? "No page has an App open to the Relay." : `No App "${appId}".`;
            return {
              kind: "error",
              status: 404,
              code: -32001,
              errorKind: "icicle.unknown_name",
              message: detail,
              candidates: [...apps.keys()],
            };
          }
          const id = ++next;
          const answer = await new Promise<Optional<RpcReply>>((done) => {
            const timer = setTimeout(() => {
              pending.delete(id);
              done(undefined);
            }, timeout);
            pending.set(id, {
              page,
              done(reply) {
                clearTimeout(timer);
                done(reply);
              },
            });
            page.send("icicle:rpc", { id, appId, message, readOnly });
          });
          if (answer === undefined) {
            return {
              kind: "error",
              status: 504,
              code: -32010,
              errorKind: "icicle.timeout",
              message: `The App "${appId ?? "host"}" did not answer within ${timeout} ms; it may be stuck in a Step.`,
            };
          }
          if (answer.error !== undefined) {
            return {
              kind: "error",
              status: 502,
              code: -32010,
              errorKind: "icicle.method_failed",
              message: answer.error,
            };
          }
          return { kind: "response", response: answer.response };
        },
      });
      server.middlewares.use((req, res, next_) => {
        void inspection(req, res, next_).catch(next_);
      });
      // Vite answers with what it makes of code, styles and pages; a page that edits them needs the files.
      server.middlewares.use((req, res, next_) => {
        const asked = rawFile.exec(req.url ?? "")?.[1];
        const { base } = server.config;
        if (!asked?.startsWith(base)) return next_();
        const read = async () => files.read(decodeURIComponent(asked.slice(base.length)));
        read().then(
          (bytes) => res.setHeader("Content-Type", "application/octet-stream").end(bytes),
          () => res.writeHead(404).end(),
        );
      });
    },
  };
}

/**
 * Sends pages `icicle:files-changed {paths}` for the files added, changed or removed in the
 * Project's directories, by path from its root, gathered until none changes for 50 ms.
 */
function tellFilesChanged(server: ViteDevServer): void {
  const root = server.config.root;
  let changed = new Set<string>();
  let timer: Optional<ReturnType<typeof setTimeout>>;
  const flush = () => {
    const dirs = dirsOf(root);
    const paths = [...changed].filter((p) => dirs.some((dir) => p.startsWith(`${dir}/`)));
    changed = new Set();
    if (paths.length > 0) server.ws.send("icicle:files-changed", { paths });
  };
  const onFile = (file: string) => {
    if (isWriteTemp(file)) return;
    changed.add(normalizePath(relative(root, file)));
    clearTimeout(timer);
    timer = setTimeout(flush, 50);
  };
  server.watcher.on("add", onFile).on("change", onFile).on("unlink", onFile);
}

/**
 * The Endpoint File of the Project the dev server serves, naming its Relay and the Apps `apps()`
 * lists: written once the server listens, and again on each `write()`, whole and in order. `close`
 * removes it, unless another server of the Project has written its own since.
 */
function endpointRecord(server: ViteDevServer, apps: () => string[]) {
  const handle = createEndpointFile(server.config.root, {
    onError: (e) => server.config.logger.warn(`Cannot write the Endpoint File: ${e.message}`),
  });
  let url: Optional<string>;
  const write = () => {
    if (url !== undefined) void handle.write(url, apps());
  };
  const http = server.httpServer;
  http?.once("listening", () => {
    const { address, port } = http.address() as AddressInfo;
    const host =
      address === "::" || address === "0.0.0.0"
        ? "localhost"
        : address.includes(":")
          ? `[${address}]`
          : address;
    url = `http://${host}:${port}/__icicle/rpc`;
    write();
  });
  return {
    write,
    close: () => handle.close(),
  };
}

/** `new URL("<path>", import.meta.url)`, or else a module's own `import.meta.url`. */
const urlPattern =
  /new\s+URL\(\s*(["'`])([^"'`]+)\1\s*,\s*import\.meta\.url\s*\)|import\.meta\.url/g;

/** Whether `path`, from `new URL(path, import.meta.url)`, names a module beside the code. */
const isModule = (path: string) =>
  /\.[mc]?[jt]s$/.test(path) && !/^\/|^[a-z][\w+.-]*:|\$\{/i.test(path);

/**
 * Leads the dev server's dependency scan on to the modules that code finds by
 * `new URL(..., import.meta.url)`, Workers' entries and Games, as if it imported them.
 */
const scanThreads: Rolldown.Plugin = {
  name: "icicle:scan-threads",
  transform(code) {
    const imports = [...code.matchAll(urlPattern)]
      .map(([, , path]) => path)
      .filter((path) => path !== undefined && isModule(path))
      .map((path) => `import ${JSON.stringify(path)};`);
    if (imports.length > 0) return `${code}\n${imports.join("\n")}`;
  },
};

/**
 * Threads find modules by URL: a Worker's entry, a Game given to `mount`, a Plugin's address (its
 * module's own `import.meta.url`). In a build, each such module becomes a chunk of its own that
 * keeps its exports' names, and the URL becomes that chunk's. All of them stay in the page's one
 * module graph, so every thread loads the same chunks.
 */
function oneModuleGraph(
  ctx: { emitFile(file: Rolldown.EmittedChunk): string },
  code: string,
  id: string,
): Optional<string> {
  if (id.startsWith("\0") || id.includes("?") || !code.includes("import.meta.url")) return;
  const chunkUrl = (module: string) => {
    const ref = ctx.emitFile({ type: "chunk", id: module, preserveSignature: "allow-extension" });
    return `new URL(import.meta.ROLLUP_FILE_URL_${ref}, import.meta.url)`;
  };
  let own: Optional<string>;
  return code.replace(urlPattern, (match, _quote, path?: string) => {
    // The module's own URL: its chunk exports its names, even when its code lands in a shared chunk.
    if (path === undefined) {
      own ??= `${chunkUrl(id)}.href`;
      return own;
    }
    // Other files, such as Wasm, are Vite's assets; root-relative and absolute URLs stay as they are.
    if (!isModule(path)) return match;
    return chunkUrl(resolve(dirname(id), path));
  });
}

/** A request for a file itself that Vite would transform. */
const rawFile =
  /^(\/[^?]*\.(?:[cm]?[jt]sx?|html?|css|less|s[ac]ss|styl|vue|svelte))\?icicle-file$/i;

interface RpcReply {
  readonly id: number;
  readonly response?: string;
  readonly error?: string;
}

type FileRequest = { readonly id: number } & (
  | { readonly op: "write"; readonly path: string; readonly base64: string }
  | { readonly op: "move"; readonly path: string; readonly to: string }
  | { readonly op: "remove"; readonly path: string }
  | { readonly op: "list"; readonly path: string }
  | { readonly op: "ids"; readonly authored: readonly string[] }
);

/** A failed file request's answer: its message, named NotFoundError when the file is missing. */
const failure = (e: unknown) => ({
  error: (e as Error).message,
  ...(e instanceof NotFoundError && { name: "NotFoundError" }),
});

export { type Alias as ViteAlias, build as viteBuild, type Plugin as VitePlugin } from "vite";

import { randomUUID } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import {
  lstat,
  mkdir,
  readdir,
  readFile,
  realpath,
  rename,
  rm,
  rmdir,
  writeFile,
} from "node:fs/promises";
import type { IncomingMessage, ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import {
  type EndpointFile,
  endpointFile,
  noProjectManifestHint,
  type ProjectManifest,
  projectManifestFile,
  projectManifestOf,
  projectText,
} from "@icicle-engine/core";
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
 * The Project Manifest of the Project at `root`, or nothing when `root` is no Project; throws, saying
 * how to migrate, for one that is not valid or an old Project's `icicle.json`.
 */
function manifestOf(root: string): ProjectManifest | undefined {
  const file = join(root, projectManifestFile);
  if (!existsSync(file)) {
    if (!existsSync(join(root, "icicle.json"))) return undefined;
    throw new Error(`No Project Manifest "${file}", only an icicle.json. ${noProjectManifestHint}`);
  }
  try {
    return projectManifestOf(readFileSync(file, "utf8"));
  } catch (e) {
    const why = (e as Error).message;
    throw new Error(`The Project Manifest "${file}" is not valid: ${why} ${noProjectManifestHint}`);
  }
}

const warned = new Set<string>();

/** manifestOf for the dev server: one that is not valid is warned of, once, and counts as none. */
function servedManifestOf(root: string): ProjectManifest | undefined {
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
function tsconfigProblem(root: string): string | undefined {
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

/** The asset root of the Project at `root`, or `root` itself without a valid Project Manifest. */
const assetRoot = (root: string): string => resolve(root, servedManifestOf(root)?.assets ?? "");

/** The Game module of the Project at `root`, or nothing without a valid Project Manifest. */
function gameOf(root: string, building = false): string | undefined {
  const manifest = building ? manifestOf(root) : servedManifestOf(root);
  return manifest && normalizePath(resolve(root, manifest.game));
}

/** Whether `game` is among the modules or what imports them, directly or not. */
function imports(game: string, modules: Iterable<EnvironmentModuleNode>): boolean {
  const seen = new Set<EnvironmentModuleNode>();
  const stack = [...modules];
  for (let m = stack.pop(); m; m = stack.pop()) {
    if (m.file === game) return true;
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
  let project: { manifest: ProjectManifest; game: string } | undefined;
  /** The Endpoint File of the Project the dev server serves. */
  let endpoint: ReturnType<typeof endpointRecord> | undefined;
  return {
    name: "icicle",
    closeServer: () => endpoint?.close(),
    // Ahead of Vite's own Worker and asset handling of `new URL(..., import.meta.url)`.
    enforce: "pre",
    config: ({ root = "", cacheDir, optimizeDeps }, { command }) => {
      building = command === "build";
      const game = gameOf(resolve(root), building);
      return {
        // Not the nearest package.json's: dev servers for other roots under it would replace the
        // dependencies this one serves. Not node_modules: a Project without dependencies has none.
        ...(cacheDir === undefined && { cacheDir: join(resolve(root), ".icicle", "vite") }),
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
      const id = resolve(root, manifest.game);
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
    generateBundle() {
      if (!project) return;
      // The page finds the Game at run time by the Project Manifest's path; `icicle bake` adds the Assets.
      const { manifest, game } = project;
      this.emitFile({
        type: "asset",
        fileName: projectManifestFile,
        source: projectText({ ...manifest, game: this.getFileName(game) }),
      });
    },
    hotUpdate({ file, modules, timestamp, server }) {
      if (this.environment.name !== "client") return;
      const game = gameOf(server.config.root);
      if (game === undefined || !imports(game, modules)) return;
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
      server.ws.on("icicle:write", async ({ id, path, base64 }: WriteRequest, page: PageClient) => {
        try {
          await writeInside(root, path, Buffer.from(base64, "base64"));
          page.send("icicle:write", { id });
        } catch (e) {
          page.send("icicle:write", { id, error: (e as Error).message });
        }
      });

      server.ws.on("icicle:move", async ({ id, from, to }: MoveRequest, page: PageClient) => {
        try {
          await moveInside(root, from, to);
          page.send("icicle:move", { id });
        } catch (e) {
          page.send("icicle:move", { id, ...failure(e) });
        }
      });

      server.ws.on("icicle:remove", async ({ id, path }: RemoveRequest, page: PageClient) => {
        try {
          await removeInside(root, path);
          page.send("icicle:remove", { id });
        } catch (e) {
          page.send("icicle:remove", { id, ...failure(e) });
        }
      });

      server.ws.on("icicle:list", async ({ id, dir }: ListRequest, page: PageClient) => {
        try {
          page.send("icicle:list", { id, paths: await listInside(root, dir) });
        } catch (e) {
          page.send("icicle:list", { id, error: (e as Error).message });
        }
      });

      server.middlewares.use(async (req, res, next_) => {
        const path = new URL(req.url ?? "/", "http://localhost").pathname;
        const rpc = /^\/__icicle\/rpc(?:\/([^/]+))?$/.exec(path);
        if (!rpc && path !== "/__icicle/apps") return next_();
        if (!isLocal(req))
          return reply(res, 403, { error: "Only local clients may use the Relay." });
        if (!rpc) {
          if (req.method !== "GET") return reply(res, 405, { error: "Use GET." });
          return reply(
            res,
            200,
            [...apps].map(([appId, { instance }]) => ({ appId, instance })),
          );
        }
        if (req.method !== "POST") return reply(res, 405, { error: "POST a JSON-RPC message." });
        const appId = rpc[1] ?? [...apps.keys()].at(-1);
        const page = appId === undefined ? [...hosts].at(-1) : apps.get(appId)?.page;
        if (!page) {
          const message =
            appId === undefined ? "No page has an App open to the Relay." : `No App "${appId}".`;
          return reply(
            res,
            404,
            rpcError(-32001, "icicle.unknown_name", message, [...apps.keys()]),
          );
        }
        const message = await body(req);
        const id = ++next;
        const answer = await new Promise<RpcReply | undefined>((done) => {
          const timer = setTimeout(() => {
            pending.delete(id);
            done(undefined);
          }, timeout);
          pending.set(id, {
            page,
            done(answer) {
              clearTimeout(timer);
              done(answer);
            },
          });
          page.send("icicle:rpc", { id, appId, message, readOnly });
        });
        if (answer === undefined) {
          const message = `The App "${appId ?? "host"}" did not answer within ${timeout} ms; it may be stuck in a Step.`;
          return reply(res, 504, rpcError(-32010, "icicle.timeout", message, []));
        }
        if (answer.error !== undefined) {
          return reply(res, 502, rpcError(-32010, "icicle.method_failed", answer.error, []));
        }
        if (answer.response === undefined) return reply(res, 204);
        res.setHeader("Content-Type", "application/json");
        res.end(answer.response);
      });
    },
  };
}

/** The temporary file `writeInside` renames into place. */
const writeTemp = /\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.tmp$/;

/**
 * Sends pages `icicle:files-changed {paths}` for the files added, changed or removed under the
 * Project's asset root, relative to the Project root, gathered until none changes for 50 ms.
 */
function tellFilesChanged(server: ViteDevServer): void {
  const root = server.config.root;
  let changed = new Set<string>();
  let timer: ReturnType<typeof setTimeout> | undefined;
  const flush = () => {
    const manifest = servedManifestOf(root);
    const assets = manifest && normalizePath(relative(root, resolve(root, manifest.assets)));
    const paths = [...changed].filter((p) => assets !== undefined && p.startsWith(`${assets}/`));
    changed = new Set();
    if (paths.length > 0) server.ws.send("icicle:files-changed", { paths });
  };
  const onFile = (file: string) => {
    if (writeTemp.test(file)) return;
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
  const root = server.config.root;
  let url: string | undefined;
  let writes = Promise.resolve();
  const write = () => {
    if (url === undefined) return;
    const record: EndpointFile = { format: "icicle.endpoint@1", url, apps: apps() };
    const bytes = Buffer.from(`${JSON.stringify(record, null, 2)}\n`);
    writes = writes
      .then(() => writeInside(root, endpointFile, bytes))
      .catch((e: Error) =>
        server.config.logger.warn(`Cannot write the Endpoint File: ${e.message}`),
      );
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
    async close() {
      const ours = url;
      url = undefined;
      await writes;
      const file = join(root, endpointFile);
      const now = await readFile(file, "utf8").catch(() => "{}");
      if (ours !== undefined && JSON.parse(now).url === ours) await rm(file, { force: true });
    },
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
): string | undefined {
  if (id.startsWith("\0") || id.includes("?") || !code.includes("import.meta.url")) return;
  const chunkUrl = (module: string) => {
    const ref = ctx.emitFile({ type: "chunk", id: module, preserveSignature: "allow-extension" });
    return `new URL(import.meta.ROLLUP_FILE_URL_${ref}, import.meta.url)`;
  };
  let own: string | undefined;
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

interface RpcReply {
  readonly id: number;
  readonly response?: string;
  readonly error?: string;
}

interface WriteRequest {
  readonly id: number;
  /** Relative to the Project root. */
  readonly path: string;
  readonly base64: string;
}

interface MoveRequest {
  readonly id: number;
  /** Both relative to the Project root. */
  readonly from: string;
  readonly to: string;
}

interface RemoveRequest {
  readonly id: number;
  /** Relative to the Project root. */
  readonly path: string;
}

interface ListRequest {
  readonly id: number;
  /** Relative to the Project root; `""` is the root itself. */
  readonly dir: string;
}

const localNames = new Set(["localhost", "127.0.0.1", "[::1]"]);

/** Rejects other sites' pages and DNS rebinding: both Host and any Origin must name this machine. */
function isLocal(req: IncomingMessage): boolean {
  const local = (url: string) => {
    try {
      const { hostname } = new URL(url);
      return localNames.has(hostname) || hostname.endsWith(".localhost");
    } catch {
      return false;
    }
  };
  const { host, origin } = req.headers;
  return host !== undefined && local(`http://${host}`) && (origin === undefined || local(origin));
}

/** A failed file request's answer: its message, named NotFoundError when the file is missing. */
const failure = (e: unknown) => ({
  error: (e as Error).message,
  ...((e as NodeJS.ErrnoException).code === "ENOENT" && { name: "NotFoundError" }),
});

function reply(res: ServerResponse, status: number, json?: unknown): void {
  res.statusCode = status;
  if (json === undefined) return void res.end();
  res.setHeader("Content-Type", "application/json");
  res.end(JSON.stringify(json));
}

function rpcError(code: number, kind: string, message: string, candidates: string[]): object {
  return { jsonrpc: "2.0", id: null, error: { code, message, data: { kind, candidates } } };
}

async function body(req: IncomingMessage): Promise<string> {
  const chunks: Buffer[] = [];
  for await (const chunk of req) chunks.push(chunk as Buffer);
  return Buffer.concat(chunks).toString("utf8");
}

const within = (root: string, path: string) => {
  const r = relative(root, path);
  return r !== ".." && !r.startsWith(`..${sep}`) && !isAbsolute(r);
};

/** `path` (relative to `root`) resolved, unless it, or a symlink on the way, leads outside `root`. */
async function inside(root: string, path: string): Promise<string> {
  const target = resolve(root, path);
  const outside = new Error(`"${path}" is outside the Project root.`);
  if (target === root || !within(root, target)) throw outside;
  // The nearest part of the path that exists, resolved through symlinks, must still be inside.
  let existing = target;
  while (!(await lstat(existing).catch(() => undefined))) existing = dirname(existing);
  const real = await realpath(existing).catch(() => undefined);
  if (real === undefined || !within(await realpath(root), real)) throw outside;
  return target;
}

/**
 * Moves the file `from` to `to` (both relative to `root`, which neither may leave), creating
 * directories on the way and removing those it leaves empty; fails when `to` exists.
 */
async function moveInside(root: string, from: string, to: string): Promise<void> {
  const [source, target] = [await inside(root, from), await inside(root, to)];
  // shortcut: a file made at `to` between this check and the rename is replaced; link + unlink if that race matters.
  if (await lstat(target).catch(() => undefined)) throw new Error(`"${to}" already exists.`);
  await mkdir(dirname(target), { recursive: true });
  await rename(source, target);
  await pruneEmpty(assetRoot(root), dirname(source));
}

/** Deletes the file `path` (relative to `root`, which it may not leave), then the directories it leaves empty. */
async function removeInside(root: string, path: string): Promise<void> {
  const file = await inside(root, path);
  await rm(file);
  await pruneEmpty(assetRoot(root), dirname(file));
}

/** Removes `dir` and each parent of it that is empty, up to and without `root`; none outside `root`. */
async function pruneEmpty(root: string, dir: string): Promise<void> {
  const top = resolve(root);
  for (let d = dir; d !== top && within(top, d); d = dirname(d)) {
    if (
      !(await rmdir(d).then(
        () => true,
        () => false,
      ))
    )
      return;
  }
}

/** Writes `path` (relative to `root`) unless it, or a symlink on the way, leads outside `root`. */
async function writeInside(root: string, path: string, bytes: Uint8Array): Promise<void> {
  const target = await inside(root, path);
  await mkdir(dirname(target), { recursive: true });
  // Whole or not at all, so writes of one file at once never mix: a temporary file, then renamed.
  const temp = `${target}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, bytes);
    await rename(temp, target);
  } catch (e) {
    await rm(temp, { force: true });
    throw e;
  }
}

/** Every file under `dir` (relative to `root`, which it must not leave), relative to `dir`, sorted. */
async function listInside(root: string, dir: string): Promise<string[]> {
  const target = resolve(root, dir);
  const outside = new Error(`"${dir}" is outside the Project root.`);
  if (target !== root && !within(root, target)) throw outside;
  const real = await realpath(target).catch(() => undefined);
  if (real === undefined) return [];
  const realRoot = await realpath(root);
  if (real !== realRoot && !within(realRoot, real)) throw outside;
  return (await readdir(real, { recursive: true, withFileTypes: true }))
    .filter((e) => e.isFile())
    .map((e) => relative(real, join(e.parentPath, e.name)).split(sep).join("/"))
    .sort();
}

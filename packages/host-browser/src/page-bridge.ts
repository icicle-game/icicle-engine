/** The Page Bridge: the page main thread's side of every App Worker on the page, and their Host. */
import {
  type AppMode,
  type AssetManifest,
  createInspectionClient,
  type ExecutorAddress,
  type HostApp,
  hostMethods,
  IcicleError,
  noProjectManifestHint,
  type ProjectManifest,
  parseAssetManifest,
  parseDocument,
  projectManifestFile,
  projectManifestOf,
  type Scene,
  type Send,
  serveHost,
} from "@icicle-engine/core";
import { located } from "./errors.ts";
import { fetchFile } from "./fetch-asset-source.ts";
import { type FileRequest, toBase64 } from "./files.ts";

export interface MountOptions {
  /** Names the App among the page's Apps; `main` by default. */
  readonly appId?: string;
  /** Opens the Inspection Protocol to page clients and the Relay; off by default. */
  readonly inspect?: boolean;
  /** `play` by default. */
  readonly mode?: AppMode;
  /**
   * The canvas the App presents to; the App Worker takes over drawing to it. When the App is
   * disposed, a blank copy takes its place on the page, and the next App given it draws to that.
   */
  readonly canvas?: HTMLCanvasElement;
  /** Task Pool Workers, when the App picks the Parallel Executor; max(1, cores − 2) by default. */
  readonly workers?: number;
  /** Starts the Driver paused: the App then steps only by `app.step` until `app.resume`. */
  readonly paused?: boolean;
  /**
   * The App's Executor; `auto` by default. An address's module is relative to the page, and the
   * App Worker imports it.
   */
  readonly executor?: Executor;
}

type Executor = "auto" | "single" | "parallel" | ExecutorAddress;

export interface MountedApp {
  readonly appId: string;
  /** Stops the App Worker, even in the middle of a Step. */
  dispose(): void;
}

interface Mounted {
  /** Replaced by each rebuild. */
  worker: Worker;
  canvas: HTMLCanvasElement | undefined;
  readonly inspect: boolean;
  readonly mode: AppMode;
  /** The URL the App Worker imports the Game from. */
  readonly url: string;
  /** The Game as `host.apps` names it. */
  readonly game: string;
  /** The Project's asset root, for an App the Host created. */
  readonly assets: string | undefined;
  readonly workers: number | undefined;
  /** As asked for, an address's module absolute; a rebuild may change it. */
  executor: Executor | undefined;
  /** The kind of the Executor the App runs. */
  kind: string;
  generation: number;
  /** The Instance Id of the App in `worker`. */
  instance: string;
  paused: boolean;
  lastError?: string;
  /** The Windows host.add_window gave the App besides `main`, in order, with their canvases. */
  readonly windows: Map<string, HTMLCanvasElement | undefined>;
  /** The host.add_window calls still under way, by Window id. */
  readonly adding: Map<string, Promise<null>>;
  /** The host.remove_window calls still under way. */
  readonly removing: Set<Promise<null>>;
  /** The host.rebuild_app calls under way, which carry the Windows over. */
  rebuilding: number;
}

const apps = new Map<string, Mounted>();
/** appIds whose App is still starting. */
const starting = new Set<string>();
/** What to do when each Worker stops: fail the calls still waiting on it. */
const onStop = new WeakMap<Worker, Set<() => void>>();
/** Every client that can take notifications, to tell of changes to the Apps. */
const listeners = new Set<(message: string) => void>();
/** Each canvas an App Worker has taken over, and the copy that later took its place on the page. */
const replacedBy = new WeakMap<HTMLCanvasElement, HTMLCanvasElement | undefined>();
let project:
  | {
      readonly root: URL;
      readonly manifest: ProjectManifest;
      readonly options: ProjectOptions;
      /** The Asset Manifest's files by Asset Path, when `icicle bake` baked the Project. */
      readonly baked: AssetManifest["assets"] | undefined;
    }
  | undefined;

/** Vite's HMR channel to the dev server, where the Relay is; absent in production builds. */
const hot = (
  import.meta as ImportMeta & {
    hot?: {
      on(event: string, listener: (data: never) => void): void;
      send(event: string, data: unknown): void;
    };
  }
).hot;
/** The Relay's own client of each App, and of the Host alone under ""; read-only when the Relay is. */
const relayClients = new Map<string, { readonly readOnly: boolean; readonly send: Send }>();

interface RelayRequest {
  readonly id: number;
  /** Absent for the Host alone. */
  readonly appId?: string;
  readonly message: string;
  readonly readOnly?: boolean;
}

/**
 * Tells the Relay which Apps on this page it may route to, with their Instance Ids, and whether the
 * page is a Project's Host.
 */
function announce(): void {
  const open = [...apps]
    .filter(([, app]) => app.inspect)
    .map(([appId, { instance }]) => ({ appId, instance }));
  hot?.send("icicle:apps", { apps: open, host: project !== undefined });
}

hot?.on("vite:ws:connect", announce);
/** Answers one Relay request; it may wait on the App, which may wait on the dev server. */
async function answerRelay({ id, appId, message, readOnly = false }: RelayRequest): Promise<void> {
  try {
    let client = relayClients.get(appId ?? "");
    if (client?.readOnly !== readOnly) {
      client = { readOnly, send: connect(appId, { readOnly }) };
      relayClients.set(appId ?? "", client);
    }
    hot?.send("icicle:rpc", { id, response: await client.send(message) });
  } catch (e) {
    hot?.send("icicle:rpc", { id, error: (e as Error).message });
  }
}
// Not awaited: Vite runs HMR listeners one at a time, and the App's answer may need a later event.
hot?.on("icicle:rpc", (request: RelayRequest) => void answerRelay(request));

let rebuildTimer: ReturnType<typeof setTimeout> | undefined;
// The dev server saw the Project's Game code change: rebuild its Edit Apps once the edits settle.
hot?.on("icicle:game-changed", () => {
  clearTimeout(rebuildTimer);
  rebuildTimer = setTimeout(() => {
    for (const [appId, app] of apps) {
      if (app.mode === "edit" && app.game === project?.manifest.game) {
        rebuild(appId).catch(() => {});
      }
    }
  }, 200);
});

// The dev server saw files under the Project's asset root change: every App Worker hears of them.
hot?.on("icicle:files-changed", ({ paths }: { paths: string[] }) => {
  for (const app of apps.values()) app.worker.postMessage({ filesChanged: paths });
});

interface ServerReply {
  readonly id: number;
  readonly error?: string;
  /** "NotFoundError" when the file is missing. */
  readonly name?: string;
  readonly paths?: readonly string[];
}
const asks = new Map<number, (reply: ServerReply) => void>();
let nextAsk = 0;
for (const event of ["icicle:write", "icicle:list", "icicle:move", "icicle:remove"]) {
  hot?.on(event, (reply: ServerReply) => {
    asks.get(reply.id)?.(reply);
    asks.delete(reply.id);
  });
}

/** Asks the dev server to do one thing with the Project's files. */
function askServer(event: string, data: object): Promise<ServerReply> {
  if (!hot) {
    return Promise.reject(
      new Error("Only a page on the dev server can reach the Project's files."),
    );
  }
  const id = ++nextAsk;
  return new Promise((resolve, reject) => {
    asks.set(id, (reply) =>
      reply.error === undefined
        ? resolve(reply)
        : reject(Object.assign(new Error(reply.error), reply.name && { name: reply.name })),
    );
    hot.send(event, { id, ...data });
  });
}

/** Writes `data` to `path`, relative to the Project root, through the dev server's Relay. */
export async function writeProjectFile(path: string, data: Uint8Array | string): Promise<void> {
  const bytes = typeof data === "string" ? new TextEncoder().encode(data) : data;
  await askServer("icicle:write", { path, base64: toBase64(bytes) });
}

/** Does what an App Worker asks of the Project's files, and answers it. */
async function serveFiles(worker: Worker, request: FileRequest & { id: number }): Promise<void> {
  const { id, op, path } = request;
  try {
    const reply =
      op === "list"
        ? await askServer("icicle:list", { dir: path })
        : op === "move"
          ? await askServer("icicle:move", { from: path, to: request.to })
          : op === "remove"
            ? await askServer("icicle:remove", { path })
            : await askServer("icicle:write", { path, base64: request.base64 });
    worker.postMessage({ fileReply: { id, paths: reply.paths } });
  } catch (e) {
    const { message, name } = e as Error;
    worker.postMessage({ fileReply: { id, error: message, name } });
  }
}

export interface ProjectOptions {
  /** The URL the dev server serves the Project root at; the page's origin by default. */
  readonly root?: string | URL;
  /**
   * The canvas each App that `host.create_app` creates presents to as its `main` Window, and that
   * `host.add_window` gives it as another; none by default.
   */
  readonly canvas?: (appId: string, window: string) => HTMLCanvasElement | undefined;
}

/**
 * Opens the Project the dev server serves: reads its Project Manifest, and makes this page its
 * Host, where `host.create_app` builds Apps from its Game module and a change to the Game's code
 * rebuilds its Edit Apps. A Project with `baked/manifest.json`, as `icicle bake` writes it, loads
 * its Assets from `baked/` instead of its asset root.
 */
export async function openProject(options: ProjectOptions = {}): Promise<ProjectManifest> {
  const root = new URL(options.root ?? "/", location.href);
  const url = new URL(projectManifestFile, root);
  const response = await fetch(url);
  if (!response.ok) {
    throw new IcicleError("icicle.invalid_input", `No Project Manifest at ${url}.`, {
      hint: `Serve a Project directory, one with ${projectManifestFile}, from the dev server. ${noProjectManifestHint}`,
    });
  }
  const manifest = projectManifestOf(await response.text());
  const bakedUrl = new URL("baked/manifest.json", root);
  const bytes = await fetchFile(bakedUrl, "baked/manifest.json").catch((e: Error) => {
    if (e.name === "NotFoundError") return undefined;
    throw e;
  });
  let baked: AssetManifest["assets"] | undefined;
  try {
    baked = bytes && parseAssetManifest(new TextDecoder().decode(bytes));
  } catch (e) {
    throw new IcicleError(
      "icicle.invalid_input",
      `Cannot read the Asset Manifest at ${bakedUrl}: ${(e as Error).message}`,
      { hint: "Run icicle bake again to write it anew." },
    );
  }
  project = { root, manifest, options, baked };
  announce();
  return manifest;
}

/**
 * `canvas`, or when an App Worker has taken it over, a copy that replaces it on the page: a canvas
 * transfers to a Worker only once.
 */
function untaken(canvas: HTMLCanvasElement): HTMLCanvasElement {
  let current = canvas;
  for (let next = replacedBy.get(current); next; next = replacedBy.get(current)) current = next;
  if (!replacedBy.has(current)) return current;
  const copy = current.cloneNode() as HTMLCanvasElement;
  current.replaceWith(copy);
  replacedBy.set(current, copy);
  return copy;
}

/**
 * Starts an App Worker and resolves once its App has started, with its Executor's kind; if it
 * fails, stops the Worker and rejects.
 */
async function startWorker(
  url: string,
  options: {
    inspect: boolean;
    mode: AppMode;
    paused: boolean;
    assets?: string;
    workers?: number;
    executor?: Executor;
    canvas?: HTMLCanvasElement;
  },
): Promise<{ worker: Worker; kind: string; instance: string }> {
  const worker = new Worker(new URL("./app-worker.ts", import.meta.url), { type: "module" });
  worker.addEventListener("message", ({ data }) => {
    if (data.fileRequest) void serveFiles(worker, data.fileRequest);
  });
  const root = String(project?.root ?? new URL("/", location.href));
  type Reply = { error?: string; badExecutor?: string; executor?: string; instance?: string };
  const reply = await new Promise<Reply>((resolve) => {
    worker.onmessage = ({ data }) => data.fileRequest || resolve(data);
    worker.onerror = (e) => resolve({ error: located(e, "the App Worker failed to load") });
    const { canvas, ...start } = options;
    const offscreen = canvas?.transferControlToOffscreen();
    if (canvas) replacedBy.set(canvas, undefined);
    worker.postMessage(
      { game: url, root, ...start, ...(project?.baked && { baked: true }), canvas: offscreen },
      offscreen ? [offscreen] : [],
    );
  });
  if (reply.error !== undefined || reply.badExecutor !== undefined) {
    worker.terminate();
    throw new Error(reply.badExecutor ?? `The Game ${url} failed to start: ${reply.error}`);
  }
  return { worker, kind: reply.executor as string, instance: reply.instance as string };
}

function stopWorker(worker: Worker): void {
  worker.terminate();
  for (const fail of onStop.get(worker) ?? []) fail();
}

/** What to do when `worker` stops. */
function stops(worker: Worker): Set<() => void> {
  let set = onStop.get(worker);
  if (!set) {
    set = new Set();
    onStop.set(worker, set);
  }
  return set;
}

/** Posts `message` to the App Worker and resolves once it answers; rejects if it stops first. */
function tell(worker: Worker, message: object, transfer: Transferable[] = []): Promise<void> {
  const { port1, port2 } = new MessageChannel();
  return new Promise((resolve, reject) => {
    const stopped = () =>
      reject(new IcicleError("icicle.bad_state", "The App stopped before it answered."));
    stops(worker).add(stopped);
    port1.onmessage = () => {
      stops(worker).delete(stopped);
      port1.close();
      resolve();
    };
    worker.postMessage(message, [...transfer, port2]);
  });
}

/** A new port to the App in `worker`; calls still waiting when the Worker stops fail. */
function openPort(worker: Worker, readOnly: boolean, notify?: (message: string) => void): Send {
  const { port1, port2 } = new MessageChannel();
  worker.postMessage({ readOnly, push: notify !== undefined }, [port2]);
  const pending = new Map<number, { resolve(response?: string): void; reject(e: Error): void }>();
  let next = 0;
  port1.onmessage = ({
    data,
  }: MessageEvent<{ seq: number; response?: string } | { notification: string }>) => {
    if ("notification" in data) return notify?.(data.notification);
    pending.get(data.seq)?.resolve(data.response);
    pending.delete(data.seq);
  };
  stops(worker).add(() => {
    // This port's subscription ids can be reused by the new Worker.
    port1.onmessage = null;
    port1.close();
    const gone = new IcicleError("icicle.bad_state", "The App stopped before it answered.");
    for (const p of pending.values()) p.reject(gone);
    pending.clear();
  });
  return (message) =>
    new Promise((resolve, reject) => {
      const seq = ++next;
      pending.set(seq, { resolve, reject });
      port1.postMessage({ seq, message });
    });
}

/** The Page Bridge's own client of the App in `worker`. */
const clientOf = (worker: Worker) => createInspectionClient(openPort(worker, false));

const unknownApp = (appId: string) =>
  new IcicleError("icicle.unknown_name", `No App with appId "${appId}" is mounted.`, {
    candidates: [...apps.keys()],
  });

function hostApp(appId: string, app: Mounted): HostApp {
  const { mode, game, kind: executor, generation, instance, paused, lastError } = app;
  const status = paused ? "paused" : "running";
  const listed = { appId, mode, game, executor, generation, instance, status } as const;
  return { ...listed, ...(lastError !== undefined && { lastError }) };
}

const listApps = (): HostApp[] => [...apps].map(([appId, app]) => hostApp(appId, app));

/** Tells the Relay and every listening client that the Apps changed. */
function changed(): void {
  announce();
  const message = JSON.stringify({
    jsonrpc: "2.0",
    method: "host.apps_changed",
    params: { apps: listApps() },
  });
  for (const notify of listeners) notify(message);
}

/** Follows the App Worker's pause and resume, and the errors it reports. */
function watch(app: Mounted): void {
  const { worker } = app;
  worker.onmessage = ({ data }: MessageEvent<{ paused?: boolean; lastError?: string }>) => {
    if (app.worker !== worker || !("paused" in data || "lastError" in data)) return;
    if (data.paused !== undefined) app.paused = data.paused;
    if (data.lastError !== undefined) app.lastError = data.lastError;
    changed();
  };
}

async function mountAs(
  url: string,
  game: string,
  {
    appId = "main",
    inspect = false,
    mode = "play",
    canvas: given,
    paused = false,
    workers,
    executor,
  }: MountOptions,
  {
    scene,
    assets,
    createCanvas,
  }: { scene?: unknown; assets?: string; createCanvas?: () => HTMLCanvasElement | undefined } = {},
): Promise<MountedApp> {
  if (apps.has(appId) || starting.has(appId)) {
    throw new IcicleError("icicle.bad_state", `An App with appId "${appId}" is already mounted.`, {
      hint: "Dispose it first.",
    });
  }
  starting.add(appId);
  let canvas: HTMLCanvasElement | undefined;
  let worker: Worker;
  let kind: string;
  let instance: string;
  try {
    const target = given ?? createCanvas?.();
    canvas = target && untaken(target);
    ({ worker, kind, instance } = await startWorker(url, {
      inspect,
      mode,
      paused,
      ...(assets !== undefined && { assets }),
      ...(workers !== undefined && { workers }),
      ...(executor !== undefined && { executor }),
      ...(canvas && { canvas }),
    }));
    if (scene !== undefined) {
      const loading = clientOf(worker).call("scene.load", {
        scene: scene as Scene,
        mode: "replace",
      });
      await loading.catch((e) => {
        stopWorker(worker);
        throw e;
      });
    }
  } finally {
    starting.delete(appId);
  }
  const app: Mounted = {
    worker,
    canvas,
    inspect,
    mode,
    url,
    game,
    assets,
    workers,
    executor,
    kind,
    generation: 0,
    instance,
    paused,
    windows: new Map(),
    adding: new Map(),
    removing: new Set(),
    rebuilding: 0,
  };
  apps.set(appId, app);
  watch(app);
  changed();
  return { appId, dispose: () => dispose(appId, app) };
}

/**
 * Starts the Game (a module whose default export is its Plugin) in a new App Worker and steps it
 * every animation frame; resolves once the App has started.
 */
export function mount(game: string | URL, options: MountOptions = {}): Promise<MountedApp> {
  const { executor } = options;
  return mountAs(new URL(game, location.href).href, String(game), {
    ...options,
    ...(executor !== undefined && { executor: absolute(executor, location.href) }),
  });
}

/** `executor`, an address's module resolved against `base`, so any thread imports the same one. */
function absolute(executor: Executor, base: string | URL): Executor {
  if (typeof executor !== "object") return executor;
  return { module: new URL(executor.module, base).href, export: executor.export };
}

function dispose(appId: string, app: Mounted): void {
  if (apps.get(appId) !== app) return;
  apps.delete(appId);
  stopWorker(app.worker);
  for (const canvas of [app.canvas, ...app.windows.values()]) if (canvas) untaken(canvas);
  changed();
}

/** The App mounted as `appId`, when it can take or give up a Window now. */
function windowed(appId: string): Mounted {
  const app = apps.get(appId);
  if (!app) throw unknownApp(appId);
  if (!app.inspect) {
    throw new IcicleError("icicle.bad_state", `The App "${appId}" was mounted without inspect.`, {
      hint: "Mount it with { inspect: true } to open the Inspection Protocol.",
    });
  }
  if (app.rebuilding) {
    throw new IcicleError("icicle.bad_state", `The App "${appId}" is rebuilding.`, {
      hint: "Try again once host.rebuild_app has finished.",
    });
  }
  return app;
}

/**
 * Hands `canvas`, when there is one, to the App in `worker` as Window `window`'s presentation
 * target, then adds the Window; if adding fails, the App drops the canvas again.
 */
async function addTo(worker: Worker, window: string, canvas?: HTMLCanvasElement): Promise<void> {
  const size = canvas && { width: canvas.width, height: canvas.height };
  if (canvas) {
    const offscreen = canvas.transferControlToOffscreen();
    replacedBy.set(canvas, undefined);
    await tell(worker, { addWindow: window, canvas: offscreen }, [offscreen]);
  }
  try {
    await clientOf(worker).call("render.add_window", { window, ...size });
  } catch (e) {
    if (canvas) await tell(worker, { removeWindow: window });
    throw e;
  }
}

function addWindow(appId: string, window: string): Promise<null> {
  const app = windowed(appId);
  if (window === "main" || app.windows.has(window)) return Promise.resolve(null);
  const pending = app.adding.get(window);
  if (pending !== undefined) return pending;
  const adding = (async () => {
    const given = project?.options.canvas?.(appId, window);
    const canvas = given && untaken(given);
    try {
      await addTo(app.worker, window, canvas);
    } catch (e) {
      // The page made it for this Window alone.
      canvas?.remove();
      throw e;
    }
    app.windows.set(window, canvas);
    return null;
  })().finally(() => app.adding.delete(window));
  app.adding.set(window, adding);
  return adding;
}

function removeWindow(appId: string, window: string): Promise<null> {
  const app = windowed(appId);
  const removing = (async () => {
    await app.adding.get(window)?.catch(() => {});
    await clientOf(app.worker).call("render.remove_window", { window });
    const canvas = app.windows.get(window);
    app.windows.delete(window);
    if (canvas) {
      await tell(app.worker, { removeWindow: window });
      untaken(canvas);
    }
    return null;
  })();
  app.removing.add(removing);
  return removing.finally(() => app.removing.delete(removing));
}

/**
 * Builds the App anew from its Game module, on `executor` or else the one it was built on, and
 * carries its World over as a Scene.
 */
async function rebuild(appId: string, executor?: Executor): Promise<HostApp> {
  const app = apps.get(appId);
  if (!app) throw unknownApp(appId);
  if (!app.inspect) {
    throw new IcicleError("icicle.bad_state", `The App "${appId}" was mounted without inspect.`, {
      hint: "Only an App with the Inspection Protocol can carry its World over.",
    });
  }
  app.rebuilding++;
  try {
    return await rebuildWindowed(appId, app, executor);
  } finally {
    app.rebuilding--;
  }
}

async function rebuildWindowed(
  appId: string,
  app: Mounted,
  executor: Executor | undefined,
): Promise<HostApp> {
  await Promise.allSettled([...app.adding.values(), ...app.removing]);
  const old = app.worker;
  const isCurrent = () => apps.get(appId) === app && app.worker === old;
  // The old App Worker owns the canvases, so the new one draws to copies that replace them.
  const copy = (c: HTMLCanvasElement | undefined) =>
    c?.cloneNode() as HTMLCanvasElement | undefined;
  const canvas = copy(app.canvas);
  const windows = [...app.windows].map(([id, c]) => [id, c, copy(c)] as const);
  try {
    const { scene } = await clientOf(old).call("scene.save");
    if (!isCurrent()) throw new Error("it changed meanwhile");
    const { mode, paused, assets, workers } = app;
    const asked =
      executor === undefined ? app.executor : absolute(executor, project?.root ?? location.href);
    const { worker, kind, instance } = await startWorker(app.url, {
      inspect: true,
      mode,
      paused,
      ...(assets !== undefined && { assets }),
      ...(workers !== undefined && { workers }),
      ...(asked !== undefined && { executor: asked }),
      ...(canvas && { canvas }),
    });
    try {
      for (const [id, , copied] of windows) await addTo(worker, id, copied);
      await clientOf(worker).call("scene.load", { scene, mode: "replace" });
      if (!isCurrent()) throw new Error("it changed meanwhile");
    } catch (e) {
      stopWorker(worker);
      throw e;
    }
    app.worker = worker;
    app.executor = asked;
    app.kind = kind;
    app.generation++;
    app.instance = instance;
    delete app.lastError;
    watch(app);
    stopWorker(old);
    const swap = (from: HTMLCanvasElement | undefined, to: HTMLCanvasElement | undefined) => {
      if (!(from && to)) return;
      from.replaceWith(to);
      replacedBy.set(from, to);
    };
    swap(app.canvas, canvas);
    app.canvas = canvas;
    for (const [id, from, to] of windows) {
      swap(from, to);
      app.windows.set(id, to);
    }
  } catch (e) {
    const reason = e instanceof Error ? e.message : String(e);
    if (!isCurrent()) {
      throw new IcicleError("icicle.method_failed", `The App "${appId}" changed during rebuild.`);
    }
    app.lastError = reason;
    changed();
    throw new IcicleError(
      "icicle.method_failed",
      `Rebuilding "${appId}" failed, so it keeps running its earlier build: ${reason}`,
    );
  }
  changed();
  return hostApp(appId, app);
}

const noProject = () =>
  new IcicleError("icicle.bad_state", "This page has no Project open.", {
    hint: "Call openProject on the page first.",
  });

/** The file of a baked Project holding the file at `path`, both relative to the root. */
function bakedFile(path: string): string {
  if (!project?.baked) return path;
  const assets = new URL(`${project.manifest.assets}/`, project.root).href;
  const url = new URL(path, project.root).href;
  const asset = url.startsWith(assets) ? decodeURIComponent(url.slice(assets.length)) : "";
  return Object.hasOwn(project.baked, asset) ? `baked/${project.baked[asset]}` : path;
}

async function readScene(path: string, root: URL): Promise<unknown> {
  const response = await fetch(new URL(bakedFile(path), root));
  const fail = (why: string) =>
    new IcicleError("icicle.invalid_params", `Cannot read the Scene "${path}"${why}.`, {
      path: "scene",
    });
  if (!response.ok) throw fail("");
  const text = await response.text();
  try {
    return parseDocument(text);
  } catch (e) {
    throw fail(`: ${(e as Error).message}`);
  }
}

const methods = hostMethods({
  apps: listApps,
  project: () => {
    if (!project) throw noProject();
    return project.manifest;
  },
  async createApp({ appId, mode, scene, paused = false, executor }) {
    if (!project) throw noProject();
    const { root, manifest, options } = project;
    const loaded = scene === undefined ? undefined : await readScene(scene, root);
    const url = String(new URL(manifest.game, root));
    await mountAs(
      url,
      manifest.game,
      {
        appId,
        inspect: true,
        mode,
        paused,
        ...(executor !== undefined && { executor: absolute(executor, root) }),
      },
      {
        scene: loaded,
        assets: manifest.assets,
        createCanvas: () => options.canvas?.(appId, "main"),
      },
    );
    return hostApp(appId, apps.get(appId) as Mounted);
  },
  disposeApp({ appId }) {
    const app = apps.get(appId);
    if (!app) throw unknownApp(appId);
    dispose(appId, app);
    return null;
  },
  rebuildApp: ({ appId, executor }) => rebuild(appId, executor),
  addWindow: ({ appId, window }) => addWindow(appId, window),
  removeWindow: ({ appId, window }) => removeWindow(appId, window),
});

export interface ConnectOptions {
  /** Refuses `write` and `control` methods with `icicle.forbidden`. */
  readonly readOnly?: boolean;
  /**
   * Receives JSON-RPC notifications: the App's, and the Host's `host.apps_changed`; without it,
   * the client cannot `rpc.subscribe`.
   */
  readonly notify?: ((message: string) => void) | undefined;
}

/**
 * A new client, on a port of its own, of the App mounted as `appId`, or of the Host alone without
 * one. Either way it can call the Host Methods; an App's client follows it through rebuilds.
 */
export function connect(appId?: string, { readOnly = false, notify }: ConnectOptions = {}): Send {
  let send: Send | undefined;
  if (appId !== undefined) {
    const app = apps.get(appId);
    if (!app) throw unknownApp(appId);
    if (!app.inspect) {
      throw new IcicleError("icicle.forbidden", `The App "${appId}" was mounted without inspect.`, {
        hint: "Mount it with { inspect: true } to open the Inspection Protocol.",
      });
    }
    let worker: Worker | undefined;
    let port: Send | undefined;
    send = (message) => {
      const current = apps.get(appId);
      if (!current) return Promise.reject(unknownApp(appId));
      if (current.worker !== worker || !port) {
        worker = current.worker;
        port = openPort(worker, readOnly, notify);
      }
      return port(message);
    };
  }
  if (notify) listeners.add(notify);
  return serveHost(methods, send, { readOnly });
}

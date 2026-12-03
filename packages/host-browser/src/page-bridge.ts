/** The Page Bridge: the page main thread's side of every App Worker on the page, and their Host. */
import {
  type AppMode,
  appsChanged,
  createInspectionClient,
  type HostApp,
  hostMethods,
  IcicleError,
  type OpenedProject,
  type Optional,
  openProject as openProjectFiles,
  type ProjectInfo,
  projectDirs,
  readScene,
  type Scene,
  type Send,
  serveHost,
  unknownName,
} from "@icicle-engine/core";
import { attachAudioBridge } from "./audio-bridge.ts";
import { located } from "./errors.ts";
import { fetchFile } from "./fetch-file.ts";
import { toBase64 } from "./files.ts";
import { attachCanvasInput, type InputBridgeCanvas, serveClipboard } from "./input-bridge.ts";
import { serveStorage } from "./storage-bridge.ts";
import type {
  Executor,
  FileReply,
  FileRequest,
  PageToPort,
  PageToWorker,
  PortToPage,
  ProjectDirs,
  WorkerToPage,
} from "./worker-protocol.ts";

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

export interface MountedApp {
  readonly appId: string;
  /** Stops the App Worker, even in the middle of a Step. */
  dispose(): void;
}

export interface ProjectOptions {
  /** The URL the dev server serves the Project root at; the page's origin by default. */
  readonly root?: string | URL;
  /**
   * The canvas each App that `host.create_app` creates presents to as its `main` Window, and that
   * `host.add_window` gives it as another; none by default.
   */
  readonly canvas?: (appId: string, window: string) => Optional<HTMLCanvasElement>;
}

export interface ConnectOptions {
  /** Refuses `write` and `control` methods with `icicle.forbidden`. */
  readonly readOnly?: boolean;
  /**
   * Receives JSON-RPC notifications: the App's, and the Host's `host.apps_changed`; without it,
   * the client cannot `rpc.subscribe`.
   */
  readonly notify?: Optional<(message: string) => void>;
  /** Ends the client: `notify` hears no more, its subscriptions are read no more, and later calls fail with `icicle.disconnected`. */
  readonly signal?: Optional<AbortSignal>;
}

export interface BridgePort {
  postMessage(message: unknown): void;
  addEventListener(type: "message", listener: (event: MessageEvent) => void): void;
  removeEventListener(type: "message", listener: (event: MessageEvent) => void): void;
  start?(): void;
  close(): void;
}

export interface BridgeChannel {
  readonly port1: BridgePort;
  readonly port2: BridgePort;
}

export interface BridgeWorker {
  postMessage(message: PageToWorker, transfer?: unknown[]): void;
  addEventListener(type: "message", listener: (event: MessageEvent<WorkerToPage>) => void): void;
  addEventListener(type: "error", listener: (event: ErrorEvent) => void): void;
  removeEventListener(type: "message", listener: (event: MessageEvent<WorkerToPage>) => void): void;
  removeEventListener(type: "error", listener: (event: ErrorEvent) => void): void;
  terminate(): void;
}

/** Vite's HMR channel to the dev server, where the Relay is; absent in production builds. */
export interface PageBridgeHot {
  on(event: string, listener: (data: never) => void): void;
  send(event: string, data: unknown): void;
}

export interface PageBridgeEnv {
  readonly spawnWorker: () => BridgeWorker;
  readonly createChannel: () => BridgeChannel;
  readonly fetch: typeof globalThis.fetch;
  readonly baseUrl: string | URL;
  readonly hot?: Optional<PageBridgeHot>;
  /** Whether the dev server behind `hot` has the Relay, which a Vite server without the icicle plugin lacks. */
  readonly relay?: Optional<boolean>;
  /** The system clipboard; a page that is not a secure context has none. */
  readonly clipboard?: Optional<Pick<Clipboard, "readText" | "writeText">>;
  readonly setTimeout?: Optional<(fn: () => void, ms: number) => unknown>;
  readonly clearTimeout?: Optional<(handle: unknown) => void>;
}

export interface PageBridge {
  openProject(options?: ProjectOptions): Promise<ProjectInfo>;
  mount(game: string | URL, options?: MountOptions): Promise<MountedApp>;
  connect(appId?: string, options?: ConnectOptions): Send;
  writeProjectFile(path: string, data: Uint8Array | string): Promise<void>;
}

interface Mounted {
  /** Replaced by each rebuild. */
  worker: BridgeWorker;
  canvas: Optional<HTMLCanvasElement>;
  readonly inspect: boolean;
  readonly mode: AppMode;
  /** The URL the App Worker imports the Game from. */
  url: string;
  /** The Game as `host.apps` names it. */
  game: string;
  /** The Project's directories, for an App the Host created. */
  readonly dirs: Optional<ProjectDirs>;
  readonly workers: Optional<number>;
  /** As asked for, an address's module absolute; a rebuild may change it. */
  executor: Optional<Executor>;
  /** The kind of the Executor the App runs. */
  kind: string;
  generation: number;
  /** The Instance Id of the App in `worker`. */
  instance: string;
  paused: boolean;
  lastError?: string;
  /** The Windows host.add_window gave the App besides `main`, in order, with their canvases. */
  readonly windows: Map<string, Optional<HTMLCanvasElement>>;
  /** The host.add_window calls still under way, by Window id. */
  readonly adding: Map<string, Promise<null>>;
  /** The host.remove_window calls still under way. */
  readonly removing: Set<Promise<null>>;
  /** The host.rebuild_app calls under way, which carry the Windows over. */
  rebuilding: number;
}

interface RelayRequest {
  readonly id: number;
  /** Absent for the Host alone. */
  readonly appId?: string;
  readonly message: string;
  readonly readOnly?: boolean;
}

/** `executor`, an address's module resolved against `base`, so any thread imports the same one. */
function absolute(executor: Executor, base: string | URL): Executor {
  if (typeof executor !== "object") return executor;
  return { module: new URL(executor.module, base).href, export: executor.export };
}

/** Creates an isolated Page Bridge bound to `env`. */
export function createPageBridge(env: PageBridgeEnv): PageBridge {
  const { hot } = env;
  const schedule =
    env.setTimeout ?? ((fn: () => void, ms: number) => globalThis.setTimeout(fn, ms));
  const cancel =
    env.clearTimeout ??
    (env.setTimeout
      ? undefined
      : (handle: unknown) => globalThis.clearTimeout(handle as ReturnType<typeof setTimeout>));

  const apps = new Map<string, Mounted>();
  /** appIds whose App is still starting. */
  const starting = new Set<string>();
  /** What to do when each Worker stops: fail the calls still waiting on it. */
  const onStop = new WeakMap<BridgeWorker, Set<() => void>>();
  /** Every client that can take notifications, to tell of changes to the Apps. */
  const listeners = new Set<(message: string) => void>();
  /** Each canvas an App Worker has taken over, and the copy that later took its place on the page. */
  const replacedBy = new WeakMap<HTMLCanvasElement, Optional<HTMLCanvasElement>>();
  let project: Optional<{
    opened: OpenedProject;
    readonly options: ProjectOptions;
    /** The text of the Project's file at a path from its root. */
    readonly read: (path: string) => Promise<string>;
    /** Opens it anew, as its Game may have moved. */
    readonly open: () => Promise<OpenedProject>;
  }>;
  /** The Relay's own client of each App, and of the Host alone under ""; read-only when the Relay is. */
  const relayClients = new Map<string, { readonly readOnly: boolean; readonly send: Send }>();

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
  async function answerRelay({
    id,
    appId,
    message,
    readOnly = false,
  }: RelayRequest): Promise<void> {
    try {
      const key = appId ?? "";
      let client = relayClients.get(key);
      if (client?.readOnly !== readOnly) {
        client = { readOnly, send: connect(appId, { readOnly }) };
        relayClients.set(key, client);
      }
      hot?.send("icicle:rpc", { id, response: await client.send(message) });
    } catch (e) {
      hot?.send("icicle:rpc", { id, error: (e as Error).message });
    }
  }
  // Not awaited: Vite runs HMR listeners one at a time, and the App's answer may need a later event.
  hot?.on("icicle:rpc", (request: RelayRequest) => void answerRelay(request));

  let rebuildTimer: Optional<unknown>;
  let gameChangedSeq = 0;
  // The dev server saw the Project's Game code change: rebuild its Edit Apps once the edits settle.
  hot?.on("icicle:game-changed", () => {
    const seq = ++gameChangedSeq;
    if (rebuildTimer !== undefined) cancel?.(rebuildTimer);
    rebuildTimer = schedule(() => {
      if (seq !== gameChangedSeq) return;
      for (const [appId, app] of apps) {
        if (app.mode === "edit" && app.dirs !== undefined) {
          rebuild(appId).catch(() => {});
        }
      }
    }, 200);
  });

  // The dev server saw files in the Project's directories change: every App Worker hears of them.
  hot?.on("icicle:files-changed", ({ paths }: { paths: string[] }) => {
    for (const app of apps.values()) {
      app.worker.postMessage({ kind: "files-changed", paths });
    }
  });

  const asks = new Map<number, (reply: FileReply) => void>();
  let nextAsk = 0;
  hot?.on("icicle:file", (reply: FileReply) => {
    asks.get(reply.id)?.(reply);
    asks.delete(reply.id);
  });

  /** Asks the dev server to do one thing with the Project's files. */
  function askServer(request: FileRequest): Promise<FileReply> {
    // Without a Relay no file can be given an id, and none is known.
    if (request.op === "ids" && !(hot && env.relay)) {
      return Promise.resolve({ id: 0, ids: [], readOnly: true });
    }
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
      hot.send("icicle:file", { id, ...request });
    });
  }

  /** Writes `data` to `path`, relative to the Project root, through the dev server's Relay. */
  async function writeProjectFile(path: string, data: Uint8Array | string): Promise<void> {
    const bytes = typeof data === "string" ? new TextEncoder().encode(data) : data;
    await askServer({ op: "write", path, base64: toBase64(bytes) });
  }

  /** Does what an App Worker asks of the Project's files, and answers it. */
  async function serveFiles(worker: BridgeWorker, id: number, request: FileRequest): Promise<void> {
    try {
      const reply = await askServer(request);
      worker.postMessage({
        kind: "file-reply",
        id,
        ...(reply.paths !== undefined && { paths: reply.paths }),
        ...(reply.ids !== undefined && { ids: reply.ids }),
        ...(reply.readOnly && { readOnly: true }),
      });
    } catch (e) {
      const { message, name } = e as Error;
      worker.postMessage({ kind: "file-reply", id, error: message, name });
    }
  }

  /**
   * Opens the Project the dev server serves: reads its Project Manifest, and makes this page its
   * Host, where `host.create_app` builds Apps from its Game module and a change to the Game's code
   * rebuilds its Edit Apps. A Project with `baked/manifest.json`, as `icicle bake` writes it, loads
   * its Assets from `baked/` instead of its directories.
   */
  async function openProject(options: ProjectOptions = {}): Promise<ProjectInfo> {
    const root = new URL(options.root ?? "/", env.baseUrl);
    const read = async (path: string) =>
      new TextDecoder().decode(await fetchFile(new URL(path, root), path, undefined, env.fetch));
    const ids = async (_dirs: readonly string[], authored: readonly string[]) =>
      (await askServer({ op: "ids", authored })).ids ?? [];
    const open = () => openProjectFiles(root.href, read, { ids });
    project = { opened: await open(), options, read, open };
    announce();
    return project.opened.info();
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

  /** What to do when `worker` stops. */
  function stops(worker: BridgeWorker): Set<() => void> {
    let set = onStop.get(worker);
    if (!set) {
      set = new Set();
      onStop.set(worker, set);
    }
    return set;
  }

  const inputHandles = new WeakMap<BridgeWorker, Map<string, () => void>>();

  function bindCanvasInput(
    worker: BridgeWorker,
    window: string,
    canvas: Optional<HTMLCanvasElement>,
  ): void {
    if (!canvas) return;
    const bridgeCanvas = canvas as unknown as InputBridgeCanvas;
    if (typeof bridgeCanvas.addEventListener !== "function") return;
    let map = inputHandles.get(worker);
    if (!map) {
      map = new Map();
      inputHandles.set(worker, map);
    }
    map.get(window)?.();
    const handle = attachCanvasInput(worker, window, bridgeCanvas);
    const cleanup = () => {
      handle.dispose();
      map?.delete(window);
    };
    map.set(window, cleanup);
    stops(worker).add(cleanup);
  }

  function unbindCanvasInput(worker: BridgeWorker, window: string): void {
    const cleanup = inputHandles.get(worker)?.get(window);
    if (!cleanup) return;
    stops(worker).delete(cleanup);
    cleanup();
  }

  function stopWorker(worker: BridgeWorker): void {
    worker.terminate();
    for (const fail of onStop.get(worker) ?? []) fail();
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
      dirs?: ProjectDirs;
      workers?: number;
      executor?: Executor;
      canvas?: HTMLCanvasElement;
    },
  ): Promise<{ worker: BridgeWorker; kind: string; instance: string }> {
    const worker = env.spawnWorker();
    const onFileRequest = ({ data }: MessageEvent<WorkerToPage>) => {
      if (data.kind === "file-request") void serveFiles(worker, data.id, data.request);
    };
    worker.addEventListener("message", onFileRequest);
    stops(worker).add(() => worker.removeEventListener("message", onFileRequest));
    stops(worker).add(serveClipboard(worker, env.clipboard));
    stops(worker).add(attachAudioBridge(worker));
    stops(worker).add(serveStorage(worker));
    const root = project?.opened.root ?? new URL("/", env.baseUrl).href;
    type StartReply = Extract<WorkerToPage, { kind: "started" | "start-failed" }>;
    const reply = await new Promise<StartReply>((resolve) => {
      const done = (result: StartReply) => {
        worker.removeEventListener("message", onStart);
        worker.removeEventListener("error", onError);
        resolve(result);
      };
      const onStart = ({ data }: MessageEvent<WorkerToPage>) => {
        if (data.kind === "started" || data.kind === "start-failed") done(data);
      };
      const onError = (e: ErrorEvent) =>
        done({ kind: "start-failed", error: located(e, "the App Worker failed to load") });
      worker.addEventListener("message", onStart);
      worker.addEventListener("error", onError);
      const { canvas, ...start } = options;
      const offscreen = canvas?.transferControlToOffscreen();
      if (canvas) replacedBy.set(canvas, undefined);
      worker.postMessage(
        {
          kind: "start",
          game: url,
          root,
          ...start,
          ...(project?.opened.baked && { baked: true }),
          // Files get ids from the Apps that edit them, or from the one App a page runs.
          ...(options.dirs !== undefined &&
            (options.mode === "edit" || apps.size === 0) &&
            !project?.opened.baked && { assignIds: true }),
          ...(offscreen !== undefined && { canvas: offscreen }),
        },
        offscreen ? [offscreen] : [],
      );
    });
    if (reply.kind === "start-failed") {
      stopWorker(worker);
      throw new Error(
        reply.badExecutor ? reply.error : `The Game ${url} failed to start: ${reply.error}`,
      );
    }
    bindCanvasInput(worker, "main", options.canvas);
    return { worker, kind: reply.executor, instance: reply.instance };
  }

  /** Posts `message` to the App Worker and resolves once it answers; rejects if it stops first. */
  function tell(
    worker: BridgeWorker,
    message: PageToWorker,
    transfer: unknown[] = [],
  ): Promise<void> {
    const { port1, port2 } = env.createChannel();
    return new Promise((resolve, reject) => {
      const stopped = () => {
        port1.removeEventListener("message", onReply);
        port1.close();
        reject(new IcicleError("icicle.bad_state", "The App stopped before it answered."));
      };
      const onReply = () => {
        stops(worker).delete(stopped);
        port1.removeEventListener("message", onReply);
        port1.close();
        resolve();
      };
      stops(worker).add(stopped);
      port1.addEventListener("message", onReply);
      port1.start?.();
      worker.postMessage(message, [...transfer, port2]);
    });
  }

  /** A new port to the App in `worker`; calls still waiting when the Worker stops or `signal` aborts fail. */
  function openPort(
    worker: BridgeWorker,
    { readOnly = false, notify, signal }: ConnectOptions = {},
  ): Send {
    const { port1, port2 } = env.createChannel();
    worker.postMessage({ kind: "open-port", readOnly, push: notify !== undefined }, [port2]);
    const pending = new Map<
      number,
      { resolve(response: Optional<string>): void; reject(e: Error): void }
    >();
    let next = 0;
    const onMessage = ({ data }: MessageEvent<PortToPage>) => {
      if ("notification" in data) return notify?.(data.notification);
      const call = pending.get(data.seq);
      pending.delete(data.seq);
      if ("refused" in data) call?.reject(new IcicleError("icicle.bad_state", data.refused));
      else call?.resolve(data.response);
    };
    port1.addEventListener("message", onMessage);
    port1.start?.();
    const close = (why: IcicleError) => {
      stops(worker).delete(stopped);
      signal?.removeEventListener("abort", left);
      // This port's subscription ids can be reused by the new Worker.
      port1.removeEventListener("message", onMessage);
      port1.close();
      for (const p of pending.values()) p.reject(why);
      pending.clear();
    };
    const stopped = () =>
      close(new IcicleError("icicle.bad_state", "The App stopped before it answered."));
    const left = () => {
      port1.postMessage({ end: true } satisfies PageToPort);
      close(new IcicleError("icicle.disconnected", "This connection has ended."));
    };
    stops(worker).add(stopped);
    signal?.addEventListener("abort", left);
    return (message) =>
      new Promise((resolve, reject) => {
        const seq = ++next;
        pending.set(seq, { resolve, reject });
        port1.postMessage({ seq, message } satisfies PageToPort);
      });
  }

  const clients = new WeakMap<BridgeWorker, ReturnType<typeof createInspectionClient>>();
  /** The Page Bridge's own client of the App in `worker`. */
  function clientOf(worker: BridgeWorker): ReturnType<typeof createInspectionClient> {
    const client = clients.get(worker) ?? createInspectionClient(openPort(worker));
    clients.set(worker, client);
    return client;
  }

  const unknownApp = (appId: string, path = "appId") =>
    unknownName("App", appId, [], path, { candidates: [...apps.keys()] });

  function hostApp(appId: string, app: Mounted): HostApp {
    const { mode, game, kind: executor, generation, instance, paused, lastError } = app;
    const status = paused ? "paused" : "running";
    const role = "game";
    const listed = { appId, mode, role, game, executor, generation, instance, status } as const;
    return { ...listed, ...(lastError !== undefined && { lastError }) };
  }

  const listApps = (): HostApp[] => [...apps].map(([appId, app]) => hostApp(appId, app));

  /** Tells the Relay and every listening client that the Apps changed. */
  function changed(): void {
    announce();
    const message = appsChanged(listApps());
    for (const notify of listeners) notify(message);
  }

  /** Follows the App Worker's pause and resume, and the errors it reports. */
  function watch(app: Mounted): void {
    const { worker } = app;
    const onStatus = ({ data }: MessageEvent<WorkerToPage>) => {
      if (app.worker !== worker || data.kind !== "status") return;
      if (data.paused !== undefined) app.paused = data.paused;
      if (data.lastError !== undefined) app.lastError = data.lastError;
      changed();
    };
    worker.addEventListener("message", onStatus);
    stops(worker).add(() => worker.removeEventListener("message", onStatus));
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
      dirs,
      createCanvas,
    }: {
      scene?: Optional<Scene>;
      dirs?: ProjectDirs;
      createCanvas?: () => Optional<HTMLCanvasElement>;
    } = {},
  ): Promise<MountedApp> {
    if (apps.has(appId) || starting.has(appId)) {
      throw new IcicleError(
        "icicle.bad_state",
        `An App with appId "${appId}" is already mounted.`,
        {
          hint: "Dispose it first.",
        },
      );
    }
    starting.add(appId);
    let canvas: Optional<HTMLCanvasElement>;
    let worker: BridgeWorker;
    let kind: string;
    let instance: string;
    try {
      const target = given ?? createCanvas?.();
      canvas = target && untaken(target);
      ({ worker, kind, instance } = await startWorker(url, {
        inspect,
        mode,
        paused,
        ...(dirs !== undefined && { dirs }),
        ...(workers !== undefined && { workers }),
        ...(executor !== undefined && { executor }),
        ...(canvas && { canvas }),
      }));
      if (scene !== undefined) {
        const loading = clientOf(worker).call("scene.load", {
          scene,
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
      dirs,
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
  function mount(game: string | URL, options: MountOptions = {}): Promise<MountedApp> {
    const { executor } = options;
    return mountAs(new URL(game, env.baseUrl).href, String(game), {
      ...options,
      ...(executor !== undefined && { executor: absolute(executor, env.baseUrl) }),
    });
  }

  function dispose(appId: string, app: Mounted): void {
    if (apps.get(appId) !== app) return;
    apps.delete(appId);
    relayClients.delete(appId);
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
  async function addTo(
    worker: BridgeWorker,
    window: string,
    canvas?: HTMLCanvasElement,
  ): Promise<void> {
    const size = canvas && { width: canvas.width, height: canvas.height };
    if (canvas) {
      const offscreen = canvas.transferControlToOffscreen();
      replacedBy.set(canvas, undefined);
      await tell(worker, { kind: "add-window", window, canvas: offscreen }, [offscreen]);
    }
    try {
      await clientOf(worker).call("render.add_window", { window, ...size });
      bindCanvasInput(worker, window, canvas);
    } catch (e) {
      if (canvas) await tell(worker, { kind: "remove-window", window });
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
        unbindCanvasInput(app.worker, window);
        await tell(app.worker, { kind: "remove-window", window });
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
    executor: Optional<Executor>,
  ): Promise<HostApp> {
    await Promise.allSettled([...app.adding.values(), ...app.removing]);
    const old = app.worker;
    const isCurrent = () => apps.get(appId) === app && app.worker === old;
    // The old App Worker owns the canvases, so the new one draws to copies that replace them.
    const copy = (c: Optional<HTMLCanvasElement>) => c?.cloneNode() as Optional<HTMLCanvasElement>;
    const canvas = copy(app.canvas);
    const windows = [...app.windows].map(([id, c]) => [id, c, copy(c)] as const);
    try {
      const { scene } = await clientOf(old).call("scene.save");
      if (!isCurrent()) throw new Error("it changed meanwhile");
      const { mode, paused, dirs, workers } = app;
      const asked =
        executor === undefined
          ? app.executor
          : absolute(executor, project?.opened.root ?? env.baseUrl);
      // The Game of an App the Host created may have moved.
      const opened = dirs === undefined ? undefined : await reopened();
      const game = (await opened?.game()) ?? app.game;
      const url = opened ? String(new URL(game, opened.root)) : app.url;
      const { worker, kind, instance } = await startWorker(url, {
        inspect: true,
        mode,
        paused,
        ...(dirs !== undefined && { dirs }),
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
      Object.assign(app, { worker, url, game });
      app.executor = asked;
      app.kind = kind;
      app.generation++;
      app.instance = instance;
      delete app.lastError;
      watch(app);
      stopWorker(old);
      const swap = (from: Optional<HTMLCanvasElement>, to: Optional<HTMLCanvasElement>) => {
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

  /** The Project as it is now. */
  async function reopened(): Promise<OpenedProject> {
    const current = project;
    if (!current) throw noProject();
    current.opened = await current.open();
    return current.opened;
  }

  const methods = hostMethods({
    apps: listApps,
    project: () => {
      if (!project) throw noProject();
      return project.opened.info();
    },
    async createApp({ appId, mode, scene, sceneFrom, paused = false, executor }) {
      if (!project) throw noProject();
      const { options, read } = project;
      const opened = await reopened();
      const { root, manifest } = opened;
      const source = sceneFrom === undefined ? undefined : apps.get(sceneFrom);
      if (sceneFrom !== undefined && !source) throw unknownApp(sceneFrom, "sceneFrom");
      const loaded = source
        ? (await clientOf(source.worker).call("scene.save")).scene
        : scene === undefined
          ? undefined
          : await readScene(scene, () => read(opened.sceneFile(scene)));
      const game = await opened.game();
      await mountAs(
        String(new URL(game, root)),
        game,
        {
          appId,
          inspect: true,
          mode,
          paused,
          ...(executor !== undefined && { executor: absolute(executor, root) }),
        },
        {
          scene: loaded,
          dirs: projectDirs(manifest),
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

  /**
   * A new client, on a port of its own, of the App mounted as `appId`, or of the Host alone without
   * one. Either way it can call the Host Methods; an App's client follows it through rebuilds.
   */
  function connect(
    appId?: string,
    { readOnly = false, notify, signal }: ConnectOptions = {},
  ): Send {
    let send: Optional<Send>;
    if (appId !== undefined) {
      const app = apps.get(appId);
      if (!app) throw unknownApp(appId);
      if (!app.inspect) {
        throw new IcicleError(
          "icicle.forbidden",
          `The App "${appId}" was mounted without inspect.`,
          {
            hint: "Mount it with { inspect: true } to open the Inspection Protocol.",
          },
        );
      }
      let worker: Optional<BridgeWorker>;
      let port: Optional<Send>;
      send = (message) => {
        const current = apps.get(appId);
        if (!current) return Promise.reject(unknownApp(appId));
        if (current.worker !== worker || !port) {
          worker = current.worker;
          port = openPort(worker, { readOnly, notify, signal });
        }
        return port(message);
      };
    }
    if (notify && !signal?.aborted) {
      // Two clients may pass the same function.
      const listener = (message: string) => notify(message);
      listeners.add(listener);
      signal?.addEventListener("abort", () => listeners.delete(listener), { once: true });
    }
    return serveHost(methods, send, { readOnly, signal });
  }

  return { openProject, mount, connect, writeProjectFile };
}

let defaultBridge: Optional<PageBridge>;

function browserBridge(): PageBridge {
  if (!defaultBridge) {
    // Vite gives a module these only where it finds them written out.
    const hot = (import.meta as ImportMeta & { hot?: PageBridgeHot }).hot;
    const env = (import.meta as ImportMeta & { env?: { ICICLE_RELAY?: boolean } }).env;
    defaultBridge = createPageBridge({
      spawnWorker: () =>
        new Worker(new URL("./app-worker.ts", import.meta.url), { type: "module" }),
      createChannel: () => new MessageChannel(),
      fetch: globalThis.fetch.bind(globalThis),
      baseUrl: location.href,
      hot,
      relay: env?.ICICLE_RELAY === true,
      clipboard: navigator.clipboard,
    });
  }
  return defaultBridge;
}

/**
 * Opens the Project the dev server serves: reads its Project Manifest, and makes this page its
 * Host, where `host.create_app` builds Apps from its Game module and a change to the Game's code
 * rebuilds its Edit Apps. A Project with `baked/manifest.json`, as `icicle bake` writes it, loads
 * its Assets from `baked/` instead of its directories.
 */
export function openProject(options?: ProjectOptions): Promise<ProjectInfo> {
  return browserBridge().openProject(options);
}

/**
 * Starts the Game (a module whose default export is its Plugin) in a new App Worker and steps it
 * every animation frame; resolves once the App has started.
 */
export function mount(game: string | URL, options?: MountOptions): Promise<MountedApp> {
  return browserBridge().mount(game, options);
}

/**
 * A new client, on a port of its own, of the App mounted as `appId`, or of the Host alone without
 * one. Either way it can call the Host Methods; an App's client follows it through rebuilds.
 */
export function connect(appId?: string, options?: ConnectOptions): Send {
  return browserBridge().connect(appId, options);
}

/** Writes `data` to `path`, relative to the Project root, through the dev server's Relay. */
export function writeProjectFile(path: string, data: Uint8Array | string): Promise<void> {
  return browserBridge().writeProjectFile(path, data);
}

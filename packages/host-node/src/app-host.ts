import { mkdir, stat } from "node:fs/promises";
import { isAbsolute, relative, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import {
  type AnyPlugin,
  type App,
  type AppMode,
  addressedDriver,
  appsChanged,
  createInspectionClient,
  drive,
  type HostApp,
  type HostExecutor,
  type HostHandlers,
  hostMethods,
  IcicleError,
  loadScene,
  noProjectManifestHint,
  type OpenedProject,
  type Optional,
  type PresentationTarget,
  projectManifestFile,
  type Scene,
  type Send,
  serveHost,
  serveInspection,
  stopDriver,
  unknownName,
  type WindowTextures,
} from "@icicle-engine/core";
import { userConfigDir, userThemesDir } from "@icicle-engine/node-io";
import { nextRevision } from "./game-revision.ts";
import {
  type AppInputs,
  type LaunchInputs,
  openInputs,
  sceneFileOf,
  startApp,
} from "./headless.ts";
import { importFiles } from "./import-files.ts";
import { createNodeGpu } from "./node-gpu.ts";
import type { SharedHostFields } from "./node-host.ts";
import type { SystemFiles } from "./system-files.ts";

/**
 * The Host's Shared Device as `Host.gpuDevice` lends it: one device with every feature of the
 * adapter, made on the first call; after it is lost, or could not be made, the next call makes a
 * new one.
 */
export function createSharedGpuDevice(gpu: GPU): () => Promise<GPUDevice> {
  let current: Optional<Promise<GPUDevice>>;
  const forget = (made: Promise<GPUDevice>) => () => {
    if (current === made) current = undefined;
  };
  return () => {
    if (current) return current;
    const made = (async () => {
      const adapter = await gpu.requestAdapter();
      if (!adapter) throw new Error("No WebGPU adapter is available");
      return adapter.requestDevice({ requiredFeatures: [...adapter.features] as GPUFeatureName[] });
    })();
    current = made;
    // Registered before any App borrows the device, so a loss is forgotten before an App rebuilds.
    made.then((device) => device.lost.then(forget(made)), forget(made));
    return made;
  };
}

type WindowTextureTarget = PresentationTarget & { readonly texture: Optional<GPUTexture> };

/**
 * A presentation target that only allocates a texture other Apps on its device can sample. Its
 * canvas starts 0 wide, so the App sizes it as its Window.
 */
function windowTextureTarget(): WindowTextureTarget {
  const canvas = { width: 0, height: 0 } as OffscreenCanvas;
  let device: Optional<GPUDevice>;
  let texture: Optional<GPUTexture>;
  const drop = () => {
    texture?.destroy();
    texture = undefined;
  };
  return {
    canvas,
    get texture() {
      return texture;
    },
    configure(configuration) {
      const configured = configuration.device;
      // An App rebuilt on the same device shows its earlier build's last frame until its own first.
      if (device === configured) return;
      drop();
      device = configured;
      // A lost device's texture can't be sampled on the next one.
      void configured.lost.then(() => {
        if (device !== configured) return;
        device = undefined;
        texture = undefined;
      });
    },
    unconfigure() {
      drop();
      device = undefined;
    },
    getCurrentTexture() {
      if (!device) throw new Error("The Window Texture is not configured.");
      if (texture?.width !== canvas.width || texture.height !== canvas.height) {
        drop();
        texture = device.createTexture({
          label: "window-texture",
          size: [canvas.width, canvas.height],
          format: "rgba8unorm",
          usage:
            GPUTextureUsage.RENDER_ATTACHMENT |
            GPUTextureUsage.TEXTURE_BINDING |
            GPUTextureUsage.COPY_SRC,
        });
      }
      return texture;
    },
    present() {},
  };
}

/** Presentation targets made on demand for any Window id, so render.add_window gets one too. */
class OnDemandTargets extends Map<string, WindowTextureTarget> {
  override get(window: string): WindowTextureTarget {
    let target = super.get(window);
    if (!target) {
      target = windowTextureTarget();
      this.set(window, target);
    }
    return target;
  }
  /** The texture Window `window` last rendered to, making no target for it. */
  texture(window: string): Optional<GPUTexture> {
    return super.get(window)?.texture;
  }
}

export interface HostWindowTextures extends WindowTextures {
  /**
   * The `Host.presentationTargets` of the App `appId`, the same ones until released: each Window
   * renders into a Window Texture of the Window's size.
   */
  presentationTargets(appId: string): ReadonlyMap<string, PresentationTarget>;
  /** Destroys the App's Window Textures and forgets its presentation targets. */
  release(appId: string): void;
}

/** The Window Textures of the Apps on one Shared Device, presented to no surface. */
export function createWindowTextures(): HostWindowTextures {
  const apps = new Map<string, OnDemandTargets>();
  return {
    get: (appId, window) => apps.get(appId)?.texture(window),
    presentationTargets(appId) {
      const targets = apps.get(appId) ?? new OnDemandTargets();
      apps.set(appId, targets);
      return targets;
    },
    release(appId) {
      for (const target of apps.get(appId)?.values() ?? []) target.unconfigure();
      apps.delete(appId);
    },
  };
}

/** What a Host with a native window lends one App besides the Shared Device. */
export type LentHostFields = Omit<SharedHostFields, "gpuDevice" | "windowTextures">;

export interface AppHostOptions extends LaunchInputs {
  /**
   * Makes the Plugin of the Editor App `editor`, which the Host then starts in play mode, its
   * Driver running. The Plugin reaches the other Apps only through the App Host's `connect`; the
   * rest of the App Host is for what the Editor does outside any App, such as opening another
   * Project.
   */
  readonly editor?: Optional<(appHost: AppHost) => AnyPlugin>;
  /** Starts the Driver of `main`, the App the Host starts with, paused. */
  readonly paused?: Optional<boolean>;
  /** Seconds each Step of every App takes; real time, as the Driver bounds it, by default. */
  readonly fixedDt?: Optional<number>;
  /** Hears each App the App table gains, loses or has rebuilt. */
  readonly onAppsChanged?: Optional<() => void>;
  /**
   * Calls back once, at the next frame, with a timestamp in milliseconds; a 60 Hz timer by
   * default. Each frame Steps the Game Apps, then the Editor App.
   */
  readonly requestFrame?: Optional<(callback: (now: number) => void) => unknown>;
  /**
   * The Host fields of the App `appId`, asked as it is made or rebuilt, such as its share of the
   * native window's input. Presentation targets given here replace its Window Textures.
   */
  readonly lend?: Optional<(appId: string) => LentHostFields>;
  /** The Host Methods of a Host with a native window, answered on every App's endpoint. */
  readonly nativeWindow?: Optional<
    Pick<HostHandlers, "window" | "windowControl" | "setInputFocus">
  >;
  /** The system's file manager and file dialog, for host.reveal and host.pick_files; none has neither. */
  readonly systemFiles?: Optional<SystemFiles>;
  /** The folder of the user's Theme files host.reveal shows; the user config directory's by default. */
  readonly userThemes?: Optional<string>;
}

export interface CreateAppOptions {
  readonly appId: string;
  /** `main`'s by default. */
  readonly mode?: Optional<AppMode>;
  /** A Scene, or the path of a Scene file from the Project root. */
  readonly scene?: Optional<Scene | string>;
  /** The appId of the App whose World is saved in memory and loaded instead of `scene`. */
  readonly sceneFrom?: Optional<string>;
  readonly paused?: Optional<boolean>;
  readonly executor?: Optional<AppInputs["executor"]>;
}

export interface AppConnectOptions {
  /** Refuses methods that are not `read` with `icicle.forbidden`. */
  readonly readOnly?: Optional<boolean>;
  /**
   * Receives the connection's notifications, such as rpc.subscribe's, and the Host's
   * host.apps_changed.
   */
  readonly notify?: Optional<(notification: string) => void>;
  /** Ends the connection: its subscriptions are read no more, and later calls fail with `icicle.disconnected`. */
  readonly signal?: Optional<AbortSignal>;
}

/** The Apps of one Node process, sharing one GPUDevice, each reached by its appId. */
export interface AppHost {
  readonly project: Optional<OpenedProject>;
  /** The Shared Device every App's GPU Session borrows. */
  readonly gpuDevice: () => Promise<GPUDevice>;
  /** The Window Textures of the Game Apps, by appId and Window id. */
  readonly windowTextures: WindowTextures;
  apps(): HostApp[];
  /** Adds a Game App to the App table, as host.create_app does. */
  create(options: CreateAppOptions): Promise<HostApp>;
  /** Stops and drops an App and releases its Window Textures, as host.dispose_app does. */
  dispose(appId: string): Promise<void>;
  /**
   * Builds a Game App anew from its Game's module, read again from its files, with the same World
   * and Windows, as host.rebuild_app does. Apps made later run what it read.
   */
  rebuild(appId: string, executor?: Optional<AppInputs["executor"]>): Promise<HostApp>;
  /**
   * Drops every Game App, then points the Host at the Project at `dir` and starts its `main`; none
   * leaves the Host without a Project. Fails, changing nothing, when `dir` is not a Project.
   */
  open(dir: Optional<string>): Promise<void>;
  /**
   * An endpoint of the App `appId`, with the Host Methods: JSON-RPC text in and out, as an agent
   * sends it over HTTP. It reaches whichever App holds the appId at each message; while none does,
   * only the Host Methods answer.
   */
  connect(appId: string, options?: AppConnectOptions): Send;
  /** Disposes every App, those still starting included, then the Shared Device. */
  close(): Promise<void>;
}

/** What an App is built from besides its Game and the Host's flags. */
interface BuildOptions {
  readonly appId: string;
  readonly mode: Optional<AppMode>;
  readonly paused: boolean;
  readonly executor: Optional<AppInputs["executor"]>;
  /** The Editor App's Plugin, in place of the Host's Game. */
  readonly studio: Optional<AnyPlugin>;
}

/** One build of an App in the App table. */
interface Entry {
  readonly app: App;
  readonly asked: BuildOptions;
  readonly game: string;
  readonly generation: number;
  paused: boolean;
  lastError: Optional<string>;
}

/** The Windows of `app` besides main, as render.add_window takes them; none without a Renderer. */
async function windowsOf(app: App) {
  type Info = { windows: { id: string; size: [number, number] }[] };
  const client = createInspectionClient(serveInspection(app));
  const info = await client.call("render.view_info").catch(() => undefined);
  return ((info as Optional<Info>)?.windows ?? [])
    .filter(({ id }) => id !== "main")
    .map(({ id: window, size: [width, height] }) => ({ window, width, height }));
}

const nextFrame = (callback: (now: number) => void) =>
  setTimeout(() => callback(performance.now()), 1000 / 60);

/**
 * Opens the Game or Project of `options` and starts its App `main`, the Edit App when `mode` is
 * edit, then the Editor App; host.create_app adds more. Every App borrows one Shared Device, and
 * each Game App's Windows render into Window Textures the Editor App can show. When it rejects,
 * every App it had started and the Shared Device are gone.
 */
export async function createAppHost(options: AppHostOptions): Promise<AppHost> {
  const {
    editor,
    paused = false,
    fixedDt,
    onAppsChanged,
    requestFrame = nextFrame,
    lend,
    nativeWindow,
    systemFiles,
    ...inputs
  } = options;
  // A Project opened later keeps the first one's flags, not its Game, Scene or asset root.
  const {
    game: _game,
    scene: _scene,
    assets: _assets,
    baked: _baked,
    root: _root,
    ...kept
  } = inputs;
  const nameOf = (game: AnyPlugin | string) => (typeof game === "string" ? game : game.name);
  /** What the Host runs its Game Apps from. */
  async function target(given: LaunchInputs) {
    const { game } = given;
    /** The load of the Game's module that Apps run, set by the last rebuild. */
    const revision: { current: Optional<number> } = { current: undefined };
    if (game === undefined) {
      return {
        project: undefined,
        startScene: undefined,
        base: given,
        gameName: undefined,
        revision,
      };
    }
    const { inputs: opened, project } = await openInputs({ ...given, game });
    const { scene: startScene, ...base } = opened;
    return {
      project,
      startScene,
      base,
      gameName: project?.manifest.game ?? nameOf(game),
      revision,
    };
  }
  let current = await target(inputs);
  let closed = false;
  const noProject = () =>
    new IcicleError("icicle.bad_state", "No Project is open in the Host.", {
      hint: "Open a Project in the Editor first.",
    });

  let device: Optional<() => Promise<GPUDevice>>;
  let lent: Optional<Promise<GPUDevice>>;
  const gpuDevice = () => {
    device ??= createSharedGpuDevice(createNodeGpu({ adapter: inputs.gpu ?? "software" }));
    lent = device();
    return lent;
  };
  const windowTextures = createWindowTextures();
  const closedHost = () => new IcicleError("icicle.bad_state", "The Host is closed.");
  const roleOf = ({ asked }: Entry) => (asked.studio ? "editor" : "game");

  const table = new Map<string, Entry>();
  const starting = new Set<string>();
  const unknownApp = (appId: string, path = "appId") =>
    unknownName("App", appId, [], path, { candidates: [...table.keys()] });

  const due = new Map<App, ((now: number) => void)[]>();
  let ticking = false;
  const tick = (now: number) => {
    ticking = false;
    const frame = new Map(due);
    due.clear();
    // The Editor App steps last, so it shows the Window Textures of this very frame.
    const order = [...table.values()].sort(
      (a, b) => Number(roleOf(a) === "editor") - Number(roleOf(b) === "editor"),
    );
    for (const { app } of order) for (const callback of frame.get(app) ?? []) callback(now);
  };
  const frameOf = (app: App) => (callback: (now: number) => void) => {
    due.set(app, [...(due.get(app) ?? []), callback]);
    if (!ticking) {
      ticking = true;
      requestFrame(tick);
    }
  };

  const listed = (entry: Entry): HostApp => {
    const { app, asked, game, generation, lastError } = entry;
    return {
      appId: asked.appId,
      mode: app.mode,
      role: roleOf(entry),
      game,
      executor: app.registryReport().executor.kind,
      generation,
      instance: app.instance,
      status: entry.paused ? "paused" : "running",
      ...(lastError !== undefined && { lastError }),
    };
  };
  const apps = () => [...table.values()].map(listed);

  /** The connections that take notifications. */
  const listeners = new Set<(notification: string) => void>();
  const notifyApps = () => {
    const notification = appsChanged(apps());
    for (const notify of listeners) notify(notification);
  };
  const tableChanged = () => {
    onAppsChanged?.();
    notifyApps();
  };
  const entryOf = (appId: string, path?: string): Entry => {
    const entry = table.get(appId);
    if (!entry) throw unknownApp(appId, path);
    return entry;
  };

  async function savedWorld(app: App): Promise<Scene> {
    const { scene } = await createInspectionClient(serveInspection(app)).call("scene.save");
    return scene as Scene;
  }

  /** The builds of Game Apps under way. */
  const building = new Set<Promise<unknown>>();
  function tracked<T>(work: Promise<T>): Promise<T> {
    building.add(work);
    const done = () => void building.delete(work);
    work.then(done, done);
    return work;
  }

  /**
   * Starts an App of `launch`, or the Editor App, then puts it in the App table, in place of `old`
   * when given, with its Driver. `adopt` makes the started App ready, and `check` then throws when
   * the App table must not take it any more.
   */
  async function build(
    launch: typeof current,
    asked: BuildOptions,
    o: {
      readonly old?: Entry;
      readonly scene?: Optional<Scene | string>;
      readonly revision: Optional<number>;
      readonly adopt: (app: App) => Promise<void>;
      readonly check: () => void;
    },
  ): Promise<Entry> {
    const { base, gameName } = launch;
    const { appId, mode, executor, studio } = asked;
    const { old, scene, revision } = o;
    const game = studio ?? base.game;
    if (game === undefined) throw noProject();
    const fields = lend?.(appId) ?? {};
    // A Game App presents to Window Textures, the Editor App to textures of its own.
    const presentationTargets =
      fields.presentationTargets ??
      (studio ? undefined : windowTextures.presentationTargets(appId));
    const made: Omit<Entry, "app"> = {
      asked,
      game: studio ? studio.name : (gameName ?? nameOf(game)),
      generation: old ? old.generation + 1 : 0,
      paused: asked.paused,
      lastError: undefined,
    };
    const notifyCurrent = () => {
      if (table.get(appId) === made) notifyApps();
    };
    const app = await startApp(
      {
        ...base,
        game,
        ...(scene !== undefined && { scene }),
        ...(mode !== undefined && { mode }),
        // No Task Pool Worker can import the Editor App's Plugin.
        ...(studio && { executor: "single" }),
        ...(executor !== undefined && { executor }),
      },
      {
        extra: [addressedDriver],
        onUncaught(message) {
          made.lastError = message;
          notifyCurrent();
        },
        shared: {
          ...fields,
          gpuDevice,
          ...(presentationTargets && { presentationTargets }),
          ...(studio && { windowTextures }),
        },
        revision,
      },
    );
    try {
      await o.adopt(app);
      o.check();
    } catch (e) {
      await app.dispose();
      throw e;
    }
    if (old) {
      stopDriver(old.app);
      made.paused = old.paused;
    }
    // The same object onUncaught writes to.
    const entry: Entry = Object.assign(made, { app });
    table.set(appId, entry);
    drive(app, frameOf(app), {
      paused: entry.paused,
      dt: fixedDt,
      onPausedChange(now, reason) {
        entry.paused = now;
        entry.lastError = reason ?? entry.lastError;
        notifyCurrent();
      },
    });
    tableChanged();
    return entry;
  }

  /** Adds an App of the Host's Game, or the Editor App of the Plugin `studio`. */
  async function create(o: CreateAppOptions, studio?: AnyPlugin): Promise<HostApp> {
    const { appId, sceneFrom, scene, mode, paused = false, executor } = o;
    const launch = current;
    if (closed) throw closedHost();
    if (table.has(appId) || starting.has(appId)) {
      throw new IcicleError("icicle.bad_state", `An App with appId "${appId}" is in the Host.`, {
        hint: "Dispose it first with host.dispose_app.",
      });
    }
    starting.add(appId);
    try {
      const world =
        sceneFrom === undefined ? undefined : await savedWorld(entryOf(sceneFrom, "sceneFrom").app);
      const file =
        typeof scene === "string" && launch.project ? sceneFileOf(launch.project, scene) : scene;
      const entry = await build(
        launch,
        { appId, mode, paused, executor, studio },
        {
          scene: world ? undefined : file,
          revision: launch.revision.current,
          async adopt(app) {
            if (world) loadScene(app.world, world, "replace");
          },
          check() {
            if (closed) throw closedHost();
            if (studio || current === launch) return;
            throw new IcicleError(
              "icicle.bad_state",
              `The Host opened another Project while "${appId}" started.`,
            );
          },
        },
      );
      return listed(entry);
    } catch (e) {
      windowTextures.release(appId);
      throw e;
    } finally {
      starting.delete(appId);
    }
  }

  async function rebuild(appId: string, executor?: AppInputs["executor"]): Promise<HostApp> {
    const launch = current;
    const old = entryOf(appId);
    if (old.asked.studio) {
      throw new IcicleError("icicle.bad_state", "The Editor App is not built from the Game.", {
        hint: "Rebuild a Game App, such as main.",
      });
    }
    const revision = nextRevision();
    const check = () => {
      if (table.get(appId) === old) return;
      throw new IcicleError("icicle.method_failed", `The App "${appId}" changed during rebuild.`);
    };
    let entry: Entry;
    try {
      const [world, windows] = await Promise.all([savedWorld(old.app), windowsOf(old.app)]);
      check();
      const asked = { ...old.asked, executor: executor ?? old.asked.executor };
      entry = await build(launch, asked, {
        old,
        revision,
        async adopt(app) {
          const client = createInspectionClient(serveInspection(app));
          for (const window of windows) await client.call("render.add_window", window);
          loadScene(app.world, world, "replace");
        },
        check,
      });
    } catch (e) {
      check();
      old.lastError = e instanceof Error ? e.message : String(e);
      notifyApps();
      throw new IcicleError(
        "icicle.method_failed",
        `Rebuilding "${appId}" failed, so it keeps running its earlier build: ${old.lastError}`,
      );
    }
    launch.revision.current = revision;
    await old.app.dispose().catch((e: unknown) => {
      entry.app.log.write("error", "host", `The earlier build failed to dispose: ${e}`);
    });
    return listed(entry);
  }

  async function dispose(appId: string): Promise<void> {
    const entry = entryOf(appId);
    table.delete(appId);
    stopDriver(entry.app);
    // Before an App that takes the appId again makes its own.
    windowTextures.release(appId);
    try {
      await entry.app.dispose();
    } finally {
      tableChanged();
    }
  }

  /** A Project path's module as a file URL, so an executor resolves from the Project root. */
  const projectExecutor = (executor: HostExecutor): AppInputs["executor"] =>
    typeof executor === "object"
      ? {
          module: pathToFileURL(resolve(current.base.root ?? ".", executor.module)).href,
          export: executor.export,
        }
      : executor;

  const opened = () => {
    if (current.project) return current.project;
    if (current.base.game === undefined) throw noProject();
    throw new IcicleError("icicle.bad_state", "The App was served from a Game, not a Project.", {
      hint: `Serve a Project directory, one with ${projectManifestFile}, to have a Project. ${noProjectManifestHint}`,
    });
  };
  const methods = hostMethods({
    ...nativeWindow,
    apps,
    project: () => opened().manifest,
    importFiles: (params) => {
      const { root: projectRoot, manifest } = opened();
      return importFiles(resolve(projectRoot, manifest.assets), params);
    },
    ...(systemFiles && {
      async reveal({ path, root = "project" }) {
        const themes = root === "themes";
        const base = themes
          ? (options.userThemes ?? userThemesDir(userConfigDir()))
          : opened().root;
        if (themes) await mkdir(base, { recursive: true });
        const at = resolve(base, path);
        const inside = relative(base, at);
        const found =
          isAbsolute(path) || inside.startsWith("..")
            ? undefined
            : await stat(at).catch(() => undefined);
        if (!found) {
          const what = `file or directory in the ${themes ? "user's Theme folder" : "Project"}`;
          throw unknownName(what, path, [], "path", {
            hint: "path is relative to root, '' for the root itself.",
          });
        }
        await systemFiles.reveal(at, found.isDirectory());
        return null;
      },
      pickFiles: async ({ folder = false, multiple = false }) => ({
        paths: await systemFiles.pick({ folder, multiple }),
      }),
    }),
    async createApp({ appId, mode, scene, sceneFrom, paused, executor }) {
      if (scene !== undefined) {
        const { project, base } = current;
        const at = project ? sceneFileOf(project, scene) : resolve(base.root ?? ".", scene);
        if (!(await stat(at).catch(() => undefined)))
          throw unknownName("Scene", scene, [], "scene");
      }
      return host.create({
        appId,
        mode,
        scene,
        sceneFrom,
        paused,
        executor: executor === undefined ? undefined : projectExecutor(executor),
      });
    },
    rebuildApp: ({ appId, executor }) =>
      host.rebuild(appId, executor === undefined ? undefined : projectExecutor(executor)),
    async disposeApp({ appId }) {
      await dispose(appId);
      return null;
    },
  });

  function connect(
    appId: string,
    { readOnly = false, notify, signal }: AppConnectOptions = {},
  ): Send {
    const hostOnly = serveHost(methods, undefined, { readOnly, signal });
    if (notify && !signal?.aborted) {
      const listener = (notification: string) => notify(notification);
      listeners.add(listener);
      signal?.addEventListener("abort", () => listeners.delete(listener), { once: true });
    }
    const served = new WeakMap<App, Send>();
    return (message) => {
      const app = table.get(appId)?.app;
      if (!app) return hostOnly(message);
      let send = served.get(app);
      if (!send) {
        const inspection = serveInspection(app, { readOnly, notify, signal });
        send = serveHost(methods, inspection, { readOnly, signal });
        served.set(app, send);
      }
      return send(message);
    };
  }

  async function open(dir: Optional<string>): Promise<void> {
    // Reads the new Project before the old one's Apps go, so a bad one changes nothing.
    const next = await target(dir === undefined ? kept : { ...kept, game: dir });
    if (dir !== undefined && !next.project) {
      throw new IcicleError("icicle.invalid_input", `"${dir}" is not a directory.`, {
        hint: noProjectManifestHint,
      });
    }
    // Not the code of an earlier opening.
    next.revision.current = nextRevision();
    current = next;
    // Those Apps are of the old Project, so they do not join the App table.
    await Promise.allSettled(building);
    for (const [appId, { asked }] of [...table]) if (!asked.studio) await dispose(appId);
    if (dir !== undefined) await host.create({ appId: "main", scene: next.startScene, paused });
    tableChanged();
  }

  const host: AppHost = {
    get project() {
      return current.project;
    },
    gpuDevice,
    windowTextures,
    apps,
    create: (o) => tracked(create(o)),
    rebuild: (appId, executor) => tracked(rebuild(appId, executor)),
    dispose,
    open,
    connect,
    async close() {
      closed = true;
      listeners.clear();
      await Promise.allSettled([...table.keys()].map(dispose));
      await Promise.allSettled(building);
      (await lent?.catch(() => undefined))?.destroy();
    },
  };
  try {
    if (current.base.game !== undefined) {
      await host.create({ appId: "main", scene: current.startScene, paused });
    }
    if (editor) await create({ appId: "editor", mode: "play" }, editor(host));
    return host;
  } catch (e) {
    await host.close();
    throw e;
  }
}

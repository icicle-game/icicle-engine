import { mkdir, realpath, stat } from "node:fs/promises";
import { isAbsolute, join, relative, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import {
  type AnyPlugin,
  type App,
  type AppMode,
  type AssetStore,
  AssetsResource,
  addressedDriver,
  appsChanged,
  assetClaimants,
  assetPath,
  createInspectionClient,
  drive,
  type HostApp,
  type HostExecutor,
  type HostHandlers,
  hostMethods,
  IcicleError,
  loadScene,
  longestClaim,
  noProjectManifestHint,
  type OpenedProject,
  type Optional,
  type PresentationTarget,
  projectDirs,
  projectManifestFile,
  type Scene,
  ScriptAssetKind,
  type Send,
  ShaderAssetKind,
  serveHost,
  serveInspection,
  stopDriver,
  unknownName,
  type WindowTextures,
} from "@icicle-engine/core";
import { userConfigDir, userThemesDir } from "@icicle-engine/node-io";
import { type LoadedCode, watchCode } from "./code-watch.ts";
import { nextRevision } from "./game-revision.ts";
import {
  type AppInputs,
  type LaunchInputs,
  openInputs,
  openProject,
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
export type LentHostFields = Omit<SharedHostFields, "gpuDevice" | "windowTextures" | "assignIds">;

export interface AppHostOptions extends LaunchInputs {
  /**
   * Makes the Plugin of the Editor App `editor`, which the Host then starts in play mode, its
   * Driver running. The Plugin reaches the other Apps only through the App Host's `connect`; the
   * rest of the App Host is for what the Editor does outside any App, such as opening another
   * Project.
   */
  readonly editor?: Optional<(appHost: AppHost) => AnyPlugin>;
  /** Serves the Apps to read only, so no Edit Mode App gives files without an Asset Id one. */
  readonly readOnly?: Optional<boolean>;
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
  /**
   * Runs during close(), after Apps are disposed and before the Shared Device is destroyed, so
   * native swapchains can unconfigure and release their Surface before vkDestroyDevice.
   */
  readonly beforeDeviceDestroy?: Optional<() => void>;
  /** The Host Methods of a Host with a native window, answered on every App's endpoint. */
  readonly nativeWindow?: Optional<
    Pick<HostHandlers, "window" | "windowControl" | "setInputFocus">
  >;
  /** The system's file manager, code editor and file dialog, for host.reveal, host.open_code and host.pick_files; none has none. */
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
  /**
   * Disposes every App, those still starting included, then the Shared Device. An App whose start
   * takes too long is left to be disposed should it end.
   */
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
  readonly code: LoadedCode;
  paused: boolean;
  lastError: Optional<string>;
}

/** Milliseconds the Host waits for an App still starting when it opens another Project or closes. */
const START_WAIT_MS = 5000;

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
    readOnly = false,
    paused = false,
    fixedDt,
    onAppsChanged,
    requestFrame = nextFrame,
    lend,
    beforeDeviceDestroy,
    nativeWindow,
    systemFiles,
    ...inputs
  } = options;
  // A Project opened later keeps the first one's flags, not its Game, Scene or mounts.
  const {
    game: _game,
    scene: _scene,
    assets: _assets,
    mounts: _mounts,
    baked: _baked,
    root: _root,
    ...kept
  } = inputs;
  const nameOf = (game: AnyPlugin | string) => (typeof game === "string" ? game : game.name);
  /** What the Host runs its Game Apps from. */
  async function target(given: LaunchInputs) {
    const { game } = given;
    /** The load of the Game's module that Apps run, set by the last rebuild; not an earlier opening's. */
    const revision = { current: nextRevision() };
    if (game === undefined) {
      return {
        project: undefined,
        startScene: undefined,
        base: given,
        gameName: undefined,
        revision,
        reopened: undefined,
      };
    }
    const { inputs: opened, project } = await openInputs({ ...given, game });
    const { scene: startScene, ...base } = opened;
    return {
      project,
      startScene,
      base,
      gameName: (await project?.game()) ?? nameOf(game),
      revision,
      reopened:
        project &&
        (async () => (await openProject(project.root, { baked: project.baked })) ?? project),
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
    const { app, asked, game, generation, lastError, code } = entry;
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
      ...(code.changes > 0 && { codeChanges: code.changes }),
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
  const unwatch = watchCode(
    () => [...table.values()].map(({ code }) => code),
    () => notifyApps(),
  );
  const entryOf = (appId: string, path?: string): Entry => {
    const entry = table.get(appId);
    if (!entry) throw unknownApp(appId, path);
    return entry;
  };

  async function savedWorld(app: App): Promise<Scene> {
    const { scene } = await createInspectionClient(serveInspection(app)).call("scene.save");
    return scene as Scene;
  }

  /** The builds of Game Apps under way, each with what gives it up. */
  const building = new Map<Promise<unknown>, AbortController>();
  function tracked<T>(run: (signal: AbortSignal) => Promise<T>): Promise<T> {
    const given = new AbortController();
    const work = run(given.signal);
    building.set(work, given);
    const done = () => void building.delete(work);
    work.then(done, done);
    return work;
  }
  /** Waits for the builds under way, then gives up those that do not end. */
  async function endBuilds(): Promise<void> {
    const builds = [...building];
    const ended = Promise.allSettled(builds.map(([work]) => work));
    let timer: Optional<NodeJS.Timeout>;
    const late = new Promise<void>((resolve) => {
      timer = setTimeout(resolve, START_WAIT_MS);
    });
    await Promise.race([ended, late]);
    clearTimeout(timer);
    for (const [, given] of builds) given.abort();
    await ended;
  }
  /** The App once it starts; when given up first, it is disposed as soon as it does. */
  const startedApp = (starting: Promise<App>, signal: Optional<AbortSignal>) =>
    new Promise<App>((resolve, reject) => {
      const give = () =>
        reject(new IcicleError("icicle.bad_state", "The App took too long to start."));
      if (signal?.aborted) give();
      signal?.addEventListener("abort", give, { once: true });
      starting.then((app) => {
        if (signal?.aborted) app.dispose().catch(() => {});
        else resolve(app);
      }, reject);
    });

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
      readonly revision: number;
      readonly signal: Optional<AbortSignal>;
      readonly adopt: (app: App) => Promise<void>;
      readonly check: () => void;
    },
  ): Promise<Entry> {
    const { base } = launch;
    const { appId, mode, executor, studio } = asked;
    const { old, scene, revision, signal } = o;
    // The Project's Game may have moved since.
    const project = studio ? undefined : await launch.reopened?.();
    const gameName = (await project?.game()) ?? launch.gameName;
    const game = studio ?? (project ? join(project.root, gameName as string) : base.game);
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
      code: { revisions: new Set(studio ? [] : [revision]), changes: 0 },
      paused: asked.paused,
      lastError: undefined,
    };
    const notifyCurrent = () => {
      if (table.get(appId) === made) notifyApps();
    };
    const starting = startApp(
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
          // Baked Data has no files to give ids.
          assignIds: !readOnly && !studio && !base.baked && (mode ?? base.mode) === "edit",
          ...(presentationTargets && { presentationTargets }),
          ...(studio && { windowTextures }),
        },
        revision,
      },
    );
    const app = await startedApp(starting, signal);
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
  async function create(
    o: CreateAppOptions,
    signal?: Optional<AbortSignal>,
    studio?: Optional<AnyPlugin>,
  ): Promise<HostApp> {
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
          signal,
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

  async function rebuild(
    appId: string,
    executor: AppInputs["executor"],
    signal: AbortSignal,
  ): Promise<HostApp> {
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
      const windows = await windowsOf(old.app);
      check();
      const asked = { ...old.asked, executor: executor ?? old.asked.executor };
      entry = await build(launch, asked, {
        old,
        revision,
        signal,
        async adopt(app) {
          const client = createInspectionClient(serveInspection(app));
          for (const window of windows) await client.call("render.add_window", window);
          check();
          // Last, so what was written to the old App while this one started is in it.
          loadScene(app.world, await savedWorld(old.app), "replace");
        },
        check,
      });
    } catch (e) {
      check();
      old.lastError = e instanceof Error ? e.message : String(e);
      // A change to a file only the failed load needs may mend it.
      old.code.revisions.add(revision);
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
      hint: `Serve a Project directory, one with ${projectManifestFile}, to have a Project.`,
    });
  };
  const methods = hostMethods({
    ...nativeWindow,
    apps,
    project: async () => {
      const known = opened();
      return ((await current.reopened?.()) ?? known).info();
    },
    async openProject({ path: dir }) {
      const before = current.project?.root;
      const root = await realpath(dir).catch(() => resolve(dir));
      try {
        await open(root);
      } catch (e) {
        if (current.project?.root !== before) {
          await open(before).catch(() => open(undefined));
        }
        throw e;
      }
      return opened().info();
    },
    async closeProject() {
      await open(undefined);
      return null;
    },
    async importFiles(params) {
      const { root: projectRoot, manifest } = opened();
      const main = table.get("main")?.app;
      const result = await importFiles(
        projectRoot,
        projectDirs(manifest),
        params,
        main && assetClaimants(main.registry),
      );
      // Also of one copied from this very Project, whose id is another file's.
      const store = main?.world.resource(AssetsResource) as Optional<AssetStore>;
      const paths = result.imported.map(({ path }) => path);
      await store?.assignIds({ paths, random: true });
      return result;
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
      async openCode({ path }) {
        const { root, manifest } = opened();
        let at = "";
        try {
          at = assetPath(path);
        } catch {
          // No path: told of below.
        }
        const code =
          projectDirs(manifest).some((dir) => at.startsWith(`${dir}/`)) &&
          longestClaim([ScriptAssetKind, ShaderAssetKind], at);
        const file = code ? await stat(join(root, at)).catch(() => undefined) : undefined;
        if (!file?.isFile()) throw unknownName("Script or Shader", path, [], "path");
        await systemFiles.openCode(join(root, at), root);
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
    current = next;
    // Those Apps are of the old Project, so they do not join the App table.
    await endBuilds();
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
    create: (o) => tracked((signal) => create(o, signal)),
    rebuild: (appId, executor) => tracked((signal) => rebuild(appId, executor, signal)),
    dispose,
    open,
    connect,
    async close() {
      closed = true;
      unwatch();
      listeners.clear();
      await Promise.allSettled([...table.keys()].map(dispose));
      await endBuilds();
      beforeDeviceDestroy?.();
      (await lent?.catch(() => undefined))?.destroy();
    },
  };
  try {
    if (current.base.game !== undefined) {
      await host.create({ appId: "main", scene: current.startScene, paused });
    }
    if (editor) await create({ appId: "editor", mode: "play" }, undefined, editor(host));
    return host;
  } catch (e) {
    await host.close();
    throw e;
  }
}

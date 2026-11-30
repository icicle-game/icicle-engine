import { mkdir, stat } from "node:fs/promises";
import { isAbsolute, relative, resolve } from "node:path";
import { pathToFileURL } from "node:url";
import {
  type AnyPlugin,
  type App,
  type AppMode,
  addressedDriver,
  createInspectionClient,
  drive,
  type HostApp,
  type HostExecutor,
  type HostHandlers,
  hostMethods,
  IcicleError,
  noProjectManifestHint,
  type Optional,
  type PresentationTarget,
  type ProjectManifest,
  projectManifestFile,
  type Scene,
  type Send,
  serveHost,
  serveInspection,
  stopDriver,
  type WindowTextures,
} from "@icicle-engine/core";
import { userConfigDir, userThemesDir } from "@icicle-engine/node-io";
import {
  type AppInputs,
  type LaunchInputs,
  openProject,
  projectInputs,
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
      drop();
      const configured = configuration.device;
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
   * The `Host.presentationTargets` of the App `appId`: each Window renders into a Window Texture
   * of the Window's size.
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
      const targets = new OnDemandTargets();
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
  /** Hears each App the App table gains or loses. */
  readonly onAppsChanged?: Optional<() => void>;
  /**
   * Calls back once, at the next frame, with a timestamp in milliseconds; a 60 Hz timer by
   * default. Each frame Steps the Game Apps, then the Editor App.
   */
  readonly requestFrame?: Optional<(callback: (now: number) => void) => unknown>;
  /**
   * The Host fields of the App `appId`, asked once as it is made, such as its share of the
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
  /** Receives the connection's notifications, such as rpc.subscribe's. */
  readonly notify?: Optional<(notification: string) => void>;
  /** Ends the connection: its subscriptions are read no more, and later calls fail with `icicle.disconnected`. */
  readonly signal?: Optional<AbortSignal>;
}

/** The Apps of one Node process, sharing one GPUDevice, each reached by its appId. */
export interface AppHost {
  readonly project: Optional<{ readonly root: string; readonly manifest: ProjectManifest }>;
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
  /** Disposes every App, then the Shared Device. */
  close(): Promise<void>;
}

interface Entry {
  readonly app: App;
  readonly role: HostApp["role"];
  readonly game: string;
  paused: boolean;
  lastError: Optional<string>;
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
    if (game === undefined) {
      return { project: undefined, startScene: undefined, base: given, gameName: undefined };
    }
    const project = typeof game === "string" ? await openProject(game) : undefined;
    const { scene: startScene, ...base } = await projectInputs({ ...given, game });
    return { project, startScene, base, gameName: project ? project.manifest.game : nameOf(game) };
  }
  let current = await target(inputs);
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

  const table = new Map<string, Entry>();
  const starting = new Set<string>();
  const unknownApp = (appId: string, path = "appId") =>
    new IcicleError("icicle.unknown_name", `No App with appId "${appId}" is in the Host.`, {
      path,
      candidates: [...table.keys()],
    });

  const due = new Map<App, ((now: number) => void)[]>();
  let ticking = false;
  const tick = (now: number) => {
    ticking = false;
    const frame = new Map(due);
    due.clear();
    // The Editor App steps last, so it shows the Window Textures of this very frame.
    const order = [...table.values()].sort(
      (a, b) => Number(a.role === "editor") - Number(b.role === "editor"),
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

  const listed = (appId: string, entry: Entry): HostApp => {
    const { app, role, game, lastError } = entry;
    return {
      appId,
      mode: app.mode,
      role,
      game,
      executor: app.registryReport().executor.kind,
      generation: 0,
      instance: app.instance,
      status: entry.paused ? "paused" : "running",
      ...(lastError !== undefined && { lastError }),
    };
  };
  const apps = () => [...table].map(([appId, entry]) => listed(appId, entry));

  async function savedWorld(appId: string): Promise<Scene> {
    const source = table.get(appId);
    if (!source) throw unknownApp(appId, "sceneFrom");
    const { scene } = await createInspectionClient(serveInspection(source.app)).call("scene.save");
    return scene as Scene;
  }

  /** Adds an App of the Host's Game, or the Editor App of the Plugin `studio`. */
  async function create(o: CreateAppOptions, studio?: AnyPlugin): Promise<HostApp> {
    const { base, gameName } = current;
    const { appId, sceneFrom } = o;
    const game = studio ?? base.game;
    const role = studio ? "editor" : "game";
    if (table.has(appId) || starting.has(appId)) {
      throw new IcicleError("icicle.bad_state", `An App with appId "${appId}" is in the Host.`, {
        hint: "Dispose it first with host.dispose_app.",
      });
    }
    if (game === undefined) throw noProject();
    starting.add(appId);
    try {
      const scene = sceneFrom === undefined ? o.scene : await savedWorld(sceneFrom);
      const fields = lend?.(appId) ?? {};
      // A Game App presents to Window Textures, the Editor App to textures of its own.
      const presentationTargets =
        fields.presentationTargets ??
        (studio ? undefined : windowTextures.presentationTargets(appId));
      const entry: Omit<Entry, "app"> = {
        role,
        game: studio ? studio.name : (gameName ?? nameOf(game)),
        paused: o.paused ?? false,
        lastError: undefined,
      };
      const app = await startApp(
        {
          ...base,
          game,
          ...(scene !== undefined && { scene }),
          ...(o.mode !== undefined && { mode: o.mode }),
          // No Task Pool Worker can import the Editor App's Plugin.
          ...(studio && { executor: "single" }),
          ...(o.executor !== undefined && { executor: o.executor }),
        },
        [addressedDriver],
        (message) => {
          entry.lastError = message;
        },
        {
          ...fields,
          gpuDevice,
          ...(presentationTargets && { presentationTargets }),
          ...(studio && { windowTextures }),
        },
      ).catch((e: unknown) => {
        windowTextures.release(appId);
        throw e;
      });
      // The same object onUncaught writes to.
      const added: Entry = Object.assign(entry, { app });
      table.set(appId, added);
      drive(app, frameOf(app), {
        paused: added.paused,
        onPausedChange(now, reason) {
          added.paused = now;
          added.lastError = reason ?? added.lastError;
        },
      });
      onAppsChanged?.();
      return listed(appId, added);
    } finally {
      starting.delete(appId);
    }
  }

  async function dispose(appId: string): Promise<void> {
    const entry = table.get(appId);
    if (!entry) throw unknownApp(appId);
    table.delete(appId);
    stopDriver(entry.app);
    try {
      await entry.app.dispose();
    } finally {
      windowTextures.release(appId);
      onAppsChanged?.();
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
          throw new IcicleError(
            "icicle.unknown_name",
            `No file or directory "${path}" is in the ${themes ? "user's Theme folder" : "Project"}.`,
            { path: "path", hint: "path is relative to root, '' for the root itself." },
          );
        }
        await systemFiles.reveal(at, found.isDirectory());
        return null;
      },
      pickFiles: async ({ folder = false, multiple = false }) => ({
        paths: await systemFiles.pick({ folder, multiple }),
      }),
    }),
    createApp: ({ appId, mode, scene, sceneFrom, paused, executor }) =>
      create({
        appId,
        mode,
        scene,
        sceneFrom,
        paused,
        executor: executor === undefined ? undefined : projectExecutor(executor),
      }),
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
    if (dir !== undefined && !(await openProject(dir))) {
      throw new IcicleError("icicle.invalid_input", `"${dir}" is not a directory.`, {
        hint: noProjectManifestHint,
      });
    }
    // Reads the new Project before the old one's Apps go, so a bad one changes nothing.
    const next = await target(dir === undefined ? kept : { ...kept, game: dir });
    for (const [appId, { role }] of [...table]) if (role === "game") await dispose(appId);
    current = next;
    if (dir !== undefined) await create({ appId: "main", scene: current.startScene, paused });
    onAppsChanged?.();
  }

  const host: AppHost = {
    get project() {
      return current.project;
    },
    gpuDevice,
    windowTextures,
    apps,
    create,
    dispose,
    open,
    connect,
    async close() {
      await Promise.allSettled([...table.keys()].map(dispose));
      (await lent?.catch(() => undefined))?.destroy();
    },
  };
  try {
    if (current.base.game !== undefined) {
      await create({ appId: "main", scene: current.startScene, paused });
    }
    if (editor) await create({ appId: "editor", mode: "play" }, editor(host));
    return host;
  } catch (e) {
    await host.close();
    throw e;
  }
}

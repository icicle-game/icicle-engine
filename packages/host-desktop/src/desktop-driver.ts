import { basename, extname, resolve } from "node:path";
import {
  createInspectionClient,
  IcicleError,
  invalidParams,
  type Optional,
  type PresentationTarget,
  type UpscaleQuality,
  type UpscalerKind,
  unknownName,
} from "@icicle-engine/core";
import {
  type AppHost,
  type AppHostOptions,
  createAppHost,
  createNodeGpu,
  createNodeStorage,
  type HttpServing,
  type LaunchInputs,
  serveHttp,
  systemFiles,
} from "@icicle-engine/host-node";
import { systemFontFallback } from "./font-fallback.ts";
import { createInputRouter } from "./input-focus.ts";
import { type DesktopNativeAddon, loadDesktopNativeAddon } from "./native-addon.ts";
import { createNativeAudio } from "./native-audio.ts";
import {
  createDesktopNativeUpscaler,
  type DesktopUpscalerDiagnostic,
  type DesktopUpscalerProbeSummary,
  diagnoseDesktopUpscaler,
  probeDesktopUpscalers,
} from "./native-upscaler.ts";
import {
  createNativeWindow,
  type NativeWindow,
  type NativeWindowOptions,
} from "./native-window.ts";

/**
 * An Editor App presents to the native window and has its input; `main` then renders to Window
 * Textures. The system's file manager and file dialog are the default `systemFiles`.
 */
export interface DesktopAppHostOptions
  extends Omit<NativeWindowOptions, "onCloseRequest">,
    Pick<AppHostOptions, "editor" | "fixedDt" | "onAppsChanged" | "systemFiles"> {
  /**
   * What the Apps are built and started from, on the hardware GPU by default; only an Editor may
   * start without a Game.
   */
  readonly app: LaunchInputs;
  /** Native upscaler preference; `"auto"`, the default, probes vendor SDKs and falls back to WGSL. */
  readonly upscaler?: Optional<"auto" | UpscalerKind>;
  /** The native addon already loaded. */
  readonly addon?: Optional<DesktopNativeAddon>;
}

/** An App Host whose Apps share one native window: one App presents it, one has its input. */
export interface DesktopAppHost {
  readonly appHost: AppHost;
  readonly window: NativeWindow;
  /** Polls the native window, hands its input to the Input Focus and runs one frame of the Apps. */
  frame(now: number): void;
  /** Disposes every App, then the native window. */
  close(): Promise<void>;
}

/** Derives a stable per-game storage namespace so separate Desktop games do not collide. */
export function defaultDesktopAppName(
  options: Pick<DesktopAppHostOptions, "title" | "app">,
): string {
  if (options.title) return options.title;
  const { game, root } = options.app;
  if (typeof game === "object" && game !== null && "name" in game && game.name) {
    return game.name;
  }
  if (typeof game === "string" && game.length > 0) {
    const resolved = resolve(game);
    const ext = extname(resolved);
    return basename(resolved, ext) || "icicle";
  }
  if (root) return basename(resolve(root)) || "icicle";
  return "icicle";
}

/**
 * Opens the Game or Project of `options` on an App Host with a native window. The window belongs
 * to the App that presents: `editor` when there is an Editor App, else `main`. Its input goes to
 * that App until host.set_input_focus hands it to another App's Window.
 */
export async function createDesktopAppHost(
  options: DesktopAppHostOptions,
): Promise<DesktopAppHost> {
  const addon = options.addon ?? loadDesktopNativeAddon();
  const { app } = options;
  const gpu = app.gpu ?? "hardware";
  let appHost: Optional<AppHost>;
  /**
   * The OS asking to close the window runs the Editor's Quit, which asks about unsaved changes
   * and then closes the window with host.window_control; an Editor that cannot answer lets it go.
   */
  const quit = async () => {
    const asked = JSON.stringify({
      jsonrpc: "2.0",
      id: 1,
      method: "editor.run_command",
      params: { id: "app.quit", interactive: true },
    });
    const answer = await appHost?.connect("editor")(asked);
    if (answer === undefined || "error" in JSON.parse(answer)) throw new Error(answer);
  };
  const { upscaler: preference = "auto", editor } = options;
  const upscaler =
    preference === "none" ||
    preference === "tsr" ||
    preference === "wgsl-fsr" ||
    preference === "wgsl-fsr1"
      ? undefined
      : createDesktopNativeUpscaler({ preference, addon });
  const window = createNativeWindow(addon, {
    ...options,
    createSurface:
      options.createSurface ??
      ((handle) => createNodeGpu({ adapter: gpu }).createCanvasContext(handle)),
    onCloseRequest: editor && (() => void quit().catch(() => window.control({ action: "close" }))),
  });
  const presenter = editor === undefined ? "main" : "editor";
  const presentationTargets = new Map<string, PresentationTarget>([["main", window.target]]);
  const fontFallback = systemFontFallback();
  const nativeAudio = createNativeAudio(addon, { headlessNull: options.headless === true });
  const storage = createNodeStorage({ appName: defaultDesktopAppName(options) });
  const input = createInputRouter(presenter, window.input, (appId, window) =>
    appHost?.windowTextures.get(appId, window),
  );
  let frame: Optional<(now: number) => void>;

  try {
    appHost = await createAppHost({
      ...app,
      ...(editor && {
        editor(host) {
          // The native window's Host Methods need it while the Editor App starts.
          appHost = host;
          return editor(host);
        },
      }),
      gpu,
      requestFrame(callback) {
        frame = callback;
      },
      systemFiles: options.systemFiles ?? systemFiles(process.platform),
      fixedDt: options.fixedDt,
      onAppsChanged() {
        if (appHost) input.retain(appHost.apps());
        options.onAppsChanged?.();
      },
      lend: (appId) => ({
        name: "desktop",
        input: input.input(appId),
        fontFallback,
        ...(nativeAudio && { audio: nativeAudio }),
        storage,
        ...(upscaler && { upscaler }),
        ...(appId === presenter && { presentationTargets }),
      }),
      beforeDeviceDestroy: () => window.dispose(),
      nativeWindow: {
        window() {
          const { appId, window: id } = input.focus;
          return { ...window.state(), inputFocus: { appId, window: id } };
        },
        windowControl: (params) => ({ done: window.control(params) }),
        setInputFocus({ appId, window, rect }) {
          const appIds = (appHost?.apps() ?? []).map((a) => a.appId);
          if (!appIds.includes(appId)) {
            throw unknownName("App", appId, [], "appId", { candidates: appIds });
          }
          if (rect && !(rect.width > 0 && rect.height > 0)) {
            throw invalidParams("rect", "must have a positive width and height");
          }
          input.setFocus({ appId, window, ...(rect && { rect }) });
          return null;
        },
      },
    });
  } catch (e) {
    nativeAudio?.dispose();
    window.dispose();
    throw e;
  }
  const host = appHost;
  // The Apps made before there was an AppHost to ask.
  input.retain(host.apps());

  return {
    appHost: host,
    window,
    frame(now) {
      input.route(window.input.drain());
      const next = frame;
      frame = undefined;
      next?.(now);
    },
    async close() {
      try {
        await host.close();
      } finally {
        nativeAudio?.dispose();
        window.dispose();
      }
    },
  };
}

export interface RunDesktopAppOptions extends DesktopAppHostOptions {
  /** Stops automatically after stepping `maxFrames` frames; omit to run until window close. */
  readonly maxFrames?: Optional<number>;
  /** Optional upscaling quality preset applied when upscaling is configured. */
  readonly upscaleQuality?: Optional<UpscaleQuality>;
  /** Optional upscaling sharpening strength in `[0, 1]` applied when upscaling is configured. */
  readonly upscaleSharpness?: Optional<number>;
  /**
   * Optional local HTTP Inspection Protocol server at `/__icicle/rpc[/<appId>]` for every App
   * (writes `.icicle/endpoint.json` for Projects).
   */
  readonly http?: Optional<{ readonly port?: Optional<number> }>;
  /** Restricts the Inspection Protocol endpoint to read-only methods. */
  readonly readOnly?: Optional<boolean>;
  /** Optional abort signal to stop the real-time loop cleanly. */
  readonly signal?: Optional<AbortSignal>;
  /** Optional callback invoked once the HTTP inspection server is listening. */
  readonly onListening?: Optional<(url: string) => void>;
}

export interface RunDesktopAppResult extends Readonly<NativeWindow["presentation"]> {
  readonly ok: boolean;
  readonly host: "desktop";
  readonly adapter: "hardware" | "software";
  readonly frames: number;
  readonly upscalerPreference: "auto" | UpscalerKind;
  readonly upscalerDiagnostic: DesktopUpscalerDiagnostic;
  readonly probe: DesktopUpscalerProbeSummary;
  readonly url?: Optional<string>;
}

/**
 * Boots the Game's Apps on the native desktop Host, runs the real-time GLFW event + step + present
 * loop until the window closes, and optionally serves every App's Inspection Protocol over local
 * HTTP (writing `.icicle/endpoint.json`) so agents and MCP clients can attach to it.
 */
export async function runDesktopApp(options: RunDesktopAppOptions): Promise<RunDesktopAppResult> {
  const adapter = options.app.gpu ?? "hardware";
  const upscalerPreference = options.upscaler ?? "auto";
  const probe = probeDesktopUpscalers(options.addon);
  const upscalerDiagnostic = diagnoseDesktopUpscaler(upscalerPreference, probe, { adapter });
  if (!upscalerDiagnostic.available) {
    throw new IcicleError(
      "icicle.bad_state",
      upscalerDiagnostic.reason ??
        `Upscaler "${upscalerPreference}" is unavailable on this desktop host.`,
      {
        path: "upscaler",
        hint: `Choose one of: ${upscalerDiagnostic.availableBackends.join(", ")}, or "auto".`,
      },
    );
  }

  let server: Optional<HttpServing>;
  let host: Optional<AppHost>;
  /** The Instance Id of the `main` last given the upscaling flags. */
  let upscaled: Optional<string>;
  /** Gives the upscaling flags to `main` once each time the Host starts one, such as for a Project opened. */
  const upscale = async () => {
    const flagged =
      options.upscaler !== undefined ||
      options.upscaleQuality !== undefined ||
      options.upscaleSharpness !== undefined;
    const main = host?.apps().find((a) => a.appId === "main");
    if (!flagged || !host || !main || main.instance === upscaled) return;
    upscaled = main.instance;
    const client = createInspectionClient(host.connect("main"));
    try {
      if (upscalerPreference === "none") {
        await client.call("render.set_upscaling", { window: "main", enabled: false });
      } else {
        await client.call("render.set_upscaling", {
          window: "main",
          enabled: true,
          backend: upscalerPreference,
          ...(options.upscaleQuality !== undefined ? { quality: options.upscaleQuality } : {}),
          ...(options.upscaleSharpness !== undefined
            ? { sharpness: options.upscaleSharpness }
            : {}),
        });
      }
    } catch (e) {
      // Games without RenderPlugins do not expose render.set_upscaling; ignore method-not-found only.
      if (!(e instanceof IcicleError && e.kind === "icicle.method_not_found")) throw e;
    }
  };
  const running = await createDesktopAppHost({
    ...options,
    upscaler: upscalerPreference,
    onAppsChanged() {
      server?.appsChanged();
      void upscale().catch(() => {});
      options.onAppsChanged?.();
    },
  });
  const { appHost, window } = running;
  host = appHost;

  try {
    await upscale();

    if (options.http) {
      server = await serveHttp(appHost, {
        port: options.http.port,
        readOnly: options.readOnly,
      });
      options.onListening?.(server.url);
    }

    const { maxFrames, fixedDt } = options;
    let frames = 0;

    while (!options.signal?.aborted && !window.closeRequested) {
      if (maxFrames !== undefined && frames >= maxFrames) break;
      // Drain ready GPU completions before Frame Pacing checks in-flight count.
      if (window.pollGpu()) {
        await Promise.resolve();
        await Promise.resolve();
      }
      const presented = window.presentation.presentedFrames;
      running.frame(performance.now());
      frames++;
      // Fixed Steps ask no Frame Pacing, so the loop waits for the GPU itself.
      if (fixedDt !== undefined) await window.flush();
      // Lets protocol answers and HTTP requests in between frames. After a frame it goes on at
      // once: a timer would wait at least 1 ms, every frame. While Frame Pacing holds the frame
      // back for the GPU, it waits 1 ms instead of spinning; the GPU's progress is polled as often.
      if (window.presentation.presentedFrames !== presented) {
        await new Promise<void>((r) => setImmediate(r));
      } else {
        await new Promise<void>((r) => setTimeout(r, 1));
      }
    }
    await window.flush();

    return {
      ok: true,
      host: "desktop",
      adapter,
      frames,
      ...window.presentation,
      upscalerPreference,
      upscalerDiagnostic,
      probe,
      ...(server !== undefined ? { url: server.url } : {}),
    };
  } finally {
    try {
      await server?.close();
    } finally {
      await running.close();
    }
  }
}

import {
  type AnyPlugin,
  type AppMode,
  createInspectionClient,
  IcicleError,
  type InspectionMethods,
  type JsonObject,
  type Optional,
  type Scene,
  type Send,
  type UpscaleQuality,
  type UpscalerKind,
} from "@icicle-engine/core";
import {
  type AppHost,
  createAppHost,
  type HttpServing,
  type SystemFiles,
  serveHttp,
  systemFiles,
} from "@icicle-engine/host-node";
import {
  createDesktopHost,
  type DesktopHostHandle,
  type DesktopHostOptions,
} from "./desktop-host.ts";
import { createInputRouter, type InputRouter } from "./input-focus.ts";
import { loadDesktopNativeAddon } from "./native-addon.ts";
import {
  type DesktopUpscalerDiagnostic,
  type DesktopUpscalerProbeSummary,
  diagnoseDesktopUpscaler,
  probeDesktopUpscalers,
} from "./native-upscaler.ts";

export interface DesktopAppHostOptions extends DesktopHostOptions {
  /** The Game or Project `main` runs; only an Editor may start without one. */
  readonly game?: Optional<AnyPlugin | string>;
  readonly scene?: Optional<Scene | string>;
  readonly seed?: Optional<number>;
  readonly mode?: Optional<AppMode>;
  readonly without?: Optional<readonly string[]>;
  readonly configure?: Optional<Readonly<Record<string, JsonObject>>>;
  readonly assets?: Optional<string>;
  readonly baked?: Optional<boolean>;
  /**
   * Makes the Editor App's Plugin, given an endpoint of each App in the Host and the App Host,
   * which opens another Project. With it the Host also runs the App `editor`, which presents to
   * the native window and has its input; `main` then renders to Window Textures.
   */
  readonly editor?: Optional<(connect: (appId: string) => Send, appHost: AppHost) => AnyPlugin>;
  /** Hears each App the App table gains or loses. */
  readonly onAppsChanged?: Optional<() => void>;
  /** The file manager and file dialog host.reveal and host.pick_files use; the system's by default. */
  readonly systemFiles?: Optional<SystemFiles>;
}

/** An App Host whose Apps share one native window: one App presents it, one has its input. */
export interface DesktopAppHost {
  readonly appHost: AppHost;
  readonly desktop: DesktopHostHandle;
  readonly input: InputRouter;
  /** Polls the native window, hands its input to the Input Focus and runs one frame of the Apps. */
  frame(now: number): void;
  /** Uploads the last frame, disposes every App, then the native window. */
  close(): Promise<void>;
}

type WindowControl = InspectionMethods["host.window_control"]["params"];

/** The longest Step a frame makes, in milliseconds, however long the frame took. */
const maxStepMs = 100;

/**
 * Opens the Game or Project of `options` on an App Host with a native window. The window belongs
 * to the App that presents: `editor` when there is an Editor App, else `main`. Its input goes to
 * that App until host.set_input_focus hands it to another App's Window.
 */
export async function createDesktopAppHost(
  options: DesktopAppHostOptions,
): Promise<DesktopAppHost> {
  const addon = options.addon ?? loadDesktopNativeAddon();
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
  const desktop = createDesktopHost({
    ...options,
    addon,
    ...(options.editor !== undefined && {
      onCloseRequest: () => void quit().catch(() => controls?.close("main")),
    }),
  });
  const presenter = options.editor === undefined ? "main" : "editor";
  const nativeId = desktop.window.id;
  const controls = desktop.host.windowControls;
  const nativeInput = desktop.host.input;
  const input = createInputRouter(presenter, nativeInput ?? { drain: () => [] }, (appId, window) =>
    appHost?.windowTextures.get(appId, window),
  );
  let frame: Optional<(now: number) => void>;

  const control = ({ action, width, height, edge }: WindowControl) => {
    switch (action) {
      case "minimize":
        controls?.minimize("main");
        return true;
      case "maximize":
        if (!controls?.isMaximized("main")) controls?.toggleMaximize("main");
        return true;
      case "restore":
        return addon.restoreWindow?.(nativeId) ?? false;
      case "close":
        controls?.close("main");
        return true;
      case "resize":
        for (const [path, value] of [
          ["width", width],
          ["height", height],
        ] as const) {
          if (value === undefined || value <= 0) {
            throw new IcicleError("icicle.invalid_params", `resize takes a positive ${path}.`, {
              path,
            });
          }
        }
        return desktop.window.setSize(width as number, height as number);
      case "start_move":
        if (!input.pointerHeld) return false;
        controls?.startMove("main");
        return true;
      case "start_resize":
        if (edge === undefined) {
          throw new IcicleError("icicle.invalid_params", "start_resize takes an edge.", {
            path: "edge",
          });
        }
        if (!input.pointerHeld) return false;
        controls?.startResize("main", edge);
        return true;
    }
  };

  try {
    appHost = await createAppHost({
      ...(options.game !== undefined && { game: options.game }),
      ...(options.scene !== undefined && { scene: options.scene }),
      ...(options.seed !== undefined && { seed: options.seed }),
      ...(options.mode !== undefined && { mode: options.mode }),
      ...(options.without !== undefined && { without: options.without }),
      ...(options.configure !== undefined && { configure: options.configure }),
      ...(options.assets !== undefined && { assets: options.assets }),
      ...(options.baked !== undefined && { baked: options.baked }),
      ...(options.root !== undefined && { root: options.root }),
      gpu: options.adapter ?? "hardware",
      requestFrame(callback) {
        frame = callback;
      },
      systemFiles: options.systemFiles ?? systemFiles(process.platform),
      onAppsChanged() {
        if (appHost) input.retain(new Set(appHost.apps().map((a) => a.appId)));
        options.onAppsChanged?.();
      },
      lend: (appId) => ({
        name: "desktop",
        input: input.input(appId),
        ...(desktop.host.fontFallback && { fontFallback: desktop.host.fontFallback }),
        ...(desktop.host.upscaler && { upscaler: desktop.host.upscaler }),
        ...(appId === presenter && { presentationTargets: desktop.host.presentationTargets }),
      }),
      nativeWindow: {
        window() {
          const { width, height, scaleFactor } = addon.getWindowMetrics(nativeId);
          const state = addon.getWindowState?.(nativeId);
          const { appId, window } = input.focus;
          return {
            width,
            height,
            scaleFactor,
            maximized: state?.maximized ?? controls?.isMaximized("main") ?? false,
            minimized: state?.minimized ?? false,
            focused: state?.focused ?? false,
            inputFocus: { appId, window },
          };
        },
        windowControl: (params) => ({ done: control(params) }),
        setInputFocus({ appId, window, rect }) {
          const appIds = (appHost?.apps() ?? []).map((a) => a.appId);
          if (!appIds.includes(appId)) {
            throw new IcicleError(
              "icicle.unknown_name",
              `No App with appId "${appId}" is in the Host.`,
              {
                path: "appId",
                candidates: appIds,
              },
            );
          }
          if (rect && !(rect.width > 0 && rect.height > 0)) {
            throw new IcicleError(
              "icicle.invalid_params",
              "rect takes a positive width and height.",
              {
                path: "rect",
              },
            );
          }
          input.setFocus({ appId, window, ...(rect && { rect }) });
          return null;
        },
      },
    });
    if (options.editor !== undefined) {
      const host = appHost;
      const game = options.editor((appId) => host.connect(appId), host);
      await appHost.create({ appId: "editor", role: "editor", game, mode: "play" });
    }
  } catch (e) {
    await appHost?.close();
    desktop.dispose();
    throw e;
  }
  const host = appHost;
  let clock = 0;
  let last: Optional<number>;

  return {
    appHost: host,
    desktop,
    input,
    frame(now) {
      // The Apps see a clock that advances at most maxStepMs a frame, so a stall Steps by little.
      clock += last === undefined ? 0 : Math.min(maxStepMs, Math.max(0, now - last));
      last = now;
      input.route(nativeInput?.drain() ?? []);
      const next = frame;
      frame = undefined;
      next?.(clock);
    },
    async close() {
      await desktop.flushPresent();
      try {
        await host.close();
      } finally {
        desktop.dispose();
      }
    },
  };
}

export interface RunDesktopAppOptions extends DesktopAppHostOptions {
  /** Stops automatically after stepping `maxFrames` frames; omit to run until window close. */
  readonly maxFrames?: Optional<number>;
  /** Uses a deterministic fixed timestep (seconds) per frame when provided. */
  readonly fixedDt?: Optional<number>;
  /** Calls `presentationTarget.present()` after each step even if no RenderPlugin presented. */
  readonly presentEachFrame?: Optional<boolean>;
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

export interface RunDesktopAppResult {
  readonly ok: boolean;
  readonly host: string;
  readonly adapter: "hardware" | "software";
  readonly frames: number;
  readonly presentedFrames: number;
  readonly uploadedFrames: number;
  readonly rendererName: string;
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
  const adapter = options.adapter ?? "hardware";
  const upscalerPreference = options.upscaler ?? "auto";
  const probe = probeDesktopUpscalers(options.addon ?? undefined);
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
    adapter,
    upscaler: upscalerPreference,
    onAppsChanged() {
      server?.appsChanged();
      void upscale().catch(() => {});
      options.onAppsChanged?.();
    },
  });
  const { appHost, desktop } = running;
  host = appHost;

  try {
    await upscale();

    if (options.http) {
      // The App Host closes with the desktop loop, not with the server.
      server = await serveHttp(appHost, {
        ...(options.http.port !== undefined && { port: options.http.port }),
        readOnly: options.readOnly ?? false,
        dispose: async () => {},
      });
      options.onListening?.(server.url);
    }

    const { maxFrames, fixedDt } = options;
    const target = desktop.host.presentationTargets?.get("main");
    let frames = 0;
    const start = performance.now();

    while (!options.signal?.aborted && !desktop.window.closeRequested) {
      if (maxFrames !== undefined && frames >= maxFrames) break;
      const beforePresented = desktop.window.presentedFrames;
      running.frame(fixedDt === undefined ? performance.now() : start + frames * fixedDt * 1000);
      frames++;
      if (options.presentEachFrame && desktop.window.presentedFrames === beforePresented) {
        target?.present?.();
      }
      // Lets protocol answers and HTTP requests in between frames.
      await new Promise<void>((r) => setTimeout(r, 1));
    }
    await desktop.flushPresent();

    return {
      ok: true,
      host: desktop.host.name ?? "desktop",
      adapter,
      frames,
      presentedFrames: desktop.window.presentedFrames,
      uploadedFrames: desktop.window.uploadedFrames,
      rendererName: desktop.window.rendererName,
      upscalerPreference,
      upscalerDiagnostic,
      probe,
      ...(server !== undefined ? { url: server.url } : {}),
    };
  } finally {
    await server?.close();
    await running.close();
  }
}

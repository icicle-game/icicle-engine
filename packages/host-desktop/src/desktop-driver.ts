import {
  createInspectionClient,
  IcicleError,
  type Optional,
  type PresentationTarget,
  type UpscaleQuality,
  type UpscalerKind,
} from "@icicle-engine/core";
import {
  type AppHost,
  type AppHostOptions,
  createAppHost,
  type HttpServing,
  type LaunchInputs,
  serveHttp,
  systemFiles,
} from "@icicle-engine/host-node";
import { systemFontFallback } from "./font-fallback.ts";
import { createInputRouter } from "./input-focus.ts";
import { type DesktopNativeAddon, loadDesktopNativeAddon } from "./native-addon.ts";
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
    Pick<AppHostOptions, "editor" | "onAppsChanged" | "systemFiles"> {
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
    preference === "none" || preference === "wgsl-fsr" || preference === "wgsl-fsr1"
      ? undefined
      : createDesktopNativeUpscaler({ preference, addon });
  const window = createNativeWindow(addon, {
    ...options,
    onCloseRequest: editor && (() => void quit().catch(() => window.control({ action: "close" }))),
  });
  const presenter = editor === undefined ? "main" : "editor";
  const presentationTargets = new Map<string, PresentationTarget>([["main", window.target]]);
  const fontFallback = systemFontFallback();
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
      onAppsChanged() {
        if (appHost) input.retain(new Set(appHost.apps().map((a) => a.appId)));
        options.onAppsChanged?.();
      },
      lend: (appId) => ({
        name: "desktop",
        input: input.input(appId),
        fontFallback,
        ...(upscaler && { upscaler }),
        ...(appId === presenter && { presentationTargets }),
      }),
      nativeWindow: {
        window() {
          const { appId, window: id } = input.focus;
          return { ...window.state(), inputFocus: { appId, window: id } };
        },
        windowControl: (params) => ({ done: window.control(params) }),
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
  } catch (e) {
    window.dispose();
    throw e;
  }
  const host = appHost;
  let clock = 0;
  let last: Optional<number>;

  return {
    appHost: host,
    window,
    frame(now) {
      // The Apps see a clock that advances at most maxStepMs a frame, so a stall Steps by little.
      clock += last === undefined ? 0 : Math.min(maxStepMs, Math.max(0, now - last));
      last = now;
      input.route(window.input.drain());
      const next = frame;
      frame = undefined;
      next?.(clock);
    },
    async close() {
      try {
        await host.close();
      } finally {
        window.dispose();
      }
    },
  };
}

export interface RunDesktopAppOptions extends DesktopAppHostOptions {
  /** Stops automatically after stepping `maxFrames` frames; omit to run until window close. */
  readonly maxFrames?: Optional<number>;
  /** Uses a deterministic fixed timestep (seconds) per frame when provided. */
  readonly fixedDt?: Optional<number>;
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
    const start = performance.now();

    while (!options.signal?.aborted && !window.closeRequested) {
      if (maxFrames !== undefined && frames >= maxFrames) break;
      running.frame(fixedDt === undefined ? performance.now() : start + frames * fixedDt * 1000);
      frames++;
      // Lets protocol answers and HTTP requests in between frames.
      await new Promise<void>((r) => setTimeout(r, 1));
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

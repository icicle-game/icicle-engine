import { once } from "node:events";
import { readFile } from "node:fs/promises";
import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { resolve } from "node:path";
import {
  type AnyPlugin,
  type AppMode,
  addressedInspectionPlugin,
  bakedAssetSource,
  createApp,
  createInspectionClient,
  definePlugin,
  hostMethods,
  IcicleError,
  type JsonObject,
  loadScene,
  noProjectManifestHint,
  type Optional,
  parseDocument,
  projectManifestFile,
  type Scene,
  serveHost,
  serveInspection,
  type UpscaleQuality,
  type UpscalerKind,
  type World,
} from "@icicle-engine/core";
import { fileAssetSource, loadGame, openProject, projectInputs } from "@icicle-engine/host-node";
import { createEndpointFile, localInspectionMiddleware } from "@icicle-engine/node-io";
import { createDesktopHost, type DesktopHostOptions } from "./desktop-host.ts";
import {
  type DesktopUpscalerDiagnostic,
  type DesktopUpscalerProbeSummary,
  diagnoseDesktopUpscaler,
  probeDesktopUpscalers,
} from "./native-upscaler.ts";

export interface RunDesktopAppOptions extends DesktopHostOptions {
  readonly game: AnyPlugin | string;
  readonly scene?: Optional<Scene | string>;
  readonly seed?: Optional<number>;
  readonly mode?: Optional<AppMode>;
  readonly without?: Optional<readonly string[]>;
  readonly configure?: Optional<Readonly<Record<string, JsonObject>>>;
  readonly assets?: Optional<string>;
  readonly baked?: Optional<boolean>;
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
  /** Optional local HTTP Inspection Protocol server (writes `.icicle/endpoint.json` for Projects). */
  readonly http?: Optional<{ readonly port?: Optional<number> }>;
  /** Restricts the Inspection Protocol endpoint to read-only methods. */
  readonly readOnly?: Optional<boolean>;
  /** Optional extra Plugins appended to the App (e.g. the self-hosted GPU Editor workbench). */
  readonly extraPlugins?: Optional<readonly AnyPlugin[]>;
  /**
   * Optional simulation gate evaluated each frame after initial Startup: returning `false` calls
   * `app.redraw()` (Edit Mode: input, UI, transform propagation, and rendering stay live while
   * `Update` and `FixedUpdate` simulation systems remain frozen).
   */
  readonly shouldStepSimulation?: Optional<(world: World) => boolean>;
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
 * Boots an App on the native desktop Host, runs its real-time GLFW event + step + present loop,
 * and optionally exposes the Inspection Protocol over local HTTP (writing `.icicle/endpoint.json`)
 * so the Editor and MCP clients can attach to the running native desktop process.
 */
export async function runDesktopApp(options: RunDesktopAppOptions): Promise<RunDesktopAppResult> {
  const resolved = await projectInputs({
    game: options.game,
    ...(options.scene !== undefined ? { scene: options.scene } : {}),
    ...(options.assets !== undefined ? { assets: options.assets } : {}),
    ...(options.baked !== undefined ? { baked: options.baked } : {}),
    ...(options.root !== undefined ? { root: options.root } : {}),
  });
  const project = typeof options.game === "string" ? await openProject(options.game) : undefined;
  const plugin = await loadGame(resolved.game);
  const loadedScene =
    resolved.scene === undefined
      ? undefined
      : typeof resolved.scene === "string"
        ? parseDocument(await readFile(resolved.scene, "utf8"))
        : resolved.scene;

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
  const desktop = createDesktopHost({
    ...options,
    adapter,
    upscaler: upscalerPreference,
    ...(resolved.root !== undefined ? { root: resolved.root } : {}),
  });

  const assetPlugin = resolved.assets
    ? definePlugin({
        name: resolved.baked ? "icicle.baked" : "icicle.files",
        register: [
          resolved.baked
            ? bakedAssetSource(
                "icicle.baked",
                fileAssetSource("icicle.baked", resolve(resolved.assets)).read,
              )
            : fileAssetSource("icicle.files", resolve(resolved.assets)),
        ],
      })
    : undefined;

  const plugins = [
    addressedInspectionPlugin,
    ...(assetPlugin ? [assetPlugin] : []),
    plugin,
    ...(options.extraPlugins ?? []),
  ];
  const app = createApp({
    plugins,
    host: desktop.host,
    configure: {
      ...options.configure,
      "icicle.app": { ...options.configure?.["icicle.app"], seed: options.seed ?? 0 },
    },
    ...(options.mode !== undefined ? { mode: options.mode } : {}),
    ...(options.without !== undefined ? { without: options.without } : {}),
  });

  let server: Optional<Server>;
  let endpoint: Optional<ReturnType<typeof createEndpointFile>>;
  let url: Optional<string>;

  try {
    await app.start();
    if (loadedScene) loadScene(app.world, loadedScene as never);

    if (
      options.upscaler !== undefined ||
      options.upscaleQuality !== undefined ||
      options.upscaleSharpness !== undefined
    ) {
      const client = createInspectionClient(serveInspection(app));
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
    }

    if (options.http) {
      const readOnly = options.readOnly ?? false;
      const gameName = typeof options.game === "string" ? options.game : options.game.name;
      const hostApi = hostMethods({
        apps: () => [
          {
            appId: "main",
            mode: app.mode,
            game: project ? project.manifest.game : gameName,
            executor: app.registryReport().executor.kind,
            generation: 0,
            instance: app.instance,
            status: "running",
          },
        ],
        project: () => {
          if (project) return project.manifest;
          throw new IcicleError(
            "icicle.bad_state",
            "The App was launched from a Game, not a Project.",
            {
              hint: `Run a Project directory containing ${projectManifestFile}. ${noProjectManifestHint}`,
            },
          );
        },
      });
      const send = serveHost(hostApi, serveInspection(app, { readOnly }), { readOnly });
      const middleware = localInspectionMiddleware({
        apps: () => [{ appId: "main", instance: app.instance }],
        async rpc(appId, body) {
          if (appId !== undefined && appId !== "main") {
            return {
              kind: "error",
              status: 404,
              code: -32001,
              errorKind: "icicle.unknown_name",
              message: `No App "${appId}".`,
              candidates: ["main"],
            };
          }
          return { kind: "response", response: await send(body) };
        },
      });
      server = createServer((req, res) => {
        void middleware(req, res);
      });
      server.listen(options.http.port ?? 15710, "127.0.0.1");
      await once(server, "listening");
      url = `http://127.0.0.1:${(server.address() as AddressInfo).port}/__icicle/rpc`;
      if (project) {
        endpoint = createEndpointFile(project.root);
        await endpoint.write(url, ["main"]);
      }
      options.onListening?.(url);
    }

    const maxFrames = options.maxFrames;
    const fixedDt = options.fixedDt;
    const target = desktop.host.presentationTargets?.get("main");
    let frames = 0;
    let lastTime = performance.now();

    while (!options.signal?.aborted) {
      if (maxFrames !== undefined && frames >= maxFrames) break;
      const polled = desktop.pollEvents();
      if (polled.quit || desktop.window.closeRequested) break;

      const now = performance.now();
      const dt = fixedDt ?? Math.min(0.1, Math.max(1 / 1000, (now - lastTime) / 1000));
      lastTime = now;

      const beforePresented = desktop.window.presentedFrames;
      if (frames === 0 && options.shouldStepSimulation) {
        // Run Startup once with dt=0 so procedural scenes spawn without advancing simulation time.
        app.step(0);
      } else if (options.shouldStepSimulation && !options.shouldStepSimulation(app.world)) {
        app.redraw();
      } else {
        app.step(dt);
      }
      frames++;
      if (options.presentEachFrame && desktop.window.presentedFrames === beforePresented) {
        target?.present?.();
      }

      if (maxFrames === undefined) {
        await new Promise<void>((r) => setTimeout(r, 1));
      }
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
      ...(url !== undefined ? { url } : {}),
    };
  } finally {
    if (server) {
      server.close();
      server.closeAllConnections();
    }
    await endpoint?.close();
    await app.dispose();
    desktop.dispose();
  }
}

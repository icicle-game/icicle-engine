import type { InspectionMethods, Optional } from "@icicle-engine/core/protocol-client";
import type { AppSession } from "./app-session.ts";

type DeviceInfo = InspectionMethods["render.device_info"]["result"];
export type WindowUpscaling =
  InspectionMethods["render.view_info"]["result"]["windows"][number]["upscaling"];

/** What the status bar shows of one App, read over its protocol. */
export interface StatusFeed {
  /** Error and warning log records since the App started. */
  readonly errors: number;
  readonly warnings: number;
  /** The newest error or warning. */
  readonly problem: Optional<string>;
  /** The running batch of Asset loads; none between batches. */
  readonly jobs: Optional<{ readonly done: number; readonly total: number }>;
  /** Frames the GPU completed per second; none when the App does not render. */
  readonly fps: Optional<number>;
  readonly gpu: Optional<{
    readonly name: string;
    readonly tier: string;
    readonly software: boolean;
  }>;
  /** The upscaler of the View on the App's main Window, while one runs. */
  readonly upscaler: Optional<{ readonly backend: string; readonly renderScale: number }>;
  /** The upscaling `render.set_upscaling` last asked of the App's main Window. */
  readonly upscaling: Optional<WindowUpscaling>;
  /** The upscaler asked of the App's main Window that its View renders without, as it is unavailable. */
  readonly missingUpscaler: Optional<string>;
  /** Reads it all again; an App that does not answer a method leaves its item out. */
  pull(): Promise<void>;
}

/** How GPU vendors spell the words of their product names; other words are capitalized. */
const SPELLINGS: Readonly<Record<string, string>> = Object.fromEntries(
  ["NVIDIA", "GeForce", "RTX", "GTX", "AMD", "RX", "XT", "XTX", "UHD", "HD", "ATI", "Xe"].map(
    (w) => [w.toLowerCase(), w],
  ),
);

/**
 * A short name for the adapter. The Node GPU gives the device as a slug (`intel-r-arc-tm-b580-graphics-bmg-g21-`),
 * read here as `Intel Arc B580`; a software adapter is named by its driver (`llvmpipe: Mesa 26.0.8`).
 */
function adapterName({ adapter }: DeviceInfo): string {
  const driver = adapter.description.split(":")[0]?.trim() ?? "";
  if (adapter.fallback || !adapter.device) return driver || adapter.vendor;
  const words = adapter.device
    .split(/[\s-]+/)
    .filter((w) => w && !/^(r|tm|\(r\)|\(tm\))$/i.test(w));
  const end = words.findIndex((w) => /^graphics$/i.test(w));
  return (end < 0 ? words : words.slice(0, end))
    .map(
      (w) =>
        SPELLINGS[w.toLowerCase()] ??
        (/\d/.test(w) ? w.toUpperCase() : w[0]?.toUpperCase() + w.slice(1)),
    )
    .join(" ");
}

/** A feed of `app`; `onChange` hears each pull that changed what it shows. */
export function createStatusFeed(app: AppSession, onChange: () => void = () => {}): StatusFeed {
  const none = () => undefined;
  let cursor = 0;
  /** Counts the Apps that were replaced, so what a pull read of one is dropped. */
  let era = 0;
  let pulling: Optional<Promise<void>>;
  const shown: { -readonly [K in keyof StatusFeed]: StatusFeed[K] } = {
    errors: 0,
    warnings: 0,
    problem: undefined,
    jobs: undefined,
    fps: undefined,
    gpu: undefined,
    upscaler: undefined,
    upscaling: undefined,
    missingUpscaler: undefined,
    pull() {
      pulling ??= read().finally(() => {
        pulling = undefined;
      });
      return pulling;
    },
  };

  async function read(): Promise<void> {
    const before = JSON.stringify(shown);
    const at = era;
    const [log, jobs, frame, views, device] = await Promise.all([
      app.call("log.read", { since: cursor, level: "warn" }),
      app.call("asset.jobs").catch(none),
      app.call("render.frame_stats").catch(none),
      app.call("render.view_info").catch(none),
      app.once("render.device_info").catch(none),
    ]);
    if (at !== era) return;
    cursor = log.cursor;
    for (const record of log.records) {
      if (record.level === "error") shown.errors++;
      else shown.warnings++;
      shown.problem = record.msg;
    }
    const running = jobs ? jobs.importing + jobs.baking : 0;
    shown.jobs = jobs && running > 0 ? { done: jobs.done, total: jobs.done + running } : undefined;
    shown.fps = frame?.completedFps;
    shown.gpu = device && {
      name: adapterName(device),
      tier: frame?.tier ?? device.tier,
      software: device.adapter.fallback,
    };
    const view = views?.views.find((v) => v.window === "main");
    const upscaler = view?.upscaler;
    shown.upscaler = upscaler && {
      backend: upscaler.backend,
      renderScale: upscaler.renderScale,
    };
    shown.upscaling = views?.windows.find((w) => w.id === "main")?.upscaling;
    const { upscaling } = shown;
    shown.missingUpscaler =
      view && upscaling?.enabled && (upscaler?.backend ?? "none") === "none"
        ? upscaling.backend
        : undefined;
    if (JSON.stringify(shown) !== before) onChange();
  }

  // Another App's log is its own.
  app.onReplaced(() => {
    era++;
    cursor = 0;
    shown.errors = 0;
    shown.warnings = 0;
    shown.problem = undefined;
  });
  return shown;
}

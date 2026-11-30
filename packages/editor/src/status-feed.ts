import type {
  InspectionClient,
  InspectionMethods,
  Optional,
} from "@icicle-engine/core/protocol-client";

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
 * A short name for the adapter. Dawn gives the device as a slug (`intel-r-arc-tm-b580-graphics-bmg-g21-`),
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

/** A feed of the App behind `client`; `onChange` hears each pull that changed what it shows. */
export function createStatusFeed(
  client: InspectionClient,
  onChange: () => void = () => {},
): StatusFeed {
  const none = () => undefined;
  let instance: Optional<string>;
  let cursor = 0;
  let device: Optional<DeviceInfo>;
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
    pull() {
      pulling ??= read().finally(() => {
        pulling = undefined;
      });
      return pulling;
    },
  };

  async function read(): Promise<void> {
    const before = JSON.stringify(shown);
    const info = await client.call("app.info");
    if (info.instance !== instance) {
      // Another App took the appId: its log and GPU are its own.
      instance = info.instance;
      cursor = 0;
      device = undefined;
      shown.errors = 0;
      shown.warnings = 0;
      shown.problem = undefined;
    }
    const [log, jobs, frame, views, fresh] = await Promise.all([
      client.call("log.read", { since: cursor, level: "warn" }),
      client.call("asset.jobs").catch(none),
      client.call("render.frame_stats").catch(none),
      client.call("render.view_info").catch(none),
      device ? undefined : client.call("render.device_info").catch(none),
    ]);
    device ??= fresh;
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
    const upscaler = views?.views.find((v) => v.window === "main")?.upscaler;
    shown.upscaler = upscaler && {
      backend: upscaler.backend,
      renderScale: upscaler.renderScale,
    };
    shown.upscaling = views?.windows.find((w) => w.id === "main")?.upscaling;
    if (JSON.stringify(shown) !== before) onChange();
  }

  return shown;
}

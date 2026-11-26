import type { InspectionClient } from "@icicle-engine/core/protocol-client";

type CapabilityTier = "T0" | "T1" | "T2";

/** What the viewport's statistics show of an App; a value is undefined when its call failed or it has none. */
export interface ViewportStats {
  /** Frames whose GPU work completed per second. */
  readonly fps?: number | undefined;
  /** Frames the real-time Driver asked for per second. */
  readonly requestedFps?: number | undefined;
  /** Mean GPU time of a frame, in ms. */
  readonly gpuMs?: number | undefined;
  /** The last Step's wall time over all its Schedules, in ms. */
  readonly cpuMs?: number | undefined;
  readonly draws?: number | undefined;
  readonly entities?: number | undefined;
  /** The active GPU Session's Capability Tier. */
  readonly tier?: CapabilityTier | undefined;
}

/** The fields of `render.frame_stats` read here; the render plugin owns the full type. */
interface FrameStatsRead {
  completedFps: number;
  requestedFps?: number;
  gpuFrameMs?: number;
  tier?: CapabilityTier;
}

/**
 * Reads the App's Frame Stats and perf counters through `client` for `onStats`, then again
 * `intervalMs` after both answered, so rounds never overlap. Failed calls are not reported: they
 * would recur twice a second. Returns a function that stops it.
 */
export function pollStats(
  client: InspectionClient,
  onStats: (stats: ViewportStats) => void,
  intervalMs = 500,
): () => void {
  let stopped = false;
  let timer: ReturnType<typeof setTimeout> | undefined;
  const round = async () => {
    const [frame, perf] = await Promise.all([
      client.call("render.frame_stats", {}).then(
        (r) => r as FrameStatsRead,
        () => undefined,
      ),
      client
        .call("perf.read", { names: ["icicle.entities", "icicle.render.draws"] })
        .catch(() => undefined),
    ]);
    if (stopped) return;
    const schedules = perf?.timings.schedules;
    onStats({
      fps: frame?.completedFps,
      requestedFps: frame?.requestedFps,
      gpuMs: frame?.gpuFrameMs,
      cpuMs: schedules && Object.values(schedules).reduce((sum, ms) => sum + ms, 0),
      draws: perf?.counters["icicle.render.draws"],
      entities: perf?.counters["icicle.entities"],
      tier: frame?.tier,
    });
    timer = setTimeout(round, intervalMs);
  };
  void round();
  return () => {
    stopped = true;
    clearTimeout(timer);
  };
}

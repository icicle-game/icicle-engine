import type { InspectionMethods, Optional } from "@icicle-engine/core";
import type { DesignTokens } from "@icicle-engine/ui";
import { type AppSession, STATS_MS } from "../app-session.ts";
import type { Messages } from "../i18n/en-US/index.ts";

/** The compass at a Viewport picture's bottom right, and how far the chrome stays off the edges. */
export const COMPASS = 64;
export const CHROME_INSET = 8;

/**
 * A paused App at no more frames a second than this counts as idle: printing redraws it, so its
 * few frames may be only those of the texts printed here and on the other picture of it.
 */
const IDLE_FPS = 10;

/** Where the screen messages of a picture go: below the tool groups, above what is at its bottom. */
export function screenLayout(
  t: DesignTokens,
  scale: number,
  window: string,
  bottom = 0,
): InspectionMethods["render.set_screen_layout"]["params"] {
  const top = CHROME_INSET + t.size.toolbar + CHROME_INSET;
  return {
    window,
    scale,
    inset: { top, ...(bottom > 0 && { bottom: bottom + 2 * CHROME_INSET }) },
  };
}

export interface FrameStatsView {
  readonly window: string;
  /** Only the frame rate. */
  readonly short: boolean;
  readonly msg: Messages;
}

/**
 * Prints an App's frame rate, the CPU time of its Steps and its GPU time, each when known, as the
 * screen message `key` of one Window, read at most 4 times a second.
 */
export function createFrameStats(app: AppSession, key: string) {
  const name = `stats:${key}`;
  let at = Number.NEGATIVE_INFINITY;
  let reading = false;
  /** Counts what makes a read under way stale. */
  let turn = 0;
  let since: Optional<number>;
  let cpu: Optional<number>;
  const stop = () => {
    turn++;
    at = Number.NEGATIVE_INFINITY;
  };
  app.onReplaced(() => {
    stop();
    since = cpu = undefined;
  });

  async function text({ short, msg }: FrameStatsView): Promise<Optional<string>> {
    const [read, steps, info] = await Promise.all([
      app.call("render.frame_stats").catch(() => undefined),
      app
        .call("perf.profiles", { ...(since !== undefined && { since }), limit: 120 })
        .catch(() => undefined),
      app.call("app.info").catch(() => undefined),
    ]);
    if (steps) {
      const { profiles } = steps;
      if (profiles.length > 0) cpu = profiles.reduce((n, p) => n + p.wallMs, 0) / profiles.length;
      since = steps.cursor;
    }
    if (!read) return undefined;
    const fps = read.completedFps;
    if (fps === 0 || (info?.paused === true && fps <= IDLE_FPS)) return msg.viewport.statsIdle;
    const lines = [msg.viewport.statsFrame({ fps, ms: 1000 / fps })];
    if (cpu !== undefined && !short) lines.push(msg.viewport.statsCpu({ ms: cpu }));
    if (read.gpuFrameMs !== undefined && !short)
      lines.push(msg.viewport.statsGpu({ ms: read.gpuFrameMs }));
    return lines.join("\n");
  }

  return {
    /** Once a frame while shown. */
    frame(now: number, view: FrameStatsView): void {
      if (reading || now - at < STATS_MS) return;
      at = now;
      reading = true;
      const mine = turn;
      void text(view).then((shown) => {
        reading = false;
        if (mine !== turn || shown === undefined) return;
        const { window } = view;
        app.sync(name, "screen.print", { key, text: shown, duration: null, window });
      });
    },
    /** Once a frame while hidden. */
    hide(): void {
      stop();
      if (app.synced(name)) app.sync(name, "screen.clear", { key });
    },
  };
}

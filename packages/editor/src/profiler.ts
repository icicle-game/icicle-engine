/** The Profiler's data: the target App's Step Profiles and GPU Frame Profiles, frame by frame. */
import {
  IcicleError,
  type JsonObject,
  type StepProfileEntry,
} from "@icicle-engine/core/protocol-client";
import { createEffect } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { type State, state } from "./state.ts";

/** One window frame's GPU times, as `render.gpu_profiles` gives them; the render plugin owns the type. */
export interface GpuFrameProfile {
  readonly step: number;
  readonly ms: number;
  readonly quantized?: true;
  readonly passes?: readonly {
    readonly id: string;
    readonly feature: string;
    readonly view: string;
    readonly startMs: number;
    readonly ms: number;
  }[];
}

export interface ProfiledFrame extends StepProfileEntry {
  readonly gpu?: GpuFrameProfile;
}

export interface Profiler {
  readonly recording: State<boolean>;
  /** Follows the newest frame; selecting another frame turns it off. */
  readonly live: State<boolean>;
  /** Setting it tells the target App; a failure is reported and the switch goes back. */
  readonly passTiming: State<boolean>;
  /** Oldest first, at most 2000, each Step once. */
  frames(): readonly ProfiledFrame[];
  /** The selected Step number: the newest frame while live; undefined once its frame is gone. */
  selected(): number | undefined;
  select(step: number | undefined): void;
  /** Why GPU times are missing for the whole App, or undefined when they can come. */
  gpu(): "none" | "unsupported" | undefined;
  clear(): void;
}

export interface SystemRow {
  readonly system: string;
  readonly schedule: string;
  readonly calls: number;
  readonly totalMs: number;
  readonly averageMs: number;
  readonly maxMs: number;
}

export interface ChromeTrace {
  readonly displayTimeUnit: "ms";
  readonly traceEvents: readonly JsonObject[];
}

// shortcut: 2000 frames, Unity's ceiling; make it a preference if someone needs longer.
const CAPACITY = 2000;

/** `render.*` methods are the render plugin's, which the Editor's types do not see. */
type Subscribe = (
  method: string,
  listener: (result: never) => void,
  params?: JsonObject,
) => Promise<() => void>;

/**
 * Profiles the App `session` gives, the one the viewport shows: a new one clears the history.
 * Call it under a reactive owner: what it watches stops with that owner.
 */
export function profiler(session: () => Session | undefined): Profiler {
  const recording = state(false);
  const live = state(true);
  const timing = state(false);
  const frames = state<readonly ProfiledFrame[]>([]);
  const chosen = state<number | undefined>(undefined);
  const gpu = state<"none" | "unsupported" | undefined>(undefined);
  let target: Session | undefined;
  /** No frame is left to select: the selection follows the newest to come. */
  const clear = () => {
    frames.set([]);
    live.set(true);
  };

  createEffect(() => ({ s: session(), on: recording.get() }), {
    effect: ({ s, on }) => {
      if (s !== target) {
        target = s;
        clear();
        gpu.set(undefined);
      }
      if (!s || !on) return;
      let ended = false;
      const ends: (() => void)[] = [];
      const keep = (end: () => void) => (ended ? end() : ends.push(end));
      const subscribe = s.subscribe as Subscribe;
      void (async () => {
        keep(
          await subscribe(
            "perf.profiles",
            ({ profiles }: { profiles: StepProfileEntry[] }) => {
              if (ended) return;
              const last = frames.get().at(-1)?.step ?? -1;
              const added = profiles.filter((p) => p.step > last);
              if (added.length > 0) frames.set([...frames.get(), ...added].slice(-CAPACITY));
            },
            { spans: true },
          ),
        );
        if (ended) return;
        // After the Step Profiles, so the GPU ones read first find their frames.
        keep(
          await subscribe(
            "render.gpu_profiles",
            (result: { profiles: GpuFrameProfile[]; gpuUnavailable?: "unsupported" }) => {
              if (ended) return;
              if (result.gpuUnavailable) gpu.set(result.gpuUnavailable);
              const next = [...frames.get()];
              for (const profile of result.profiles) {
                const i = next.findLastIndex((f) => f.step === profile.step);
                if (i >= 0) next[i] = { ...next[i], gpu: profile } as ProfiledFrame;
              }
              frames.set(next);
            },
            {},
          ).catch((e) => {
            // An App with no GPU: the Profiler says so instead.
            if (!(e instanceof IcicleError && e.kind === "icicle.bad_state")) throw e;
            gpu.set("none");
            return () => {};
          }),
        );
        // A new App starts with pass timing off.
        if (!ended && timing.get() && gpu.get() === undefined) {
          s.client.call("render.set_pass_timing", { enabled: true }).catch(s.report);
        }
      })().catch(s.report);
      return () => {
        ended = true;
        for (const end of ends.splice(0)) end();
      };
    },
    error: (e) => session()?.report(e as Error),
  });

  const selected = () => (live.get() ? frames.get().at(-1)?.step : chosen.get());
  return {
    recording,
    live,
    passTiming: {
      get: timing.get,
      set(enabled) {
        if (enabled === timing.get()) return;
        timing.set(enabled);
        const s = session();
        s?.client.call("render.set_pass_timing", { enabled }).catch((e) => {
          timing.set(!enabled);
          s.report(e);
        });
      },
    },
    frames: frames.get,
    selected: () => {
      const step = selected();
      return frames.get().some((f) => f.step === step) ? step : undefined;
    },
    select(step) {
      chosen.set(step);
      live.set(false);
    },
    gpu: gpu.get,
    clear,
  };
}

/** A Step's Schedule wall times: Fixed Update, Extract and Render, and every other Schedule. */
export function cpuGroups(entry: StepProfileEntry): {
  fixed: number;
  simulation: number;
  render: number;
} {
  const groups = { fixed: 0, simulation: 0, render: 0 };
  for (const { schedule, wallMs } of entry.schedules) groups[groupOf(schedule)] += wallMs;
  return groups;
}

const groupOf = (schedule: string): "fixed" | "simulation" | "render" =>
  schedule === "icicle.fixedUpdate"
    ? "fixed"
    : schedule === "icicle.extract" || schedule === "icicle.render"
      ? "render"
      : "simulation";

/**
 * Each System's runs over `frames`, by Schedule, most total time first. A run may leave spans on
 * several threads: it counts once, and its time is theirs summed.
 */
export function systemRows(frames: readonly StepProfileEntry[]): SystemRow[] {
  const rows = new Map<string, { system: string; schedule: string; runs: Map<string, number> }>();
  for (const { step, spans = [] } of frames) {
    for (const { system, schedule, iteration, startMs, endMs } of spans) {
      const key = `${schedule}\0${system}`;
      const row = rows.get(key) ?? { system, schedule, runs: new Map<string, number>() };
      rows.set(key, row);
      const run = `${step}\0${iteration}`;
      row.runs.set(run, (row.runs.get(run) ?? 0) + endMs - startMs);
    }
  }
  return [...rows.values()]
    .map(({ system, schedule, runs }) => {
      const times = [...runs.values()];
      const totalMs = times.reduce((sum, ms) => sum + ms, 0);
      return {
        system,
        schedule,
        calls: runs.size,
        totalMs,
        averageMs: totalMs / runs.size,
        maxMs: Math.max(...times),
      };
    })
    .sort((a, b) => b.totalMs - a.totalMs);
}

/** Where a frame's GPU work starts on its Step's clock: where `icicle.render.frame` submitted it. */
function gpuStartMs(frame: StepProfileEntry): number {
  const submit = frame.spans?.find((s) => s.system === "icicle.render.frame" && s.thread === "app");
  return submit?.endMs ?? frame.startMs + frame.wallMs;
}

const GPU_THREAD = 1000;

/** `frames` as Chrome Trace JSON, which Perfetto and chrome://tracing open. */
export function chromeTrace(frames: readonly ProfiledFrame[], app: "edit" | "play"): ChromeTrace {
  const t0 = frames[0]?.startMs ?? 0;
  // To µs from the first frame, rounded to the ns so float noise stays out of the file.
  const us = (ms: number) => Math.round(ms * 1e6) / 1e3;
  const at = (ms: number) => us(ms - t0);
  const workers = [
    ...new Set(
      frames.flatMap((f) => (f.spans ?? []).flatMap((s) => (s.thread === "app" ? [] : [s.thread]))),
    ),
  ].sort((a, b) => a - b);
  const thread = (tid: number, name: string) => ({
    ph: "M",
    pid: 1,
    tid,
    name: "thread_name",
    args: { name },
  });
  const events: JsonObject[] = [
    {
      ph: "M",
      pid: 1,
      name: "process_name",
      args: { name: `icicle ${app === "play" ? "Play" : "Edit"} App` },
    },
    thread(0, "App Thread"),
    ...workers.map((n) => thread(n, `Worker ${n}`)),
    thread(GPU_THREAD, "GPU"),
  ];
  const x = (
    tid: number,
    cat: string,
    name: string,
    ts: number,
    dur: number,
    args: JsonObject,
  ) => ({
    ph: "X",
    pid: 1,
    tid,
    cat,
    name,
    ts,
    dur,
    args,
  });
  for (const f of frames) {
    events.push(x(0, "step", `Step ${f.step}`, at(f.startMs), us(f.wallMs), { frame: f.frame }));
    for (const s of f.spans ?? []) {
      const tid = s.thread === "app" ? 0 : s.thread;
      events.push(
        x(tid, s.schedule, s.system, at(s.startMs), us(s.endMs - s.startMs), {
          iteration: s.iteration,
        }),
      );
    }
    if (!f.gpu) continue;
    const start = gpuStartMs(f);
    events.push(
      x(GPU_THREAD, "gpu", "GPU frame", at(start), us(f.gpu.ms), {
        quantized: f.gpu.quantized === true,
      }),
    );
    for (const p of f.gpu.passes ?? []) {
      events.push(
        x(GPU_THREAD, "gpu", p.id, at(start + p.startMs), us(p.ms), {
          feature: p.feature,
          view: p.view,
        }),
      );
    }
  }
  return { displayTimeUnit: "ms", traceEvents: events };
}

/** The file an exported trace is saved as: its App, and the local time to the second. */
// biome-ignore lint/style/noRestrictedGlobals: a file is named by when the user saved it.
export function traceFileName(app: "edit" | "play", at: Date): string {
  const two = (n: number) => String(n).padStart(2, "0");
  const day = `${at.getFullYear()}${two(at.getMonth() + 1)}${two(at.getDate())}`;
  const time = `${two(at.getHours())}${two(at.getMinutes())}${two(at.getSeconds())}`;
  return `icicle-profile-${app}-${day}-${time}.json`;
}

/** A Timeline track's thread: the App Thread, a Worker by number, or the GPU. */
export type TimelineThread = "app" | number | "gpu";

/** How far the Timeline is zoomed in, 1 to 1000 times, and the ms from the Step's start at its left edge. */
export interface TimelineView {
  readonly zoom: number;
  readonly startMs: number;
}

/** The whole frame across the Timeline's width. */
export const fitView: TimelineView = { zoom: 1, startMs: 0 };

/** A span, the GPU frame or a GPU pass, in px across the Timeline and by row down it. */
export interface TimelineBar {
  readonly row: number;
  readonly x: number;
  readonly width: number;
  readonly group: "fixed" | "simulation" | "render" | "gpu";
  /** A span's System or a pass's id; none for the GPU frame. */
  readonly name: string | undefined;
  /** A span's Schedule or a pass's Render Feature. */
  readonly detail: string | undefined;
  readonly thread: TimelineThread;
  readonly ms: number;
  /** Whether it is wide enough to have its name drawn in it. */
  readonly label: boolean;
}

export interface TimelineLayout {
  /** The App Thread, the Workers that ran in the frame, then the GPU: two rows with passes. */
  readonly tracks: readonly { thread: TimelineThread; row: number; rows: number }[];
  readonly rows: number;
  /** The ms the fitted Timeline spans: the Step, or to the GPU frame's end where that is later. */
  readonly totalMs: number;
  /** Those at least partly within the width. */
  readonly bars: readonly TimelineBar[];
}

/** `frame` laid out over `width` px as `view` shows it. */
export function timelineLayout(
  frame: ProfiledFrame,
  width: number,
  view: TimelineView,
): TimelineLayout {
  const spans = frame.spans ?? [];
  const workers = [...new Set(spans.flatMap((s) => (s.thread === "app" ? [] : [s.thread])))];
  const threads: TimelineThread[] = [
    ...(spans.some((s) => s.thread === "app") ? (["app"] as const) : []),
    ...workers.sort((a, b) => a - b),
  ];
  const tracks = threads.map((thread, row) => ({ thread, row, rows: 1 }));
  const gpuRow = tracks.length;
  const passes = frame.gpu?.passes ?? [];
  const gpuRows = passes.length > 0 ? 2 : 1;
  tracks.push({ thread: "gpu", row: gpuRow, rows: gpuRows });
  const gpuStart = gpuStartMs(frame) - frame.startMs;
  const totalMs = Math.max(frame.wallMs, frame.gpu ? gpuStart + frame.gpu.ms : 0);
  const perMs = (width * view.zoom) / (totalMs || 1);
  const bars: TimelineBar[] = [];
  const add = (
    row: number,
    fromMs: number,
    ms: number,
    bar: Pick<TimelineBar, "group" | "name" | "detail" | "thread">,
  ) => {
    const x = (fromMs - view.startMs) * perMs;
    const w = ms * perMs;
    if (x + w > 0 && x < width) bars.push({ row, x, width: w, ...bar, ms, label: w >= 40 });
  };
  for (const s of spans) {
    add(threads.indexOf(s.thread), s.startMs - frame.startMs, s.endMs - s.startMs, {
      group: groupOf(s.schedule),
      name: s.system,
      detail: s.schedule,
      thread: s.thread,
    });
  }
  if (frame.gpu) {
    const gpu = { group: "gpu", thread: "gpu" } as const;
    add(gpuRow, gpuStart, frame.gpu.ms, { ...gpu, name: undefined, detail: undefined });
    for (const p of passes) {
      add(gpuRow + 1, gpuStart + p.startMs, p.ms, { ...gpu, name: p.id, detail: p.feature });
    }
  }
  return { tracks, rows: gpuRow + gpuRows, totalMs, bars };
}

/** `view` zoomed `by` times about the point `at` px across `width` px, a Timeline of `totalMs`. */
export function zoomView(
  view: TimelineView,
  totalMs: number,
  width: number,
  at: number,
  by: number,
): TimelineView {
  const zoom = Math.min(1000, Math.max(1, view.zoom * by));
  const ms = (px: number, z: number) => (px / width) * (totalMs / z);
  return within({ zoom, startMs: view.startMs + ms(at, view.zoom) - ms(at, zoom) }, totalMs);
}

/** `view` dragged `dx` px across `width` px, a Timeline of `totalMs`. */
export function panView(
  view: TimelineView,
  totalMs: number,
  width: number,
  dx: number,
): TimelineView {
  return within({ ...view, startMs: view.startMs - (dx / width) * (totalMs / view.zoom) }, totalMs);
}

const within = (view: TimelineView, totalMs: number): TimelineView => ({
  zoom: view.zoom,
  startMs: Math.min(Math.max(0, view.startMs), totalMs - totalMs / view.zoom),
});

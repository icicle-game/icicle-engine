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
  for (const { schedule, wallMs } of entry.schedules) {
    if (schedule === "icicle.fixedUpdate") groups.fixed += wallMs;
    else if (schedule === "icicle.extract" || schedule === "icicle.render") groups.render += wallMs;
    else groups.simulation += wallMs;
  }
  return groups;
}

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

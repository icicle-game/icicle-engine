import {
  type InspectionMethods,
  type Nullable,
  type Optional,
  type ScheduleProfile,
  type StepProfileEntry,
  schema,
} from "@icicle-engine/core";
import type { UiColor, UiNode } from "@icicle-engine/ui";
import type { AppSession } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandRegistry } from "../commands/registry.ts";
import { emptyState, iconButton, textStyle } from "../controls/controls.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { Panel } from "../panels.ts";

type GpuFrameProfile = InspectionMethods["render.gpu_profiles"]["result"]["profiles"][number];

const MAX_FRAMES = 120;
const POLL_INTERVAL_MS = 150;

export interface ProfilerFrame {
  readonly step: number;
  readonly cpuMs: number;
  readonly gpuMs: number;
  readonly schedules: readonly ScheduleProfile[];
  readonly gpuPasses: readonly { readonly id: string; readonly ms: number }[];
}

export interface ProfilerOptions {
  readonly world: () => AppSession;
  /** Sessions whose `onReplaced` events reset profiler history (defaults to `world()` as seen). */
  readonly sessions?: readonly AppSession[];
  readonly isOpen: () => boolean;
  readonly rebuild: () => void;
}

export interface ProfilerPanel extends Panel {
  /** Profiler state exposed via `editor.state`. */
  state(): {
    readonly recording: boolean;
    readonly passTiming: boolean;
    readonly frames: number;
    readonly selectedStep: Nullable<number>;
  };
}

/**
 * The Profiler Panel: records CPU Step Profiles (`perf.profiles`) and GPU Frame Profiles
 * (`render.gpu_profiles`), renders a live frame-time bar chart, and breaks down the selected
 * frame by CPU Schedule and GPU Render Pass.
 */
export function createProfiler({
  world,
  sessions,
  isOpen,
  rebuild,
}: ProfilerOptions): ProfilerPanel {
  let recording = true;
  let passTiming = false;
  let gpuUnavailable = false;
  let cpuCursor: Optional<number>;
  let gpuCursor: Optional<number>;
  let lastApp: Optional<AppSession>;
  let lastPollMs = -POLL_INTERVAL_MS;
  let inFlight = false;
  let selectedStep: Optional<number>;
  /** Incremented on every Clear, App replacement, session switch, or `opened()` to drop stale replies. */
  let era = 0;

  const frames: ProfilerFrame[] = [];
  const byStep = new Map<number, ProfilerFrame>();
  const subscribed = new WeakSet<AppSession>();

  function reset(): void {
    era++;
    frames.length = 0;
    byStep.clear();
    cpuCursor = undefined;
    gpuCursor = undefined;
    selectedStep = undefined;
  }

  function ensureSubscribed(session: AppSession): void {
    if (subscribed.has(session)) return;
    subscribed.add(session);
    session.onReplaced(() => {
      if (session === lastApp || session === world()) {
        reset();
        rebuild();
      }
    });
  }

  for (const session of sessions ?? []) ensureSubscribed(session);

  function insertSorted(frame: ProfilerFrame): void {
    const last = frames[frames.length - 1];
    if (!last || frame.step > last.step) {
      frames.push(frame);
      return;
    }
    let lo = 0;
    let hi = frames.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      if ((frames[mid] as ProfilerFrame).step < frame.step) lo = mid + 1;
      else hi = mid;
    }
    frames.splice(lo, 0, frame);
  }

  function mergeEntries(
    cpuEntries: readonly StepProfileEntry[],
    gpuEntries: readonly GpuFrameProfile[],
  ): boolean {
    let changed = false;
    for (const c of cpuEntries) {
      const existing = byStep.get(c.step);
      if (existing) {
        const updated: ProfilerFrame = {
          ...existing,
          cpuMs: c.wallMs,
          schedules: c.schedules,
        };
        byStep.set(c.step, updated);
        const idx = frames.findIndex((f) => f.step === c.step);
        if (idx >= 0) frames[idx] = updated;
      } else {
        const created: ProfilerFrame = {
          step: c.step,
          cpuMs: c.wallMs,
          gpuMs: 0,
          schedules: c.schedules,
          gpuPasses: [],
        };
        byStep.set(c.step, created);
        insertSorted(created);
      }
      changed = true;
    }
    for (const g of gpuEntries) {
      const passes = (g.passes ?? []).map((p) => ({ id: p.id, ms: p.ms }));
      const existing = byStep.get(g.step);
      if (existing) {
        const updated: ProfilerFrame = {
          ...existing,
          gpuMs: g.ms,
          gpuPasses: passes.length > 0 ? passes : existing.gpuPasses,
        };
        byStep.set(g.step, updated);
        const idx = frames.findIndex((f) => f.step === g.step);
        if (idx >= 0) frames[idx] = updated;
      } else {
        const created: ProfilerFrame = {
          step: g.step,
          cpuMs: 0,
          gpuMs: g.ms,
          schedules: [],
          gpuPasses: passes,
        };
        byStep.set(g.step, created);
        insertSorted(created);
      }
      changed = true;
    }
    if (frames.length > MAX_FRAMES) {
      const removed = frames.splice(0, frames.length - MAX_FRAMES);
      for (const r of removed) byStep.delete(r.step);
    }
    if (selectedStep !== undefined && !byStep.has(selectedStep)) {
      selectedStep = undefined;
    }
    return changed;
  }

  async function poll(): Promise<void> {
    if (inFlight || !recording) return;
    const app = world();
    ensureSubscribed(app);
    if (app !== lastApp) {
      lastApp = app;
      reset();
    }
    const at = era;
    inFlight = true;
    try {
      const [cpuRes, gpuRes] = await Promise.all([
        app
          .call("perf.profiles", {
            ...(cpuCursor !== undefined ? { since: cpuCursor } : {}),
            limit: MAX_FRAMES,
          })
          .catch(() => undefined),
        app
          .call("render.gpu_profiles", {
            ...(gpuCursor !== undefined ? { since: gpuCursor } : {}),
            limit: MAX_FRAMES,
          })
          .catch(() => undefined),
      ]);
      if (at !== era) return;
      if (cpuRes) cpuCursor = cpuRes.cursor;
      if (gpuRes) {
        gpuCursor = gpuRes.cursor;
        passTiming = gpuRes.passTiming;
        gpuUnavailable = gpuRes.gpuUnavailable === "unsupported";
      }
      const changed = mergeEntries(cpuRes?.profiles ?? [], gpuRes?.profiles ?? []);
      if (changed) rebuild();
    } finally {
      inFlight = false;
    }
  }

  function setPassTiming(next: boolean): Promise<void> {
    const at = era;
    const prev = passTiming;
    passTiming = next;
    rebuild();
    return world()
      .call("render.set_pass_timing", { enabled: next })
      .then(() => undefined)
      .catch(() => {
        if (at !== era) return;
        passTiming = prev;
        rebuild();
      });
  }

  function togglePassTiming(): void {
    void setPassTiming(!passTiming);
  }

  function barColor(ms: number, ctx: BuildContext): UiColor {
    if (ms > 33.3) return ctx.t.color.status.danger;
    if (ms > 16.6) return ctx.t.color.status.warning;
    return ctx.t.color.accent.base;
  }

  return {
    opened() {
      reset();
      lastApp = undefined;
      lastPollMs = -POLL_INTERVAL_MS;
      rebuild();
    },
    frame(_dt, now) {
      if (!isOpen() || !recording) return;
      if (now - lastPollMs < POLL_INTERVAL_MS) return;
      lastPollMs = now;
      void poll();
    },
    actions(ctx) {
      return [
        iconButton(ctx.t, {
          key: "profiler-record",
          icon: recording ? "pause" : "play",
          tooltip: { title: recording ? ctx.msg.profiler.pause : ctx.msg.profiler.record },
          on: recording,
          onClick: () => {
            recording = !recording;
            rebuild();
          },
        }),
        iconButton(ctx.t, {
          key: "profiler-pass-timing",
          icon: "profiler",
          tooltip: { title: ctx.msg.profiler.passTiming },
          on: passTiming,
          onClick: togglePassTiming,
        }),
        iconButton(ctx.t, {
          key: "profiler-clear",
          icon: "delete",
          tooltip: { title: ctx.msg.profiler.clear },
          onClick: () => {
            reset();
            rebuild();
          },
        }),
      ];
    },
    build(ctx) {
      const { t } = ctx;
      if (frames.length === 0) {
        return emptyState(ctx, "profiler-empty", ctx.msg.profiler.empty);
      }

      const active =
        (selectedStep !== undefined ? byStep.get(selectedStep) : undefined) ??
        (frames[frames.length - 1] as ProfilerFrame);
      const totalMs = Math.max(active.cpuMs, active.gpuMs, 0.01);
      const fps = Math.min(9999, 1000 / totalMs).toFixed(0);
      const maxBarMs = Math.max(33.3, ...frames.map((f) => Math.max(f.cpuMs, f.gpuMs)));

      const bars: UiNode[] = frames.map((f) => {
        const ms = Math.max(f.cpuMs, f.gpuMs);
        const h = Math.max(3, Math.min(64, Math.round((ms / maxBarMs) * 64)));
        const selected = f.step === active.step;
        return {
          key: `bar-${f.step}`,
          role: "button",
          name: ctx.msg.profiler.stepLabel({ step: f.step }),
          style: {
            width: 5,
            height: h,
            flexShrink: 0,
            background: selected ? t.color.text.primary : barColor(ms, ctx),
            radius: 1,
          },
          onClick: () => {
            selectedStep = f.step;
            rebuild();
          },
        };
      });

      const cpuRows: UiNode[] = active.schedules.map((s) => ({
        key: `cpu-${s.schedule}`,
        style: {
          direction: "row",
          justifyContent: "space-between",
          padding: [2, 6, 2, 6],
        },
        children: [
          {
            key: "name",
            style: { color: t.color.text.primary },
            text: verbatim({ content: s.schedule, style: textStyle(t.type.mono) }),
          },
          {
            key: "ms",
            style: { color: t.color.text.secondary },
            text: verbatim({ content: `${s.wallMs.toFixed(2)} ms`, style: textStyle(t.type.mono) }),
          },
        ],
      }));

      const gpuRows: UiNode[] = gpuUnavailable
        ? [
            {
              key: "gpu-unavail",
              style: { padding: [4, 6, 4, 6], color: t.color.text.secondary },
              text: { content: ctx.msg.profiler.gpuUnavailable, style: textStyle(t.type.caption) },
            },
          ]
        : active.gpuPasses.length === 0
          ? [
              {
                key: "gpu-hint",
                style: { padding: [4, 6, 4, 6], color: t.color.text.secondary },
                text: { content: ctx.msg.profiler.passTimingOff, style: textStyle(t.type.caption) },
              },
            ]
          : active.gpuPasses.map((p) => ({
              key: `gpu-${p.id}`,
              style: {
                direction: "row",
                justifyContent: "space-between",
                padding: [2, 6, 2, 6],
              },
              children: [
                {
                  key: "name",
                  style: { color: t.color.text.primary },
                  text: verbatim({ content: p.id, style: textStyle(t.type.mono) }),
                },
                {
                  key: "ms",
                  style: { color: t.color.text.secondary },
                  text: verbatim({
                    content: `${p.ms.toFixed(2)} ms`,
                    style: textStyle(t.type.mono),
                  }),
                },
              ],
            }));

      return {
        key: "profiler-root",
        style: {
          flexGrow: 1,
          direction: "column",
          gap: t.space[2],
          padding: t.space[2],
          overflow: "clip",
        },
        children: [
          {
            key: "profiler-summary",
            style: { direction: "row", justifyContent: "space-between", alignItems: "center" },
            children: [
              {
                key: "step",
                style: { color: t.color.text.primary },
                text: {
                  content: ctx.msg.profiler.stepLabel({ step: active.step }),
                  style: textStyle(t.type.body),
                },
              },
              {
                key: "metrics",
                style: { color: t.color.text.secondary },
                text: {
                  content: ctx.msg.profiler.summary({
                    fps,
                    cpu: active.cpuMs.toFixed(2),
                    gpu: active.gpuMs.toFixed(2),
                  }),
                  style: textStyle(t.type.mono),
                },
              },
            ],
          },
          {
            key: "profiler-bars",
            style: {
              direction: "row",
              alignItems: "end",
              height: 68,
              gap: 1,
              padding: [2, 4, 2, 4],
              background: t.color.surface.input,
              radius: t.radius.sm,
              overflow: "clip",
            },
            children: bars,
          },
          {
            key: "profiler-details",
            style: { flexGrow: 1, direction: "row", gap: t.space[3], overflow: "scroll" },
            children: [
              {
                key: "cpu-col",
                style: { flexGrow: 1, direction: "column", gap: 2 },
                children: [
                  {
                    key: "cpu-head",
                    style: { color: t.color.text.secondary },
                    text: {
                      content: ctx.msg.profiler.cpuSchedules,
                      style: textStyle(t.type.caption),
                    },
                  },
                  ...cpuRows,
                ],
              },
              {
                key: "gpu-col",
                style: { flexGrow: 1, direction: "column", gap: 2 },
                children: [
                  {
                    key: "gpu-head",
                    style: { color: t.color.text.secondary },
                    text: { content: ctx.msg.profiler.gpuPasses, style: textStyle(t.type.caption) },
                  },
                  ...gpuRows,
                ],
              },
            ],
          },
        ],
      };
    },
    state() {
      return {
        recording,
        passTiming,
        frames: frames.length,
        selectedStep: selectedStep ?? null,
      };
    },
    register(commands: CommandRegistry) {
      commands.register({
        id: "profiler.toggle-record",
        title: (m) => m.profiler.toggleRecord,
        icon: "play",
        params: schema.object({ recording: schema.optional(schema.boolean()) }),
        checked: () => recording,
        run(_ctx, args: { recording?: Optional<boolean> } = {}) {
          recording = args.recording ?? !recording;
          rebuild();
        },
      });
      commands.register({
        id: "profiler.toggle-pass-timing",
        title: (m) => m.profiler.passTiming,
        icon: "profiler",
        params: schema.object({ enabled: schema.optional(schema.boolean()) }),
        checked: () => passTiming,
        async run(_ctx, args: { enabled?: Optional<boolean> } = {}) {
          await setPassTiming(args.enabled ?? !passTiming);
        },
      });
      commands.register({
        id: "profiler.clear",
        title: (m) => m.profiler.clear,
        icon: "delete",
        run() {
          reset();
          rebuild();
        },
      });
      commands.register({
        id: "profiler.select-step",
        title: (m) => m.profiler.selectStep,
        palette: false,
        params: schema.object({ step: schema.optional(schema.integer(0)) }),
        run(_ctx, args: { step?: Optional<number> } = {}) {
          if (args.step !== undefined && !byStep.has(args.step)) {
            throw new Error(`No recorded profiler frame for step ${args.step}.`);
          }
          selectedStep = args.step;
          rebuild();
        },
      });
    },
  };
}

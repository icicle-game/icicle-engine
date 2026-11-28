import type { Entity, Optional } from "@icicle-engine/core";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiNode } from "./ui-tree.ts";

export interface TimelineKeyframe {
  readonly time: number;
  readonly translation: readonly [number, number, number];
  readonly scale: readonly [number, number, number];
}

export interface TimelineTrack {
  readonly entity: Entity;
  readonly keyframes: TimelineKeyframe[];
}

export interface TimelineState {
  time: number;
  duration: number;
  playing: boolean;
  loop: boolean;
  tracks: TimelineTrack[];
}

export function createTimelineState(duration = 5.0): TimelineState {
  return {
    time: 0,
    duration,
    playing: false,
    loop: true,
    tracks: [],
  };
}

/** Records or replaces a keyframe at `time` for `entity`, keeping keyframes sorted by time. */
export function recordKeyframe(
  state: TimelineState,
  entity: Entity,
  time: number,
  translation: readonly [number, number, number],
  scale: readonly [number, number, number],
): void {
  let track = state.tracks.find((t) => t.entity === entity);
  if (!track) {
    track = { entity, keyframes: [] };
    state.tracks.push(track);
  }
  const snapped = Number(Math.max(0, Math.min(state.duration, time)).toFixed(2));
  const existingIdx = track.keyframes.findIndex((k) => Math.abs(k.time - snapped) < 0.02);
  const kf: TimelineKeyframe = {
    time: snapped,
    translation: [translation[0], translation[1], translation[2]],
    scale: [scale[0], scale[1], scale[2]],
  };
  if (existingIdx >= 0) {
    track.keyframes[existingIdx] = kf;
  } else {
    track.keyframes.push(kf);
    track.keyframes.sort((a, b) => a.time - b.time);
  }
}

/** Evaluates linear keyframe interpolation at `time` for `track`. */
export function evaluateTimelineTrack(
  track: TimelineTrack,
  time: number,
): Optional<{
  readonly translation: readonly [number, number, number];
  readonly scale: readonly [number, number, number];
}> {
  const kfs = track.keyframes;
  if (kfs.length === 0) return undefined;
  const first = kfs[0] as TimelineKeyframe;
  if (kfs.length === 1 || time <= first.time) {
    return { translation: first.translation, scale: first.scale };
  }
  const last = kfs[kfs.length - 1] as TimelineKeyframe;
  if (time >= last.time) {
    return { translation: last.translation, scale: last.scale };
  }
  for (let i = 0; i < kfs.length - 1; i++) {
    const a = kfs[i] as TimelineKeyframe;
    const b = kfs[i + 1] as TimelineKeyframe;
    if (time >= a.time && time <= b.time) {
      const span = Math.max(1e-5, b.time - a.time);
      const t = (time - a.time) / span;
      return {
        translation: [
          a.translation[0] + (b.translation[0] - a.translation[0]) * t,
          a.translation[1] + (b.translation[1] - a.translation[1]) * t,
          a.translation[2] + (b.translation[2] - a.translation[2]) * t,
        ],
        scale: [
          a.scale[0] + (b.scale[0] - a.scale[0]) * t,
          a.scale[1] + (b.scale[1] - a.scale[1]) * t,
          a.scale[2] + (b.scale[2] - a.scale[2]) * t,
        ],
      };
    }
  }
  return { translation: last.translation, scale: last.scale };
}

/** Builds the GPU-rendered Timeline sequencer panel with transport controls, ruler scrubber, and keyframe diamonds. */
export function buildTimelinePanelUi(options: {
  readonly state: TimelineState;
  readonly rect: LayoutRect;
  readonly canRecordKey: boolean;
  readonly onScrub: (nextTime: number) => void;
  readonly onTogglePlay: () => void;
  readonly onStop: () => void;
  readonly onRecordKey: () => void;
  readonly theme?: Optional<UiTheme>;
}): readonly UiNode[] {
  const theme = options.theme ?? darkEditorTheme;
  const { state, rect } = options;
  const labelW = 110;
  const rulerW = Math.max(80, rect.width - labelW - 16);
  const playheadX = Math.round((state.time / Math.max(0.1, state.duration)) * rulerW);

  const toolbar: UiNode = {
    id: "timeline-toolbar",
    kind: "box",
    style: {
      width: rect.width,
      height: 28,
      padding: [3, 8],
      gap: 6,
      flexDirection: "row",
      alignItems: "center",
      backgroundColor: theme.bgSurfaceAlt,
    },
    children: [
      {
        id: "timeline-btn-play",
        kind: "button",
        text: state.playing ? "Pause" : "Play",
        style: {
          height: 20,
          padding: [2, 8],
          borderRadius: theme.radiusSm,
          backgroundColor: state.playing ? theme.success : theme.bgSurface,
          hoverBackgroundColor: theme.accentHover,
          color: theme.textPrimary,
          fontSize: theme.fontSizeSm,
        },
        onClick: options.onTogglePlay,
      },
      {
        id: "timeline-btn-stop",
        kind: "button",
        text: "Stop",
        style: {
          height: 20,
          padding: [2, 8],
          borderRadius: theme.radiusSm,
          backgroundColor: theme.bgSurface,
          hoverBackgroundColor: theme.bgHover,
          color: theme.textPrimary,
          fontSize: theme.fontSizeSm,
        },
        onClick: options.onStop,
      },
      {
        id: "timeline-btn-key",
        kind: "button",
        text: "+ Keyframe",
        disabled: !options.canRecordKey,
        style: {
          height: 20,
          padding: [2, 8],
          borderRadius: theme.radiusSm,
          backgroundColor: theme.accent,
          hoverBackgroundColor: theme.accentHover,
          color: theme.textPrimary,
          fontSize: theme.fontSizeSm,
        },
        onClick: options.onRecordKey,
      },
      {
        id: "timeline-time-label",
        kind: "text",
        text: `${state.time.toFixed(2)}s / ${state.duration.toFixed(1)}s | Tracks: ${state.tracks.length}`,
        style: { fontSize: theme.fontSizeSm, color: theme.textSecondary },
      },
    ],
  };

  const ruler: UiNode = {
    id: "timeline-ruler-row",
    kind: "box",
    style: {
      width: rect.width,
      height: 22,
      flexDirection: "row",
      alignItems: "center",
      backgroundColor: theme.bgHeader,
      borderColor: theme.borderSubtle,
      borderWidth: 1,
    },
    children: [
      {
        id: "timeline-ruler-corner",
        kind: "text",
        text: "Track",
        style: {
          width: labelW,
          padding: [2, 8],
          fontSize: theme.fontSizeSm,
          color: theme.textMuted,
        },
      },
      {
        id: "timeline-scrubber",
        kind: "box",
        interactive: true,
        style: {
          position: "relative",
          width: rulerW,
          height: 20,
          backgroundColor: theme.bgInput,
          cursor: "ew-resize",
        },
        onPointerDown: (ev) => {
          const relX = ev.x - (rect.x + labelW);
          options.onScrub(Math.max(0, Math.min(state.duration, (relX / rulerW) * state.duration)));
        },
        onDrag: (ev) => {
          const relX = ev.x - (rect.x + labelW);
          options.onScrub(Math.max(0, Math.min(state.duration, (relX / rulerW) * state.duration)));
        },
        children: [
          {
            id: "timeline-playhead",
            kind: "box",
            style: {
              position: "absolute",
              left: Math.max(0, Math.min(rulerW - 4, playheadX)),
              top: 0,
              width: 3,
              height: 20,
              backgroundColor: theme.danger,
            },
          },
        ],
      },
    ],
  };

  const trackRows: UiNode[] = state.tracks.slice(0, 6).map((track) => ({
    id: `timeline-track-${track.entity}`,
    kind: "box",
    style: {
      width: rect.width,
      height: 22,
      flexDirection: "row",
      alignItems: "center",
      borderColor: theme.borderSubtle,
      borderWidth: 1,
    },
    children: [
      {
        id: `timeline-track-lbl-${track.entity}`,
        kind: "text",
        text: `Entity #${track.entity}`,
        style: {
          width: labelW,
          padding: [2, 8],
          fontSize: theme.fontSizeSm,
          color: theme.textSecondary,
        },
      },
      {
        id: `timeline-track-lane-${track.entity}`,
        kind: "box",
        style: { position: "relative", width: rulerW, height: 20, backgroundColor: theme.bgPanel },
        children: track.keyframes.map((kf, idx) => ({
          id: `timeline-kf-${track.entity}-${idx}`,
          kind: "box",
          style: {
            position: "absolute",
            left: Math.round((kf.time / Math.max(0.1, state.duration)) * rulerW) - 4,
            top: 6,
            width: 8,
            height: 8,
            borderRadius: 2,
            backgroundColor: theme.warning,
          },
        })),
      },
    ],
  }));

  return [toolbar, ruler, ...trackRows];
}

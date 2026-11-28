import type { Entity, Optional } from "@icicle-engine/core";
import { buildIcon } from "./icons.ts";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, type UiTheme } from "./theme.ts";
import type { UiNode, UiVectorStroke } from "./ui-tree.ts";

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

/** Builds the studio Timeline sequencer panel with vector transport controls, ruler ticks, and diamond keyframes. */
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
  const labelW = 128;
  const rulerW = Math.max(100, rect.width - labelW - 12);
  const playheadX = Math.round((state.time / Math.max(0.1, state.duration)) * rulerW);

  // Subtle vector second/sub-second ruler ticks.
  const tickStrokes: UiVectorStroke[] = [];
  const totalTicks = Math.max(5, Math.round(state.duration * 4));
  for (let i = 0; i <= totalTicks; i++) {
    const tx = Math.round((i / totalTicks) * rulerW);
    const major = i % 4 === 0;
    tickStrokes.push({
      points: [
        [tx, major ? 6 : 14],
        [tx, 22],
      ],
      width: 1,
      color: major ? theme.border : theme.borderSubtle,
    });
  }

  const toolbar: UiNode = {
    id: "timeline-toolbar",
    kind: "box",
    style: {
      position: "relative",
      width: rect.width,
      height: 28,
      padding: [0, 8],
      gap: 6,
      flexDirection: "row",
      alignItems: "center",
      backgroundColor: theme.bgHeader,
    },
    children: [
      {
        id: "timeline-toolbar-sep",
        kind: "box",
        style: {
          position: "absolute",
          left: 0,
          bottom: 0,
          width: "100%",
          height: 1,
          backgroundColor: theme.border,
        },
      },
      {
        id: "timeline-btn-play",
        kind: "button",
        tooltip: {
          title: state.playing ? "暂停时间轴" : "播放时间轴",
          description: "按关键帧插值驱动已录制实体的 Transform 动画预览。",
        },
        style: {
          height: 22,
          padding: [0, 8],
          gap: 5,
          flexDirection: "row",
          alignItems: "center",
          borderRadius: theme.radiusSm,
          backgroundColor: state.playing ? theme.success : theme.bgSurface,
          hoverBackgroundColor: theme.bgHover,
        },
        children: [
          buildIcon(
            "timeline-ic-play",
            state.playing ? "pause" : "play",
            state.playing ? [1, 1, 1, 1] : theme.textPrimary,
            11,
          ),
          {
            id: "timeline-lbl-play",
            kind: "text",
            text: state.playing ? "Pause" : "Play",
            style: {
              fontSize: theme.fontSizeSm - 1,
              color: state.playing ? [1, 1, 1, 1] : theme.textPrimary,
            },
          },
        ],
        onClick: options.onTogglePlay,
      },
      {
        id: "timeline-btn-stop",
        kind: "button",
        tooltip: {
          title: "停止并归零",
          description: "停止动画播放并将播放头重置到 0.00s。",
        },
        style: {
          width: 24,
          height: 22,
          alignItems: "center",
          justifyContent: "center",
          borderRadius: theme.radiusSm,
          backgroundColor: theme.bgSurface,
          hoverBackgroundColor: theme.bgHover,
        },
        children: [buildIcon("timeline-ic-stop", "stop", theme.textSecondary, 11)],
        onClick: options.onStop,
      },
      {
        id: "timeline-btn-key",
        kind: "button",
        disabled: !options.canRecordKey,
        tooltip: {
          title: "记录关键帧",
          description: options.canRecordKey
            ? "在当前时间点为选中实体记录位置与缩放关键帧。"
            : "请先在 Hierarchy 中选择一个带 Transform 的实体。",
        },
        style: {
          height: 22,
          padding: [0, 9],
          gap: 5,
          flexDirection: "row",
          alignItems: "center",
          borderRadius: theme.radiusSm,
          backgroundColor: options.canRecordKey ? theme.accent : theme.bgSurface,
          hoverBackgroundColor: theme.accentHover,
          opacity: options.canRecordKey ? 1 : 0.45,
        },
        children: [
          buildIcon(
            "timeline-ic-key",
            "plus",
            options.canRecordKey ? [1, 1, 1, 1] : theme.textMuted,
            11,
          ),
          {
            id: "timeline-lbl-key",
            kind: "text",
            text: "Key",
            style: {
              fontSize: theme.fontSizeSm - 1,
              color: options.canRecordKey ? [1, 1, 1, 1] : theme.textMuted,
            },
          },
        ],
        onClick: options.onRecordKey,
      },
      {
        id: "timeline-time-label",
        kind: "text",
        text: `${state.time.toFixed(2)}s / ${state.duration.toFixed(1)}s  ·  ${state.tracks.length} tracks`,
        style: {
          fontSize: theme.fontSizeSm - 1,
          fontFamily: "mono",
          color: theme.textSecondary,
          margin: [0, 0, 0, 8],
        },
      },
    ],
  };

  const ruler: UiNode = {
    id: "timeline-ruler-row",
    kind: "box",
    style: {
      position: "relative",
      width: rect.width,
      height: 24,
      flexDirection: "row",
      alignItems: "center",
      backgroundColor: theme.bgSubtle,
    },
    children: [
      {
        id: "timeline-ruler-sep",
        kind: "box",
        style: {
          position: "absolute",
          left: 0,
          bottom: 0,
          width: "100%",
          height: 1,
          backgroundColor: theme.border,
        },
      },
      {
        id: "timeline-ruler-corner",
        kind: "text",
        text: "Track",
        tooltip: {
          title: "动画轨道",
          description: "列出当前包含关键帧的实体轨道；在右侧时间尺上拖拽可实时预览。",
        },
        style: {
          width: labelW,
          padding: [0, 10],
          fontSize: theme.fontSizeXs,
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
          height: 22,
          backgroundColor: theme.bgInput,
          cursor: "ew-resize",
        },
        vectorPaths: tickStrokes,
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
              left: Math.max(0, Math.min(rulerW - 3, playheadX)),
              top: 0,
              width: 2.5,
              height: 22,
              backgroundColor: theme.warning,
            },
          },
        ],
      },
    ],
  };

  const trackRows: UiNode[] = state.tracks.slice(0, 6).map((track, idx) => ({
    id: `timeline-track-${track.entity}`,
    kind: "box",
    style: {
      width: rect.width,
      height: 24,
      flexDirection: "row",
      alignItems: "center",
      backgroundColor: idx % 2 === 1 ? theme.bgSurfaceAlt : [0, 0, 0, 0],
    },
    children: [
      {
        id: `timeline-track-lbl-${track.entity}`,
        kind: "text",
        text: `Entity #${track.entity}`,
        style: {
          width: labelW,
          padding: [0, 10],
          fontSize: theme.fontSizeSm - 1,
          fontFamily: "mono",
          color: theme.textSecondary,
        },
      },
      {
        id: `timeline-track-lane-${track.entity}`,
        kind: "box",
        style: { position: "relative", width: rulerW, height: 22, backgroundColor: theme.bgPanel },
        children: [
          {
            id: `timeline-track-needle-${track.entity}`,
            kind: "box",
            style: {
              position: "absolute",
              left: Math.max(0, Math.min(rulerW - 2, playheadX)),
              top: 0,
              width: 1.5,
              height: 22,
              backgroundColor: [theme.warning[0], theme.warning[1], theme.warning[2], 0.45],
            },
          },
          ...track.keyframes.map((kf, kfIdx) => ({
            id: `timeline-kf-${track.entity}-${kfIdx}`,
            kind: "box" as const,
            style: {
              position: "absolute" as const,
              left: Math.round((kf.time / Math.max(0.1, state.duration)) * rulerW) - 4,
              top: 7,
              width: 8,
              height: 8,
              borderRadius: 4,
              backgroundColor: theme.warning,
              borderColor: theme.bgCanvas,
              borderWidth: 1,
            },
          })),
        ],
      },
    ],
  }));

  return [toolbar, ruler, ...trackRows];
}

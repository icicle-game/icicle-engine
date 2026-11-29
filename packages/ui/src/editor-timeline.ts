import type { Entity, Optional } from "@icicle-engine/core";
import { buildIcon } from "./icons.ts";
import type { LayoutRect } from "./layout.ts";
import { type DesignTokens, stateColor } from "./tokens/tokens.ts";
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
  readonly t: DesignTokens;
}): readonly UiNode[] {
  const { t } = options;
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
      color: major ? t.color.text.tertiary : t.color.border.default,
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
      backgroundColor: t.color.surface.app,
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
          backgroundColor: t.color.border.default,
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
          borderRadius: t.radius.sm,
          backgroundColor: state.playing ? t.color.status.successMuted : t.color.surface.raised,
          hoverBackgroundColor: stateColor(
            state.playing ? t.color.status.successMuted : t.color.surface.raised,
            "hover",
            t,
          ),
        },
        children: [
          buildIcon(
            "timeline-ic-play",
            state.playing ? "pause" : "play",
            state.playing ? t.color.status.success : t.color.text.primary,
            11,
          ),
          {
            id: "timeline-lbl-play",
            kind: "text",
            text: state.playing ? "Pause" : "Play",
            style: {
              fontSize: t.type.body.fontSize,
              color: state.playing ? t.color.status.success : t.color.text.primary,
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
          borderRadius: t.radius.sm,
          backgroundColor: t.color.surface.raised,
          hoverBackgroundColor: stateColor(t.color.surface.raised, "hover", t),
        },
        children: [buildIcon("timeline-ic-stop", "stop", t.color.text.secondary, 11)],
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
          borderRadius: t.radius.sm,
          backgroundColor: options.canRecordKey ? t.color.accent.solid : t.color.surface.raised,
          hoverBackgroundColor: stateColor(t.color.accent.solid, "hover", t),
          opacity: options.canRecordKey ? 1 : 0.45,
        },
        children: [
          buildIcon(
            "timeline-ic-key",
            "plus",
            options.canRecordKey ? t.color.text.onAccent : t.color.text.tertiary,
            11,
          ),
          {
            id: "timeline-lbl-key",
            kind: "text",
            text: "Key",
            style: {
              fontSize: t.type.body.fontSize,
              color: options.canRecordKey ? t.color.text.onAccent : t.color.text.tertiary,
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
          fontSize: t.type.body.fontSize,
          fontFamily: "mono",
          color: t.color.text.secondary,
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
      backgroundColor: t.color.surface.input,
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
          backgroundColor: t.color.border.default,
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
          fontSize: t.type.caption.fontSize,
          color: t.color.text.tertiary,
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
          backgroundColor: t.color.surface.input,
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
              backgroundColor: t.color.status.warning,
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
      backgroundColor: idx % 2 === 1 ? t.color.surface.raised : [0, 0, 0, 0],
    },
    children: [
      {
        id: `timeline-track-lbl-${track.entity}`,
        kind: "text",
        text: `Entity #${track.entity}`,
        style: {
          width: labelW,
          padding: [0, 10],
          fontSize: t.type.body.fontSize,
          fontFamily: "mono",
          color: t.color.text.secondary,
        },
      },
      {
        id: `timeline-track-lane-${track.entity}`,
        kind: "box",
        style: {
          position: "relative",
          width: rulerW,
          height: 22,
          backgroundColor: t.color.surface.panel,
        },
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
              backgroundColor: [
                t.color.status.warning[0],
                t.color.status.warning[1],
                t.color.status.warning[2],
                0.45,
              ],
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
              borderRadius: t.radius.sm,
              backgroundColor: t.color.status.warning,
              borderColor: t.color.surface.app,
              borderWidth: 1,
            },
          })),
        ],
      },
    ],
  }));

  return [toolbar, ruler, ...trackRows];
}

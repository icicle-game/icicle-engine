import type { JsonValue, Optional } from "@icicle-engine/core";
import { icon, type UiColor, type UiNode, type UiText } from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { verbatim } from "./i18n/pseudo.ts";
import type { EditorState } from "./protocol.ts";
import type { StatusFeed } from "./status-feed.ts";

/** The items of the status bar, left to right. */
export type StatusItemKey =
  | "play"
  | "message"
  | "counts"
  | "jobs"
  | "selection"
  | "frame"
  | "gpu"
  | "upscaler"
  | "uiScale";

/** What a status bar too narrow for every item hides, first to last; the rest always show. */
const HIDE_ORDER: readonly StatusItemKey[] = ["uiScale", "upscaler", "gpu", "jobs"];

/** The items that fit in `available` logical pixels with `gap` between each two, in their order. */
export function shownStatusItems(
  items: readonly { readonly key: StatusItemKey; readonly width: number }[],
  available: number,
  gap: number,
): StatusItemKey[] {
  let shown = [...items];
  const need = () => shown.reduce((sum, i) => sum + i.width, 0) + gap * (shown.length - 1);
  for (const key of HIDE_ORDER) {
    if (need() <= available) break;
    shown = shown.filter((i) => i.key !== key);
  }
  return shown.map((i) => i.key);
}

/** What the status bar shows. */
export interface StatusBarView {
  readonly play: EditorState["play"];
  /** The status receipt, while it shows or fades out. */
  readonly receipt: Optional<{
    /** New for each receipt, so each one fades in. */
    readonly id: number;
    readonly text: (msg: Messages) => string;
    readonly leaving: boolean;
  }>;
  readonly feed: Omit<StatusFeed, "pull">;
  readonly selected: number;
  readonly entities: number;
  readonly uiScale: number;
  /** Runs an Editor Command, as a click on an item does. */
  readonly run: (id: string, args?: JsonValue) => void;
}

/** How text measures, and the status bar's width, so a narrow bar hides the items that do not fit. */
export interface StatusBarFit {
  readonly width: number;
  readonly measure: (text: UiText) => number;
}

/** The upscaler backends by product name. */
export const UPSCALERS: Readonly<Record<string, string>> = {
  "wgsl-fsr1": "FSR1",
  "wgsl-fsr": "FSR",
  dlss: "DLSS",
  fsr3: "FSR3",
  fsr4: "FSR4",
  xess: "XeSS",
  directsr: "DirectSR",
  metalfx: "MetalFX",
};

const PAD = 12;
const GAP = 16;
/** Between a dot or icon and its text. */
const LEAD_GAP = 6;
const DOT = 6;
const ICON = 12;
/** The width the message keeps before items on the right hide; past it, it is cut short. */
const MESSAGE_MIN = 160;

/** The 24 px bar under the Dock: Play state, message and counts on the left, the rest on the right. */
export function statusBar(
  ctx: BuildContext,
  view: StatusBarView,
  fit?: Optional<StatusBarFit>,
): UiNode {
  const { t, msg } = ctx;
  const measure = fit?.measure ?? (() => 0);
  const text = (content: string): UiText => ({
    content,
    style: {
      family: "ui",
      size: t.type.caption.fontSize,
      lineHeight: t.type.caption.lineHeight,
      features: ["tnum"],
    },
  });
  const label = (key: string, shown: UiText): UiNode => ({ key, text: shown });
  const button = (command: string, args?: JsonValue) => ({
    role: "button" as const,
    onClick: () => view.run(command, args),
    variants: { hover: { background: t.color.state.hover } },
  });
  const item = (key: string, extra: UiNode): UiNode => ({
    key,
    ...extra,
    ...(extra.tooltip && { tooltip: { ...extra.tooltip, placement: "top" } }),
    style: {
      flexDirection: "row",
      alignItems: "center",
      flexShrink: 0,
      gap: LEAD_GAP,
      height: 20,
      // The hover overlay reaches past the text without moving it.
      padding: [0, 4],
      margin: [0, -4],
      radius: t.radius.sm,
      ...extra.style,
    },
  });
  const items: { key: StatusItemKey; width: number; node: UiNode }[] = [];

  // 1. Play state
  const play = {
    stopped: { title: msg.shell.playStateEdit, dot: undefined, color: t.color.text.tertiary },
    running: { title: msg.shell.playStatePlaying, dot: t.color.play.running, color: undefined },
    paused: { title: msg.shell.playStatePaused, dot: t.color.play.paused, color: undefined },
  }[view.play];
  const playText = text(play.title);
  items.push({
    key: "play",
    width: DOT + LEAD_GAP + measure(playText),
    node: item("play", {
      tooltip: { title: msg.shell.playState },
      style: play.color ? { color: play.color } : {},
      children: [
        {
          key: "dot",
          style: {
            width: DOT,
            height: DOT,
            radius: DOT / 2,
            ...(play.dot
              ? { background: play.dot }
              : { border: { width: t.stroke.hairline, color: t.color.text.tertiary } }),
          },
        },
        label("label", playText),
      ],
    }),
  });

  // 2. The receipt, else the newest error or warning
  const { receipt, feed } = view;
  const message = receipt ? text(receipt.text(msg)) : feed.problem && verbatim(text(feed.problem));
  if (message) {
    const content = message.content as string;
    items.push({
      key: "message",
      width: Math.min(measure(message), MESSAGE_MIN),
      node: item(receipt ? `receipt-${receipt.id}` : "problem", {
        ...button("panel.focus.console"),
        name: content,
        tooltip: { title: content, description: msg.shell.openConsole },
        presence: "fade",
        style: { flexShrink: 1, minWidth: 0, opacity: receipt?.leaving ? 0 : 1 },
        children: [label("label", message)],
      }),
    });
  }

  // 3. Counts
  const count = (key: string, n: number, name: "error" | "warning", color: UiColor) => {
    const shown = text(msg.shell.count({ n }));
    return {
      width: ICON + 4 + measure(shown),
      node: {
        key,
        style: {
          flexDirection: "row" as const,
          alignItems: "center" as const,
          gap: 4,
          ...(n > 0 && { color }),
        },
        children: [{ ...icon(name, ICON), key: "icon" }, label("label", shown)],
      },
    };
  };
  const errors = count("errors", feed.errors, "error", t.color.status.danger);
  const warnings = count("warnings", feed.warnings, "warning", t.color.status.warning);
  items.push({
    key: "counts",
    width: errors.width + PAD + warnings.width,
    node: item("counts", {
      ...button("console.filter", { levels: ["warn", "error"] }),
      name: msg.shell.errorsAndWarnings,
      tooltip: { title: msg.shell.errorsAndWarnings, description: msg.shell.openConsole },
      style: { gap: PAD },
      children: [errors.node, warnings.node],
    }),
  });

  /** A right-hand item of one text. */
  const plain = (key: StatusItemKey, shown: UiText, extra: UiNode) =>
    items.push({
      key,
      width: measure(shown),
      node: item(key, { ...extra, children: [label("label", shown)] }),
    });

  // 4. Background jobs
  if (feed.jobs) {
    plain("jobs", text(msg.shell.importing(feed.jobs)), {
      ...button("panel.focus.console"),
      tooltip: { title: msg.shell.backgroundJobs, description: msg.shell.openConsole },
    });
  }
  // 5. Selection and scale
  plain(
    "selection",
    text(msg.shell.entities({ selected: view.selected, entities: view.entities })),
    {
      tooltip: { title: msg.shell.selection, description: msg.shell.selectionHint },
    },
  );
  // 6. Frame
  if (feed.fps !== undefined) {
    const shown =
      feed.fps > 0 ? msg.shell.frame({ fps: feed.fps, ms: 1000 / feed.fps }) : msg.shell.idle;
    plain("frame", text(shown), {
      ...button("settings.open", { page: "viewport" }),
      tooltip: { title: msg.shell.frameRate, description: msg.shell.frameRateHint },
    });
  }
  // 7. GPU
  if (feed.gpu) {
    const { name, tier, software } = feed.gpu;
    plain(
      "gpu",
      text(software ? msg.shell.softwareAdapter({ name }) : msg.shell.gpu({ name, tier })),
      {
        ...button("settings.open", { page: "upscaling" }),
        tooltip: { title: msg.shell.gpuTitle, description: msg.shell.gpuHint },
        ...(software && { style: { color: t.color.status.warning } }),
      },
    );
  }
  // 8. Upscaling
  if (feed.upscaler) {
    const { backend, renderScale } = feed.upscaler;
    plain(
      "upscaler",
      text(msg.shell.upscaling({ name: UPSCALERS[backend] ?? backend, ratio: renderScale })),
      {
        ...button("settings.open", { page: "upscaling" }),
        tooltip: { title: msg.shell.upscalingTitle, description: msg.shell.upscalingHint },
      },
    );
  }
  // 9. UI scale
  if (view.uiScale !== 1) {
    plain("uiScale", text(msg.shell.uiScale({ ratio: view.uiScale })), {
      ...button("view.ui-scale"),
      tooltip: ctx.commandTooltip("view.ui-scale"),
    });
  }

  const shown = new Set(
    fit ? shownStatusItems(items, fit.width - 2 * PAD, GAP) : items.map((i) => i.key),
  );
  const side = (left: boolean): UiNode[] =>
    items
      .filter((i) => shown.has(i.key) && ["play", "message", "counts"].includes(i.key) === left)
      .map((i) => i.node);
  return {
    key: "status",
    style: {
      height: t.size.statusBar,
      flexShrink: 0,
      margin: [t.size.island.gap, 0, 0, 0],
      flexDirection: "row",
      alignItems: "center",
      justifyContent: "space-between",
      gap: GAP,
      padding: [0, PAD],
      color: t.color.text.secondary,
    },
    children: [
      {
        key: "left",
        style: { flexDirection: "row", alignItems: "center", gap: GAP, flexShrink: 1, minWidth: 0 },
        children: side(true),
      },
      {
        key: "right",
        style: { flexDirection: "row", alignItems: "center", gap: GAP, flexShrink: 0 },
        children: side(false),
      },
    ],
  };
}

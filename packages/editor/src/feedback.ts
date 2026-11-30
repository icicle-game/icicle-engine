import type { Optional } from "@icicle-engine/core";
import {
  type DesignTokens,
  elevationStyle,
  icon,
  type UiColor,
  type UiNode,
  type UiText,
} from "@icicle-engine/ui";
import type { BuildContext } from "./build-context.ts";
import type { Toast } from "./commands/registry.ts";
import { enUS, type Messages } from "./i18n/en-US/index.ts";

/** A Toast as shown: `count` is how many times it came within 10 s of the last. */
export interface ShownToast {
  readonly id: string;
  readonly toast: Toast;
  readonly count: number;
}

/** The status bar's receipt and the Toasts, each on its timer. */
export interface Feedback {
  /** The status receipt, until its time is up. */
  readonly receipt: Optional<(msg: Messages) => string>;
  /** Oldest first. */
  readonly toasts: readonly ShownToast[];
  /** Toasts that closed and fade out until the exit's time is up, oldest first. */
  readonly leaving: readonly ShownToast[];
  status(receipt: (msg: Messages) => string): void;
  toast(toast: Toast): void;
  /** A hovered Toast's timer waits; once the pointer leaves it stays at least 2 s more. */
  hover(id: string, hovered: boolean): void;
  dismiss(id: string): void;
  /** Drops the receipt and Toasts whose time is up; answers whether there were any. */
  tick(): boolean;
}

const MAX_TOASTS = 3;
const REPEAT_WINDOW = 10_000;
const AFTER_HOVER = 2000;

interface Entry extends ShownToast {
  readonly key: string;
  /** When it last came. */
  readonly at: number;
  /** When it closes; never while hovered, or for an error or a Toast with actions. */
  readonly closes: number;
  /** While hovered, how long it had left. */
  readonly left?: Optional<number>;
}

export function createFeedback(
  now: () => number,
  delay: {
    readonly statusReceipt: number;
    readonly toastInfo: number;
    readonly toastWarning: number;
  },
  exitMs = 0,
): Feedback {
  let receipt: Optional<{ text: (msg: Messages) => string; until: number }>;
  let entries: Entry[] = [];
  let leaving: (ShownToast & { readonly until: number })[] = [];
  let count = 0;
  /** Keeps only `kept` of the shown Toasts; the others start leaving. */
  const keep = (kept: Entry[]) => {
    const until = now() + exitMs;
    for (const { id, toast, count } of entries) {
      if (!kept.some((e) => e.id === id)) leaving.push({ id, toast, count, until });
    }
    entries = kept;
  };
  const lasts = (toast: Toast) =>
    toast.kind === "error" || (toast.actions?.length ?? 0) > 0
      ? Number.POSITIVE_INFINITY
      : toast.kind === "warning"
        ? delay.toastWarning
        : delay.toastInfo;
  const keyOf = (toast: Toast) => {
    const detail = typeof toast.detail === "function" ? toast.detail(enUS) : toast.detail;
    return toast.key ?? `${toast.kind}\n${toast.text(enUS)}\n${detail ?? ""}`;
  };
  const change = (id: string, f: (e: Entry) => Entry) => {
    entries = entries.map((e) => (e.id === id ? f(e) : e));
  };
  return {
    get receipt() {
      return receipt?.text;
    },
    get toasts() {
      return entries;
    },
    get leaving() {
      return leaving;
    },
    status(text) {
      receipt = { text, until: now() + delay.statusReceipt };
    },
    toast(toast) {
      const t = now();
      const key = keyOf(toast);
      const closes = t + lasts(toast);
      const same = entries.find((e) => e.key === key);
      if (same && t - same.at < REPEAT_WINDOW) {
        const { left: _, ...rest } = same;
        change(same.id, () => ({ ...rest, toast, count: same.count + 1, at: t, closes }));
        return;
      }
      const id = `toast-${++count}`;
      const added = [
        ...entries.filter((e) => e !== same),
        { id, toast, count: 1, key, at: t, closes },
      ];
      keep(added.slice(-MAX_TOASTS));
    },
    hover(id, hovered) {
      const t = now();
      change(id, (e) => {
        if (hovered) return e.left === undefined ? { ...e, left: e.closes - t } : e;
        if (e.left === undefined) return e;
        const { left, ...rest } = e;
        return { ...rest, closes: t + Math.max(left, AFTER_HOVER) };
      });
    },
    dismiss(id) {
      keep(entries.filter((e) => e.id !== id));
    },
    tick() {
      const t = now();
      const shown = entries.length;
      keep(entries.filter((e) => e.left !== undefined || e.closes > t));
      const fading = leaving.length;
      leaving = leaving.filter((e) => e.until > t);
      const expired = receipt !== undefined && receipt.until <= t;
      if (expired) receipt = undefined;
      return expired || entries.length !== shown || leaving.length !== fading;
    },
  };
}

const TOAST_WIDTH = 360;
/** The kind icon, the close button, and the room kept for the `×N` count. */
const KIND = 16;
const CLOSE = 16;
const COUNT = 24;

const KIND_ICON = { info: "info", warning: "warning", error: "error" } as const;
const kindColor = (t: DesignTokens, kind: Toast["kind"]): UiColor =>
  kind === "error" ? t.color.status.danger : t.color.status[kind];

const line = (
  t: DesignTokens,
  content: string,
  color: UiColor,
  extra: Omit<Partial<UiText>, "content" | "style"> = {},
): UiNode => ({
  text: {
    content,
    style: { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight },
    wrap: "word",
    ...extra,
  },
  style: { color, flexShrink: 1, minWidth: 0 },
});

/**
 * The Toasts over the Dock's bottom right, newest at the bottom. Each action button runs its
 * Editor Command and closes the Toast; a Toast never takes the keyboard focus.
 */
export function toastStack(
  { t, msg }: BuildContext,
  feedback: Feedback,
  commands: {
    title(id: string): Optional<(msg: Messages) => string>;
    run(id: string): void;
    rebuild(): void;
    /** Starts the fade out of the node `id`. */
    fade(id: string): void;
  },
): Optional<UiNode> {
  if (feedback.toasts.length === 0 && feedback.leaving.length === 0) return undefined;
  const close = (id: string) => {
    feedback.dismiss(id);
    commands.rebuild();
  };
  const pressable = (
    key: string,
    name: string,
    onClick: () => void,
    content: UiNode,
    padding: readonly [number, number] = [0, 0],
  ): UiNode => ({
    key,
    role: "button",
    name,
    focusable: false,
    style: {
      radius: t.radius.sm,
      flexShrink: 0,
      alignItems: "center",
      justifyContent: "center",
      padding,
    },
    variants: { hover: { background: t.color.state.hover } },
    onClick,
    children: [content],
  });
  const pad = t.space[3];
  const gap = t.space[2];
  /** A corner element, centered on the first line of text. */
  const corner = (side: "left" | "right", size: number) => ({
    position: "absolute" as const,
    top: pad + (t.type.body.lineHeight - size) / 2,
    [side]: pad,
  });
  const toast = ({ id, toast, count }: ShownToast): UiNode => {
    const text = toast.text(msg);
    const detail = typeof toast.detail === "function" ? toast.detail(msg) : toast.detail;
    const actions = (toast.actions ?? []).slice(0, 2).flatMap((action) => {
      const title = commands.title(action)?.(msg);
      if (title === undefined) return [];
      return [
        pressable(
          action,
          title,
          () => {
            close(id);
            commands.run(action);
          },
          {
            text: {
              content: title,
              style: {
                family: "ui",
                size: t.type.body.fontSize,
                lineHeight: t.type.body.lineHeight,
                weight: 500,
              },
            },
            style: { color: t.color.text.primary },
          },
          [t.space[1], t.space[2]],
        ),
      ];
    });
    return {
      key: id,
      role: "group",
      name: text,
      presence: "fade-slide",
      layoutTransition: true,
      onPointerEnter: () => feedback.hover(id, true),
      onPointerLeave: () => feedback.hover(id, false),
      style: {
        flexDirection: "column",
        padding: pad,
        background: t.color.surface.overlay,
        radius: t.radius.md,
        border: { width: t.stroke.hairline, color: t.color.border.default },
        ...elevationStyle(t, "mid"),
      },
      children: [
        {
          key: "body",
          style: {
            flexDirection: "column",
            gap: t.space[1],
            padding: [0, CLOSE + gap + (count > 1 ? COUNT + gap : 0), 0, KIND + gap],
          },
          children: [
            { ...line(t, text, t.color.text.primary), key: "text" },
            ...(detail === undefined
              ? []
              : [
                  {
                    ...line(t, detail, t.color.text.secondary, { verbatim: true, maxLines: 3 }),
                    key: "detail",
                  },
                ]),
            ...(actions.length === 0
              ? []
              : [
                  {
                    key: "actions",
                    // The labels line up with the text; their padding is for the hover.
                    style: { flexDirection: "row", margin: [0, 0, 0, -gap] },
                    children: actions,
                  } as const,
                ]),
          ],
        },
        // Out of the flow, so the body measures its wrapped lines at the width it gets.
        {
          ...icon(KIND_ICON[toast.kind], KIND),
          key: "kind",
          style: { ...corner("left", KIND), color: kindColor(t, toast.kind) },
        },
        ...(count > 1
          ? [
              {
                ...line(t, `×${count}`, t.color.text.secondary, { wrap: "none" }),
                key: "count",
                style: {
                  position: "absolute" as const,
                  top: pad,
                  right: pad + CLOSE + gap,
                  color: t.color.text.secondary,
                },
              },
            ]
          : []),
        {
          ...pressable("close", msg.shell.dismiss, () => close(id), {
            ...icon("close", 12),
            style: { color: t.color.text.secondary },
          }),
          style: {
            ...corner("right", CLOSE),
            width: CLOSE,
            height: CLOSE,
            radius: t.radius.sm,
            alignItems: "center",
            justifyContent: "center",
          },
        },
      ],
    };
  };
  return {
    key: "toasts",
    portal: { layer: "toast" },
    style: {
      position: "absolute",
      right: t.size.island.gap + t.space[3],
      bottom: t.size.statusBar + t.space[3],
      width: TOAST_WIDTH,
      flexDirection: "column",
      gap: t.space[2],
    },
    // A closed Toast keeps its place while it fades out, as a picture with nothing to press.
    children: [
      ...feedback.toasts.map(toast),
      ...feedback.leaving.map((shown): UiNode => {
        commands.fade(toastId(shown.id));
        return { ...still(toast(shown)), pointerEvents: "none" };
      }),
    ].sort((a, b) => order(a.key) - order(b.key)),
  };
}

/** The tree id of the Toast `id`. */
export const toastId = (id: string): string => `shell/toasts/${id}`;
const order = (key: Optional<string | number>) => Number(String(key).slice("toast-".length));
/** The node and its subtree drawn the same, without roles, names or Tooltips. */
const still = ({ role: _, name: __, tooltip: ___, children, ...node }: UiNode): UiNode => ({
  ...node,
  ...(children && { children: children.map(still) }),
});

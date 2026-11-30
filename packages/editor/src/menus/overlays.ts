import { elevationStyle, type UiNode, type UiPlacement } from "@icicle-engine/ui";
import type { BuildContext } from "../build-context.ts";

export interface PopoverSpec {
  readonly key: string;
  /** A node id, or a point in window logical pixels. */
  readonly anchor: string | readonly [number, number];
  /** `bottom-start` by default. */
  readonly placement?: UiPlacement;
  /** Closes it: Esc puts back the values it opened with, anything else keeps its edits. */
  readonly onClose: (revert: boolean) => void;
  readonly children: readonly UiNode[];
}

/** Non-menu content over the UI, such as a color picker: placed and closed as a menu is. */
export function popover({ t }: Pick<BuildContext, "t">, spec: PopoverSpec): UiNode {
  return {
    key: spec.key,
    role: "dialog",
    presence: "fade-slide",
    portal: {
      layer: "overlay",
      anchor: { to: spec.anchor, placement: spec.placement ?? "bottom-start", offset: 4 },
      onDismiss: (reason) => spec.onClose(reason === "escape"),
    },
    style: {
      flexDirection: "column",
      padding: t.space[2],
      background: t.color.surface.overlay,
      radius: t.radius.md,
      border: { width: t.stroke.hairline, color: t.color.border.default },
      ...elevationStyle(t, "mid"),
    },
    children: spec.children,
  };
}

export interface ModalSpec {
  readonly key: string;
  /** The dialog's title, its accessible name. */
  readonly title: string;
  /** Esc, and a press on the scrim while `dismissable`. */
  readonly onCancel: () => void;
  /** The primary button, which Enter presses outside a text box. */
  readonly onConfirm?: () => void;
  /** Whether a press on the scrim closes it: false while it holds input not yet committed. */
  readonly dismissable: boolean;
  readonly children: readonly UiNode[];
}

/** A dialog centered over a scrim, which keeps the pointer and Tab inside it until it closes. */
export function modal({ t }: Pick<BuildContext, "t">, spec: ModalSpec): UiNode {
  return {
    key: spec.key,
    presence: "fade",
    portal: {
      layer: "overlay",
      modal: true,
      onDismiss: (reason) => {
        if (reason === "escape") spec.onCancel();
      },
    },
    style: {
      position: "absolute",
      left: 0,
      top: 0,
      width: "100%",
      height: "100%",
      alignItems: "center",
      justifyContent: "center",
      background: t.color.scrim,
    },
    onClick: () => spec.dismissable && spec.onCancel(),
    children: [
      {
        key: "dialog",
        role: "dialog",
        name: spec.title,
        // A press inside the dialog presses the dialog, never the scrim behind it.
        interactive: true,
        transition: "none",
        style: {
          flexDirection: "column",
          background: t.color.surface.overlay,
          radius: t.radius.lg,
          border: { width: t.stroke.hairline, color: t.color.border.default },
          ...elevationStyle(t, "high"),
        },
        onKeyDown(e) {
          if (e.chord !== "Enter" || !spec.onConfirm) return;
          e.stop();
          spec.onConfirm();
        },
        children: spec.children,
      },
    ],
  };
}

import type { Optional } from "@icicle-engine/core";
import {
  type DesignTokens,
  elevationStyle,
  type UiColor,
  type UiNode,
  type UiTooltip,
} from "@icicle-engine/ui";
import type { CommandContext, EditorCommand } from "./commands/registry.ts";
import { textStyle } from "./controls/controls.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { verbatim } from "./i18n/pseudo.ts";

/** The widest a Tooltip grows; a longer description wraps. */
const MAX_WIDTH = 280;

/**
 * What the Tooltip of a control that runs `command` says: its title and first Shortcut, its
 * description, and why it is unavailable when it is.
 */
export function commandTooltip(
  command: EditorCommand<never>,
  msg: Messages,
  keys: readonly string[],
  ctx: CommandContext,
): UiTooltip {
  const shortcut = keys[0];
  const description = command.description?.(msg);
  const reason = command.enabled?.(ctx)?.(msg);
  return {
    title: command.title(msg),
    ...(shortcut !== undefined && { shortcut }),
    ...(description !== undefined && { description }),
    ...(reason !== undefined && { reason }),
  };
}

/**
 * A Tooltip as the Editor draws it: the title with its Shortcut at the right, then the description
 * and the reason it is unavailable, each at most two lines, with its data between.
 */
export function tooltipView(t: DesignTokens, tip: UiTooltip): UiNode {
  const below = (key: string, content: Optional<string>): UiNode[] =>
    content === undefined
      ? []
      : [
          {
            key,
            text: { content, style: textStyle(t.type.body), wrap: "word", maxLines: 2 },
            style: { color: t.color.text.secondary, margin: [t.space[1], 0, 0, 0] },
          },
        ];
  const data = (tip.data ?? []).map(
    (content, i): UiNode => ({
      key: `data-${i}`,
      text: verbatim({
        content,
        style: textStyle(t.type.caption),
        wrap: "anywhere",
        maxLines: 3,
      }),
      style: { color: t.color.text.tertiary, margin: [t.space[1], 0, 0, 0] },
    }),
  );
  const color = (c: UiColor) => ({ color: c });
  return {
    key: "tooltip",
    role: "tooltip",
    name: tip.title,
    style: {
      flexDirection: "column",
      maxWidth: MAX_WIDTH,
      padding: [t.space[1], t.space[2]],
      radius: t.radius.sm,
      background: t.color.surface.overlay,
      border: { width: t.stroke.hairline, color: t.color.border.default },
      ...elevationStyle(t, "low"),
    },
    children: [
      {
        key: "title",
        style: { flexDirection: "row", alignItems: "center", gap: t.space[3] },
        children: [
          {
            key: "text",
            text: { content: tip.title, style: textStyle(t.type.body), maxLines: 1 },
            // Growing puts the Shortcut at the right when the description is wider.
            style: { ...color(t.color.text.primary), flexGrow: 1, flexShrink: 1, minWidth: 0 },
          },
          ...(tip.shortcut === undefined
            ? []
            : [
                {
                  key: "shortcut",
                  // Key names are not translated.
                  text: { content: tip.shortcut, style: textStyle(t.type.caption), verbatim: true },
                  style: { ...color(t.color.text.tertiary), flexShrink: 0 },
                } satisfies UiNode,
              ]),
        ],
      },
      ...below("description", tip.description),
      ...data,
      ...below("reason", tip.reason),
    ],
  };
}

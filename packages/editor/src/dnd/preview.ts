import {
  type DesignTokens,
  elevationStyle,
  ICON_NAMES,
  type IconName,
  icon,
  type UiDragPayload,
  type UiNode,
} from "@icicle-engine/ui";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import { PANELS } from "../panels.ts";
import { assetsOf, countOf, tabOf } from "./payloads.ts";

function iconOf(payload: UiDragPayload): IconName {
  const tab = tabOf(payload);
  if (tab) return PANELS.find((p) => p.id === tab.panel)?.icon ?? "file";
  if (payload.kind === "entities") return "entity";
  // An Asset Kind `icicle.<name>` shows the icon `<name>`, such as scene, mesh or texture.
  const name = assetsOf(payload)?.kinds[0]?.replace(/^icicle\./, "");
  return ICON_NAMES.find((n) => n === name) ?? "file";
}

/**
 * What follows the pointer during a drag: a capsule with the first item's icon and name, then
 * `+N` for the others; a `+` icon first while the drop would copy, as with Ctrl held.
 */
export function dragPreview(
  { t, msg }: { readonly t: DesignTokens; readonly msg: Messages },
  payload: UiDragPayload,
  copying = false,
): UiNode {
  const others = countOf(payload) - 1;
  const style = { family: "ui", size: t.type.body.fontSize, lineHeight: t.type.body.lineHeight };
  const name: UiNode = {
    key: "name",
    style: { color: t.color.text.primary, flexShrink: 1, minWidth: 0 },
    text: verbatim({ content: payload.label, style }),
  };
  const more: UiNode = {
    key: "more",
    style: { color: t.color.text.secondary, flexShrink: 0 },
    text: { content: msg.dnd.more({ n: others }), style },
  };
  return {
    key: "drag-preview",
    style: {
      height: 24,
      maxWidth: 240,
      flexDirection: "row",
      alignItems: "center",
      gap: 6,
      padding: [0, 8],
      radius: t.radius.sm,
      background: t.color.surface.overlay,
      ...elevationStyle(t, "low"),
    },
    children: [
      ...(copying
        ? [{ ...icon("add", t.size.icon), key: "copy", style: { color: t.color.text.primary } }]
        : []),
      {
        ...icon(iconOf(payload), t.size.icon),
        key: "icon",
        style: { color: t.color.text.secondary },
      },
      name,
      ...(others > 0 ? [more] : []),
    ],
  };
}

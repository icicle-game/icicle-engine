import type { Nullable, Optional } from "@icicle-engine/core";
import type { UiInteractionController } from "./interaction.ts";
import {
  isUiFocusable,
  isUiInteractive,
  type LaidOutUiNode,
  type UiLayer,
  type UiRole,
  type UiTooltip,
  type UiTree,
} from "./ui-tree.ts";

export type UiNodeState =
  | "hovered"
  | "pressed"
  | "focused"
  | "focusVisible"
  | "selected"
  | "checked"
  | "expanded"
  | "disabled";

/** A node of the UI as an agent reads it; the rect is in window logical pixels. */
export interface UiNodeInfo {
  readonly id: string;
  readonly role: UiRole;
  readonly name?: Optional<string>;
  readonly rect: {
    readonly x: number;
    readonly y: number;
    readonly width: number;
    readonly height: number;
  };
  readonly states: readonly UiNodeState[];
  /** What the node's tooltip says, whether or not it shows. */
  readonly tooltip?: Optional<UiTooltip>;
  readonly layer: UiLayer;
  readonly children?: Optional<readonly UiNodeInfo[]>;
}

/** Whether a node is worth listing: it has a role, a name, content or takes input. */
function listed(entry: LaidOutUiNode): boolean {
  const n = entry.node;
  return (
    n.role !== undefined ||
    n.name !== undefined ||
    n.text !== undefined ||
    n.textInput !== undefined ||
    n.image !== undefined ||
    n.icon !== undefined ||
    n.tooltip !== undefined ||
    n.panel !== undefined ||
    isUiInteractive(n) ||
    isUiFocusable(n)
  );
}

function nameOf(entry: LaidOutUiNode): Optional<string> {
  const n = entry.node;
  if (n.name !== undefined) return n.name;
  const content = n.text?.content;
  if (content !== undefined) {
    return typeof content === "string" ? content : content.map((s) => s.text).join("");
  }
  return n.textInput?.placeholder ?? n.tooltip?.title ?? n.panel;
}

/**
 * The laid-out tree as `editor.ui_tree` gives it: Portals after the base tree in paint order,
 * nodes with neither a role, a name, content nor input folded into their parent, from `root`
 * when given and `depth` levels deep when given.
 */
export function describeUiTree(
  tree: UiTree,
  controller: Optional<UiInteractionController>,
  options: { readonly root?: Optional<string>; readonly depth?: Optional<number> } = {},
): Nullable<readonly UiNodeInfo[]> {
  const input = controller?.state;
  const children = new Map<Nullable<LaidOutUiNode>, LaidOutUiNode[]>();
  for (const e of tree.paintList) {
    const list = children.get(e.parent) ?? [];
    list.push(e);
    children.set(e.parent, list);
  }
  const describe = (entry: LaidOutUiNode, depth: number): UiNodeInfo[] => {
    const below = (): UiNodeInfo[] =>
      (children.get(entry) ?? []).flatMap((c) => describe(c, listed(entry) ? depth - 1 : depth));
    if (!listed(entry)) return below();
    const n = entry.node;
    const id = entry.id;
    const states: UiNodeState[] = [];
    if (input?.hovered.has(id)) states.push("hovered");
    if (input?.activeId === id) states.push("pressed");
    if (input?.focusedId === id) {
      states.push("focused");
      if (input.focusVisible) states.push("focusVisible");
    }
    if (n.states?.selected) states.push("selected");
    if (n.states?.checked) states.push("checked");
    if (n.states?.expanded) states.push("expanded");
    if (n.states?.disabled) states.push("disabled");
    const name = nameOf(entry);
    const inner = depth > 0 ? below() : [];
    return [
      {
        id,
        role: n.role ?? (n.textInput ? "textbox" : n.image ? "image" : "group"),
        ...(name !== undefined && { name }),
        rect: { x: entry.x, y: entry.y, width: entry.width, height: entry.height },
        states,
        ...(n.tooltip !== undefined && { tooltip: n.tooltip }),
        layer: entry.layer,
        ...(inner.length > 0 && { children: inner }),
      },
    ];
  };
  const depth = options.depth ?? Number.POSITIVE_INFINITY;
  if (options.root !== undefined) {
    const start = tree.findLayout(options.root);
    if (!start) return null;
    const own = describe(start, depth);
    // A root that would be folded is listed anyway, so the answer has the asked id.
    if (listed(start)) return own;
    return [
      {
        id: start.id,
        role: start.node.role ?? "group",
        rect: { x: start.x, y: start.y, width: start.width, height: start.height },
        states: [],
        layer: start.layer,
        ...(own.length > 0 && { children: own }),
      },
    ];
  }
  return (children.get(null) ?? []).flatMap((r) => describe(r, depth));
}

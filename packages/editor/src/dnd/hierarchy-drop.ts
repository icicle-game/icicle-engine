import type { Nullable, WorldOp } from "@icicle-engine/core";

/** A shown row of the Hierarchy, in Hierarchy order: what a drop over it needs to know. */
export interface DropRow {
  /** Its Scene Id. */
  readonly id: string;
  readonly depth: number;
  /** Whether its children show as the rows after it. */
  readonly expanded: boolean;
  /** A Scene Instance: its subtree is derived, so it takes no children. */
  readonly instance: boolean;
  /** In a Scene Instance's subtree: it neither moves nor takes children. */
  readonly derived: boolean;
}

/** Where the pointer is over the Hierarchy's rows. */
export interface DropPointer {
  /** The row under the pointer; the row count for the blank below the last row. */
  readonly row: number;
  /** How far down that row the pointer is, 0 to 1. */
  readonly fy: number;
  /** Logical pixels from the rows' left edge, where depth 0 starts. */
  readonly x: number;
  /** Logical pixels a depth indents. */
  readonly indent: number;
}

/**
 * A drop on the Hierarchy: `into` makes the dragged Entities the last children of `parent`, whose
 * row draws the drop-target state; `line` puts them before `before` (last when null) under
 * `parent` (a root when null), with the insertion line above row `boundary` at `depth`.
 */
export type HierarchyDrop =
  | { readonly kind: "into"; readonly parent: string; readonly row: number }
  | {
      readonly kind: "line";
      readonly parent: Nullable<string>;
      readonly before: Nullable<string>;
      readonly depth: number;
      readonly boundary: number;
    };

/**
 * Where `dragged` (Scene Ids) lands at `at`: the top quarter of a row goes before it, the bottom
 * quarter after it (its first child when it shows children), the middle into it as its last
 * child; after the last child of a subtree `x` picks the depth, out to any ancestor. Nothing
 * when the drop is onto a dragged Entity or its subtree, or into a Scene Instance or its subtree.
 */
export function hierarchyDrop(
  rows: readonly DropRow[],
  dragged: readonly string[],
  at: DropPointer,
): Nullable<HierarchyDrop> {
  const moving = new Set(dragged);
  const parentOf = (i: number): Nullable<number> => {
    const depth = (rows[i] as DropRow).depth;
    for (let j = i - 1; j >= 0; j--) if ((rows[j] as DropRow).depth < depth) return j;
    return null;
  };
  /** Row `i`'s ancestor at `depth`, or the row itself at its own depth. */
  const ancestorAt = (i: number, depth: number): number => {
    let at = i;
    while ((rows[at] as DropRow).depth > depth) at = parentOf(at) as number;
    return at;
  };
  const inDragged = (i: number): boolean => {
    for (let at: Nullable<number> = i; at !== null; at = parentOf(at)) {
      if (moving.has((rows[at] as DropRow).id)) return true;
    }
    return false;
  };
  /** A line at `boundary` and `depth`, under the row `parent`: before the next sibling not dragged. */
  const line = (
    parent: Nullable<number>,
    depth: number,
    boundary: number,
  ): Nullable<HierarchyDrop> => {
    const up = parent === null ? undefined : (rows[parent] as DropRow);
    if (up && (up.instance || up.derived)) return null;
    let before: Nullable<string> = null;
    for (let j = boundary; j < rows.length; j++) {
      const r = rows[j] as DropRow;
      if (r.depth < depth) break;
      if (r.depth === depth && !moving.has(r.id)) {
        before = r.id;
        break;
      }
    }
    return { kind: "line", parent: up?.id ?? null, before, depth, boundary };
  };

  const i = at.row;
  const target = rows[i];
  if (!target) return line(null, 0, rows.length);
  if (inDragged(i)) return null;
  if (at.fy < 0.25) return line(parentOf(i), target.depth, i);
  if (at.fy < 0.75) {
    if (target.instance || target.derived) return null;
    return { kind: "into", parent: target.id, row: i };
  }
  const next = rows[i + 1];
  if (target.expanded && next && next.depth > target.depth) return line(i, next.depth, i + 1);
  const shallowest = next ? next.depth : 0;
  const depth = Math.min(target.depth, Math.max(shallowest, Math.round(at.x / at.indent)));
  return line(parentOf(ancestorAt(i, depth)), depth, i + 1);
}

/** The `world.apply` ops of a drop: each dragged Entity, in Hierarchy order, reparented there. */
export function reparentOps(
  dragged: readonly string[],
  drop: HierarchyDrop,
  keepWorldTransform: boolean,
): WorldOp[] {
  const before = drop.kind === "line" ? drop.before : null;
  return dragged.map((entity) => ({
    op: "reparent",
    entity,
    parent: drop.parent,
    before,
    keepWorldTransform,
  }));
}

import { selfAndAncestors, type TreeEntity } from "./entity-tree.ts";

/** Where a drop on the tree lands: as the last child of an Entity, or among siblings before one, last without. */
export type DropAt =
  | { readonly into: number }
  | { readonly parent: number | undefined; readonly before: number | undefined };

/** Whether `e` is made by a Scene Instance: an ancestor, not `e` itself, has one. */
export function derived(e: TreeEntity, entities: ReadonlyMap<number, TreeEntity>): boolean {
  for (const at of selfAndAncestors(e, entities))
    if (at !== e && at.components.includes("icicle.SceneInstance")) return true;
  return false;
}

/** Whether children put under `e` stay: a Scene Instance clears its own when its Scene spawns again. */
export const takesChildren = (e: TreeEntity, entities: ReadonlyMap<number, TreeEntity>): boolean =>
  !e.components.includes("icicle.SceneInstance") && !derived(e, entities);

/**
 * Where a drag over `row` lands, by the pointer's offset within it: the top quarter before it, the
 * bottom quarter after it, or first among its children while they show, the middle into it; a row
 * that takes no children splits in halves.
 */
export function dropAt(
  row: TreeEntity,
  offsetY: number,
  height: number,
  view: { open: boolean; firstChild?: number; next?: number; takesChildren: boolean },
): DropAt {
  const edge = view.takesChildren ? height / 4 : height / 2;
  if (offsetY < edge) return { parent: row.parent, before: row.entity };
  if (offsetY < height - edge) return { into: row.entity };
  return view.open && view.firstChild !== undefined
    ? { parent: row.entity, before: view.firstChild }
    : { parent: row.parent, before: view.next };
}

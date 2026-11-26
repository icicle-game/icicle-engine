import type { EntityInfo, WorldOp } from "@icicle-engine/core/protocol-client";
import { entityRef, selfAndAncestors, type TreeEntity, topmost } from "./entity-tree.ts";

/** Where rows dropped go: the last children of an Entity, or among siblings before one, or last. */
export type DropAt =
  | { readonly into: number }
  | { readonly parent: number | undefined; readonly before: number | undefined };

type Entities = ReadonlyMap<number, TreeEntity>;
/** Each Entity's place in the Hierarchy order. */
type Order = ReadonlyMap<number, number>;

/** Sorts Entities by the Hierarchy order; those it does not hold yet go last. */
export const byOrder =
  (order: Order) =>
  (a: TreeEntity, b: TreeEntity): number =>
    (order.get(a.entity) ?? Number.MAX_SAFE_INTEGER) -
    (order.get(b.entity) ?? Number.MAX_SAFE_INTEGER);

/** Its parent where the tree has it, as the tree shows it under that one; else none. */
const parentIn = (e: TreeEntity, entities: Entities) =>
  e.parent !== undefined && entities.has(e.parent) ? e.parent : undefined;

/** Whether a Scene Instance made `e`: one is an ancestor of it. Its changes would not be saved. */
export function derived(e: TreeEntity, entities: Entities): boolean {
  for (const at of selfAndAncestors(e, entities))
    if (at !== e && at.components.includes("icicle.SceneInstance")) return true;
  return false;
}

/** Whether children put under `e` stay: a Scene Instance clears its own when its Scene spawns again. */
export const takesChildren = (e: TreeEntity, entities: Entities): boolean =>
  !e.components.includes("icicle.SceneInstance") && !derived(e, entities);

/**
 * Where a drag over `row` lands, by the pointer's offset within the row: before it on its top
 * quarter, after it on its bottom quarter, into it between. A row that takes no children splits in
 * halves instead; the bottom of an open row showing children drops as its first child.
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
  if (view.open && view.firstChild !== undefined && view.takesChildren)
    return { parent: row.entity, before: view.firstChild };
  return { parent: row.parent, before: view.next };
}

/** The children of `parent`, or the roots, in sibling order. */
const siblings = (parent: number | undefined, entities: Entities, order: Order) =>
  [...entities.values()].filter((e) => parentIn(e, entities) === parent).sort(byOrder(order));

/**
 * The ops putting `moved`, in their order, under `parent` before `before`, or last; a `before`
 * among them goes on to the next sibling not moved. None when everything is where it would go.
 */
function place(
  moved: readonly TreeEntity[],
  parent: number | undefined,
  before: number | undefined,
  entities: Entities,
  order: Order,
): WorldOp[] {
  const ids = new Set(moved.map((e) => e.entity));
  const now = siblings(parent, entities, order).map((e) => e.entity);
  let anchor = before;
  if (anchor !== undefined && ids.has(anchor))
    anchor = now.slice(now.indexOf(anchor) + 1).find((e) => !ids.has(e));
  const kept = now.filter((e) => !ids.has(e));
  const at = anchor === undefined ? kept.length : kept.indexOf(anchor);
  const after = [...kept.slice(0, at), ...moved.map((e) => e.entity), ...kept.slice(at)];
  if (after.length === now.length && after.every((e, i) => e === now[i])) return [];
  const ref = (e: number | undefined) => {
    const at = e === undefined ? undefined : entities.get(e);
    return at ? entityRef(at) : null;
  };
  return moved.map((e) => ({
    op: "reparent",
    entity: entityRef(e),
    parent: ref(parent),
    before: ref(anchor),
    keepWorldTransform: true,
  }));
}

/** The Entities of `selection` the tree has, with no selected ancestor, in the Hierarchy order. */
const topmostRows = (selection: readonly EntityInfo[], entities: Entities, order: Order) =>
  topmost(selection, entities)
    .flatMap((e) => entities.get(e.entity) ?? [])
    .sort(byOrder(order));

/**
 * The reparent ops moving the topmost of `moved` to `at`, in the Hierarchy order, keeping their
 * world placement; none when the drop is not allowed (into their own subtree, into what takes no
 * children, or of what a Scene Instance made) or changes nothing.
 */
export function reparentOps(
  moved: readonly EntityInfo[],
  at: DropAt,
  entities: Entities,
  order: Order,
): WorldOp[] | undefined {
  const rows = topmostRows(moved, entities, order);
  if (rows.length === 0 || rows.some((e) => derived(e, entities))) return undefined;
  const parent = "into" in at ? at.into : at.parent;
  const target = parent === undefined ? undefined : entities.get(parent);
  if (target) {
    if (!takesChildren(target, entities)) return undefined;
    for (const up of selfAndAncestors(target, entities)) if (rows.includes(up)) return undefined;
  }
  const ops = place(rows, parent, "into" in at ? undefined : at.before, entities, order);
  return ops.length ? ops : undefined;
}

/** How a key moves the Selection in the tree. */
export type Move = "up" | "down" | "indent" | "outdent";

/**
 * The reparent ops moving the topmost of `selection`, a group of siblings at a time in their
 * order: up before the sibling above the group, down after the one below it, indented into the
 * one above it as its last children, outdented right after their parent. None when nothing moves.
 */
export function moveOps(
  how: Move,
  selection: readonly EntityInfo[],
  entities: Entities,
  order: Order,
): WorldOp[] | undefined {
  const rows = topmostRows(selection, entities, order);
  if (rows.some((e) => derived(e, entities))) return undefined;
  const groups = Map.groupBy(rows, (e) => parentIn(e, entities));
  const chosen = new Set(rows);
  const ops = [...groups].flatMap(([parent, group]): WorldOp[] => {
    const all = siblings(parent, entities, order);
    const free = (e: TreeEntity) => !chosen.has(e);
    const above = all.slice(0, all.indexOf(group[0] as TreeEntity)).findLast(free);
    const below = all.slice(all.indexOf(group.at(-1) as TreeEntity) + 1).find(free);
    if (how === "up") return above ? place(group, parent, above.entity, entities, order) : [];
    if (how === "down")
      return below
        ? place(group, parent, all[all.indexOf(below) + 1]?.entity, entities, order)
        : [];
    if (how === "indent")
      return above && takesChildren(above, entities)
        ? place(group, above.entity, undefined, entities, order)
        : [];
    const up = parent === undefined ? undefined : entities.get(parent);
    if (!up) return [];
    const grand = parentIn(up, entities);
    const aunts = siblings(grand, entities, order);
    return place(group, grand, aunts[aunts.indexOf(up) + 1]?.entity, entities, order);
  });
  return ops.length ? ops : undefined;
}

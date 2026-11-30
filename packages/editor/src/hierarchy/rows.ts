import type { Optional } from "@icicle-engine/core";
import type { IconName } from "@icicle-engine/ui";
import { entityIcon } from "../icons.ts";
import type { EntityIndex } from "../selection/entities.ts";

/** One row of the Hierarchy: an Entity at its depth. */
export interface HierarchyRow {
  readonly entity: number;
  readonly sceneId: Optional<string>;
  /** Its Selection id. */
  readonly key: string;
  readonly depth: number;
  readonly icon: IconName;
  /** Whether it has children and they show; `none` while the filter flattens folding away. */
  readonly fold: "none" | "open" | "closed";
  /** Shown only as the ancestor of an Entity the filter matched. */
  readonly context: boolean;
}

/** A Component's name without its namespace, as the filter and its menu name it. */
export const shortName = (component: string): string =>
  component.slice(component.lastIndexOf(".") + 1);

/**
 * Whether the filter keeps an Entity: every word of it is in the Scene Id, ignoring case, and a
 * word `t:<type>` is in the name of one of its Components instead.
 */
export function matches(filter: string, name: string, components: readonly string[]): boolean {
  return filter
    .toLowerCase()
    .split(/\s+/)
    .filter((w) => w !== "")
    .every((word) =>
      word.startsWith("t:")
        ? components.some((c) => shortName(c).toLowerCase().includes(word.slice(2)))
        : name.toLowerCase().includes(word),
    );
}

/**
 * The rows the Hierarchy shows: each root in order with the children of each open row under it.
 * With a filter, the Entities it keeps and their ancestors, all unfolded.
 */
export function hierarchyRows(
  index: EntityIndex,
  open: (key: string) => boolean,
  filter: string,
): HierarchyRow[] {
  const rows: HierarchyRow[] = [];
  const depthOf = new Map<number, number>();
  const filtered = filter.trim() !== "";
  let kept: Optional<Set<number>>;
  if (filtered) {
    kept = new Set();
    for (const e of index.order) {
      if (!matches(filter, index.idOf(e), index.componentsOf(e))) continue;
      for (let a: Optional<number> = e; a !== undefined && !kept.has(a); a = index.parentOf(a)) {
        kept.add(a);
      }
    }
  }
  const visit = (e: number, depth: number) => {
    if (kept && !kept.has(e)) return;
    const key = index.idOf(e);
    const children = index.childrenOf(e);
    const unfolded = filtered || open(key);
    depthOf.set(e, depth);
    rows.push({
      entity: e,
      sceneId: index.sceneIdOf(e),
      key,
      depth,
      icon: entityIcon(index.componentsOf(e)),
      fold: filtered || children.length === 0 ? "none" : unfolded ? "open" : "closed",
      context: filtered && !matches(filter, key, index.componentsOf(e)),
    });
    if (unfolded) for (const c of children) visit(c, depth + 1);
  };
  for (const e of index.order) if (index.parentOf(e) === undefined) visit(e, 0);
  return rows;
}

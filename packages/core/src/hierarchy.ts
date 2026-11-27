import { type ComponentOf, defineComponent, type Entity, entity } from "./component.ts";

export interface ChildOf {
  parent: Entity;
}

/**
 * Makes its Entity a child of `parent`. Change it with insert and remove, not a write Query:
 * the Hierarchy follows only those. Attaching to a parent that is gone despawns the child.
 */
export const ChildOf: ComponentOf<ChildOf> = defineComponent(
  "icicle.ChildOf",
  { parent: entity },
  { track: true },
);

/** The children of each parent, kept up to date on every structural change. */
export interface Hierarchy {
  /** In sibling order; none for an Entity that is not alive. */
  children(parent: Entity): readonly Entity[];
}

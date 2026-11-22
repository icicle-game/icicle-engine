import { type Component, component, type Entity, entity, type Field } from "./component.ts";
import { type ObjectResource, objectResource } from "./resource.ts";

/**
 * Makes its Entity a child of `parent`. Change it with insert and remove, not a write Query:
 * the Hierarchy follows only those. Attaching to a parent that is gone despawns the child.
 */
export const ChildOf: Component<{ readonly parent: Field<Entity> }> = component(
  "icicle.ChildOf",
  1,
  { parent: entity },
);

/** The children of each parent, kept up to date on every structural change. */
export interface Hierarchy {
  /** In the order they were attached. */
  children(parent: Entity): readonly Entity[];
}

// shortcut: an Object Resource, so its readers are Pinned; move the index into a Page for the Task Pool.
export const Hierarchy: ObjectResource<Hierarchy> = objectResource<Hierarchy>(
  "icicle.Hierarchy",
  1,
  { state: false },
);

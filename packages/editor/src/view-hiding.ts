import type { EntityRef } from "@icicle-engine/core/protocol-client";
import { entityRef, type TreeEntity } from "./entity-tree.ts";
import { keptWith, state } from "./state.ts";
import type { UndoStack } from "./undo-stack.ts";

type Entities = ReadonlyMap<number, TreeEntity>;

/**
 * What the Editor hides in the Edit App's viewport alone, by the references `entityRef` gives:
 * the World is unchanged, and the Scene and the Undo stack know nothing of it.
 */
export interface ViewHiding {
  /** The Entities hidden, each with its descendants. */
  readonly hidden: () => ReadonlySet<EntityRef>;
  /** The Entity whose subtree alone is shown, if any. */
  readonly isolated: () => EntityRef | undefined;
  /** Hides the Entity and its descendants, or takes its own mark off again. */
  toggle(ref: EntityRef): void;
  /** Shows the Entity's subtree alone, or with none everything again. */
  isolate(ref: EntityRef | undefined): void;
  showAll(): void;
  /** Whether `e` is hidden by its own mark, by an ancestor's or the isolation, or not at all. */
  how(e: TreeEntity, entities: Entities): "self" | "inherited" | undefined;
  /** What `render.set_hidden` takes to hide what `how` hides, by the tree's Entities. */
  payload(entities: Entities): { entities: number[]; only?: true };
}

export function viewHiding(): ViewHiding {
  const hidden = state<ReadonlySet<EntityRef>>(new Set());
  const isolated = state<EntityRef | undefined>(undefined);
  const how: ViewHiding["how"] = (e, entities) => {
    if (hidden.get().has(entityRef(e))) return "self";
    const root = isolated.get();
    let inRoot = root === undefined;
    const seen = new Set<number>();
    for (let at: TreeEntity | undefined = e; at && !seen.has(at.entity); ) {
      seen.add(at.entity);
      const ref = entityRef(at);
      if (at !== e && hidden.get().has(ref)) return "inherited";
      if (ref === root) inRoot = true;
      at = at.parent === undefined ? undefined : entities.get(at.parent);
    }
    return inRoot ? undefined : "inherited";
  };
  return {
    hidden: hidden.get,
    isolated: isolated.get,
    toggle(ref) {
      const next = new Set(hidden.get());
      if (!next.delete(ref)) next.add(ref);
      hidden.set(next);
    },
    isolate: isolated.set,
    showAll() {
      hidden.set(new Set());
      isolated.set(undefined);
    },
    how,
    payload(entities) {
      const all = [...entities.values()];
      // Isolating, the Entities drawn are listed, so those the tree has not seen yet stay hidden.
      if (isolated.get() !== undefined)
        return { entities: all.filter((e) => !how(e, entities)).map((e) => e.entity), only: true };
      return { entities: all.filter((e) => how(e, entities)).map((e) => e.entity) };
    },
  };
}

/** The Edit App's hiding, kept with its Undo stack, which lasts through its rebuilds and Play. */
export const viewHidingOf: (undo: UndoStack) => ViewHiding = keptWith<UndoStack, ViewHiding>(
  viewHiding,
);

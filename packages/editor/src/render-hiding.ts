import type { EntityRef, Optional } from "@icicle-engine/core/protocol-client";
import { entityRef, selfAndAncestors, type TreeEntity } from "./entity-tree.ts";
import { keptWith, state } from "./state.ts";
import type { UndoStack } from "./undo-stack.ts";

type Entities = ReadonlyMap<number, TreeEntity>;

/**
 * What the Editor hides in the Edit App's viewport alone, by the references `entityRef` gives:
 * the World is unchanged, and the Scene and the Undo stack know nothing of it.
 */
export interface RenderHiding {
  /** The Entities hidden, each with its descendants. */
  readonly hidden: () => ReadonlySet<EntityRef>;
  /** The Entities whose subtrees alone are shown, if any. */
  readonly isolated: () => Optional<ReadonlySet<EntityRef>>;
  /** Hides the Entity and its descendants, or takes its own mark off again. */
  toggle(ref: EntityRef): void;
  /** Shows the Entities' subtrees alone, or with none everything again. */
  isolate(refs: Optional<readonly EntityRef[]>): void;
  showAll(): void;
  /** Whether `e` is hidden by its own mark, an ancestor's, the isolation, or not at all. */
  hiddenBy(e: TreeEntity, entities: Entities): Optional<"self" | "ancestor" | "isolation">;
  /** The `render.set_hidden` params that hide what `hiddenBy` hides, by the tree's Entities. */
  setHiddenParams(entities: Entities): { entities: number[]; only?: true };
}

export function renderHiding(): RenderHiding {
  const hidden = state<ReadonlySet<EntityRef>>(new Set());
  const isolated = state<Optional<ReadonlySet<EntityRef>>>(undefined);
  const hiddenBy: RenderHiding["hiddenBy"] = (e, entities) => {
    if (hidden.get().has(entityRef(e))) return "self";
    const roots = isolated.get();
    let inRoot = roots === undefined;
    for (const at of selfAndAncestors(e, entities)) {
      const ref = entityRef(at);
      if (at !== e && hidden.get().has(ref)) return "ancestor";
      if (roots?.has(ref)) inRoot = true;
    }
    return inRoot ? undefined : "isolation";
  };
  return {
    hidden: hidden.get,
    isolated: isolated.get,
    toggle(ref) {
      const next = new Set(hidden.get());
      if (!next.delete(ref)) next.add(ref);
      hidden.set(next);
    },
    isolate: (refs) => isolated.set(refs && new Set(refs)),
    showAll() {
      hidden.set(new Set());
      isolated.set(undefined);
    },
    hiddenBy,
    setHiddenParams(entities) {
      const all = [...entities.values()];
      // Isolating, the Entities drawn are listed, so those the tree has not seen yet stay hidden.
      if (isolated.get() !== undefined)
        return {
          entities: all.filter((e) => !hiddenBy(e, entities)).map((e) => e.entity),
          only: true,
        };
      return { entities: all.filter((e) => hiddenBy(e, entities)).map((e) => e.entity) };
    },
  };
}

/** The Edit App's hiding, kept with its Undo stack, which lasts through its rebuilds and Play. */
export const renderHidingOf: (undo: UndoStack) => RenderHiding = keptWith<UndoStack, RenderHiding>(
  renderHiding,
);

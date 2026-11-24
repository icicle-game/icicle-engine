import {
  ChildOf,
  type Component,
  ComponentKind,
  type ComponentValue,
  component,
  definePlugin,
  type Entity,
  enumOf,
  type Field,
  type Plugin,
  PostUpdate,
  query,
  read,
  readMessages,
  removed,
  type System,
  system,
  TransformPlugin,
  write,
} from "@icicle-engine/core";

/** Whether the Entity may be drawn: "hidden" hides it and its descendants. No Visibility reads as "inherited". */
export const Visibility: Component<{ readonly mode: Field<"inherited" | "hidden"> }> = component(
  "icicle.Visibility",
  1,
  { mode: enumOf("inherited", "hidden") },
  { track: true },
);
export type Visibility = ComponentValue<typeof Visibility>;

/** Derived: "hidden" when the Entity or an ancestor along ChildOf has Visibility "hidden". */
export const InheritedVisibility: Component<{ readonly state: Field<"visible" | "hidden"> }> =
  component(
    "icicle.InheritedVisibility",
    1,
    { state: enumOf("visible", "hidden") },
    { derived: true },
  );
export type InheritedVisibility = ComponentValue<typeof InheritedVisibility>;

/**
 * Whether Extract places the Entity. Everything that draws Entities places only those this
 * accepts, and frees the Pool slots of the rest, so every pass and pick skips them alike.
 */
export function drawn(inherited: Readonly<InheritedVisibility>): boolean {
  return inherited.state === "visible";
}

const isEmpty = (chunks: Iterable<unknown>) => chunks[Symbol.iterator]().next().done;

const propagate: System = system(
  "icicle.visibility.propagate",
  {
    states: query([read(InheritedVisibility)]),
    // Only `get` reaches this write Query, so only the Chunks of Entities whose value changes count as changed.
    inherited: query([write(InheritedVisibility)]),
    modes: query([read(Visibility)]),
    parents: query([read(ChildOf)]),
    toggled: query([], { changed: [Visibility] }),
    reparented: query([], { changed: [ChildOf] }),
    // Rows that moved Chunk: new Entities, and ones that gained or lost a Component.
    moved: query([], { changed: [InheritedVisibility] }),
    // A node without Inherited Visibility that loses Visibility or ChildOf changes no Chunk above.
    unset: readMessages(removed(Visibility)),
    orphaned: readMessages(removed(ChildOf)),
  },
  ({ states, inherited, modes, parents, toggled, reparented, moved, unset, orphaned }) => {
    const removals = [...unset].length + [...orphaned].length;
    if (removals === 0 && [toggled, reparented, moved].every((q) => isEmpty(q.chunks()))) return;

    // shortcut: any change walks every Entity, O(n); walk only the changed subtrees once a profile shows this past ~0.5 ms.
    const hidden = new Map<Entity, boolean>();
    const hiddenOf = (e: Entity): boolean => {
      const chain: Entity[] = [];
      let at: Entity | undefined = e;
      let h = false;
      while (at !== undefined) {
        const known = hidden.get(at);
        if (known !== undefined) {
          h = known;
          break;
        }
        chain.push(at);
        at = parents.get(at)?.[0].parent;
      }
      for (let i = chain.length - 1; i >= 0; i--) {
        const link = chain[i] as Entity;
        h ||= modes.get(link)?.[0].mode === "hidden";
        hidden.set(link, h);
      }
      return h;
    };
    states.forEach((current, e) => {
      const state = hiddenOf(e) ? "hidden" : "visible";
      if (current.state === state) return;
      const [row] = inherited.get(e) ?? [];
      if (row) row.state = state;
    });
  },
);

/** Visibility and Inherited Visibility, which `icicle.visibility.propagate` derives in postUpdate. */
export const VisibilityPlugin: Plugin = definePlugin({
  name: "icicle.visibility",
  requires: [TransformPlugin],
  build(app) {
    app
      .add(ComponentKind, Visibility)
      .add(ComponentKind, InheritedVisibility)
      .addSystems(PostUpdate, [propagate], { after: ["icicle.transform"] });
  },
});

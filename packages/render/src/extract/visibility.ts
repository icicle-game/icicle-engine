import {
  ChildOf,
  type Component,
  ComponentKind,
  type ComponentValue,
  component,
  definePlugin,
  type Entity,
  type EntityRef,
  entityRef,
  enumOf,
  type Field,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type ObjectResource,
  type Optional,
  objectResource,
  type Plugin,
  PostUpdate,
  query,
  ResourceKind,
  read,
  readMessages,
  removed,
  resolveEntity,
  type System,
  schema,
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

/** Render Hiding: the Entities no View draws, or with `only` the only ones drawn. Not state. */
export interface RenderHidden {
  readonly entities: ReadonlySet<Entity>;
  readonly only: boolean;
  /** Bumped on every change, so Extract knows to place every Entity again. */
  readonly version: number;
}

export const RenderHidden: ObjectResource<RenderHidden> = objectResource<RenderHidden>(
  "icicle.RenderHidden",
  1,
  { state: false },
);

/**
 * Whether Extract places the Entity: visible in the tree and not hidden render-side. Everything
 * that draws Entities places only those this accepts, and frees the Pool slots of the rest, so
 * every pass and pick skips them alike.
 */
export function drawn(
  inherited: Readonly<InheritedVisibility>,
  hidden: Optional<RenderHidden>,
  e: Entity,
): boolean {
  return inherited.state === "visible" && (!hidden || hidden.entities.has(e) === hidden.only);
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
      let at: Optional<Entity> = e;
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

type SetHiddenParams = { entities: EntityRef[]; only?: Optional<boolean> };

const setHidden: InspectionMethod<SetHiddenParams, Record<never, never>> = inspectionMethod({
  id: "render.set_hidden",
  summary:
    "Sets Render Hiding: from the next frame on, no View draws, shadows, outlines or picks the given Entities, or with only every Entity but them; [] without only clears it. Descendants are not implied. The World is unchanged.",
  effect: "control",
  params: schema.object({
    entities: schema.array(entityRef),
    only: schema.optional(schema.boolean()),
  }),
  result: schema.object({}),
  handle({ entities, only = false }, app) {
    const set = new Set(entities.map((r, i) => resolveEntity(app.world, r, `entities[${i}]`)));
    const { version } = app.world.resource(RenderHidden) as RenderHidden;
    app.world.insertResource(RenderHidden, { entities: set, only, version: version + 1 });
    return {};
  },
});

/**
 * Visibility and Inherited Visibility, which `icicle.visibility.propagate` derives in postUpdate,
 * and Render Hiding, which `render.set_hidden` sets.
 */
export const VisibilityPlugin: Plugin = definePlugin({
  name: "icicle.visibility",
  requires: [TransformPlugin],
  build(app) {
    app
      .add(ComponentKind, Visibility)
      .add(ComponentKind, InheritedVisibility)
      .add(ResourceKind, RenderHidden)
      .add(InspectionMethodKind, setHidden)
      .addSystems(PostUpdate, [propagate], { after: ["icicle.transform"] });
  },
  start({ world }) {
    world.insertResource(RenderHidden, { entities: new Set<Entity>(), only: false, version: 0 });
  },
});

declare module "@icicle-engine/core/protocol-client" {
  interface InspectionMethods {
    "render.set_hidden": { params: SetHiddenParams; result: Record<never, never> };
  }
}

// PROTOTYPE Style B: Zero-Class Self-Contained Descriptors (interface + defineComponent<T> + tuple defineSystem + declarativePlugin)
import {
  animatable,
  ChildOf,
  type Entity,
  entityRef,
  enumOf,
  f32,
  globalMatrix,
  hierarchy,
  mat3x4f,
  type ObjectResource,
  type Optional,
  objectResource,
  POSE,
  type Plugin,
  PostUpdate,
  readMessages,
  removed,
  res,
  resolveEntity,
  schema,
  Time,
  type Tuple,
  Update,
  vec3f,
  vec4f,
  zeroReadsAs,
} from "@icicle-engine/core";
import {
  declarativePlugin,
  defineComponent,
  defineMethod,
  defineSystem,
  opt,
  parallelQuery,
  query,
  read,
  systemSet,
  type TypedComponent,
  write,
} from "./mini-dsl.ts";

// ===========================================================================
// Module 1: TransformPlugin
// ===========================================================================

export interface GlobalTransformB {
  matrix: Tuple<number, 12>;
}
export const GlobalTransformB: TypedComponent<GlobalTransformB> = defineComponent(
  "icicle.GlobalTransform",
  { matrix: mat3x4f },
  { derived: true },
);

export interface TransformB {
  translation: Tuple<number, 3>;
  rotation: Tuple<number, 4>;
  scale: Tuple<number, 3>;
}
export const TransformB: TypedComponent<TransformB> = defineComponent(
  "icicle.Transform",
  {
    translation: animatable(vec3f),
    rotation: animatable(zeroReadsAs(vec4f, [0, 0, 0, 1]), "rotation"),
    scale: animatable(zeroReadsAs(vec3f, [1, 1, 1])),
  },
  { requires: [GlobalTransformB] },
);

const propagateTransformB = defineSystem({
  id: "icicle.transform.propagate",
  on: PostUpdate,
  in: ["icicle.transform"],
  before: [POSE],
  params: [
    parallelQuery([opt(ChildOf)], { with: [TransformB, GlobalTransformB], partitions: 8 }),
    query([read(TransformB), write(GlobalTransformB)]),
    query([read(GlobalTransformB)], { with: [TransformB] }),
    query([], { changed: [TransformB] }),
    query([], { changed: [ChildOf] }),
    query([], { without: [TransformB], changed: [GlobalTransformB] }),
    hierarchy(),
  ],
  run(candidates, transforms, nodes, moved, reparented, orphaning, h) {
    if ([moved, reparented, orphaning].every((q) => q.chunks()[Symbol.iterator]().next().done)) {
      return;
    }
    const stack: { entity: Entity; parent?: readonly number[]; dirty: boolean }[] = [];
    candidates.forEach((childOf, root) => {
      const parent = childOf?.parent;
      if (parent !== undefined && nodes.get(parent)) return;
      stack.push({ entity: root, dirty: parent !== undefined && !!orphaning.get(parent) });
      while (stack.length > 0) {
        const next = stack.pop() as (typeof stack)[number];
        const dirty =
          next.dirty ||
          moved.get(next.entity) !== undefined ||
          reparented.get(next.entity) !== undefined;
        const children = h.children(next.entity);
        let matrix: readonly number[];
        if (dirty) {
          const row = transforms.get(next.entity);
          if (!row) continue;
          const [t, g] = row;
          g.matrix = globalMatrix(t, next.parent);
          matrix = g.matrix;
        } else {
          if (children.length === 0) continue;
          const row = nodes.get(next.entity);
          if (!row) continue;
          matrix = row[0].matrix;
        }
        for (const entity of children) stack.push({ entity, parent: matrix, dirty });
      }
    });
  },
});

export const TransformPluginB: Plugin = declarativePlugin({
  name: "icicle.transform",
  register: [
    GlobalTransformB,
    TransformB,
    systemSet("icicle.transform"),
    systemSet(POSE),
    propagateTransformB,
  ],
});

// ===========================================================================
// Module 2: VisibilityPlugin
// ===========================================================================

export interface VisibilityB {
  mode: "inherited" | "hidden";
}
export const VisibilityB: TypedComponent<VisibilityB> = defineComponent(
  "icicle.Visibility",
  { mode: enumOf("inherited", "hidden") },
  { track: true },
);

export interface InheritedVisibilityB {
  state: "visible" | "hidden";
}
export const InheritedVisibilityB: TypedComponent<InheritedVisibilityB> = defineComponent(
  "icicle.InheritedVisibility",
  { state: enumOf("visible", "hidden") },
  { derived: true },
);

export interface RenderHiddenB {
  readonly entities: ReadonlySet<Entity>;
  readonly only: boolean;
  readonly version: number;
}
export const RenderHiddenB: ObjectResource<RenderHiddenB> = objectResource<RenderHiddenB>(
  "icicle.RenderHidden",
  1,
  { state: false },
);

const propagateVisibilityB = defineSystem({
  id: "icicle.visibility.propagate",
  on: PostUpdate,
  params: [
    query([read(InheritedVisibilityB)]),
    query([write(InheritedVisibilityB)]),
    query([read(VisibilityB)]),
    query([read(ChildOf)]),
    query([], { changed: [VisibilityB] }),
    query([], { changed: [ChildOf] }),
    query([], { changed: [InheritedVisibilityB] }),
    readMessages(removed(VisibilityB)),
    readMessages(removed(ChildOf)),
  ],
  run(states, inherited, modes, parents, toggled, reparented, moved, unset, orphaned) {
    const isEmpty = (chunks: Iterable<unknown>) => chunks[Symbol.iterator]().next().done;
    const removals = [...unset].length + [...orphaned].length;
    if (removals === 0 && [toggled, reparented, moved].every((q) => isEmpty(q.chunks()))) return;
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
});

const setHiddenB = defineMethod({
  id: "render.set_hidden",
  summary: "Sets Render Hiding for the given Entities.",
  effect: "control",
  params: schema.object({
    entities: schema.array(entityRef),
    only: schema.optional(schema.boolean()),
  }),
  result: schema.object({}),
  handle({ entities, only = false }, app) {
    const set = new Set(entities.map((r, i) => resolveEntity(app.world, r, `entities[${i}]`)));
    const { version } = app.world.resource(RenderHiddenB) as RenderHiddenB;
    app.world.insertResource(RenderHiddenB, { entities: set, only, version: version + 1 });
    return {};
  },
});

export const VisibilityPluginB: Plugin = declarativePlugin({
  name: "icicle.visibility",
  requires: [TransformPluginB],
  register: [
    VisibilityB,
    InheritedVisibilityB,
    RenderHiddenB,
    propagateVisibilityB,
    setHiddenB,
  ],
  start({ world }) {
    world.insertResource(RenderHiddenB, { entities: new Set<Entity>(), only: false, version: 0 });
  },
});

// ===========================================================================
// Module 3: Game (templates/3d/src/game.ts)
// ===========================================================================

export interface SpinB {
  speed: number;
}
export const SpinB: TypedComponent<SpinB> = defineComponent("game.Spin", { speed: f32 });

const spinB = defineSystem({
  id: "game.spin",
  on: Update,
  params: [query([read(SpinB), write(TransformB)]), res(Time)],
  run(q, time) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

export const GamePluginB: Plugin = declarativePlugin({
  name: "game",
  requires: [TransformPluginB, VisibilityPluginB],
  register: [SpinB, spinB],
});

// PROTOTYPE Style B-2A: Functional (Tuple for short Systems + Named Object `run(p)` for complex Systems + named parallelQuery)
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
// Module 1: TransformPlugin (7 params -> Named Object `run(p)`, parallel keeps "candidates")
// ===========================================================================

export interface GlobalTransform2A {
  matrix: Tuple<number, 12>;
}
export const GlobalTransform2A: TypedComponent<GlobalTransform2A> = defineComponent(
  "icicle.GlobalTransform",
  { matrix: mat3x4f },
  { derived: true },
);

export interface Transform2A {
  translation: Tuple<number, 3>;
  rotation: Tuple<number, 4>;
  scale: Tuple<number, 3>;
}
export const Transform2A: TypedComponent<Transform2A> = defineComponent(
  "icicle.Transform",
  {
    translation: animatable(vec3f),
    rotation: animatable(zeroReadsAs(vec4f, [0, 0, 0, 1]), "rotation"),
    scale: animatable(zeroReadsAs(vec3f, [1, 1, 1])),
  },
  { requires: [GlobalTransform2A] },
);

const propagateTransform2A = defineSystem({
  id: "icicle.transform.propagate",
  on: PostUpdate,
  in: ["icicle.transform"],
  before: [POSE],
  params: {
    candidates: parallelQuery([opt(ChildOf)], {
      with: [Transform2A, GlobalTransform2A],
      partitions: 8,
    }),
    transforms: query([read(Transform2A), write(GlobalTransform2A)]),
    nodes: query([read(GlobalTransform2A)], { with: [Transform2A] }),
    moved: query([], { changed: [Transform2A] }),
    reparented: query([], { changed: [ChildOf] }),
    orphaning: query([], { without: [Transform2A], changed: [GlobalTransform2A] }),
    hierarchy: hierarchy(),
  },
  run(p) {
    if (
      [p.moved, p.reparented, p.orphaning].every((q) => q.chunks()[Symbol.iterator]().next().done)
    ) {
      return;
    }
    const stack: { entity: Entity; parent?: readonly number[]; dirty: boolean }[] = [];
    p.candidates.forEach((childOf, root) => {
      const parent = childOf?.parent;
      if (parent !== undefined && p.nodes.get(parent)) return;
      stack.push({ entity: root, dirty: parent !== undefined && !!p.orphaning.get(parent) });
      while (stack.length > 0) {
        const next = stack.pop() as (typeof stack)[number];
        const dirty =
          next.dirty ||
          p.moved.get(next.entity) !== undefined ||
          p.reparented.get(next.entity) !== undefined;
        const children = p.hierarchy.children(next.entity);
        let matrix: readonly number[];
        if (dirty) {
          const row = p.transforms.get(next.entity);
          if (!row) continue;
          const [t, g] = row;
          g.matrix = globalMatrix(t, next.parent);
          matrix = g.matrix;
        } else {
          if (children.length === 0) continue;
          const row = p.nodes.get(next.entity);
          if (!row) continue;
          matrix = row[0].matrix;
        }
        for (const entity of children) stack.push({ entity, parent: matrix, dirty });
      }
    });
  },
});

export const TransformPlugin2A: Plugin = declarativePlugin({
  name: "icicle.transform",
  register: [
    GlobalTransform2A,
    Transform2A,
    systemSet("icicle.transform"),
    systemSet(POSE),
    propagateTransform2A,
  ],
});

// ===========================================================================
// Module 2: VisibilityPlugin (9 params -> Named Object `run(p)`, zero key duplication)
// ===========================================================================

export interface Visibility2A {
  mode: "inherited" | "hidden";
}
export const Visibility2A: TypedComponent<Visibility2A> = defineComponent(
  "icicle.Visibility",
  { mode: enumOf("inherited", "hidden") },
  { track: true },
);

export interface InheritedVisibility2A {
  state: "visible" | "hidden";
}
export const InheritedVisibility2A: TypedComponent<InheritedVisibility2A> = defineComponent(
  "icicle.InheritedVisibility",
  { state: enumOf("visible", "hidden") },
  { derived: true },
);

export interface RenderHidden2A {
  readonly entities: ReadonlySet<Entity>;
  readonly only: boolean;
  readonly version: number;
}
export const RenderHidden2A: ObjectResource<RenderHidden2A> = objectResource<RenderHidden2A>(
  "icicle.RenderHidden",
  1,
  { state: false },
);

const propagateVisibility2A = defineSystem({
  id: "icicle.visibility.propagate",
  on: PostUpdate,
  params: {
    states: query([read(InheritedVisibility2A)]),
    inherited: query([write(InheritedVisibility2A)]),
    modes: query([read(Visibility2A)]),
    parents: query([read(ChildOf)]),
    toggled: query([], { changed: [Visibility2A] }),
    reparented: query([], { changed: [ChildOf] }),
    moved: query([], { changed: [InheritedVisibility2A] }),
    unset: readMessages(removed(Visibility2A)),
    orphaned: readMessages(removed(ChildOf)),
  },
  run(p) {
    const isEmpty = (chunks: Iterable<unknown>) => chunks[Symbol.iterator]().next().done;
    const removals = [...p.unset].length + [...p.orphaned].length;
    if (removals === 0 && [p.toggled, p.reparented, p.moved].every((q) => isEmpty(q.chunks()))) {
      return;
    }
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
        at = p.parents.get(at)?.[0].parent;
      }
      for (let i = chain.length - 1; i >= 0; i--) {
        const link = chain[i] as Entity;
        h ||= p.modes.get(link)?.[0].mode === "hidden";
        hidden.set(link, h);
      }
      return h;
    };
    p.states.forEach((current, e) => {
      const state = hiddenOf(e) ? "hidden" : "visible";
      if (current.state === state) return;
      const [row] = p.inherited.get(e) ?? [];
      if (row) row.state = state;
    });
  },
});

const setHidden2A = defineMethod({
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
    const { version } = app.world.resource(RenderHidden2A) as RenderHidden2A;
    app.world.insertResource(RenderHidden2A, { entities: set, only, version: version + 1 });
    return {};
  },
});

export const VisibilityPlugin2A: Plugin = declarativePlugin({
  name: "icicle.visibility",
  requires: [TransformPlugin2A],
  register: [
    Visibility2A,
    InheritedVisibility2A,
    RenderHidden2A,
    propagateVisibility2A,
    setHidden2A,
  ],
  start({ world }) {
    world.insertResource(RenderHidden2A, { entities: new Set<Entity>(), only: false, version: 0 });
  },
});

// ===========================================================================
// Module 3: Game (2 params -> Positional Tuple, ultra concise)
// ===========================================================================

export interface Spin2A {
  speed: number;
}
export const Spin2A: TypedComponent<Spin2A> = defineComponent("game.Spin", { speed: f32 });

const spin2A = defineSystem({
  id: "game.spin",
  on: Update,
  params: [query([read(Spin2A), write(Transform2A)]), res(Time)],
  run(q, time) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

export const GamePlugin2A: Plugin = declarativePlugin({
  name: "game",
  requires: [TransformPlugin2A, VisibilityPlugin2A],
  register: [Spin2A, spin2A],
});

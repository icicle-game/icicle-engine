// PROTOTYPE Style B-2B: Functional Hooks / Setup-Closure (`setupSystem(id, meta, (use) => () => {})`)
import {
  animatable,
  ChildOf,
  type Entity,
  entityRef,
  enumOf,
  f32,
  globalMatrix,
  mat3x4f,
  type ObjectResource,
  type Optional,
  objectResource,
  POSE,
  type Plugin,
  PostUpdate,
  removed,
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
  opt,
  read,
  setupSystem,
  systemSet,
  type TypedComponent,
  write,
} from "./mini-dsl.ts";

// ===========================================================================
// Module 1: TransformPlugin (Setup Closure — local consts, zero `p.` / `this.`)
// ===========================================================================

export interface GlobalTransform2B {
  matrix: Tuple<number, 12>;
}
export const GlobalTransform2B: TypedComponent<GlobalTransform2B> = defineComponent(
  "icicle.GlobalTransform",
  { matrix: mat3x4f },
  { derived: true },
);

export interface Transform2B {
  translation: Tuple<number, 3>;
  rotation: Tuple<number, 4>;
  scale: Tuple<number, 3>;
}
export const Transform2B: TypedComponent<Transform2B> = defineComponent(
  "icicle.Transform",
  {
    translation: animatable(vec3f),
    rotation: animatable(zeroReadsAs(vec4f, [0, 0, 0, 1]), "rotation"),
    scale: animatable(zeroReadsAs(vec3f, [1, 1, 1])),
  },
  { requires: [GlobalTransform2B] },
);

const propagateTransform2B = setupSystem(
  "icicle.transform.propagate",
  { on: PostUpdate, in: ["icicle.transform"], before: [POSE] },
  (use) => {
    const candidates = use.parallelQuery("candidates", [opt(ChildOf)], {
      with: [Transform2B, GlobalTransform2B],
      partitions: 8,
    });
    const transforms = use.query([read(Transform2B), write(GlobalTransform2B)]);
    const nodes = use.query([read(GlobalTransform2B)], { with: [Transform2B] });
    const moved = use.query([], { changed: [Transform2B] });
    const reparented = use.query([], { changed: [ChildOf] });
    const orphaning = use.query([], { without: [Transform2B], changed: [GlobalTransform2B] });
    const hierarchy = use.hierarchy();

    return () => {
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
          const children = hierarchy.children(next.entity);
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
    };
  },
);

export const TransformPlugin2B: Plugin = declarativePlugin({
  name: "icicle.transform",
  register: [
    GlobalTransform2B,
    Transform2B,
    systemSet("icicle.transform"),
    systemSet(POSE),
    propagateTransform2B,
  ],
});

// ===========================================================================
// Module 2: VisibilityPlugin (9 params -> plain local consts, zero destructuring)
// ===========================================================================

export interface Visibility2B {
  mode: "inherited" | "hidden";
}
export const Visibility2B: TypedComponent<Visibility2B> = defineComponent(
  "icicle.Visibility",
  { mode: enumOf("inherited", "hidden") },
  { track: true },
);

export interface InheritedVisibility2B {
  state: "visible" | "hidden";
}
export const InheritedVisibility2B: TypedComponent<InheritedVisibility2B> = defineComponent(
  "icicle.InheritedVisibility",
  { state: enumOf("visible", "hidden") },
  { derived: true },
);

export interface RenderHidden2B {
  readonly entities: ReadonlySet<Entity>;
  readonly only: boolean;
  readonly version: number;
}
export const RenderHidden2B: ObjectResource<RenderHidden2B> = objectResource<RenderHidden2B>(
  "icicle.RenderHidden",
  1,
  { state: false },
);

const propagateVisibility2B = setupSystem(
  "icicle.visibility.propagate",
  { on: PostUpdate },
  (use) => {
    const states = use.query([read(InheritedVisibility2B)]);
    const inherited = use.query([write(InheritedVisibility2B)]);
    const modes = use.query([read(Visibility2B)]);
    const parents = use.query([read(ChildOf)]);
    const toggled = use.query([], { changed: [Visibility2B] });
    const reparented = use.query([], { changed: [ChildOf] });
    const moved = use.query([], { changed: [InheritedVisibility2B] });
    const unset = use.readMessages(removed(Visibility2B));
    const orphaned = use.readMessages(removed(ChildOf));
    // Note: if reading an ObjectResource here, e.g. `const hiddenRes = use.res(RenderHidden2B)`,
    // you would read the latest reference via `hiddenRes.get()` inside the returned runner.

    return () => {
      const isEmpty = (chunks: Iterable<unknown>) => chunks[Symbol.iterator]().next().done;
      const removals = [...unset].length + [...orphaned].length;
      if (removals === 0 && [toggled, reparented, moved].every((q) => isEmpty(q.chunks()))) {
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
    };
  },
);

const setHidden2B = defineMethod({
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
    const { version } = app.world.resource(RenderHidden2B) as RenderHidden2B;
    app.world.insertResource(RenderHidden2B, { entities: set, only, version: version + 1 });
    return {};
  },
});

export const VisibilityPlugin2B: Plugin = declarativePlugin({
  name: "icicle.visibility",
  requires: [TransformPlugin2B],
  register: [
    Visibility2B,
    InheritedVisibility2B,
    RenderHidden2B,
    propagateVisibility2B,
    setHidden2B,
  ],
  start({ world }) {
    world.insertResource(RenderHidden2B, { entities: new Set<Entity>(), only: false, version: 0 });
  },
});

// ===========================================================================
// Module 3: Game (Setup Closure — uniform for 2 params and 9 params alike!)
// ===========================================================================

export interface Spin2B {
  speed: number;
}
export const Spin2B: TypedComponent<Spin2B> = defineComponent("game.Spin", { speed: f32 });

const spin2B = setupSystem("game.spin", { on: Update }, (use) => {
  const q = use.query([read(Spin2B), write(Transform2B)]);
  const time = use.res(Time);

  return () => {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  };
});

export const GamePlugin2B: Plugin = declarativePlugin({
  name: "game",
  requires: [TransformPlugin2B, VisibilityPlugin2B],
  register: [Spin2B, spin2B],
});

// PROTOTYPE Style C: Hybrid (Class for Data Schemas + Stateless Self-Contained Descriptors for Systems/Methods + Declarative Plugin)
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
  type Optional,
  POSE,
  type Plugin,
  PostUpdate,
  readMessages,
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
  ComponentDef,
  type ComponentToken,
  declarativePlugin,
  defineMethod,
  defineSystem,
  field,
  ObjectResourceDef,
  opt,
  parallelQuery,
  query,
  read,
  removed,
  systemSet,
  toResource,
  write,
} from "./mini-dsl.ts";

// ===========================================================================
// Module 1: TransformPlugin
// ===========================================================================

export class GlobalTransformC extends ComponentDef {
  static readonly id = "icicle.GlobalTransform";
  static readonly derived = true;
  matrix: Tuple<number, 12> = field(mat3x4f);
}

export class TransformC extends ComponentDef {
  static readonly id = "icicle.Transform";
  static readonly requires: readonly ComponentToken[] = [GlobalTransformC];
  translation: Tuple<number, 3> = field(animatable(vec3f));
  rotation: Tuple<number, 4> = field(animatable(zeroReadsAs(vec4f, [0, 0, 0, 1]), "rotation"));
  scale: Tuple<number, 3> = field(animatable(zeroReadsAs(vec3f, [1, 1, 1])));
}

const propagateTransformC = defineSystem({
  id: "icicle.transform.propagate",
  on: PostUpdate,
  in: ["icicle.transform"],
  before: [POSE],
  params: [
    parallelQuery([opt(ChildOf)], { with: [TransformC, GlobalTransformC], partitions: 8 }),
    query([read(TransformC), write(GlobalTransformC)]),
    query([read(GlobalTransformC)], { with: [TransformC] }),
    query([], { changed: [TransformC] }),
    query([], { changed: [ChildOf] }),
    query([], { without: [TransformC], changed: [GlobalTransformC] }),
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

export const TransformPluginC: Plugin = declarativePlugin({
  name: "icicle.transform",
  register: [
    GlobalTransformC,
    TransformC,
    systemSet("icicle.transform"),
    systemSet(POSE),
    propagateTransformC,
  ],
});

// ===========================================================================
// Module 2: VisibilityPlugin
// ===========================================================================

export class VisibilityC extends ComponentDef {
  static readonly id = "icicle.Visibility";
  static readonly track = true;
  mode: "inherited" | "hidden" = field(enumOf("inherited", "hidden"));
}

export class InheritedVisibilityC extends ComponentDef {
  static readonly id = "icicle.InheritedVisibility";
  static readonly derived = true;
  state: "visible" | "hidden" = field(enumOf("visible", "hidden"));
}

export class RenderHiddenC extends ObjectResourceDef {
  static readonly id = "icicle.RenderHidden";
  declare readonly entities: ReadonlySet<Entity>;
  declare readonly only: boolean;
  declare readonly version: number;
}

const propagateVisibilityC = defineSystem({
  id: "icicle.visibility.propagate",
  on: PostUpdate,
  params: [
    query([read(InheritedVisibilityC)]),
    query([write(InheritedVisibilityC)]),
    query([read(VisibilityC)]),
    query([read(ChildOf)]),
    query([], { changed: [VisibilityC] }),
    query([], { changed: [ChildOf] }),
    query([], { changed: [InheritedVisibilityC] }),
    readMessages(removed(VisibilityC)),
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

const setHiddenC = defineMethod({
  id: "render.set_hidden",
  summary: "Sets Render Hiding for the given Entities.",
  effect: "control",
  params: schema.object({
    entities: schema.array(entityRef),
    only: schema.optional(schema.boolean()),
  }),
  result: schema.object({}),
  handle({ entities, only = false }, app) {
    const res = toResource(RenderHiddenC);
    const set = new Set(entities.map((r, i) => resolveEntity(app.world, r, `entities[${i}]`)));
    const { version } = app.world.resource(res) as RenderHiddenC;
    app.world.insertResource(res, { entities: set, only, version: version + 1 });
    return {};
  },
});

export const VisibilityPluginC: Plugin = declarativePlugin({
  name: "icicle.visibility",
  requires: [TransformPluginC],
  register: [
    VisibilityC,
    InheritedVisibilityC,
    RenderHiddenC,
    propagateVisibilityC,
    setHiddenC,
  ],
  start({ world }) {
    world.insertResource(toResource(RenderHiddenC), {
      entities: new Set<Entity>(),
      only: false,
      version: 0,
    });
  },
});

// ===========================================================================
// Module 3: Game (templates/3d/src/game.ts)
// ===========================================================================

export class SpinC extends ComponentDef {
  static readonly id = "game.Spin";
  speed: number = field(f32);
}

const spinC = defineSystem({
  id: "game.spin",
  on: Update,
  params: [query([read(SpinC), write(TransformC)]), res(Time)],
  run(q, time) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

export const GamePluginC: Plugin = declarativePlugin({
  name: "game",
  requires: [TransformPluginC, VisibilityPluginC],
  register: [SpinC, spinC],
});

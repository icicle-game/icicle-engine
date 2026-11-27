// PROTOTYPE Style A: Full Class-based Declarative (Component / Resource / System / Method / Plugin all classes)
import {
  type App,
  animatable,
  ChildOf,
  type Entity,
  type EntityRef,
  entityRef,
  enumOf,
  f32,
  globalMatrix,
  mat3x4f,
  type Optional,
  POSE,
  type PluginContext,
  PostUpdate,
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
  type DeclarativeEntry,
  field,
  MethodDef,
  ObjectResourceDef,
  opt,
  PluginDef,
  type PluginToken,
  read,
  removed,
  SystemDef,
  systemSet,
  toResource,
  useHierarchy,
  useParallelQuery,
  useQuery,
  useReadMessages,
  useRes,
  write,
} from "./mini-dsl.ts";

// ===========================================================================
// Module 1: TransformPlugin (Component + Derived + Sliced Parallel System)
// ===========================================================================

export class GlobalTransformA extends ComponentDef {
  static readonly id = "icicle.GlobalTransform";
  static readonly derived = true;
  matrix: Tuple<number, 12> = field(mat3x4f);
}

export class TransformA extends ComponentDef {
  static readonly id = "icicle.Transform";
  static readonly requires: readonly ComponentToken[] = [GlobalTransformA];
  translation: Tuple<number, 3> = field(animatable(vec3f));
  rotation: Tuple<number, 4> = field(animatable(zeroReadsAs(vec4f, [0, 0, 0, 1]), "rotation"));
  scale: Tuple<number, 3> = field(animatable(zeroReadsAs(vec3f, [1, 1, 1])));
}

class PropagateTransformA extends SystemDef {
  static readonly id = "icicle.transform.propagate";
  static readonly on = PostUpdate;
  static readonly in = ["icicle.transform"] as const;
  static readonly before = [POSE] as const;

  readonly candidates = useParallelQuery([opt(ChildOf)], {
    with: [TransformA, GlobalTransformA],
    partitions: 8,
  });
  readonly transforms = useQuery([read(TransformA), write(GlobalTransformA)]);
  readonly nodes = useQuery([read(GlobalTransformA)], { with: [TransformA] });
  readonly moved = useQuery([], { changed: [TransformA] });
  readonly reparented = useQuery([], { changed: [ChildOf] });
  readonly orphaning = useQuery([], { without: [TransformA], changed: [GlobalTransformA] });
  readonly hierarchy = useHierarchy();

  run(): void {
    if (
      [this.moved, this.reparented, this.orphaning].every(
        (q) => q.chunks()[Symbol.iterator]().next().done,
      )
    ) {
      return;
    }
    const stack: { entity: Entity; parent?: readonly number[]; dirty: boolean }[] = [];
    this.candidates.forEach((childOf, root) => {
      const parent = childOf?.parent;
      if (parent !== undefined && this.nodes.get(parent)) return;
      stack.push({ entity: root, dirty: parent !== undefined && !!this.orphaning.get(parent) });
      while (stack.length > 0) {
        const next = stack.pop() as (typeof stack)[number];
        const dirty =
          next.dirty ||
          this.moved.get(next.entity) !== undefined ||
          this.reparented.get(next.entity) !== undefined;
        const children = this.hierarchy.children(next.entity);
        let matrix: readonly number[];
        if (dirty) {
          const row = this.transforms.get(next.entity);
          if (!row) continue;
          const [t, g] = row;
          g.matrix = globalMatrix(t, next.parent);
          matrix = g.matrix;
        } else {
          if (children.length === 0) continue;
          const row = this.nodes.get(next.entity);
          if (!row) continue;
          matrix = row[0].matrix;
        }
        for (const entity of children) stack.push({ entity, parent: matrix, dirty });
      }
    });
  }
}

export class TransformPluginA extends PluginDef {
  static readonly id = "icicle.transform";
  static readonly entries: readonly DeclarativeEntry[] = [
    GlobalTransformA,
    TransformA,
    systemSet("icicle.transform"),
    systemSet(POSE),
    PropagateTransformA,
  ];
}

// ===========================================================================
// Module 2: VisibilityPlugin (Component + ObjectResource + 9-param System + InspectionMethod)
// ===========================================================================

export class VisibilityA extends ComponentDef {
  static readonly id = "icicle.Visibility";
  static readonly track = true;
  mode: "inherited" | "hidden" = field(enumOf("inherited", "hidden"));
}

export class InheritedVisibilityA extends ComponentDef {
  static readonly id = "icicle.InheritedVisibility";
  static readonly derived = true;
  state: "visible" | "hidden" = field(enumOf("visible", "hidden"));
}

export class RenderHiddenA extends ObjectResourceDef {
  static readonly id = "icicle.RenderHidden";
  declare readonly entities: ReadonlySet<Entity>;
  declare readonly only: boolean;
  declare readonly version: number;
}

class PropagateVisibilityA extends SystemDef {
  static readonly id = "icicle.visibility.propagate";
  static readonly on = PostUpdate;

  readonly states = useQuery([read(InheritedVisibilityA)]);
  readonly inherited = useQuery([write(InheritedVisibilityA)]);
  readonly modes = useQuery([read(VisibilityA)]);
  readonly parents = useQuery([read(ChildOf)]);
  readonly toggled = useQuery([], { changed: [VisibilityA] });
  readonly reparented = useQuery([], { changed: [ChildOf] });
  readonly moved = useQuery([], { changed: [InheritedVisibilityA] });
  readonly unset = useReadMessages(removed(VisibilityA));
  readonly orphaned = useReadMessages(removed(ChildOf));

  run(): void {
    const isEmpty = (chunks: Iterable<unknown>) => chunks[Symbol.iterator]().next().done;
    const removals = [...this.unset].length + [...this.orphaned].length;
    if (
      removals === 0 &&
      [this.toggled, this.reparented, this.moved].every((q) => isEmpty(q.chunks()))
    ) {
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
        at = this.parents.get(at)?.[0].parent;
      }
      for (let i = chain.length - 1; i >= 0; i--) {
        const link = chain[i] as Entity;
        h ||= this.modes.get(link)?.[0].mode === "hidden";
        hidden.set(link, h);
      }
      return h;
    };
    this.states.forEach((current, e) => {
      const state = hiddenOf(e) ? "hidden" : "visible";
      if (current.state === state) return;
      const [row] = this.inherited.get(e) ?? [];
      if (row) row.state = state;
    });
  }
}

class SetHiddenMethodA extends MethodDef<
  { entities: EntityRef[]; only?: Optional<boolean> },
  Record<never, never>
> {
  static readonly id = "render.set_hidden";
  static readonly summary = "Sets Render Hiding for the given Entities.";
  static readonly effect = "control" as const;
  static readonly params = schema.object({
    entities: schema.array(entityRef),
    only: schema.optional(schema.boolean()),
  });
  static readonly result = schema.object({});

  handle({ entities, only = false }: { entities: EntityRef[]; only?: Optional<boolean> }, app: App): Record<never, never> {
    const res = toResource(RenderHiddenA);
    const set = new Set(entities.map((r, i) => resolveEntity(app.world, r, `entities[${i}]`)));
    const { version } = app.world.resource(res) as RenderHiddenA;
    app.world.insertResource(res, { entities: set, only, version: version + 1 });
    return {};
  }
}

export class VisibilityPluginA extends PluginDef {
  static readonly id = "icicle.visibility";
  static readonly requires: readonly PluginToken[] = [TransformPluginA];
  static readonly entries: readonly DeclarativeEntry[] = [
    VisibilityA,
    InheritedVisibilityA,
    RenderHiddenA,
    PropagateVisibilityA,
    SetHiddenMethodA,
  ];
  start({ world }: PluginContext): void {
    world.insertResource(toResource(RenderHiddenA), {
      entities: new Set<Entity>(),
      only: false,
      version: 0,
    });
  }
}

// ===========================================================================
// Module 3: Game (templates/3d/src/game.ts)
// ===========================================================================

export class SpinA extends ComponentDef {
  static readonly id = "game.Spin";
  speed: number = field(f32);
}

class SpinSystemA extends SystemDef {
  static readonly id = "game.spin";
  static readonly on = Update;
  readonly q = useQuery([read(SpinA), write(TransformA)]);
  readonly time = useRes(Time);

  run(): void {
    this.q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * this.time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  }
}

export class GamePluginA extends PluginDef {
  static readonly id = "game";
  static readonly requires: readonly PluginToken[] = [TransformPluginA, VisibilityPluginA];
  static readonly entries: readonly DeclarativeEntry[] = [SpinA, SpinSystemA];
}

// PROTOTYPE ONLY (ticket #527) — throwaway minimal DSL layer over real @icicle-engine/core primitives.
import {
  type Anchors,
  type AnyComponent,
  type AnyResource,
  type App,
  type AppBuilder,
  type AssetData,
  type AssetDataParam,
  type AssetKind,
  type Commands,
  type CommandsParam,
  type Component,
  ComponentKind,
  type ComponentOptions,
  type ComponentValue,
  type Connection,
  component,
  definePlugin,
  type EditPolicy,
  type Effect,
  type Entity,
  type Field,
  type Hierarchy,
  type HierarchyParam,
  hierarchy,
  type InspectionMethod,
  InspectionMethodKind,
  inspectionMethod,
  type JsonObject,
  type Kind,
  type Logger,
  type LogParam,
  logger,
  type Message,
  type MessageReader,
  type MessagesParam,
  type MessageWriter,
  type Migration,
  type ObjectComponent,
  type ObjectResource,
  type Optional,
  objectResource,
  opt,
  type Param,
  type Plugin,
  type PluginContext,
  type PluginRef,
  type Query,
  type QuerySpec,
  query,
  type Resource,
  ResourceKind,
  type ResourceValue,
  type ResParam,
  read,
  readMessages,
  removed,
  res,
  resMut,
  type Schema,
  type Serializer,
  type System,
  type SystemPlacement,
  type SystemSet,
  SystemSetKind,
  system,
  type Term,
  type World,
  type WorldParam,
  world,
  write,
  writeMessages,
} from "@icicle-engine/core";

// ---------------------------------------------------------------------------
// 1. Class-based Component / ObjectResource descriptors (Style A & C)
// ---------------------------------------------------------------------------

const FIELD_MARK = Symbol("proto.field");

export function field<V>(f: Field<V>): V {
  return { ...f, [FIELD_MARK]: true } as unknown as V;
}

const isTaggedField = (v: unknown): v is Field<unknown> =>
  typeof v === "object" && v !== null && FIELD_MARK in v;

export type ComponentClass<T extends object = object> = (new () => T) & {
  readonly id: string;
  readonly version: number;
  readonly derived?: boolean;
  readonly sceneInstance?: boolean;
  readonly track?: boolean;
  readonly requires?: readonly ComponentToken[];
  readonly migrate?: Readonly<Record<number, Migration>>;
};

export type ComponentToken<T extends object = object> = AnyComponent | ComponentClass<T>;

export abstract class ComponentDef {
  static readonly id: string;
  static readonly version: number = 1;
  static readonly derived: boolean = false;
  static readonly sceneInstance: boolean = false;
  static readonly track: boolean = false;
  static readonly requires: readonly ComponentToken[] = [];
  static readonly migrate: Readonly<Record<number, Migration>> = {};
}

const compiledComponents = new WeakMap<ComponentClass, Component>();

export function toComponent<T extends object>(token: ComponentClass<T>): Component;
export function toComponent(token: ComponentToken): AnyComponent;
export function toComponent(token: ComponentToken): AnyComponent {
  if (typeof token !== "function") return token;
  let c = compiledComponents.get(token);
  if (!c) {
    const sample = new token() as Record<string, unknown>;
    const fields: Record<string, Field<unknown>> = {};
    for (const [k, v] of Object.entries(sample)) {
      if (!isTaggedField(v)) {
        throw new Error(`Component "${token.id}" field "${k}" must be initialized with field(...).`);
      }
      fields[k] = v;
    }
    c = component(token.id, token.version, fields, {
      derived: token.derived ?? false,
      sceneInstance: token.sceneInstance ?? false,
      track: token.track ?? false,
      requires: (token.requires ?? []).map(toComponent),
      migrate: token.migrate ?? {},
    });
    compiledComponents.set(token, c);
  }
  return c;
}

export type ObjectResourceClass<T = unknown> = (new () => T) & {
  readonly id: string;
  readonly version: number;
  readonly state?: boolean;
  readonly serialize?: Serializer<T>;
};

export type ResourceToken<T = unknown> = AnyResource | ObjectResourceClass<T>;

export abstract class ObjectResourceDef {
  static readonly id: string;
  static readonly version: number = 1;
  static readonly state: boolean = false;
}

const compiledResources = new WeakMap<ObjectResourceClass, ObjectResource<unknown>>();

export function toResource<T>(token: ObjectResourceClass<T>): ObjectResource<T>;
export function toResource(token: ResourceToken): AnyResource;
export function toResource(token: ResourceToken): AnyResource {
  if (typeof token !== "function") return token;
  let r = compiledResources.get(token);
  if (!r) {
    r = objectResource(token.id, token.version, {
      state: token.state ?? false,
      ...(token.serialize && { serialize: token.serialize }),
    });
    compiledResources.set(token, r);
  }
  return r;
}

// ---------------------------------------------------------------------------
// 2. Style B typed Component helper (interface + defineComponent<T>)
// ---------------------------------------------------------------------------

export type SchemaFor<T extends object> = { readonly [K in keyof T]-?: Field<T[K]> };
export type TypedComponent<T extends object> = Component<SchemaFor<T>>;

export function defineComponent<T extends object>(
  id: string,
  fields: SchemaFor<T>,
  options: ComponentOptions & { readonly version?: number } = {},
): TypedComponent<T> {
  return component(id, options.version ?? 1, fields, options);
}

// ---------------------------------------------------------------------------
// 3. Token-aware Query & System Param helpers
// ---------------------------------------------------------------------------

export interface DslTerm<
  C extends ComponentToken = ComponentToken,
  A extends "read" | "write" | "opt" = "read" | "write" | "opt",
> {
  readonly component: C;
  readonly access: A;
}

export const dslRead = <C extends ComponentToken>(c: C): DslTerm<C, "read"> => ({
  component: c,
  access: "read",
});
export const dslWrite = <C extends ComponentToken>(c: C): DslTerm<C, "write"> => ({
  component: c,
  access: "write",
});
export const dslOpt = <C extends ComponentToken>(c: C): DslTerm<C, "opt"> => ({
  component: c,
  access: "opt",
});

type TokenValue<C> = C extends Component
  ? ComponentValue<C>
  : C extends ObjectComponent<infer T>
    ? T
    : C extends ComponentClass<infer T>
      ? T
      : never;

type DslTermValue<T> =
  T extends DslTerm<infer C, infer A>
    ? A extends "write"
      ? TokenValue<C>
      : A extends "read"
        ? Readonly<TokenValue<C>>
        : Optional<Readonly<TokenValue<C>>>
    : never;

type DslTermValues<T extends readonly DslTerm[]> = { [K in keyof T]: DslTermValue<T[K]> };

export interface DslQuery<T extends readonly DslTerm[] = readonly DslTerm[]> {
  forEach(fn: (...row: [...DslTermValues<T>, Entity]) => void): void;
  chunks(): Iterable<unknown>;
  get(e: Entity): Optional<DslTermValues<T>>;
}

export interface DslFilters {
  readonly with?: readonly ComponentToken[];
  readonly without?: readonly ComponentToken[];
  readonly changed?: readonly ComponentToken[];
}

export interface DslQuerySpec<T extends readonly DslTerm[] = readonly DslTerm[]> {
  readonly _dsl: "query";
  readonly spec: QuerySpec;
  readonly parallel?: boolean;
  readonly label?: string;
  readonly partitions?: number;
  readonly _terms?: T;
}

const toCoreTerm = (t: DslTerm): Term => {
  const c = toComponent(t.component);
  return t.access === "write" ? write(c) : t.access === "opt" ? opt(c) : read(c);
};

const toCoreQuery = (terms: readonly DslTerm[], filters: DslFilters = {}): QuerySpec =>
  query(terms.map(toCoreTerm), {
    ...(filters.with && { with: filters.with.map(toComponent) }),
    ...(filters.without && { without: filters.without.map(toComponent) }),
    ...(filters.changed && { changed: filters.changed.map(toComponent) }),
  });

export function dslQuery<const T extends readonly DslTerm[]>(
  terms: T,
  filters: DslFilters = {},
): DslQuerySpec<T> {
  return { _dsl: "query", spec: toCoreQuery(terms, filters) };
}

export function parallelQuery<const T extends readonly DslTerm[]>(
  terms: T,
  filters?: DslFilters & { readonly partitions?: number; readonly name?: string },
): DslQuerySpec<T>;
export function parallelQuery<const T extends readonly DslTerm[]>(
  name: string,
  terms: T,
  filters?: DslFilters & { readonly partitions?: number },
): DslQuerySpec<T>;
export function parallelQuery<const T extends readonly DslTerm[]>(
  nameOrTerms: string | T,
  termsOrFilters?: T | (DslFilters & { readonly partitions?: number; readonly name?: string }),
  maybeFilters?: DslFilters & { readonly partitions?: number },
): DslQuerySpec<T> {
  if (typeof nameOrTerms === "string") {
    const filters = maybeFilters ?? {};
    return {
      _dsl: "query",
      spec: toCoreQuery(termsOrFilters as T, filters),
      parallel: true,
      label: nameOrTerms,
      ...(filters.partitions !== undefined && { partitions: filters.partitions }),
    };
  }
  const filters =
    (termsOrFilters as Optional<DslFilters & { readonly partitions?: number; readonly name?: string }>) ??
    {};
  return {
    _dsl: "query",
    spec: toCoreQuery(nameOrTerms, filters),
    parallel: true,
    ...(filters.name !== undefined && { label: filters.name }),
    ...(filters.partitions !== undefined && { partitions: filters.partitions }),
  };
}

export type DslParam = DslQuerySpec | Param;

type DslParamValue<P> =
  P extends DslQuerySpec<infer T>
    ? DslQuery<T>
    : P extends QuerySpec<infer T>
      ? Query<T>
      : P extends ResParam<infer R, infer W>
        ? R extends Resource
          ? W extends true
            ? ResourceValue<R>
            : Readonly<ResourceValue<R>>
          : R extends ObjectResource<infer T>
            ? T
            : never
        : P extends WorldParam
          ? World
          : P extends CommandsParam
            ? Commands
            : P extends MessagesParam<infer M, infer W>
              ? W extends true
                ? MessageWriter<M>
                : MessageReader<M>
              : P extends LogParam
                ? Logger
                : P extends HierarchyParam
                  ? Hierarchy
                  : P extends AssetDataParam<infer T>
                    ? AssetData<T>
                    : never;

type DslParamValues<T extends readonly DslParam[]> = { [K in keyof T]: DslParamValue<T[K]> };
type DslNamedParams = Readonly<Record<string, DslParam>>;
type DslNamedValues<P extends DslNamedParams> = { readonly [K in keyof P]: DslParamValue<P[K]> };

// ---------------------------------------------------------------------------
// 4. Style A: Class-based Systems, InspectionMethods & Plugins
// ---------------------------------------------------------------------------

const PARAM_MARK = Symbol("proto.param");
interface TaggedParam {
  readonly [PARAM_MARK]: DslParam;
}
const isTaggedParam = (v: unknown): v is TaggedParam =>
  typeof v === "object" && v !== null && PARAM_MARK in v;

const asFieldParam = <V>(p: DslParam): V => ({ [PARAM_MARK]: p }) as unknown as V;

export const useQuery = <const T extends readonly DslTerm[]>(
  terms: T,
  filters?: DslFilters,
): DslQuery<T> => asFieldParam(dslQuery(terms, filters));

export const useParallelQuery = <const T extends readonly DslTerm[]>(
  terms: T,
  filters?: DslFilters & { readonly partitions?: number },
): DslQuery<T> => asFieldParam(parallelQuery(terms, filters));

export const useRes = <R extends AnyResource>(
  r: R,
): R extends Resource
  ? Readonly<ResourceValue<R>>
  : R extends ObjectResource<infer T>
    ? T
    : never => asFieldParam(res(r));

export const useResMut = <R extends AnyResource>(
  r: R,
): R extends Resource ? ResourceValue<R> : R extends ObjectResource<infer T> ? T : never =>
  asFieldParam(resMut(r));

export const useHierarchy = (): Hierarchy => asFieldParam(hierarchy());
export const useReadMessages = <M extends Message>(m: M): MessageReader<M> =>
  asFieldParam(readMessages(m));
export const useWriteMessages = <M extends Message>(m: M): MessageWriter<M> =>
  asFieldParam(writeMessages(m));
export const useWorld = (): World => asFieldParam(world());
export const useLogger = (): Logger => asFieldParam(logger());
export const useAssetData = <T>(kind: AssetKind<T>): AssetData<T> =>
  asFieldParam({ type: "assetData", kind } as AssetDataParam<T>);

export abstract class SystemDef {
  static readonly id: string;
  static readonly on: string;
  static readonly in?: readonly string[];
  static readonly before?: readonly string[];
  static readonly after?: readonly string[];
  static readonly edit?: EditPolicy;
  static readonly pinned?: boolean;
  abstract run(): void;
}

export type SystemClass = (new () => SystemDef) & typeof SystemDef;

function compileSystemClass(Cls: SystemClass): SystemEntry {
  const sample = new Cls() as unknown as Record<string, unknown>;
  const params: Record<string, Param> = {};
  let parallel: Optional<string>;
  let slicePartitions: Optional<number>;
  for (const [key, val] of Object.entries(sample)) {
    if (!isTaggedParam(val)) {
      throw new Error(
        `System "${Cls.id}" has non-param field "${key}"; Systems must be stateless (use Component/Resource).`,
      );
    }
    const p = val[PARAM_MARK];
    if ("_dsl" in p) {
      params[key] = p.spec;
      if (p.parallel) {
        parallel = key;
        slicePartitions = p.partitions;
      }
    } else {
      params[key] = p;
    }
  }
  const sys = system(
    Cls.id,
    params,
    (bound) => {
      if (Object.getPrototypeOf(bound) !== Cls.prototype) {
        Object.setPrototypeOf(bound, Cls.prototype);
      }
      (bound as unknown as SystemDef).run();
    },
    {
      ...(Cls.pinned !== undefined && { pinned: Cls.pinned }),
      ...(Cls.edit !== undefined && { edit: Cls.edit }),
      ...(parallel !== undefined && { parallel }),
      ...(slicePartitions !== undefined && { slicePartitions }),
    },
  );
  const placement: SystemPlacement = {
    ...(Cls.in && { in: Cls.in }),
    ...(Cls.before && { before: Cls.before }),
    ...(Cls.after && { after: Cls.after }),
  };
  return { _entry: "system", schedule: Cls.on, system: sys, placement };
}

export abstract class MethodDef<P = unknown, R = unknown> {
  static readonly id: string;
  static readonly summary: string;
  static readonly effect: Effect;
  static readonly params: Schema<unknown>;
  static readonly result: Schema<unknown>;
  abstract handle(params: P, app: App, connection: Connection): R | Promise<R>;
}

export interface MethodClass {
  readonly id: string;
  readonly summary: string;
  readonly effect: Effect;
  readonly params: Schema<unknown>;
  readonly result: Schema<unknown>;
  // biome-ignore lint/suspicious/noExplicitAny: method class of any params and result.
  new (): MethodDef<any, unknown>;
}

// biome-ignore lint/suspicious/noExplicitAny: method of any params and result.
type AnyInspectionMethod = InspectionMethod<any, unknown>;

function compileMethodClass(Cls: MethodClass): AnyInspectionMethod {
  const instance = new Cls();
  return inspectionMethod({
    id: Cls.id,
    summary: Cls.summary,
    effect: Cls.effect,
    params: Cls.params,
    result: Cls.result,
    handle: (p, app, conn) => instance.handle(p, app, conn),
  });
}

// ---------------------------------------------------------------------------
// 5. Style B & C: Self-contained Descriptors (defineSystem, defineMethod, systemSet)
// ---------------------------------------------------------------------------

export interface SystemEntry {
  readonly _entry: "system";
  readonly schedule: string;
  readonly system: System;
  readonly placement: SystemPlacement;
}

export interface TupleSystemSpec<P extends readonly DslParam[]> extends Anchors {
  readonly id: string;
  readonly on: string;
  readonly in?: readonly string[];
  readonly edit?: EditPolicy;
  readonly pinned?: boolean;
  readonly params: P;
  run(...args: DslParamValues<P>): void;
}

export interface NamedSystemSpec<P extends DslNamedParams> extends Anchors {
  readonly id: string;
  readonly on: string;
  readonly in?: readonly string[];
  readonly edit?: EditPolicy;
  readonly pinned?: boolean;
  readonly params: P;
  run(params: DslNamedValues<P>): void;
}

export function defineSystem<const P extends readonly DslParam[]>(
  spec: TupleSystemSpec<P>,
): SystemEntry;
export function defineSystem<const P extends DslNamedParams>(
  spec: NamedSystemSpec<P>,
): SystemEntry;
export function defineSystem(
  spec: TupleSystemSpec<readonly DslParam[]> | NamedSystemSpec<DslNamedParams>,
): SystemEntry {
  const params: Record<string, Param> = {};
  let parallel: Optional<string>;
  let slicePartitions: Optional<number>;
  let runner: (bound: Record<string, unknown>) => void;

  if (Array.isArray(spec.params)) {
    const keys: string[] = [];
    for (const [i, p] of spec.params.entries()) {
      const key = "_dsl" in p && p.label ? p.label : `p${i}`;
      keys.push(key);
      if ("_dsl" in p) {
        params[key] = p.spec;
        if (p.parallel) {
          parallel = key;
          slicePartitions = p.partitions;
        }
      } else {
        params[key] = p;
      }
    }
    const tupleRun = (spec as TupleSystemSpec<readonly DslParam[]>).run;
    runner = (bound) => {
      const args = keys.map((k) => bound[k]);
      (tupleRun as (...a: unknown[]) => void)(...args);
    };
  } else {
    for (const [key, p] of Object.entries(spec.params)) {
      if ("_dsl" in p) {
        params[key] = p.spec;
        if (p.parallel) {
          parallel = key;
          slicePartitions = p.partitions;
        }
      } else {
        params[key] = p;
      }
    }
    const namedRun = (spec as NamedSystemSpec<DslNamedParams>).run;
    runner = (bound) => namedRun(bound as DslNamedValues<DslNamedParams>);
  }

  const sys = system(spec.id, params, runner, {
    ...(spec.pinned !== undefined && { pinned: spec.pinned }),
    ...(spec.edit !== undefined && { edit: spec.edit }),
    ...(parallel !== undefined && { parallel }),
    ...(slicePartitions !== undefined && { slicePartitions }),
  });
  return {
    _entry: "system",
    schedule: spec.on,
    system: sys,
    placement: {
      ...(spec.in && { in: spec.in }),
      ...(spec.before && { before: spec.before }),
      ...(spec.after && { after: spec.after }),
    },
  };
}

// ---------------------------------------------------------------------------
// 5b. Style B-2B: Hooks / Setup-Closure Functional System
// ---------------------------------------------------------------------------

export interface Ref<T> {
  get(): T;
}

export interface SetupUse {
  query<const T extends readonly DslTerm[]>(terms: T, filters?: DslFilters): DslQuery<T>;
  parallelQuery<const T extends readonly DslTerm[]>(
    name: string,
    terms: T,
    filters?: DslFilters & { readonly partitions?: number },
  ): DslQuery<T>;
  res<R extends Resource>(r: R): Readonly<ResourceValue<R>>;
  res<T>(r: ObjectResource<T>): Ref<T>;
  resMut<R extends Resource>(r: R): ResourceValue<R>;
  hierarchy(): Hierarchy;
  readMessages<M extends Message>(m: M): MessageReader<M>;
  writeMessages<M extends Message>(m: M): MessageWriter<M>;
  world(): World;
}

export interface SetupSystemMeta extends Anchors {
  readonly on: string;
  readonly in?: readonly string[];
  readonly edit?: EditPolicy;
  readonly pinned?: boolean;
}

export function setupSystem(
  id: string,
  meta: SetupSystemMeta,
  setup: (use: SetupUse) => () => void,
): SystemEntry {
  const params: Record<string, Param> = {};
  const keys: string[] = [];
  let parallel: Optional<string>;
  let slicePartitions: Optional<number>;
  let idx = 0;

  const collectUse: SetupUse = {
    query(terms, filters) {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = toCoreQuery(terms, filters);
      return undefined as never;
    },
    parallelQuery(name, terms, filters) {
      keys.push(name);
      params[name] = toCoreQuery(terms, filters);
      parallel = name;
      slicePartitions = filters?.partitions;
      return undefined as never;
    },
    res(r: AnyResource) {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = res(r);
      return undefined as never;
    },
    resMut(r: Resource) {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = resMut(r);
      return undefined as never;
    },
    hierarchy() {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = hierarchy();
      return undefined as never;
    },
    readMessages(m) {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = readMessages(m);
      return undefined as never;
    },
    writeMessages(m) {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = writeMessages(m);
      return undefined as never;
    },
    world() {
      const k = `p${idx++}`;
      keys.push(k);
      params[k] = world();
      return undefined as never;
    },
  };

  // Phase 1: discover static Access & param specs once (discarding the dry-run closure).
  setup(collectUse);

  // Phase 2: per-World / per-Worker closure cache keyed by the App's bound values object.
  const boundClosures = new WeakMap<object, () => void>();
  const bindFor = (bound: Record<string, unknown>): (() => void) => {
    let i = 0;
    const next = () => bound[keys[i++] as string];
    const runtimeUse: SetupUse = {
      query: () => next() as never,
      parallelQuery: () => next() as never,
      res(r: AnyResource) {
        const key = keys[i++] as string;
        if (r.object) return { get: () => bound[key] } as never;
        return bound[key] as never;
      },
      resMut: () => next() as never,
      hierarchy: () => next() as never,
      readMessages: () => next() as never,
      writeMessages: () => next() as never,
      world: () => next() as never,
    };
    return setup(runtimeUse);
  };

  const sys = system(
    id,
    params,
    (bound) => {
      let run = boundClosures.get(bound);
      if (!run) {
        run = bindFor(bound);
        boundClosures.set(bound, run);
      }
      run();
    },
    {
      ...(meta.pinned !== undefined && { pinned: meta.pinned }),
      ...(meta.edit !== undefined && { edit: meta.edit }),
      ...(parallel !== undefined && { parallel }),
      ...(slicePartitions !== undefined && { slicePartitions }),
    },
  );
  return {
    _entry: "system",
    schedule: meta.on,
    system: sys,
    placement: {
      ...(meta.in && { in: meta.in }),
      ...(meta.before && { before: meta.before }),
      ...(meta.after && { after: meta.after }),
    },
  };
}

export interface MethodEntry<P = never, R = unknown> {
  readonly _entry: "method";
  readonly method: InspectionMethod<P, R>;
}

// biome-ignore lint/suspicious/noExplicitAny: method entry of any params and result.
type AnyMethodEntry = MethodEntry<any, unknown>;

export function defineMethod<P, R>(method: InspectionMethod<P, R>): MethodEntry<P, R> {
  return { _entry: "method", method: inspectionMethod(method) };
}

export interface SetEntry {
  readonly _entry: "set";
  readonly set: SystemSet;
}

export const systemSet = (id: string): SetEntry => ({ _entry: "set", set: { id } });

// ---------------------------------------------------------------------------
// 6. Declarative Entry & Plugin Assembly (zero global state!)
// ---------------------------------------------------------------------------

export type PluginToken = PluginRef | PluginClass;

export type DeclarativeEntry =
  | ComponentClass
  | ObjectResourceClass
  | SystemClass
  | MethodClass
  | AnyComponent
  | AnyResource
  | SystemEntry
  | AnyMethodEntry
  | SetEntry
  | {
      readonly _entry: "raw";
      readonly kind: Kind<{ readonly id: string }>;
      readonly value: { readonly id: string };
    };

function registerEntries(app: AppBuilder, entries: readonly DeclarativeEntry[]): void {
  for (const entry of entries) {
    if (typeof entry === "function") {
      if (entry.prototype instanceof ComponentDef) {
        app.add(ComponentKind, toComponent(entry as ComponentClass));
      } else if (entry.prototype instanceof ObjectResourceDef) {
        app.add(ResourceKind, toResource(entry as ObjectResourceClass));
      } else if (entry.prototype instanceof SystemDef) {
        const compiled = compileSystemClass(entry as SystemClass);
        app.addSystems(compiled.schedule, [compiled.system], compiled.placement);
      } else if (entry.prototype instanceof MethodDef) {
        app.add(InspectionMethodKind, compileMethodClass(entry as MethodClass));
      } else {
        throw new Error(`Unsupported class entry "${entry.name}".`);
      }
    } else if ("_entry" in entry) {
      if (entry._entry === "system") {
        app.addSystems(entry.schedule, [entry.system], entry.placement);
      } else if (entry._entry === "method") {
        app.add(InspectionMethodKind, entry.method);
      } else if (entry._entry === "set") {
        app.add(SystemSetKind, entry.set);
      } else {
        app.add(entry.kind, entry.value);
      }
    } else if ("requires" in entry) {
      app.add(ComponentKind, entry);
    } else {
      app.add(ResourceKind, entry);
    }
  }
}

export interface DeclarativePluginSpec<C extends JsonObject = Record<never, never>> {
  readonly name: string;
  readonly defaults?: C;
  readonly requires?: readonly (PluginRef | PluginClass)[];
  readonly provides?: string;
  readonly register?: readonly DeclarativeEntry[];
  build?(app: AppBuilder, config: C): void;
  finish?(app: AppBuilder, config: C): void;
  start?(ctx: PluginContext, config: C): void | Promise<void>;
  dispose?(ctx: PluginContext, config: C): void | Promise<void>;
}

export function declarativePlugin<C extends JsonObject = Record<never, never>>(
  spec: DeclarativePluginSpec<C>,
): Plugin<C> {
  return definePlugin<C>({
    name: spec.name,
    ...(spec.defaults && { defaults: spec.defaults }),
    ...(spec.requires && {
      requires: spec.requires.map((r) => (typeof r === "function" ? toPlugin(r) : r)),
    }),
    ...(spec.provides && { provides: spec.provides }),
    build(app, config) {
      if (spec.register) registerEntries(app, spec.register);
      spec.build?.(app, config);
    },
    ...(spec.finish && { finish: spec.finish }),
    ...(spec.start && { start: spec.start }),
    ...(spec.dispose && { dispose: spec.dispose }),
  });
}

export abstract class PluginDef {
  static readonly id: string;
  static readonly requires?: readonly (PluginRef | PluginClass)[];
  static readonly entries?: readonly DeclarativeEntry[];
  build?(app: AppBuilder): void;
  start?(ctx: PluginContext): void | Promise<void>;
  dispose?(ctx: PluginContext): void | Promise<void>;
}

export type PluginClass = (new () => PluginDef) & typeof PluginDef;

const compiledPlugins = new WeakMap<PluginClass, Plugin>();

export function toPlugin(Cls: PluginClass): Plugin {
  let p = compiledPlugins.get(Cls);
  if (!p) {
    const inst = new Cls();
    p = declarativePlugin({
      name: Cls.id,
      ...(Cls.requires && { requires: Cls.requires }),
      ...(Cls.entries && { register: Cls.entries }),
      ...(inst.build && { build: (app) => inst.build?.(app) }),
      ...(inst.start && { start: (ctx) => inst.start?.(ctx) }),
      ...(inst.dispose && { dispose: (ctx) => inst.dispose?.(ctx) }),
    });
    compiledPlugins.set(Cls, p);
  }
  return p;
}

export const dslRemoved = (c: ComponentToken): Message<{ readonly entity: Field<Entity> }> =>
  removed(toComponent(c));

// Re-export helpers for prototype files
export {
  dslOpt as opt,
  dslQuery as query,
  dslRead as read,
  dslRemoved as removed,
  dslWrite as write,
};

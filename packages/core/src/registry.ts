import type { Nullable, Optional } from "@icicle-engine/types";
import type { AppBuilder } from "./plugin.ts";

export type Verb = "add" | "replace" | "disable" | "order";

export interface Identified {
  readonly id: string;
}

/** An entry's id string, or the entry object itself. */
export type IdRef<T extends Identified = Identified> = string | T;

/** Resolves an id string or Identified entry object to its string id. */
export const idOf = (ref: IdRef): string => (typeof ref === "string" ? ref : ref.id);

export declare const registrableBrand: unique symbol;
export declare const entryKindBrand: unique symbol;

const REGISTER = Symbol.for("icicle.register");
const ENTRY_KIND = Symbol.for("icicle.kind");

/** Anything a Plugin's `register` list or `app.register(...)` accepts. */
export interface Registrable {
  readonly [registrableBrand]: true;
}

/** A Registry Entry value that carries its own Kind and self-registration hook. */
export interface DefinedEntry<T extends Identified, V extends Verb = Verb> extends Registrable {
  readonly [entryKindBrand]: Kind<T, V>;
}

/** One item in a Plugin's `register` list: an entry, a nested list, or a falsy conditional skip. */
export type RegisterItem = Optional<Nullable<Registrable | readonly RegisterItem[] | false>>;

type RegisterFn = (app: AppBuilder) => void;

/** Attaches a non-enumerable registration hook to `target`, leaving enumeration and spread untouched. */
function attachRegistrable<T extends object>(target: T, apply: RegisterFn): T & Registrable {
  Object.defineProperty(target, REGISTER, { value: apply, enumerable: false, configurable: true });
  return target as T & Registrable;
}

/** Attaches both the Kind tag and registration hook to a Registry Entry value. */
export function attachEntry<T extends Identified, V extends Verb, U extends T>(
  kind: Kind<T, V>,
  value: U,
  apply: RegisterFn,
): U & DefinedEntry<T, V> {
  Object.defineProperty(value, ENTRY_KIND, { value: kind, enumerable: false, configurable: true });
  Object.defineProperty(value, REGISTER, { value: apply, enumerable: false, configurable: true });
  return value as U & DefinedEntry<T, V>;
}

/** Runs the registration hook attached to a `Registrable`. */
export function applyRegistrable(item: Registrable, app: AppBuilder): void {
  const fn = (item as unknown as Record<symbol, Optional<RegisterFn>>)[REGISTER];
  if (typeof fn !== "function") {
    throw new TypeError("Register item is not Registrable.");
  }
  fn(app);
}

/** Recovers the Kind attached to a `DefinedEntry`. */
function kindOfEntry<T extends Identified, V extends Verb>(entry: DefinedEntry<T, V>): Kind<T, V> {
  const kind = (entry as unknown as Record<symbol, Optional<Kind<T, V>>>)[ENTRY_KIND];
  if (!kind) throw new TypeError("Target entry does not carry a Kind.");
  return kind;
}

export interface KindOptions<T extends Identified, V extends Verb = Verb> {
  /** What Plugins may do with entries of this kind. */
  readonly verbs: readonly V[];
  /** Returns why an added value is invalid, or nothing when it is valid. */
  check?(value: T): Optional<string>;
  /** Returns why `next` cannot stand in for `old`, or nothing when it can. */
  checkReplace?(old: T, next: T): Optional<string>;
  /** Other kinds whose ids this kind's anchors may name, besides its own. */
  readonly anchorKinds?: readonly AnyKind[];
}

/** A kind of Registry Entry, such as Component or System; every Plugin defines kinds through this same API. */
export interface Kind<T extends Identified, V extends Verb = Verb> extends KindOptions<T, V> {
  readonly id: string;
  /** Creates a self-registering entry of this Kind; accepts anchors when this Kind allows `order`. */
  define<U extends T>(
    value: U,
    ...anchors: "order" extends V ? [anchors?: Anchors] : []
  ): U & DefinedEntry<T, V>;
}

// biome-ignore lint/suspicious/noExplicitAny: a Kind of any entry type and verb subset.
export type AnyKind = Kind<any, any>;

/** Normalizes anchor refs to plain string arrays, omitting empty sides. */
function normalizeAnchors(anchors?: Anchors): {
  readonly before?: readonly string[];
  readonly after?: readonly string[];
} {
  if (!anchors) return {};
  return {
    ...(anchors.before && { before: anchors.before.map(idOf) }),
    ...(anchors.after && { after: anchors.after.map(idOf) }),
  };
}

export function defineKind<T extends Identified, const V extends Verb = Verb>(
  id: string,
  options: KindOptions<T, V>,
): Kind<T, V> {
  const kind: Kind<T, V> = {
    ...options,
    id,
    define<U extends T>(
      value: U,
      ...rest: "order" extends V ? [anchors?: Anchors] : []
    ): U & DefinedEntry<T, V> {
      const anchors = (rest as [Optional<Anchors>])[0];
      return attachEntry(kind, value, (app) => {
        app.add(kind, value);
        if (anchors?.before || anchors?.after) app.order(kind, value.id, anchors);
      });
    },
  };
  return kind;
}

/** Override: replaces an existing entry, keeping its id (and for Systems, its Schedule, Sets and anchors). */
export function replace<T extends Identified, V extends Verb>(
  kind: "replace" extends V ? Kind<T, V> : never,
  id: IdRef<T>,
  value: T,
): Registrable;
export function replace<T extends Identified, V extends Verb>(
  target: "replace" extends V ? DefinedEntry<T, V> & Identified : never,
  value: T,
): Registrable;
export function replace(
  kindOrTarget: AnyKind | (DefinedEntry<Identified, Verb> & Identified),
  idOrValue: IdRef | Identified,
  maybeValue?: Identified,
): Registrable {
  if (maybeValue !== undefined) {
    const kind = kindOrTarget as AnyKind;
    const id = idOf(idOrValue as IdRef);
    return attachRegistrable({}, (app) => void app.replace(kind, id, maybeValue));
  }
  const target = kindOrTarget as DefinedEntry<Identified, Verb> & Identified;
  const kind = kindOfEntry(target);
  return attachRegistrable({}, (app) => void app.replace(kind, target.id, idOrValue as Identified));
}

/** Override: disables an existing entry while keeping its id and anchors intact. */
export function disable<T extends Identified, V extends Verb>(
  kind: "disable" extends V ? Kind<T, V> : never,
  id: IdRef<T>,
): Registrable;
export function disable<T extends Identified, V extends Verb>(
  target: "disable" extends V ? DefinedEntry<T, V> & Identified : never,
): Registrable;
export function disable(
  kindOrTarget: AnyKind | (DefinedEntry<Identified, Verb> & Identified),
  maybeId?: IdRef,
): Registrable {
  if (maybeId !== undefined) {
    const kind = kindOrTarget as AnyKind;
    const id = idOf(maybeId);
    return attachRegistrable({}, (app) => void app.disable(kind, id));
  }
  const target = kindOrTarget as DefinedEntry<Identified, Verb> & Identified;
  const kind = kindOfEntry(target);
  return attachRegistrable({}, (app) => void app.disable(kind, target.id));
}

/** Adds ordering anchors to an existing entry; anchors from all Plugins accumulate. */
export function order<T extends Identified, V extends Verb>(
  kind: "order" extends V ? Kind<T, V> : never,
  id: IdRef<T>,
  anchors: Anchors,
): Registrable;
export function order<T extends Identified, V extends Verb>(
  target: "order" extends V ? DefinedEntry<T, V> & Identified : never,
  anchors: Anchors,
): Registrable;
export function order(
  kindOrTarget: AnyKind | (DefinedEntry<Identified, Verb> & Identified),
  idOrAnchors: IdRef | Anchors,
  maybeAnchors?: Anchors,
): Registrable {
  if (maybeAnchors !== undefined) {
    const kind = kindOrTarget as AnyKind;
    const id = idOf(idOrAnchors as IdRef);
    return attachRegistrable({}, (app) => void app.order(kind, id, maybeAnchors));
  }
  const target = kindOrTarget as DefinedEntry<Identified, Verb> & Identified;
  const kind = kindOfEntry(target);
  return attachRegistrable({}, (app) => void app.order(kind, target.id, idOrAnchors as Anchors));
}

/** A resolved Registry Entry. */
export interface Entry<T> {
  readonly id: string;
  /** The Plugin that added it. */
  readonly plugin: string;
  /** The winning replacement, or the added value. */
  readonly value: T;
  readonly enabled: boolean;
  /** The Plugin whose Override won, if any. */
  readonly overriddenBy: Nullable<string>;
  readonly before: readonly string[];
  readonly after: readonly string[];
}

/** The frozen Registry of one App. */
export interface Registry {
  /** Entries of one kind in registration order; an entry's position is its dense index. */
  entries<T extends Identified, V extends Verb = Verb>(kind: Kind<T, V>): readonly Entry<T>[];
  /** The entry of one kind with this id, disabled or not. */
  entry<T extends Identified, V extends Verb = Verb>(
    kind: Kind<T, V>,
    id: string,
  ): Optional<Entry<T>>;
  /** Kinds that have entries, in the order of their first entry. */
  kinds(): readonly AnyKind[];
}

/** Ids or entry refs an entry must come before or after; how they apply is up to the kind's consumer. */
export interface Anchors {
  readonly before?: Optional<readonly IdRef[]>;
  readonly after?: Optional<readonly IdRef[]>;
}

/** Records what Plugins register, then resolves it all at once into a frozen Registry. */
export interface RegistryBuilder {
  /** Adds an entry under its own id, which must be in the Plugin's Namespace. */
  add<T extends Identified, V extends Verb = Verb>(
    plugin: string,
    kind: Kind<T, V>,
    value: T,
  ): void;
  /** Override: the entry keeps its id but holds `value`. */
  replace<T extends Identified, V extends Verb = Verb>(
    plugin: string,
    kind: Kind<T, V>,
    id: IdRef<T>,
    value: T,
  ): void;
  /** Override: the entry stays registered but disabled. */
  disable<T extends Identified, V extends Verb = Verb>(
    plugin: string,
    kind: Kind<T, V>,
    id: IdRef<T>,
  ): void;
  /** Adds anchors to an entry; anchors from all Plugins accumulate. */
  order<T extends Identified, V extends Verb = Verb>(
    plugin: string,
    kind: Kind<T, V>,
    id: IdRef<T>,
    anchors: Anchors,
  ): void;
  /** Resolves every recorded operation; throws one AppBuildError listing all problems. */
  build(): Registry;
}

/** One problem found while building an App; `code` is stable for programs to branch on. */
export interface BuildIssue {
  readonly code: string;
  readonly kind: string;
  readonly id: string;
  readonly plugins: readonly string[];
  readonly message: string;
  readonly hint?: string;
}

/** Every problem found while building an App, thrown together so all can be fixed in one pass. */
export class AppBuildError extends Error {
  readonly issues: readonly BuildIssue[];
  constructor(issues: readonly BuildIssue[]) {
    super(issues.map((i) => [i.code, i.message, i.hint].filter(Boolean).join(" ")).join("\n"));
    this.name = "AppBuildError";
    this.issues = issues;
  }
}

export interface RegistryOptions {
  /** Each Plugin's direct `requires`; a Plugin that requires another, even indirectly, is outer to it. */
  readonly requires?: Readonly<Record<string, readonly string[]>>;
}

export const idPattern: RegExp = /^[a-z][a-z0-9]*(\.[A-Za-z0-9_]+)+$/;
const namespaceOf = (name: string): string => name.split(".", 1)[0] ?? name;

/** Namespaces of the engine's own Inspection Method groups; only `icicle` Plugins add entries in them. */
export const reservedNamespaces: readonly string[] = [
  "rpc",
  "app",
  "world",
  "registry",
  "schedule",
  "scene",
  "log",
  "screen",
  "perf",
  "render",
  "gi",
  "lightmap",
  "particles",
  "physics",
  "nav",
  "volume",
  "audio",
  "input",
  "storage",
  "asset",
  "animation",
  "vrm",
  "editor",
  "ui",
];
const mayAddIn = (plugin: string, id: string): boolean =>
  namespaceOf(id) === namespaceOf(plugin) ||
  (namespaceOf(plugin) === "icicle" && reservedNamespaces.includes(namespaceOf(id)));

const list = (names: readonly string[]): string => {
  const quoted = names.map((n) => `"${n}"`);
  if (quoted.length < 2) return quoted.join("");
  return `${quoted.slice(0, -1).join(", ")} and ${quoted.at(-1)}`;
};

/** Up to three of `names` within a few edits of `name`, closest first. */
export function closest(name: string, names: readonly string[]): string[] {
  const limit = Math.max(2, Math.floor(name.length / 3));
  return names
    .map((n) => ({ n, d: editDistance(name, n) }))
    .filter(({ d }) => d <= limit)
    .sort((a, b) => a.d - b.d || (a.n < b.n ? -1 : 1))
    .slice(0, 3)
    .map(({ n }) => n);
}

function editDistance(a: string, b: string): number {
  let row = Array.from({ length: b.length + 1 }, (_, j) => j);
  for (let i = 1; i <= a.length; i++) {
    const next = [i];
    for (let j = 1; j <= b.length; j++) {
      const substitute = (row[j - 1] as number) + (a[i - 1] === b[j - 1] ? 0 : 1);
      next[j] = Math.min(substitute, (row[j] as number) + 1, (next[j - 1] as number) + 1);
    }
    row = next;
  }
  return row[b.length] as number;
}

interface Op {
  readonly verb: Verb;
  readonly plugin: string;
  readonly kind: AnyKind;
  readonly id: string;
  /** The added or replacing value. */
  readonly value?: Identified;
  readonly before?: readonly string[];
  readonly after?: readonly string[];
}

interface MutableEntry {
  id: string;
  plugin: string;
  value: Identified;
  enabled: boolean;
  overriddenBy: Nullable<string>;
  before: string[];
  after: string[];
}

const verbing: Record<Verb, string> = {
  add: "adds",
  replace: "replaces",
  disable: "disables",
  order: "orders",
};

export function createRegistryBuilder(options: RegistryOptions = {}): RegistryBuilder {
  const requires = options.requires ?? {};
  const ops: Op[] = [];
  const record = (op: Op): void => {
    ops.push(op);
  };
  return {
    add: (plugin, kind, value) =>
      record({ verb: "add", plugin, kind: kind as AnyKind, id: value.id, value }),
    replace: (plugin, kind, id, value) =>
      record({ verb: "replace", plugin, kind: kind as AnyKind, id: idOf(id), value }),
    disable: (plugin, kind, id) =>
      record({ verb: "disable", plugin, kind: kind as AnyKind, id: idOf(id) }),
    order: (plugin, kind, id, anchors) =>
      record({
        verb: "order",
        plugin,
        kind: kind as AnyKind,
        id: idOf(id),
        ...normalizeAnchors(anchors),
      }),
    build: () => resolve(ops, requires),
  };
}

function resolve(
  ops: readonly Op[],
  requires: Readonly<Record<string, readonly string[]>>,
): Registry {
  // Kinds go by identity, so Plugins of two engine copies would each miss what the other registered.
  const kinds = new Map<string, Op>();
  for (const op of ops) {
    const first = kinds.get(op.kind.id) ?? op;
    kinds.set(op.kind.id, first);
    if (first.kind === op.kind) continue;
    throw new AppBuildError([
      {
        code: "registry/two-engines",
        kind: op.kind.id,
        id: op.id,
        plugins: [first.plugin, op.plugin],
        message: `Plugins "${first.plugin}" and "${op.plugin}" come from two copies of the engine, each with its own "${op.kind.id}".`,
        hint: "A Game that vite build bundled carries its own engine, so only its page can run it; a Headless run takes the Project directory.",
      },
    ]);
  }
  const issues: BuildIssue[] = [];
  const report = (op: Op, code: string, plugins: string[], message: string, hint?: string) =>
    issues.push({ code, kind: op.kind.id, id: op.id, plugins, message, ...(hint && { hint }) });
  const byKind = new Map<AnyKind, Map<string, MutableEntry>>();
  const known = (kind: AnyKind) => byKind.get(kind) ?? new Map<string, MutableEntry>();
  const unknownId = (op: Op, what: string): void => {
    let closest: Optional<string>;
    for (const id of known(op.kind).keys()) {
      if (closest === undefined || editDistance(op.id, id) < editDistance(op.id, closest)) {
        closest = id;
      }
    }
    const message = `Plugin "${op.plugin}" ${what}, which is not registered.`;
    report(
      op,
      "registry/unknown-id",
      [op.plugin],
      message,
      closest && `Did you mean "${closest}"?`,
    );
  };

  const allowed = ops.filter((op) => {
    if (op.kind.verbs.includes(op.verb)) return true;
    const message = `Plugin "${op.plugin}" cannot ${op.verb} ${op.kind.id} "${op.id}": ${op.kind.id} entries allow only ${op.kind.verbs.join(", ")}.`;
    report(op, "registry/verb-not-allowed", [op.plugin], message);
    return false;
  });

  for (const op of allowed) {
    if (op.verb !== "add" || !op.value) continue;
    const { plugin, kind, id, value } = op;
    const entries = known(kind);
    byKind.set(kind, entries);
    const first = entries.get(id);
    const problem = kind.check?.(value);
    if (!idPattern.test(id)) {
      const hint = `Ids look like "<namespace>.<Segment>…": a lowercase namespace, then letters, digits or "_".`;
      report(
        op,
        "registry/invalid-id",
        [plugin],
        `${kind.id} "${id}" (Plugin "${plugin}") is not a valid id.`,
        hint,
      );
    } else if (!mayAddIn(plugin, id)) {
      const message = `Plugin "${plugin}" cannot add ${kind.id} "${id}": ids it adds must start with "${namespaceOf(plugin)}.".`;
      report(
        op,
        "registry/namespace",
        [plugin],
        message,
        "Add it under your own Namespace, or replace the existing entry instead.",
      );
    } else if (first) {
      const message = `${kind.id} "${id}" is added by both "${first.plugin}" and "${plugin}".`;
      const hint = "Add it once; change an entry another Plugin added with replace or disable.";
      report(op, "registry/duplicate-id", [first.plugin, plugin], message, hint);
    } else if (problem) {
      report(
        op,
        "registry/invalid-entry",
        [plugin],
        `${kind.id} "${id}" (Plugin "${plugin}") is invalid: ${problem}.`,
      );
    } else {
      const entry = { id, plugin, value, enabled: true, overriddenBy: null };
      entries.set(id, { ...entry, before: [], after: [] });
    }
  }

  // Resolved only after every add, so the outcome depends on `requires`, not on recording order.
  const overrides = allowed.filter((op) => op.verb === "replace" || op.verb === "disable");
  for (const [entry, group] of Map.groupBy(overrides, (op) => known(op.kind).get(op.id))) {
    if (!entry) {
      for (const op of group) unknownId(op, `${verbing[op.verb]} ${op.kind.id} "${op.id}"`);
      continue;
    }
    const [first] = group as [Op];
    const plugins = group.map((op) => op.plugin);
    const twice = plugins.find((p, i) => plugins.indexOf(p) !== i);
    if (twice) {
      report(
        first,
        "registry/override-conflict",
        [twice, twice],
        `${first.kind.id} "${entry.id}" is overridden twice by "${twice}".`,
        "Override it once.",
      );
      continue;
    }
    const outermost = group.filter(
      (op) => !group.some((other) => isOuter(requires, other.plugin, op.plugin)),
    );
    const [winner] = outermost as [Op];
    if (outermost.some((op) => op.verb !== winner.verb || op.value !== winner.value)) {
      const peers = outermost.map((op) => op.plugin).sort();
      const message = `${first.kind.id} "${entry.id}" is overridden differently by ${list(peers)}, and neither requires the other.`;
      const hint =
        "Override it again in a Plugin that requires both (for example the Game), or make one require the other.";
      report(first, "registry/override-conflict", peers, message, hint);
      continue;
    }
    const broken = winner.value && winner.kind.checkReplace?.(entry.value, winner.value);
    if (broken) {
      report(
        winner,
        "registry/contract",
        [winner.plugin],
        `Plugin "${winner.plugin}" cannot replace ${winner.kind.id} "${entry.id}": ${broken}.`,
      );
      continue;
    }
    entry.overriddenBy = winner.plugin;
    if (winner.value) entry.value = winner.value;
    else entry.enabled = false;
  }

  for (const op of allowed) {
    if (op.verb !== "order") continue;
    const entry = known(op.kind).get(op.id);
    const what = `orders ${op.kind.id} "${op.id}"`;
    if (!entry) unknownId(op, what);
    for (const relation of ["before", "after"] as const) {
      for (const anchor of op[relation] ?? []) {
        const kinds = [op.kind, ...((op.kind.anchorKinds ?? []) as AnyKind[])];
        if (kinds.some((k) => known(k).has(anchor))) entry?.[relation].push(anchor);
        else unknownId({ ...op, id: anchor }, `${what} ${relation} "${anchor}"`);
      }
    }
  }

  if (issues.length > 0) throw new AppBuildError(issues);
  return {
    kinds: () => [...byKind.keys()],
    entries: <T extends Identified, V extends Verb = Verb>(kind: Kind<T, V>) =>
      [...known(kind as AnyKind).values()] as unknown as Entry<T>[],
    entry: <T extends Identified, V extends Verb = Verb>(kind: Kind<T, V>, id: string) =>
      known(kind as AnyKind).get(id) as unknown as Optional<Entry<T>>,
  };
}

/** Whether `from` requires `to`, directly or through other Plugins. */
function reaches(
  requires: Readonly<Record<string, readonly string[]>>,
  from: string,
  to: string,
): boolean {
  const seen = new Set<string>();
  const stack = [from];
  for (let p = stack.pop(); p !== undefined; p = stack.pop()) {
    for (const required of requires[p] ?? []) {
      if (required === to) return true;
      if (!seen.has(required)) stack.push(required);
      seen.add(required);
    }
  }
  return false;
}

/**
 * Whether `outer` requires `inner` and not the other way round. A Backend that requires the
 * Plugin needing its contract closes a loop, so the two are peers, and no Plugin is outer to itself.
 */
export const isOuter = (
  requires: Readonly<Record<string, readonly string[]>>,
  outer: string,
  inner: string,
): boolean => reaches(requires, outer, inner) && !reaches(requires, inner, outer);

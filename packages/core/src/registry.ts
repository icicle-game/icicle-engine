export type Verb = "add" | "replace" | "disable" | "order";

/** A kind of Registry Entry, such as Component or System; Plugins define kinds through this same API. */
export interface Kind<T extends { readonly id: string }> {
  readonly id: string;
  readonly verbs: readonly Verb[];
  /** Type-only: the value each entry of this kind holds. */
  readonly value?: T;
}

export interface KindOptions {
  readonly verbs: readonly Verb[];
}

export function defineKind<T extends { readonly id: string }>(
  id: string,
  options: KindOptions,
): Kind<T> {
  return { id, verbs: options.verbs };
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
  readonly overriddenBy: string | null;
  readonly before: readonly string[];
  readonly after: readonly string[];
}

/** The frozen Registry of one App. */
export interface Registry {
  /** Entries of one kind in registration order; an entry's position is its dense index. */
  entries<T extends { readonly id: string }>(kind: Kind<T>): readonly Entry<T>[];
}

export interface RegistryBuilder {
  add<T extends { readonly id: string }>(plugin: string, kind: Kind<T>, value: T): void;
  /** Override: the entry keeps its id but holds `value`. */
  replace<T extends { readonly id: string }>(
    plugin: string,
    kind: Kind<T>,
    id: string,
    value: T,
  ): void;
  /** Override: the entry stays registered but disabled. */
  disable<T extends { readonly id: string }>(plugin: string, kind: Kind<T>, id: string): void;
  /** Resolves every recorded operation; throws an AppBuildError listing all problems. */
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

const idPattern = /^[a-z][a-z0-9]*(\.[A-Za-z0-9_]+)+$/;
const namespaceOf = (name: string): string => name.split(".", 1)[0] ?? name;

const list = (names: readonly string[]): string => {
  const quoted = names.map((n) => `"${n}"`);
  return quoted.length < 2
    ? quoted.join("")
    : `${quoted.slice(0, -1).join(", ")} and ${quoted.at(-1)}`;
};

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

type AnyKind = Kind<{ readonly id: string }>;

function unknownId(
  plugin: string,
  kind: AnyKind,
  id: string,
  what: string,
  known: Iterable<string> = [],
): BuildIssue {
  let closest: string | undefined;
  for (const k of known) {
    if (closest === undefined || editDistance(id, k) < editDistance(id, closest)) closest = k;
  }
  const issue = {
    code: "registry/unknown-id",
    kind: kind.id,
    id,
    plugins: [plugin],
    message: `Plugin "${plugin}" ${what}, which is not registered.`,
  };
  return closest === undefined ? issue : { ...issue, hint: `Did you mean "${closest}"?` };
}

interface Added {
  readonly plugin: string;
  readonly kind: AnyKind;
  readonly value: { readonly id: string };
}

interface Overriding {
  readonly verb: "replace" | "disable";
  readonly plugin: string;
  readonly kind: AnyKind;
  readonly id: string;
  readonly value: unknown;
}

type MutableEntry = { -readonly [K in keyof Entry<unknown>]: Entry<unknown>[K] };

export interface RegistryOptions {
  /** Each Plugin's direct `requires`; a Plugin that requires another, even indirectly, is outer to it. */
  readonly requires?: Readonly<Record<string, readonly string[]>>;
}

export function createRegistryBuilder(options: RegistryOptions = {}): RegistryBuilder {
  const requires = options.requires ?? {};
  const isOuter = (outer: string, inner: string, seen = new Set<string>()): boolean =>
    (requires[outer] ?? []).some(
      (p) => p === inner || (!seen.has(p) && (seen.add(p), isOuter(p, inner, seen))),
    );
  const adds: Added[] = [];
  const overrides: Overriding[] = [];
  return {
    add(plugin, kind, value) {
      adds.push({ plugin, kind: kind as AnyKind, value });
    },
    replace(plugin, kind, id, value) {
      overrides.push({ verb: "replace", plugin, kind: kind as AnyKind, id, value });
    },
    disable(plugin, kind, id) {
      overrides.push({ verb: "disable", plugin, kind: kind as AnyKind, id, value: undefined });
    },
    build() {
      const issues: BuildIssue[] = [];
      const byKind = new Map<AnyKind, Map<string, MutableEntry>>();
      for (const { plugin, kind, value } of adds) {
        const entries = byKind.get(kind) ?? new Map<string, MutableEntry>();
        byKind.set(kind, entries);
        const first = entries.get(value.id);
        if (!idPattern.test(value.id)) {
          issues.push({
            code: "registry/invalid-id",
            kind: kind.id,
            id: value.id,
            plugins: [plugin],
            message: `${kind.id} "${value.id}" (Plugin "${plugin}") is not a valid id.`,
            hint: 'Ids look like "<namespace>.<Segment>…": a lowercase namespace, then letters, digits or "_".',
          });
          continue;
        }
        if (namespaceOf(value.id) !== namespaceOf(plugin)) {
          issues.push({
            code: "registry/namespace",
            kind: kind.id,
            id: value.id,
            plugins: [plugin],
            message: `Plugin "${plugin}" cannot add ${kind.id} "${value.id}": ids it adds must start with "${namespaceOf(plugin)}.".`,
            hint: "Add it under your own Namespace, or replace the existing entry instead.",
          });
          continue;
        }
        if (first) {
          issues.push({
            code: "registry/duplicate-id",
            kind: kind.id,
            id: value.id,
            plugins: [first.plugin, plugin],
            message: `${kind.id} "${value.id}" is added by both "${first.plugin}" and "${plugin}".`,
            hint: "Add it once; change an entry another Plugin added with replace or disable.",
          });
          continue;
        }
        const entry = { id: value.id, plugin, value, enabled: true, overriddenBy: null };
        entries.set(value.id, { ...entry, before: [], after: [] });
      }

      // Resolved only now, so the outcome depends on `requires`, not on recording order.
      const groups = Map.groupBy(overrides, (o) => byKind.get(o.kind)?.get(o.id));
      for (const [entry, group] of groups) {
        if (!entry) {
          for (const o of group) {
            const what = `${o.verb === "replace" ? "replaces" : "disables"} ${o.kind.id} "${o.id}"`;
            issues.push(unknownId(o.plugin, o.kind, o.id, what, byKind.get(o.kind)?.keys()));
          }
          continue;
        }
        const { kind, id } = group[0] as Overriding;
        const plugins = group.map((o) => o.plugin);
        const twice = plugins.find((p, i) => plugins.indexOf(p) !== i);
        if (twice) {
          issues.push({
            code: "registry/override-conflict",
            kind: kind.id,
            id,
            plugins: [twice, twice],
            message: `${kind.id} "${id}" is overridden twice by "${twice}".`,
            hint: "Override it once.",
          });
          continue;
        }
        const outermost = group.filter((o) => !group.some((p) => isOuter(p.plugin, o.plugin)));
        const [winner] = outermost as [Overriding];
        if (outermost.some((o) => o.verb !== winner.verb || o.value !== winner.value)) {
          const peers = outermost.map((o) => o.plugin).sort();
          issues.push({
            code: "registry/override-conflict",
            kind: kind.id,
            id,
            plugins: peers,
            message: `${kind.id} "${id}" is overridden differently by ${list(peers)}, and neither requires the other.`,
            hint: "Override it again in a Plugin that requires both (for example the Game), or make one require the other.",
          });
          continue;
        }
        entry.overriddenBy = winner.plugin;
        if (winner.verb === "disable") entry.enabled = false;
        else entry.value = winner.value;
      }

      if (issues.length > 0) throw new AppBuildError(issues);
      return {
        entries: <T extends { readonly id: string }>(kind: Kind<T>) =>
          [...(byKind.get(kind as AnyKind)?.values() ?? [])] as Entry<T>[],
      };
    },
  };
}

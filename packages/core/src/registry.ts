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

type AnyKind = Kind<{ readonly id: string }>;

interface Added {
  readonly plugin: string;
  readonly kind: AnyKind;
  readonly value: { readonly id: string };
}

export function createRegistryBuilder(): RegistryBuilder {
  const adds: Added[] = [];
  return {
    add(plugin, kind, value) {
      adds.push({ plugin, kind: kind as AnyKind, value });
    },
    build() {
      const issues: BuildIssue[] = [];
      const byKind = new Map<AnyKind, Map<string, Entry<unknown>>>();
      for (const { plugin, kind, value } of adds) {
        const entries = byKind.get(kind) ?? new Map<string, Entry<unknown>>();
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
      if (issues.length > 0) throw new AppBuildError(issues);
      return {
        entries: <T extends { readonly id: string }>(kind: Kind<T>) =>
          [...(byKind.get(kind as AnyKind)?.values() ?? [])] as Entry<T>[],
      };
    },
  };
}

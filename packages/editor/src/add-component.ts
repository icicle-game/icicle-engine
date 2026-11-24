import type { JsonObject } from "@icicle-engine/core/protocol-client";

type Schemas = Readonly<Record<string, JsonObject>>;

/** A Component that can be added. */
export interface Choice {
  readonly id: string;
  /** Its id after the last `.`. */
  readonly short: string;
  readonly plugin: string;
  /** Short names of the Components it requires, even indirectly, that some target lacks. */
  readonly alsoAdds: readonly string[];
}

/** Choices under the Plugin that registers them, or with no `plugin` the matches of a search. */
export interface ChoiceGroup {
  readonly plugin?: string;
  readonly choices: readonly Choice[];
}

const meta = (schema: JsonObject | undefined) =>
  (schema?.["x-icicle"] ?? {}) as {
    plugin?: string;
    requires?: readonly string[];
    derived?: boolean;
    object?: boolean;
  };

export const shortName = (id: string): string => id.slice(id.lastIndexOf(".") + 1);

const byText = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

/** What `id` requires, nearest first, each once. */
function required(schemas: Schemas, id: string): string[] {
  const out: string[] = [];
  for (let i = -1; i < out.length; i++) {
    for (const r of meta(schemas[i < 0 ? id : (out[i] as string)]).requires ?? []) {
      if (r !== id && !out.includes(r)) out.push(r);
    }
  }
  return out;
}

/**
 * The Components that can be added to `targets` (each its Components' ids): neither derived nor
 * Object Components, nor on every target already. With nothing typed, grouped by Plugin and sorted
 * by name; otherwise those whose id or Plugin holds each typed word, in one group, names starting
 * with the first word first.
 */
export function addChoices(
  schemas: Schemas,
  targets: readonly (readonly string[])[],
  query: string,
): readonly ChoiceGroup[] {
  const choices: Choice[] = [];
  for (const [id, schema] of Object.entries(schemas)) {
    const { plugin = "", derived, object } = meta(schema);
    if (derived || object || targets.every((t) => t.includes(id))) continue;
    const alsoAdds = required(schemas, id)
      .filter((r) => targets.some((t) => !t.includes(r)))
      .map(shortName);
    choices.push({ id, short: shortName(id), plugin, alsoAdds });
  }
  const words = query.toLowerCase().split(/\s+/).filter(Boolean);
  if (words.length === 0) {
    const groups = new Map<string, Choice[]>();
    for (const c of choices) groups.set(c.plugin, [...(groups.get(c.plugin) ?? []), c]);
    return [...groups]
      .sort(([a], [b]) => byText(a, b))
      .map(([plugin, cs]) => ({ plugin, choices: cs.sort((a, b) => byText(a.short, b.short)) }));
  }
  const found = choices.filter((c) =>
    words.every((w) => c.id.toLowerCase().includes(w) || c.plugin.toLowerCase().includes(w)),
  );
  const leads = (c: Choice) => (c.short.toLowerCase().startsWith(words[0] as string) ? 0 : 1);
  found.sort((a, b) => leads(a) - leads(b) || byText(a.id, b.id));
  return found.length === 0 ? [] : [{ choices: found }];
}

/** The Components among `components` that require `id` directly. */
export const requiredBy = (schemas: Schemas, components: readonly string[], id: string): string[] =>
  components.filter((c) => meta(schemas[c]).requires?.includes(id));

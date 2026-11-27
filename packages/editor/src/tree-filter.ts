import type { Optional } from "@icicle-engine/core/protocol-client";
/**
 * The tree's filter: `t:<text>` keeps the Entities with a Component whose registered name has
 * `text` at the start of one of its segments, `-t:<text>` those without one, and the other words,
 * joined by single spaces, are part of the Entity's name. Every word must hold; case is ignored.
 */
export interface TreeFilter {
  readonly name: string;
  readonly has: readonly string[];
  readonly lacks: readonly string[];
}

/** The filter `query` writes, or undefined for none. */
export function parseFilter(query: string): Optional<TreeFilter> {
  const name: string[] = [];
  const has: string[] = [];
  const lacks: string[] = [];
  for (const word of query.toLowerCase().split(/\s+/)) {
    if (word.startsWith("t:")) has.push(word.slice(2));
    else if (word.startsWith("-t:")) lacks.push(word.slice(3));
    else name.push(word);
  }
  // A bare `t:` is left out, so the tree stays while the type is typed.
  const filter = {
    name: name.filter(Boolean).join(" "),
    has: has.filter(Boolean),
    lacks: lacks.filter(Boolean),
  };
  return filter.name || filter.has.length || filter.lacks.length ? filter : undefined;
}

const hasType = (components: readonly string[], text: string) =>
  components.some((c) => `.${c.toLowerCase()}`.includes(`.${text}`));

/** Whether the Entity named `name` with `components` holds to `f`. */
export function matches(
  f: TreeFilter,
  e: { name: string; components: readonly string[] },
): boolean {
  return (
    e.name.toLowerCase().includes(f.name) &&
    f.has.every((t) => hasType(e.components, t)) &&
    !f.lacks.some((t) => hasType(e.components, t))
  );
}

/** `query` with `word` added at its end, or taken out where it has it in any case. */
export function toggleWord(query: string, word: string): string {
  const words = query.split(/\s+/).filter(Boolean);
  const rest = words.filter((w) => w.toLowerCase() !== word.toLowerCase());
  return (rest.length < words.length ? rest : [...words, word]).join(" ");
}

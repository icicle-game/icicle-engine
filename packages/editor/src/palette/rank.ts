import { fuzzyMatch } from "@icicle-engine/ui";

/** A command as the Palette matches it. */
export interface PaletteEntry {
  readonly id: string;
  /** `<category>: <title>` in the Editor's language. */
  readonly label: string;
  /** The same in en-US. */
  readonly english: string;
}

/** A command in the Palette's list, with the indices of `label` its query matched. */
export interface Ranked {
  readonly id: string;
  readonly positions: readonly number[];
}

/** How many recently run commands the empty Palette lists first. */
const RECENT_SHOWN = 8;
/** How many recently run commands get a bonus, the newest the most. */
const RECENT_BONUS = 6;
/** What the label, the English label and the id each score less. */
const FIELD_PENALTY = [0, 1, 3];

const byLabel = (a: PaletteEntry, b: PaletteEntry) =>
  a.label.length - b.label.length || a.label.localeCompare(b.label);

/**
 * The Palette's commands for `query`, given the ids last run from it, newest first. With no query:
 * the recent ones, then the rest by category and title. Otherwise the matching ones by score plus
 * a recency bonus, then shorter and alphabetical labels; a command scores the best of its label,
 * its English label less 1 and its id less 3.
 */
export function rankCommands(
  query: string,
  entries: readonly PaletteEntry[],
  recent: readonly string[],
): { readonly recent: readonly Ranked[]; readonly rest: readonly Ranked[] } {
  if (query.trim() === "") {
    const byId = new Map(entries.map((e) => [e.id, e]));
    const first = recent.filter((id) => byId.has(id)).slice(0, RECENT_SHOWN);
    const rest = entries
      .filter((e) => !first.includes(e.id))
      .sort((a, b) => a.label.localeCompare(b.label));
    return {
      recent: first.map((id) => ({ id, positions: [] })),
      rest: rest.map(({ id }) => ({ id, positions: [] })),
    };
  }
  const scored = entries.flatMap((entry) => {
    const own = fuzzyMatch(query, entry.label);
    const scores = [
      own?.score,
      fuzzyMatch(query, entry.english)?.score,
      fuzzyMatch(query, entry.id)?.score,
    ].map((s, i) => (s === undefined ? undefined : s - (FIELD_PENALTY[i] as number)));
    const known = scores.filter((s): s is number => s !== undefined);
    if (known.length === 0) return [];
    const at = recent.indexOf(entry.id);
    const bonus = at >= 0 && at < RECENT_BONUS ? RECENT_BONUS - at : 0;
    return [{ entry, score: Math.max(...known) + bonus, positions: own?.positions ?? [] }];
  });
  scored.sort((a, b) => b.score - a.score || byLabel(a.entry, b.entry));
  return { recent: [], rest: scored.map(({ entry, positions }) => ({ id: entry.id, positions })) };
}

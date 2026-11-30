import type { Optional } from "@icicle-engine/core";

/** A fuzzy match: its score and the UTF-16 indices of the matched characters, ascending. */
export interface FuzzyMatch {
  readonly score: number;
  readonly positions: readonly number[];
}

const SEPARATORS = new Set([" ", ".", "-", "_", "/", ":"]);
const NONE = Number.NEGATIVE_INFINITY;

const isLower = (c: string) => c !== c.toUpperCase() && c === c.toLowerCase();
const isUpper = (c: string) => c !== c.toLowerCase() && c === c.toUpperCase();

/** The best match of one query word in `text`, by dynamic programming over (word, text) positions. */
function matchWord(word: string, text: string): Optional<FuzzyMatch> {
  const n = word.length;
  const m = text.length;
  if (n > m) return undefined;
  const lowerText = text.toLowerCase();
  const lowerWord = word.toLowerCase();
  const charScore = (i: number, j: number): number => {
    const c = text[j] as string;
    const before = j === 0 ? "" : (text[j - 1] as string);
    const wordStart = j === 0 || SEPARATORS.has(before) || (isLower(before) && isUpper(c));
    return 1 + (wordStart ? 8 : 0) + (j === 0 ? 4 : 0) + (word[i] === c ? 1 : 0);
  };
  // score[i][j]: the best score of word[0..i] with word[i] at text[j]; from[i][j] where word[i-1] is.
  const score: Float64Array[] = [];
  const from: Int32Array[] = [];
  for (let i = 0; i < n; i++) {
    const row = new Float64Array(m).fill(NONE);
    const back = new Int32Array(m).fill(-1);
    const prev = score[i - 1];
    // The best of prev[0..j-4], each a gap of at least three, so a flat -3.
    let far = NONE;
    let farAt = -1;
    for (let j = i; j < m; j++) {
      if (prev && j - 4 >= 0 && (prev[j - 4] as number) > far) {
        far = prev[j - 4] as number;
        farAt = j - 4;
      }
      if (lowerText[j] !== lowerWord[i]) continue;
      if (!prev) {
        row[j] = charScore(i, j) - Math.min(j, 5);
        continue;
      }
      let best = far - 3;
      let at = farAt;
      for (const [k, step] of [
        [j - 1, 5],
        [j - 2, -1],
        [j - 3, -2],
      ] as const) {
        if (k >= 0 && (prev[k] as number) + step > best) {
          best = (prev[k] as number) + step;
          at = k;
        }
      }
      if (best === NONE) continue;
      row[j] = best + charScore(i, j);
      back[j] = at;
    }
    score.push(row);
    from.push(back);
  }
  const last = score[n - 1] as Float64Array;
  let end = -1;
  for (let j = 0; j < m; j++) {
    if (last[j] !== NONE && (end < 0 || (last[j] as number) > (last[end] as number))) end = j;
  }
  if (end < 0) return undefined;
  const positions: number[] = [];
  for (let i = n - 1, j = end; i >= 0; j = (from[i] as Int32Array)[j] as number, i--) {
    positions.unshift(j);
  }
  return { score: last[end] as number, positions };
}

/**
 * Scores `text` against `query`: each whitespace-separated word of the query must match as a
 * case-insensitive subsequence, in any order, and the words' best scores add up. A hit scores 1,
 * 8 more at a word start (the string start, after a space, `.`, `-`, `_`, `/` or `:`, or an
 * uppercase letter after a lowercase one), 4 more at the string start, 5 more next to the previous
 * hit and 1 more in the exact case; each character skipped between hits costs 1 (3 at most per
 * gap), and each before the first hit 1 (5 at most). Nothing when a word does not match.
 */
export function fuzzyMatch(query: string, text: string): Optional<FuzzyMatch> {
  let score = 0;
  const positions = new Set<number>();
  for (const word of query.split(/\s+/).filter((w) => w !== "")) {
    const match = matchWord(word, text);
    if (!match) return undefined;
    score += match.score;
    for (const p of match.positions) positions.add(p);
  }
  return { score, positions: [...positions].sort((a, b) => a - b) };
}

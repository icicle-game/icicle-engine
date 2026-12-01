// biome-ignore-all lint/style/noNonNullAssertion: typed arrays are indexed within their lengths.

/** The same without hashes: rows made to have one hash take no longer than others. */
function rowIdsBySorting(rows: Int32Array, width: number) {
  const count = rows.length / width;
  const compare = (a: number, b: number) => {
    for (let k = 0; k < width; k++) {
      const way = rows[a * width + k]! - rows[b * width + k]!;
      if (way !== 0) return way;
    }
    return 0;
  };
  const sorted = Uint32Array.from({ length: count }, (_, row) => row);
  sorted.sort((a, b) => compare(a, b) || a - b);
  // Each row's first, then each first's number.
  const ids = new Uint32Array(count);
  for (let i = 0; i < count; i++) {
    const same = i > 0 && compare(sorted[i - 1]!, sorted[i]!) === 0;
    ids[sorted[i]!] = same ? ids[sorted[i - 1]!]! : sorted[i]!;
  }
  const first: number[] = [];
  for (let row = 0; row < count; row++) {
    ids[row] = ids[row] === row ? first.push(row) - 1 : ids[ids[row]!]!;
  }
  return { ids, first: Uint32Array.from(first) };
}

/**
 * Numbers the distinct rows of `width` integers each in order of first appearance: `ids` per row,
 * and in `first` the row each id first appeared at.
 */
export function rowIds(
  rows: Int32Array,
  width: number,
): { readonly ids: Uint32Array; readonly first: Uint32Array } {
  const count = rows.length / width;
  const ids = new Uint32Array(count);
  const first = new Uint32Array(count);
  // Open addressing, at most half full; a slot holds an id plus 1.
  let size = 16;
  while (size < count * 2) size *= 2;
  const slots = new Uint32Array(size);
  let next = 0;
  let collisions = 0;
  for (let row = 0; row < count; row++) {
    const at = row * width;
    let hash = 0;
    for (let k = 0; k < width; k++) {
      hash = Math.imul(hash ^ rows[at + k]!, 0x9e3779b1);
      hash ^= hash >>> 15;
    }
    for (let slot = hash & (size - 1); ; slot = (slot + 1) & (size - 1)) {
      const id = slots[slot]! - 1;
      if (id < 0) {
        ids[row] = next;
        first[next++] = row;
        slots[slot] = next;
        break;
      }
      const other = first[id]! * width;
      let k = 0;
      while (k < width && rows[other + k] === rows[at + k]) k++;
      if (k === width) {
        ids[row] = id;
        break;
      }
      if (++collisions > count * 8) return rowIdsBySorting(rows, width);
    }
  }
  return { ids, first: first.slice(0, next) };
}

/** The float whose bits stand for `x` in a row, where 0 equals -0 and every NaN equals every other. */
export const rowFloat = (x: number): number => (Number.isNaN(x) ? Number.NaN : x + 0);

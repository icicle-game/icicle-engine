import type { Optional } from "@icicle-engine/core";
import type { SortKey } from "./sort-key.ts";

/** A run of `count` sorted slots from index `first` that share one Draw Bucket, so one draw covers it. */
export interface Segment {
  readonly first: number;
  readonly count: number;
  readonly bucket: number;
}

interface Entry {
  readonly hi: number;
  readonly lo: number;
  readonly bucket: number;
}

/**
 * The Sprite Pool slots in draw order and their segment table. Changes are buffered until
 * `update`, which re-inserts only the changed slots.
 */
export class SortedSprites {
  /** By slot. */
  readonly #entries: Optional<Entry>[] = [];
  readonly #changed = new Set<number>();
  #slots: number[] = [];
  #segments: Segment[] = [];

  /** In draw order: by Sort Key, then by slot. */
  get slots(): readonly number[] {
    return this.#slots;
  }

  get segments(): readonly Segment[] {
    return this.#segments;
  }

  set(slot: number, key: Readonly<SortKey>, bucket: number): void {
    const old = this.#entries[slot];
    if (old && old.hi === key.hi && old.lo === key.lo && old.bucket === bucket) return;
    this.#entries[slot] = { hi: key.hi, lo: key.lo, bucket };
    this.#changed.add(slot);
  }

  delete(slot: number): void {
    if (!this.#entries[slot]) return;
    this.#entries[slot] = undefined;
    this.#changed.add(slot);
  }

  /** Applies the changes since the last call; returns whether the slots or segments changed. */
  update(): boolean {
    if (this.#changed.size === 0) return false;
    const entries = this.#entries;
    const before = (a: number, b: number): number => {
      const x = entries[a] as Entry;
      const y = entries[b] as Entry;
      return x.hi - y.hi || x.lo - y.lo || a - b;
    };
    const kept = this.#slots.filter((s) => !this.#changed.has(s));
    const moved = [...this.#changed].filter((s) => entries[s]).sort(before);
    // Merging the sorted changes into the untouched order costs O(n + k log k).
    const slots: number[] = [];
    let i = 0;
    let j = 0;
    while (i < kept.length || j < moved.length) {
      const a = kept[i];
      const b = moved[j];
      if (b === undefined || (a !== undefined && before(a, b) < 0)) {
        slots.push(a as number);
        i++;
      } else {
        slots.push(b);
        j++;
      }
    }
    this.#changed.clear();
    this.#slots = slots;
    const bucketAt = (i: number) => (entries[slots[i] as number] as Entry).bucket;
    this.#segments = [];
    for (let first = 0, i = 1; i <= slots.length; i++) {
      if (i < slots.length && bucketAt(i) === bucketAt(first)) continue;
      this.#segments.push({ first, count: i - first, bucket: bucketAt(first) });
      first = i;
    }
    return true;
  }
}

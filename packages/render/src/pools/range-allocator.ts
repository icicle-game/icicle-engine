import type { Optional } from "@icicle-engine/core";

interface Range {
  readonly at: number;
  readonly count: number;
}

/**
 * Which units of a space that only gets longer are taken. A range takes the first free run that
 * holds it, in address order, or in the order they were freed without `merge`.
 */
export class RangeAllocator {
  readonly #merge: boolean;
  readonly #free: Range[] = [];
  #end = 0;
  #used = 0;

  /** `merge` joins freed neighbors into one run; on by default. */
  constructor({ merge = true }: { readonly merge?: boolean } = {}) {
    this.#merge = merge;
  }

  /** One past the last unit ever taken or added. */
  get end(): number {
    return this.#end;
  }

  /** Units taken. */
  get used(): number {
    return this.#used;
  }

  /** The longest free run, were the space `capacity` long. */
  largestFree(capacity: number = this.#end): number {
    return Math.max(
      capacity - this.#end + this.#tail(),
      this.#free.reduce((most, r) => Math.max(most, r.count), 0),
    );
  }

  /** Where `count` units fit before `end`; undefined when no free run holds them. */
  fit(count: number): Optional<number> {
    return count === 0 ? this.#end : this.#free[this.#firstFit(count)]?.at;
  }

  /** Where `end` has to be for `count` units to fit before it. */
  endToFit(count: number): number {
    return this.fit(count) === undefined ? this.#end - this.#tail() + count : this.#end;
  }

  /** Takes `count` units where they fit, or from `end` on, moving it; returns the first. */
  allocate(count: number): number {
    this.#used += count;
    const index = count === 0 ? -1 : this.#firstFit(count);
    const run = this.#free[index];
    if (!run) {
      const at = this.#end;
      this.#end += count;
      return at;
    }
    if (run.count === count) this.#free.splice(index, 1);
    else this.#free[index] = { at: run.at + count, count: run.count - count };
    return run.at;
  }

  /** Gives back units taken. */
  free(at: number, count: number): void {
    this.#used -= count;
    this.#insert(at, count);
  }

  /** Moves `end` up to `end`; the units added are free. */
  extendTo(end: number): void {
    const at = this.#end;
    this.#end = end;
    this.#insert(at, end - at);
  }

  /** Free units right before `end`. */
  #tail(): number {
    const last = this.#free.at(-1);
    return last && last.at + last.count === this.#end ? last.count : 0;
  }

  #firstFit(count: number): number {
    return this.#free.findIndex((r) => r.count >= count);
  }

  #insert(at: number, count: number): void {
    if (count === 0) return;
    const free = this.#free;
    if (!this.#merge) {
      free.push({ at, count });
      return;
    }
    const after = free.findIndex((r) => r.at > at);
    let index = after < 0 ? free.length : after;
    let end = at + count;
    const [before, next] = [free[index - 1], free[index]];
    let replaced = 0;
    if (next?.at === end) {
      end += next.count;
      replaced++;
    }
    if (before && before.at + before.count === at) {
      at = before.at;
      index--;
      replaced++;
    }
    free.splice(index, replaced, { at, count: end - at });
  }
}

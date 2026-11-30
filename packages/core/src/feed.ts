import type { Optional } from "@icicle-engine/types";

/**
 * The newest records of a sequence, read by cursor. A record's cursor is how many were pushed
 * before it, whether or not they are still kept.
 */
export interface Feed<T> {
  /** The cursor of the oldest record kept. */
  readonly start: number;
  /** The cursor past the newest record: where a reader that has them all continues. */
  readonly end: number;
  /** Appends a record, dropping the oldest past the capacity; undefined takes a cursor without a record. */
  push(record: Optional<T>): void;
  /**
   * Up to `limit` records that pass `where`, from the `since` cursor on, and the cursor to read
   * from next. A cursor older than `start` skips what was dropped. One past `end` came from another
   * Feed, such as that of the App before a rebuild. Both read from the oldest record kept.
   */
  read(
    since?: number,
    limit?: number,
    where?: (record: T) => boolean,
  ): { records: T[]; cursor: number };
}

export function createFeed<T>(capacity: number): Feed<T> {
  /** The record at cursor `c` is at `c % capacity`. */
  const kept: Optional<T>[] = [];
  let end = 0;
  const start = () => Math.max(0, end - capacity);
  return {
    get start() {
      return start();
    },
    get end() {
      return end;
    },
    push(record) {
      kept[end++ % capacity] = record;
    },
    read(since = 0, limit = Infinity, where = () => true) {
      const records: T[] = [];
      let cursor = since > end ? start() : Math.max(since, start());
      for (; cursor < end && records.length < limit; cursor++) {
        const record = kept[cursor % capacity];
        if (record !== undefined && where(record)) records.push(record);
      }
      return { records, cursor };
    },
  };
}

import type { JsonValue } from "./component.ts";
import { defineMethod, type MethodOf } from "./inspection-method.ts";
import type { InspectionMethods, LogLevel, LogRecord } from "./protocol-client.ts";
import { schema } from "./schema.ts";

type ReadParams = InspectionMethods["log.read"]["params"];
type ReadResult = InspectionMethods["log.read"]["result"];

/** The App's structured log; the Host may also copy records to its own sink. */
export interface Log {
  /** Appends a record stamped with the App's current frame. */
  write(level: LogLevel, source: string, msg: string, data?: JsonValue): void;
  /** Records from the `since` cursor on that pass the filters, and the cursor after them. */
  read(params?: ReadParams): ReadResult;
}

const levels: readonly LogLevel[] = ["debug", "info", "warn", "error"];
// shortcut: keeps only the newest 10k to 20k records; add a Host sink if the whole log is needed.
const CAPACITY = 10_000;

export function createLog(frame: () => number): Log {
  const records: LogRecord[] = [];
  /** How many records were dropped from the front; cursors count every record ever written. */
  let dropped = 0;
  return {
    write(level, source, msg, data) {
      records.push(
        data === undefined
          ? { frame: frame(), level, source, msg }
          : { frame: frame(), level, source, msg, data },
      );
      // Dropping in halves keeps writes O(1) on average.
      if (records.length === 2 * CAPACITY) {
        records.splice(0, CAPACITY);
        dropped += CAPACITY;
      }
    },
    read({ since = 0, level = "debug", source, limit = Infinity } = {}) {
      const lowest = levels.indexOf(level);
      const found: LogRecord[] = [];
      let cursor = Math.max(since, dropped);
      for (; cursor < dropped + records.length && found.length < limit; cursor++) {
        const r = records[cursor - dropped] as LogRecord;
        if (levels.indexOf(r.level) >= lowest && (source === undefined || r.source === source)) {
          found.push(r);
        }
      }
      return { records: found, cursor };
    },
  };
}

const level = schema.enum(...levels);

export const logRead: MethodOf<"log.read"> = defineMethod({
  id: "log.read",
  summary:
    "Reads log records from a cursor, optionally only from one source or at a level and above.",
  effect: "read",
  params: schema.object({
    since: schema.optional(schema.integer()),
    level: schema.optional(level),
    source: schema.optional(schema.string()),
    limit: schema.optional(schema.integer(1)),
  }),
  result: schema.object({
    records: schema.array(
      schema.object({
        frame: schema.integer(),
        level,
        source: schema.string(),
        msg: schema.string(),
        data: schema.optional(schema.raw<JsonValue>({})),
      }),
    ),
    cursor: schema.integer(),
  }),
  handle: (params, app) => app.log.read(params),
});

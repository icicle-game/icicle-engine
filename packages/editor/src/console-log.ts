/** What the Console shows: the Apps' log records and the Editor's own errors, as they came. */
import type { LogLevel } from "@icicle-engine/core/protocol-client";
import { type State, state } from "./state.ts";

export interface ConsoleEntry {
  /** Counts every entry the Editor took in, cleared ones too. */
  readonly seq: number;
  /** `Date.now()` when it came. */
  readonly at: number;
  /** The appId of the App it came from or is about; none for the Editor's own. */
  readonly app?: string;
  readonly level: LogLevel;
  /** The log record's source, `editor` for the Editor's own errors, `host` for an App's last error. */
  readonly source: string;
  readonly message: string;
  /** The log record's frame. */
  readonly frame?: number;
}

/** Which levels the Console shows: all, warnings and errors, or errors alone. */
export type LevelFilter = "all" | "warn" | "error";

export interface ConsoleLog {
  readonly entries: () => readonly ConsoleEntry[];
  /** The entries the level filter lets through. */
  readonly shown: () => readonly ConsoleEntry[];
  readonly filter: State<LevelFilter>;
  readonly counts: () => { readonly error: number; readonly warn: number };
  push(...entries: Omit<ConsoleEntry, "seq" | "at">[]): void;
  clear(): void;
}

// shortcut: only the newest 1000 entries are kept; make the list virtual when more history is needed.
const CAPACITY = 1000;

// biome-ignore lint/style/noRestrictedGlobals: a message is stamped with the time the user saw it come.
export function consoleLog(now: () => number = Date.now): ConsoleLog {
  const entries = state<readonly ConsoleEntry[]>([]);
  const filter = state<LevelFilter>("all");
  let seq = 0;
  const count = (level: LogLevel) => entries.get().filter((e) => e.level === level).length;
  return {
    entries: entries.get,
    shown: () => {
      const f = filter.get();
      return entries
        .get()
        .filter((e) => f === "all" || e.level === "error" || (f === "warn" && e.level === "warn"));
    },
    filter,
    counts: () => ({ error: count("error"), warn: count("warn") }),
    push(...added) {
      if (added.length === 0) return;
      const stamped = added.map((e) => ({ seq: seq++, at: now(), ...e }));
      entries.set([...entries.get(), ...stamped].slice(-CAPACITY));
    },
    clear: () => entries.set([]),
  };
}

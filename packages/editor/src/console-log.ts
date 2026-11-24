/** What the Console shows: the Apps' log records and the Editor's own errors, as they came. */
import type { JsonValue, LogLevel } from "@icicle-engine/core/protocol-client";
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
  /** The log record's data, as it came. */
  readonly data?: JsonValue;
}

/** Where the shown entries come from: anywhere, one App (`app:play`) or one source (`source:icicle.physics`). */
export type ConsoleFrom = "all" | `app:${string}` | `source:${string}`;

/** Which entries the Console shows, and how. */
export interface ConsoleView {
  readonly levels: Readonly<Record<LogLevel, boolean>>;
  /** Whether repeats in a row show as one row. */
  readonly collapse: boolean;
  readonly from: ConsoleFrom;
  /** Matched in the message or the source, whatever the case; empty matches all. */
  readonly search: string;
}

/** The Console's settings kept in the Layout file. */
export type ConsolePrefs = Pick<ConsoleView, "levels" | "collapse"> & {
  readonly clearOnPlay: boolean;
};

export const defaultConsolePrefs: ConsolePrefs = {
  levels: { debug: false, info: true, warn: true, error: true },
  collapse: true,
  clearOnPlay: true,
};

/** One row: entries in a row alike in all but time and frame, from the first to the last. */
export interface ConsoleRow {
  readonly first: ConsoleEntry;
  readonly last: ConsoleEntry;
  readonly count: number;
}

export interface ConsoleLog {
  readonly entries: () => readonly ConsoleEntry[];
  readonly view: State<ConsoleView>;
  /** The entries the view lets through, repeats folded where it says, oldest first. */
  readonly rows: () => readonly ConsoleRow[];
  /** How many entries of each level are kept, whatever the view. */
  readonly counts: () => Readonly<Record<LogLevel, number>>;
  /** The Apps and sources of the kept entries, each in the order it first came. */
  readonly origins: () => { readonly apps: readonly string[]; readonly sources: readonly string[] };
  readonly clearOnPlay: State<boolean>;
  /** The view's levels and folding with Clear on Play: what the Layout file keeps. */
  readonly prefs: State<ConsolePrefs>;
  push(...entries: Omit<ConsoleEntry, "seq" | "at">[]): void;
  clear(): void;
  /** Called as a Play App appears: clears the log while Clear on Play is on. */
  playStarted(): void;
}

// shortcut: only the newest 1000 debug entries and 1000 others are kept; make the list virtual when more history is needed.
const CAPACITY = 1000;

const alike = (a: ConsoleEntry, b: ConsoleEntry) =>
  a.app === b.app &&
  a.level === b.level &&
  a.source === b.source &&
  a.message === b.message &&
  JSON.stringify(a.data) === JSON.stringify(b.data);

function passes(e: ConsoleEntry, { levels, from, search }: ConsoleView): boolean {
  if (!levels[e.level]) return false;
  if (from.startsWith("app:") && e.app !== from.slice(4)) return false;
  if (from.startsWith("source:") && e.source !== from.slice(7)) return false;
  const query = search.toLowerCase();
  return e.message.toLowerCase().includes(query) || e.source.toLowerCase().includes(query);
}

// biome-ignore lint/style/noRestrictedGlobals: a message is stamped with the time the user saw it come.
export function consoleLog(now: () => number = Date.now): ConsoleLog {
  const entries = state<readonly ConsoleEntry[]>([]);
  const view = state<ConsoleView>({
    levels: defaultConsolePrefs.levels,
    collapse: defaultConsolePrefs.collapse,
    from: "all",
    search: "",
  });
  const clearOnPlay = state(defaultConsolePrefs.clearOnPlay);
  let seq = 0;
  const count = (level: LogLevel) => entries.get().filter((e) => e.level === level).length;
  return {
    entries: entries.get,
    view,
    rows: () => {
      const v = view.get();
      const rows: ConsoleRow[] = [];
      for (const e of entries.get()) {
        if (!passes(e, v)) continue;
        const last = rows.at(-1);
        if (v.collapse && last && alike(last.last, e)) {
          rows[rows.length - 1] = { first: last.first, last: e, count: last.count + 1 };
        } else rows.push({ first: e, last: e, count: 1 });
      }
      return rows;
    },
    counts: () => ({
      debug: count("debug"),
      info: count("info"),
      warn: count("warn"),
      error: count("error"),
    }),
    origins: () => {
      const apps = new Set<string>();
      const sources = new Set<string>();
      for (const e of entries.get()) {
        if (e.app !== undefined) apps.add(e.app);
        sources.add(e.source);
      }
      return { apps: [...apps], sources: [...sources] };
    },
    clearOnPlay,
    prefs: {
      get: () => {
        const { levels, collapse } = view.get();
        return { levels, collapse, clearOnPlay: clearOnPlay.get() };
      },
      set: ({ levels, collapse, clearOnPlay: clear }) => {
        view.set({ ...view.get(), levels, collapse });
        clearOnPlay.set(clear);
      },
    },
    push(...added) {
      if (added.length === 0) return;
      const all = [...entries.get(), ...added.map((e) => ({ seq: seq++, at: now(), ...e }))];
      const debug = all.filter((e) => e.level === "debug").length;
      // How many of the oldest to drop, debug and the rest apart.
      const over = { debug: debug - CAPACITY, other: all.length - debug - CAPACITY };
      entries.set(all.filter((e) => over[e.level === "debug" ? "debug" : "other"]-- <= 0));
    },
    clear: () => entries.set([]),
    playStarted() {
      if (clearOnPlay.get()) entries.set([]);
    },
  };
}

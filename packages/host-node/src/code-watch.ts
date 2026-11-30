import { stat } from "node:fs/promises";
import { filesOf, stampOf } from "./game-revision.ts";

/** Milliseconds between two looks at the files, and once one has changed. */
const IDLE_MS = 500;
const SETTLE_MS = 150;

/** The code of one build of an App. */
export interface LoadedCode {
  /** The loads of the Game's module whose files it depends on: its own, and each that failed since. */
  readonly revisions: Set<number>;
  /** How often its files changed since it loaded them; files saved together count once. */
  changes: number;
}

/**
 * Counts the changes to the files of each build `loaded` gives; `changed` hears once they have
 * settled. It looks at the files rather than have the system watch them, which can have no watcher
 * left. Returns the stop.
 */
export function watchCode(loaded: () => Iterable<LoadedCode>, changed: () => void): () => void {
  /** The stamp last seen of each file that is not as its revision loaded it. */
  const seen = new WeakMap<LoadedCode, Map<string, string>>();
  const unsettled = new Set<LoadedCode>();
  let stopped = false;
  let timer: NodeJS.Timeout;

  /** Whether a file of `code` changed since the last look. */
  function look(code: LoadedCode, now: ReadonlyMap<string, string>): boolean {
    const last = seen.get(code) ?? new Map<string, string>();
    seen.set(code, last);
    let found = false;
    for (const revision of code.revisions) {
      for (const [path, stamp] of filesOf(revision)) {
        const is = now.get(path);
        if (is === undefined || is === (last.get(path) ?? stamp)) continue;
        last.set(path, is);
        found = true;
      }
    }
    return found;
  }

  async function poll(): Promise<void> {
    const paths = new Set<string>();
    for (const { revisions } of loaded()) {
      for (const revision of revisions)
        for (const path of filesOf(revision).keys()) paths.add(path);
    }
    const stamps = await Promise.all(
      [...paths].map(async (path) => {
        const file = await stat(path).catch(() => undefined);
        return [path, stampOf(file)] as const;
      }),
    );
    if (stopped) return;
    const now = new Map(stamps);
    let found = false;
    for (const code of loaded()) {
      if (!look(code, now)) continue;
      found = true;
      unsettled.add(code);
    }
    if (!found && unsettled.size > 0) {
      const settled = [...loaded()].filter((code) => unsettled.has(code));
      unsettled.clear();
      for (const code of settled) code.changes++;
      if (settled.length > 0) changed();
    }
    next(unsettled.size > 0 ? SETTLE_MS : IDLE_MS);
  }
  const next = (ms: number) => {
    timer = setTimeout(() => void poll(), ms).unref();
  };
  next(IDLE_MS);
  return () => {
    stopped = true;
    clearTimeout(timer);
  };
}

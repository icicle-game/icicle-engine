import type { InspectionClient, LogRecord, Optional } from "@icicle-engine/core/protocol-client";

/** What the Editor knows of one App, kept current from the App's Change Feed. */
export interface ProtocolCache {
  /** The Instance Id of the App last read; another one means the App was replaced. */
  readonly instance: Optional<string>;
  /** Every live Entity in Hierarchy order, as `world.hierarchy` gives it. */
  readonly hierarchy: readonly number[];
  /** Counts the reads of `hierarchy`: another number means Entities came, went, moved or were renamed. */
  readonly structure: number;
  /**
   * The Entities that came, went, moved, were renamed or changed Components since `structure` was
   * `since`; nothing when the cache read the whole World again meanwhile, or no longer knows.
   */
  touchedSince(since: number): Optional<ReadonlySet<number>>;
  /** The App's log records, oldest first, as `log.read` gives them. */
  readonly log: readonly LogRecord[];
  /** The `log.read` cursor of `log[0]`; record `i` is at cursor `logStart + i`. */
  readonly logStart: number;
  /**
   * Reads what changed since the last pull, or the whole World when the App is new to the cache.
   * A pull while another is under way joins it.
   */
  pull(): Promise<void>;
  /** Empties the cache, and drops what a pull under way reads; the next pull meets a new App. */
  forget(): void;
}

/** How many changes of structure the cache remembers the Entities of. */
const TOUCHED = 64;

// shortcut: keeps the newest 10k to 20k records, as the App's own log does; page older ones in if a Panel needs the whole log.
const LOG_CAPACITY = 10_000;

/**
 * A cache of the App behind `client`; `onChange` hears each pull that changed what it holds, with
 * the Selection ids (Scene Id, else `#<entity>`) of the Entities despawned since the last one and
 * not spawned again, and the ids of the Components written or added since, or nothing when the
 * whole World was read afresh. `onReplaced` hears a pull that met another App than the last, once
 * the cache holds the new one and before `onChange` does.
 */
export function createProtocolCache(
  client: InspectionClient,
  onChange: (gone: readonly string[], components: Optional<ReadonlySet<string>>) => void = () => {},
  onReplaced: () => void = () => {},
): ProtocolCache {
  let instance: Optional<string>;
  let cursor: Optional<string>;
  let hierarchy: readonly number[] = [];
  let structure = 0;
  /** The Entities of each change of structure since the World was last read whole, at most 64. */
  let touched: { readonly structure: number; readonly entities: readonly number[] }[] = [];
  let wholeAt = 0;
  let log: LogRecord[] = [];
  let logStart = 0;
  let pulling: Optional<Promise<void>>;
  /** Counts the times it forgot, so what a pull from before one read is dropped. */
  let era = 0;

  /** Appends the records `log.read` gave up to `end`; true when there were any. */
  function append(records: readonly LogRecord[], end: number): boolean {
    if (log.length === 0) logStart = end - records.length;
    log.push(...records);
    if (log.length >= 2 * LOG_CAPACITY) {
      log.splice(0, LOG_CAPACITY);
      logStart += LOG_CAPACITY;
    }
    return records.length > 0;
  }

  async function readAll(at: number): Promise<void> {
    const [info, changes, order, read] = await Promise.all([
      client.call("app.info"),
      client.call("world.changes", {}),
      client.call("world.hierarchy"),
      client.call("log.read", {}),
    ]);
    if (at !== era) return;
    const replaced = instance !== undefined && info.instance !== instance;
    instance = info.instance;
    cursor = changes.cursor;
    hierarchy = order.order;
    structure++;
    touched = [];
    wholeAt = structure;
    log = [];
    append(read.records, read.cursor);
    if (replaced) onReplaced();
    onChange([], undefined);
  }

  async function follow(since: string, at: number): Promise<void> {
    const [info, changes, read] = await Promise.all([
      client.call("app.info"),
      client.call("world.changes", { since }).catch(() => undefined),
      client.call("log.read", { since: logStart + log.length }),
    ]);
    if (at !== era) return;
    // A cursor of the App that held the appId before means nothing to this one.
    if (info.instance !== instance || !changes) return readAll(at);
    cursor = changes.cursor;
    const gone = new Set<string>();
    for (const { kind, sceneId, entity } of changes.structural) {
      // One without a Scene Id is selected by its number.
      const id = sceneId ?? `#${entity}`;
      if (kind === "despawn") gone.add(id);
      else if (kind === "spawn") gone.delete(id);
    }
    // A rename or a move to another parent changes no Archetype, but the Hierarchy all the same.
    const moved = changes.changed.some(({ components }) =>
      components.some((c) => c === "icicle.SceneId" || c === "icicle.ChildOf"),
    );
    if (changes.structural.length > 0 || moved) {
      const { order } = await client.call("world.hierarchy");
      if (at !== era) return;
      hierarchy = order;
      structure++;
      const renamed = changes.changed.filter(({ components }) =>
        components.some((c) => c === "icicle.SceneId" || c === "icicle.ChildOf"),
      );
      touched.push({
        structure,
        entities: [...changes.structural, ...renamed].map((c) => c.entity),
      });
      if (touched.length > TOUCHED) touched.shift();
    }
    const logged = append(read.records, read.cursor);
    const components = new Set(
      [...changes.structural, ...changes.changed].flatMap((c) => c.components),
    );
    if (changes.structural.length > 0 || changes.changed.length > 0 || logged)
      onChange([...gone], components);
  }

  return {
    get instance() {
      return instance;
    },
    get hierarchy() {
      return hierarchy;
    },
    get structure() {
      return structure;
    },
    touchedSince(since) {
      if (since < wholeAt || since > structure) return undefined;
      if (since < structure && (touched[0]?.structure ?? Infinity) > since + 1) return undefined;
      return new Set(touched.filter((t) => t.structure > since).flatMap((t) => t.entities));
    },
    get log() {
      return log;
    },
    get logStart() {
      return logStart;
    },
    pull() {
      if (pulling) return pulling;
      const pull = (cursor === undefined ? readAll(era) : follow(cursor, era)).finally(() => {
        if (pulling === pull) pulling = undefined;
      });
      pulling = pull;
      return pull;
    },
    forget() {
      era++;
      pulling = undefined;
      instance = undefined;
      cursor = undefined;
      hierarchy = [];
      structure++;
      touched = [];
      wholeAt = structure;
      log = [];
      logStart = 0;
    },
  };
}

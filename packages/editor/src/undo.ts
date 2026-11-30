import type { Applied, Optional, WorldOp } from "@icicle-engine/core";
import type { SelectionStore } from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import type { Selection } from "./selection/selection.ts";

/** What an Undo Group is called in menus and receipts, such as `Change Position`. */
export type UndoLabel = (msg: Messages) => string;

/**
 * A write outside the World, such as of an Asset file, with what takes it back and forth. Each
 * throws, as an `icicle.conflict` IcicleError when another client changed it since, unless `force`.
 */
export interface UndoAction {
  undo(force: boolean): Promise<void>;
  redo(force: boolean): Promise<void>;
}

/** A write for a group to keep: one to the World, or one outside it, which undo runs first. */
export type UndoWrite = Pick<Applied, "inverse"> | UndoAction;

/** What takes the writes of one Undo Group. */
export interface UndoRecorder {
  record(write: UndoWrite): void;
}

/**
 * One Undo Group taking writes, such as a gesture's or an Editor Command's: what else is written
 * meanwhile is not part of it. Once it is closed, cancelled or cleared, nothing here changes
 * anything.
 */
export interface UndoGesture extends UndoRecorder {
  /**
   * Closes the group, once `last` settles, the write it ends with: with writes it goes on the stack
   * and clears the redos. From now on only its own `cancel` takes it back.
   */
  end(last?: Promise<unknown>): void;
  /**
   * Stops the gesture and then writes back the values it started from; the Selection comes back at
   * once. A group that cannot be written back goes on the stack instead.
   */
  cancel(): Promise<void>;
}

export interface UndoBegin {
  /** A group that closes with the key of the one on top, the last to close, becomes part of it. */
  readonly join?: Optional<string>;
  /**
   * What makes this a gesture, which the stack's `cancel` takes back: lets go of what it drags at
   * once, and resolves when no write of it is under way.
   */
  readonly stop?: Optional<() => void | Promise<void>>;
}

/**
 * The Editor's Undo Groups of writes to the edited App. A group holds the `world.apply` ops that
 * undo it, each expecting the values the group left, so an undo of something another client
 * changed since fails with `icicle.conflict` unless forced. Undos, redos and cancels run one after
 * another.
 */
export interface UndoStack {
  readonly canUndo: boolean;
  readonly canRedo: boolean;
  readonly undoLabel: Optional<UndoLabel>;
  readonly redoLabel: Optional<UndoLabel>;
  /** How many groups there are to undo. */
  readonly depth: number;
  /**
   * Which state the groups leave the World in: undo and redo come back to a position, a new group
   * never does, and a group of only actions leaves it where it was. A Scene saved at a position is
   * unchanged while the stack is there.
   */
  readonly position: number;
  /** Drops every group, such as when another Scene loads; gestures under way stop, unrestored. */
  clear(): void;
  /** Cancels the gestures under way, but no command; resolves once every cancel and undo is done. */
  cancel(): Promise<void>;
  /** Opens a group, such as when a drag starts. */
  begin(label: UndoLabel, options?: UndoBegin): UndoGesture;
  /** Opens a group for `run`, which closes once it settles. */
  group<T>(
    label: UndoLabel,
    run: (group: UndoGesture) => T | Promise<T>,
    join?: string,
  ): Promise<T>;
  /**
   * Undoes the last group and answers its label, or nothing when there is none. Throws, leaving
   * the stack as it was, when the write fails; `force` drops the expected values.
   */
  undo(force?: boolean): Promise<Optional<UndoLabel>>;
  /** Redoes the last undone group, as `undo` does. */
  redo(force?: boolean): Promise<Optional<UndoLabel>>;
}

/** What a group wrote. */
interface Writes {
  /** The batch that takes the World back, the newest write's inverse first. */
  ops: readonly WorldOp[];
  /** How many of `ops`, from the start, undo the newest write. */
  newest: number;
  /** Oldest first. */
  actions: readonly UndoAction[];
}

interface UndoGroup extends Readonly<Writes> {
  /** The stack's position once the group is done. */
  readonly id: number;
  readonly label: UndoLabel;
  readonly before: Selection;
  readonly after: Selection;
}

/** A group still taking writes. */
interface OpenGroup extends Writes {
  readonly label: UndoLabel;
  readonly join: Optional<string>;
  readonly before: Selection;
}

const DEPTH = 256;

/**
 * Join keys for groups of steps: steps with the same key get the same one while each follows the
 * last, with no other between, within `gap` milliseconds of the clock `now`.
 */
export function createKeyBursts(now: () => number, gap: () => number): (key: string) => string {
  let burst = { key: "", at: Number.NEGATIVE_INFINITY, id: 0 };
  return (key) => {
    const at = now();
    const joins = burst.key === key && at - burst.at < gap();
    burst = { key, at, id: joins ? burst.id : burst.id + 1 };
    return `${key}#${burst.id}`;
  };
}

/** `ops` with every `~k` that names the Entity `ops[k]` spawned moved to `~(k + by)`. */
function shifted(ops: readonly WorldOp[], by: number): WorldOp[] {
  if (by === 0) return [...ops];
  // shortcut: any string that reads `~<n>` moves, so a text field holding exactly `~3` would too.
  const walk = (v: unknown): unknown =>
    typeof v === "string"
      ? v.replace(/^~(\d+)$/, (_, k: string) => `~${Number(k) + by}`)
      : Array.isArray(v)
        ? v.map(walk)
        : v !== null && typeof v === "object"
          ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, walk(x)]))
          : v;
  return ops.map((op) => walk(op) as WorldOp);
}

type Reset = Extract<WorldOp, { op: "insert" }>;
const keys = (o: object) => Object.keys(o).sort().join();

/** Whether `next` puts back the same Components of the same Entity as `op`, both expecting values. */
function resets(op: Optional<WorldOp>, next: WorldOp): boolean {
  return (
    op?.op === "insert" &&
    next.op === "insert" &&
    op.entity === next.entity &&
    op.expect !== undefined &&
    next.expect !== undefined &&
    keys(op.components) === keys(next.components) &&
    keys(op.expect) === keys(next.expect)
  );
}

/** Adds writes that `inverse` takes back to `group`, as `Writes` holds them. */
function add(group: Writes, inverse: readonly WorldOp[], newest: number): void {
  if (inverse.length === 0) return;
  const last = group.ops.slice(0, group.newest);
  if (
    newest === inverse.length &&
    newest === last.length &&
    inverse.every((op, i) => resets(last[i], op))
  ) {
    // Another frame of the same change: keep the first frame's values, expect the latest.
    group.ops = group.ops.map((op, i) =>
      i < newest ? ({ ...op, expect: (inverse[i] as Reset).expect } as WorldOp) : op,
    );
    return;
  }
  group.ops = [...inverse, ...shifted(group.ops, inverse.length)];
  group.newest = newest;
}

export function createUndoStack(options: {
  apply(ops: readonly WorldOp[]): Promise<Applied>;
  readonly selection: SelectionStore;
  /**
   * The stack the writes outside the World go on instead, such as main's for the Play App's
   * stack: its groups open, close and cancel with this stack's.
   */
  readonly files?: Optional<UndoStack>;
}): UndoStack {
  const { apply, selection, files } = options;
  let undos: UndoGroup[] = [];
  let redos: UndoGroup[] = [];
  /** The gestures not let go of, in the order they began. */
  const gestures = new Set<UndoGesture>();
  let made = 0;
  /** The join key of the group on top, until an undo or redo. */
  let joinable: Optional<string>;
  /** Counts the clears, so what began before one leaves the stack alone. */
  let era = 0;
  let queue: Promise<unknown> = Promise.resolve();
  /** An undo or redo is under way, which a group that closes meanwhile waits out. */
  let stepping = false;

  /** Runs `run` after everything queued before it. */
  const serial = <T>(run: () => Promise<T>): Promise<T> => {
    const done = queue.then(run);
    queue = done.catch(() => {});
    return done;
  };
  // Setting an unchanged Selection would turn the Inspector away from an Asset it shows.
  const select = (next: Selection) => {
    if (JSON.stringify(next) !== JSON.stringify(selection.current)) selection.set(next);
  };

  /** Puts a closed group on the stack, in the one on top when it joins that. */
  const push = (group: OpenGroup) => {
    const { ops, newest, actions, join } = group;
    if (ops.length === 0 && actions.length === 0) return;
    const top = undos.at(-1);
    const into = join !== undefined && join === joinable ? top : undefined;
    const writes: Writes = { ops: [], newest: 0, actions: [], ...into };
    add(writes, ops, newest);
    const done: UndoGroup = {
      label: into?.label ?? group.label,
      before: into?.before ?? group.before,
      after: selection.current,
      ops: writes.ops,
      newest: writes.newest,
      actions: [...writes.actions, ...actions],
      // Actions alone leave the World at the position it was at.
      id: ops.length > 0 ? ++made : (top?.id ?? 0),
    };
    undos = [...(into ? undos.slice(0, -1) : undos), done].slice(-DEPTH);
    redos = [];
    joinable = join;
  };

  const step = (redo: boolean, force: boolean) =>
    serial(async () => {
      const [from, to] = redo ? [redos, undos] : [undos, redos];
      const group = from.at(-1);
      if (!group) return undefined;
      const at = era;
      const ops = force
        ? group.ops.map((op) => {
            const { expect: _, ...rest } = op as WorldOp & { expect?: unknown };
            return rest as WorldOp;
          })
        : group.ops;
      joinable = undefined;
      stepping = true;
      try {
        if (!redo) for (const a of group.actions.toReversed()) await a.undo(force);
        const { inverse } = ops.length > 0 ? await apply(ops) : { inverse: [] };
        if (redo) for (const a of group.actions) await a.redo(force);
        if (at !== era) return group.label;
        from.pop();
        to.push({ ...group, ops: inverse });
      } finally {
        if (at === era) stepping = false;
      }
      select(redo ? group.after : group.before);
      return group.label;
    });

  const stack: UndoStack = {
    get canUndo() {
      return undos.length > 0;
    },
    get canRedo() {
      return redos.length > 0;
    },
    get undoLabel() {
      return undos.at(-1)?.label;
    },
    get redoLabel() {
      return redos.at(-1)?.label;
    },
    get depth() {
      return undos.length;
    },
    get position() {
      return undos.at(-1)?.id ?? 0;
    },
    clear() {
      era++;
      undos = [];
      redos = [];
      joinable = undefined;
      // What is under way may wait on an App that is gone.
      queue = Promise.resolve();
      stepping = false;
      for (const gesture of [...gestures]) void gesture.cancel();
    },
    async cancel() {
      for (const gesture of [...gestures].reverse()) void gesture.cancel();
      await queue;
    },
    begin(label, { join, stop } = {}) {
      const began = era;
      let state: "open" | "ending" | "cancelled" | "closed" = "open";
      let stopped: Optional<Promise<void>>;
      const stopOnce =
        stop &&
        (() => {
          stopped ??= (async () => stop())();
          return stopped;
        });
      const file = files?.begin(label, { join, stop: stopOnce });
      const group: OpenGroup = {
        label,
        join,
        before: selection.current,
        ops: [],
        newest: 0,
        actions: [],
      };
      const close = () => {
        if (state !== "ending") return;
        state = "closed";
        if (began !== era) return;
        if (stepping) void serial(async () => void (began === era && push(group)));
        else push(group);
      };
      const handle: UndoGesture = {
        record(write) {
          if (!("inverse" in write) && file) file.record(write);
          else if (state === "closed" || began !== era) return;
          else if ("inverse" in write) add(group, write.inverse, write.inverse.length);
          else group.actions = [...group.actions, write];
        },
        end(last) {
          file?.end(last);
          gestures.delete(handle);
          if (state !== "open") return;
          state = "ending";
          if (last) void last.then(close, close);
          else close();
        },
        async cancel() {
          gestures.delete(handle);
          if (state === "cancelled" || state === "closed") return;
          state = "cancelled";
          const idle = Promise.allSettled([stopOnce?.(), file?.cancel()]);
          if (began !== era) return;
          select(group.before);
          await serial(async () => {
            await idle;
            state = "closed";
            if (began !== era) return;
            try {
              for (let a = group.actions.at(-1); a; a = group.actions.at(-1)) {
                await a.undo(true);
                group.actions = group.actions.slice(0, -1);
              }
              if (group.ops.length > 0) await apply(group.ops);
            } catch {
              // What it wrote is still there, so the Scene counts as changed and an undo can take it back.
              if (began === era) push(group);
            }
          });
        },
      };
      if (stop) gestures.add(handle);
      return handle;
    },
    async group(label, run, join) {
      const group = stack.begin(label, { join });
      try {
        return await run(group);
      } finally {
        group.end();
      }
    },
    undo: (force = false) => step(false, force),
    redo: (force = false) => step(true, force),
  };
  return stack;
}

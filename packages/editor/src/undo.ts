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

/**
 * A gesture's hold on the Undo Group it began in, whatever the Editor shows since. Once that group
 * is closed, cancelled or cleared, nothing here changes anything.
 */
export interface UndoGesture {
  record(write: UndoWrite): void;
  /** Lets go of the group; with writes it goes on the stack and clears the redos once all let go. */
  end(): void;
  /**
   * Stops the gestures of the group and then writes back the values it started from; the Selection
   * comes back at once. A group that cannot be written back goes on the stack instead.
   */
  cancel(): Promise<void>;
}

export interface UndoBegin {
  /** With the key the last group closed with, while it is still on top, reopens that group. */
  readonly join?: Optional<string>;
  /**
   * What makes this a gesture, which a `cancel` takes back: lets go of what it drags at once, and
   * resolves when no write of it is under way.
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
  /** Opens a group, such as when a drag starts; inside an open group it joins that one. */
  begin(label: UndoLabel, options?: UndoBegin): UndoGesture;
  /** Runs `run` inside a group, joining the last one as `begin` does. */
  group<T>(
    label: UndoLabel,
    run: (group: UndoGesture) => T | Promise<T>,
    join?: string,
  ): Promise<T>;
  /** Adds a write to the open group; a write outside any group is not undoable. */
  record(write: UndoWrite): void;
  /**
   * Undoes the last group and answers its label, or nothing when there is none. Throws, leaving
   * the stack as it was, when the write fails; `force` drops the expected values.
   */
  undo(force?: boolean): Promise<Optional<UndoLabel>>;
  /** Redoes the last undone group, as `undo` does. */
  redo(force?: boolean): Promise<Optional<UndoLabel>>;
}

interface UndoGroup {
  /** The stack's position once the group is done. */
  readonly id: number;
  readonly label: UndoLabel;
  /** The batch that takes the World back, the newest write's inverse first. */
  readonly ops: readonly WorldOp[];
  /** How many of `ops`, from the start, undo the newest write. */
  readonly newest: number;
  /** Oldest first. */
  readonly actions: readonly UndoAction[];
  readonly before: Selection;
  readonly after: Selection;
}

/** A group still taking writes. */
interface OpenGroup {
  readonly label: UndoLabel;
  readonly join: Optional<string>;
  readonly before: Selection;
  ops: WorldOp[];
  newest: number;
  actions: UndoAction[];
  /** Who holds it open. */
  readonly holds: Set<Hold>;
  closed: boolean;
}

interface Hold {
  readonly label: UndoLabel;
  readonly stop: Optional<() => Promise<void>>;
  /** Its hold on the group of the stack the writes outside the World go on. */
  readonly file: Optional<UndoGesture>;
  group: OpenGroup;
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

function add(group: OpenGroup, write: UndoWrite): void {
  if (!("inverse" in write)) {
    group.actions.push(write);
    return;
  }
  const { inverse } = write;
  if (inverse.length === 0) return;
  const newest = group.ops.slice(0, group.newest);
  if (newest.length === inverse.length && inverse.every((op, i) => resets(newest[i], op))) {
    // Another frame of the same change: keep the first frame's values, expect the latest.
    group.ops = group.ops.map((op, i) =>
      i < inverse.length ? ({ ...op, expect: (inverse[i] as Reset).expect } as WorldOp) : op,
    );
    return;
  }
  group.ops = [...inverse, ...shifted(group.ops, inverse.length)];
  group.newest = inverse.length;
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
  let open: Optional<OpenGroup>;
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
  const opened = (label: UndoLabel, join?: string): OpenGroup => ({
    label,
    join,
    before: selection.current,
    ops: [],
    newest: 0,
    actions: [],
    holds: new Set(),
    closed: false,
  });
  // Setting an unchanged Selection would turn the Inspector away from an Asset it shows.
  const select = (next: Selection) => {
    if (JSON.stringify(next) !== JSON.stringify(selection.current)) selection.set(next);
  };

  const push = ({ label, ops, actions, newest, before, join }: OpenGroup) => {
    if (ops.length === 0 && actions.length === 0) return;
    // A joined group changed the World again, so it is at a new position; actions alone do not.
    const id = ops.length > 0 ? ++made : (undos.at(-1)?.id ?? 0);
    const group = { id, label, ops, actions, newest, before, after: selection.current };
    undos = [...undos, group].slice(-DEPTH);
    redos = [];
    joinable = join;
  };

  /**
   * Takes the open group away from its gestures and `self`, and stops them; what else holds it
   * goes on in a new group. Answers when the writes under way are done.
   */
  const detach = (group: OpenGroup, self?: Hold): Promise<unknown> => {
    const holds = [...group.holds];
    const stopped = holds.filter((h) => h === self || h.stop);
    const rest = holds.filter((h) => !stopped.includes(h));
    group.holds.clear();
    open = rest[0] && opened(rest[0].label);
    for (const hold of rest) {
      hold.group = open as OpenGroup;
      hold.group.holds.add(hold);
    }
    return Promise.allSettled(stopped.flatMap((h) => [h.stop?.(), h.file?.cancel()]));
  };

  const cancel = (group: OpenGroup, self?: Hold): Promise<void> => {
    select(group.before);
    const idle = detach(group, self);
    const at = era;
    return serial(async () => {
      await idle;
      group.closed = true;
      if (at !== era) return;
      try {
        for (let a = group.actions.at(-1); a; a = group.actions.at(-1)) {
          await a.undo(true);
          group.actions.pop();
        }
        if (group.ops.length > 0) await apply(group.ops);
      } catch {
        // What it wrote is still there, so the Scene counts as changed and an undo can take it back.
        if (at === era) push(group);
      }
    });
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
      if (!open) return;
      open.closed = true;
      void detach(open);
    },
    async cancel() {
      if (open && [...open.holds].some((h) => h.stop)) void cancel(open);
      await queue;
    },
    begin(label, { join, stop } = {}) {
      let stopped: Optional<Promise<void>>;
      const stopOnce =
        stop &&
        (() => {
          stopped ??= (async () => stop())();
          return stopped;
        });
      const file = files?.begin(label, { join, stop: stopOnce });
      const top = undos.at(-1);
      if (!open && join !== undefined && join === joinable && top) {
        undos = undos.slice(0, -1);
        open = { ...opened(top.label, join), ...top, ops: [...top.ops], actions: [...top.actions] };
      }
      open ??= opened(label, join);
      const hold: Hold = { label, stop: stopOnce, file, group: open };
      open.holds.add(hold);
      return {
        record(write) {
          if (!("inverse" in write) && file) file.record(write);
          else if (!hold.group.closed) add(hold.group, write);
        },
        end() {
          file?.end();
          const { group } = hold;
          if (!group.holds.delete(hold) || group.holds.size > 0) return;
          group.closed = true;
          open = undefined;
          const at = era;
          if (stepping) void serial(async () => void (at === era && push(group)));
          else push(group);
        },
        async cancel() {
          if (hold.group.holds.has(hold)) await cancel(hold.group, hold);
        },
      };
    },
    async group(label, run, join) {
      const group = stack.begin(label, { join });
      try {
        return await run(group);
      } finally {
        group.end();
      }
    },
    record(write) {
      if (!("inverse" in write) && files) files.record(write);
      else if (open) add(open, write);
    },
    undo: (force = false) => step(false, force),
    redo: (force = false) => step(true, force),
  };
  return stack;
}

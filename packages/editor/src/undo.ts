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

/**
 * The Editor's Undo Groups of writes to the edited App. A group holds the `world.apply` ops that
 * undo it, each expecting the values the group left, so an undo of something another client
 * changed since fails with `icicle.conflict` unless forced.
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
  /** Drops every group, such as when another Scene loads. */
  clear(): void;
  /**
   * Opens a group, such as when a drag starts; inside an open group it joins that one. With the
   * `join` key the last group closed with, while it is still on top, it reopens that group.
   */
  begin(label: UndoLabel, join?: string): void;
  /** Closes what `begin` opened; a group with writes goes on the stack and clears the redos. */
  end(): void;
  /** Closes the open group without keeping it, writing back the values it started from. */
  cancel(): Promise<void>;
  /** Runs `run` inside a group, joining the last one as `begin` does. */
  group<T>(label: UndoLabel, run: () => T | Promise<T>, join?: string): Promise<T>;
  /** Adds a write to the open group; a write outside any group is not undoable. */
  record(applied: Pick<Applied, "inverse">): void;
  /** Adds a write outside the World to the open group; undo runs it before the World's inverse. */
  recordAction(action: UndoAction): void;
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

const DEPTH = 256;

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
  let open: Optional<{
    label: UndoLabel;
    ops: WorldOp[];
    actions: UndoAction[];
    /** How many of `ops`, from the start, undo the newest write. */
    newest: number;
    before: Selection;
    join: Optional<string>;
  }>;
  let nesting = 0;
  let made = 0;
  /** The join key of the group on top, until an undo or redo. */
  let joinable: Optional<string>;

  const step = async (
    from: UndoGroup[],
    to: UndoGroup[],
    force: boolean,
    restore: "before" | "after",
  ) => {
    const group = from.at(-1);
    if (!group) return undefined;
    const ops = force
      ? group.ops.map((op) => {
          const { expect: _, ...rest } = op as WorldOp & { expect?: unknown };
          return rest as WorldOp;
        })
      : group.ops;
    const undoing = restore === "before";
    if (undoing) for (const a of group.actions.toReversed()) await a.undo(force);
    const { inverse } = ops.length > 0 ? await apply(ops) : { inverse: [] };
    if (!undoing) for (const a of group.actions) await a.redo(force);
    joinable = undefined;
    from.pop();
    to.push({ ...group, ops: inverse });
    // Setting an unchanged Selection would turn the Inspector away from an Asset it shows.
    const next = group[restore];
    if (JSON.stringify(next) !== JSON.stringify(selection.current)) selection.set(next);
    return group.label;
  };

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
      undos = [];
      redos = [];
      joinable = undefined;
    },
    begin(label, join) {
      files?.begin(label, join);
      if (nesting++ > 0) return;
      const top = undos.at(-1);
      if (join !== undefined && join === joinable && top) {
        undos = undos.slice(0, -1);
        open = { ...top, ops: [...top.ops], actions: [...top.actions], join };
      } else open = { label, ops: [], actions: [], newest: 0, before: selection.current, join };
    },
    end() {
      files?.end();
      if (nesting === 0 || --nesting > 0 || !open) return;
      const { label, ops, actions, newest, before, join } = open;
      open = undefined;
      if (ops.length === 0 && actions.length === 0) return;
      // A joined group changed the World again, so it is at a new position; actions alone do not.
      const id = ops.length > 0 ? ++made : (undos.at(-1)?.id ?? 0);
      const group = { id, label, ops, actions, newest, before, after: selection.current };
      undos = [...undos, group].slice(-DEPTH);
      redos = [];
      joinable = join;
    },
    async cancel() {
      await files?.cancel();
      const { ops = [], actions = [] } = open ?? {};
      open = undefined;
      nesting = 0;
      for (const a of actions.toReversed()) await a.undo(true);
      if (ops.length > 0) await apply(ops);
    },
    async group(label, run, join) {
      stack.begin(label, join);
      try {
        return await run();
      } finally {
        stack.end();
      }
    },
    record({ inverse }) {
      if (!open || inverse.length === 0) return;
      const newest = open.ops.slice(0, open.newest);
      if (newest.length === inverse.length && inverse.every((op, i) => resets(newest[i], op))) {
        // Another frame of the same change: keep the first frame's values, expect the latest.
        open.ops = open.ops.map((op, i) =>
          i < inverse.length ? ({ ...op, expect: (inverse[i] as Reset).expect } as WorldOp) : op,
        );
        return;
      }
      open.ops = [...inverse, ...shifted(open.ops, inverse.length)];
      open.newest = inverse.length;
    },
    recordAction(action) {
      if (files) files.recordAction(action);
      else open?.actions.push(action);
    },
    undo: (force = false) => step(undos, redos, force, "before"),
    redo: (force = false) => step(redos, undos, force, "after"),
  };
  return stack;
}

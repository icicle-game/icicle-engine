import {
  type Applied,
  IcicleError,
  type InspectionClient,
  type JsonValue,
  type Optional,
  type WorldOp,
} from "@icicle-engine/core/protocol-client";
import { type State, state } from "./state.ts";

/** The Editor's own writes and how to take them back; other clients' writes are not on it. */
export interface UndoStack {
  readonly undoable: () => boolean;
  readonly redoable: () => boolean;
  /** Why the last undo or redo is waiting for `resolve`: another client changed what it expects. */
  readonly conflict: () => Optional<UndoConflict>;
  /**
   * Writes `ops` in one `world.apply` as a new Undo Group; writes of the same `gesture` as the
   * last one join its Undo Group instead.
   */
  apply(ops: readonly WorldOp[], gesture?: object): Promise<Applied>;
  /** Takes a write another method made, by the inverse it returned, as a new Undo Group. */
  record(inverse: readonly WorldOp[]): void;
  undo(): Promise<void>;
  redo(): Promise<void>;
  /**
   * Settles the conflict: `force` applies the step over the other client's change; `discard`
   * drops the step, and for an undo, goes on to undo the next one.
   */
  resolve(choice: "force" | "discard"): Promise<void>;
  /** Forgets every step, as when the World is replaced by another Scene. */
  clear(): void;
}

/** The Component another client changed, or the engine's error where the op is not known. */
export type UndoConflict = { entity: string; component: string } | { error: string };

/** An Undo Group: the ops that take it back, or for one undone, the ops that redo it. */
interface Group {
  readonly ops: readonly WorldOp[];
  readonly gesture?: Optional<object>;
}
type Stack = State<readonly Group[]>;

export function undoStack(client: InspectionClient): UndoStack {
  const done: Stack = state<readonly Group[]>([]);
  const undone: Stack = state<readonly Group[]>([]);
  const conflict = state<Optional<UndoConflict>>(undefined);
  /** The step that met the conflict. */
  let blocked: Optional<{ from: Stack; to: Stack }>;

  /** Applies the top Group of `from` and moves it to `to` as the ops that reverse that. */
  async function move(from: Stack, to: Stack, force = false): Promise<void> {
    const group = from.get().at(-1);
    if (!group || conflict.get()) return;
    const ops = force
      ? group.ops.map(({ expect: _, ...op }: WorldOp & { expect?: unknown }) => op as WorldOp)
      : group.ops;
    try {
      const { inverse } = await client.call("world.apply", { ops });
      from.set(from.get().slice(0, -1));
      to.set([...to.get(), { ops: inverse }]);
    } catch (e) {
      if (!(e instanceof IcicleError && e.kind === "icicle.conflict")) throw e;
      blocked = { from, to };
      conflict.set(conflictOf(ops, e));
    }
  }

  return {
    undoable: () => done.get().length > 0,
    redoable: () => undone.get().length > 0,
    conflict: conflict.get,
    async apply(ops, gesture) {
      const applied = await client.call("world.apply", { ops });
      const last = done.get().at(-1);
      const joins = gesture !== undefined && last?.gesture === gesture;
      const group = { ops: joins ? merge(last.ops, applied.inverse) : applied.inverse, gesture };
      if (group.ops.length > 0) done.set([...done.get().slice(0, joins ? -1 : undefined), group]);
      undone.set([]);
      return applied;
    },
    record(inverse) {
      if (inverse.length > 0) done.set([...done.get(), { ops: inverse }]);
      undone.set([]);
    },
    undo: () => move(done, undone),
    redo: () => move(undone, done),
    async resolve(choice) {
      if (!blocked) return;
      const { from, to } = blocked;
      blocked = undefined;
      conflict.set(undefined);
      if (choice === "force") return move(from, to, true);
      from.set(from.get().slice(0, -1));
      if (from === done) await move(done, undone);
    },
    clear() {
      done.set([]);
      undone.set([]);
      blocked = undefined;
      conflict.set(undefined);
    },
  };
}

/** The Entity and Component of the `ops[i].expect.<Component>` the error points at. */
function conflictOf(ops: readonly WorldOp[], e: IcicleError): UndoConflict {
  const [, i, component] = /^ops\[(\d+)\]\.expect\.(.+)$/.exec(e.path ?? "") ?? [];
  const op = ops[Number(i)];
  if (!op || !("entity" in op) || component === undefined) return { error: e.message };
  return { entity: String(op.entity), component };
}

/**
 * The inverse of a gesture so far, `first`, followed by the inverse of its next write: the first
 * still restores what was there before the gesture, now expecting what the next write left.
 */
function merge(first: readonly WorldOp[], next: readonly WorldOp[]): readonly WorldOp[] {
  const key = (entity: unknown, component: string) => `${entity}\0${component}`;
  const left = new Map<string, JsonValue>();
  for (const op of next) {
    if ("entity" in op && op.expect) {
      for (const [c, v] of Object.entries(op.expect)) left.set(key(op.entity, c), v);
    }
  }
  return first.map((op) =>
    "entity" in op && op.expect
      ? {
          ...op,
          expect: Object.fromEntries(
            Object.entries(op.expect).map(([c, v]) => [c, left.get(key(op.entity, c)) ?? v]),
          ),
        }
      : op,
  );
}

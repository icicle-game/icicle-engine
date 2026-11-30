import type { Optional } from "@icicle-engine/core";
import {
  createKeyBursts,
  type UndoGesture,
  type UndoLabel,
  type UndoRecorder,
  type UndoStack,
} from "../undo.ts";
import type { FieldEdit } from "./fields.ts";

/** What a field edits: `T` is its value, `S` what a gesture starts from, `N` what it writes. */
export interface FieldTarget<T, S, N> {
  /** Unique among the Panel's fields. */
  readonly key: string;
  readonly label: UndoLabel;
  readonly undo: UndoStack;
  start(): S;
  /** What to write once `apply` maps the values the gesture began with. */
  next(from: S, apply: (value: T) => T): N;
  /** Shows a frame of a drag, recording in `group` what it writes. */
  preview(next: N, group: UndoRecorder): void;
  /** Writes the result once the previews under way are done, recording it in `group`. */
  write(next: N, group: UndoRecorder): Promise<void>;
  /** Drops a cancelled drag's previews; resolves once none is under way. */
  revert(): void | Promise<void>;
}

/**
 * What the edits of a Panel's fields do: a whole edit or a drag is one Undo Group, steps of one
 * field within a key burst join one. A drag stays on the target it began on.
 */
export function createFieldGestures(options: {
  /** Milliseconds of the UI frame clock. */
  readonly now: () => number;
  /** Milliseconds between two steps of one group at most. */
  readonly keyBurst: () => number;
}) {
  let drag: Optional<{
    readonly target: FieldTarget<unknown, unknown, unknown>;
    readonly from: unknown;
    readonly group: UndoGesture;
  }>;
  const joinOf = createKeyBursts(options.now, options.keyBurst);
  const begin = (target: FieldTarget<unknown, unknown, unknown>) => {
    void drag?.group.cancel();
    const from = target.start();
    const group = target.undo.begin(target.label, {
      stop() {
        if (drag?.group === group) drag = undefined;
        return target.revert();
      },
    });
    drag = { target, from, group };
    return drag;
  };

  return {
    /** Whether a field is being dragged. */
    get active(): boolean {
      return drag !== undefined;
    },
    /** Cancels the drag under way, such as when what it edits goes. */
    cancel: (): Optional<Promise<void>> => drag?.group.cancel(),
    /**
     * Takes an edit of `given`; resolves once what it wrote is in its group, or in `into` for a
     * whole edit that is part of a command's run.
     */
    async edit<T, S, N>(
      given: FieldTarget<T, S, N>,
      { phase, apply: map }: FieldEdit<T>,
      into?: UndoRecorder,
    ): Promise<void> {
      const target = given as FieldTarget<unknown, unknown, unknown>;
      const apply = map as (value: unknown) => unknown;
      const held = drag?.target.key === target.key ? drag : undefined;
      if (phase === "cancel") return held?.group.cancel();
      if (phase === "set" || phase === "step") {
        const write = (group: UndoRecorder) =>
          target.write(target.next(target.start(), apply), group);
        if (into) return write(into);
        return target.undo.group(
          target.label,
          write,
          phase === "step" ? joinOf(target.key) : undefined,
        );
      }
      const { target: on, from, group } = held ?? begin(target);
      if (phase === "drag") return on.preview(on.next(from, apply), group);
      drag = undefined;
      const next = on.next(from, apply);
      const written = on.write(next, group);
      group.end(written);
      return written;
    },
  };
}

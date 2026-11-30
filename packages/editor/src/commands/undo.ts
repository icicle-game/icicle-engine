import { IcicleError, type Optional } from "@icicle-engine/core";
import type { Messages } from "../i18n/en-US/index.ts";
import type { UndoStack } from "../undo.ts";
import { type CommandContext, CommandError, type CommandRegistry } from "./registry.ts";

export interface UndoCommandOptions {
  readonly undo: UndoStack;
  readonly playing: () => boolean;
  /** Hears each undo and redo: a group of file writes changes no World, so no Change Feed tells. */
  readonly done: () => void;
}

/** The `edit.*` commands that undo and redo, and that force one another client's write stopped. */
export function registerUndoCommands(
  registry: CommandRegistry,
  { undo, playing, done }: UndoCommandOptions,
): void {
  /** Undoes or redoes the last group, telling of a conflict with a Toast that offers to force it. */
  const run =
    (redo: boolean, force: boolean) =>
    async (ctx: CommandContext): Promise<undefined> => {
      try {
        const label = await (redo ? undo.redo(force) : undo.undo(force));
        done();
        if (label)
          ctx.status((m) => (redo ? m.commands.redid : m.commands.undid)({ label: label(m) }));
      } catch (e) {
        const label = redo ? undo.redoLabel : undo.undoLabel;
        if (!(e instanceof IcicleError) || e.kind !== "icicle.conflict" || !label) throw e;
        throw new CommandError(e.message, {
          kind: "error",
          text: (m) =>
            (redo ? m.commands.redoConflict : m.commands.undoConflict)({ label: label(m) }),
          detail: e.message,
          actions: [redo ? "edit.force-redo" : "edit.force-undo", "edit.cancel-force"],
        });
      }
    };
  // Play App writes are not on the stack, and main's would change a World not shown while playing.
  const enabled = (redo: boolean) => (): Optional<(m: Messages) => string> =>
    playing()
      ? (m) => m.commands.availableWhileNotPlaying
      : redo
        ? undo.canRedo
          ? undefined
          : (m) => m.commands.nothingToRedo
        : undo.canUndo
          ? undefined
          : (m) => m.commands.nothingToUndo;
  registry.register({
    id: "edit.undo",
    title: (m) => {
      const label = undo.undoLabel;
      return label ? m.commands.undoGroup({ label: label(m) }) : m.commands.editUndo;
    },
    icon: "undo",
    enabled: enabled(false),
    run: run(false, false),
  });
  registry.register({
    id: "edit.redo",
    title: (m) => {
      const label = undo.redoLabel;
      return label ? m.commands.redoGroup({ label: label(m) }) : m.commands.editRedo;
    },
    icon: "redo",
    enabled: enabled(true),
    run: run(true, false),
  });
  registry.register({
    id: "edit.force-undo",
    title: (m) => m.commands.editForceUndo,
    palette: false,
    enabled: enabled(false),
    run: run(false, true),
  });
  registry.register({
    id: "edit.force-redo",
    title: (m) => m.commands.editForceRedo,
    palette: false,
    enabled: enabled(true),
    run: run(true, true),
  });
  registry.register({
    id: "edit.cancel-force",
    title: (m) => m.commands.editCancelForce,
    palette: false,
    // A Toast's button closes it; there is nothing else to do.
    run: () => undefined,
  });
}

import type { Optional } from "@icicle-engine/core";

export interface EditorCommand {
  readonly label: string;
  /** Optional coalescing key so continuous drags merge into a single undo entry. */
  readonly mergeKey?: Optional<string>;
  execute(): void;
  undo(): void;
}

/**
 * Bounded editor undo/redo command stack supporting drag-transaction coalescing.
 */
export class EditorUndoStack {
  readonly #limit: number;
  readonly #undo: EditorCommand[] = [];
  readonly #redo: EditorCommand[] = [];

  constructor(limit = 128) {
    this.#limit = Math.max(1, limit);
  }

  get canUndo(): boolean {
    return this.#undo.length > 0;
  }

  get canRedo(): boolean {
    return this.#redo.length > 0;
  }

  get undoCount(): number {
    return this.#undo.length;
  }

  get redoCount(): number {
    return this.#redo.length;
  }

  get lastLabel(): Optional<string> {
    return this.#undo[this.#undo.length - 1]?.label;
  }

  /** Executes `command` and pushes it onto the undo stack, clearing redo history. */
  push(command: EditorCommand): void {
    command.execute();
    this.#redo.length = 0;
    const prev = this.#undo[this.#undo.length - 1];
    if (command.mergeKey && prev?.mergeKey === command.mergeKey) {
      // Preserve the original undo() from the start of the drag, update execute() to the latest state.
      const originalUndo = prev.undo.bind(prev);
      this.#undo[this.#undo.length - 1] = {
        label: command.label,
        mergeKey: command.mergeKey,
        execute: () => command.execute(),
        undo: originalUndo,
      };
      return;
    }
    this.#undo.push(command);
    if (this.#undo.length > this.#limit) {
      this.#undo.shift();
    }
  }

  undo(): boolean {
    const cmd = this.#undo.pop();
    if (!cmd) return false;
    cmd.undo();
    this.#redo.push(cmd);
    return true;
  }

  redo(): boolean {
    const cmd = this.#redo.pop();
    if (!cmd) return false;
    cmd.execute();
    this.#undo.push(cmd);
    return true;
  }

  clear(): void {
    this.#undo.length = 0;
    this.#redo.length = 0;
  }
}

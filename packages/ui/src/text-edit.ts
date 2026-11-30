import type { Optional } from "@icicle-engine/core";

/** A text field's text and selection; the caret is `focus`, and `anchor` the other end. */
export interface UiTextEdit {
  readonly text: string;
  readonly anchor: number;
  readonly focus: number;
}

const graphemes = new Intl.Segmenter(undefined, { granularity: "grapheme" });
const words = new Intl.Segmenter(undefined, { granularity: "word" });

/** The selected range, start first. */
export function selectionOf(edit: UiTextEdit): readonly [number, number] {
  return [Math.min(edit.anchor, edit.focus), Math.max(edit.anchor, edit.focus)];
}

export function nextGrapheme(text: string, i: number): number {
  const s = graphemes.segment(text).containing(i);
  return s ? s.index + s.segment.length : text.length;
}

export function prevGrapheme(text: string, i: number): number {
  if (i <= 0) return 0;
  return graphemes.segment(text).containing(i - 1)?.index ?? i - 1;
}

/** The end of the word at or after `i`. */
export function nextWord(text: string, i: number): number {
  for (const s of words.segment(text)) {
    const end = s.index + s.segment.length;
    if (s.isWordLike && end > i) return end;
  }
  return text.length;
}

/** The start of the word before `i`. */
export function prevWord(text: string, i: number): number {
  let start = 0;
  for (const s of words.segment(text)) {
    if (s.index >= i) break;
    if (s.isWordLike) start = s.index;
  }
  return start;
}

/** The word, or run of other characters, that `i` is in or ends. */
export function wordAt(text: string, i: number): readonly [number, number] {
  const seg = words.segment(text);
  const inside = seg.containing(Math.min(i, text.length - 1));
  const before = i > 0 ? seg.containing(i - 1) : undefined;
  const s = inside?.isWordLike || !before?.isWordLike ? inside : before;
  return s ? [s.index, s.index + s.segment.length] : [i, i];
}

export function replaceSelection(edit: UiTextEdit, inserted: string): UiTextEdit {
  const [start, end] = selectionOf(edit);
  const caret = start + inserted.length;
  return {
    text: edit.text.slice(0, start) + inserted + edit.text.slice(end),
    anchor: caret,
    focus: caret,
  };
}

/** Deletes the selection or, with none, the grapheme or word before the caret. */
export function deleteBackward(edit: UiTextEdit, byWord: boolean): UiTextEdit {
  if (edit.anchor !== edit.focus) return replaceSelection(edit, "");
  const from = byWord ? prevWord(edit.text, edit.focus) : prevGrapheme(edit.text, edit.focus);
  return replaceSelection({ ...edit, anchor: from }, "");
}

/** Deletes the selection or, with none, the grapheme or word after the caret. */
export function deleteForward(edit: UiTextEdit, byWord: boolean): UiTextEdit {
  if (edit.anchor !== edit.focus) return replaceSelection(edit, "");
  const to = byWord ? nextWord(edit.text, edit.focus) : nextGrapheme(edit.text, edit.focus);
  return replaceSelection({ ...edit, anchor: to }, "");
}

/** How long, in ms, typing keeps joining the last undo step. */
const TYPING_JOIN_MS = 1000;

/** A text field's own undo history; each step is the edit before a change. */
export class TextUndoStack {
  readonly #undo: UiTextEdit[] = [];
  readonly #redo: UiTextEdit[] = [];
  #typedAt = Number.NEGATIVE_INFINITY;

  /** Notes `before` as an undo step for a change about to happen, unless it joins the typing before it. */
  record(before: UiTextEdit, kind: "type" | "delete" | "other", now: number): void {
    const joins = kind === "type" && now - this.#typedAt < TYPING_JOIN_MS;
    this.#typedAt = kind === "type" ? now : Number.NEGATIVE_INFINITY;
    this.#redo.length = 0;
    if (!joins) this.#undo.push(before);
  }

  undo(current: UiTextEdit): Optional<UiTextEdit> {
    const step = this.#undo.pop();
    if (step) this.#redo.push(current);
    this.#typedAt = Number.NEGATIVE_INFINITY;
    return step;
  }

  redo(current: UiTextEdit): Optional<UiTextEdit> {
    const step = this.#redo.pop();
    if (step) this.#undo.push(current);
    return step;
  }
}

import {
  type HostImeState,
  type HostInputEvent,
  InputModifier,
  type Nullable,
  type Optional,
} from "@icicle-engine/core";
import {
  deleteBackward,
  deleteForward,
  nextGrapheme,
  nextWord,
  prevGrapheme,
  prevWord,
  replaceSelection,
  selectionOf,
  TextUndoStack,
  type UiTextEdit,
  wordAt,
} from "./text-edit.ts";
import type { MotionTokens } from "./tokens/scale.ts";
import {
  CARET_ROOM,
  type LaidOutUiNode,
  textFieldLayout,
  textScroll,
  type UiTree,
} from "./ui-tree.ts";

/** What a text session needs from outside the field. */
export interface UiTextSessionHost {
  now(): number;
  copy(text: string): void;
  /** Hands `insert` the clipboard's text, at once or later. */
  paste(insert: (text: string) => void): void;
  /** Places the Host's IME candidate window, or ends its composition with null. */
  setIme(state: Nullable<HostImeState>): void;
}

/** What the focused text field shows besides its text. */
export interface UiTextSessionState {
  /** The caret in the focused text field. */
  readonly caret: number;
  /** Whether the blinking caret is lit this frame. */
  readonly caretVisible: boolean;
  /** The selected range of the focused text field, start first. */
  readonly selection: readonly [number, number];
  readonly imeComposing: boolean;
  readonly imePreedit: string;
  readonly imeCursor: number;
}

/** Text typed into a text box, kept in the tree's state store until the owner catches up. */
interface UiTextDraft {
  /** The node's value when the draft was last in step with it. */
  readonly seen: string;
  readonly text: string;
}

const { Shift: SHIFT, Control: CTRL, Alt: ALT, Meta: META } = InputModifier;

/** A text box's current text: what was typed, until the owner rebuilds it with a new value. */
export function fieldText(tree: UiTree, { id, node }: LaidOutUiNode): string {
  const value = node.textInput?.value ?? "";
  const draft = tree.state.get<UiTextDraft>(id, "text");
  if (!draft || draft.seen === value) return draft?.text ?? value;
  tree.state.delete(id, "text");
  return value;
}

/**
 * One text field from when it takes the focus until `end`: its caret and selection, typing and
 * editing keys, undo, clipboard, IME composition, sideways scroll and IME candidate rectangle, all
 * of which go with the session. While its node is out of the tree nothing reaches the field.
 */
export class UiTextSession {
  readonly id: string;
  readonly #tree: UiTree;
  readonly #host: UiTextSessionHost;
  #anchor: number;
  #caret: number;
  /** The field's text when the session began, which Esc goes back to. */
  readonly #start: string;
  #preedit: Nullable<{ readonly text: string; readonly cursor: number }> = null;
  /** When the caret last moved or the text changed, which its blink counts from. */
  #caretAt: number;
  #caretOn = true;
  /** The Host IME state last sent, as JSON. */
  #sent = "";
  #ended = false;

  /** Selects everything with `selectAll`, unless the field says otherwise. */
  constructor(tree: UiTree, entry: LaidOutUiNode, host: UiTextSessionHost, selectAll: boolean) {
    this.id = entry.id;
    this.#tree = tree;
    this.#host = host;
    this.#caretAt = host.now();
    this.#start = fieldText(tree, entry);
    this.#caret = this.#start.length;
    this.#anchor = (entry.node.textInput?.selectOnFocus ?? selectAll) ? 0 : this.#caret;
    this.#reveal(entry);
  }

  get state(): UiTextSessionState {
    return {
      caret: this.#caret,
      caretVisible: this.#caretOn,
      selection: [Math.min(this.#anchor, this.#caret), Math.max(this.#anchor, this.#caret)],
      imeComposing: this.#preedit !== null,
      imePreedit: this.#preedit?.text ?? "",
      imeCursor: this.#preedit?.cursor ?? 0,
    };
  }

  /** The field's text with the IME preedit in it. */
  get shown(): string {
    const entry = this.#entry;
    if (!entry) return "";
    const { text, focus } = this.#edit(entry);
    return text.slice(0, focus) + (this.#preedit?.text ?? "") + text.slice(focus);
  }

  /** Ends the session, with the Host's composition; the field shows its start again. */
  end(): void {
    this.#ended = true;
    this.#tree.state.delete(this.id, "scrollX");
    this.#host.setIme(null);
  }

  /** Drops the composition, such as when the window lost the system focus. */
  cancelIme(): void {
    this.#preedit = null;
  }

  /** Sends the Host the caret's rectangle; with `ifMoved` only when the Host has another one. */
  placeIme(ifMoved = false): void {
    const entry = this.#entry;
    if (!entry) return;
    const edit = this.#edit(entry);
    const s = this.#tree.scale || 1;
    const field = this.#layout(entry, edit.text);
    const r = field?.layout.caretRect(edit.focus);
    const rect: readonly [number, number, number, number] =
      field && r
        ? [(field.x + r.x) * s, (field.y + r.y) * s, Math.max(1, r.width) * s, r.height * s]
        : [entry.x * s, entry.y * s, entry.width * s, entry.height * s];
    const state: HostImeState = { rect, text: edit.text, selection: [...selectionOf(edit)] };
    const sent = JSON.stringify(state);
    if (ifMoved && sent === this.#sent) return;
    this.#sent = sent;
    this.#host.setIme(state);
  }

  /** Moves the caret's blink on to `now`; whether it goes on blinking. */
  blink(now: number, delay: MotionTokens["delay"]): boolean {
    // The caret blinks from the last edit or move, and rests lit once idle.
    const since = now - this.#caretAt;
    this.#caretOn = since >= delay.caretIdle || Math.floor(since / delay.caretBlink) % 2 === 0;
    return since < delay.caretIdle;
  }

  /** A press at `(x, y)`: places the caret or, with `extend`, the selection's end; twice selects the word, three times everything. */
  press(x: number, y: number, extend: boolean, clickCount: number): void {
    const entry = this.#entry;
    if (!entry) return;
    const edit = this.#edit(entry);
    const at = this.#indexAt(entry, x, y);
    const [anchor, focus]: readonly [number, number] =
      clickCount >= 3
        ? [0, edit.text.length]
        : clickCount === 2
          ? wordAt(edit.text, at)
          : [extend ? edit.anchor : at, at];
    this.#apply(entry, { ...edit, anchor, focus }, undefined);
  }

  /** Types `text` over the selection; whether the field took it. A composition keeps it out. */
  type(text: string): boolean {
    return this.#preedit === null && this.#insert(text, "type");
  }

  ime(e: Extract<HostInputEvent, { readonly kind: "ime" }>): boolean {
    if (!this.#entry) return false;
    if (e.phase === "start" || e.phase === "update") {
      this.#preedit = { text: e.text, cursor: e.cursor ?? e.text.length };
      return true;
    }
    this.#preedit = null;
    return e.phase === "cancel" || this.#insert(e.text, "type");
  }

  /** Submits a one-line field as Enter does. */
  submit(): void {
    const entry = this.#entry;
    const input = entry?.node.textInput;
    if (entry && input && !input.multiline) input.onSubmit?.(this.#edit(entry).text);
  }

  /**
   * An editing key: whether the field took it, or `leave` when the field gives up the focus.
   * Printable keys are taken here and typed by `type`.
   */
  key(e: Extract<HostInputEvent, { readonly kind: "key" }>): boolean | "leave" {
    const entry = this.#entry;
    const input = entry?.node.textInput;
    if (!entry || !input) return false;
    const ctrl = (e.modifiers & CTRL) !== 0;
    const shift = (e.modifiers & SHIFT) !== 0;
    const byWord = ctrl || (e.modifiers & ALT) !== 0;
    const edit = this.#edit(entry);
    const [start, end] = selectionOf(edit);
    const move = (to: number) =>
      this.#apply(entry, { ...edit, anchor: shift ? edit.anchor : to, focus: to }, undefined);
    const multiline = input.multiline === true;
    switch (e.key) {
      case "ArrowLeft":
        if (start !== end && !shift) move(start);
        else move(byWord ? prevWord(edit.text, edit.focus) : prevGrapheme(edit.text, edit.focus));
        return true;
      case "ArrowRight":
        if (start !== end && !shift) move(end);
        else move(byWord ? nextWord(edit.text, edit.focus) : nextGrapheme(edit.text, edit.focus));
        return true;
      case "ArrowUp":
      case "ArrowDown":
        if (!multiline) return false;
        move(this.#lineMove(entry, edit, e.key === "ArrowDown"));
        return true;
      case "Home":
      case "End": {
        // Ctrl+Home / Ctrl+End of one line go on to the list it filters, as Up and Down do.
        if (ctrl && !multiline) return false;
        const end = e.key === "End";
        move(multiline && !ctrl ? this.#lineEdge(entry, edit, end) : end ? edit.text.length : 0);
        return true;
      }
      case "Backspace":
        this.#apply(entry, deleteBackward(edit, ctrl), "delete");
        return true;
      case "Delete":
        this.#apply(entry, deleteForward(edit, ctrl), "delete");
        return true;
      case "Enter":
        if (multiline && !ctrl) this.#apply(entry, replaceSelection(edit, "\n"), "other");
        else input.onSubmit?.(edit.text);
        return true;
      case "Escape":
        if (input.onEscape) {
          input.onEscape();
          return true;
        }
        if (edit.text !== this.#start) {
          this.#apply(entry, { text: this.#start, anchor: 0, focus: 0 }, "other");
        }
        return "leave";
    }
    if (ctrl && !(e.modifiers & (ALT | META))) {
      const letter = e.key.toLowerCase();
      if (letter === "a") {
        this.#apply(entry, { ...edit, anchor: 0, focus: edit.text.length }, undefined);
        return true;
      }
      if (letter === "c" || letter === "x") {
        const picked = edit.text.slice(start, end);
        if (picked.length > 0) {
          this.#host.copy(picked);
          if (letter === "x") this.#apply(entry, replaceSelection(edit, ""), "delete");
        }
        return true;
      }
      if (letter === "v") {
        this.#host.paste((text) => this.#insert(text.replace(/\r\n?/g, "\n"), "other"));
        return true;
      }
      if (letter === "z" || letter === "y") {
        const stack = this.#undo();
        const step = letter === "y" || shift ? stack.redo(edit) : stack.undo(edit);
        if (step) this.#apply(entry, step, undefined);
        return true;
      }
    }
    // A printable key types through the text event; no Shortcut sees it.
    return e.key.length === 1 && (e.modifiers & (CTRL | ALT | META)) === 0;
  }

  /** The field as last laid out, while the session lasts and it is in the tree. */
  get #entry(): Optional<LaidOutUiNode> {
    const entry = this.#ended ? undefined : this.#tree.findLayout(this.id);
    return entry?.node.textInput && entry;
  }

  #edit(entry: LaidOutUiNode): UiTextEdit {
    const text = fieldText(this.#tree, entry);
    const clamp = (i: number) => Math.min(Math.max(0, i), text.length);
    return { text, anchor: clamp(this.#anchor), focus: clamp(this.#caret) };
  }

  #undo(): TextUndoStack {
    const { state } = this.#tree;
    let stack = state.get<TextUndoStack>(this.id, "undo");
    if (!stack) {
      stack = new TextUndoStack();
      state.set(this.id, "undo", stack);
    }
    return stack;
  }

  /** Makes `next` the field's text and selection, noting an undo step unless `kind` is none. */
  #apply(
    entry: LaidOutUiNode,
    next: UiTextEdit,
    kind: Optional<"type" | "delete" | "other">,
  ): void {
    const before = this.#edit(entry);
    this.#caretAt = this.#host.now();
    this.#caretOn = true;
    if (kind && next.text !== before.text) this.#undo().record(before, kind, this.#caretAt);
    this.#anchor = next.anchor;
    this.#caret = next.focus;
    if (next.text !== before.text) {
      this.#tree.state.set<UiTextDraft>(entry.id, "text", {
        seen: entry.node.textInput?.value ?? "",
        text: next.text,
      });
      entry.node.textInput?.onChange?.(next.text);
      // `onChange` may have moved the focus, which ended the session.
      if (this.#ended) return;
    }
    this.#reveal(entry);
    this.placeIme();
  }

  #insert(inserted: string, kind: "type" | "other"): boolean {
    const entry = this.#entry;
    if (!entry || inserted.length === 0) return false;
    const text = entry.node.textInput?.multiline ? inserted : inserted.replace(/[\r\n]+/g, " ");
    this.#apply(entry, replaceSelection(this.#edit(entry), text), kind);
    return true;
  }

  #layout(entry: LaidOutUiNode, text: string): ReturnType<typeof textFieldLayout> {
    const { textEngine, locale } = this.#tree;
    const scroll = textScroll(this.#tree, entry.id);
    return textEngine && textFieldLayout(textEngine, entry, text, locale, scroll);
  }

  #indexAt(entry: LaidOutUiNode, x: number, y: number): number {
    const text = fieldText(this.#tree, entry);
    const field = this.#layout(entry, text);
    return field ? field.layout.hitTest(x - field.x, y - field.y) : text.length;
  }

  /** Scrolls a single-line field sideways just enough that its caret shows. */
  #reveal(entry: LaidOutUiNode): void {
    if (entry.node.textInput?.multiline) return;
    const field = this.#layout(entry, fieldText(this.#tree, entry));
    if (!field) return;
    const x = field.layout.caretRect(this.#caret).x;
    const room = Math.max(0, entry.contentWidth - CARET_ROOM);
    let scroll = textScroll(this.#tree, entry.id);
    if (x - scroll > room) scroll = x - room;
    if (x < scroll) scroll = x;
    scroll = Math.min(scroll, Math.max(0, field.layout.width - room));
    if (scroll > 0) this.#tree.state.set(entry.id, "scrollX", scroll);
    else this.#tree.state.delete(entry.id, "scrollX");
  }

  /** The caret one line up or down in a multi-line field, or at the ends past the first or last line. */
  #lineMove(entry: LaidOutUiNode, edit: UiTextEdit, down: boolean): number {
    const field = this.#layout(entry, edit.text);
    if (!field) return down ? edit.text.length : 0;
    const r = field.layout.caretRect(edit.focus);
    const line = field.layout.lines.findIndex((l) => edit.focus >= l.start && edit.focus <= l.end);
    if (down ? line >= field.layout.lineCount - 1 : line <= 0) return down ? edit.text.length : 0;
    return field.layout.hitTest(r.x, down ? r.y + r.height + 1 : r.y - 1);
  }

  #lineEdge(entry: LaidOutUiNode, edit: UiTextEdit, end: boolean): number {
    const field = this.#layout(entry, edit.text);
    const line = field?.layout.lines.find((l) => edit.focus >= l.start && edit.focus <= l.end);
    if (!line) return end ? edit.text.length : 0;
    if (!end) return line.start;
    return edit.text[line.end - 1] === "\n" ? line.end - 1 : line.end;
  }
}

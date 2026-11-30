import { expect, test } from "vitest";
import {
  deleteBackward,
  deleteForward,
  nextGrapheme,
  nextWord,
  prevGrapheme,
  prevWord,
  replaceSelection,
  TextUndoStack,
  type UiTextEdit,
  wordAt,
} from "./text-edit.ts";

const at = (text: string, anchor: number, focus = anchor): UiTextEdit => ({ text, anchor, focus });

test("the caret steps over a whole grapheme cluster: an emoji family, a flag, a letter with a combining mark", () => {
  const family = "👨‍👩‍👧";
  const text = `a${family}🇨🇳éb`;
  expect(nextGrapheme(text, 1)).toBe(1 + family.length);
  expect(nextGrapheme(text, 1 + family.length)).toBe(1 + family.length + 4);
  expect(prevGrapheme(text, text.length - 1)).toBe(text.length - 3);
  expect(nextGrapheme(text, text.length)).toBe(text.length);
  expect(prevGrapheme(text, 0)).toBe(0);
});

test("Backspace deletes the grapheme before the caret, or the selection", () => {
  expect(deleteBackward(at("aé", 3), false)).toEqual(at("a", 1));
  expect(deleteBackward(at("hello", 1, 4), false)).toEqual(at("ho", 1));
  expect(deleteForward(at("👍x", 0), false)).toEqual(at("x", 0));
});

test("word moves stop at the start and end of words, skipping spaces and punctuation", () => {
  const text = "foo bar, baz";
  expect(nextWord(text, 0)).toBe(3);
  expect(nextWord(text, 3)).toBe(7);
  expect(nextWord(text, 7)).toBe(12);
  expect(prevWord(text, 12)).toBe(9);
  expect(prevWord(text, 9)).toBe(4);
  expect(prevWord(text, 2)).toBe(0);
});

test("Ctrl+Backspace deletes back to the start of the word", () => {
  expect(deleteBackward(at("foo bar", 7), true)).toEqual(at("foo ", 4));
  expect(deleteForward(at("foo bar", 0), true)).toEqual(at(" bar", 0));
});

test("wordAt finds the word around an index, for double-click", () => {
  expect(wordAt("foo bar baz", 5)).toEqual([4, 7]);
  expect(wordAt("foo bar baz", 7)).toEqual([4, 7]);
  expect(wordAt("中文 text", 1)).toEqual([0, 2]);
});

test("typing replaces the selection and leaves the caret after the insert", () => {
  expect(replaceSelection(at("hello", 1, 4), "EY")).toEqual(at("hEYo", 3));
  expect(replaceSelection(at("ab", 2, 0), "x")).toEqual(at("x", 1));
});

test("the undo stack joins typing within 1 s into one step and undoes back to before it", () => {
  const stack = new TextUndoStack();
  let edit = at("", 0);
  for (const [ch, t] of [
    ["a", 0],
    ["b", 400],
    ["c", 900],
  ] as const) {
    stack.record(edit, "type", t);
    edit = replaceSelection(edit, ch);
  }
  stack.record(edit, "type", 2500);
  edit = replaceSelection(edit, "d");
  stack.record(edit, "delete", 2600);
  edit = deleteBackward(edit, false);

  const undo = () => {
    edit = stack.undo(edit) as UiTextEdit;
    return edit;
  };
  expect(undo()).toEqual(at("abcd", 4));
  expect(undo()).toEqual(at("abc", 3));
  expect(undo()).toEqual(at("", 0));
  expect(stack.undo(edit)).toBeUndefined();
  edit = stack.redo(edit) as UiTextEdit;
  expect(edit).toEqual(at("abc", 3));
  stack.record(edit, "type", 9000);
  expect(stack.redo(edit)).toBeUndefined();
});

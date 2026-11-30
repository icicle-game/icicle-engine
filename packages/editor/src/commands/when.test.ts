import { expect, test } from "vitest";
import { parseWhen } from "./when.ts";

const keys = {
  focusedPanel: "viewport",
  textInputFocus: false,
  flying: false,
  sceneOpen: true,
  selectionCount: 2,
  playState: "stopped",
};

test.each([
  ["sceneOpen", true],
  ["textInputFocus", false],
  ["!textInputFocus", true],
  ["unknownKey", false],
  ["focusedPanel == 'viewport' && !flying", true],
  ["focusedPanel == 'viewport' || focusedPanel == 'hierarchy'", true],
  ["focusedPanel != 'viewport'", false],
  ["selectionCount > 0", true],
  ["selectionCount >= 3", false],
  ["selectionCount < 2", false],
  ["selectionCount <= 2", true],
  ["textInputFocus || sceneOpen && selectionCount > 1", true],
  ["(textInputFocus || sceneOpen) && playState == 'running'", false],
  ["!(focusedPanel == 'hierarchy')", true],
])("When Clause %s evaluates to %s", (source, expected) => {
  expect(parseWhen(source)(keys)).toBe(expected);
});

test.each([
  "",
  "sceneOpen &&",
  "(sceneOpen",
  "sceneOpen)",
  "focusedPanel == viewport",
  "focusedPanel == 'viewport",
  "selectionCount > 'two'",
  "sceneOpen & flying",
  "selectionCount > 1 > 0",
])("When Clause %j does not parse", (source) => {
  expect(() => parseWhen(source)).toThrow(/When Clause/);
});

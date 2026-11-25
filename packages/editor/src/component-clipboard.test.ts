import { expect, test } from "vitest";
import { focusedDocument } from "./component-clipboard.ts";

test("the document commands read the focus in is the one that has the focus, or else the one focused last", () => {
  const window = (hasFocus: boolean) => ({ hasFocus: () => hasFocus }) as Document;
  const page = window(false);
  // A popout still has the focused element after the focus went back to the page's background.
  expect(focusedDocument([page, window(true)], page).hasFocus()).toBe(true);
  expect(focusedDocument([page, window(false)], page)).toBe(page);
});

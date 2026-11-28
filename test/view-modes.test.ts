import { viewModes } from "@icicle-engine/render";
import { editorViewModes } from "@icicle-engine/ui";
import { expect, test } from "vitest";

test("the Editor offers the View Modes render.set_view_mode takes, in the same order", () => {
  expect(editorViewModes).toEqual(viewModes);
});

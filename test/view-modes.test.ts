import { viewModes } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { viewModes as editorViewModes } from "../packages/editor/src/viewport.ts";

test("the Editor offers the View Modes render.set_view_mode takes, in the same order", () => {
  expect(editorViewModes).toEqual(viewModes);
});

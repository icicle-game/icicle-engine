import { viewModes } from "@icicle-engine/render";
import { expect, test } from "vitest";
import { VIEW_MODES } from "../packages/editor/src/viewport/viewport.ts";

test("the Editor offers the View Modes render.set_view_mode takes, in the same order", () => {
  expect(Object.keys(VIEW_MODES)).toEqual(viewModes);
});

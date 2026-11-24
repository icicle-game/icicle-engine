import type { HostApp } from "@icicle-engine/core/protocol-client";
import { expect, test } from "vitest";
import { shownError, viewportState } from "./viewport-state.ts";

const app = (appId: string, more: Partial<HostApp> = {}): HostApp => ({
  appId,
  mode: appId === "play" ? "play" : "edit",
  game: "src/game.ts",
  executor: "worker",
  generation: 0,
  instance: `${appId}-1`,
  status: "running",
  ...more,
});

test("the viewport opens until the Edit App is listed, then edits", () => {
  expect(viewportState("opening", [], "edit")).toEqual({ kind: "opening" });
  expect(viewportState("opening", [app("edit")], "edit")).toEqual({ kind: "edit" });
  expect(viewportState("opened", [app("edit")], "edit")).toEqual({ kind: "edit" });
});

test("a Project that failed to open says why", () => {
  expect(viewportState({ failed: "no project.iproject" }, [], "edit")).toEqual({
    kind: "failed",
    message: "no project.iproject",
  });
});

test("an Edit App listed once and gone since leaves the viewport gone", () => {
  expect(viewportState("opened", [], "edit")).toEqual({ kind: "gone" });
});

test("the Play App shown is running or paused", () => {
  const edit = app("edit");
  expect(viewportState("opened", [edit, app("play")], "play")).toEqual({
    kind: "play",
    status: "running",
  });
  expect(viewportState("opened", [edit, app("play", { status: "paused" })], "play")).toEqual({
    kind: "play",
    status: "paused",
  });
});

test("the error shown is the shown App's last error alone", () => {
  const failing = app("edit", { lastError: "SyntaxError: boom" });
  expect(shownError([failing], "edit")).toEqual({ appId: "edit", message: "SyntaxError: boom" });
  expect(shownError([failing, app("play")], "play")).toBeUndefined();
  expect(shownError([app("edit")], "edit")).toBeUndefined();
});

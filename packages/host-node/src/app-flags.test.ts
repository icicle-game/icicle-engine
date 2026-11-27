import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { parseArgs } from "node:util";
import { IcicleError } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { appFlags, parseAppInputs, serveAppFlags } from "./app-flags.ts";

test("parseAppInputs parses serveAppFlags into AppInputs", () => {
  const { values } = parseArgs({
    args: [
      "--mode",
      "edit",
      "--without",
      "icicle.audio",
      "--without",
      "icicle.debug",
      "--config",
      'game={"speed":2}',
      "--scene",
      "start.iscene",
      "--assets",
      "assets",
      "--seed",
      "42",
      "--threads",
      "3",
    ],
    options: serveAppFlags,
  });
  expect(parseAppInputs(values, "game.ts")).toEqual({
    game: "game.ts",
    mode: "edit",
    without: ["icicle.audio", "icicle.debug"],
    configure: { game: { speed: 2 } },
    scene: "start.iscene",
    assets: "assets",
    seed: 42,
    executor: "parallel",
    workers: 3,
  });
});

test("parseAppInputs resolves executor choices and <module>#<export> addresses", () => {
  expect(parseAppInputs({ threads: "2", executor: "single" }, "game.ts")).toEqual({
    game: "game.ts",
    executor: "single",
    workers: 2,
  });
  expect(parseAppInputs({ threads: "1" }, "game.ts")).toEqual({
    game: "game.ts",
    workers: 1,
  });
  expect(parseAppInputs({ executor: "./custom-exec.ts#myExec" }, "game.ts")).toEqual({
    game: "game.ts",
    executor: { module: pathToFileURL(resolve("./custom-exec.ts")).href, export: "myExec" },
  });
});

test("appFlags covers the build-only subset of serveAppFlags", () => {
  const { values } = parseArgs({
    args: ["--mode", "play", "--without", "a", "--config", 'a={"x":1}'],
    options: appFlags,
  });
  expect(parseAppInputs(values, "game.ts")).toEqual({
    game: "game.ts",
    mode: "play",
    without: ["a"],
    configure: { a: { x: 1 } },
  });
});

test.each([
  [{ mode: "pause" }, /--mode/],
  [{ config: ["game"] }, /--config/],
  [{ config: ["game={"] }, /--config/],
  [{ config: ["game=[1]"] }, /--config/],
  [{ seed: "nope" }, /--seed/],
  [{ threads: "0" }, /--threads/],
  [{ threads: "-1" }, /--threads/],
  [{ executor: "bogus" }, /--executor/],
])("parseAppInputs rejects invalid flags %j with icicle.invalid_input", (values, pattern) => {
  expect(() => parseAppInputs(values, "game.ts")).toThrow(IcicleError);
  try {
    parseAppInputs(values, "game.ts");
  } catch (e) {
    expect(e).toMatchObject({
      kind: "icicle.invalid_input",
      message: expect.stringMatching(pattern),
    });
  }
});

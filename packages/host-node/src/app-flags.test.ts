import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { parseArgs } from "node:util";
import { IcicleError } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { appFlags, flagsUsage, httpPort, parseAppInputs, startFlags } from "./app-flags.ts";

test("parseAppInputs parses startFlags into AppInputs", () => {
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
      "start.scene.toml",
      "--assets",
      "assets",
      "--seed",
      "42",
      "--threads",
      "3",
      "--adapter",
      "hardware",
    ],
    options: startFlags,
  });
  expect(parseAppInputs(values, "game.ts")).toEqual({
    game: "game.ts",
    mode: "edit",
    without: ["icicle.audio", "icicle.debug"],
    configure: { game: { speed: 2 } },
    scene: "start.scene.toml",
    assets: "assets",
    seed: 42,
    executor: "parallel",
    workers: 3,
    gpu: "hardware",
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

test("appFlags covers the build-only subset of startFlags", () => {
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
  [{ adapter: "lavapipe" }, /--adapter/],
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

test.each([
  ["15710", 15710],
  ["127.0.0.1:0", 0],
  ["localhost:8080", 8080],
])("--http %s is port %i of this machine", (text, port) => {
  expect(httpPort(text)).toEqual({ port });
});

test.each([
  ["nowhere", /takes \[host:\]port/],
  ["127.0.0.1:65536", /takes \[host:\]port/],
  ["0.0.0.0:80", /only this machine.*"0\.0\.0\.0"/],
  ["example.com:80", /only this machine.*"example\.com"/],
  ["[::1]:80", /only this machine/],
])("--http %s is refused", (text, message) => {
  expect(() => httpPort(text)).toThrow(message);
});

test("flagsUsage lists each flag with its value and what it does", () => {
  const usage = flagsUsage({
    seed: { type: "string", value: "<n>", help: "The seed" },
    without: { type: "string", multiple: true, value: "<plugin>", help: "Leaves one out" },
    stdio: { type: "boolean", help: "Serves stdio" },
  });
  expect(usage.split("\n")).toEqual([
    "  --seed <n>              The seed",
    "  --without <plugin> ...  Leaves one out",
    "  --stdio                 Serves stdio",
  ]);
});

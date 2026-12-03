import { mkdir, mkdtemp, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { expect, onTestFinished, test, vi } from "vitest";
import { parseDesktop, parseEditor, parseRun, parseServe } from "./launch.ts";

const appArgs = [
  ...["--mode", "play", "--seed", "7", "--scene", "scenes/a.scene", "--assets", "data"],
  ...["--executor", "parallel", "--threads", "3", "--adapter", "hardware"],
  ...["--without", "game.audio", "--config", 'game={"speed":2}'],
];
const app = {
  game: "my-game",
  mode: "play",
  seed: 7,
  scene: "scenes/a.scene",
  assets: "data",
  executor: "parallel",
  workers: 3,
  gpu: "hardware",
  without: ["game.audio"],
  configure: { game: { speed: 2 } },
};

test("run, serve, desktop and editor read the same App flags into the same inputs", async () => {
  const args = ["my-game", ...appArgs];
  expect(parseRun(args).options).toEqual(app);
  expect(parseServe(args).app).toEqual(app);
  expect(parseDesktop(args).app).toEqual(app);
  expect((await parseEditor(args)).app).toEqual(app);
  expect((await parseEditor([...args, "--serve"])).app).toEqual(app);
});

test("the Editor's main is in Edit Mode, and its Project may be left out", async () => {
  expect((await parseEditor([])).app).toEqual({ game: undefined, mode: "edit" });
  expect(parseServe(["game.ts"]).app).toEqual({ game: "game.ts" });
});

test("run's own flags", () => {
  const args = ["game.ts", "--frames", "2", "--dt", "1/4", "--shot", "0", "--shot", "2:end"];
  expect(
    parseRun([
      ...args,
      "--tolerance",
      "0.1,0.2",
      "--hash-every",
      "3",
      "--log",
      "l",
      "--report",
      "r",
    ]),
  ).toEqual({
    options: {
      game: "game.ts",
      frames: 2,
      dt: 0.25,
      shots: [{ frame: 0 }, { frame: 2, name: "end" }],
      tolerance: { threshold: 0.1, ratio: 0.2 },
      hashEvery: 3,
    },
    log: "l",
    report: "r",
  });
});

test("--http names a port of this machine; alone it is the default one, which editor --serve takes anyway", async () => {
  expect(parseServe(["g"]).http).toBeUndefined();
  expect(parseServe(["g", "--http"]).http).toEqual({ port: 15710 });
  expect(parseServe(["--http", "g"]).app.game).toBe("g");
  expect(parseDesktop(["g", "--http", "localhost:80"]).http).toEqual({ port: 80 });
  expect((await parseEditor(["--serve"])).http).toEqual({ port: 15710 });
  expect((await parseEditor([])).http).toEqual({ port: 0 });
  expect((await parseEditor(["--no-http"])).http).toBeUndefined();
  expect(() => parseServe(["g", "--http", "0.0.0.0:80"])).toThrow(/only this machine/);
  expect(() => parseDesktop(["g", "--http", "example.com:80"])).toThrow(/only this machine/);
});

test("the Editor's appearance flags work with and without a window, a UI scale up to 2", async () => {
  vi.stubEnv("ICICLE_CONFIG_DIR", await mkdtemp(join(tmpdir(), "icicle-launch-")));
  const config = process.env.ICICLE_CONFIG_DIR as string;
  onTestFinished(() => {
    vi.unstubAllEnvs();
  });
  await mkdir(join(config, "editor", "themes"), { recursive: true });
  await writeFile(join(config, "editor", "themes", "fjord.toml"), 'extends = "basalt"\n');
  const args = ["--theme", "fjord", "--density", "compact", "--locale", "en-XA", "--ui-scale", "2"];
  const studio = { theme: "fjord", density: "compact", locale: "en-XA", uiScale: 2 };
  expect((await parseEditor(args)).studio).toEqual(studio);
  expect((await parseEditor([...args, "--serve"])).studio).toEqual(studio);
  await expect(parseEditor(["--theme", "neon"])).rejects.toThrow(
    '--theme must be one of glacier, glacier-light, basalt, glacier-contrast, fjord, not "neon".',
  );
  await expect(parseEditor(["--locale", "zh"])).rejects.toThrow(
    '--locale must be one of en-US, zh-CN, en-XA, not "zh".',
  );
  await expect(parseEditor(["--ui-scale", "2.5"])).rejects.toThrow(
    '--ui-scale must be a number in [0.75, 2], not "2.5".',
  );
});

test("the native window's flags", () => {
  const args = ["--headless", "--upscaler", "fsr3", "--quality", "balanced", "--sharpness", "0.5"];
  expect(
    parseDesktop(["g", ...args, "--frames", "3", "--dt", "0.5", "--width", "8", "--height", "4"])
      .window,
  ).toEqual({
    headless: true,
    upscaler: "fsr3",
    upscaleQuality: "balanced",
    upscaleSharpness: 0.5,
    maxFrames: 3,
    fixedDt: 0.5,
    width: 8,
    height: 4,
  });
});

test.each<[() => unknown, RegExp]>([
  [() => parseRun([]), /Name the Game/],
  [() => parseRun(["g", "h"]), /Unexpected arguments after the Game: h/],
  [() => parseRun(["g", "--gpu", "hardware"]), /Unknown option '--gpu'/],
  [() => parseRun(["g", "--adapter", "lavapipe"]), /--adapter must be one of software, hardware/],
  [() => parseRun(["g", "--frames", "two"]), /--frames/],
  [() => parseRun(["g", "--dt", "0"]), /--dt/],
  [() => parseRun(["g", "--shot", "end"]), /--shot/],
  [() => parseRun(["g", "--tolerance", "1"]), /--tolerance/],
  [() => parseRun(["g", "--hash-every", "0"]), /--hash-every/],
  [() => parseServe(["g", "--stdio", "--http"]), /--stdio/],
  // A flag a command does nothing with is no option of it.
  [() => parseServe(["g", "--theme", "basalt"]), /Unknown option '--theme'/],
  [() => parseDesktop(["g", "--theme", "basalt"]), /Unknown option '--theme'/],
  [() => parseDesktop(["g", "--upscaler", "unknown-sdk"]), /--upscaler/],
  [() => parseDesktop(["g", "--quality", "hyper"]), /--quality/],
  [() => parseDesktop(["g", "--sharpness", "1.5"]), /--sharpness must be a number in \[0, 1\]/],
])("bad flags %#", (parse, message) => {
  expect(parse).toThrow(message);
});

test.each<[string[], RegExp]>([
  [["a", "b"], /Unexpected arguments after the Project: b/],
  [["--serve", "--headless"], /Unknown option '--headless'/],
  [["--serve", "--stdio"], /Unknown option '--stdio'/],
  [["--density", "loose"], /--density/],
])("bad editor flags %j", async (args, message) => {
  await expect(parseEditor(args)).rejects.toThrow(message);
});

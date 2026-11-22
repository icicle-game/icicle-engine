import { mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeEach, expect, test } from "vitest";
import { main } from "./cli.ts";

const game = fileURLToPath(new URL("./test/game-counter.ts", import.meta.url));

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-cli-"));
});
afterEach(async () => {
  await rm(dir, { recursive: true, force: true });
});

/** Runs the CLI in this process and captures its exit code, stdout and stderr. */
async function icicle(...args: string[]) {
  let stdout = "";
  let stderr = "";
  const code = await main(args, {
    stdout: { write: (text: string) => (stdout += text) },
    stderr: { write: (text: string) => (stderr += text) },
  });
  return { code, stdout, stderr };
}

test("run prints one Run Result on stdout, logs JSONL on stderr, and exits 0", async () => {
  const { code, stdout, stderr } = await icicle("run", game, "--frames", "2", "--out", dir);
  expect(code).toBe(0);
  expect(JSON.parse(stdout)).toMatchObject({ ok: true, exitCode: 0, game, frames: 2 });
  expect(
    stderr
      .trimEnd()
      .split("\n")
      .map((l) => JSON.parse(l)),
  ).toEqual([
    { frame: 0, level: "info", source: "game.count", msg: "counted" },
    { frame: 1, level: "info", source: "game.count", msg: "counted" },
  ]);
});

test("--shot writes a screenshot file per frame and lists it in the Run Result", async () => {
  const { code, stdout } = await icicle(
    "run",
    game,
    "--shot",
    "1:start",
    "--shot",
    "2",
    "--out",
    dir,
  );
  expect(code).toBe(0);
  const { frames, shots } = JSON.parse(stdout);
  expect(frames).toBe(2);
  expect(shots).toMatchObject([
    { name: "start", frame: 1, path: join(dir, "start.png"), width: 2, height: 2 },
    { name: "frame-2", frame: 2, path: join(dir, "frame-2.png") },
  ]);
  await expect(stat(join(dir, "start.png"))).resolves.toBeTruthy();
});

test("a shot without its Golden Image fails the run with exit code 1", async () => {
  const golden = join(dir, "__golden__");
  const args = ["run", game, "--shot", "1:start", "--out", dir, "--golden", golden];
  const { code, stdout } = await icicle(...args, "--tolerance", "0.1,0.001");
  expect(code).toBe(1);
  expect(JSON.parse(stdout)).toMatchObject({
    ok: false,
    exitCode: 1,
    shots: [{ golden: { status: "missing" } }],
  });
});

test("run loads the Scene and Run Script, saves the end Scene, and checks --expect-hash", async () => {
  const scene = join(dir, "main.scene.json");
  const script = join(dir, "checks.run.json");
  const save = join(dir, "end.scene.json");
  await writeFile(
    scene,
    JSON.stringify({
      format: "icicle.scene@1",
      components: { "game.Counter": 1 },
      entities: [{ id: "a", components: { "game.Counter": { n: 5 } } }],
    }),
  );
  await writeFile(
    script,
    JSON.stringify({
      format: "icicle.run@1",
      steps: [{ frame: 3, call: "perf.read", expect: { counters: { "icicle.entities": 1 } } }],
    }),
  );
  const first = await icicle(
    ...["run", game, "--scene", scene, "--script", script, "--save", save],
    ...["--seed", "7", "--dt", "1/30", "--executor", "single", "--gpu", "lavapipe"],
  );
  expect(first.code).toBe(0);
  const result = JSON.parse(first.stdout);
  expect(result).toMatchObject({
    seed: 7,
    dt: 1 / 30,
    frames: 3,
    expects: [{ index: 0, ok: true }],
  });
  const saved = JSON.parse(await readFile(save, "utf8"));
  expect(saved.entities).toEqual([{ id: "a", components: { "game.Counter": { n: 8 } } }]);

  const again = ["run", game, "--scene", save, "--frames", "0", "--seed", "7"];
  expect((await icicle(...again, "--expect-hash", result.worldHash)).code).toBe(0);
  expect((await icicle(...again, "--expect-hash", "0000000000000000")).code).toBe(1);
});

test("--log writes the JSONL log to a file and --report copies the Run Result to one", async () => {
  const log = join(dir, "run.jsonl");
  const report = join(dir, "result.json");
  const { stdout, stderr } = await icicle("run", game, "--log", log, "--report", report);
  expect(stderr).toBe("");
  expect(await readFile(log, "utf8")).toBe(
    `${JSON.stringify({ frame: 0, level: "info", source: "game.count", msg: "counted" })}\n`,
  );
  expect(JSON.parse(await readFile(report, "utf8"))).toEqual(JSON.parse(stdout));
});

test("--config sets Plugin config: a System that throws exits 3", async () => {
  const { code, stdout } = await icicle("run", game, "--config", 'game={"fail":"step"}');
  expect(code).toBe(3);
  expect(JSON.parse(stdout)).toMatchObject({
    exitCode: 3,
    errors: [{ kind: "icicle.runtime_error" }],
  });
});

test("a missing GPU exits 4", async () => {
  const { code, stdout } = await icicle("run", game, "--config", 'game={"fail":"gpu"}');
  expect(code).toBe(4);
  expect(JSON.parse(stdout)).toMatchObject({ exitCode: 4, errors: [{ kind: "icicle.gpu" }] });
});

test("--mode edit runs Steps without Simulation Systems", async () => {
  const { code, stdout, stderr } = await icicle("run", game, "--mode", "edit", "--frames", "2");
  expect(code).toBe(0);
  expect(JSON.parse(stdout)).toMatchObject({ frames: 2 });
  expect(stderr).toBe("");
});

test.each([
  [["run", game, "--frams", "2"], /--frams/],
  [["run"], /Game/],
  [["run", game, "--frames", "two"], /--frames/],
  [["jump"], /jump/],
  [["run", game, "--config", "game"], /--config/],
  [["run", game, "--config", "game={"], /--config/],
  [["run", game, "--mode", "pause"], /--mode/],
])("usage error %j exits 2 with an invalid_input error on stdout", async (args, message) => {
  const { code, stdout } = await icicle(...args);
  expect(code).toBe(2);
  const result = JSON.parse(stdout);
  expect(result).toMatchObject({
    ok: false,
    exitCode: 2,
    errors: [{ kind: "icicle.invalid_input" }],
  });
  expect(result.errors[0].message).toMatch(message);
});

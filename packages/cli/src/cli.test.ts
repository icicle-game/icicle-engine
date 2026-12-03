import { type ChildProcess, spawn } from "node:child_process";
import { once } from "node:events";
import { mkdir, mkdtemp, readdir, readFile, stat, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import { tmpdir } from "node:os";
import { dirname, join, relative, sep } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { parseToml, projectText, tomlText } from "@icicle-engine/core";
import { afterEach, beforeEach, describe, expect, onTestFinished, test, vi } from "vitest";
import { main, newProject } from "./cli.ts";
import { parseEditor } from "./launch.ts";

const game = fileURLToPath(new URL("./test/game-counter.ts", import.meta.url));

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-cli-"));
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
  const scene = join(dir, "main.scene");
  const script = join(dir, "checks.run");
  const save = join(dir, "end.scene");
  await writeFile(
    scene,
    tomlText({
      format: "icicle.scene@1",
      components: { "game.Counter": 1 },
      entities: [{ id: "a", components: { "game.Counter": { n: 5 } } }],
    }),
  );
  await writeFile(
    script,
    [
      'format = "icicle.run@1"',
      "[[steps]]",
      "frame = 3",
      'call = "perf.read"',
      'expect.counters."icicle.entities" = 1',
      "",
    ].join("\n"),
  );
  const first = await icicle(
    ...["run", game, "--scene", scene, "--script", script, "--save", save],
    ...["--seed", "7", "--dt", "1/30", "--executor", "single", "--adapter", "software"],
  );
  expect(first.code).toBe(0);
  const result = JSON.parse(first.stdout);
  expect(result).toMatchObject({
    seed: 7,
    dt: 1 / 30,
    frames: 3,
    expects: [{ index: 0, ok: true }],
  });
  const saved = parseToml(await readFile(save, "utf8"));
  expect(saved.entities).toEqual([{ id: "a", components: { "game.Counter": { n: 8 } } }]);

  const again = ["run", game, "--scene", save, "--frames", "0", "--seed", "7"];
  expect((await icicle(...again, "--expect-hash", result.worldHash)).code).toBe(0);
  expect((await icicle(...again, "--expect-hash", "0000000000000000")).code).toBe(1);
});

test("a Run Script that is not TOML exits 2 naming its line and column; one that is no Run Script names the path", async () => {
  const script = join(dir, "checks.run");
  await writeFile(script, 'format = "icicle.run@1"\nsteps = [\n');
  const broken = await icicle("run", game, "--script", script);
  expect(broken.code).toBe(2);
  expect(JSON.parse(broken.stdout)).toMatchObject({
    errors: [
      { kind: "icicle.invalid_input", message: expect.stringMatching(/line 3, column \d+/) },
    ],
  });
  await writeFile(script, 'format = "icicle.run@1"\n[[steps]]\nframe = -1\ncall = "perf.read"\n');
  const invalid = await icicle("run", game, "--script", script);
  expect(invalid.code).toBe(2);
  expect(JSON.parse(invalid.stdout)).toMatchObject({
    errors: [{ kind: "icicle.invalid_script", path: "steps[0].frame" }],
  });
});

test("an end Scene saved after Entities were spawned and despawned loads back in a new process with the run's World Hash", async () => {
  const churn = fileURLToPath(new URL("./test/game-churn.ts", import.meta.url));
  const save = join(dir, "end.scene");
  const first = await icicle("run", churn, "--frames", "10", "--save", save);
  expect(first.code).toBe(0);
  const { worldHash } = JSON.parse(first.stdout);
  expect(parseToml(await readFile(save, "utf8")).entities).toHaveLength(7);

  const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
  const child = spawn(process.execPath, [bin, "run", churn, "--scene", save, "--frames", "0"]);
  let stdout = "";
  child.stdout.on("data", (chunk) => (stdout += chunk));
  const code = await new Promise((done) => child.on("exit", done));
  expect(code).toBe(0);
  expect(JSON.parse(stdout).worldHash).toBe(worldHash);
});

test("--hash-every N lists the World Hash of every N-th frame in the Run Result, which has none without it", async () => {
  const run = async (...args: string[]) =>
    JSON.parse((await icicle("run", game, "--out", dir, ...args)).stdout);
  expect(await run("--frames", "4")).not.toHaveProperty("hashes");
  const { exitCode, hashes, worldHash } = await run("--frames", "4", "--hash-every", "2");
  expect(exitCode).toBe(0);
  expect(hashes.map((h: { frame: number }) => h.frame)).toEqual([0, 2, 4]);
  expect(new Set(hashes.map((h: { hash: string }) => h.hash)).size).toBe(3);
  expect(hashes[1].hash).toBe((await run("--frames", "2")).worldHash);
  expect(hashes[2].hash).toBe(worldHash);
  expect(await run("--hash-every", "0")).toMatchObject({ exitCode: 2 });
});

test("diff names the first frame two runs diverge at and the Entity, Component and field that differ there", async () => {
  const drift = fileURLToPath(new URL("./test/game-drift.ts", import.meta.url));
  const [a, b] = [join(dir, "a.json"), join(dir, "b.json")];
  // diff replays the runs' Run Script too.
  const script = join(dir, "read.run");
  await writeFile(script, 'format = "icicle.run@1"\n[[steps]]\nframe = 5\ncall = "perf.read"\n');
  const run = ["run", drift, "--frames", "60", "--hash-every", "10", "--script", script];
  expect((await icicle(...run, "--report", a)).code).toBe(0);
  expect((await icicle(...run, "--config", 'game={"diverge":37}', "--report", b)).code).toBe(0);

  const { code, stdout } = await icicle("diff", a, b);
  expect(code).toBe(1);
  const number = expect.any(Number);
  expect(JSON.parse(stdout)).toEqual({
    ok: false,
    exitCode: 1,
    frame: 37,
    differences: [
      { entity: "walker", component: "game.Walker", field: "x", a: number, b: number },
      { resource: "icicle.Rng", field: "state", a: number, b: number },
    ],
  });
  const same = await icicle("diff", a, a);
  expect(same.code).toBe(0);
  expect(JSON.parse(same.stdout)).toEqual({ ok: true, exitCode: 0, frame: null, differences: [] });
  expect((await icicle("diff", a)).code).toBe(2);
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

test("a Run Result reported again while it is read is always read whole", async () => {
  const report = join(dir, "result.json");
  await icicle("run", game, "--report", report);
  let done = false;
  const runs = Promise.all(
    Array.from({ length: 20 }, () => icicle("run", game, "--report", report)),
  ).finally(() => {
    done = true;
  });
  const reader = async () => {
    while (!done) JSON.parse(await readFile(report, "utf8"));
  };
  await Promise.all(Array.from({ length: 8 }, reader));
  await runs;
});

test("--assets serves a directory as an Asset Source", async () => {
  const assets = join(dir, "assets");
  await mkdir(join(assets, "ui"), { recursive: true });
  await writeFile(join(assets, "ui", "a.txt"), "hello");
  const script = join(dir, "checks.run");
  await writeFile(
    script,
    tomlText({
      format: "icicle.run@1",
      steps: [{ frame: 0, call: "asset.list", expect: { files: [{ path: "ui/a.txt" }] } }],
    }),
  );
  const { code, stdout } = await icicle("run", game, "--assets", assets, "--script", script);
  expect(code).toBe(0);
  expect(JSON.parse(stdout)).toMatchObject({ expects: [{ index: 0, ok: true }] });
});

test("serve --assets serves a directory as an Asset Source", async () => {
  const assets = join(dir, "assets");
  await mkdir(assets);
  await writeFile(join(assets, "b.txt"), "hi");
  const url = await served("--assets", assets);
  const { stdout } = await icicle("rpc", "--url", url, "asset.list");
  expect(JSON.parse(stdout)).toEqual({ files: [{ path: "b.txt" }] });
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

test("--executor parallel --threads 2 reaches the World Hash of --executor single", async () => {
  const hash = async (...args: string[]) => {
    const { code, stdout } = await icicle("run", game, "--frames", "3", ...args);
    expect(code).toBe(0);
    return JSON.parse(stdout).worldHash;
  };
  expect(await hash("--executor", "parallel", "--threads", "2")).toBe(
    await hash("--executor", "single"),
  );
});

/** The third-party Executor fixtures, by a module path relative to the working directory. */
const executors = relative(
  process.cwd(),
  fileURLToPath(new URL("./test/executor-reversed.ts", import.meta.url)),
);

test("--executor <module>#<export> runs a third-party Executor to the World Hash of --executor single, and the Run Result and app.info name its kind", async () => {
  const script = join(dir, "checks.run");
  await writeFile(
    script,
    tomlText({
      format: "icicle.run@1",
      steps: [{ frame: 1, call: "app.info", expect: { executor: "test.reversed" } }],
    }),
  );
  const run = async (executor: string) => {
    const args = ["--frames", "3", "--script", script, "--executor", executor];
    const { code, stdout } = await icicle("run", game, ...args);
    return { code, ...JSON.parse(stdout) };
  };
  const single = await run("single");
  const reversed = await run(`${executors}#Executor`);
  expect(reversed).toMatchObject({ code: 0, executor: "test.reversed", expects: [{ ok: true }] });
  expect(reversed.worldHash).toBe(single.worldHash);
});

test("a third-party Executor given by --executor <module>#<export> can take the App's Task Pool of --threads Workers", async () => {
  const run = async (...args: string[]) => {
    const { code, stdout } = await icicle("run", game, "--frames", "3", ...args);
    const { executor, threads, worldHash } = JSON.parse(stdout);
    return { code, executor, threads, worldHash };
  };
  const single = await run("--executor", "single");
  expect(await run("--executor", `${executors}#Pooled`, "--threads", "2")).toEqual({
    code: 0,
    executor: "test.pooled",
    threads: 2,
    worldHash: single.worldHash,
  });
});

test("an --executor that is neither built in nor <module>#<export> is bad input", async () => {
  const { code, stdout } = await icicle("run", game, "--executor", "executor.ts:Executor");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors).toMatchObject([
    {
      kind: "icicle.invalid_input",
      message:
        '--executor must be auto, single, parallel or <module>#<export>, not "executor.ts:Executor".',
    },
  ]);
});

test("--executor <module>#<export> fails the build, naming the address and why, when the module or export is missing or the export is not a function", async () => {
  const failed = async (address: string) => {
    const { code, stdout } = await icicle("run", game, "--executor", address);
    const [error] = JSON.parse(stdout).errors;
    return { code, kind: error.kind, message: error.message };
  };
  const missing = join(dir, "missing.ts");
  const fixture = new URL("./test/executor-reversed.ts", import.meta.url).href;
  const importer = fileURLToPath(new URL("../../core/src/executor.ts", import.meta.url));
  const hint =
    "Export an ExecutorFactory, a function (ctx) => Executor, from the module under that name.";
  expect(await failed(`${missing}#Executor`)).toEqual({
    code: 3,
    kind: "icicle.build_failed",
    message: expect.stringMatching(
      new RegExp(
        `^executor/bad-address Cannot import the Executor "${pathToFileURL(missing).href.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}#Executor": Cannot find module '(?:file://)?${missing.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}' imported from ${importer.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}. ${hint.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")}$`,
      ),
    ),
  });
  expect(await failed(`${executors}#Absent`)).toEqual({
    code: 3,
    kind: "icicle.build_failed",
    message: `executor/bad-address Cannot import the Executor "${fixture}#Absent": its module has no export "Absent". ${hint}`,
  });
  expect(await failed(`${executors}#NotAFunction`)).toEqual({
    code: 3,
    kind: "icicle.build_failed",
    message: `executor/bad-address Cannot import the Executor "${fixture}#NotAFunction": its export is a object, not a function. ${hint}`,
  });
});

test("--assets with --executor parallel reaches the World Hash of --executor single", async () => {
  const assets = join(dir, "assets");
  await mkdir(assets);
  await writeFile(join(assets, "a.txt"), "hello");
  const hash = async (...args: string[]) => {
    const { code, stdout } = await icicle(
      "run",
      game,
      "--assets",
      assets,
      "--frames",
      "3",
      ...args,
    );
    expect(code).toBe(0);
    return JSON.parse(stdout).worldHash;
  };
  expect(await hash("--executor", "parallel", "--threads", "2")).toBe(
    await hash("--executor", "single"),
  );
});

test("--mode edit runs Steps without Simulation Systems", async () => {
  const { code, stdout, stderr } = await icicle("run", game, "--mode", "edit", "--frames", "2");
  expect(code).toBe(0);
  expect(JSON.parse(stdout)).toMatchObject({ frames: 2 });
  expect(stderr).toBe("");
});

test("schema prints the Registry and Scene schemas without starting the App or using a GPU", async () => {
  // A started App would fail: this config throws icicle.gpu from the Game's start.
  const { code, stdout } = await icicle("schema", game, "--config", 'game={"fail":"gpu"}');
  expect(code).toBe(0);
  const { registry, scene } = JSON.parse(stdout);
  expect(Object.keys(registry.components)).toContain("game.Counter");
  expect(scene).toMatchObject({ type: "object" });
});

test("schema --without leaves a Plugin out", async () => {
  const { stdout } = await icicle("schema", game, "--without", "game");
  expect(Object.keys(JSON.parse(stdout).registry.components)).not.toContain("game.Counter");
});

const SCENE = "scene1aaaa";
const GAME = "gaama1aaaa";

/** Makes `dir` a Project: its Game re-exports the test Game; it has one asset and a start Scene. */
async function project() {
  await mkdir(join(dir, "src"));
  await mkdir(join(dir, "assets", "scenes"), { recursive: true });
  await writeFile(
    join(dir, "src", "game.ts"),
    `export { default } from ${JSON.stringify(game)};\n`,
  );
  await writeFile(join(dir, "src", "game.ts.uid"), `id = "${GAME}"\n`);
  await writeFile(join(dir, "assets", "a.txt"), "hello");
  const scene = {
    format: "icicle.scene@1",
    components: { "game.Counter": 1 },
    entities: [{ id: "a", components: { "game.Counter": { n: 5 } } }],
  };
  await writeFile(
    join(dir, "assets", "scenes", "main.scene"),
    `id = "${SCENE}"\n${tomlText(scene)}`,
  );
  const manifest = {
    format: "icicle.project@2",
    game: `icicle.script:${GAME}`,
    assets: "assets",
    code: "src",
    startScene: `icicle.scene:${SCENE}`,
  } as const;
  await writeFile(join(dir, "project.icicle"), projectText(manifest));
  return manifest;
}

test("run of a Project directory runs its Game with its directories mounted and its start Scene", async () => {
  await project();
  const script = join(dir, "checks.run");
  const listed = {
    frame: 0,
    call: "asset.list",
    expect: {
      files: [
        { path: "assets/a.txt" },
        { path: "assets/scenes/main.scene", id: SCENE, kind: "icicle.scene" },
        { path: "src/game.ts", id: GAME, kind: "icicle.script" },
        { path: "src/game.ts.uid" },
      ],
    },
  };
  await writeFile(script, tomlText({ format: "icicle.run@1", steps: [listed] }));
  const byProject = await icicle("run", dir, "--frames", "2", "--script", script);
  expect(byProject.code).toBe(0);
  const explicit = await icicle(
    ...["run", join(dir, "src", "game.ts"), "--frames", "2"],
    ...["--assets", join(dir, "assets"), "--scene", join(dir, "assets", "scenes", "main.scene")],
  );
  expect(JSON.parse(byProject.stdout).worldHash).toBe(JSON.parse(explicit.stdout).worldHash);
  expect(JSON.parse(byProject.stdout)).toMatchObject({ expects: [{ ok: true }] });
});

test("serve of a Project directory answers host.project with its Project Manifest", async () => {
  const manifest = await project();
  const url = await served(dir);
  const { stdout } = await icicle("rpc", "--url", url, "host.project");
  expect(JSON.parse(stdout)).toEqual({
    ...manifest,
    gamePath: "src/game.ts",
    startScenePath: "assets/scenes/main.scene",
  });
  const path = ".icicle/editor/play.scene";
  await icicle("rpc", "--url", url, "scene.save", JSON.stringify({ path }));
  expect(parseToml(await readFile(join(dir, path), "utf8"))).toMatchObject({
    entities: [{ id: "a" }],
  });
});

test("schema of a Project directory describes its Game", async () => {
  await project();
  const { stdout } = await icicle("schema", dir);
  expect(Object.keys(JSON.parse(stdout).registry.components)).toContain("game.Counter");
});

test("a directory with an invalid Project Manifest exits 2", async () => {
  await writeFile(join(dir, "project.icicle"), 'format = "icicle.project@2"\n');
  const { code, stdout } = await icicle("run", dir);
  expect(code).toBe(2);
  expect(JSON.parse(stdout)).toMatchObject({
    errors: [{ kind: "icicle.invalid_input", path: "game" }],
  });
});

test("a Project Manifest that is not TOML exits 2 naming its line and column", async () => {
  await writeFile(join(dir, "project.icicle"), 'format = "icicle.project@2"\ngame = \n');
  const { code, stdout } = await icicle("run", dir);
  expect(code).toBe(2);
  expect(JSON.parse(stdout)).toMatchObject({
    errors: [{ kind: "icicle.invalid_input", message: expect.stringContaining("line 2, column") }],
  });
});

test("a directory without a Project Manifest exits 2 and says what one holds", async () => {
  const { code, stdout } = await icicle("run", dir);
  expect(code).toBe(2);
  expect(JSON.parse(stdout)).toMatchObject({
    errors: [{ kind: "icicle.invalid_input", hint: "A Project directory holds project.icicle." }],
  });
});

/** Every file under `dir`, by its path relative to `dir`, with its bytes. */
async function tree(dir: string): Promise<Record<string, Buffer>> {
  const files = (await readdir(dir, { recursive: true, withFileTypes: true })).filter((f) =>
    f.isFile(),
  );
  const entries = await Promise.all(
    files.map(async (f) => {
      const path = join(f.parentPath, f.name);
      return [relative(dir, path).split(sep).join("/"), await readFile(path)] as const;
    }),
  );
  return Object.fromEntries(entries);
}

const templates = fileURLToPath(new URL("../../../templates/", import.meta.url));

/** The files of a Project Template, without what the Editor or a build left there, which is not copied. */
async function template(name: string): Promise<Record<string, Buffer>> {
  const files = Object.entries(await tree(join(templates, name)));
  return Object.fromEntries(
    files.filter(([path]) => !/^(\.icicle|dist|node_modules)\//.test(path)),
  );
}

test("new copies the Project Template into the new Project's directory and writes .icicle/tsconfig.json", async () => {
  const target = join(dir, "a");
  const { code, stdout } = await icicle("new", target, "--template", "2d");
  expect(code).toBe(0);
  expect(JSON.parse(stdout)).toEqual({
    ok: true,
    dir: target,
    template: "2d",
    next: "Ready to run with icicle run, serve, or editor (.icicle/tsconfig.json written for IDE typing).",
  });
  const copied = await tree(target);
  expect(Object.keys(copied)).toContain("project.icicle");
  expect(Object.keys(copied)).toContain(".icicle/tsconfig.json");
  const { ".icicle/tsconfig.json": generatedTsconfig, ...rest } = copied;
  expect(JSON.parse(generatedTsconfig?.toString("utf8") ?? "")).toMatchObject({
    compilerOptions: {
      noEmit: true,
      paths: expect.objectContaining({ "@icicle-engine/core": expect.any(Array) }),
    },
  });
  expect(rest).toEqual(await template("2d"));
});

test("a Project made by new runs in a plain CLI process outside the engine's workspace, on parallel Task Pool Workers too", {
  timeout: 30_000,
}, async () => {
  const target = join(dir, "fresh");
  expect((await icicle("new", target)).code).toBe(0);
  const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
  const args = ["run", target, "--frames", "2", "--executor", "parallel", "--threads", "1"];
  const child = spawn(process.execPath, [bin, ...args], { timeout: 25_000 });
  let stdout = "";
  child.stdout.on("data", (chunk) => {
    stdout += chunk;
  });
  const [code] = await once(child, "exit");
  expect(JSON.parse(stdout)).toMatchObject({ ok: true, exitCode: 0, frames: 2 });
  expect(code).toBe(0);
});

test.each([
  "virtual-geometry",
  "realtime-gi",
  "particles",
  "showcase",
  "crowd",
  "orrery",
  "swarm",
  "physics-pile",
])(
  "new --template %s makes a standalone Project from the example that runs outside the engine's workspace",
  {
    timeout: 60_000,
  },
  async (template) => {
    const target = join(dir, template);
    expect((await icicle("new", target, "--template", template)).code).toBe(0);
    const top = await readdir(target);
    for (const gone of ["package.json", "vite.config.ts", "scripts", "node_modules"]) {
      expect(top).not.toContain(gone);
    }
    expect(JSON.parse(await readFile(join(target, "tsconfig.json"), "utf8"))).toMatchObject({
      extends: "./.icicle/tsconfig.json",
    });
    const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
    const child = spawn(process.execPath, [bin, "run", target, "--frames", "2"], {
      timeout: 55_000,
    });
    let stdout = "";
    child.stdout.on("data", (chunk) => {
      stdout += chunk;
    });
    const [code] = await once(child, "exit");
    expect(JSON.parse(stdout)).toMatchObject({ ok: true, exitCode: 0, frames: 2, errors: [] });
    expect(code).toBe(0);
  },
);

test("new refuses an example that is not a Project Template", async () => {
  const { code, stdout } = await icicle("new", join(dir, "a"), "--template", "ui-upscale");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors[0].message).toMatch(/^Unknown template "ui-upscale"/);
});

test("new copies the 3D Project Template when none is named, into a directory that is there but empty", async () => {
  const { code, stdout } = await icicle("new", dir);
  expect(code).toBe(0);
  expect(JSON.parse(stdout)).toMatchObject({ ok: true, template: "3d" });
  const { ".icicle/tsconfig.json": generatedTsconfig, ...rest } = await tree(dir);
  expect(generatedTsconfig).toBeDefined();
  expect(rest).toEqual(await template("3d"));
});

test("new refuses a directory that is not empty and leaves it as it was", async () => {
  await writeFile(join(dir, "keep.txt"), "mine");
  const { code, stdout } = await icicle("new", dir);
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors).toMatchObject([
    { kind: "icicle.invalid_input", message: `"${dir}" is not empty.` },
  ]);
  expect(Object.keys(await tree(dir))).toEqual(["keep.txt"]);
});

test("new names the templates near an unknown one", async () => {
  const { code, stdout } = await icicle("new", join(dir, "a"), "--template", "3D");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors).toMatchObject([
    { kind: "icicle.invalid_input", message: 'Unknown template "3D"; use 3d or 2d.' },
  ]);
  await expect(stat(join(dir, "a"))).rejects.toMatchObject({ code: "ENOENT" });
});

test("new names the templates when none is near an unknown one, in the order the Start Screen shows them", async () => {
  const { code, stdout } = await icicle("new", join(dir, "a"), "--template", "zzzzzzzzzz");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors).toMatchObject([
    {
      kind: "icicle.invalid_input",
      message:
        'Unknown template "zzzzzzzzzz"; use 3d, 2d, virtual-geometry, realtime-gi, particles, showcase, crowd, orrery, swarm or physics-pile.',
    },
  ]);
});

test("new makes the new Project directory's missing parents", async () => {
  const target = join(dir, "deep", "er", "a");
  const { code } = await icicle("new", target);
  expect(code).toBe(0);
  expect(Object.keys(await tree(target))).toContain("project.icicle");
});

test("new leaves behind what the Editor or a release build left in a template", async () => {
  const from = join(dir, "templates");
  const left = [".icicle/tsconfig.json", "dist/project.icicle", "node_modules/p/index.js"];
  for (const file of left) {
    await mkdir(dirname(join(from, "t", file)), { recursive: true });
    await writeFile(join(from, "t", file), "left");
  }
  await writeFile(join(from, "t", "project.icicle"), "format");
  const io = { stdout: { write: () => true }, stderr: { write: () => true } };
  expect(await newProject([join(dir, "a"), "--template", "t"], io, from, ["t"])).toBe(0);
  const files = await tree(join(dir, "a"));
  expect(Object.keys(files).sort()).toEqual([".icicle/tsconfig.json", "project.icicle"]);
  expect(files[".icicle/tsconfig.json"]?.toString("utf8")).not.toBe("left");
});

test("new copies a template even when the templates directory itself sits under node_modules", async () => {
  const from = join(dir, "node_modules", "icicle", "templates");
  await mkdir(join(from, "t", ".icicle"), { recursive: true });
  await writeFile(join(from, "t", ".icicle", "tsconfig.json"), "left");
  await writeFile(join(from, "t", "project.icicle"), "format");
  const io = { stdout: { write: () => true }, stderr: { write: () => true } };
  expect(await newProject([join(dir, "a"), "--template", "t"], io, from, ["t"])).toBe(0);
  const files = await tree(join(dir, "a"));
  expect(Object.keys(files).sort()).toEqual([".icicle/tsconfig.json", "project.icicle"]);
  expect(files[".icicle/tsconfig.json"]?.toString("utf8")).not.toBe("left");
});

test("parseEditor enables a local ephemeral HTTP endpoint by default in windowed mode, and --no-http disables it", async () => {
  expect((await parseEditor([])).http).toEqual({ port: 0 });
  expect((await parseEditor(["--no-http"])).http).toBeUndefined();
  expect((await parseEditor(["--headless"])).http).toBeUndefined();
  expect((await parseEditor(["--serve"])).http).toEqual({ port: 15710 });
  await expect(parseEditor(["--http", "127.0.0.1:0", "--no-http"])).rejects.toThrow(
    "Pick one of --http and --no-http.",
  );
});

test("an unknown command's hint names every command, new included", async () => {
  const { code, stdout } = await icicle("wat");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors).toMatchObject([
    {
      kind: "icicle.invalid_input",
      message:
        'Unknown command "wat"; use run, serve, rpc, schema, diff, bake, publish, preview, ids, new, desktop, editor, editor-shot or theme.',
    },
  ]);
});

test("bake writes the Project's Baked Data and Asset Manifest under --out and says how many Assets it baked", async () => {
  await project();
  const out = join(dir, "release");
  const { code, stdout } = await icicle("bake", dir, "--out", out);
  expect(code).toBe(0);
  expect(stdout).toBe(`Baked 2 Assets into ${join(out, "baked")}.\n`);
  const manifest = JSON.parse(await readFile(join(out, "baked", "manifest.json"), "utf8"));
  expect(Object.keys(manifest.assets)).toEqual(["assets/a.txt", "assets/scenes/main.scene"]);
});

test("bake exits 1 listing each broken reference", async () => {
  await project();
  await writeFile(
    join(dir, "assets", "b.scene"),
    'format = "icicle.scene@1"\nref = "icicle.scene:assets/gone.scene"\n',
  );
  const { code, stdout, stderr } = await icicle("bake", dir);
  expect(code).toBe(1);
  expect(stdout).toBe("");
  expect(stderr).toBe('assets/b.scene: "icicle.scene:assets/gone.scene" names a missing file.\n');
  await expect(stat(join(dir, "dist", "baked", "manifest.json"))).rejects.toMatchObject({
    code: "ENOENT",
  });
});

test("ids gives each file an Asset Id and each reference to one by path its id, keeping what has one; --list prints them", async () => {
  await project();
  const bare = join(dir, "assets", "bare.scene");
  const text = 'format = "icicle.scene@1"\n';
  await writeFile(bare, text);
  const user = join(dir, "assets", "user.scene");
  await writeFile(user, `${text}ref = "icicle.scene:assets/bare.scene"\n`);
  await writeFile(
    join(dir, "project.icicle"),
    (await readFile(join(dir, "project.icicle"), "utf8")).replace(
      SCENE,
      "assets/scenes/main.scene",
    ),
  );

  expect(await icicle("ids", dir, "--check")).toMatchObject({
    code: 1,
    stdout: "",
    stderr: expect.stringContaining(
      'assets/bare.scene: has no Asset Id.\nassets/user.scene: has no Asset Id.\nproject.icicle: "icicle.scene:assets/scenes/main.scene" names a file by its path',
    ),
  });
  expect(await readFile(bare, "utf8")).toBe(text);

  const given = await icicle("ids", dir);
  expect(given.code).toBe(0);
  const id = /^(\S+) assets\/bare\.scene$/m.exec(given.stdout)?.[1];
  expect(await readFile(bare, "utf8")).toBe(`id = "${id}"\n${text}`);
  expect(await readFile(user, "utf8")).toContain(`ref = "icicle.scene:${id}"`);
  expect(await readFile(join(dir, "project.icicle"), "utf8")).toContain(`"icicle.scene:${SCENE}"`);

  expect(await icicle("ids", dir, "--check")).toEqual({ code: 0, stdout: "", stderr: "" });
  expect((await icicle("ids", dir)).stdout).toBe("");
  const list = (await icicle("ids", dir, "--list")).stdout;
  expect(list).toContain(`${id} assets/bare.scene\n${SCENE} assets/scenes/main.scene\n`);
  expect(list).toContain(`\n${GAME} src/game.ts\n`);
});

test("ids leaves an Asset Id two files came with to --fix, which lets the shortest path keep it", async () => {
  await project();
  const main = join(dir, "assets", "scenes", "main.scene");
  await writeFile(join(dir, "assets", "m.scene"), await readFile(main, "utf8"));
  const unsettled = await icicle("ids", dir);
  expect(unsettled.code).toBe(1);
  expect(unsettled.stderr).toContain(`has the Asset Id "${SCENE}" that`);
  expect((await icicle("ids", dir, "--check")).stderr).toContain("several files have");
  const { code, stdout } = await icicle("ids", dir, "--fix");
  expect(code).toBe(0);
  expect(stdout).toMatch(/^\S+ assets\/scenes\/main\.scene \(a copy of assets\/m\.scene\)\n$/);
  expect((await icicle("ids", dir, "--check")).code).toBe(0);
});

test("ids takes one of its flags at a time", async () => {
  expect((await icicle("ids", dir, "--list", "--check")).code).toBe(2);
});

/** Starts `icicle serve` over HTTP in a plain Node process and resolves to its endpoint. */
async function served(...flags: string[]) {
  const target = flags[0]?.startsWith(dir) ? (flags.shift() as string) : game;
  return serving("serve", target, "--http", "127.0.0.1:0", ...flags);
}

/** Runs `icicle <args>` in a plain Node process and resolves to the endpoint it serves at. */
const serving = (...args: string[]) => servingIn({}, ...args);

/** `serving` with `env` over the test's own environment. */
async function servingIn(env: Record<string, string>, ...args: string[]) {
  const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
  // The test's own user config directory, so the user's Editor preferences are never read or written.
  const child = spawn(process.execPath, [bin, ...args], {
    env: { ...process.env, ICICLE_CONFIG_DIR: dir, ...env },
  });
  children.push(child);
  let stderr = "";
  for await (const chunk of child.stderr) {
    stderr += chunk;
    const url = /"url":"([^"]+)"/.exec(stderr)?.[1];
    if (url) return url;
  }
  throw new Error(`icicle ${args[0]} exited without serving: ${stderr}`);
}
const children: ChildProcess[] = [];
// What still runs writes into the directory being removed.
afterEach(async () => {
  for (const child of children.splice(0)) {
    const exited = once(child, "exit");
    if (child.kill()) await exited;
  }
});

test("editor --serve serves main in Edit Mode and the Editor App, whose Editor Commands write to main", async () => {
  const transforms = fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url));
  const url = await serving("editor", transforms, "--serve", "--http", "127.0.0.1:0");
  const rpc = async (endpoint: string, method: string, params = "{}") => {
    const { code, stdout } = await icicle("rpc", "--url", endpoint, method, params);
    expect(code, stdout).toBe(0);
    return JSON.parse(stdout);
  };
  expect(await rpc(url, "host.apps")).toMatchObject([
    { appId: "main", role: "game", mode: "edit" },
    { appId: "editor", role: "editor", mode: "play", game: "icicle.editor" },
  ]);
  // The Editor is only the Editor App: main carries no Editor Plugin of its own.
  const { plugins } = await rpc(url, "registry.report");
  expect(
    plugins.map((p: { name: string }) => p.name).filter((n: string) => /editor/i.test(n)),
  ).toEqual([]);
  const before = (await rpc(url, "world.hierarchy")).order.length;
  const { result } = await rpc(
    `${url}/editor`,
    "editor.run_command",
    '{"id":"entity.create-empty"}',
  );
  expect((await rpc(`${url}/editor`, "editor.state")).selection.entities).toEqual([result.sceneId]);
  expect((await rpc(url, "world.hierarchy")).order).toHaveLength(before + 1);
});

test("editor --serve without a Project serves the Editor App alone on the Start Screen, and project.open starts main in the Project and remembers it in recent.toml", async () => {
  await project();
  const url = await serving("editor", "--serve", "--http", "127.0.0.1:0");
  const rpc = async (endpoint: string, method: string, params = "{}") => {
    const { code, stdout } = await icicle("rpc", "--url", endpoint, method, params);
    expect(code, stdout).toBe(0);
    return JSON.parse(stdout);
  };
  expect(await rpc(url, "host.apps")).toMatchObject([{ appId: "editor", role: "editor" }]);
  expect(await rpc(`${url}/editor`, "editor.state")).toMatchObject({
    project: null,
    recentProjects: [],
  });
  await rpc(
    `${url}/editor`,
    "editor.run_command",
    JSON.stringify({ id: "project.open", args: { path: dir } }),
  );
  expect(await rpc(url, "host.apps")).toMatchObject([
    { appId: "editor", role: "editor" },
    { appId: "main", role: "game", mode: "edit" },
  ]);
  expect((await rpc(`${url}/editor`, "editor.state")).project).toMatchObject({ path: dir });
  // The Editor writes recent.toml without waiting for it, so it may land after the answer.
  await vi.waitFor(
    async () =>
      expect(parseToml(await readFile(join(dir, "editor", "recent.toml"), "utf8"))).toMatchObject({
        projects: [{ path: dir }],
      }),
    { timeout: 10_000 },
  );
});

test("editor --serve of a folder that is no Project starts on the Start Screen, which says so", async () => {
  const url = await serving("editor", dir, "--serve", "--http", "127.0.0.1:0");
  const { stdout } = await icicle(
    "rpc",
    "--url",
    `${url}/editor`,
    "editor.ui_tree",
    '{"root":"shell/start"}',
  );
  expect(stdout).toContain(`isn't a project.`);
});

/** Writes `text` as the Editor's settings.toml in the test's user config directory. */
async function writeSettings(text: string) {
  await mkdir(join(dir, "editor"), { recursive: true });
  await writeFile(join(dir, "editor", "settings.toml"), text);
}
const readSettings = async () =>
  parseToml(await readFile(join(dir, "editor", "settings.toml"), "utf8"));

test("editor --serve starts the Editor App in the stored appearance and writes view.theme back to settings.toml", async () => {
  await writeSettings('[appearance]\ntheme = "basalt"\ndensity = "compact"\n');
  const transforms = fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url));
  const url = await serving("editor", transforms, "--serve", "--http", "127.0.0.1:0");
  const rpc = async (method: string, params = "{}") => {
    const { code, stdout } = await icicle("rpc", "--url", `${url}/editor`, method, params);
    expect(code, stdout).toBe(0);
    return JSON.parse(stdout);
  };
  expect((await rpc("editor.state")).theme).toMatchObject({ active: "basalt", density: "compact" });
  await rpc("editor.run_command", '{"id":"view.theme","args":{"theme":"glacier-light"}}');
  expect((await rpc("editor.state")).theme.active).toBe("glacier-light");
  expect(await readSettings()).toEqual({
    appearance: { theme: "glacier-light", density: "compact" },
  });
});

test("editor --serve shows the Editor in the system's language, and view.language writes the one picked to settings.toml", async () => {
  const transforms = fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url));
  const url = await servingIn(
    { LANGUAGE: "", LC_ALL: "", LC_MESSAGES: "", LANG: "zh_CN.UTF-8" },
    "editor",
    transforms,
    "--serve",
    "--http",
    "127.0.0.1:0",
  );
  const rpc = async (method: string, params = "{}") => {
    const { code, stdout } = await icicle("rpc", "--url", `${url}/editor`, method, params);
    expect(code, stdout).toBe(0);
    return JSON.parse(stdout);
  };
  expect((await rpc("editor.state")).locale).toEqual({
    active: "zh-CN",
    preference: "system",
    available: ["en-US", "zh-CN"],
  });
  await rpc("editor.run_command", '{"id":"view.language","args":{"language":"en-US"}}');
  expect((await rpc("editor.state")).locale.active).toBe("en-US");
  expect(await readSettings()).toEqual({ appearance: { language: "en-US" } });
});

test("editor runs main in Edit Mode and the Editor App, in the Theme --theme names, a user Theme too, on the desktop Host", async () => {
  await writeSettings('[appearance]\ntheme = "glacier-light"\nuiScale = 1.5\n');
  await mkdir(join(dir, "editor", "themes"), { recursive: true });
  await writeFile(join(dir, "editor", "themes", "fjord.toml"), 'extends = "basalt"\n');
  const transforms = fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url));
  const url = await serving(
    "editor",
    transforms,
    "--headless",
    "--adapter",
    "software",
    "--theme",
    "fjord",
    "--density",
    "compact",
    "--locale",
    "en-XA",
    "--http",
    "127.0.0.1:0",
  );
  const rpc = async (endpoint: string, method: string) => {
    const { code, stdout } = await icicle("rpc", "--url", endpoint, method);
    expect(code, stdout).toBe(0);
    return JSON.parse(stdout);
  };
  expect(await rpc(url, "host.apps")).toMatchObject([
    { appId: "main", role: "game", mode: "edit" },
    { appId: "editor", role: "editor", game: "icicle.editor" },
  ]);
  // The flags win over settings.toml for this session only.
  const state = await rpc(`${url}/editor`, "editor.state");
  expect(state.theme).toMatchObject({ active: "fjord", density: "compact", uiScale: 1.5 });
  expect(state.locale).toMatchObject({ active: "en-XA", preference: "system" });
  expect(await readSettings()).toEqual({ appearance: { theme: "glacier-light", uiScale: 1.5 } });
  expect((await rpc(url, "host.window")).inputFocus).toEqual({ appId: "editor", window: "main" });
});

test("rpc sends one call to a served App and prints its result", async () => {
  const url = await served();
  const step = await icicle("rpc", "--url", url, "app.step", '{"frames":2}');
  expect(step.code).toBe(0);
  expect(JSON.parse(step.stdout)).toMatchObject({ frame: 2 });
  const info = await icicle("rpc", "--url", url, "app.info");
  expect(JSON.parse(info.stdout)).toMatchObject({ mode: "play" });

  const missing = await icicle("rpc", "--url", url, "app.stepp");
  expect(missing.code).toBe(2);
  expect(JSON.parse(missing.stdout)).toMatchObject({
    exitCode: 2,
    errors: [{ kind: "icicle.method_not_found", candidates: expect.arrayContaining(["app.step"]) }],
  });
});

test("serve --executor parallel steps to the World Hash of serve --executor single", async () => {
  const stepped = async (...flags: string[]) => {
    const url = await served(...flags);
    const report = await icicle("rpc", "--url", url, "registry.report");
    const step = await icicle("rpc", "--url", url, "app.step", '{"frames":3,"hash":true}');
    expect(step.code).toBe(0);
    return [JSON.parse(report.stdout).executor.kind, JSON.parse(step.stdout).worldHash];
  };
  const [parallel, hash] = await stepped("--executor", "parallel", "--threads", "2");
  expect(parallel).toBe("parallel");
  expect(await stepped("--executor", "single")).toEqual(["single", hash]);
});

test("serve --executor <module>#<export> builds the App on a third-party Executor that steps to the World Hash of serve --executor single", async () => {
  const stepped = async (...flags: string[]) => {
    const url = await served(...flags);
    const info = await icicle("rpc", "--url", url, "app.info");
    const step = await icicle("rpc", "--url", url, "app.step", '{"frames":3,"hash":true}');
    expect(step.code).toBe(0);
    return [JSON.parse(info.stdout).executor, JSON.parse(step.stdout).worldHash];
  };
  const [reversed, hash] = await stepped("--executor", `${executors}#Executor`);
  expect(reversed).toBe("test.reversed");
  expect(await stepped("--executor", "single")).toEqual(["single", hash]);
});

test("--threads above 1 without --executor runs the Parallel Executor on that many Task Pool Workers, and app.info says so", async () => {
  const executor = async (...flags: string[]) => {
    const info = await icicle("rpc", "--url", await served(...flags), "app.info");
    const { executor, threads } = JSON.parse(info.stdout);
    return { executor, threads };
  };
  expect(await executor("--threads", "2")).toEqual({ executor: "parallel", threads: 2 });
  expect(await executor("--threads", "1")).toEqual({ executor: "single", threads: 1 });
  expect(await executor("--threads", "2", "--executor", "single")).toEqual({
    executor: "single",
    threads: 1,
  });
});

test("a read-only serve refuses control methods", async () => {
  const url = await served("--read-only");
  const { code, stdout } = await icicle("rpc", "--url", url, "app.step");
  expect(code).toBe(3);
  expect(JSON.parse(stdout)).toMatchObject({ errors: [{ kind: "icicle.forbidden" }] });
});

test("rpc --url auto calls the App serving the Project, by its Endpoint File, until the server exits", async () => {
  await project();
  await served(dir);
  const auto = (...args: string[]) => icicle("rpc", "--url", ...args);
  const info = await auto("auto", "--project", dir, "app.info");
  expect(info.code).toBe(0);
  expect(JSON.parse(info.stdout)).toMatchObject({ mode: "play" });
  const apps = await auto("auto/main", "--project", dir, "host.apps");
  expect(JSON.parse(apps.stdout)).toMatchObject([{ appId: "main" }]);

  const server = children.at(-1) as ChildProcess;
  server.kill("SIGTERM");
  await once(server, "exit");
  const gone = await auto("auto", "--project", dir, "app.info");
  expect(gone.code).toBe(3);
  expect(JSON.parse(gone.stdout)).toMatchObject({
    errors: [{ kind: "icicle.disconnected", message: expect.stringContaining("endpoint.json") }],
  });
});

test("rpc --timeout fails with icicle.timeout when the App does not answer in time", async () => {
  const stuck = createServer(() => {});
  stuck.listen(0, "127.0.0.1");
  await once(stuck, "listening");
  onTestFinished(() => {
    stuck.closeAllConnections();
    stuck.close();
  });
  const url = `http://127.0.0.1:${(stuck.address() as AddressInfo).port}/__icicle/rpc`;
  const { code, stdout } = await icicle("rpc", "--url", url, "--timeout", "50", "app.info");
  expect(code).toBe(3);
  expect(JSON.parse(stdout)).toMatchObject({ errors: [{ kind: "icicle.timeout" }] });
});

test("serve exits by the run's rules when the App cannot start", async () => {
  const { code, stdout } = await icicle("serve", join(dir, "nope.ts"), "--http", "127.0.0.1:0");
  expect(code).toBe(2);
  expect(JSON.parse(stdout)).toMatchObject({ errors: [{ kind: "icicle.invalid_input" }] });
});

test("rpc --url reports icicle.disconnected (exit 3) when the endpoint is unreachable", async () => {
  const { code, stdout } = await icicle(
    "rpc",
    "--url",
    "http://127.0.0.1:1/__icicle/rpc",
    "app.info",
  );
  expect(code).toBe(3);
  expect(JSON.parse(stdout)).toMatchObject({
    ok: false,
    exitCode: 3,
    errors: [
      {
        kind: "icicle.disconnected",
        message: expect.stringContaining("http://127.0.0.1:1/__icicle/rpc"),
      },
    ],
  });
});

test("rpc --url preserves non-2xx Relay JSON-RPC errors such as 404 unknown_name with candidates", async () => {
  const url = await served();
  const { code, stdout } = await icicle("rpc", "--url", `${url}/missing`, "app.info");
  expect(code).toBe(3);
  expect(JSON.parse(stdout)).toMatchObject({
    ok: false,
    exitCode: 3,
    errors: [{ kind: "icicle.unknown_name", candidates: ["main"] }],
  });
});

test.each([
  [["schema"], /Game/],
  [["rpc"], /method/],
  [["rpc", "app.info", "{"], /params/],
  [["serve", game, "--http", "nowhere"], /nowhere/],
  [["serve", game, "--http", "0.0.0.0:0"], /only this machine/],
  [["run", game, "--frams", "2"], /--frams/],
  [["run", game, "--frames", "two"], /--frames/],
  [["desktop", game, "--adapter", "quantum"], /--adapter/],
  [["editor", "--ui-scale", "3"], /--ui-scale/],
  [["jump"], /jump/],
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

describe("a Task Pool Worker whose thread ends", () => {
  /** Writes a Game in `dir`: the faults fixture, whose TaskFault Entities go wrong on a Task Pool Worker. */
  async function faultsGame() {
    const faults = fileURLToPath(
      new URL("../../host-node/src/fixtures/faults.ts", import.meta.url),
    );
    const path = join(dir, "faults.ts");
    await writeFile(path, `export { FaultsPlugin as default } from ${JSON.stringify(faults)};\n`);
    return path;
  }
  const spawnFault = (frame: number, kind: number) => ({
    frame,
    call: "world.spawn_entity",
    params: { components: { "faults.TaskFault": { kind } } },
  });
  const at = String.raw`\(at file:\S*faults\.ts:\d+:\d+\)`;

  /** Runs the CLI in a plain Node process, killed after 15 s so that a hang fails the test. */
  async function icicleProcess(...args: string[]) {
    const bin = fileURLToPath(new URL("./bin.ts", import.meta.url));
    const child = spawn(process.execPath, [bin, ...args], { timeout: 15_000 });
    let stdout = "";
    child.stdout.on("data", (chunk) => {
      stdout += chunk;
    });
    const [code] = await once(child, "exit");
    return { code, stdout };
  }

  test("run exits 3 with a Run Result naming the System, the Worker and the unhandled rejection that ended it", {
    timeout: 20_000,
  }, async () => {
    const script = join(dir, "faults.run");
    // FaultKind.reject, then FaultKind.nothing every frame: Node ends the Worker a task or two
    // later, and the next Step needs it.
    const steps = [spawnFault(0, 1), ...[1, 2, 3, 4, 5, 6, 7, 8, 9].map((f) => spawnFault(f, 5))];
    await writeFile(script, tomlText({ format: "icicle.run@1", steps }));
    const args = ["--script", script, "--frames", "10", "--executor", "parallel", "--threads", "1"];
    const { code, stdout } = await icicleProcess("run", await faultsGame(), ...args);
    expect(code).toBe(3);
    const result = JSON.parse(stdout);
    expect(result).toMatchObject({ exitCode: 3, errors: [{ kind: "icicle.runtime_error" }] });
    expect(result.frames).toBeLessThan(10);
    expect(result.errors[0].message).toMatch(
      new RegExp(
        `^System "faults\\.task" failed: Task Pool Worker 1 died: Unhandled rejection: rejected on a Task Pool Worker ${at}$`,
      ),
    );
  });

  test("run exits 3 naming the System and the Worker when the Worker's thread exits during the System", {
    timeout: 20_000,
  }, async () => {
    const script = join(dir, "faults.run");
    // FaultKind.exit.
    await writeFile(script, tomlText({ format: "icicle.run@1", steps: [spawnFault(0, 4)] }));
    const args = ["--script", script, "--frames", "1", "--executor", "parallel", "--threads", "1"];
    const { code, stdout } = await icicleProcess("run", await faultsGame(), ...args);
    expect(code).toBe(3);
    expect(JSON.parse(stdout)).toMatchObject({
      exitCode: 3,
      frames: 0,
      errors: [
        {
          kind: "icicle.runtime_error",
          message:
            'System "faults.task" failed: Task Pool Worker 1 died: its thread exited with code 1',
        },
      ],
    });
  });

  test("serve logs the uncaught error that ended a Worker, naming it, then pauses at the Step that needs it, naming the System", {
    timeout: 20_000,
  }, async () => {
    const url = await served(await faultsGame(), "--executor", "parallel", "--threads", "1");
    // biome-ignore lint/suspicious/noExplicitAny: each call knows the result it asked for.
    const rpc = async (method: string, params: object = {}): Promise<any> =>
      JSON.parse((await icicle("rpc", "--url", url, method, JSON.stringify(params))).stdout);
    const lastLogged = async () =>
      (await rpc("log.read", { level: "error", source: "host" })).records.at(-1)?.msg;
    const main = async () => (await rpc("host.apps"))[0];

    await rpc("world.spawn_entity", { components: { "faults.TaskFault": { kind: 0 } } });
    await rpc("app.resume");
    const uncaught = new RegExp(
      `^Task Pool Worker 1: Uncaught Error: thrown later on a Task Pool Worker ${at}$`,
    );
    await expect.poll(lastLogged).toMatch(uncaught);
    expect(await main()).toMatchObject({
      status: "running",
      lastError: expect.stringMatching(uncaught),
    });

    await rpc("world.spawn_entity", { components: { "faults.TaskFault": { kind: 2 } } });
    const paused = new RegExp(
      `^The Driver paused: a Step failed: System "faults\\.task" failed: Task Pool Worker 1 died: Uncaught Error: thrown later on a Task Pool Worker ${at}$`,
    );
    await expect.poll(lastLogged).toMatch(paused);
    expect(await main()).toMatchObject({
      status: "paused",
      lastError: expect.stringMatching(paused),
    });
  });
});

describe("desktop command", () => {
  test("runs a Game on the native desktop Host in headless mode with bounded frames", async () => {
    const { code, stdout } = await icicle(
      "desktop",
      game,
      "--headless",
      "--adapter",
      "software",
      "--upscaler",
      "auto",
      "--frames",
      "3",
      "--dt",
      "1/60",
    );
    expect(code).toBe(0);
    const parsed = JSON.parse(stdout);
    expect(parsed).toMatchObject({
      ok: true,
      host: "desktop",
      adapter: "software",
      frames: 3,
      upscalerPreference: "auto",
    });
    expect(parsed.probe.upscalers.backends.length).toBeGreaterThanOrEqual(5);
  });

  test("rejects an explicitly requested unavailable native upscaler without silent fallback", async () => {
    const unavailable = await icicle(
      "desktop",
      game,
      "--headless",
      "--adapter",
      "software",
      "--upscaler",
      "metalfx",
      "--frames",
      "1",
    );
    expect(unavailable.code).not.toBe(0);
    const err = JSON.parse(unavailable.stdout) as {
      ok: boolean;
      errors: { kind: string; message: string; path?: string }[];
    };
    expect(err.ok).toBe(false);
    expect(err.errors[0]?.kind).toBe("icicle.bad_state");
    expect(err.errors[0]?.path).toBe("upscaler");
    expect(err.errors[0]?.message).toContain("metalfx");
    expect(err.errors[0]?.message).toContain("wgsl-fsr");
  });

  test("editor hands the native window's flags on", async () => {
    const { code, stdout } = await icicle(
      ...["editor", game, "--headless", "--adapter", "software"],
      ...["--upscaler", "metalfx", "--frames", "1"],
    );
    expect(code).not.toBe(0);
    expect(JSON.parse(stdout).errors).toMatchObject([
      { kind: "icicle.bad_state", path: "upscaler", message: expect.stringContaining("metalfx") },
    ]);
  });
});

test.each([
  ["run", "--adapter software|hardware", "--expect-hash <hash>"],
  ["serve", "--adapter software|hardware", "--stdio"],
  ["rpc", "--timeout <ms>"],
  ["schema", "--without <plugin> ..."],
  ["diff"],
  ["bake", "--out <dir>"],
  ["publish", "--target <desktop|web>", "--out <dir>", "--name <name>", "--no-bake"],
  ["new", "--template <name>"],
  ["desktop", "--adapter software|hardware", "--threads <n>", "--upscaler <upscaler>"],
  ["editor", "--adapter software|hardware", "--theme <id>", "--serve", "Wayland"],
  ["editor-shot", "--ui-scale <factor>"],
  ["theme", "--json"],
])("%s --help prints its usage on stdout and starts nothing", async (command, ...flags) => {
  const { code, stdout, stderr } = await icicle(command, "--help");
  expect(code).toBe(0);
  expect(stdout).toContain(`Usage: icicle ${command}`);
  for (const flag of flags) expect(stdout).toContain(flag);
  expect(stdout).toMatch(/[^\n]\n$/);
  expect(stderr).toBe("");
  expect((await icicle("--help")).stdout).toContain(`icicle ${command} `);
});

test("editor --serve takes the GPU and the Theme", async () => {
  const transforms = fileURLToPath(new URL("./test/game-transforms.ts", import.meta.url));
  const url = await serving(
    ...["editor", transforms, "--serve", "--http", "127.0.0.1:0"],
    ...["--adapter", "software", "--theme", "basalt", "--threads", "2"],
  );
  const call = async (endpoint: string, method: string) =>
    JSON.parse((await icicle("rpc", "--url", endpoint, method)).stdout);
  expect((await call(`${url}/editor`, "editor.state")).theme).toMatchObject({ active: "basalt" });
  expect(await call(url, "host.apps")).toMatchObject([
    { appId: "main", executor: "parallel" },
    { appId: "editor", executor: "single" },
  ]);
});

test("desktop runs its Game on the Executor the flags pick", async () => {
  const url = await serving(
    ...["desktop", game, "--headless", "--adapter", "software", "--threads", "2"],
    ...["--http", "127.0.0.1:0"],
  );
  const { stdout } = await icicle("rpc", "--url", url, "app.info");
  expect(JSON.parse(stdout)).toMatchObject({ executor: "parallel", threads: 2 });
});

test("run, like serve and the Editor, reads --scene from the Project root", async () => {
  await project();
  const { code, stdout } = await icicle(
    ...["run", dir, "--frames", "0", "--scene", "assets/scenes/main.scene"],
  );
  expect(code, stdout).toBe(0);
});

test("editor-shot --help names every state it can shoot and no --legacy", async () => {
  const { stdout } = await icicle("editor-shot", "--help");
  expect(stdout).toContain("Usage: icicle editor-shot <projectDir> | --demo --out <dir>");
  expect(stdout).toContain(
    "one of default, selected, hover, tooltip, focus, palette, console, toast, animate, vfx, vfx-graph, menu, menu-scroll, palette-assets, palette-help, layout-pick, drag, drag-row, start, fields, timeline, material, theme-editor, play, settings, keymap, settings-viewport, field-menu, assets, code, prototype, console-editor, play-viewport",
  );
  expect(stdout).not.toContain("--legacy");
});

test("editor-shot refuses an unknown state before it renders anything, naming the ones it knows", async () => {
  const { code, stdout } = await icicle(
    "editor-shot",
    "--demo",
    "--out",
    dir,
    "--state",
    "default,dragging",
  );
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors[0].message).toMatch(
    /^Unknown editor state "dragging"; use default, selected, hover, tooltip, focus, palette, console, toast, animate, vfx, vfx-graph, menu, menu-scroll, palette-assets, palette-help, layout-pick, drag, drag-row, start, fields, timeline, material, theme-editor, play, settings, keymap, settings-viewport, field-menu, assets, code, prototype, console-editor, play-viewport\./,
  );
  expect(await readdir(dir)).toEqual([]);
});

test("editor-shot shoots only the Editor App: --legacy is no option", async () => {
  const { code, stdout } = await icicle("editor-shot", "--demo", "--out", dir, "--legacy");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors[0].message).toMatch(/Unknown option '--legacy'/);
  expect(await readdir(dir)).toEqual([]);
});

test("editor-shot refuses a locale the Editor does not have before it renders anything", async () => {
  const unknown = await icicle("editor-shot", "--demo", "--out", dir, "--locale", "zh-CN,zh-TW");
  expect(unknown.code).toBe(2);
  expect(JSON.parse(unknown.stdout).errors[0].message).toMatch(
    /^--locale takes all or Editor locales \(en-US, zh-CN, en-XA\), not "zh-TW"\./,
  );
  expect(await readdir(dir)).toEqual([]);
});

test("editor-shot refuses an unknown theme before it renders anything, naming the built-in and user ones", async () => {
  vi.stubEnv("ICICLE_CONFIG_DIR", dir);
  onTestFinished(() => void vi.unstubAllEnvs());
  await mkdir(join(dir, "editor", "themes"), { recursive: true });
  await writeFile(join(dir, "editor", "themes", "fjord.toml"), 'extends = "basalt"\n');
  const out = join(dir, "out");
  await mkdir(out);
  const { code, stdout } = await icicle(
    "editor-shot",
    "--demo",
    "--out",
    out,
    "--theme",
    "fjord,dark",
  );
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors[0].message).toMatch(
    /^--theme takes all or theme ids \(glacier, glacier-light, basalt, glacier-contrast, fjord\), not "dark"\./,
  );
  expect(await readdir(out)).toEqual([]);
});

test.each([
  [["--out", "out"], "Name one Project directory or --demo."],
  [["--demo"], "Name the output directory with --out."],
  [["--demo", "--out", "out", "--scale", "1,3"], '--scale must be a number in [0.75, 2], not "3".'],
])("editor-shot %j exits 2 before it renders anything", async (args, message) => {
  const { code, stdout } = await icicle("editor-shot", ...args);
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors[0].message).toBe(message);
});

describe("theme", () => {
  /** Writes `themes/<id>.toml` in the test's user config directory, which the CLI reads. */
  async function writeTheme(id: string, text: string) {
    await mkdir(join(dir, "editor", "themes"), { recursive: true });
    const path = join(dir, "editor", "themes", `${id}.toml`);
    await writeFile(path, text);
    return path;
  }
  beforeEach(() => {
    vi.stubEnv("ICICLE_CONFIG_DIR", dir);
  });
  afterEach(() => {
    vi.unstubAllEnvs();
  });

  test("theme list prints the built-in Themes and the user's with their status, and --json their diagnostics", async () => {
    await writeTheme("fjord", 'extends = "glacier"\nname = "Fjord"\n');
    await writeTheme("bad", "mode =");
    const text = await icicle("theme", "list");
    expect(text.code).toBe(0);
    expect(text.stdout.trimEnd().split("\n")).toEqual([
      "glacier           ok      builtin  Glacier",
      "glacier-light     ok      builtin  Glacier Light",
      "basalt            ok      builtin  Basalt",
      "glacier-contrast  ok      builtin  Glacier High Contrast",
      "bad               broken  user     bad",
      "fjord             ok      user     Fjord",
    ]);

    const { code, stdout } = await icicle("theme", "list", "--json");
    expect(code).toBe(0);
    const { themes } = JSON.parse(stdout);
    expect(themes.find((t: { id: string }) => t.id === "bad")).toMatchObject({
      source: "user",
      path: join(dir, "editor", "themes", "bad.toml"),
      status: "broken",
      diagnostics: [{ severity: "error", code: "syntax", path: "" }],
    });
  });

  test("theme check prints a Theme's diagnostics and its contrast report, failures first, and exits 1 when it is broken", async () => {
    const murky = await writeTheme(
      "murky",
      'extends = "glacier"\nsparkle = 1\n[colors]\n"text.primary" = "#303438"\n',
    );
    const { code, stdout } = await icicle("theme", "check", "murky");
    expect(code).toBe(0);
    const lines = stdout.trimEnd().split("\n");
    expect(lines[0]).toBe(`murky: warnings · ${murky}`);
    expect(lines[1]).toBe("warning sparkle: Unknown key “sparkle”, ignored.");
    expect(lines).toContain("FAIL  1.36:1 < 7:1    text.primary on surface.panel");
    expect(lines).toContain("pass  6.55:1 ≥ 3:1    accent.base on surface.panel");
    const report = lines.filter((l) => /^(pass|FAIL) /.test(l));
    expect(report.findIndex((l) => l.startsWith("pass"))).toBeGreaterThan(
      report.findLastIndex((l) => l.startsWith("FAIL")),
    );

    const json = await icicle("theme", "check", "glacier", "--json");
    expect(JSON.parse(json.stdout)).toMatchObject({
      id: "glacier",
      status: "ok",
      tokens: { "surface.panel": "#181c20ff" },
    });

    const elsewhere = join(dir, "dusk.toml");
    await writeFile(elsewhere, 'extends = "nowhere"\n');
    const broken = await icicle("theme", "check", elsewhere);
    expect(broken.code).toBe(1);
    expect(broken.stdout.trimEnd().split("\n")).toEqual([
      `dusk: broken · ${elsewhere}`,
      "error extends: There's no theme “nowhere” to extend.",
    ]);

    const unknown = await icicle("theme", "check", "neon");
    expect(unknown.code).toBe(2);
    expect(JSON.parse(unknown.stdout).errors[0].message).toMatch(/^No Theme "neon"/);
  });
});

test("publish builds a Web bundle via CLI and prints structured JSON", async () => {
  const dir = await mkdtemp(join(tmpdir(), "icicle-cli-publish-"));
  const project = join(dir, "demo");
  const out = join(dir, "out");
  expect((await icicle("new", project, "--template", "3d")).code).toBe(0);

  const { code, stdout } = await icicle(
    "publish",
    project,
    "--target",
    "web",
    "--out",
    out,
    "--name",
    "demo-web-app",
  );
  expect(code).toBe(0);
  const result = JSON.parse(stdout);
  expect(result).toMatchObject({
    ok: true,
    target: "web",
    outputDir: join(out, "demo-web-app-web"),
    entry: join(out, "demo-web-app-web", "index.html"),
  });
  expect(result.bakedAssets).toBeGreaterThan(0);
  expect(await readFile(result.entry, "utf8")).toContain("<title>demo-web-app</title>");
}, 120_000);

test("publish rejects an unknown target with usage error", async () => {
  const { code, stdout } = await icicle("publish", ".", "--target", "mobile");
  expect(code).toBe(2);
  expect(JSON.parse(stdout).errors[0].message).toContain("use desktop or web");
});

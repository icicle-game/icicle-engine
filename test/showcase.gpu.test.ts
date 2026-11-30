/**
 * The walking skeleton's acceptance on `examples/showcase`, driven the way an agent drives it:
 * only through the `icicle` CLI and the Inspection Protocol, each call a separate process.
 */
import { type ChildProcess, spawn } from "node:child_process";
import { mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import type { Nullable, Optional } from "@icicle-engine/core";
import { afterAll, beforeAll, expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));
const bin = join(root, "packages/cli/src/bin.ts");
const project = "examples/showcase";

/** Runs `icicle <args>` from the repository root, as `pnpm icicle` does, and parses its stdout. */
// biome-ignore lint/suspicious/noExplicitAny: the CLI prints untyped JSON.
async function icicle(...args: string[]): Promise<{ code: Nullable<number>; out: any }> {
  const child = spawn(process.execPath, [bin, ...args], { cwd: root });
  let stdout = "";
  child.stdout.on("data", (chunk) => (stdout += chunk));
  child.stderr.resume();
  const code = await new Promise<Nullable<number>>((resolve) => child.on("close", resolve));
  return { code, out: JSON.parse(stdout) };
}

let dir: string;
let serving: Optional<ChildProcess>;
beforeAll(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-showcase-"));
});
afterAll(async () => {
  serving?.kill();
  await rm(dir, { recursive: true, force: true });
});

test("1. icicle schema describes the showcase's Components and Scene without a GPU", async () => {
  const { code, out } = await icicle("schema", `${project}/src/game.ts`);
  expect(code).toBe(0);
  expect(Object.keys(out.registry.components)).toEqual(
    expect.arrayContaining(["showcase.Spin", "icicle.RigidBody", "icicle.Sprite", "icicle.Camera"]),
  );
  expect(out.scene).toMatchObject({ type: "object", required: expect.arrayContaining(["format"]) });
});

test("2. a mistyped field in the Scene exits 2 with its path and a hint", async () => {
  const scene = await readFile(join(root, project, "assets/scenes/main.scene.toml"), "utf8");
  const broken = join(dir, "main.scene.toml");
  await writeFile(broken, scene.replace("speed = 0.8", "sped = 0.8"));
  const { code, out } = await icicle("run", project, "--scene", broken, "--frames", "0");
  expect(code).toBe(2);
  expect(out.errors).toEqual([
    expect.objectContaining({
      kind: "icicle.invalid_scene",
      path: "entities[3].components.showcase.Spin.sped",
      hint: expect.stringContaining("speed"),
    }),
  ]);
});

/** Step 3's command; step 4 adds executor flags to it. */
const run = (...flags: string[]) =>
  icicle(
    ...["run", project, "--seed", "7", "--frames", "120", "--shot", "1:start", "--shot", "120:end"],
    ...["--golden", `${project}/__golden__`, "--script", `${project}/checks.run.toml`],
    ...["--save", ".icicle/out/end.scene.toml", ...flags],
  );
let worldHash: string;

test("3. 120 frames on the Parallel Executor pass every check and match the Golden Images", async () => {
  const { code, out } = await run("--executor", "parallel");
  expect(out.errors).toEqual([]);
  expect(out.expects).toEqual([0, 2, 3, 4].map((index) => ({ index, ok: true })));
  expect(code).toBe(0);
  expect(out.worldHash).toMatch(/^[0-9a-f]{16}$/);
  worldHash = out.worldHash;
  expect(out.shots.map((s: { name: string }) => s.name)).toEqual(["start", "end"]);
  for (const shot of out.shots) {
    expect(shot.likelyBlank).toBe(false);
    // No shader failed to compile.
    expect(shot).not.toHaveProperty("failedPipelines");
    expect(shot.golden.status).toMatch(/^(match|updated)$/);
  }
  await expect(stat(join(root, ".icicle/out/end.scene.toml"))).resolves.toBeTruthy();
}, 60_000);

test("the checks pass without a shot to wait for the pipelines", async () => {
  const { code, out } = await icicle("run", project, "--script", `${project}/checks.run.toml`);
  expect(out.expects.filter((e: { ok: boolean }) => !e.ok)).toEqual([]);
  expect(code).toBe(0);
}, 60_000);

test("4. the Single-Thread Executor and Task Pools of 1 and 4 reach the same World Hash", async () => {
  const runs = await Promise.all([
    run("--executor", "single"),
    run("--executor", "parallel", "--threads", "1"),
    run("--executor", "parallel", "--threads", "4"),
  ]);
  expect(runs.map((r) => [r.code, r.out.worldHash, r.out.errors])).toEqual([
    [0, worldHash, []],
    [0, worldHash, []],
    [0, worldHash, []],
  ]);
}, 60_000);

test("5. the saved end Scene loads back to the same World Hash", async () => {
  const { code, out } = await icicle(
    ...["run", project, "--scene", join(root, ".icicle/out/end.scene.toml"), "--frames", "0"],
  );
  expect(code).toBe(0);
  expect(out.worldHash).toBe(worldHash);
}, 60_000);

test("9. world.apply switches the dancer's Player slot; its pose, shots and World Hash agree on 1 and 4 Task Pool threads", async () => {
  const dance = (threads: string) =>
    icicle(
      ...["run", project, "--seed", "7", "--script", `${project}/dance.run.toml`],
      ...["--shot", "30:dance-sway", "--shot", "45:dance-hop", "--golden", `${project}/__golden__`],
      ...["--executor", "parallel", "--threads", threads, "--hash-every", "15"],
    );
  const [one, four] = await Promise.all([dance("1"), dance("4")]);
  expect(one.out.errors).toEqual([]);
  expect(one.out.expects).toEqual([0, 1, 3, 4].map((index) => ({ index, ok: true })));
  expect(one.code).toBe(0);
  expect(one.out.shots.map((s: { name: string }) => s.name)).toEqual(["dance-sway", "dance-hop"]);
  for (const shot of one.out.shots) {
    expect(shot).not.toHaveProperty("failedPipelines");
    expect(shot.golden.status).toMatch(/^(match|updated)$/);
  }
  expect(one.out.hashes.map((h: { frame: number }) => h.frame)).toEqual([0, 15, 30, 45]);
  expect([four.code, four.out.threads, four.out.hashes]).toEqual([0, 4, one.out.hashes]);
  for (const shot of four.out.shots) expect(shot.golden.status).toBe("match");
}, 60_000);

/** Starts `icicle serve` over HTTP and resolves to its endpoint. */
async function serve(...flags: string[]): Promise<string> {
  serving?.kill();
  serving = spawn(process.execPath, [bin, "serve", project, "--http", "127.0.0.1:0", ...flags], {
    cwd: root,
  });
  let stderr = "";
  for await (const chunk of serving.stderr ?? []) {
    stderr += chunk;
    const url = /"url":"([^"]+)"/.exec(stderr)?.[1];
    if (url) return url;
  }
  throw new Error(`icicle serve exited without serving: ${stderr}`);
}

test("6. a served Edit App spawns a probe, renders, picks it and undoes it back to its World Hash", async () => {
  const url = await serve("--mode", "edit", "--executor", "parallel");
  const rpc = async (method: string, params: object = {}) => {
    const { code, out } = await icicle("rpc", "--url", url, method, JSON.stringify(params));
    expect([method, code]).toEqual([method, 0]);
    return out;
  };
  const { methods } = await rpc("rpc.discover");
  expect(methods.map((m: { name: string }) => m.name)).toEqual(
    expect.arrayContaining(["world.spawn_entity", "app.step", "render.screenshot", "render.pick"]),
  );
  expect(methods.every((m: { result: { schema: object } }) => m.result.schema)).toBe(true);
  const before = await rpc("world.hash");

  // Halfway along the Camera's line of sight to (0, 0.8, 0), so it covers the middle pixel.
  const mesh = "icicle.mesh:assets/models/props.glb#mesh/Box";
  const probe = await rpc("world.spawn_entity", {
    sceneId: "probe",
    components: {
      "icicle.MeshRenderer": { mesh },
      "icicle.Transform": { translation: [0, 1.76, 3], scale: [0.5, 0.5, 0.5] },
    },
  });
  // A load takes effect in a Step, and app.step does not wait for it: step until the mesh is there.
  while ((await rpc("asset.info", { ref: mesh })).state !== "ready") {
    await rpc("app.step", { frames: 1 });
  }
  await rpc("app.step", { frames: 10 });
  const shot = await rpc("render.screenshot", { name: "probe" });
  expect(shot).toMatchObject({ path: ".icicle/out/probe.png", likelyBlank: false });
  await expect(stat(join(root, project, shot.path))).resolves.toBeTruthy();
  expect(await rpc("render.pick", { x: 160, y: 90 })).toMatchObject({ sceneId: "probe" });

  await rpc("world.apply", { ops: probe.inverse });
  expect((await rpc("world.hash")).hash).toBe(before.hash);
}, 60_000);

test("8. world.get_components on an unknown Scene Id fails with icicle.no_entity and candidates", async () => {
  const url = await serve();
  const get = (entity: string) =>
    icicle("rpc", "--url", url, "world.get_components", JSON.stringify({ entity }));
  const nope = await get("nope");
  expect(nope.out.errors).toEqual([
    expect.objectContaining({ code: -32002, kind: "icicle.no_entity", candidates: [] }),
  ]);
  const near = await get("crate");
  expect(near.out.errors).toEqual([
    expect.objectContaining({
      code: -32002,
      kind: "icicle.no_entity",
      candidates: ["crate-0", "crate-1", "crate-2"],
    }),
  ]);
}, 60_000);

import { execFile } from "node:child_process";
import { cp, mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { afterEach, beforeEach, expect, test } from "vitest";

const root = fileURLToPath(new URL("..", import.meta.url));
const hooks = join(root, "packages/host-node/src/engine-hooks.ts");
const bin = join(root, "packages/cli/src/bin.ts");
const gpu = process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

let dir: string;
beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-template-"));
});
afterEach(async () => {
  await rm(dir, { recursive: true, force: true });
});

/** The Run Result of `icicle run` on the Bundled Engine through the resolve hooks, as the Editor runs it. */
async function run(...args: string[]) {
  const { stdout } = await promisify(execFile)(
    process.execPath,
    ["--import", hooks, bin, "run", ...args],
    { cwd: dir },
  ).catch((e: { stdout: string }) => e);
  return JSON.parse(stdout);
}

test.each(["3d", "2d"])(
  "the %s Project Template, copied outside the repository, draws its start Scene and saves it as the text it ships",
  {
    timeout: 120_000,
  },
  async (template) => {
    const project = join(dir, "game");
    await cp(join(root, "templates", template), project, { recursive: true });

    const drawn = await run(project, "--adapter", gpu, "--frames", "30", "--shot", "30:end");
    expect(drawn).toMatchObject({ ok: true, errors: [], frames: 30 });
    expect(drawn.shots).toMatchObject([{ name: "end", likelyBlank: false }]);

    const saved = join(dir, "saved.scene.toml");
    expect(await run(project, "--frames", "0", "--save", saved)).toMatchObject({ ok: true });
    const scene = join(project, "assets/scenes/main.scene.toml");
    // The saved copy is another file, so it lacks the Scene's Asset Id.
    expect(await readFile(saved, "utf8")).toBe(
      (await readFile(scene, "utf8")).replace(/^id = "\w+"\n/, ""),
    );
  },
);

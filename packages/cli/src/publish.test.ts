import { cp, mkdtemp, readdir, readFile, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { expect, test } from "vitest";
import { publishProject, publishWeb } from "./publish.ts";

const template3d = fileURLToPath(new URL("../../../templates/3d", import.meta.url));
const scratch = () => mkdtemp(join(tmpdir(), "icicle-publish-"));

test("publishWeb builds a standalone template Project without index.html into a self-contained static bundle with Baked Data", async () => {
  const dir = await scratch();
  const projectDir = join(dir, "my-game");
  await cp(template3d, projectDir, { recursive: true });
  const outDir = join(dir, "release");

  const result = await publishWeb({ projectDir, outDir, name: "space-demo" });
  expect(result.target).toBe("web");
  expect(result.outputDir).toBe(join(outDir, "space-demo-web"));
  expect(result.entry).toBe(join(result.outputDir, "index.html"));
  expect(result.bakedAssets).toBeGreaterThan(0);

  // Source project stays clean.
  const sourceEntries = await readdir(projectDir);
  expect(sourceEntries).not.toContain("index.html");
  expect(sourceEntries).not.toContain("baked");

  const html = await readFile(result.entry, "utf8");
  expect(html).toContain("<title>space-demo</title>");
  expect(html).toContain("<canvas");
  expect(html).toContain("./assets/");

  const manifest = JSON.parse(
    await readFile(join(result.outputDir, "baked", "manifest.json"), "utf8"),
  );
  expect(typeof manifest.game).toBe("string");
  expect(manifest.game.length).toBeGreaterThan(0);
  expect(Object.keys(manifest.assets).length).toBe(result.bakedAssets);
  expect(await readFile(join(result.outputDir, "project.icicle"), "utf8")).toContain(
    "icicle.project@",
  );
}, 120_000);

test("publishWeb uses the Project's own index.html when present", async () => {
  const dir = await scratch();
  const projectDir = join(dir, "custom-web");
  await cp(template3d, projectDir, { recursive: true });
  await writeFile(
    join(projectDir, "index.html"),
    `<!doctype html>
<html>
  <head><meta charset="utf-8" /><title>Custom Page Title</title></head>
  <body><canvas id="c"></canvas><script type="module" src="./main.ts"></script></body>
</html>
`,
  );
  await writeFile(
    join(projectDir, "main.ts"),
    `import { openProject } from "@icicle-engine/host-browser";
void openProject();
`,
  );

  const result = await publishProject({
    projectDir,
    target: "web",
    outDir: join(dir, "out"),
    name: "custom-web",
  });
  const html = await readFile(result.entry, "utf8");
  expect(html).toContain("<title>Custom Page Title</title>");
  expect(result.bakedAssets).toBeGreaterThan(0);
}, 120_000);

test("publishWeb rejects broken asset references and cleans up partial output", async () => {
  const dir = await scratch();
  const projectDir = join(dir, "broken");
  await cp(template3d, projectDir, { recursive: true });
  const sceneFile = join(projectDir, "assets", "scenes", "main.scene");
  await writeFile(
    sceneFile,
    (await readFile(sceneFile, "utf8")).replace("w97938tygd", "missing999"),
  );

  const outDir = join(dir, "out-broken");
  await expect(publishWeb({ projectDir, outDir, name: "broken" })).rejects.toThrow(/missing999/);
  await expect(readdir(outDir)).rejects.toThrow();
}, 120_000);

test("publishProject rejects a directory that is not a Project", async () => {
  const dir = await scratch();
  await expect(
    publishProject({ projectDir: dir, target: "web", outDir: join(dir, "out") }),
  ).rejects.toThrow(/Project Manifest|not a Project/);
});

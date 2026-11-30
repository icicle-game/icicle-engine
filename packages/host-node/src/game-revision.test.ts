import { execFile } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { promisify } from "node:util";
import { expect, onTestFinished, test } from "vitest";

const here = (file: string) => new URL(file, import.meta.url).href;

/** Runs on Node's own module loader: rebuilds the Project at argv[2] after its sources change. */
const script = `
import { rm, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { createInspectionClient } from "@icicle-engine/core";
const { createAppHost } = await import(${JSON.stringify(here("./app-host.ts"))});
const [root, executor] = process.argv.slice(2);
const host = await createAppHost({ game: root, executor, workers: 1, paused: true });
const call = createInspectionClient(host.connect("main")).call;
const write = (file, text) => writeFile(join(root, file), text);
async function step() {
  await call("app.step");
  const { components } = await call("world.get_components", { entity: "box" });
  const { hits } = await call("acme.peek");
  return { ...components["acme.Box"], hits };
}
const changes = async () => (await call("host.apps"))[0].codeChanges ?? 0;
/** The count of code changes once it is not \`was\` any more. */
async function changed(was) {
  while ((await changes()) === was) await new Promise((resolve) => setTimeout(resolve, 20));
  return changes();
}
await call("world.spawn_entity", { components: { "acme.Box": { n: 0, level: 0 } }, sceneId: "box" });
const seen = [await step()];
await write("src/tuning/speed.ts", "export const speed: number = 10;\\n");
await write("src/level.json", '{ "level": 7 }\\n');
seen.push(await changed(0));
await call("host.rebuild_app", { appId: "main" });
seen.push(await changes(), await step());
await write("src/tuning/speed.ts", 'export { speed } from "./late.ts";\\n');
seen.push(await changed(0));
const error = await call("host.rebuild_app", { appId: "main" }).catch((e) => e.kind);
seen.push(error, await step());
await write("src/tuning/late.ts", "export const speed: number =;\\n");
seen.push(await changed(1));
await write("src/tuning/late.ts", "export const speed: number = 100;\\n");
seen.push(await changed(2));
await call("host.rebuild_app", { appId: "main" });
seen.push(await step());
await rm(join(root, "src/level.json"));
seen.push(await changed(0));
console.log(JSON.stringify(seen));
await host.close();
`;

const files = {
  "project.icicle":
    'format = "icicle.project@2"\ngame = "icicle.script:src/game.ts"\nassets = "assets"\ncode = "src"\n',
  "src/game.ts": `
import { appendFileSync } from "node:fs";
import { isMainThread } from "node:worker_threads";
import { defineComponent, defineMethod, definePlugin, defineSystem, u32, query, schema, Update, write } from "@icicle-engine/core";
import { hit } from "acme";
import level from "./level.json" with { type: "json" };
import { speed } from "./tuning/index.ts";
const Box = defineComponent("acme.Box", { n: u32, level: u32 });
const hits = hit();
if (!isMainThread) appendFileSync(new URL("../workers.txt", import.meta.url), speed + "\\n");
export default definePlugin({
  name: "acme",
  register: [
    Box,
    defineMethod({
      id: "acme.peek", summary: "How often the package acme was loaded or used.", effect: "read",
      params: schema.empty(), result: schema.object({ hits: schema.integer() }), handle: () => ({ hits }),
    }),
  ],
  build(app) {
    app.addSystems(Update, [defineSystem({
      id: "acme.grow",
      params: { boxes: query([write(Box)]) },
      run: ({ boxes }) => boxes.forEach((box) => { box.n += speed; box.level = level.level; }),
    })]);
  },
});
`,
  "workers.txt": "",
  "src/level.json": '{ "level": 3 }\n',
  "src/tuning/index.ts": 'export * from "./speed.ts";\nexport * as game from "../game.ts";\n',
  "src/tuning/speed.ts": "export const speed: number = 1;\n",
  "node_modules/acme/package.json": '{ "name": "acme", "type": "module", "exports": "./index.js" }',
  "node_modules/acme/index.js": "let hits = 0;\nexport const hit = () => ++hits;\n",
};

test.each(["single", "parallel"])(
  "on the %s Executor a rebuild reloads every module of the Project, each change of which the Host counts, and keeps each package's one instance",
  async (executor) => {
    const root = await mkdtemp(join(tmpdir(), "icicle-revision-"));
    onTestFinished(() => rm(root, { recursive: true, force: true }));
    for (const [file, text] of Object.entries(files)) {
      await mkdir(dirname(join(root, file)), { recursive: true });
      await writeFile(join(root, file), text);
    }
    const main = join(root, "main.mjs");
    await writeFile(main, script);
    const { stdout } = await promisify(execFile)(
      process.execPath,
      ["--import", here("./engine-hooks.ts"), main, root, executor],
      { timeout: 60_000 },
    );
    expect(JSON.parse(stdout)).toEqual([
      { n: 1, level: 3, hits: 1 },
      // Two files saved together.
      1,
      0,
      { n: 11, level: 7, hits: 2 },
      1,
      // A missing module leaves the build that runs, and counts once it is there.
      "icicle.method_failed",
      { n: 21, level: 7, hits: 2 },
      2,
      3,
      { n: 121, level: 7, hits: 3 },
      1,
    ]);
    // Each Task Pool Worker loaded what the App Thread did, the Game's module once though it is in a cycle.
    const workers = await readFile(join(root, "workers.txt"), "utf8");
    expect(workers).toBe(executor === "parallel" ? "1\n10\n100\n" : "");
  },
  60_000,
);

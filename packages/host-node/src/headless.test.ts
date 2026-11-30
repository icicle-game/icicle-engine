import { mkdir, mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import {
  AssetEvent,
  asset,
  defineAssetKind,
  defineAssetSource,
  defineComponent,
  defineMethod,
  definePlugin,
  defineSystem,
  type Host,
  type JsonObject,
  logger,
  parseToml,
  query,
  type RunScript,
  readMessages,
  type Scene,
  schema,
  tomlText,
  Update,
  u32,
  write,
} from "@icicle-engine/core";
import { afterEach, beforeEach, expect, test } from "vitest";
import { diffRuns, type RunOptions, runHeadless } from "./headless.ts";
import { encodePng } from "./png.ts";

const Counter = defineComponent("game.Counter", { n: u32 });

const game = definePlugin({
  name: "game",
  register: [
    Counter,
    defineSystem({
      id: "game.count",
      on: Update,
      params: { q: query([write(Counter)]), log: logger() },
      run({ q, log }) {
        q.forEach((c) => {
          c.n += 1;
        });
        log.info("counted");
      },
    }),
  ],
});

const scene: Scene = {
  format: "icicle.scene@1",
  components: { "game.Counter": 1 },
  entities: [{ id: "a", components: { "game.Counter": { n: 5 } } }],
};

let dir: string;
let lines: string[];
const log = { write: (line: string) => lines.push(line) };
const run = (options: Partial<RunOptions>) =>
  runHeadless({ game, log, out: join(dir, "out"), ...options });

beforeEach(async () => {
  dir = await mkdtemp(join(tmpdir(), "icicle-headless-"));
  lines = [];
});
afterEach(async () => {
  await rm(dir, { recursive: true, force: true });
});

// Two runs, one with Task Pool Workers that each load the Game: about 1.6 s of CPU time.
test("a Game module runs on a Task Pool of the given size to the World Hash it reaches on one thread, and the Run Result names the Executor and its threads", async () => {
  const swarm = fileURLToPath(new URL("./test/game-swarm.ts", import.meta.url));
  const single = await run({ game: swarm, frames: 20, executor: "single" });
  expect(single).toMatchObject({ ok: true, executor: "single", threads: 1 });
  const parallel = await run({ game: swarm, frames: 20, executor: "parallel", workers: 2 });
  expect(parallel).toMatchObject({
    ok: true,
    worldHash: single.worldHash,
    executor: "parallel",
    threads: 2,
  });
}, 30_000);

test("runs N frames from a Scene and reports the Run Result, with the log as JSONL", async () => {
  await writeFile(join(dir, "main.scene.toml"), tomlText(scene as unknown as JsonObject));
  const result = await run({ scene: join(dir, "main.scene.toml"), frames: 3, seed: 7 });
  expect(result).toMatchObject({
    ok: true,
    exitCode: 0,
    game: "game",
    seed: 7,
    dt: 1 / 60,
    frames: 3,
    uncovered: [],
    shots: [],
    expects: [],
    errors: [],
    logCounts: { debug: 0, info: 3, warn: 0, error: 0 },
    perf: { frame: 3, counters: { "icicle.entities": 1 } },
  });
  expect(result.worldHash).toMatch(/^[0-9a-f]{16}$/);
  expect(lines.map((l) => JSON.parse(l))).toEqual([
    { frame: 0, level: "info", source: "game.count", msg: "counted" },
    { frame: 1, level: "info", source: "game.count", msg: "counted" },
    { frame: 2, level: "info", source: "game.count", msg: "counted" },
  ]);
  expect((await run({ scene, frames: 3, seed: 7 })).worldHash).toBe(result.worldHash);
  expect((await run({ scene, frames: 2, seed: 7 })).worldHash).not.toBe(result.worldHash);
});

test("the saved end Scene loads back to the same World Hash", async () => {
  const save = join(dir, "end.scene.toml");
  const first = await run({ scene, frames: 4, save });
  const saved = parseToml(await readFile(save, "utf8")) as unknown as Scene;
  expect(saved.entities[0]).toEqual({ id: "a", components: { "game.Counter": { n: 9 } } });
  expect((await run({ scene: save, frames: 0 })).worldHash).toBe(first.worldHash);
});

test("runs saving their end Scenes to one file at once leave one of them whole, never a mix", async () => {
  const save = join(dir, "end.scene.toml");
  const many: Scene = {
    ...scene,
    entities: Array.from({ length: 2000 }, (_, i) => ({
      id: `e${i}`,
      components: { "game.Counter": { n: i } },
    })),
  };
  for (let i = 0; i < 4; i++) {
    const runs = await Promise.all([run({ scene: many, save }), run({ scene, save })]);
    for (const r of runs) expect(r.errors).toEqual([]);
    const saved = parseToml(await readFile(save, "utf8")) as unknown as Scene;
    expect([1, 2000]).toContain(saved.entities.length);
  }
});

test("a failed Run Script expect exits 1, and frames default to the script's last frame", async () => {
  const result = await run({
    scene,
    script: {
      format: "icicle.run@1",
      steps: [
        { frame: 2, call: "perf.read", expect: { counters: { "icicle.entities": 1 } } },
        { frame: 5, call: "perf.read", expect: { counters: { "icicle.entities": 2 } } },
      ],
    },
  });
  expect(result).toMatchObject({
    ok: false,
    exitCode: 1,
    frames: 5,
    errors: [],
    expects: [
      { index: 0, ok: true },
      {
        index: 1,
        ok: false,
        diff: [{ path: "counters.icicle.entities", expected: 2, actual: 1 }],
      },
    ],
  });
});

test("--expect-hash passes on the end World Hash and fails on another", async () => {
  const { worldHash } = await run({ scene, frames: 2 });
  expect(await run({ scene, frames: 2, expectHash: worldHash as string })).toMatchObject({
    exitCode: 0,
    expects: [{ index: 0, ok: true }],
  });
  expect(await run({ scene, frames: 2, expectHash: "0000000000000000" })).toMatchObject({
    exitCode: 1,
    expects: [
      {
        index: 0,
        ok: false,
        diff: [{ path: "hash", expected: "0000000000000000", actual: worldHash }],
      },
    ],
  });
});

test("an invalid Scene exits 2 with the path of the problem", async () => {
  const bad = { ...scene, entities: [{ id: "a", components: { "game.Counter": { n: "x" } } }] };
  const result = await run({ scene: bad });
  expect(result).toMatchObject({ ok: false, exitCode: 2, worldHash: null });
  expect(result.errors).toMatchObject([
    { kind: "icicle.invalid_scene", path: "entities[0].components.game.Counter.n" },
  ]);
});

test("a Scene field the Component lacks exits 2 with its path, the closest fields and a hint", async () => {
  const bad = { ...scene, entities: [{ id: "a", components: { "game.Counter": { m: 1 } } }] };
  expect((await run({ scene: bad })).errors).toEqual([
    {
      code: -32010,
      kind: "icicle.invalid_scene",
      message: "Invalid Scene: entities[0].components.game.Counter.m is not a field.",
      path: "entities[0].components.game.Counter.m",
      candidates: ["n"],
      hint: "Its fields are n.",
    },
  ]);
});

test("a missing Game module exits 2; a Game module loads by path", async () => {
  expect(await run({ game: join(dir, "nope.js") })).toMatchObject({
    exitCode: 2,
    errors: [{ kind: "icicle.invalid_input" }],
    executor: null,
    threads: null,
  });
  await writeFile(join(dir, "game.mjs"), 'export default { name: "acme.game", build() {} };');
  expect(await run({ game: join(dir, "game.mjs") })).toMatchObject({
    exitCode: 0,
    game: join(dir, "game.mjs"),
    frames: 1,
  });
});

test("a System that throws exits 3", async () => {
  const broken = definePlugin({
    name: "broken",
    register: [
      defineSystem({
        id: "broken.fail",
        on: Update,
        run() {
          throw new Error("boom");
        },
      }),
    ],
  });
  const result = await run({ game: broken });
  expect(result).toMatchObject({ exitCode: 3, errors: [{ kind: "icicle.runtime_error" }] });
  expect(result.errors[0]?.message).toMatch(/boom/);
});

test("each Step waits for loading Assets, so a slow read still takes effect in the first Step", async () => {
  const Label = defineComponent("game.Label", { text: asset("game.text") });
  const slow = definePlugin({
    name: "game",
    register: [
      Label,
      defineAssetKind({ id: "game.text", decode: (bytes) => bytes }),
      defineAssetSource({
        id: "game.files",
        prefix: "",
        read: () => new Promise((done) => setTimeout(() => done(new Uint8Array()), 20)),
      }),
      defineSystem({
        id: "game.seen",
        on: Update,
        params: { events: readMessages(AssetEvent), log: logger() },
        run(p) {
          for (const e of p.events) p.log.info(e.event);
        },
      }),
    ],
  });
  const labelled: Scene = {
    format: "icicle.scene@1",
    components: { "game.Label": 1 },
    entities: [{ id: "a", components: { "game.Label": { text: "game.text:a.txt" } } }],
  };
  await run({ game: slow, scene: labelled, frames: 1 });
  expect(lines.map((l) => JSON.parse(l))).toEqual([
    { frame: 0, level: "info", source: "game.seen", msg: "loaded" },
  ]);

  const script = {
    format: "icicle.run@1" as const,
    steps: [
      {
        frame: 1,
        call: "asset.info",
        params: { ref: "game.text:a.txt" },
        expect: { state: "ready" },
      },
    ],
  };
  expect(await run({ game: slow, scene: labelled, script })).toMatchObject({
    exitCode: 0,
    expects: [{ index: 0, ok: true }],
  });
});

test("a shot without render.screenshot surfaces icicle.method_not_found", async () => {
  const result = await run({ shots: [{ frame: 1, name: "start" }] });
  expect(result).toMatchObject({
    exitCode: 2,
    shots: [],
    errors: [{ kind: "icicle.method_not_found" }],
  });
});

/** Registers a render.screenshot that writes a 2×2 PNG of one color to the requested path, under `root`. */
const fakeRender = (color: number[], root = ".") =>
  definePlugin({
    name: "icicle.fake_render",
    register: [
      defineMethod({
        id: "render.screenshot",
        summary: "Writes a solid 2×2 PNG.",
        effect: "read",
        params: schema.object({ name: schema.string(), path: schema.string() }),
        result: schema.raw<object>({}),
        async handle({ name, path }) {
          const data = new Uint8Array(16);
          for (let i = 0; i < 16; i += 4) data.set(color, i);
          const file = resolve(root, path);
          await mkdir(dirname(file), { recursive: true });
          await writeFile(file, encodePng({ width: 2, height: 2, data }));
          return { name, frame: 1, view: "main", path, width: 2, height: 2 };
        },
      }),
    ],
  });

test("a relative out is under the Project root, and nothing is made in the working directory", async () => {
  const out = "icicle-headless-shots";
  const result = await run({
    game: definePlugin({ name: "shooter", requires: [fakeRender([9, 9, 9, 255], dir)] }),
    root: dir,
    out,
    shots: [{ frame: 1, name: "start" }],
  });
  expect(result).toMatchObject({ ok: true, shots: [{ path: join(out, "start.png") }] });
  expect((await stat(join(dir, out, "start.png"))).isFile()).toBe(true);
  await expect(stat(out)).rejects.toMatchObject({ code: "ENOENT" });
});

test("shots are compared with their Golden Images", async () => {
  const golden = join(dir, "__golden__");
  const options = {
    game: definePlugin({ name: "shooter", requires: [fakeRender([9, 9, 9, 255])] }),
    shots: [{ frame: 1, name: "start" }],
    golden,
  };
  const missing = await run(options);
  expect(missing).toMatchObject({
    exitCode: 1,
    shots: [
      {
        name: "start",
        frame: 1,
        path: join(dir, "out", "start.png"),
        width: 2,
        height: 2,
        golden: { status: "missing", actualPath: join(golden, "start.actual.png") },
      },
    ],
  });
  await writeFile(join(golden, "start.png"), await readFile(join(dir, "out", "start.png")));
  expect(await run(options)).toMatchObject({
    ok: true,
    exitCode: 0,
    shots: [{ name: "start", golden: { status: "match", diffRatio: 0 } }],
  });
  const brighter = {
    ...options,
    game: definePlugin({ name: "shooter", requires: [fakeRender([99, 9, 9, 255])] }),
  };
  expect(await run(brighter)).toMatchObject({
    exitCode: 1,
    shots: [{ golden: { status: "mismatch", diffRatio: 1 } }],
  });
  expect(
    await run({ ...brighter, shots: [{ frame: 1, name: "start", tolerance: { threshold: 0.5 } }] }),
  ).toMatchObject({ exitCode: 0 });
});

test("a shot the Host writes under the run's root is compared from there", async () => {
  let writeImage: Host["writeImage"];
  const shooter = definePlugin({
    name: "icicle.fake_render",
    register: [
      defineMethod({
        id: "render.screenshot",
        summary: "Writes a solid 2×2 PNG through the Host.",
        effect: "read",
        params: schema.object({ name: schema.string(), path: schema.string() }),
        result: schema.raw<object>({}),
        async handle({ name, path }) {
          await writeImage?.(path, { width: 2, height: 2, data: new Uint8Array(16).fill(9) });
          return { name, path };
        },
      }),
    ],
    start({ host }) {
      writeImage = host.writeImage?.bind(host);
    },
  });
  const golden = join(dir, "__golden__");
  const result = await runHeadless({
    game: shooter,
    log,
    root: dir,
    shots: [{ frame: 1, name: "start" }],
    golden,
  });
  expect(result).toMatchObject({
    exitCode: 1,
    errors: [],
    shots: [{ path: ".icicle/out/start.png", golden: { status: "missing" } }],
  });
});

test("hashEvery records each N-th frame after that frame's Run Script calls, through trailing frames", async () => {
  const bump = definePlugin({
    name: "game.bump",
    requires: [game],
    register: [
      defineMethod({
        id: "game.bump",
        summary: "Adds delta to the counter.",
        effect: "write",
        params: schema.object({ delta: schema.number() }),
        result: schema.object({}),
        handle({ delta }, app) {
          const e = app.world.roots()[0];
          if (e !== undefined) {
            app.world.insert(e, Counter, { n: (app.world.get(e, Counter)?.n ?? 0) + delta });
          }
          return {};
        },
      }),
    ],
  });
  const result = await run({
    game: bump,
    scene,
    frames: 4,
    hashEvery: 2,
    script: {
      format: "icicle.run@1",
      steps: [
        { frame: 0, call: "game.bump", params: { delta: 10 } },
        { frame: 2, call: "game.bump", params: { delta: 100 } },
      ],
    },
  });
  expect(result.exitCode).toBe(0);
  expect(result.frames).toBe(4);
  expect(result.hashes?.map((h) => h.frame)).toEqual([0, 2, 4]);
  // Frame 0 hash reflects the frame-0 script mutation (n = 5 + 10 = 15), not the unmutated scene.
  const baseline = await run({
    game: bump,
    scene: { ...scene, entities: [{ id: "a", components: { "game.Counter": { n: 15 } } }] },
    frames: 0,
  });
  expect(result.hashes?.[0]?.hash).toBe(baseline.worldHash);
  expect(result.hashes?.[2]?.hash).toBe(result.worldHash);
});

test("diffRuns validates each run's Run Script before replaying", async () => {
  const a = await run({ scene, frames: 2, hashEvery: 1 });
  const b = await run({
    scene: { ...scene, entities: [{ id: "a", components: { "game.Counter": { n: 9 } } }] },
    frames: 2,
    hashEvery: 1,
  });
  const badScript = join(dir, "bad.run.toml");
  await writeFile(badScript, 'format = "icicle.run@2"\nsteps = []\n');
  expect(a.inputs).toBeDefined();
  const tampered = { ...a, inputs: { ...(a.inputs ?? { game }), script: badScript } };
  await expect(diffRuns(tampered, b)).rejects.toMatchObject({
    kind: "icicle.invalid_script",
    path: "format",
  });
});

test("a Scene path is relative to the Project root, whatever the working directory", async () => {
  const root = join(dir, "project");
  await mkdir(join(root, "scenes"), { recursive: true });
  await writeFile(
    join(root, "icicle.toml"),
    'format = "icicle.project@2"\ngame = "icicle.script:game.ts"\nassets = "scenes"\ncode = "src"\n',
  );
  await writeFile(join(root, "game.ts"), 'export default { name: "game", build() {} };\n');
  await writeFile(
    join(root, "scenes", "a.scene.toml"),
    'format = "icicle.scene@1"\n\n[[entities]]\nid = "lamp"\n',
  );
  const script: RunScript = {
    format: "icicle.run@1",
    steps: [{ frame: 0, call: "world.get_components", params: { entity: "lamp" } }],
  };
  const result = await run({ game: root, scene: "scenes/a.scene.toml", script, hashEvery: 1 });
  expect(result.errors).toEqual([]);
  // What diffRuns replays loads the same Scene.
  expect(result.inputs?.scene).toBe(join(root, "scenes", "a.scene.toml"));
});

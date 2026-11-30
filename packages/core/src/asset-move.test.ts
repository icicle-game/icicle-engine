import { expect, test } from "vitest";
import { createApp } from "./app.ts";
import {
  type AssetKind,
  AssetKindKind,
  type AssetSource,
  AssetSourceKind,
  asset,
  memoryAssetSource,
} from "./asset.ts";
import { ComponentKind, defineComponent } from "./component.ts";
import { type Importer, ImporterKind, importSettingsSuffix } from "./importer.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { definePlugin, type HostFiles } from "./plugin.ts";
import { createInspectionClient, type IcicleError } from "./protocol-client.ts";
import { schema } from "./schema.ts";

const Label = defineComponent("game.Label", { text: asset("game.text") });

const text: AssetKind<string> = {
  id: "game.text",
  decode: (bytes) => new TextDecoder().decode(bytes),
};
/** An authored kind, so `.game.mat.toml` files are scanned for references. */
const mat: AssetKind<string> = { ...text, id: "game.mat", extensions: [".game.mat.toml"] };

/** A `.vrm` file is a model: itself and `#mesh/Body`. */
const model: Importer<{ note: string }> = {
  id: "game.model",
  version: 1,
  extensions: [".vrm"],
  produces: ["game.text"],
  settings: schema.object({ note: schema.string() }),
  defaults: { note: "" },
  async import(ctx) {
    const bytes = await ctx.read(ctx.path);
    return { "": bytes, "mesh/Body": bytes };
  },
};

const scene = `# The hero
format = "icicle.scene@1"

[[entities]]
id = "hero"   # keep this comment
components."game.Label" = { text = "game.text:models/hero.vrm#mesh/Body" }

[[entities]]
id = "skin"
components."game.Label" = { text = 'game.text:models/hero.vrm' }
`;

const project = {
  "icicle.toml": `format = "icicle.project@2"
game = "icicle.script:gaama1aaaa"
assets = "assets"
code = "src"

[settings]
hero = "game.text:models/hero.vrm"   # the hero model
`,
  "src/main.ts": 'import x from "y";\nconst hero = "game.text:models/hero.vrm";\n',
  "src/util.ts": 'export const other = "models/other.vrm";\n',
  "src/notes.md": "models/hero.vrm\n",
};

function memoryFiles(files: Record<string, string>): HostFiles & { text(path: string): string } {
  const held = new Map(Object.entries(files));
  return {
    read: async (path) => {
      const file = held.get(path);
      if (file === undefined)
        throw Object.assign(new Error(`No file "${path}".`), { name: "NotFoundError" });
      return new TextEncoder().encode(file);
    },
    write: async (path, bytes) => void held.set(path, new TextDecoder().decode(bytes)),
    list: async (dir) =>
      [...held.keys()].filter((p) => p.startsWith(`${dir}/`)).map((p) => p.slice(dir.length + 1)),
    text: (path) => held.get(path) as string,
  };
}

async function connect(
  assets: Record<string, string>,
  source?: AssetSource,
  manifest = project["icicle.toml"],
) {
  const files = source ?? memoryAssetSource("game.files", assets);
  const host = memoryFiles({ ...project, "icicle.toml": manifest });
  const game = definePlugin({
    name: "game",
    build(app) {
      app
        .add(ComponentKind, Label)
        .add(AssetKindKind, text)
        .add(AssetKindKind, mat)
        .add(ImporterKind, model)
        .add(AssetSourceKind, files);
    },
  });
  const app = createApp({
    plugins: [InspectionPlugin, game],
    host: { sharedMemory: false, threads: false, canBlock: true, coreBudget: 1, files: host },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const fail = (method: string, params: object) =>
    client.call(method as never, params as never).catch((e: IcicleError) => e);
  const read = async (path: string) => new TextDecoder().decode(await files.read(path)).toString();
  const snapshot = async () =>
    Object.fromEntries(
      await Promise.all(((await files.list?.()) ?? []).sort().map(async (p) => [p, await read(p)])),
    );
  return { app, client, fail, read, host, snapshot };
}

/** The Asset Id `models/hero.vrm` gets. */
const HERO = "wkxea045rb";

const heroFiles = {
  "models/hero.vrm": "hero",
  "models/hero.vrm.import.toml": 'note = "game.text:models/hero.vrm#mesh/Body"\n',
  "scenes/a.scene.toml": scene,
  "materials/m.game.mat.toml": 'tex = "game.text:models/hero.vrm"\n',
  "other.vrm": "other",
  "other.vrm.import.toml": '# kept\nnote  =  "game.text:models/hero.vrm#mesh/Body"\n',
  "notes.txt": "game.text:models/hero.vrm\n",
};

test("asset.move moves a file with its Import Settings and makes every reference to it by path one by the id it gets, every other byte kept", async () => {
  const { client, read, host } = await connect(heroFiles);
  expect(
    await client.call("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" }),
  ).toEqual({
    moved: [
      { from: "models/hero.vrm", to: "chars/hero.vrm" },
      { from: "models/hero.vrm.import.toml", to: "chars/hero.vrm.import.toml" },
    ],
    rewritten: [
      "chars/hero.vrm.import.toml",
      "materials/m.game.mat.toml",
      "other.vrm.import.toml",
      "scenes/a.scene.toml",
    ],
    project: true,
    mentions: [{ file: "src/main.ts", line: 2 }],
  });
  expect(await read("scenes/a.scene.toml")).toBe(scene.replaceAll("models/hero.vrm", HERO));
  expect(await read("materials/m.game.mat.toml")).toBe(`tex = "game.text:${HERO}"\n`);
  expect(await read("other.vrm.import.toml")).toBe(
    `# kept\nnote  =  "game.text:${HERO}#mesh/Body"\n`,
  );
  expect(await read("chars/hero.vrm.import.toml")).toBe(
    `id = "${HERO}"\nnote = "game.text:${HERO}#mesh/Body"\n`,
  );
  expect(await read("chars/hero.vrm")).toBe("hero");
  expect(await read("notes.txt")).toBe("game.text:models/hero.vrm\n");
  expect(host.text("icicle.toml")).toBe(project["icicle.toml"].replace("models/hero.vrm", HERO));
  expect(host.text("src/main.ts")).toBe(project["src/main.ts"]);
  expect((await client.call("asset.list", { prefix: "models/" })).files.map((f) => f.path)).toEqual(
    [],
  );
});

test("asset.move finds references by path in any form, and leaves those to files whose names only start alike", async () => {
  const { client, read } = await connect({
    "models/hero.vrm": "hero",
    "models/hero.vrm.png": "png",
    "m.game.mat.toml": 'a = "game.text:./models//hero.vrm"\nb = "game.text:models/hero.vrm.png"\n',
  });
  await client.call("asset.move", { from: "models/hero.vrm", to: "hero.vrm" });
  expect(await read("m.game.mat.toml")).toBe(
    `a = "game.text:${HERO}"\nb = "game.text:models/hero.vrm.png"\n`,
  );
});

test("asset.move fails, changing no file, when replacing a file's references would change its other text", async () => {
  const { fail, snapshot } = await connect({
    "a.vrm": "a",
    "m.game.mat.toml": 'a = "game.text:a.vrm"\nb = """\nsee "game.text:a.vrm"\n"""\n',
  });
  const before = await snapshot();
  expect(await fail("asset.move", { from: "a.vrm", to: "b.vrm" })).toMatchObject({
    kind: "icicle.bad_state",
    message: /m\.game\.mat\.toml.*would change other values/,
  });
  expect(await snapshot()).toEqual(before);
});

test("asset.move of a directory moves every file under it and rewrites the references between them too", async () => {
  const { client, read } = await connect({
    "models/hero.vrm": "hero",
    "models/kit/skin.game.mat.toml": 'tex = "game.text:models/hero.vrm"\n',
    "scenes/a.scene.toml":
      'a = "game.mat:models/kit/skin.game.mat.toml"\nb = "game.text:models/gone.vrm"\n',
    "modelsX/x.game.mat.toml": 'tex = "game.text:models/hero.vrm"\n',
  });
  const moved = await client.call("asset.move", { from: "models", to: "assets3d" });
  expect(moved).toMatchObject({
    moved: [
      { from: "models/hero.vrm", to: "assets3d/hero.vrm" },
      { from: "models/kit/skin.game.mat.toml", to: "assets3d/kit/skin.game.mat.toml" },
      { from: "models/hero.vrm.import.toml", to: "assets3d/hero.vrm.import.toml" },
    ],
    rewritten: [
      "assets3d/kit/skin.game.mat.toml",
      "modelsX/x.game.mat.toml",
      "scenes/a.scene.toml",
    ],
    project: true,
  });
  const skin = await read("assets3d/kit/skin.game.mat.toml");
  expect(skin).toMatch(new RegExp(`^id = "\\w{10}"\ntex = "game.text:${HERO}"\n$`));
  // Of a file that is not there, only its path is known.
  expect(await read("scenes/a.scene.toml")).toBe(
    `a = "game.mat:${skin.slice(6, 16)}"\nb = "game.text:assets3d/gone.vrm"\n`,
  );
  expect((await client.call("asset.list", {})).files.map((f) => f.path)).toEqual([
    "assets3d/hero.vrm",
    "assets3d/hero.vrm.import.toml",
    "assets3d/kit/skin.game.mat.toml",
    "modelsX/x.game.mat.toml",
    "scenes/a.scene.toml",
  ]);
});

test("asset.move of the start Scene rewrites the Project Manifest's reference to it", async () => {
  const manifest = `format = "icicle.project@2"
game = "icicle.script:src/main.ts"
assets = "assets"
code = "src"
startScene = "icicle.scene:scenes/a.scene.toml"   # where the Editor opens
`;
  const { client, host, read } = await connect(heroFiles, undefined, manifest);
  expect(
    await client.call("asset.move", { from: "scenes/a.scene.toml", to: "levels/first.scene.toml" }),
  ).toMatchObject({ project: true });
  const id = (await read("levels/first.scene.toml")).slice(6, 16);
  expect(host.text("icicle.toml")).toBe(manifest.replace("scenes/a.scene.toml", id));
});

test("a running Asset of a moved file keeps its Handle, under the reference by the id the file gets, and asset.changes says it was renamed", async () => {
  const { app, client } = await connect(heroFiles);
  const old = "game.text:models/hero.vrm#mesh/Body";
  await client.call("world.spawn_entity", {
    sceneId: "hero",
    components: { "game.Label": { text: old } },
  });
  await app.assets.settled();
  app.step(0);
  const { handle } = await client.call("asset.info", { ref: old });
  const { cursor } = await client.call("asset.changes", {});
  await client.call("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" });
  const ref = `game.text:${HERO}#mesh/Body`;
  expect(await client.call("asset.info", { ref })).toMatchObject({ handle, ref });
  expect((await client.call("scene.save", {})).scene).toMatchObject({
    entities: [{ id: "hero", components: { "game.Label": { text: ref } } }],
  });
  expect((await client.call("asset.changes", { since: cursor })).events).toEqual([
    { ref, handle, generation: 1, event: "renamed", from: old },
  ]);
  await app.assets.settled();
  app.step(0);
  expect(await client.call("asset.info", { ref })).toMatchObject({ handle, state: "ready" });
});

test("asset.move changes no file when the target exists, the new name changes who claims it, or the Asset Source cannot move", async () => {
  const { fail, snapshot } = await connect(heroFiles);
  const before = await snapshot();
  expect(await fail("asset.move", { from: "models/hero.vrm", to: "other.vrm" })).toMatchObject({
    kind: "icicle.conflict",
    path: "to",
  });
  expect(
    await fail("asset.move", { from: "models", to: "materials/m.game.mat.toml" }),
  ).toMatchObject({
    kind: "icicle.conflict",
    path: "to",
  });
  expect(
    await fail("asset.move", { from: "models/hero.vrm", to: "models/hero.png" }),
  ).toMatchObject({
    kind: "icicle.invalid_params",
    path: "to",
  });
  expect(await fail("asset.move", { from: "models/nope.vrm", to: "a.vrm" })).toMatchObject({
    kind: "icicle.unknown_name",
    path: "from",
  });
  expect(await fail("asset.move", { from: "models", to: "models/inner" })).toMatchObject({
    kind: "icicle.invalid_params",
    path: "to",
  });
  expect(await snapshot()).toEqual(before);

  const { move: _, ...fixed } = memoryAssetSource("game.files", heroFiles);
  const unmovable = await connect({}, fixed);
  const kept = await unmovable.snapshot();
  expect(
    await unmovable.fail("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" }),
  ).toMatchObject({ kind: "icicle.bad_state" });
  expect(await unmovable.snapshot()).toEqual(kept);
});

test("asset.broken_refs lists references to missing files, to names the import does not make, and of unknown kinds", async () => {
  const { client } = await connect({
    "src/game.ts": "",
    "src/game.ts.uid": 'id = "gaama1aaaa"\n',
    "models/hero.vrm": "hero",
    "scenes/a.scene.toml": `a = "game.text:models/hero.vrm#mesh/Body"
b = "game.text:models/gone.vrm"
c = "game.text:models/hero.vrm#mesh/Nope"
d = "game.nope:models/hero.vrm"
e = ""
f = ["game.text:#inline/1", "not a ref: x", "game.text:models/gone.vrm"]
`,
    "x/m.game.mat.toml": 'tex = "game.text:x/missing.txt"\n',
  });
  const missing = {
    file: "x/m.game.mat.toml",
    ref: "game.text:x/missing.txt",
    reason: "missing_file",
    path: "x/missing.txt",
  };
  expect(await client.call("asset.broken_refs", {})).toEqual({
    broken: [
      {
        file: "icicle.toml",
        ref: "game.text:models/hero.vrm",
        reason: "path_ref",
        path: "models/hero.vrm",
      },
      {
        file: "scenes/a.scene.toml",
        ref: "game.text:models/hero.vrm#mesh/Body",
        reason: "path_ref",
        path: "models/hero.vrm",
      },
      {
        file: "scenes/a.scene.toml",
        ref: "game.text:models/gone.vrm",
        reason: "missing_file",
        path: "models/gone.vrm",
      },
      {
        file: "scenes/a.scene.toml",
        ref: "game.text:models/hero.vrm#mesh/Nope",
        reason: "missing_asset",
        path: "models/hero.vrm",
        candidates: ["#mesh/Body"],
      },
      { file: "scenes/a.scene.toml", ref: "game.nope:models/hero.vrm", reason: "unknown_kind" },
      missing,
    ],
  });
  expect(await client.call("asset.broken_refs", { prefix: "x/" })).toEqual({ broken: [missing] });
});

/** The hero model with Import Settings, referred to from a Scene, the Project Manifest and itself. */
const deletable = {
  "models/hero.vrm": "hero",
  [`models/hero.vrm${importSettingsSuffix}`]: 'note = "game.text:models/hero.vrm#mesh/Body"\n',
  "models/kit/skin.game.mat.toml": 'tex = "game.text:models/kit/skin.game.mat.toml"\n',
  "scenes/a.scene.toml": `${scene}\n[[entities]]\nid = "none"\ncomponents."game.Label" = { text = "" }\n`,
  "other.vrm": "other",
};

test("asset.delete deletes a file with its Import Settings, and lists the references and Game code lines it leaves broken", async () => {
  const { client, snapshot, host } = await connect(deletable);
  const result = {
    deleted: ["models/hero.vrm", `models/hero.vrm${importSettingsSuffix}`],
    broken: [
      { file: "icicle.toml", ref: "game.text:models/hero.vrm" },
      { file: "scenes/a.scene.toml", ref: "game.text:models/hero.vrm#mesh/Body" },
      { file: "scenes/a.scene.toml", ref: "game.text:models/hero.vrm" },
    ],
    mentions: [{ file: "src/main.ts", line: 2 }],
    reloaded: [],
  };
  const before = await snapshot();
  expect(await client.call("asset.delete", { path: "models/hero.vrm", dryRun: true })).toEqual(
    result,
  );
  expect(await snapshot()).toEqual(before);

  expect(await client.call("asset.delete", { path: "models/hero.vrm" })).toEqual(result);
  const { "models/hero.vrm": _, [`models/hero.vrm${importSettingsSuffix}`]: __, ...left } = before;
  expect(await snapshot()).toEqual(left);
  expect(host.text("src/main.ts")).toBe(project["src/main.ts"]);
});

test("asset.delete of a directory deletes every file under it, and its requested Assets fail at the start of a Step", async () => {
  const { app, client } = await connect(deletable);
  const ref = "game.text:models/hero.vrm#mesh/Body";
  const handle = app.assets.load(ref);
  await app.assets.settled();
  app.step(0);
  const { deleted, broken, reloaded } = await client.call("asset.delete", { path: "models" });
  expect(deleted).toEqual([
    "models/hero.vrm",
    `models/hero.vrm${importSettingsSuffix}`,
    "models/kit/skin.game.mat.toml",
  ]);
  expect(broken).toHaveLength(3);
  expect(reloaded).toEqual([{ ref, generation: 2 }]);
  expect((await client.call("asset.list", { prefix: "models/" })).files.map((f) => f.path)).toEqual(
    [],
  );
  await app.assets.settled();
  app.step(0);
  expect(app.assets.info(handle)).toMatchObject({ state: "failed", generation: 2 });
});

test("asset.delete deletes nothing for a missing path, a path with a # name, or files an Asset Source cannot delete", async () => {
  const { fail, snapshot } = await connect(deletable);
  const before = await snapshot();
  for (const [path, kind] of [
    ["models/nope.vrm", "icicle.unknown_name"],
    ["nope", "icicle.unknown_name"],
    ["models/hero.vrm#mesh/Body", "icicle.invalid_params"],
  ] as const) {
    expect(await fail("asset.delete", { path })).toMatchObject({
      kind,
      path: "path",
    });
  }
  expect(await snapshot()).toEqual(before);

  const { remove: _, ...fixed } = memoryAssetSource("game.files", deletable);
  const kept = await connect({}, fixed);
  const files = await kept.snapshot();
  expect(await kept.fail("asset.delete", { path: "models" })).toMatchObject({
    kind: "icicle.bad_state",
  });
  expect(await kept.snapshot()).toEqual(files);
});

test("asset.move writes the rewritten files, the moved ones included, before it moves any; a failed step leaves the rest undone and lists what it did", async () => {
  const source = memoryAssetSource("game.files", heroFiles);
  const write = source.write?.bind(source) as NonNullable<AssetSource["write"]>;
  const { fail, read } = await connect(
    {},
    {
      ...source,
      write: (path, bytes) =>
        path === "other.vrm.import.toml"
          ? Promise.reject(new Error("disk full"))
          : write(path, bytes),
    },
  );
  const error = await fail("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" });
  expect(error).toMatchObject({ kind: "icicle.bad_state", message: /part way: disk full/ });
  const done = ((error as IcicleError).details as { done: object[] }).done;
  expect(done).toContainEqual({ write: "materials/m.game.mat.toml" });
  expect(done.some((d) => "move" in d)).toBe(false);
  expect(await read("models/hero.vrm")).toBe("hero");
  expect(await read("other.vrm.import.toml")).toBe(heroFiles["other.vrm.import.toml"]);

  const moving = memoryAssetSource("game.files", heroFiles);
  const move = moving.move?.bind(moving) as NonNullable<AssetSource["move"]>;
  let moves = 0;
  const second = await connect(
    {},
    {
      ...moving,
      move: (from, to) => (++moves === 2 ? Promise.reject(new Error("busy")) : move(from, to)),
    },
  );
  const stopped = await second.fail("asset.move", {
    from: "models/hero.vrm",
    to: "chars/hero.vrm",
  });
  expect(((stopped as IcicleError).details as { done: object[] }).done).toContainEqual({
    move: "models/hero.vrm",
    to: "chars/hero.vrm",
  });
  expect(await second.read("models/hero.vrm.import.toml")).toBe(
    `id = "${HERO}"\nnote = "game.text:${HERO}#mesh/Body"\n`,
  );
});

test("asset.move changes nothing when the file cannot get an id", async () => {
  const source = memoryAssetSource("game.files", heroFiles);
  const { fail, snapshot } = await connect(
    {},
    { ...source, write: () => Promise.reject(new Error("disk full")) },
  );
  const before = await snapshot();
  expect(await fail("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" })).toMatchObject(
    { kind: "icicle.bad_state", message: /disk full/ },
  );
  expect(await snapshot()).toEqual(before);
});

test("asset.move fails, changing no file, when a file that may hold references cannot be read or does not parse", async () => {
  const source = memoryAssetSource("game.files", heroFiles);
  const read = source.read.bind(source);
  const first = await connect(
    {},
    {
      ...source,
      read: (path) =>
        path === "materials/m.game.mat.toml" ? Promise.reject(new Error("EACCES")) : read(path),
    },
  );
  expect(
    await first.fail("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" }),
  ).toMatchObject({ message: /EACCES/ });
  expect(await first.read("models/hero.vrm")).toBe("hero");

  const second = await connect({ ...heroFiles, "scenes/bad.scene.toml": "entities = [" });
  const before = await second.snapshot();
  expect(
    await second.fail("asset.move", { from: "models/hero.vrm", to: "chars/hero.vrm" }),
  ).toMatchObject({ kind: "icicle.bad_state", message: /scenes\/bad\.scene\.toml/ });
  expect(await second.snapshot()).toEqual(before);
});

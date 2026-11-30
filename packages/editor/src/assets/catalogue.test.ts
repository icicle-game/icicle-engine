import type { JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import type { AppSession } from "../app-session.ts";
import type { CommandContext, QuickPickSpec } from "../commands/registry.ts";
import { enUS } from "../i18n/en-US/index.ts";
import { zhCN } from "../i18n/zh-CN/index.ts";
import { createAssetCatalogue } from "./catalogue.ts";

const KINDS = [
  { id: "icicle.scene", extensions: [".scene.toml"] },
  { id: "icicle.vfx", extensions: [".vfx.toml"], look: { icon: "vfx", hue: "vfx" } },
  {
    id: "icicle.animationClip",
    extensions: [".anim.toml"],
    look: { icon: "animation", hue: "animation" },
  },
  {
    id: "icicle.texture",
    extensions: [],
    look: { label: "Texture", icon: "texture", hue: "texture" },
  },
  {
    id: "game.table",
    extensions: [".game.table.toml"],
    look: { label: "Loot Table", icon: "grid", hue: "audio" },
  },
  { id: "game.oddThing", extensions: [], look: { icon: "no-such-icon", hue: "other" } },
];
const IMPORTERS = [
  {
    id: "icicle.gltf",
    extensions: [".glb", ".gltf"],
    produces: ["icicle.mesh", "icicle.scene", "icicle.animationClip"],
    look: { label: "Model", icon: "model", hue: "mesh" },
  },
  { id: "icicle.image", extensions: [".png", ".jpg"], produces: ["icicle.texture"] },
];
const PATHS = [
  "@game/fx/glow.vfx.toml",
  "@game/walk.glb",
  "README.md",
  "fx/spark.vfx.toml",
  "models/broken.glb",
  "models/hero.glb",
  "models/hero.glb.import.toml",
  "moves.anim.toml",
  "textures/smoke.png",
];

const IDS: Readonly<Record<string, string>> = {
  "fx/spark.vfx.toml": "spark1aaaa",
  "models/hero.glb": "hera1aaaaa",
};

/** A catalogue of a stand-in App, and the App's side of it. */
function catalogue() {
  let files = PATHS;
  let told: string[] = [];
  let cursor = 1;
  let replaced = () => {};
  let gate: Promise<void> = Promise.resolve();
  const calls: string[] = [];
  const heard: (readonly string[])[] = [];
  const answers: Record<string, (params: JsonObject) => unknown> = {
    "asset.list": () => ({
      files: files.map((path) => ({ path, ...(IDS[path] !== undefined && { id: IDS[path] }) })),
    }),
    "asset.kinds": () => ({ kinds: KINDS }),
    "asset.importers": () => ({ importers: IMPORTERS }),
    "asset.file_changes": ({ since }) => ({ paths: since === cursor ? [] : told, cursor }),
    /** As the App resolves it: a bare path or id of a file no Asset Kind claims names no kind. */
    "asset.resolve": ({ ref }) => {
      const [given, rest] = (ref as string).includes(":")
        ? (ref as string).split(":")
        : [undefined, ref as string];
      const [target = "", name] = (rest as string).split("#");
      const path = Object.keys(IDS).find((p) => IDS[p] === target) ?? target;
      if (!path.includes(".")) return { id: target };
      const id = IDS[path];
      const kind = given ?? KINDS.find((k) => k.extensions.some((e) => path.endsWith(e)))?.id;
      const sub = name === undefined ? "" : `#${name}`;
      return {
        path: path + sub,
        ...(id && { id }),
        ...(kind && { kind, ref: `${kind}:${id ?? path}${sub}` }),
      };
    },
    "asset.file": ({ path }) => {
      if (path === "models/broken.glb") throw new Error("broken");
      return {
        assets: [
          {
            ref: `icicle.mesh:${IDS[path as string] ?? "an-id"}#mesh/Body`,
            path: `${path}#mesh/Body`,
            kind: "icicle.mesh",
          },
          {
            path: `${path}#animation/Walk`,
            ref: `icicle.animationClip:${IDS[path as string] ?? path}#animation/Walk`,
            kind: "icicle.animationClip",
          },
        ],
      };
    },
  };
  const call = async (method: string, params: JsonObject = {}) => {
    calls.push(method);
    const answer = answers[method]?.(params);
    await gate;
    return answer;
  };
  const main = {
    call,
    once: (method: string) => call(method),
    onReplaced: (fn: () => void) => {
      replaced = fn;
    },
  } as unknown as AppSession;
  const assets = createAssetCatalogue(main);
  assets.onChanged((paths) => heard.push(paths));
  return {
    assets,
    calls,
    heard,
    /** Holds the App's answers back until the returned function runs. */
    hold(): () => void {
      let open = () => {};
      gate = new Promise((resolve) => {
        open = resolve;
      });
      return open;
    },
    /** The App's files are `to` now, which it tells by `changed`. */
    change(to: string[], changed: string[]) {
      files = to;
      told = changed;
      cursor++;
    },
    replace: () => replaced(),
  };
}

async function pulled() {
  const { assets } = catalogue();
  await assets.pull();
  return assets;
}

test("the Project's own files are those that are no Import Settings and in no package", async () => {
  expect((await pulled()).paths).toEqual([
    "README.md",
    "fx/spark.vfx.toml",
    "models/broken.glb",
    "models/hero.glb",
    "moves.anim.toml",
    "textures/smoke.png",
  ]);
});

test("a file's kind is its authored Asset Kind, else the one kind its Importer makes, else the Importer's own id", async () => {
  const { kindOf } = await pulled();
  expect(kindOf("scenes/main.scene.toml")).toBe("icicle.scene");
  expect(kindOf("textures/smoke.png")).toBe("icicle.texture");
  expect(kindOf("models/hero.glb")).toBe("icicle.gltf");
  expect(kindOf("README.md")).toBe("");
});

test("a file is of the kind the App loads it as: its longest claimed ending, in any letter case", async () => {
  const { kindOf, assetOf } = await pulled();
  expect(kindOf("data/loot.v2.game.table.toml")).toBe("game.table");
  expect(kindOf("data/loot.toml")).toBe("");
  expect(kindOf("scenes/.scene.toml")).toBe("");
  expect(kindOf("textures/smoke.PNG")).toBe("icicle.texture");
  expect(assetOf("models/rock.GLB")).toEqual({
    kind: "icicle.scene",
    path: "models/rock.GLB#scene",
  });
});

test("a path parts into its name and the ending that claims it", async () => {
  const { split } = await pulled();
  expect(split("data/loot.v2.game.table.toml")).toEqual(["data/loot.v2", ".game.table.toml"]);
  expect(split("models/hero.v2.glb")).toEqual(["models/hero.v2", ".glb"]);
  expect(split("README.md")).toEqual(["README", ".md"]);
});

test("a kind or an Importer is shown by the look it declares; what it leaves out or the Editor does not know is a plain file's, its name that of its id", async () => {
  const { lookOf } = await pulled();
  const shown = (id: string, msg = enUS) => {
    const { icon, hue, label } = lookOf(id);
    return [label(msg), icon, hue];
  };
  expect(shown("game.table")).toEqual(["Loot Table", "grid", "audio"]);
  expect(shown("icicle.gltf")).toEqual(["Model", "model", "mesh"]);
  expect(shown("icicle.scene")).toEqual(["Scene", "file", "other"]);
  expect(shown("game.oddThing")).toEqual(["Odd Thing", "file", "other"]);
  expect(shown("game.gone")).toEqual(["Gone", "file", "other"]);
  expect(shown("")).toEqual(["File", "file", "other"]);
  // An engine type reads in the Editor's language, a Plugin's as it declares it.
  expect(shown("icicle.texture", zhCN)).toEqual(["纹理", "texture", "texture"]);
  expect(shown("game.table", zhCN)).toEqual(["Loot Table", "grid", "audio"]);
  expect([lookOf("icicle.texture").own, lookOf("game.table").own, lookOf("").own]).toEqual([
    false,
    true,
    false,
  ]);
});

test("a path stands for an authored file's Asset, an imported model's Scene or a sub-Asset by its name", async () => {
  const { assetOf } = await pulled();
  expect(assetOf("fx/spark.vfx.toml")).toEqual({ kind: "icicle.vfx", path: "fx/spark.vfx.toml" });
  expect(assetOf("models/rock.glb")).toEqual({
    kind: "icicle.scene",
    path: "models/rock.glb#scene",
  });
  expect(assetOf("models/rock.glb#mesh/Rock")).toEqual({
    kind: "icicle.mesh",
    path: "models/rock.glb#mesh/Rock",
  });
  expect(assetOf("ui/moss.png")).toEqual({ kind: "icicle.texture", path: "ui/moss.png" });
  expect(assetOf("notes.txt")).toBeUndefined();
});

test("the Assets of a kind are authored files and what imports make, packages' too, without a file that fails to import", async () => {
  const { assets, calls } = catalogue();
  expect(await assets.refsOf("icicle.animationClip")).toEqual([
    "icicle.animationClip:@game/walk.glb#animation/Walk",
    "icicle.animationClip:hera1aaaaa#animation/Walk",
    "icicle.animationClip:moves.anim.toml",
  ]);
  calls.length = 0;
  expect(await assets.refsOf("icicle.vfx")).toEqual([
    "icicle.vfx:@game/fx/glow.vfx.toml",
    "icicle.vfx:spark1aaaa",
  ]);
  expect(calls).not.toContain("asset.file");
});

test("a reference reads as the path of the file with its Asset Id, one by path as that path, and one no file has as nothing", async () => {
  const assets = await pulled();
  expect(assets.pathOf("icicle.vfx:spark1aaaa")).toBe("fx/spark.vfx.toml");
  expect(assets.pathOf("icicle.mesh:hera1aaaaa#mesh/Body")).toBe("models/hero.glb#mesh/Body");
  expect(assets.pathOf("icicle.vfx:@game/fx/glow.vfx.toml")).toBe("@game/fx/glow.vfx.toml");
  expect(assets.pathOf("icicle.texture:textures/smoke.png")).toBe("textures/smoke.png");
  expect(assets.pathOf("icicle.vfx:gane1aaaaa")).toBeUndefined();
  expect(assets.pathOf("icicle.mesh:#made")).toBeUndefined();
  assets.reset();
  expect(assets.pathOf("icicle.vfx:spark1aaaa")).toBeUndefined();
});

test("a path is referred to by its file's Asset Id, or by itself while it has none", async () => {
  const assets = await pulled();
  expect(assets.refOf("icicle.vfx", "fx/spark.vfx.toml")).toBe("icicle.vfx:spark1aaaa");
  expect(assets.refOf("icicle.mesh", "models/hero.glb#mesh/Body")).toBe(
    "icicle.mesh:hera1aaaaa#mesh/Body",
  );
  expect(assets.refOf("icicle.texture", "textures/smoke.png")).toBe(
    "icicle.texture:textures/smoke.png",
  );
});

test("the files an Assets pick can open are the Project's own, all or of one kind, each with its kind's icon", async () => {
  const assets = await pulled();
  expect(assets.items("icicle.vfx")).toMatchObject([
    {
      id: "fx/spark.vfx.toml",
      label: "spark",
      icon: "vfx",
      value: { path: "fx/spark.vfx.toml" },
    },
  ]);
  expect(assets.items().map((i) => [i.id, i.icon])).toEqual([
    ["README.md", "file"],
    ["fx/spark.vfx.toml", "vfx"],
    ["models/broken.glb", "model"],
    ["models/hero.glb", "model"],
    ["moves.anim.toml", "animation"],
    ["textures/smoke.png", "texture"],
  ]);
});

test("a pick lists None and the kind's Assets by name, opens below the button that asked and tells none from closed", async () => {
  const { assets } = catalogue();
  const asked: QuickPickSpec<unknown>[] = [];
  let answer: unknown;
  const ctx = {
    async quickPick(spec: QuickPickSpec<unknown>) {
      asked.push(spec);
      return answer;
    },
  } as unknown as CommandContext;
  const pick = () =>
    assets.pick(ctx, "icicle.vfx", {
      current: "icicle.vfx:spark1aaaa",
      anchor: "field/button",
    });
  expect(await pick()).toBeUndefined();
  expect(asked[0]).toMatchObject({
    activeId: "icicle.vfx:spark1aaaa",
    anchor: "field/button",
    items: [
      { id: "", value: null },
      { label: "glow", value: "icicle.vfx:@game/fx/glow.vfx.toml" },
      { label: "spark", value: "icicle.vfx:spark1aaaa" },
    ],
  });
  expect(asked[0]?.placeholder(enUS)).toBe("Search assets by name, path or ID");
  answer = null;
  expect(await pick()).toBeNull();
  answer = "icicle.vfx:spark1aaaa";
  expect(await pick()).toBe("icicle.vfx:spark1aaaa");
});

test("a pull reads the files again only when the App tells of changed ones, and tells which", async () => {
  const { assets, calls, heard, change } = catalogue();
  await assets.pull();
  await assets.pull();
  expect(calls.filter((m) => m === "asset.list")).toHaveLength(1);
  expect(heard).toHaveLength(1);
  change(["a.png", "b.vfx.toml"], ["b.vfx.toml"]);
  await Promise.all([assets.pull(), assets.pull()]);
  expect(assets.paths).toEqual(["a.png", "b.vfx.toml"]);
  expect(heard.slice(1)).toEqual([["b.vfx.toml"]]);
});

test("relist reads the files at once, whatever the App told", async () => {
  const { assets, heard, change } = catalogue();
  await assets.pull();
  change(["new.vfx.toml"], []);
  await assets.relist();
  expect(assets.paths).toEqual(["new.vfx.toml"]);
  expect(heard).toHaveLength(2);
});

test("what a read of a replaced App answers is dropped, and the next pull reads the new App whole", async () => {
  const { assets, change, hold, replace } = catalogue();
  await assets.pull();
  change(["old.vfx.toml"], ["old.vfx.toml"]);
  const open = hold();
  const late = [assets.pull(), assets.relist()];
  await new Promise((resolve) => setTimeout(resolve, 0));
  replace();
  open();
  await Promise.all(late);
  expect(assets.paths).toContain("README.md");
  change(["new.vfx.toml"], []);
  await assets.pull();
  expect(assets.paths).toEqual(["new.vfx.toml"]);
});

test("reset forgets another Project's files", async () => {
  const assets = await pulled();
  assets.reset();
  expect(assets.paths).toEqual([]);
  await assets.pull();
  expect(assets.paths).toContain("README.md");
});

test("an Asset is named without its file's ending, unless another file of its folder and type has that name, with what it is of a source file", async () => {
  const { nameOf } = await pulled();
  expect(nameOf("fx/spark.vfx.toml")).toBe("spark");
  expect(nameOf("models/hero.glb#mesh/Body")).toBe("hero › Body");
  expect(nameOf("models/hero.glb#scene")).toBe("hero › scene");
  const twins = catalogue();
  twins.change(["a.jpg", "a.png", "a.vfx.toml", "b/a.png"], ["a.jpg"]);
  await twins.assets.pull();
  expect(["a.jpg", "a.png", "a.vfx.toml", "b/a.png"].map((p) => twins.assets.nameOf(p))).toEqual([
    "a.jpg",
    "a.png",
    "a",
    "a",
  ]);
});

test("a reference is shown by its Asset's name, type, path and Asset Id, and as missing once the files are known not to have it", async () => {
  const assets = await pulled();
  expect(assets.shown("icicle.mesh:hera1aaaaa#mesh/Body")).toMatchObject({
    name: "hero › Body",
    kind: "icicle.mesh",
    path: "models/hero.glb#mesh/Body",
    id: "hera1aaaaa",
    missing: false,
  });
  expect(assets.shown("icicle.vfx:gane1aaaaa")).toMatchObject({
    name: "gane1aaaaa",
    id: "gane1aaaaa",
    missing: true,
  });
  expect(assets.shown("icicle.texture:textures/gone.png")).toMatchObject({
    name: "gone",
    path: "textures/gone.png",
    missing: true,
  });
  // A package's Asset and one made in memory are there.
  expect(assets.shown("icicle.vfx:@game/fx/glow.vfx.toml").missing).toBe(false);
  expect(assets.shown("icicle.mesh:#box/Cube")).toMatchObject({ name: "Cube", missing: false });
  expect(catalogue().assets.shown("icicle.vfx:gane1aaaaa").missing).toBe(false);
});

test("an Asset tells its type and folder where another of its kind has its name, in fields and in what a Quick Pick lists", async () => {
  const made = catalogue();
  made.change(
    ["a/floor.vfx.toml", "b/floor.vfx.toml", "floor.png", "a/wall.png", "a/wall.jpg"],
    ["floor.png"],
  );
  const { assets } = made;
  await assets.pull();
  expect(assets.shown("icicle.vfx:a/floor.vfx.toml").folder?.(enUS)).toBe("a");
  expect(assets.shown("icicle.texture:floor.png").folder).toBeUndefined();
  const listed = (kind?: string) =>
    assets
      .items(kind)
      .map(({ label, keys, name }) => [
        label,
        typeof keys === "function" ? keys(enUS) : keys,
        name?.(enUS),
      ]);
  expect(listed("icicle.vfx")).toEqual([
    ["floor", "VFX Effect · a", "floor, VFX Effect · a"],
    ["floor", "VFX Effect · b", "floor, VFX Effect · b"],
  ]);
  // Types of several kinds are told apart by name.
  expect(listed()).toEqual([
    ["floor", "VFX Effect · a", "floor, VFX Effect · a"],
    ["floor", "VFX Effect · b", "floor, VFX Effect · b"],
    ["floor", "Texture · Assets", "floor, Texture · Assets"],
    ["wall.png", "Texture", "wall.png, Texture"],
    ["wall.jpg", "Texture", "wall.jpg, Texture"],
  ]);
  expect(listed("icicle.texture")).toEqual([
    ["floor", undefined, "floor, Texture"],
    ["wall.png", undefined, "wall.png, Texture"],
    ["wall.jpg", undefined, "wall.jpg, Texture"],
  ]);
});

test("a pasted Asset Id, path or reference is taken as the Asset of the kind asked for, if it is one", async () => {
  const { assets } = catalogue();
  expect(await assets.refFrom("icicle.vfx", " spark1aaaa\n")).toBe("icicle.vfx:spark1aaaa");
  expect(await assets.refFrom("icicle.vfx", "fx/spark.vfx.toml")).toBe("icicle.vfx:spark1aaaa");
  expect(await assets.refFrom("icicle.vfx", "icicle.vfx:spark1aaaa")).toBe("icicle.vfx:spark1aaaa");
  // A source file that makes one Asset of the kind.
  expect(await assets.refFrom("icicle.mesh", "models/hero.glb")).toBe(
    "icicle.mesh:hera1aaaaa#mesh/Body",
  );
  expect(await assets.refFrom("icicle.scene", "hera1aaaaa")).toBe("icicle.scene:hera1aaaaa#scene");
  expect(await assets.refFrom("icicle.mesh", "models/hero.glb#mesh/Body")).toBe(
    "icicle.mesh:hera1aaaaa#mesh/Body",
  );
  expect(await assets.refFrom("icicle.mesh", "models/hero.glb#mesh/Gone")).toBeUndefined();
  for (const no of ["gane1aaaaa", "fx/gone.vfx.toml", "textures/smoke.png", "words, of text"])
    expect(await assets.refFrom("icicle.vfx", no), no).toBeUndefined();
});

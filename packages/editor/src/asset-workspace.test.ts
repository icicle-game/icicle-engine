import {
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  type JsonObject,
  type Optional,
} from "@icicle-engine/core/protocol-client";
import { afterEach, expect, test, vi } from "vitest";
import { type AssetFile, assetBrowser, type ImporterInfo } from "./asset-browser.ts";
import { type AssetScene, assetWorkspace, assetWorkspaceOf } from "./asset-workspace.ts";
import { setLocale } from "./i18n/i18n.ts";

const png: ImporterInfo = {
  id: "icicle.png",
  version: 1,
  extensions: [".png"],
  produces: ["icicle.texture"],
  settings: { type: "object", properties: {} },
  defaults: {},
};

const vrm: ImporterInfo = {
  id: "icicle.vrm",
  version: 1,
  extensions: [".vrm"],
  produces: ["icicle.scene", "icicle.material", "icicle.mesh"],
  settings: { type: "object", properties: {} },
  defaults: {},
};

type Call = { method: string; params: unknown };
type Deletions = Record<string, Omit<InspectionMethods["asset.delete"]["result"], "reloaded">>;

/** Builds a workspace backed by an in-memory fake InspectionClient and a stub SceneFile. */
async function setup(
  initialPaths: readonly string[] = ["models/hero.vrm", "sprites/crate.png", "readme.txt"],
  options: {
    files?: Record<string, AssetFile>;
    deletions?: Deletions;
    mentions?: { file: string; line: number }[];
    openScene?: Optional<string>;
    unsaved?: boolean;
    moveError?: Error;
  } = {},
) {
  const paths = [...initialPaths];
  const files = options.files ?? {};
  const deletions = options.deletions ?? {};
  const mentions = options.mentions ?? [];
  const calls: Call[] = [];
  let scenePath = options.openScene;
  let sceneUnsaved = options.unsaved ?? false;

  const client = {
    async call(method: string, params: Record<string, unknown> = {}) {
      switch (method) {
        case "asset.list":
          return { paths: [...paths].sort() };
        case "asset.importers":
          return { importers: [png, vrm] };
        case "asset.kinds":
          return {
            kinds: [
              { id: "icicle.scene", extensions: [".iscene"] },
              { id: "icicle.material", extensions: [".imaterial"] },
              { id: "icicle.mesh", extensions: [] },
            ],
          };
        case "asset.broken_refs":
          return { broken: [] };
        case "asset.referrers":
          return { referrers: [] };
        case "registry.report":
          return { entries: [] };
        case "app.info":
          return { instance: "build-1" };
        case "asset.file": {
          const path = String(params.path ?? "");
          return files[path] ?? { path, assets: [] };
        }
      }
      calls.push({ method, params });
      switch (method) {
        case "asset.write": {
          const path = String(params.path);
          if (paths.includes(path)) throw new IcicleError("icicle.invalid_params", "exists");
          paths.push(path);
          return { reloaded: [] };
        }
        case "asset.read":
          return { json: { shadingModel: "icicle.unlit@1" } };
        case "asset.move": {
          if (options.moveError) throw options.moveError;
          const from = String(params.from);
          const to = String(params.to);
          const moved = paths
            .filter((p) => p === from || p.startsWith(`${from}/`))
            .map((p) => ({ from: p, to: to + p.slice(from.length) }));
          for (const { from: f, to: t } of moved) paths.splice(paths.indexOf(f), 1, t);
          // Simulate a move rewriting references in the World before scene.moved runs.
          sceneUnsaved = true;
          return { moved, rewritten: [], project: false, mentions };
        }
        case "asset.extract": {
          const to = String(params.to);
          paths.push(to);
          return { path: to, rewritten: [] };
        }
        case "asset.reload":
          return { handle: 1, generation: 1 };
        case "asset.delete": {
          const path = String(params.path);
          const gone = deletions[path] ?? {
            deleted: paths.filter((p) => p === path || p.startsWith(`${path}/`)),
            broken: [],
            mentions: [],
          };
          if (!params.dryRun) {
            const kept = paths.filter((p) => !gone.deleted.includes(p));
            paths.splice(0, paths.length, ...kept);
          }
          return { ...gone, reloaded: [] };
        }
      }
      throw new Error(`Unexpected call: ${method}`);
    },
  } as unknown as InspectionClient;

  const browser = assetBrowser(client);
  await browser.load();
  const movedSpy = vi.fn(
    async (moves: readonly { from: string; to: string }[], wasUnsaved: boolean) => {
      const next = moves.find((m) => m.from === scenePath)?.to;
      if (next !== undefined) scenePath = next;
      if (!wasUnsaved) sceneUnsaved = false;
    },
  );
  const scene: AssetScene = {
    path: () => scenePath,
    unsaved: () => sceneUnsaved,
    moved: movedSpy,
  };
  const workspace = assetWorkspace(browser, scene);
  return {
    browser,
    scene,
    workspace,
    calls,
    paths,
    movedSpy,
    setUnsaved: (v: boolean) => (sceneUnsaved = v),
  };
}

afterEach(async () => {
  await setLocale("en-US");
});

test("empty folders appear in the tree, avoid collisions with files and other empty folders, and enter inline rename", async () => {
  const { workspace, calls } = await setup(["New Folder/a.txt", "sprites/crate.png"]);
  const first = workspace.createFolder("New Folder");
  expect(first).toBe("New Folder 2");
  expect(workspace.renaming()).toEqual({ kind: "folder", path: "New Folder 2" });
  expect(workspace.isRenaming("folder", "New Folder 2")).toBe(true);
  expect(workspace.tree().folders.has("New Folder 2")).toBe(true);

  const second = workspace.createFolder("New Folder");
  expect(second).toBe("New Folder 3");
  expect(calls).toEqual([]);
});

test("createFile targets a focused folder or background, falls back to the open folder for files/sub-assets, selects it, and starts rename", async () => {
  const { workspace, browser, calls } = await setup(["models/hero.vrm", "sprites/crate.png"]);
  workspace.openFolder("sprites");
  workspace.setTarget({ kind: "file", path: "models/hero.vrm" });
  const inOpen = await workspace.createFile("New Material", ".imaterial", {
    shadingModel: "icicle.pbr@2",
  } as JsonObject);
  expect(inOpen).toBe("sprites/New Material.imaterial");
  expect(browser.selected()).toBe("sprites/New Material.imaterial");
  expect(workspace.renaming()).toEqual({ kind: "file", path: "sprites/New Material.imaterial" });

  workspace.setTarget({
    kind: "asset",
    path: "models/hero.vrm#mesh/Body",
    assetKind: "icicle.mesh",
  });
  const fromAsset = await workspace.createFile("New Scene", ".iscene", {
    format: "icicle.scene@1",
    entities: [],
  });
  expect(fromAsset).toBe("sprites/New Scene.iscene");

  workspace.setTarget({ kind: "folder", path: "models" });
  const inFolder = await workspace.createFile("New Scene", ".iscene", {
    format: "icicle.scene@1",
    entities: [],
  });
  expect(inFolder).toBe("models/New Scene.iscene");
  expect(calls.map((c) => c.method)).toEqual(["asset.write", "asset.write", "asset.write"]);
});

test("openFolder falls back to root when the open folder disappears", async () => {
  const { workspace, paths, browser } = await setup(["sprites/crate.png"]);
  workspace.openFolder("sprites");
  expect(workspace.folder()).toBe("sprites");

  paths.length = 0;
  await browser.filesChanged(["sprites/crate.png"]);
  expect(workspace.folder()).toBe("");
});

test("assetWorkspaceOf keeps one workspace per AssetBrowser across sessions", async () => {
  const { browser, scene } = await setup();
  const a = assetWorkspaceOf({ assets: browser, scene });
  const b = assetWorkspaceOf({ assets: browser, scene });
  expect(a).toBe(b);
});

test("rename rejects empty, invalid, and taken names while keeping rename open, and treats unchanged names as a no-op", async () => {
  const { workspace, calls } = await setup(["sprites/crate.png", "sprites/ui/button.png"]);
  const target = { kind: "file" as const, path: "sprites/crate.png" };
  workspace.setTarget(target);
  workspace.startRename();
  expect(workspace.renaming()).toEqual(target);

  expect(await workspace.rename(target, "   ")).toBe("Enter a name.");
  expect(await workspace.rename(target, "a/b")).toBe('A name cannot contain / \\ : " #.');
  expect(await workspace.rename(target, "a#b")).toBe('A name cannot contain / \\ : " #.');
  expect(await workspace.rename(target, ".")).toBe('A name cannot contain / \\ : " #.');
  expect(await workspace.rename(target, "..")).toBe('A name cannot contain / \\ : " #.');
  expect(await workspace.rename(target, "ui")).toBe("Something here already has this name.");
  expect(workspace.renaming()).toEqual(target);
  expect(calls).toEqual([]);

  // Same name after trimming closes rename without calling asset.move.
  expect(await workspace.rename(target, "  crate.png  ")).toBeUndefined();
  expect(workspace.renaming()).toBeUndefined();
  expect(workspace.target()).toEqual(target);
  expect(calls).toEqual([]);
});

test("rename refuses names taken by empty folders and surfaces backend IcicleError without closing rename", async () => {
  const { workspace } = await setup(["sprites/crate.png"], {
    moveError: new IcicleError("icicle.invalid_params", "Cannot move file"),
  });
  workspace.setTarget({ kind: "folder", path: "sprites" });
  const empty = workspace.createFolder("props");
  expect(empty).toBe("sprites/props");

  const target = { kind: "file" as const, path: "sprites/crate.png" };
  workspace.startRename(target);
  expect(await workspace.rename(target, "props")).toBe("Something here already has this name.");
  expect(await workspace.rename(target, "rock.png")).toBe("Cannot move file");
  expect(workspace.renaming()).toEqual(target);
});

test("renaming an empty folder updates empty descendants and openFolder without calling asset.move", async () => {
  const { workspace, calls } = await setup(["sprites/crate.png"]);
  const parent = workspace.createFolder("props");
  workspace.setTarget({ kind: "folder", path: parent });
  const child = workspace.createFolder("sub");
  expect(child).toBe("props/sub");
  workspace.openFolder("props/sub");
  expect(workspace.folder()).toBe("props/sub");

  expect(await workspace.rename({ kind: "folder", path: "props" }, "art")).toBeUndefined();
  expect(calls).toEqual([]);
  expect(workspace.folder()).toBe("art/sub");
  expect(workspace.tree().folders.has("art")).toBe(true);
  expect(workspace.tree().folders.has("props")).toBe(false);
  expect(workspace.target()).toEqual({ kind: "folder", path: "art" });
});

test("moving a folder holding the open Scene updates the Scene with pre-move unsaved state, moves empty subfolders, and notifies mentions", async () => {
  const notify = vi.fn();
  const { workspace, scene, movedSpy, calls } = await setup(
    ["scenes/main.iscene", "sprites/crate.png"],
    {
      openScene: "scenes/main.iscene",
      unsaved: false,
      mentions: [
        { file: "src/a.ts", line: 1 },
        { file: "src/a.ts", line: 2 },
        { file: "src/b.ts", line: 3 },
        { file: "src/c.ts", line: 4 },
      ],
    },
  );
  workspace.setTarget({ kind: "folder", path: "scenes" });
  workspace.createFolder("empty");
  workspace.openFolder("scenes/empty");

  expect(
    await workspace.rename({ kind: "folder", path: "scenes" }, "levels", notify),
  ).toBeUndefined();
  expect(calls).toEqual([{ method: "asset.move", params: { from: "scenes", to: "levels" } }]);
  // wasUnsaved was false before the move, even though asset.move dirtied the World Hash.
  expect(movedSpy).toHaveBeenCalledWith(
    [{ from: "scenes/main.iscene", to: "levels/main.iscene" }],
    false,
  );
  expect(scene.path()).toBe("levels/main.iscene");
  expect(scene.unsaved()).toBe(false);
  expect(workspace.folder()).toBe("levels/empty");
  expect(notify).toHaveBeenCalledWith(
    "Moved. 4 lines of game code still mention the old path: src/a.ts:1, src/a.ts:2, src/b.ts:3",
  );
});

test("cut and paste reject same-parent, folder cycles, and sub-assets, while allowing valid folder/file/background moves and sibling prefixes", async () => {
  const { workspace, calls } = await setup(["a/c/x.png", "ab/y.png", "b/z.png", "root.png"]);

  workspace.setTarget({ kind: "folder", path: "a" });
  expect(workspace.canCut()).toBe(true);
  workspace.cut();
  expect(workspace.isCut("folder", "a")).toBe(true);

  // Folder into itself, descendant, file inside descendant, or same parent (root) is refused.
  workspace.setTarget({ kind: "folder", path: "a" });
  expect(workspace.canPaste()).toBe(false);
  workspace.setTarget({ kind: "folder", path: "a/c" });
  expect(workspace.canPaste()).toBe(false);
  workspace.setTarget({ kind: "file", path: "a/c/x.png" });
  expect(workspace.canPaste()).toBe(false);
  workspace.setTarget({ kind: "background", path: "" });
  expect(workspace.canPaste()).toBe(false);
  workspace.setTarget({ kind: "asset", path: "b/z.png#frame/1", assetKind: "icicle.sprite" });
  expect(workspace.canPaste()).toBe(false);
  expect(await workspace.paste()).toBe(false);

  // Sibling with shared prefix ("ab") is not a descendant of "a".
  workspace.setTarget({ kind: "folder", path: "ab" });
  expect(workspace.canPaste()).toBe(true);

  // Pasting onto a file moves into that file's parent folder.
  workspace.setTarget({ kind: "file", path: "b/z.png" });
  expect(workspace.canPaste()).toBe(true);
  expect(await workspace.paste()).toBe(true);
  expect(workspace.cutTarget()).toBeUndefined();
  expect(calls).toEqual([{ method: "asset.move", params: { from: "a", to: "b/a" } }]);
});

test("drag-drop shares cycle and same-parent validation, rejects entities and sub-assets, and moves files and folders", async () => {
  const { workspace, calls } = await setup(["a/c/x.png", "ab/y.png", "rock.png"]);

  expect(workspace.canDrop(undefined, "ab")).toBe(false);
  expect(workspace.canDrop({ kind: "entities", entities: [1] }, "ab")).toBe(false);
  expect(
    workspace.canDrop(
      { kind: "asset", path: "a/c/x.png#frame/1", asset: Promise.resolve(undefined) },
      "ab",
    ),
  ).toBe(false);
  expect(workspace.canDrop({ kind: "folder", path: "a" }, "a")).toBe(false);
  expect(workspace.canDrop({ kind: "folder", path: "a" }, "a/c")).toBe(false);
  expect(workspace.canDrop({ kind: "folder", path: "a" }, "")).toBe(false);
  expect(
    workspace.canDrop({ kind: "asset", path: "rock.png", asset: Promise.resolve(undefined) }, ""),
  ).toBe(false);

  expect(workspace.canDrop({ kind: "folder", path: "a" }, "ab")).toBe(true);
  expect(await workspace.drop({ kind: "folder", path: "a" }, "ab")).toBe(true);
  expect(
    await workspace.drop(
      { kind: "asset", path: "ab/a/c/x.png", asset: Promise.resolve(undefined) },
      "",
    ),
  ).toBe(true);
  expect(calls).toEqual([
    { method: "asset.move", params: { from: "a", to: "ab/a" } },
    { method: "asset.move", params: { from: "ab/a/c/x.png", to: "x.png" } },
  ]);
});

test("open Scene file and its ancestor folders are protected from deletion while sibling prefix folders are not", async () => {
  const { workspace, calls } = await setup(
    ["scenes/main.iscene", "scenes/other.iscene", "scenes2/a.iscene"],
    { openScene: "scenes/main.iscene" },
  );

  workspace.setTarget({ kind: "file", path: "scenes/main.iscene" });
  expect(workspace.holdsOpenScene()).toBe(true);
  expect(workspace.canDelete()).toBe(false);
  await workspace.requestDelete();
  expect(workspace.deleting()).toBeUndefined();

  workspace.setTarget({ kind: "folder", path: "scenes" });
  expect(workspace.holdsOpenScene()).toBe(true);
  expect(workspace.canDelete()).toBe(false);
  await workspace.requestDelete();
  expect(workspace.deleting()).toBeUndefined();

  workspace.setTarget({ kind: "folder", path: "scenes2" });
  expect(workspace.holdsOpenScene()).toBe(false);
  expect(workspace.canDelete()).toBe(true);

  workspace.setTarget({ kind: "file", path: "scenes/other.iscene" });
  expect(workspace.holdsOpenScene()).toBe(false);
  expect(workspace.canDelete()).toBe(true);
  expect(calls).toEqual([]);
});

test("deleting an empty folder prunes it and its empty descendants immediately; deleting a real folder asks via dry run and prunes empty subfolders on confirm", async () => {
  const { workspace, calls } = await setup(["sprites/crate.png"], {
    deletions: {
      sprites: {
        deleted: ["sprites/crate.png"],
        broken: [{ file: "scenes/s.iscene", ref: "icicle.texture:sprites/crate.png" }],
        mentions: [],
      },
    },
  });

  // Empty folder + nested empty folder + cut inside it.
  workspace.createFolder("drafts");
  workspace.setTarget({ kind: "folder", path: "drafts" });
  workspace.createFolder("sub");
  workspace.setTarget({ kind: "folder", path: "drafts/sub" });
  workspace.cut();
  workspace.setTarget({ kind: "folder", path: "drafts" });
  await workspace.requestDelete();
  expect(calls).toEqual([]);
  expect(workspace.deleting()).toBeUndefined();
  expect(workspace.tree().folders.has("drafts")).toBe(false);
  expect(workspace.cutTarget()).toBeUndefined();

  // Real folder with an empty subfolder inside it.
  workspace.setTarget({ kind: "folder", path: "sprites" });
  workspace.createFolder("empty-sub");
  workspace.setTarget({ kind: "folder", path: "sprites" });
  await workspace.requestDelete();
  expect(calls).toEqual([{ method: "asset.delete", params: { path: "sprites", dryRun: true } }]);
  expect(workspace.deleting()).toMatchObject({
    kind: "folder",
    path: "sprites",
    deleted: ["sprites/crate.png"],
  });

  // Cancelling keeps files and empty subfolders intact.
  workspace.cancelDelete();
  expect(workspace.deleting()).toBeUndefined();
  expect(workspace.tree().folders.get("sprites")?.folders.has("empty-sub")).toBe(true);

  // Confirming deletes files and prunes empty subfolders under it.
  await workspace.requestDelete();
  await workspace.confirmDelete();
  expect(calls.at(-1)).toEqual({ method: "asset.delete", params: { path: "sprites" } });
  expect(workspace.deleting()).toBeUndefined();
  expect(workspace.tree().folders.has("sprites")).toBe(false);
});

test("target resolution handles selectedAsset, duplicate, extract, and reimport guards", async () => {
  const vrmFile: AssetFile = {
    path: "models/hero.vrm",
    importer: "icicle.vrm@1",
    settings: {},
    assets: [
      { path: "models/hero.vrm#scene", kind: "icicle.scene" },
      { path: "models/hero.vrm#material/Skin", kind: "icicle.material" },
      { path: "models/hero.vrm#mesh/Body", kind: "icicle.mesh" },
    ],
  };
  const crateFile: AssetFile = {
    path: "sprites/crate.png",
    importer: "icicle.png@1",
    settings: {},
    assets: [{ path: "sprites/crate.png", kind: "icicle.texture", state: "ready" }],
  };
  const { workspace, browser, calls } = await setup(
    ["models/hero.vrm", "materials/rock.imaterial", "sprites/crate.png"],
    { files: { "models/hero.vrm": vrmFile, "sprites/crate.png": crateFile } },
  );

  await browser.select("models/hero.vrm");
  expect(workspace.selectedAsset()).toEqual({
    ref: "icicle.scene:models/hero.vrm#scene",
    kind: "icicle.scene",
    name: "hero",
  });

  // Targeting another file suppresses selectedAsset; targeting a sub-asset resolves that sub-asset.
  workspace.setTarget({ kind: "file", path: "sprites/crate.png" });
  expect(workspace.selectedAsset()).toBeUndefined();
  expect(workspace.canDuplicate()).toBe(false);
  expect(workspace.canReimport()).toBe(true);
  const reimporting = workspace.reimport();
  browser.changed([
    { ref: "icicle.texture:sprites/crate.png", handle: 1, event: "reloaded", generation: 1 },
  ]);
  await reimporting;
  expect(calls).toEqual([
    { method: "asset.reload", params: { ref: "icicle.texture:sprites/crate.png" } },
  ]);

  // Authored file can duplicate, cannot reimport.
  workspace.setTarget({ kind: "file", path: "materials/rock.imaterial" });
  expect(workspace.canDuplicate()).toBe(true);
  expect(workspace.canReimport()).toBe(false);
  expect(await workspace.duplicate()).toBe("materials/rock 2.imaterial");
  expect(browser.selected()).toBe("materials/rock 2.imaterial");

  // Sub-asset extraction respects canExtract.
  workspace.setTarget({
    kind: "asset",
    path: "models/hero.vrm#mesh/Body",
    assetKind: "icicle.mesh",
  });
  expect(workspace.selectedAsset()).toEqual({
    ref: "icicle.mesh:models/hero.vrm#mesh/Body",
    kind: "icicle.mesh",
    name: "Body",
  });
  expect(workspace.canExtract()).toBe(false);
  expect(await workspace.extract()).toBeUndefined();

  workspace.setTarget({
    kind: "asset",
    path: "models/hero.vrm#material/Skin",
    assetKind: "icicle.material",
  });
  expect(workspace.canExtract()).toBe(true);
  expect(await workspace.extract()).toBe("models/Skin.imaterial");
  expect(browser.selected()).toBe("models/Skin.imaterial");
  expect(workspace.renaming()).toEqual({ kind: "file", path: "models/Skin.imaterial" });
});

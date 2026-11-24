import type { InspectionClient, JsonObject } from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { type AssetFile, assetBrowser, assetPathType, type ImporterInfo } from "./asset-browser.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import { PanelWindow } from "./dock.tsx";
import { dragged } from "./drag.ts";
import { mergePatch } from "./field-editor.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";

/** The Asset dragged, while one is. */
const draggedAsset = () => {
  const drag = dragged.get();
  return drag?.kind === "asset" ? drag : undefined;
};

const png: ImporterInfo = {
  id: "icicle.png",
  version: 1,
  extensions: [".png"],
  produces: ["icicle.texture"],
  settings: {
    type: "object",
    properties: {
      pixelsPerUnit: { type: "number" },
      colorSpace: { enum: ["srgb", "linear"] },
      mipmaps: { type: "boolean" },
    },
    required: ["pixelsPerUnit", "colorSpace", "mipmaps"],
  },
  defaults: { pixelsPerUnit: 100, colorSpace: "srgb", mipmaps: false },
};

const gltf: ImporterInfo = {
  id: "icicle.gltf",
  version: 5,
  extensions: [".glb"],
  produces: ["icicle.mesh", "icicle.material"],
  settings: {
    type: "object",
    properties: {
      materials: {
        type: "object",
        additionalProperties: { type: "string", pattern: "^(icicle\\.material:|$)" },
      },
    },
  },
  defaults: {},
};

/** Slices a sheet into named frames. */
const sheet: ImporterInfo = {
  id: "game.sheet",
  version: 1,
  extensions: [".sheet"],
  produces: ["game.frame"],
  settings: {
    type: "object",
    properties: {
      slices: {
        type: "array",
        items: {
          type: "object",
          properties: { name: { type: "string" }, size: { type: "number" } },
          required: ["name", "size"],
        },
      },
    },
  },
  defaults: { slices: [] },
};

const hero: AssetFile = {
  path: "models/hero.glb",
  importer: "icicle.gltf@5",
  settings: { materials: { Old: "icicle.material:materials/old.imaterial" } },
  assets: [
    { path: "models/hero.glb#mesh/Body", kind: "icicle.mesh" },
    { path: "models/hero.glb#material/Skin", kind: "icicle.material" },
    { path: "models/hero.glb#material/Eye", kind: "icicle.material" },
  ],
};

const crate: AssetFile = {
  path: "sprites/crate.png",
  importer: "icicle.png@1",
  settings: { pixelsPerUnit: 100, colorSpace: "srgb", mipmaps: false },
  dependencies: ["sprites/palette.png"],
  warnings: ["The image is not a power of two."],
  error: "The PNG ends early.",
  assets: [
    { path: "sprites/crate.png", kind: "icicle.texture", state: "ready" },
    { path: "sprites/crate.png#frame/left", kind: "icicle.sprite" },
  ],
};

const projectPaths = ["models/tri.glb", "readme.txt", "sprites/crate.png", "sprites/ui/button.png"];
/** The list's order: each folder's folders before its files. */
const listOrder = ["models/tri.glb", "sprites/ui/button.png", "sprites/crate.png", "readme.txt"];

/** Each ResizeObserver's callback, and each IntersectionObserver's with the elements it watches. */
let resized: ResizeObserverCallback[];
let watched: { callback: IntersectionObserverCallback; rows: Set<Element> }[];

beforeEach(() => {
  resized = [];
  watched = [];
  vi.stubGlobal(
    "ResizeObserver",
    class {
      constructor(callback: ResizeObserverCallback) {
        resized.push(callback);
      }
      observe() {}
      disconnect() {}
    },
  );
  vi.stubGlobal(
    "IntersectionObserver",
    class {
      rows = new Set<Element>();
      constructor(callback: IntersectionObserverCallback) {
        watched.push({ callback, rows: this.rows });
      }
      observe(row: Element) {
        this.rows.add(row);
      }
      unobserve(row: Element) {
        this.rows.delete(row);
      }
      disconnect() {
        this.rows.clear();
      }
    },
  );
});

afterEach(async () => {
  cleanup();
  vi.unstubAllGlobals();
  await setLocale("en-US");
});

/** Lets the browser's calls be answered, then the page update. */
async function settle() {
  await new Promise((resolve) => setTimeout(resolve));
  flush();
}

/** The methods and params of the calls a fake App was sent. */
type Calls = [string, unknown][];

/**
 * A fake App whose asset root holds `paths`, reading `files` of them; asset.configure changes
 * them. Its calls go to `calls`.
 */
function fakeApp(paths: readonly string[], files: Record<string, AssetFile>, calls: Calls) {
  return {
    async call(method: string, params?: { path: string; patch?: JsonObject }) {
      calls.push([method, params]);
      switch (method) {
        case "asset.list":
          return { paths };
        case "asset.importers":
          return { importers: [png, gltf, sheet] };
        case "registry.report":
          return { entries: [] };
        case "app.info":
          return { instance: "build-1" };
        case "asset.file":
          return files[params?.path ?? ""] ?? { path: params?.path, assets: [] };
        case "asset.configure": {
          const file = files[params?.path ?? ""] as AssetFile;
          const settings = mergePatch(file.settings ?? {}, params?.patch ?? {});
          files[file.path] = { ...file, settings };
          return { settings, reloaded: [] };
        }
      }
      throw new Error(`No ${method} in this test.`);
    },
  } as InspectionClient;
}

/**
 * A browser of an App whose asset root holds `paths`, reading `files` of them, with the calls it
 * sends; given `edit`, the calls of an Edit App beside it, which writes files.
 */
function session(
  paths = projectPaths,
  files: Record<string, AssetFile> = { [crate.path]: crate },
  edit?: Calls,
) {
  const calls: Calls = [];
  const writer = edit && fakeApp(paths, { ...files }, edit);
  const client = fakeApp(paths, { ...files }, calls);
  const assets = assetBrowser(client, writer && (() => writer));
  return { client, assets, subscribe: async () => () => {}, report: vi.fn(), calls };
}

async function showPanel(of = session()) {
  const shown = render(() => <AssetsPanel session={of} />);
  await settle();
  return shown;
}

const listed = () =>
  [...document.querySelectorAll<HTMLElement>("[data-files] li[data-path]")].map(
    (row) => row.dataset.path,
  );
const folderRow = (name: string) =>
  document.querySelector(`[data-files] li[data-folder="${name}"] > button`) as HTMLElement;
const click = (element: Element) => {
  fireEvent.click(element);
  flush();
};
const filter = (query: string) => {
  const box = screen.getByRole("searchbox") as HTMLInputElement;
  box.value = query;
  fireEvent.input(box);
  flush();
};
const resize = (width: number) => {
  for (const callback of resized) {
    callback([{ contentRect: { width } } as ResizeObserverEntry], {} as ResizeObserver);
  }
  flush();
};
const arrangement = () => (document.querySelector("[data-arrange]") as HTMLElement).dataset.arrange;

test("the list shows every file by folder; a folder opened shows what is in it, and the path goes back up", async () => {
  await showPanel();
  expect(listed()).toEqual(listOrder);

  click(folderRow("sprites"));
  expect(listed()).toEqual(["sprites/ui/button.png", "sprites/crate.png"]);
  const path = screen.getByRole("navigation", { name: "Folder" });
  expect(path.textContent).toContain("sprites");

  click(within(path).getByRole("button", { name: "Asset root" }));
  expect(listed()).toEqual(listOrder);
});

test("a filter lists the files whose path holds it, whatever their case, in any folder", async () => {
  await showPanel();
  expect(screen.getByRole("searchbox", { name: "Filter files" })).toBeTruthy();
  filter("PNG");
  expect(listed()).toEqual(["sprites/ui/button.png", "sprites/crate.png"]);
  filter("ui/");
  expect(listed()).toEqual(["sprites/ui/button.png"]);
  filter("nothing");
  expect(listed()).toEqual([]);
  expect(screen.getByText("No files match.")).toBeTruthy();
});

test("the grid shows the open folder's own folders and files as tiles", async () => {
  await showPanel();
  const grid = screen.getByRole("button", { name: "Grid" });
  click(grid);
  expect(grid.getAttribute("aria-pressed")).toBe("true");
  expect((document.querySelector("[data-files]") as HTMLElement).dataset.display).toBe("grid");
  expect(listed()).toEqual(["readme.txt"]);
  expect(folderRow("sprites")).not.toBeNull();

  click(folderRow("sprites"));
  expect(listed()).toEqual(["sprites/crate.png"]);
  expect(folderRow("ui")).not.toBeNull();

  click(screen.getByRole("button", { name: "List" }));
  expect(listed()).toEqual(["sprites/ui/button.png", "sprites/crate.png"]);
});

test("the details sit beside the files in a wide panel and under them in a narrow one", async () => {
  await showPanel();
  resize(800);
  expect(arrangement()).toBe("beside");
  resize(559);
  expect(arrangement()).toBe("stacked");
  resize(560);
  expect(arrangement()).toBe("beside");
});

test("moved into another window, the panel watches its size and rows from that window", async () => {
  const [win, setWin] = createSignal(globalThis.window);
  const of = session();
  const view = vi.spyOn(of.assets, "view");
  render(() => (
    <PanelWindow value={win}>
      <AssetsPanel session={of} />
    </PanelWindow>
  ));
  await settle();
  const [before] = watched;
  const sizedBefore = resized.length;
  // The other window's observers, as a popout window has its own.
  setWin(() => ({ ...globalThis.window, ResizeObserver, IntersectionObserver }) as never);
  flush();
  expect(before?.rows.size).toBe(0);
  const after = watched.at(-1);
  expect([...(after?.rows ?? [])].map((row) => (row as HTMLElement).dataset.path).sort()).toEqual(
    projectPaths,
  );
  after?.callback(
    [...(after?.rows ?? [])].map((target) => ({ target, isIntersecting: true })) as never,
    {} as IntersectionObserver,
  );
  expect(view).toHaveBeenCalledWith("readme.txt", true);
  resized.splice(0, sizedBefore);
  resize(300);
  expect(arrangement()).toBe("stacked");
});

test("with no file selected the details say how to see an import", async () => {
  await showPanel();
  expect(screen.getByText("Select a file to see how it imports.")).toBeTruthy();
});

test("a selected file shows its import: Importer, error, what it read, warnings, Assets and Import Settings", async () => {
  await showPanel();
  const row = document.querySelector('li[data-path="sprites/crate.png"] > button') as HTMLElement;
  click(row);
  await settle();
  expect(row.getAttribute("aria-current")).toBe("true");
  expect(screen.getByText("icicle.png@1")).toBeTruthy();
  expect(screen.getByRole("alert").textContent).toContain("The PNG ends early.");
  expect(screen.getByText("sprites/palette.png")).toBeTruthy();
  expect(screen.getByText("The image is not a power of two.")).toBeTruthy();
  const assets = [...document.querySelectorAll<HTMLElement>("[data-assets] li[data-asset]")];
  expect(assets.map((a) => a.dataset.asset)).toEqual([
    "sprites/crate.png",
    "sprites/crate.png#frame/left",
  ]);
  expect(assets[0]?.querySelector("[data-state]")?.textContent).toBe("ready");
  const settings = document.querySelector("[data-settings]") as HTMLElement;
  expect(within(settings).getByLabelText("pixelsPerUnit")).toBeTruthy();
});

test("a file no Importer claims says so", async () => {
  await showPanel();
  click(document.querySelector('li[data-path="readme.txt"] > button') as HTMLElement);
  await settle();
  expect(screen.getByText("No Importer claims this file.")).toBeTruthy();
  expect(document.querySelector("[data-settings]")).toBeNull();
});

test("an empty asset root says so", async () => {
  await showPanel(session([]));
  expect(screen.getByText("No source files in the asset root.")).toBeTruthy();
});

test("files no longer listed leave view, and the rows still listed keep their Thumbnails", async () => {
  const of = session();
  const view = vi.spyOn(of.assets, "view");
  await showPanel(of);
  const [rows] = watched;
  rows?.callback(
    [...(rows?.rows ?? [])].map((target) => ({ target, isIntersecting: true })) as never,
    {} as IntersectionObserver,
  );
  expect(
    view.mock.calls
      .filter(([, inView]) => inView)
      .map(([path]) => path)
      .sort(),
  ).toEqual(projectPaths);
  view.mockClear();

  click(folderRow("sprites"));
  expect(view.mock.calls).toEqual([
    ["models/tri.glb", false],
    ["readme.txt", false],
  ]);
});

test("the open folder, filter, view and scroll stay when the panel is made again", async () => {
  const of = session();
  const first = await showPanel(of);
  click(folderRow("sprites"));
  click(screen.getByRole("button", { name: "Grid" }));
  filter("crate");
  const files = document.querySelector("[data-files]") as HTMLElement;
  files.scrollTop = 40;
  fireEvent.scroll(files);
  first.unmount();

  await showPanel(of);
  expect(screen.getByRole("navigation", { name: "Folder" }).textContent).toContain("sprites");
  expect(screen.getByRole("button", { name: "Grid" }).getAttribute("aria-pressed")).toBe("true");
  expect((screen.getByRole("searchbox") as HTMLInputElement).value).toBe("crate");
  expect((document.querySelector("[data-files]") as HTMLElement).scrollTop).toBe(40);
});

test("in the pseudo locale every text of the panel comes from its messages", async () => {
  await setLocale("en-XA");
  const { container } = await showPanel();
  expect(untranslated(container)).toEqual([]);
  click(document.querySelector('li[data-path="sprites/crate.png"] > button') as HTMLElement);
  await settle();
  expect(document.querySelector("[data-settings]")).not.toBeNull();
  expect(untranslated(container)).toEqual([]);
  click(document.querySelector('li[data-path="readme.txt"] > button') as HTMLElement);
  await settle();
  filter("zzz");
  expect(untranslated(container)).toEqual([]);
});

test("a file row dragged shares what it drops until the drag ends: a model its Scene, an Asset row itself", async () => {
  const tri: AssetFile = {
    path: "models/tri.glb",
    assets: [
      { path: "models/tri.glb#mesh/Tri", kind: "icicle.mesh" },
      { path: "models/tri.glb#scene", kind: "icicle.scene" },
    ],
  };
  await showPanel(session(projectPaths, { [crate.path]: crate, [tri.path]: tri }));
  const row = document.querySelector('[data-path="models/tri.glb"] > button') as HTMLElement;
  fireEvent.dragStart(row);
  expect(draggedAsset()?.path).toBe("models/tri.glb");
  expect(await draggedAsset()?.asset).toEqual({
    ref: "icicle.scene:models/tri.glb#scene",
    kind: "icicle.scene",
    name: "tri",
  });
  fireEvent.dragEnd(row);
  expect(dragged.get()).toBeUndefined();

  click(document.querySelector('[data-path="sprites/crate.png"] > button') as HTMLElement);
  await settle();
  const frame = document.querySelector('[data-asset="sprites/crate.png#frame/left"] > button');
  fireEvent.dragStart(frame as HTMLElement);
  expect(await draggedAsset()?.asset).toEqual({
    ref: "icicle.sprite:sprites/crate.png#frame/left",
    kind: "icicle.sprite",
    name: "left",
  });
  fireEvent.dragEnd(frame as HTMLElement);
  expect(dragged.get()).toBeUndefined();
});

const rowButton = (path: string) =>
  document.querySelector(`[data-files] li[data-path="${path}"] > button`) as HTMLElement;
const settingsBox = () => document.querySelector("[data-settings]") as HTMLElement;
const configures = (calls: Calls) => calls.filter(([method]) => method === "asset.configure");
const unapplied = (path: string) =>
  within(rowButton(path)).queryByRole("img", { name: "Unapplied changes" });

async function selectFile(path: string) {
  click(rowButton(path));
  await settle();
}

/** Changes the crate's three Import Settings through their fields. */
function changeCrate() {
  const box = settingsBox();
  const ppu = within(box).getByLabelText("pixelsPerUnit") as HTMLInputElement;
  ppu.value = "32";
  fireEvent.change(ppu);
  flush();
  const space = within(settingsBox()).getByLabelText("colorSpace") as HTMLSelectElement;
  space.value = "linear";
  fireEvent.change(space);
  flush();
  click(within(settingsBox()).getByLabelText("mipmaps"));
}

test("Import Settings changes wait for Apply, which sends them in one asset.configure; Revert shows those in effect and calls nothing", async () => {
  const of = session();
  await showPanel(of);
  await selectFile("sprites/crate.png");
  const button = (name: string) => within(settingsBox()).getByRole("button", { name });
  expect(button("Apply").getAttribute("aria-disabled")).toBe("true");
  expect(button("Revert").getAttribute("aria-disabled")).toBe("true");

  changeCrate();
  expect(configures(of.calls)).toEqual([]);
  expect((within(settingsBox()).getByLabelText("colorSpace") as HTMLSelectElement).value).toBe(
    "linear",
  );
  const sent = of.calls.length;
  click(button("Revert"));
  await settle();
  expect(of.calls.length).toBe(sent);
  const box = settingsBox();
  expect((within(box).getByLabelText("pixelsPerUnit") as HTMLInputElement).value).toBe("100");
  expect((within(box).getByLabelText("colorSpace") as HTMLSelectElement).value).toBe("srgb");
  expect((within(box).getByLabelText("mipmaps") as HTMLInputElement).checked).toBe(false);
  expect(button("Apply").getAttribute("aria-disabled")).toBe("true");

  changeCrate();
  click(button("Apply"));
  await settle();
  expect(configures(of.calls)).toEqual([
    [
      "asset.configure",
      {
        path: "sprites/crate.png",
        patch: { pixelsPerUnit: 32, colorSpace: "linear", mipmaps: true },
      },
    ],
  ]);
  expect((within(settingsBox()).getByLabelText("colorSpace") as HTMLSelectElement).value).toBe(
    "linear",
  );
  expect(button("Apply").getAttribute("aria-disabled")).toBe("true");
  expect(unapplied("sprites/crate.png")).toBeNull();
});

test("unapplied changes stay with their file as another is selected, and its row is marked", async () => {
  const of = session(projectPaths, { [crate.path]: crate, [hero.path]: hero });
  await showPanel(of);
  await selectFile("sprites/crate.png");
  changeCrate();
  expect(unapplied("sprites/crate.png")).not.toBeNull();
  expect(unapplied("models/tri.glb")).toBeNull();

  await selectFile("models/tri.glb");
  await selectFile("sprites/crate.png");
  expect(unapplied("sprites/crate.png")).not.toBeNull();
  expect((within(settingsBox()).getByLabelText("pixelsPerUnit") as HTMLInputElement).value).toBe(
    "32",
  );
  expect(configures(of.calls)).toEqual([]);
});

test("a model's Material remaps list a row for each Material it imports, and those set that it no longer has", async () => {
  const of = session(["models/hero.glb"], { [hero.path]: hero });
  await showPanel(of);
  await selectFile("models/hero.glb");
  const box = settingsBox();
  const skin = within(box).getByLabelText("materials.Skin") as HTMLInputElement;
  expect(skin.value).toBe("");
  expect(skin.placeholder).toBe("Imported");
  expect((within(box).getByLabelText("materials.Eye") as HTMLInputElement).value).toBe("");
  expect((within(box).getByLabelText("materials.Old") as HTMLInputElement).value).toBe(
    "icicle.material:materials/old.imaterial",
  );
  const gone = [...box.querySelectorAll("[data-gone]")].map((row) => row.textContent);
  expect(gone).toEqual(["No longer in the file"]);
  expect(within(box).queryByLabelText("materials.Body")).toBeNull();

  fireEvent.drop(skin, {
    dataTransfer: { types: [assetPathType], getData: () => "materials/skin.imaterial" },
  });
  flush();
  click(within(settingsBox()).getByRole("button", { name: "Apply" }));
  await settle();
  expect(configures(of.calls)).toEqual([
    [
      "asset.configure",
      {
        path: "models/hero.glb",
        patch: { materials: { Skin: "icicle.material:materials/skin.imaterial" } },
      },
    ],
  ]);
});

test("in Play, Apply sends asset.configure to the Edit App", async () => {
  const edit: Calls = [];
  const of = session(projectPaths, { [crate.path]: crate }, edit);
  await showPanel(of);
  await selectFile("sprites/crate.png");
  changeCrate();
  click(within(settingsBox()).getByRole("button", { name: "Apply" }));
  await settle();
  expect(configures(of.calls)).toEqual([]);
  expect(configures(edit)).toHaveLength(1);
});

test("fields of one array item changed at once, before the form is drawn again, all land", async () => {
  const path = "ui/icons.sheet";
  const icons: AssetFile = {
    path,
    importer: "game.sheet@1",
    settings: { slices: [{ name: "a", size: 1 }] },
    assets: [],
  };
  const of = session([path], { [path]: icons });
  await showPanel(of);
  await selectFile(path);
  const name = within(settingsBox()).getByLabelText("slices[0].name") as HTMLInputElement;
  const size = within(settingsBox()).getByLabelText("slices[0].size") as HTMLInputElement;
  name.value = "b";
  fireEvent.change(name);
  size.value = "2";
  fireEvent.change(size);
  flush();
  click(within(settingsBox()).getByRole("button", { name: "Apply" }));
  await settle();
  expect(configures(of.calls)).toEqual([
    ["asset.configure", { path, patch: { slices: { 0: { name: "b", size: 2 } } } }],
  ]);
});

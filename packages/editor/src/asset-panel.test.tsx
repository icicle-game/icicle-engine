import type { InspectionClient } from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import { type AssetFile, assetBrowser, type ImporterInfo } from "./asset-browser.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import { PanelWindow } from "./dock.tsx";
import { dragged } from "./drag.ts";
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
    properties: { pixelsPerUnit: { type: "number" }, colorSpace: { enum: ["srgb", "linear"] } },
  },
  defaults: { pixelsPerUnit: 100, colorSpace: "srgb" },
};

const crate: AssetFile = {
  path: "sprites/crate.png",
  importer: "icicle.png@1",
  settings: { pixelsPerUnit: 100, colorSpace: "srgb" },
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

/** A browser of an App whose asset root holds `paths`, reading `files` of them. */
function session(paths = projectPaths, files: Record<string, AssetFile> = { [crate.path]: crate }) {
  const client = {
    async call(method: string, params?: { path: string }) {
      switch (method) {
        case "asset.list":
          return { paths };
        case "asset.importers":
          return { importers: [png] };
        case "registry.report":
          return { entries: [] };
        case "app.info":
          return { instance: "build-1" };
        case "asset.file":
          return files[params?.path ?? ""] ?? { path: params?.path, assets: [] };
      }
      throw new Error(`No ${method} in this test.`);
    },
  } as InspectionClient;
  const assets = assetBrowser(client);
  return { client, assets, subscribe: async () => () => {}, report: vi.fn() };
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

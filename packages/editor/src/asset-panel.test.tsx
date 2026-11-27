import {
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  type JsonObject,
  type Optional,
} from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { type AssetFile, assetBrowser, assetPathType, type ImporterInfo } from "./asset-browser.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import { PanelWindow } from "./dock.tsx";
import { dragged } from "./drag.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { mergePatch } from "./field-editor.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { attachKeymap } from "./keymap.ts";
import type { CommandUi } from "./menu.tsx";
import type { SceneFile } from "./scene-file.ts";
import { state } from "./state.ts";

/** What the drag going on drops, where it is an Asset's. */
const droppedNow = () => {
  const d = dragged.get();
  return d?.kind === "asset" ? d.asset : undefined;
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

/** The calls a fake App was sent that change files. */
type Calls = { method: string; params: unknown }[];

/** What a deletion of `path` lists, by path, as asset.delete answers it. */
type Deletions = Record<string, Omit<InspectionMethods["asset.delete"]["result"], "reloaded">>;

/** What a fake App answers beside its files: the Game code lines a move lists, and the broken references. */
interface Listed {
  readonly mentions: { file: string; line: number }[];
  readonly broken: InspectionMethods["asset.broken_refs"]["result"]["broken"];
}

/**
 * A fake App whose asset root holds `paths`, reading `files` of them; its file changes change
 * `paths`, asset.configure changes `files`, and `calls` lists the calls that change files.
 */
function fakeApp(
  paths: string[],
  files: Record<string, AssetFile>,
  calls: Calls,
  deletions: Deletions = {},
  listed: Listed = { mentions: [], broken: [] },
) {
  type Params = {
    path: string;
    from: string;
    to: string;
    dryRun?: true;
    ref: string;
    patch?: JsonObject;
  };
  return {
    async call(method: string, p: Params = {} as Params) {
      switch (method) {
        case "asset.list":
          return { paths: [...paths].sort() };
        case "asset.importers":
          return { importers: [png, gltf, sheet] };
        case "asset.kinds":
          return {
            kinds: [
              { id: "icicle.scene", extensions: [".iscene"] },
              { id: "icicle.material", extensions: [".imaterial"] },
              { id: "icicle.mesh", extensions: [] },
            ],
          };
        case "asset.broken_refs":
          return { broken: [...listed.broken] };
        case "registry.report":
          return { entries: [] };
        case "app.info":
          return { instance: "build-1" };
        case "asset.file":
          return files[p.path ?? ""] ?? { path: p.path, assets: [] };
        case "render.shading_models":
          return { models: [], default: "icicle.pbr@2" };
      }
      calls.push({ method, params: p });
      switch (method) {
        case "asset.configure": {
          const file = files[p.path] as AssetFile;
          const settings = mergePatch(file.settings ?? {}, p.patch ?? {});
          files[file.path] = { ...file, settings };
          return { settings, reloaded: [] };
        }
        case "asset.write":
          if (paths.includes(p.path)) throw new IcicleError("icicle.invalid_params", "exists");
          paths.push(p.path);
          return { reloaded: [] };
        case "asset.read":
          return { json: { shadingModel: "icicle.unlit@1" } };
        case "asset.move": {
          const moved = paths
            .filter((x) => x === p.from || x.startsWith(`${p.from}/`))
            .map((x) => ({ from: x, to: p.to + x.slice(p.from.length) }));
          for (const { from, to } of moved) paths.splice(paths.indexOf(from), 1, to);
          return { moved, rewritten: [], project: false, mentions: listed.mentions };
        }
        case "asset.extract":
          paths.push(p.to);
          return { path: p.to, rewritten: [] };
        case "asset.reload":
          return { handle: 1, generation: 7 };
        case "asset.delete": {
          const gone = deletions[p.path] ?? { deleted: [p.path], broken: [], mentions: [] };
          if (!p.dryRun) {
            const kept = paths.filter((x) => !gone.deleted.includes(x));
            paths.splice(0, paths.length, ...kept);
          }
          return { ...gone, reloaded: [] };
        }
      }
      throw new Error(`No ${method} in this test.`);
    },
  } as unknown as InspectionClient;
}

/**
 * A browser of an App whose asset root holds `paths`, reading `files` of them; its file changes
 * change `paths`, and `calls` lists the calls that change files. Given `edit`, the calls of an
 * Edit App beside it, which writes files.
 */
function session(
  paths = projectPaths,
  files: Record<string, AssetFile> = { [crate.path]: crate },
  deletions: Deletions = {},
  edit?: Calls,
) {
  // Its own copy: file changes change it.
  const listedPaths = [...paths];
  const calls: Calls = [];
  /** The lines of Game code each move lists, and the broken references asset.broken_refs lists. */
  const listed: Listed = { mentions: [], broken: [] };
  const writer = edit && fakeApp(listedPaths, { ...files }, edit);
  const client = fakeApp(listedPaths, { ...files }, calls, deletions, listed);
  const assets = assetBrowser(client, writer && (() => writer));
  /** The listener of each subscription by method. */
  const listeners = new Map<string, (result: unknown) => void>();
  const scene = {
    path: (): Optional<string> => "scenes/main.iscene",
    unsaved: () => false,
    moved: vi.fn(async () => {}),
  } as unknown as SceneFile;
  return {
    assets,
    subscribe: (async (method: string, listener: (result: unknown) => void) => {
      listeners.set(method, listener);
      return () => {};
    }) as unknown as Session["subscribe"],
    report: vi.fn(),
    notify: vi.fn(),
    place: vi.fn(async () => {}),
    // No Entity selected.
    inspect: { selected: () => undefined, selection: () => [] },
    scene,
    client,
    calls,
    mentions: listed.mentions,
    broken: listed.broken,
    listeners,
    addPaths: (...more: string[]) => listedPaths.push(...more),
  };
}

type Of = ReturnType<typeof session>;

/** The commands of an Editor showing `of`, in Edit unless `play`. */
function commandsOf(of: Of, play = false): CommandUi {
  const s = of as unknown as Session;
  const commands = createEditorCommands({
    apps: {
      session: () => s,
      edit: () => s,
      shown: () => (play ? "play" : "edit"),
      apps: () => [],
    },
    dock: {},
    mac: false,
    keyOverrides: state({}),
    report: of.report,
    notify: of.notify,
    viewport: () => ({ place: of.place }),
  } as unknown as CommandContext);
  return { commands, mac: false };
}

async function showPanel(of = session(), ui = commandsOf(of), play = false) {
  // Inside the panel the Dock gives it, where its key chords apply.
  const shown = render(() => (
    <section data-panel="assets">
      <AssetsPanel session={of} ui={ui} notify={of.notify} filesChangeable={() => !play} />
    </section>
  ));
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
      <AssetsPanel
        session={of}
        ui={commandsOf(of)}
        notify={of.notify}
        filesChangeable={() => true}
      />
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

test("a selected Material file shows the Material editor in place of an import", async () => {
  const of = session([...projectPaths, "m.imaterial"]);
  const s = of as unknown as Session;
  render(() => (
    <AssetsPanel
      session={of}
      ui={commandsOf(of)}
      notify={of.notify}
      filesChangeable={() => true}
      materials={{ edit: () => s, others: () => [] }}
    />
  ));
  await settle();
  click(document.querySelector('li[data-path="m.imaterial"] > button') as HTMLElement);
  await settle();
  expect(document.querySelector("[data-material-editor]")).not.toBeNull();
  expect(screen.queryByText("No Importer claims this file.")).toBeNull();
  expect(of.calls.some((c) => c.method === "asset.load")).toBe(true);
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

const rowButton = (path: string) =>
  document.querySelector(`[data-files] li[data-path="${path}"] > button`) as HTMLElement;
const settingsBox = () => document.querySelector("[data-settings]") as HTMLElement;
const configures = (calls: Calls) =>
  calls.filter((c) => c.method === "asset.configure").map((c) => [c.method, c.params]);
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
  const of = session(projectPaths, { [crate.path]: crate }, {}, edit);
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

const fileRow = (path: string) =>
  document.querySelector(`[data-files] li[data-path="${path}"] > button`) as HTMLElement;
/** Opens the context menu of `on`, the files' empty space by default. */
const contextMenu = (on: Element = document.querySelector("[data-files]") as Element) => {
  fireEvent.contextMenu(on, { clientX: 5, clientY: 5 });
  flush();
  return screen.getByRole("menu", { name: "Asset actions" });
};
const renameBox = () => screen.queryByRole("textbox", { name: /^Rename / }) as HTMLInputElement;
/** Types `text` into the rename box and presses `key` there. */
const renameTo = async (text: string, key = "Enter") => {
  const box = renameBox();
  box.value = text;
  fireEvent.input(box);
  fireEvent.keyDown(box, { key });
  await settle();
};
/** Presses `key` where the focus is, as the Editor's key chords hear it. */
const press = async (key: string, modifiers: { ctrlKey?: boolean } = {}) => {
  fireEvent.keyDown(document.activeElement as Element, { key, ...modifiers });
  flush();
  await settle();
};

test("New Material from the files' context menu writes a Material of the default Shading Model, selects it and edits its name, its stem selected; the next is numbered", async () => {
  const of = session();
  await showPanel(of);
  click(within(contextMenu()).getByRole("menuitem", { name: "New Material" }));
  await settle();
  expect(of.calls).toEqual([
    {
      method: "asset.write",
      params: {
        path: "New Material.imaterial",
        json: { shadingModel: "icicle.pbr@2" },
        create: true,
      },
    },
  ]);
  expect(of.assets.selected()).toBe("New Material.imaterial");
  const box = renameBox();
  expect(box.value).toBe("New Material.imaterial");
  expect(document.activeElement).toBe(box);
  expect([box.selectionStart, box.selectionEnd]).toEqual([0, "New Material".length]);
  await renameTo("New Material.imaterial", "Escape");
  expect(renameBox()).toBeNull();

  click(within(contextMenu()).getByRole("menuitem", { name: "New Material" }));
  await settle();
  expect(of.calls.at(-1)?.params).toMatchObject({ path: "New Material 2.imaterial" });
});

test("New Scene from a folder's context menu writes an empty Scene in that folder", async () => {
  const of = session();
  await showPanel(of);
  click(within(contextMenu(folderRow("models"))).getByRole("menuitem", { name: "New Scene" }));
  await settle();
  expect(of.calls).toEqual([
    {
      method: "asset.write",
      params: {
        path: "models/New Scene.iscene",
        json: { format: "icicle.scene@1", entities: [] },
        create: true,
      },
    },
  ]);
  expect(listed()).toContain("models/New Scene.iscene");
});

test("a name with / or #, an empty one or one taken is refused, saying why, and moves nothing; Enter moves the file, Esc does not", async () => {
  const of = session();
  const ui = commandsOf(of);
  await showPanel(of, ui);
  const detach = attachKeymap(document, ui.commands, false);
  try {
    fileRow("sprites/crate.png").focus();
    await press("F2");
    expect(renameBox().getAttribute("aria-label")).toBe("Rename crate.png");
    const refused = async (text: string, why: string) => {
      await renameTo(text);
      const alert = screen.getByRole("alert");
      expect(alert.textContent).toBe(why);
      expect(renameBox().getAttribute("aria-describedby")).toBe(alert.id);
    };
    await refused("a/b", 'A name cannot contain / \\ : " #.');
    await refused("a#b", 'A name cannot contain / \\ : " #.');
    await refused("  ", "Enter a name.");
    await refused("ui", "Something here already has this name.");
    // The Delete key in the box deletes text, not the file.
    fireEvent.keyDown(renameBox(), { key: "Delete" });
    await settle();
    expect(of.calls).toEqual([]);

    await renameTo("rock.imaterial", "Escape");
    expect(of.calls).toEqual([]);
    fileRow("sprites/crate.png").focus();
    await press("F2");
    await renameTo("rock.imaterial");
    expect(of.calls).toEqual([
      { method: "asset.move", params: { from: "sprites/crate.png", to: "sprites/rock.imaterial" } },
    ]);
    expect(of.scene.moved).toHaveBeenCalledWith(
      [{ from: "sprites/crate.png", to: "sprites/rock.imaterial" }],
      false,
    );
    expect(listed()).toContain("sprites/rock.imaterial");
    expect(renameBox()).toBeNull();
  } finally {
    detach();
  }
});

test("Delete asks first, listing what breaks with the dry run, the focus on Cancel; confirmed, it deletes", async () => {
  const broken = Array.from({ length: 7 }, (_, i) => ({
    file: `scenes/s${i}.iscene`,
    ref: "icicle.texture:sprites/crate.png",
  }));
  const of = session(
    projectPaths,
    {},
    {
      "sprites/crate.png": {
        deleted: ["sprites/crate.png", "sprites/crate.png.iimport"],
        broken,
        mentions: [{ file: "src/game.ts", line: 4 }],
      },
    },
  );
  const ui = commandsOf(of);
  await showPanel(of, ui);
  const detach = attachKeymap(document, ui.commands, false);
  try {
    fileRow("sprites/crate.png").focus();
    await press("Delete");
    expect(of.calls).toEqual([
      { method: "asset.delete", params: { path: "sprites/crate.png", dryRun: true } },
    ]);
    const dialog = screen.getByRole("alertdialog");
    expect(dialog.textContent).toContain("Delete crate.png? This cannot be undone.");
    expect(dialog.textContent).toContain("7 references will break:");
    expect(dialog.textContent).toContain("scenes/s4.iscene → icicle.texture:sprites/crate.png");
    expect(dialog.textContent).not.toContain("scenes/s5.iscene");
    expect(dialog.textContent).toContain("and 2 more");
    expect(dialog.textContent).toContain("1 lines of game code mention it:");
    expect(dialog.textContent).toContain("src/game.ts:4");
    expect(document.activeElement?.textContent).toBe("Cancel");

    click(within(dialog).getByRole("button", { name: "Delete" }));
    await settle();
    expect(of.calls.at(-1)).toEqual({
      method: "asset.delete",
      params: { path: "sprites/crate.png" },
    });
    expect(listed()).not.toContain("sprites/crate.png");
    expect(screen.queryByRole("alertdialog")).toBeNull();
  } finally {
    detach();
  }
});

test("the open Scene file, or a folder holding it, cannot be deleted, and the menu says why", async () => {
  const of = session([...projectPaths, "scenes/main.iscene"]);
  await showPanel(of);
  const item = within(contextMenu(fileRow("scenes/main.iscene"))).getByRole("menuitem", {
    name: "Delete",
  });
  expect(item.getAttribute("aria-disabled")).toBe("true");
  expect(item.title).toBe("The open Scene cannot be deleted.");
  fireEvent.keyDown(document.activeElement as Element, { key: "Escape" });
  const folderItem = within(contextMenu(folderRow("scenes"))).getByRole("menuitem", {
    name: "Delete",
  });
  expect(folderItem.getAttribute("aria-disabled")).toBe("true");
});

test("during Play the file commands are disabled, saying to stop Play first, and no folder takes a drop", async () => {
  const of = session();
  await showPanel(of, commandsOf(of, true), true);
  expect(dragOver(fileRow("readme.txt"), folderRow("models"))).toBe(false);
  const menu = contextMenu(folderRow("models"));
  for (const name of ["New Material", "New Scene", "New Folder", "Rename", "Cut", "Delete"]) {
    const item = within(menu).getByRole("menuitem", { name });
    expect(item.getAttribute("aria-disabled"), name).toBe("true");
    expect(item.title, name).toBe("Stop Play to change files.");
  }
});

test("Duplicate shows for an authored file alone, and copies it beside it", async () => {
  const of = session([...projectPaths, "m/rock.imaterial"]);
  await showPanel(of);
  expect(within(contextMenu(fileRow("sprites/crate.png"))).queryByText("Duplicate")).toBeNull();
  fireEvent.keyDown(document.activeElement as Element, { key: "Escape" });
  click(
    within(contextMenu(fileRow("m/rock.imaterial"))).getByRole("menuitem", { name: "Duplicate" }),
  );
  await settle();
  expect(of.calls).toEqual([
    { method: "asset.read", params: { path: "m/rock.imaterial" } },
    {
      method: "asset.write",
      params: {
        path: "m/rock 2.imaterial",
        json: { shadingModel: "icicle.unlit@1" },
        create: true,
      },
    },
  ]);
  expect(of.assets.selected()).toBe("m/rock 2.imaterial");
});

test("a new folder shows at once and takes its name without touching a file, until a file goes in it", async () => {
  const of = session();
  await showPanel(of);
  click(within(contextMenu()).getByRole("menuitem", { name: "New Folder" }));
  await settle();
  expect(renameBox().value).toBe("New Folder");
  await renameTo("props");
  expect(folderRow("props")).not.toBeNull();
  expect(of.calls).toEqual([]);
  click(within(contextMenu(folderRow("props"))).getByRole("menuitem", { name: "New Material" }));
  await settle();
  expect(of.calls.at(-1)?.params).toMatchObject({ path: "props/New Material.imaterial" });
});

test("a new Material, Scene or folder is named in the Editor's language", async () => {
  await setLocale("zh-CN");
  const of = session();
  await showPanel(of);
  const create = async (item: string) => {
    fireEvent.contextMenu(document.querySelector("[data-files]") as Element);
    flush();
    click(within(screen.getByRole("menu")).getByRole("menuitem", { name: item }));
    await settle();
    // The rename box, with the focus.
    const box = document.activeElement as HTMLInputElement;
    fireEvent.keyDown(box, { key: "Escape" });
    await settle();
    return box.value;
  };
  expect(await create("新建材质")).toBe("新建材质.imaterial");
  expect(await create("新建场景")).toBe("新建场景.iscene");
  expect(await create("新建文件夹")).toBe("新建文件夹");
});

test("files the App tells of as changed are listed without a refresh, their Import Settings files not", async () => {
  const of = session();
  await showPanel(of);
  of.addPaths("sprites/new.png", "sprites/new.png.iimport");
  of.listeners.get("asset.file_changes")?.({
    paths: ["sprites/new.png", "sprites/new.png.iimport"],
    cursor: 2,
  });
  await settle();
  expect(listed()).toContain("sprites/new.png");
  expect(listed()).not.toContain("sprites/new.png.iimport");
});

test("rows with no Thumbnail show an icon of what their file is", async () => {
  await showPanel(session(["a.iscene", "b.imaterial", "c.png", "d.txt", "f/e.png"]));
  const icon = (selector: string) =>
    document.querySelector(`${selector} > button [data-thumbnail] svg`)?.getAttribute("class");
  expect(icon('li[data-path="a.iscene"]')).toContain("clapperboard");
  expect(icon('li[data-path="b.imaterial"]')).toContain("circle");
  expect(icon('li[data-path="c.png"]')).toContain("image");
  expect(icon('li[data-path="d.txt"]')).toContain("lucide-file");
  expect(icon('li[data-folder="f"]')).toContain("folder");
});

/** Drags `row` over `onto`; true when `onto` takes the drop. */
const dragOver = (row: Element, onto: Element) => {
  fireEvent.dragStart(row);
  flush();
  // An accepted dragover cancels its default.
  const taken = !fireEvent.dragOver(onto);
  flush();
  return taken;
};
const dropOn = async (onto: Element) => {
  fireEvent.drop(onto);
  flush();
  await settle();
};
const dragEnd = (row: Element) => {
  fireEvent.dragEnd(row);
  flush();
};
const dropTargets = () =>
  [...document.querySelectorAll("[data-drop-target]")].map((e) => e.textContent);

test("a file dragged onto a folder row moves into it; onto its own folder, or a folder into itself, nothing takes it", async () => {
  const of = session(["rock.png", "textures/a.png", "a/c/x.png"]);
  await showPanel(of);

  expect(dragOver(fileRow("textures/a.png"), folderRow("textures"))).toBe(false);
  expect(dropTargets()).toEqual([]);
  dragEnd(fileRow("textures/a.png"));

  expect(dragOver(folderRow("a"), folderRow("c"))).toBe(false);
  expect(dragOver(folderRow("a"), folderRow("a"))).toBe(false);
  expect(dropTargets()).toEqual([]);
  dragEnd(folderRow("a"));
  expect(of.calls).toEqual([]);

  expect(dragOver(fileRow("rock.png"), folderRow("textures"))).toBe(true);
  expect(dropTargets()).toEqual(["textures"]);
  await dropOn(folderRow("textures"));
  expect(of.calls).toEqual([
    { method: "asset.move", params: { from: "rock.png", to: "textures/rock.png" } },
  ]);
  expect(dropTargets()).toEqual([]);
  expect(listed()).toContain("textures/rock.png");
});

test("a file or folder dragged onto a segment of the path moves to that folder, the root included", async () => {
  const of = session(["a/b/x.png", "a/y.png", "a/b/d/z.png"]);
  await showPanel(of);
  click(folderRow("a"));
  click(folderRow("b"));
  const path = screen.getByRole("navigation", { name: "Folder" });
  const root = within(path).getByRole("button", { name: "Asset root" });
  // The open folder's own segment holds the file already.
  expect(dragOver(fileRow("a/b/x.png"), within(path).getByText("b"))).toBe(false);
  dragEnd(fileRow("a/b/x.png"));
  expect(dragOver(fileRow("a/b/x.png"), root)).toBe(true);
  await dropOn(root);
  expect(of.calls).toEqual([{ method: "asset.move", params: { from: "a/b/x.png", to: "x.png" } }]);
  expect(dragOver(folderRow("d"), within(path).getByText("a"))).toBe(true);
  await dropOn(within(path).getByText("a"));
  expect(of.calls.at(-1)).toEqual({ method: "asset.move", params: { from: "a/b/d", to: "a/d" } });
});

test("a folder cut shows dimmed and pastes into another folder; pasting it inside itself is disabled", async () => {
  const of = session(["a/c/x.png", "b/y.png"]);
  const ui = commandsOf(of);
  await showPanel(of, ui);
  const detach = attachKeymap(document, ui.commands, false);
  const paste = (on: Element) =>
    within(contextMenu(on)).getByRole("menuitem", { name: "Paste" }).getAttribute("aria-disabled");
  const closeMenu = () => fireEvent.keyDown(document.activeElement as Element, { key: "Escape" });
  try {
    expect(paste(folderRow("b"))).toBe("true");
    closeMenu();
    folderRow("a").focus();
    await press("x", { ctrlKey: true });
    expect(folderRow("a").hasAttribute("data-cut")).toBe(true);
    expect(paste(folderRow("c"))).toBe("true");
    closeMenu();

    folderRow("b").focus();
    await press("v", { ctrlKey: true });
    expect(of.calls).toEqual([{ method: "asset.move", params: { from: "a", to: "b/a" } }]);
    expect(listed()).toContain("b/a/c/x.png");
    expect(document.querySelector("[data-cut]")).toBeNull();
  } finally {
    detach();
  }
});

test("a file cut pastes into the open folder from the files' context menu, and the notice tells of game code naming the old path", async () => {
  const of = session(["rock.png", "b/y.png"]);
  of.mentions.push(
    { file: "src/a.ts", line: 1 },
    { file: "src/a.ts", line: 2 },
    { file: "src/b.ts", line: 3 },
    { file: "src/c.ts", line: 4 },
  );
  await showPanel(of);
  click(within(contextMenu(fileRow("rock.png"))).getByRole("menuitem", { name: "Cut" }));
  click(folderRow("b"));
  click(within(contextMenu()).getByRole("menuitem", { name: "Paste" }));
  await settle();
  expect(of.calls).toEqual([
    { method: "asset.move", params: { from: "rock.png", to: "b/rock.png" } },
  ]);
  expect(of.notify).toHaveBeenCalledWith(
    "Moved. 4 lines of game code still mention the old path: src/a.ts:1, src/a.ts:2, src/b.ts:3",
  );
});

const vrmHero: AssetFile = {
  path: "models/hero.vrm",
  importer: "icicle.vrm@1",
  settings: {},
  assets: [
    { path: "models/hero.vrm#scene", kind: "icicle.scene" },
    { path: "models/hero.vrm#material/Skin", kind: "icicle.material", state: "ready" },
    { path: "models/hero.vrm#mesh/Body", kind: "icicle.mesh" },
  ],
};
const assetRow = (path: string) =>
  document.querySelector(`[data-assets] li[data-asset="${path}"] > button`) as HTMLElement;

test("an imported Material extracts to a file named after it beside its model, numbered when taken, which is selected to take a name; the Scene after the model", async () => {
  const of = session(["models/hero.vrm"], { [vrmHero.path]: vrmHero });
  await showPanel(of);
  click(fileRow("models/hero.vrm"));
  await settle();
  expect(screen.getByText("An imported Material is edited once extracted to a file.")).toBeTruthy();
  const extract = async (path: string) => {
    click(within(contextMenu(assetRow(path))).getByRole("menuitem", { name: "Extract to File" }));
    await settle();
  };
  await extract("models/hero.vrm#material/Skin");
  expect(of.calls).toEqual([
    {
      method: "asset.extract",
      params: { ref: "icicle.material:models/hero.vrm#material/Skin", to: "models/Skin.imaterial" },
    },
  ]);
  expect(of.assets.selected()).toBe("models/Skin.imaterial");
  expect(renameBox().value).toBe("Skin.imaterial");
  await renameTo("Skin.imaterial", "Escape");

  click(fileRow("models/hero.vrm"));
  await settle();
  await extract("models/hero.vrm#material/Skin");
  expect(of.calls.at(-1)?.params).toMatchObject({ to: "models/Skin 2.imaterial" });
  await renameTo("Skin 2.imaterial", "Escape");
  click(fileRow("models/hero.vrm"));
  await settle();
  await extract("models/hero.vrm#scene");
  expect(of.calls.at(-1)?.params).toEqual({
    ref: "icicle.scene:models/hero.vrm#scene",
    to: "models/hero.iscene",
  });
});

test("an imported Asset of a kind with no file of its own offers no extraction", async () => {
  const of = session(["models/hero.vrm"], { [vrmHero.path]: vrmHero });
  await showPanel(of);
  click(fileRow("models/hero.vrm"));
  await settle();
  fireEvent.contextMenu(assetRow("models/hero.vrm#mesh/Body"), { clientX: 5, clientY: 5 });
  flush();
  expect(screen.queryByRole("menuitem", { name: "Extract to File" })).toBeNull();
});

test("Reimport shows for a file an Importer claims and imports again the Assets of it the App requested", async () => {
  const of = session([...projectPaths, "m/rock.imaterial"]);
  await showPanel(of);
  expect(within(contextMenu(fileRow("m/rock.imaterial"))).queryByText("Reimport")).toBeNull();
  fireEvent.keyDown(document.activeElement as Element, { key: "Escape" });
  click(
    within(contextMenu(fileRow("sprites/crate.png"))).getByRole("menuitem", { name: "Reimport" }),
  );
  await settle();
  expect(of.calls).toEqual([
    { method: "asset.reload", params: { ref: "icicle.texture:sprites/crate.png" } },
  ]);
});

test("broken references show as a count in the toolbar, a dot on each file holding them, and a list that selects the file; fixed, they go", async () => {
  const of = session([...projectPaths, "scenes/a.iscene"]);
  of.broken.push(
    { file: "scenes/a.iscene", ref: "icicle.texture:gone.png", reason: "missing_file" },
    { file: "scenes/a.iscene", ref: "icicle.mesh:models/tri.glb#mesh/X", reason: "missing_asset" },
  );
  await showPanel(of);
  const button = screen.getByRole("button", { name: "2 broken references" });
  expect(
    fileRow("scenes/a.iscene").querySelector("[data-broken]")?.getAttribute("aria-label"),
  ).toBe("2 broken references");
  expect(fileRow("readme.txt").querySelector("[data-broken]")).toBeNull();

  click(button);
  const list = screen.getByRole("list", { name: "2 broken references" });
  const rows = within(list).getAllByRole("button");
  expect(rows.map((r) => r.textContent)).toEqual([
    "scenes/a.iscene → icicle.texture:gone.png (File missing)",
    "scenes/a.iscene → icicle.mesh:models/tri.glb#mesh/X (Not in the file)",
  ]);
  click(rows[0] as HTMLElement);
  await settle();
  expect(of.assets.selected()).toBe("scenes/a.iscene");
  expect(screen.queryByRole("list", { name: "2 broken references" })).toBeNull();

  of.broken.length = 0;
  of.listeners.get("asset.file_changes")?.({ paths: ["gone.png"], cursor: 3 });
  await new Promise((resolve) => setTimeout(resolve, 350));
  await settle();
  expect(screen.queryByRole("button", { name: /broken references/ })).toBeNull();
  expect(document.querySelector("[data-broken]")).toBeNull();
});

test("in the grid, a folder tile a drag stays over for 600 ms opens", async () => {
  const of = session(["a/x.png", "rock.png"]);
  await showPanel(of);
  click(screen.getByRole("button", { name: "Grid" }));
  vi.useFakeTimers();
  try {
    expect(dragOver(fileRow("rock.png"), folderRow("a"))).toBe(true);
    vi.advanceTimersByTime(599);
    flush();
    expect(listed()).toEqual(["rock.png"]);
    vi.advanceTimersByTime(1);
    flush();
    expect(listed()).toEqual(["a/x.png"]);
  } finally {
    vi.useRealTimers();
  }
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
  expect(dragged.get()).toMatchObject({ kind: "asset", path: "models/tri.glb" });
  expect(await droppedNow()).toEqual({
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
  expect(await droppedNow()).toEqual({
    ref: "icicle.sprite:sprites/crate.png#frame/left",
    kind: "icicle.sprite",
    name: "left",
  });
  fireEvent.dragEnd(frame as HTMLElement);
  expect(dragged.get()).toBeUndefined();
});

test("an imported Asset's row places it in the Scene from its context menu, and offers to apply it to the Selection", async () => {
  const of = session(["models/hero.vrm"], { [vrmHero.path]: vrmHero });
  await showPanel(of);
  click(fileRow("models/hero.vrm"));
  await settle();
  const menu = contextMenu(assetRow("models/hero.vrm#mesh/Body"));
  expect(
    within(menu)
      .getByRole("menuitem", { name: "Apply to Selection" })
      .getAttribute("aria-disabled"),
  ).toBe("true");
  click(within(menu).getByRole("menuitem", { name: "Place in Scene" }));
  await settle();
  expect(of.place).toHaveBeenCalledWith({
    ref: "icicle.mesh:models/hero.vrm#mesh/Body",
    kind: "icicle.mesh",
    name: "Body",
  });
});

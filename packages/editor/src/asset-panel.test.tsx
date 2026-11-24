import {
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
} from "@icicle-engine/core/protocol-client";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { createSignal, flush } from "solid-js";
import { afterEach, beforeEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { type AssetFile, assetBrowser, type ImporterInfo } from "./asset-browser.ts";
import { AssetsPanel } from "./asset-panel.tsx";
import { PanelWindow } from "./dock.tsx";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { attachKeymap } from "./keymap.ts";
import type { CommandUi } from "./menu.tsx";
import type { SceneFile } from "./scene-file.ts";
import { state } from "./state.ts";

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

/** What a deletion of `path` lists, by path, as asset.delete answers it. */
type Deletions = Record<string, Omit<InspectionMethods["asset.delete"]["result"], "reloaded">>;

/**
 * A browser of an App whose asset root holds `paths`, reading `files` of them; its file changes
 * change `paths`, and `calls` lists the calls that change files.
 */
function session(
  paths = projectPaths,
  files: Record<string, AssetFile> = { [crate.path]: crate },
  deletions: Deletions = {},
) {
  // Its own copy: file changes change it.
  paths = [...paths];
  const calls: { method: string; params: unknown }[] = [];
  type Params = { path: string; from: string; to: string; dryRun?: true };
  const client = {
    async call(method: string, p: Params = {} as Params) {
      switch (method) {
        case "asset.list":
          return { paths: [...paths].sort() };
        case "asset.importers":
          return { importers: [png] };
        case "asset.kinds":
          return {
            kinds: [
              { id: "icicle.scene", extensions: [".iscene"] },
              { id: "icicle.material", extensions: [".imaterial"] },
            ],
          };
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
        case "asset.write":
          if (paths.includes(p.path)) throw new IcicleError("icicle.invalid_params", "exists");
          paths.push(p.path);
          return null;
        case "asset.read":
          return { json: { shadingModel: "icicle.unlit@1" } };
        case "asset.move": {
          const moved = paths
            .filter((x) => x === p.from || x.startsWith(`${p.from}/`))
            .map((x) => ({ from: x, to: p.to + x.slice(p.from.length) }));
          for (const { from, to } of moved) paths.splice(paths.indexOf(from), 1, to);
          return { moved, rewritten: [], project: false, mentions: [] };
        }
        case "asset.delete": {
          const listed = deletions[p.path] ?? { deleted: [p.path], broken: [], mentions: [] };
          if (!p.dryRun) paths = paths.filter((x) => !listed.deleted.includes(x));
          return { ...listed, reloaded: [] };
        }
      }
      throw new Error(`No ${method} in this test.`);
    },
  } as unknown as InspectionClient;
  const assets = assetBrowser(client);
  /** The listener of each subscription by method. */
  const listeners = new Map<string, (result: unknown) => void>();
  const scene = {
    path: (): string | undefined => "scenes/main.iscene",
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
    scene,
    client,
    calls,
    listeners,
    addPaths: (...more: string[]) => paths.push(...more),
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
  } as unknown as CommandContext);
  return { commands, mac: false };
}

async function showPanel(of = session(), ui = commandsOf(of)) {
  // Inside the panel the Dock gives it, where its key chords apply.
  const shown = render(() => (
    <section data-panel="assets">
      <AssetsPanel session={of} ui={ui} />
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
      <AssetsPanel session={of} ui={commandsOf(of)} />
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
    <AssetsPanel session={of} ui={commandsOf(of)} materials={{ edit: () => s, others: () => [] }} />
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
const press = async (key: string) => {
  fireEvent.keyDown(document.activeElement as Element, { key });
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
  const detach = attachKeymap(document, ui.commands, false, () => "edit");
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
  const detach = attachKeymap(document, ui.commands, false, () => "edit");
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

test("during Play the file commands are disabled, saying to stop Play first", async () => {
  const of = session();
  await showPanel(of, commandsOf(of, true));
  const menu = contextMenu(folderRow("models"));
  for (const name of ["New Material", "New Scene", "New Folder", "Rename", "Delete"]) {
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

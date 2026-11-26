// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  type Changes,
  ComponentKind,
  component,
  createApp,
  createInspectionClient,
  definePlugin,
  enumOf,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { droppedAsset } from "./asset-drop.ts";
import { dragged } from "./drag.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { entityTree } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { inspector } from "./inspector.ts";
import type { CommandUi } from "./menu.tsx";
import { renderHidingOf } from "./render-hiding.ts";
import { state } from "./state.ts";
import { TreePanel } from "./tree-panel.tsx";
import { undoStack } from "./undo-stack.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** Stands in for the Plugins that own Cameras, meshes and Visibility. */
const Kinds = definePlugin({
  name: "icicle.kinds",
  build(app) {
    app.add(ComponentKind, component("icicle.Camera", 1, {}));
    app.add(ComponentKind, component("icicle.MeshRenderer", 1, {}));
    app.add(
      ComponentKind,
      component("icicle.Visibility", 1, { mode: enumOf("inherited", "hidden") }),
    );
  },
});

/**
 * The tree of a World with `shelf` > `box` > `nail`, and `barrel` beside the shelf; with `kinds`,
 * the nail is a Camera and the barrel a mesh.
 */
async function showTree(
  kinds = true,
  report: (e: Error) => void = (e) => {
    throw e;
  },
) {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin, Kinds] });
  await app.start();
  const updates: Promise<void>[] = [];
  const client = createInspectionClient(
    serveInspection(app, {
      notify: (message) => {
        updates.push(session.tree.apply(JSON.parse(message).params.result as Changes));
      },
    }),
  );
  /** Waits for the tree to hear of every change so far, and shows it. */
  const settled = async () => {
    await Promise.all(updates.splice(0));
    flush();
  };
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "shelf" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "shelf" } }, sceneId: "box" },
      {
        op: "spawn",
        components: { "icicle.ChildOf": { parent: "box" }, ...(kinds && { "icicle.Camera": {} }) },
        sceneId: "nail",
      },
      { op: "spawn", components: kinds ? { "icicle.MeshRenderer": {} } : {}, sceneId: "barrel" },
    ],
  });
  const session = {
    client,
    schemas: (await client.call("registry.schema")).components,
    scene: { path: () => "assets/scenes/main.iscene" },
    tree: entityTree(client, { visibility: true }),
    inspect: inspector(client),
    undo: undoStack(client),
    report,
  } as unknown as Session;
  await session.tree.load();
  await client.call("rpc.subscribe", { method: "world.changes" });
  const commands = createEditorCommands({
    apps: { session: () => session, edit: () => session, shown: () => "edit", apps: () => [] },
    dock: {},
    mac: false,
    keyOverrides: state({}),
    report: session.report,
  } as unknown as CommandContext);
  const ui: CommandUi = { commands, mac: false };
  const hiding = renderHidingOf(session.undo);
  const { container, unmount } = render(() => (
    <TreePanel session={session} ui={ui} hiding={hiding} />
  ));
  return { session, container, unmount, ui, hiding, client, settled };
}

const row = (name: string) => screen.getByRole("treeitem", { name });
const names = () => screen.queryAllByRole("treeitem").map((r) => r.textContent);
/** A row's eye button. */
const eye = (name: string) => within(row(name)).getByRole("button");
/** How each row's eye shows its Entity hidden in the viewport: "shown", "self", "ancestor" or "isolation". */
const eyes = () =>
  ["shelf", "box", "nail", "barrel"].map((n) => eye(n).getAttribute("data-hidden") ?? "shown");
const key = (key: string, init: KeyboardEventInit = {}) => {
  fireEvent.keyDown(document.activeElement as Element, { key, ...init });
  flush();
};

test("the tree nests each Entity's row in its parent's, named as the Entity is", async () => {
  await showTree();
  const tree = screen.getByRole("tree", { name: enUS.tree.title });
  expect(
    within(tree)
      .getAllByRole("treeitem")
      .map((r) => r.textContent),
  ).toEqual(["shelf", "box", "nail", "barrel"]);
  expect(row("nail").getAttribute("aria-level")).toBe("3");
  expect(row("shelf").getAttribute("aria-expanded")).toBe("true");
  expect(row("nail").hasAttribute("aria-expanded")).toBe(false);
  expect(row("nail").closest("[data-entity] [data-entity] [data-entity]")).not.toBeNull();
});

test("one row takes the Tab, and ↑ ↓ Home End move the focus along the rows shown", async () => {
  await showTree();
  expect(screen.getAllByRole("treeitem").map((r) => r.tabIndex)).toEqual([0, -1, -1, -1]);
  row("shelf").focus();
  key("ArrowDown");
  expect(document.activeElement).toBe(row("box"));
  expect(row("box").tabIndex).toBe(0);
  expect(row("shelf").tabIndex).toBe(-1);
  key("End");
  expect(document.activeElement).toBe(row("barrel"));
  key("ArrowUp");
  expect(document.activeElement).toBe(row("nail"));
  key("Home");
  expect(document.activeElement).toBe(row("shelf"));
});

test("→ opens a row, then goes into it; ← closes it, then goes up to its parent", async () => {
  await showTree();
  row("box").focus();
  key("ArrowLeft");
  expect(row("box").getAttribute("aria-expanded")).toBe("false");
  expect(names()).toEqual(["shelf", "box", "barrel"]);
  key("ArrowLeft");
  expect(document.activeElement).toBe(row("shelf"));
  key("ArrowDown");
  key("ArrowRight");
  expect(names()).toEqual(["shelf", "box", "nail", "barrel"]);
  expect(document.activeElement).toBe(row("box"));
  key("ArrowRight");
  expect(document.activeElement).toBe(row("nail"));
  // A row without children goes nowhere.
  key("ArrowRight");
  expect(document.activeElement).toBe(row("nail"));
});

test("Enter selects the row with the focus", async () => {
  const { session } = await showTree();
  row("box").focus();
  key("Enter");
  await vi.waitFor(() => expect(session.inspect.selected()?.sceneId).toBe("box"));
  flush();
  expect(row("box").getAttribute("aria-selected")).toBe("true");
  expect(row("shelf").getAttribute("aria-selected")).toBe("false");
});

/** The Selection's Scene Ids once it settles on `expected`, in the order it was made. */
const selection = async (session: Session, expected: string[]) => {
  await vi.waitFor(() =>
    expect(session.inspect.selection().map((e) => e.sceneId)).toEqual(expected),
  );
  flush();
};
const marks = (attr: string) =>
  ["shelf", "box", "nail", "barrel"].filter((n) => row(n).getAttribute(attr) === "true");

test("Ctrl+click toggles a row in the Selection, Shift+click selects the rows shown from the anchor to it", async () => {
  const { session } = await showTree();
  expect(screen.getByRole("tree").getAttribute("aria-multiselectable")).toBe("true");
  fireEvent.click(row("box"));
  await selection(session, ["box"]);
  fireEvent.click(row("barrel"), { ctrlKey: true });
  await selection(session, ["box", "barrel"]);
  expect(marks("aria-selected")).toEqual(["box", "barrel"]);
  expect(marks("aria-current")).toEqual(["barrel"]);

  // Toggled off, the Active Entity goes back to the last one left.
  fireEvent.click(row("barrel"), { ctrlKey: true });
  await selection(session, ["box"]);
  expect(marks("aria-current")).toEqual(["box"]);

  // From the anchor, the Active Entity before Shift, however often Shift+click picks the end.
  fireEvent.click(row("barrel"), { shiftKey: true });
  await selection(session, ["box", "nail", "barrel"]);
  fireEvent.click(row("shelf"), { shiftKey: true });
  await selection(session, ["box", "shelf"]);
  expect(marks("aria-current")).toEqual(["shelf"]);

  fireEvent.click(row("nail"));
  await selection(session, ["nail"]);
});

test("Shift+↓ and Shift+↑ grow the Selection from the anchor along the rows shown", async () => {
  const { session } = await showTree();
  fireEvent.click(row("box"));
  await selection(session, ["box"]);
  row("box").focus();
  key("ArrowDown", { shiftKey: true });
  await selection(session, ["box", "nail"]);
  expect(document.activeElement).toBe(row("nail"));
  key("ArrowDown", { shiftKey: true });
  await selection(session, ["box", "nail", "barrel"]);
  key("ArrowUp", { shiftKey: true });
  key("ArrowUp", { shiftKey: true });
  key("ArrowUp", { shiftKey: true });
  await selection(session, ["box", "shelf"]);
});

test("the context menu on a selected row keeps the whole Selection", async () => {
  const { session } = await showTree();
  await session.inspect.select(["box", "barrel"]);
  flush();
  fireEvent.contextMenu(row("box"));
  await screen.findByRole("menu");
  expect(session.inspect.selection().map((e) => e.sceneId)).toEqual(["box", "barrel"]);
});

test("an Entity selected elsewhere, as in the viewport, under closed rows opens them to show its row", async () => {
  const { session } = await showTree();
  row("box").focus();
  key("ArrowLeft");
  key("ArrowLeft");
  key("ArrowLeft");
  expect(names()).toEqual(["shelf", "barrel"]);
  await session.inspect.select("nail");
  await vi.waitFor(() => {
    flush();
    expect(names()).toEqual(["shelf", "box", "nail", "barrel"]);
  });
  expect(row("nail").getAttribute("aria-selected")).toBe("true");
});

test("the filter shows the Entities whose names hold it, under their parents, opened", async () => {
  await showTree();
  row("box").focus();
  key("ArrowLeft");
  const filter = screen.getByRole("searchbox", { name: enUS.tree.filterLabel });
  fireEvent.input(filter, { target: { value: "NAI" } });
  flush();
  expect(names()).toEqual(["shelf", "box", "nail"]);
  fireEvent.input(filter, { target: { value: "lid" } });
  flush();
  expect(names()).toEqual([]);
  expect(screen.getByText(enUS.tree.noMatch)).toBeTruthy();
  fireEvent.input(filter, { target: { value: "" } });
  flush();
  expect(names()).toEqual(["shelf", "box", "barrel"]);
});

test("a row shows what kind of Entity it is beside its name", async () => {
  await showTree();
  expect(row("nail").getAttribute("aria-description")).toBe(enUS.tree.kindCamera);
  expect(row("barrel").getAttribute("aria-description")).toBe(enUS.tree.kindMesh);
  expect(row("box").getAttribute("aria-description")).toBe(enUS.tree.kindEntity);
});

test("t: in the filter shows the Entities with a Component of that type, under their parents", async () => {
  await showTree();
  const filter = screen.getByRole("searchbox", { name: enUS.tree.filterLabel });
  fireEvent.input(filter, { target: { value: "t:camera" } });
  flush();
  expect(names()).toEqual(["shelf", "box", "nail"]);
  fireEvent.input(filter, { target: { value: "-t:camera" } });
  flush();
  expect(names()).toEqual(["shelf", "box", "barrel"]);
});

test("the type menu lists the kinds the tree has, and picking one adds its t: word or takes it out", async () => {
  await showTree();
  const filter = screen.getByRole("searchbox", { name: enUS.tree.filterLabel }) as HTMLInputElement;
  const pick = (label: string) => {
    fireEvent.click(screen.getByRole("button", { name: enUS.tree.filterByType }));
    flush();
    const menu = screen.getByRole("menu", { name: enUS.tree.filterByType });
    expect(
      within(menu)
        .getAllByRole("menuitem")
        .map((i) => i.textContent),
    ).toEqual([enUS.tree.kindCamera, enUS.tree.kindMesh]);
    fireEvent.click(within(menu).getByRole("menuitem", { name: label }));
    flush();
  };
  pick(enUS.tree.kindCamera);
  expect(filter.value).toBe("t:Camera");
  expect(names()).toEqual(["shelf", "box", "nail"]);
  pick(enUS.tree.kindCamera);
  expect(filter.value).toBe("");
  expect(names()).toEqual(["shelf", "box", "nail", "barrel"]);
});

test("the type menu's button is off while no Entity of the tree is of a kind", async () => {
  await showTree(false);
  const button = screen.getByRole("button", { name: enUS.tree.filterByType });
  expect((button as HTMLButtonElement).disabled).toBe(true);
});

test("the panel made again for the App's next build shows the tree as it left it", async () => {
  const { session, container, unmount, ui } = await showTree();
  row("box").focus();
  key("ArrowLeft");
  const scroller = () => container.querySelector(".icicle-tree") as HTMLElement;
  scroller().scrollTop = 40;
  fireEvent.scroll(scroller());
  unmount();

  // The next build's Session: a tree of its own, the Undo stack the same.
  const tree = entityTree(session.client);
  await tree.load();
  const next = { ...session, tree };
  const again = render(() => <TreePanel session={next} ui={ui} />);
  flush();
  expect(names()).toEqual(["shelf", "box", "barrel"]);
  expect((again.container.querySelector(".icicle-tree") as HTMLElement).scrollTop).toBe(40);
});

test("in the pseudo locale every text of the tree comes from its messages", async () => {
  const { container } = await showTree();
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
  fireEvent.click(eye("box"));
  flush();
  expect(untranslated(container)).toEqual([]);
  fireEvent.input(screen.getByRole("searchbox"), { target: { value: "lid" } });
  flush();
  expect(untranslated(container)).toEqual([]);
  fireEvent.input(screen.getByRole("searchbox"), { target: { value: "" } });
  fireEvent.click(container.querySelector(".icicle-tree-head [aria-haspopup=menu]") as Element);
  flush();
  expect(screen.getAllByRole("menuitem")).toHaveLength(2);
  expect(untranslated(container)).toEqual([]);
});

test("Shift+F10 on a row selects its Entity and opens its menu there; Esc gives the row the focus back", async () => {
  const { session } = await showTree();
  row("box").focus();
  key("F10", { shiftKey: true });
  await vi.waitFor(() => {
    flush();
    expect(screen.getByRole("menu", { name: enUS.tree.actionsLabel })).toBeTruthy();
  });
  expect(session.inspect.selected()?.sceneId).toBe("box");
  expect(document.activeElement?.getAttribute("data-command")).toBe("view.focusSelection");
  key("Escape");
  expect(screen.queryByRole("menu")).toBeNull();
  expect(document.activeElement).toBe(row("box"));
});

test("a row's eye hides its Entity and subtree in the viewport, and takes its own mark off again; the Selection stays", async () => {
  const { session, hiding } = await showTree();
  await session.inspect.select("barrel");
  flush();
  expect(eyes()).toEqual(["shown", "shown", "shown", "shown"]);
  expect(eye("box").getAttribute("aria-label")).toBe(enUS.tree.hideInViewport);
  expect(eye("box").tabIndex).toBe(-1);

  fireEvent.click(eye("box"));
  flush();
  expect(eyes()).toEqual(["shown", "self", "ancestor", "shown"]);
  expect(eye("box").getAttribute("aria-label")).toBe(enUS.tree.showInViewport);
  expect(hiding.setHiddenParams(session.tree.entities()).entities).toHaveLength(2);
  // A click on the nail's eye marks the nail itself, which its parent hides already.
  fireEvent.click(eye("nail"));
  fireEvent.click(eye("box"));
  flush();
  expect(eyes()).toEqual(["shown", "shown", "self", "shown"]);
  await Promise.resolve();
  expect(session.inspect.selected()?.sceneId).toBe("barrel");
});

test("the header's isolate button shows the Selection's subtree alone, pressed until pressed again; Show All shows everything", async () => {
  const { session, ui } = await showTree();
  const isolate = screen.getByRole("button", { name: enUS.commands.viewToggleIsolate });
  expect(isolate.getAttribute("aria-pressed")).toBe("false");
  await session.inspect.select("box");
  flush();
  fireEvent.click(isolate);
  flush();
  expect(isolate.getAttribute("aria-pressed")).toBe("true");
  expect(eyes()).toEqual(["isolation", "shown", "shown", "isolation"]);
  fireEvent.click(eye("nail"));
  flush();
  expect(eyes()).toEqual(["isolation", "shown", "self", "isolation"]);
  fireEvent.click(isolate);
  flush();
  expect(isolate.getAttribute("aria-pressed")).toBe("false");
  expect(eyes()).toEqual(["shown", "shown", "self", "shown"]);

  fireEvent.click(isolate);
  ui.commands.execute("view.showAll");
  flush();
  expect(isolate.getAttribute("aria-pressed")).toBe("false");
  expect(eyes()).toEqual(["shown", "shown", "shown", "shown"]);
});

test("a row the Game hides, by its Visibility or an ancestor's, is dimmed whatever its eye says", async () => {
  const { session, client } = await showTree();
  const dimmed = () =>
    ["shelf", "box", "nail", "barrel"].filter((n) => row(n).hasAttribute("data-runtime-hidden"));
  expect(dimmed()).toEqual([]);
  fireEvent.click(eye("barrel"));
  await client.call("world.insert_components", {
    entity: "box",
    components: { "icicle.Visibility": { mode: "hidden" } },
  });
  await session.tree.load();
  flush();
  expect(dimmed()).toEqual(["box", "nail"]);
  expect(eyes()).toEqual(["shown", "shown", "shown", "self"]);
});

test("without the Edit App's hiding, as in Play, rows have no eye", async () => {
  const { session, ui, unmount } = await showTree();
  unmount();
  render(() => <TreePanel session={session} ui={ui} />);
  flush();
  expect(within(row("box")).queryByRole("button")).toBeNull();
});

test("a Scene dropped between two rows spawns its instance between them, under their parent, selected, as one Undo Group", async () => {
  const { session, client } = await showTree();
  await client.call("world.spawn_entity", {
    components: { "icicle.ChildOf": { parent: "shelf" } },
    sceneId: "crate",
  });
  await session.tree.load();
  flush();
  const level = droppedAsset("icicle.scene", "scenes/level.iscene");
  dragged.set({ kind: "asset", path: "scenes/level.iscene", asset: Promise.resolve(level) });
  row("crate").getBoundingClientRect = () => ({ top: 100, height: 20 }) as DOMRect;
  // The top quarter of the crate's row: between the box's subtree and the crate.
  // happy-dom drops the coordinates of a DragEvent.
  fireEvent(row("crate"), new MouseEvent("drop", { bubbles: true, clientY: 103 }));
  const sceneIds = async () => {
    const { order } = await client.call("world.hierarchy", {});
    return Promise.all(
      order.map(async (entity) => (await client.call("world.get_components", { entity })).sceneId),
    );
  };
  await vi.waitFor(async () =>
    expect(await sceneIds()).toEqual(["shelf", "box", "nail", "level-1", "crate", "barrel"]),
  );
  const { components } = await client.call("world.get_components", { entity: "level-1" });
  const { entity: shelf } = await client.call("world.get_components", { entity: "shelf" });
  expect(components).toMatchObject({
    "icicle.ChildOf": { parent: shelf },
    "icicle.SceneInstance": { scene: level.ref },
  });
  await vi.waitFor(() => expect(session.inspect.selected()?.sceneId).toBe("level-1"));
  await session.undo.undo();
  expect(await sceneIds()).toEqual(["shelf", "box", "nail", "crate", "barrel"]);
  dragged.set(undefined);
});

test("a folder of the asset panel dragged over the tree finds no drop target there", async () => {
  await showTree();
  dragged.set({ kind: "folder", path: "scenes" });
  try {
    // An accepted dragover cancels its default.
    expect(fireEvent.dragOver(row("box"))).toBe(true);
    expect(fireEvent.dragOver(screen.getByRole("tree").parentElement as HTMLElement)).toBe(true);
  } finally {
    dragged.set(undefined);
  }
});

test("the open Scene dropped on the tree is refused and reported, and nothing is spawned", async () => {
  const report = vi.fn();
  const { client } = await showTree(true, report);
  const main = droppedAsset("icicle.scene", "scenes/main.iscene");
  dragged.set({ kind: "asset", path: "scenes/main.iscene", asset: Promise.resolve(main) });
  fireEvent.drop(screen.getByRole("tree").parentElement as HTMLElement);
  await vi.waitFor(() => expect(report).toHaveBeenCalledWith(new Error(enUS.assets.dropSelf)));
  expect((await client.call("world.hierarchy", {})).order).toHaveLength(4);
  dragged.set(undefined);
});

test("siblings show in the Hierarchy order, and follow an agent moving one", async () => {
  const { client, settled } = await showTree();
  await client.call("world.reparent_entity", { entity: "barrel", parent: null, before: "shelf" });
  await settled();
  expect(names()).toEqual(["barrel", "shelf", "box", "nail"]);
});

/**
 * Starts dragging the row `from` and moves it over `to`'s row, 20 px high, `y` px down it: the
 * event, which a row that takes the drop cancels.
 */
function dragOver(from: string, to: string, y: number): MouseEvent {
  fireEvent.dragStart(row(from));
  row(to).getBoundingClientRect = () => ({ top: 100, height: 20 }) as DOMRect;
  // happy-dom drops the coordinates of a DragEvent.
  const over = new MouseEvent("dragover", { bubbles: true, cancelable: true, clientY: 100 + y });
  fireEvent(row(to), over);
  flush();
  return over;
}
const dropOn = (to: string, y: number) =>
  fireEvent(row(to), new MouseEvent("drop", { bubbles: true, cancelable: true, clientY: 100 + y }));
const line = () => document.querySelector<HTMLElement>(".icicle-tree-drop-line");

test("a row dropped on the middle of another becomes its last child, outlined while over it, as one Undo Group", async () => {
  const { session, settled } = await showTree();
  expect(dragOver("barrel", "box", 10).defaultPrevented).toBe(true);
  expect(row("box").dataset.drop).toBe("into");
  expect(line()).toBeNull();
  dropOn("box", 10);
  fireEvent.dragEnd(row("barrel"));
  await vi.waitFor(async () => {
    await settled();
    expect(row("barrel").getAttribute("aria-level")).toBe("3");
  });
  expect(names()).toEqual(["shelf", "box", "nail", "barrel"]);
  expect(row("box").dataset.drop).toBeUndefined();

  await session.undo.undo();
  await settled();
  expect(row("barrel").getAttribute("aria-level")).toBe("1");
});

test("over a row's top or bottom quarter the insertion line shows at the level the drop goes to", async () => {
  await showTree();
  dragOver("barrel", "box", 2);
  expect(line()?.style.getPropertyValue("--level")).toBe("1");
  expect(row("box").dataset.drop).toBeUndefined();
  // The shelf is open: its bottom goes first among its children.
  dragOver("barrel", "shelf", 18);
  expect(line()?.style.getPropertyValue("--level")).toBe("1");
  dragOver("nail", "barrel", 18);
  expect(line()?.style.getPropertyValue("--level")).toBe("0");
  fireEvent.dragEnd(row("nail"));
  flush();
  expect(line()).toBeNull();
});

test("a row dragged over a Scene Instance's middle, or over what it made, shows no drop and drops nothing", async () => {
  const { client, settled } = await showTree();
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: { "icicle.SceneInstance": {} }, sceneId: "kit" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "kit" } }, sceneId: "kit/part" },
    ],
  });
  await settled();
  const before = (await client.call("world.hierarchy", {})).order;
  for (const [to, y] of [
    ["kit", 9],
    ["part", 2],
    ["part", 10],
  ] as const) {
    expect(dragOver("barrel", to, y).defaultPrevented).toBe(false);
    expect(row(to).dataset.drop).toBeUndefined();
    expect(line()).toBeNull();
    dropOn(to, y);
  }
  fireEvent.dragEnd(row("barrel"));
  await settled();
  expect((await client.call("world.hierarchy", {})).order).toEqual(before);
});

test("a drag resting on the middle of a closed row with children opens it after 600 ms", async () => {
  await showTree();
  row("box").focus();
  key("ArrowLeft");
  expect(row("box").getAttribute("aria-expanded")).toBe("false");
  dragOver("barrel", "box", 10);
  await new Promise((resolve) => setTimeout(resolve, 300));
  flush();
  expect(row("box").getAttribute("aria-expanded")).toBe("false");
  await vi.waitFor(() => {
    flush();
    expect(row("box").getAttribute("aria-expanded")).toBe("true");
  });
  fireEvent.dragEnd(row("barrel"));
});

/** The number of the Entity a row shows. */
const entityOf = (name: string) => Number(row(name).closest("li")?.dataset.entity);

test("dragging a row out of the Selection selects it and drags it alone", async () => {
  const { session } = await showTree();
  await session.inspect.select(["shelf"]);
  fireEvent.dragStart(row("barrel"));
  expect(dragged.get()).toEqual({ kind: "entities", entities: [entityOf("barrel")] });
  await vi.waitFor(() =>
    expect(session.inspect.selection().map((s) => s.sceneId)).toEqual(["barrel"]),
  );
  fireEvent.dragEnd(row("barrel"));
  expect(dragged.get()).toBeUndefined();
});

test("dragging a selected row drags the topmost of the Selection", async () => {
  const { session } = await showTree();
  await session.inspect.select(["nail", "shelf", "barrel"]);
  fireEvent.dragStart(row("barrel"));
  expect(dragged.get()).toEqual({
    kind: "entities",
    entities: [entityOf("shelf"), entityOf("barrel")],
  });
  fireEvent.dragEnd(row("barrel"));
});

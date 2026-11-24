// The test stands in for the Host: it builds an App and serves it to the Editor's client.
import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  serveInspection,
  TransformPlugin,
} from "@icicle-engine/core";
import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { Session } from "./app-sessions.ts";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { entityTree } from "./entity-tree.ts";
import { enUS } from "./i18n/en-US/index.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { inspector } from "./inspector.ts";
import type { CommandUi } from "./menu.tsx";
import { TreePanel } from "./tree-panel.tsx";
import { undoStack } from "./undo-stack.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** The tree of a World with `shelf` > `box` > `nail`, and `barrel` beside the shelf. */
async function showTree() {
  const app = createApp({ plugins: [InspectionPlugin, TransformPlugin] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      { op: "spawn", components: {}, sceneId: "shelf" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "shelf" } }, sceneId: "box" },
      { op: "spawn", components: { "icicle.ChildOf": { parent: "box" } }, sceneId: "nail" },
      { op: "spawn", components: {}, sceneId: "barrel" },
    ],
  });
  const session = {
    client,
    tree: entityTree(client),
    inspect: inspector(client),
    undo: undoStack(client),
    report: (e: Error) => {
      throw e;
    },
  } as unknown as Session;
  await session.tree.load();
  const commands = createEditorCommands({
    apps: { session: () => session, edit: () => session, shown: () => "edit", apps: () => [] },
    layout: {},
    report: session.report,
  } as unknown as CommandContext);
  const ui: CommandUi = { commands, mac: false };
  const { container, unmount } = render(() => <TreePanel session={session} ui={ui} />);
  return { session, container, unmount, ui };
}

const row = (name: string) => screen.getByRole("treeitem", { name });
const names = () => screen.queryAllByRole("treeitem").map((r) => r.textContent);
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
  fireEvent.input(screen.getByRole("searchbox"), { target: { value: "lid" } });
  flush();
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

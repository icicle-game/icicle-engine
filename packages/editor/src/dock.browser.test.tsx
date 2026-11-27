// Restoring a Layout with popout windows in a browser whose popup blocker stops them.

import type { Optional } from "@icicle-engine/core/protocol-client";
import { type JSX, render } from "@solidjs/web";
import type { SerializedDockview } from "dockview-core";
import { flush, getOwner, type Owner } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import { consoleLog } from "./console-log.ts";
import { createDock } from "./dock.tsx";
import { defaultGameSettings, type GameSettings } from "./game-view.ts";
import { m } from "./i18n/i18n.ts";
import {
  defaultViewportLayout,
  editorPanels,
  type PanelId,
  serializeLayout,
  type ViewportLayout,
} from "./layout.ts";
import { state } from "./state.ts";

const cleanups: (() => void)[] = [];

afterEach(() => {
  for (const cleanup of cleanups.splice(0)) cleanup();
  vi.restoreAllMocks();
});

const views = Object.fromEntries(
  (
    ["tree", "viewport", "game", "inspector", "assets", "console", "timeline", "keymap"] as const
  ).map((id) => [id, () => <p>{id}</p>]),
) as Record<PanelId, () => JSX.Element>;

/** A Dock of the Editor's panels whose store holds `saved`. */
async function setUp(saved?: string) {
  const host = document.createElement("div");
  host.style.cssText = "width: 1280px; height: 800px";
  let owner!: Owner;
  const dispose = render(() => {
    owner = getOwner() as Owner;
    return host;
  }, document.body);
  flush();
  const saves: string[] = [];
  const report = vi.fn();
  const dock = await createDock(host, owner, {
    panels: editorPanels(views),
    store: { load: async () => saved, save: async (text) => void saves.push(text) },
    viewport: state<ViewportLayout>(defaultViewportLayout),
    console: consoleLog().prefs,
    game: state<GameSettings>(defaultGameSettings),
    report,
  });
  cleanups.push(() => {
    dock.dispose();
    dispose();
    host.remove();
  });
  return { dock, report, saves };
}

/** Takes the group showing `id` out of the grid's JSON into a popout window's. */
function popOut(json: SerializedDockview, id: PanelId, at: number) {
  type Node = { type: string; data: unknown };
  let group: Optional<{ id: string; views: string[] }>;
  const without = (node: Node): Node => {
    if (node.type !== "branch") return node;
    const children = (node.data as Node[]).filter((child) => {
      const leaf = child.type === "leaf" && (child.data as { views: string[] }).views.includes(id);
      if (leaf) group = child.data as typeof group;
      return !leaf;
    });
    return { ...node, data: children.map(without) };
  };
  const root = without(json.grid.root as Node);
  const popped = {
    data: group,
    gridReferenceGroup: json.activeGroup,
    position: { top: at, left: at, width: 320, height: 400 },
  };
  return {
    ...json,
    grid: { ...json.grid, root },
    popoutGroups: [...(json.popoutGroups ?? []), popped],
  } as SerializedDockview;
}

test("a layout with popout windows the browser blocks restores their groups into the grid, said once", async () => {
  const first = await setUp();
  const json = popOut(popOut(first.dock.api.toJSON(), "inspector", 100), "tree", 200);
  const saved = serializeLayout(
    ["viewport", "game", "assets", "tree", "inspector", "console", "timeline", "keymap"],
    json,
  );
  // What window.open gives where the popup blocker stops it.
  vi.spyOn(window, "open").mockReturnValue(null);

  const { dock, report } = await setUp(saved);
  const where = (id: PanelId) => dock.api.getPanel(id)?.group.api.location.type;
  expect([where("inspector"), where("tree")]).toEqual(["grid", "grid"]);
  expect(window.open).toHaveBeenCalledTimes(2);
  expect(report).toHaveBeenCalledExactlyOnceWith(new Error(m().dock.popoutBlocked));
});

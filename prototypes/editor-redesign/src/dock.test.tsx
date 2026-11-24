// PROTOTYPE experiments for the two unverified points of the Dock decision:
// 1. the Solid 2 adapter keeps a Panel's root (and DOM) through moves, float and maximize;
// 2. dockview-core can be driven under happy-dom in vitest, including toJSON/fromJSON.
import { render } from "@solidjs/web";
import { createSignal, flush, getOwner, onCleanup } from "solid-js";
import { expect, test } from "vitest";
import { createDock, type PanelDef, type PanelId } from "./dock.tsx";

const [label, setLabel] = createSignal("before");
const mounts: Record<string, number> = {};
const cleanups: Record<string, number> = {};

function defs(): PanelDef[] {
  const def = (id: PanelId, home: PanelDef["home"], closable = true): PanelDef => ({
    id,
    title: () => id,
    closable,
    minWidth: 100,
    minHeight: 80,
    home,
    view: () => {
      mounts[id] = (mounts[id] ?? 0) + 1;
      onCleanup(() => {
        cleanups[id] = (cleanups[id] ?? 0) + 1;
      });
      return (
        <p class="probe">
          {id}:{label()}
        </p>
      );
    },
  });
  return [
    def("viewport", { near: [], direction: "right" }, false),
    def("assets", { near: ["viewport"], direction: "below", size: 220 }),
    def("console", { near: ["assets"], direction: "within" }),
    def("tree", { near: ["viewport"], direction: "left", size: 240 }),
    def("inspector", { near: [], direction: "right", size: 320 }),
  ];
}

function setup() {
  const host = document.createElement("div");
  document.body.append(host);
  let owner: ReturnType<typeof getOwner> = null;
  const dispose = render(() => {
    owner = getOwner();
    return <div />;
  }, host);
  flush();
  const dock = createDock(host, owner, defs());
  dock.api.layout(1280, 800);
  flush();
  return { dock, dispose };
}

test("moving, floating and maximizing a Panel keeps its Solid root and DOM; closing disposes it", () => {
  const { dock, dispose } = setup();
  const api = dock.api;
  const probe = () => api.getPanel("tree")!.view.content.element.querySelector(".probe")!;
  const node = probe();
  expect(node.textContent).toBe("tree:before");

  api.getPanel("tree")!.api.moveTo({ group: api.getPanel("inspector")!.group, position: "center" });
  api.addFloatingGroup(api.getPanel("tree")!, { width: 300, height: 200 });
  api.getPanel("tree")!.api.moveTo({ group: api.getPanel("viewport")!.group, position: "left" });
  api.getPanel("tree")!.group.api.maximize();
  api.exitMaximizedGroup();
  api.getPanel("console")!.api.setActive(); // hides assets (onlyWhenVisible) ...
  api.getPanel("assets")!.api.setActive(); // ... and shows it again
  flush();

  expect(mounts.tree).toBe(1);
  expect(cleanups.tree ?? 0).toBe(0);
  expect(probe()).toBe(node); // the very same element, not a re-render
  setLabel("after");
  flush();
  expect(node.textContent).toBe("tree:after"); // still reactive after all the moves
  expect(mounts.assets).toBe(1);

  api.getPanel("tree")!.api.close();
  flush();
  expect(cleanups.tree).toBe(1);
  dock.showPanel("tree"); // re-open at home: a new root
  flush();
  expect(mounts.tree).toBe(2);

  // Unmounting the Editor disposes Panel roots through the captured owner, without dockview.
  dispose();
  flush();
  expect(cleanups.viewport).toBe(1);
  expect(cleanups.tree).toBe(2);
});

test("dockview-core lays out and round-trips toJSON/fromJSON under happy-dom", () => {
  const { dock, dispose } = setup();
  const json = dock.api.toJSON();
  expect(Object.keys(json.panels).sort()).toEqual(["assets", "console", "inspector", "tree", "viewport"]);
  const groups = dock.api.groups.map((g) => g.panels.map((p) => p.id));
  expect(groups).toEqual([["viewport"], ["assets", "console"], ["tree"], ["inspector"]]);
  expect(json.grid.width).toBe(1280);
  expect(json.grid.height).toBe(800);
  const text = JSON.stringify(json);

  dock.api.getPanel("console")!.api.close();
  dock.api.fromJSON(JSON.parse(text));
  expect(dock.api.getPanel("console")).toBeDefined();
  expect(dock.api.toJSON()).toEqual(JSON.parse(text));

  // happy-dom has no layout engine, so the Dock measures 0×0 at creation and the default sizes
  // fall back to proportional splits; after an explicit api.layout(w, h) they come out exact.
  dock.resetLayout();
  const size = (id: string) => [dock.api.getPanel(id)!.group.width, dock.api.getPanel(id)!.group.height];
  expect(size("tree")[0]).toBe(240);
  expect(size("inspector")[0]).toBe(320);
  expect(size("assets")[1]).toBe(220);
  dispose();
  flush();
});

import { describe, expect, test } from "vitest";
import {
  buildDockUi,
  closeDockTab,
  type DockNode,
  moveDockTab,
  setDockActiveTab,
  setDockSplitRatio,
} from "./dock.ts";
import { UiInteractionController } from "./interaction.ts";
import { testTokens } from "./tokens/test-tokens.ts";
import { UiTree } from "./ui-tree.ts";

const t = testTokens();

describe("Slate-style docking layout engine", () => {
  const sampleDock = (): DockNode => ({
    kind: "split",
    id: "root",
    direction: "horizontal",
    ratio: 0.25,
    first: {
      kind: "tabs",
      id: "left",
      tabs: [{ id: "hierarchy", title: "Hierarchy" }],
      activeTabId: "hierarchy",
    },
    second: {
      kind: "split",
      id: "center-right",
      direction: "horizontal",
      ratio: 0.7,
      first: {
        kind: "tabs",
        id: "center",
        transparentBody: true,
        tabs: [
          { id: "viewport", title: "Viewport" },
          { id: "vfx", title: "VFX Graph", closable: true },
        ],
        activeTabId: "viewport",
      },
      second: {
        kind: "tabs",
        id: "right",
        tabs: [{ id: "inspector", title: "Inspector" }],
        activeTabId: "inspector",
      },
    },
  });

  test("computes panel rects, switches tabs, closes tabs, and splits/moves tabs immutably", () => {
    let dock = sampleDock();
    const res = buildDockUi({
      t,
      root: dock,
      bounds: { x: 0, y: 30, width: 1280, height: 690 },
      renderPanel: () => [],
      onChange: (next) => {
        dock = next;
      },
    });

    const vpRect = res.contentRects.get("viewport");
    const hierRect = res.contentRects.get("hierarchy");
    const inspRect = res.contentRects.get("inspector");
    expect(vpRect).toBeDefined();
    expect(hierRect).toBeDefined();
    expect(inspRect).toBeDefined();
    expect(hierRect?.width).toBeGreaterThan(250);
    expect(vpRect?.width).toBeGreaterThan(500);

    // Dragging the root horizontal splitter updates the split ratio via pointer capture.
    const tree = new UiTree(res.uiNode, 1280, 720);
    tree.layout();
    expect(tree.findLayout("dock-header-left")?.height).toBe(32);
    const activeTab = tree.findLayout("dock-tab-left-hierarchy");
    const activeAccent = tree.findLayout("dock-tab-accent-left-hierarchy");
    expect(activeTab).toBeDefined();
    expect(activeAccent).toBeDefined();
    if (activeTab && activeAccent) {
      expect(activeAccent.x).toBe(activeTab.x + 4);
      expect(activeAccent.width).toBeCloseTo(activeTab.width - 8, 2);
      expect(activeAccent.height).toBe(1.5);
    }
    const splitter = tree.findLayout("dock-split-root");
    expect(splitter).toBeDefined();

    const ctrl = new UiInteractionController("main");
    if (splitter) {
      const sx = splitter.x + splitter.width / 2;
      const sy = splitter.y + splitter.height / 2;
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: sx,
        y: sy,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: sx + 128,
        y: sy,
        button: -1,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: sx + 128,
        y: sy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(dock.kind === "split" ? dock.ratio : 0).toBeGreaterThan(0.32);

    // Tab switching, closing, and moving into a new bottom split.
    dock = setDockActiveTab(dock, "center", "vfx");
    const moved = moveDockTab(dock, "vfx", "right", "bottom");
    expect(moved.kind).toBe("split");
    const closed = closeDockTab(moved, "vfx");
    expect(closed).toBeDefined();
    expect(setDockSplitRatio(dock, "root", 0.01)).toMatchObject({ ratio: 0.1 });
  });
});

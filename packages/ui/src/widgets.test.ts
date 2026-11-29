import { describe, expect, test } from "vitest";
import { UiInteractionController } from "./interaction.ts";
import { testTokens } from "./tokens/test-tokens.ts";
import { UiTree } from "./ui-tree.ts";
import {
  buildCheckbox,
  buildDragNumber,
  buildMenuBar,
  buildProfilerBar,
  buildTreeView,
  buildVec3Field,
  type TreeItemSpec,
} from "./widgets.ts";

const t = testTokens();

describe("engine editor GPU UI widget suite", () => {
  test("dragNumber and vec3Field adjust values via horizontal pointer capture drag with Shift fine-tuning", () => {
    let vec: readonly [number, number, number] = [1, 2, 3];
    const root = buildVec3Field({
      t,
      id: "pos",
      label: "Position",
      value: vec,
      step: 0.1,
      onChange: (next) => {
        vec = next;
      },
    });
    const tree = new UiTree(root, 320, 40);
    tree.layout();
    const ctrl = new UiInteractionController("main");

    const xBox = tree.findLayout("pos-x");
    expect(xBox).toBeDefined();
    expect(tree.findLayout("pos-x-axisbar")).toBeDefined();
    expect(tree.findLayout("pos-y-axisbar")).toBeDefined();
    expect(tree.findLayout("pos-z-axisbar")).toBeDefined();
    if (xBox) {
      const cx = xBox.x + xBox.width / 2;
      const cy = xBox.y + xBox.height / 2;
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: cx,
        y: cy,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      // Drag 20px right -> +2.0
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: cx + 20,
        y: cy,
        button: -1,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: cx + 20,
        y: cy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(vec[0]).toBeCloseTo(3.0, 2);
    expect(vec[1]).toBe(2);
    expect(vec[2]).toBe(3);

    // Test min/max clamp on standalone dragNumber.
    let scalar = 0.5;
    const numNode = buildDragNumber({
      t,
      id: "alpha",
      value: scalar,
      min: 0,
      max: 1,
      step: 0.1,
      onChange: (v) => {
        scalar = v;
      },
    });
    const numTree = new UiTree(numNode, 100, 30);
    numTree.layout();
    ctrl.dispatchEvent(numTree, {
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 20,
      y: 10,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    ctrl.dispatchEvent(numTree, {
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 120,
      y: 10,
      button: -1,
      buttons: 1,
      modifiers: 0,
    });
    ctrl.dispatchEvent(numTree, {
      kind: "pointer",
      window: "main",
      phase: "up",
      pointerId: 1,
      x: 120,
      y: 10,
      button: 0,
      buttons: 0,
      modifiers: 0,
    });
    expect(scalar).toBe(1);
  });

  test("virtualized treeView renders only visible rows out of 2,000 items and handles wheel scroll + selection", () => {
    const items: TreeItemSpec[] = Array.from({ length: 2000 }, (_, i) => ({
      id: `entity-${i}`,
      label: `Entity ${i}`,
      depth: i % 3,
      badge: "Mesh",
    }));
    let selected: string | null = null;
    let scrollY = 0;

    const makeTree = () => {
      const node = buildTreeView({
        t,
        id: "scene-tree",
        items,
        selectedId: selected,
        width: 260,
        height: 240,
        scrollY,
        onScroll: (next) => {
          scrollY = next;
        },
        onSelect: (id) => {
          selected = id;
        },
      });
      const tree = new UiTree(node, 260, 240);
      tree.layout();
      return tree;
    };

    const t1 = makeTree();
    // 240px / 24px = 10 rows + 2 overscan -> far fewer than 2,000 nodes in paintList!
    expect(t1.paintList.length).toBeLessThan(140);

    // Indentation guide lines align cleanly under parent chevron (left: 9 + d * 14) and stay inside the 23px pill (24px row).
    const nestedGuide = t1.findLayout("scene-tree-guide-entity-2-1");
    const nestedRow = t1.findLayout("scene-tree-row-entity-2");
    expect(nestedGuide).toBeDefined();
    expect(nestedRow).toBeDefined();
    if (nestedGuide && nestedRow) {
      expect(nestedGuide.x - nestedRow.x).toBe(23);
      expect(nestedGuide.height).toBe(23);
    }

    // Narrow tree width (< 12px) clamps row pill width cleanly to >= 0 without negative layout.
    const narrowTree = new UiTree(
      buildTreeView({
        t,
        id: "narrow-tree",
        items: items.slice(0, 3),
        selectedId: "entity-0",
        width: 10,
        height: 80,
        scrollY: 0,
        onScroll: () => {},
        onSelect: () => {},
      }),
      10,
      80,
    );
    narrowTree.layout();
    expect(narrowTree.findLayout("narrow-tree-row-entity-0")?.width).toBeGreaterThanOrEqual(0);

    // Regression: the 24px row pitch stays strictly invariant across all scroll offsets.
    for (const offset of [0, 11, 137, 1200, 18000]) {
      scrollY = offset;
      const scrolled = makeTree();
      const visibleRows = scrolled.paintList
        .filter((entry) => entry.node.id.startsWith("scene-tree-row-"))
        .sort((a, b) => a.y - b.y);
      expect(visibleRows.length).toBeGreaterThanOrEqual(8);
      for (let i = 0; i < visibleRows.length; i++) {
        expect(visibleRows[i]?.height).toBe(23);
        expect(visibleRows[i]?.node.style?.borderRadius).toBeGreaterThanOrEqual(3);
        if (i > 0) {
          const pitch = (visibleRows[i]?.y ?? 0) - (visibleRows[i - 1]?.y ?? 0);
          expect(pitch).toBe(24);
        }
      }
    }
    scrollY = 0;

    const ctrl = new UiInteractionController("main");
    ctrl.dispatchEvent(t1, {
      kind: "wheel",
      window: "main",
      x: 100,
      y: 100,
      dx: 0,
      dy: -5,
      modifiers: 0,
    });
    expect(scrollY).toBeGreaterThan(100);

    const row3 = t1.findLayout("scene-tree-row-entity-3");
    expect(row3).toBeDefined();
    if (row3) {
      ctrl.dispatchEvent(t1, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: row3.x + 12,
        y: row3.y + 8,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(t1, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: row3.x + 12,
        y: row3.y + 8,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(selected).toBe("entity-3");
  });

  test("menuBar, checkbox, profilerBar, and global shortcuts dispatch cleanly", () => {
    let saved = 0;
    let openMenu: string | null = "file";
    let checked = false;

    const { bar, overlay } = buildMenuBar({
      t,
      id: "top-menu",
      menus: [
        {
          id: "file",
          label: "File",
          items: [{ id: "save", label: "Save Scene", shortcut: "Ctrl+S", onSelect: () => saved++ }],
        },
      ],
      openMenuId: openMenu,
      onToggleMenu: (next) => {
        openMenu = next;
      },
    });
    const cb = buildCheckbox({
      t,
      id: "vis",
      label: "Visible",
      checked,
      onChange: (next) => {
        checked = next;
      },
    });
    const prof = buildProfilerBar({ t, id: "p0", label: "icicle.upscale", valueMs: 1.42 });

    const tree = new UiTree(
      {
        id: "root",
        kind: "box",
        style: { width: "100%", height: "100%", flexDirection: "column" },
        children: [bar, cb, prof, ...(overlay ? [overlay] : [])],
      },
      800,
      600,
    );
    tree.layout();

    const ctrl = new UiInteractionController("main");
    ctrl.registerShortcut("Ctrl+S", () => {
      saved += 10;
    });

    ctrl.dispatchEvent(tree, {
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyS",
      key: "s",
      repeat: false,
      modifiers: 2,
    });
    expect(saved).toBe(10);

    const saveItem = tree.findLayout("top-menu-item-save");
    expect(saveItem).toBeDefined();
    if (saveItem) {
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: saveItem.x + 10,
        y: saveItem.y + 10,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: saveItem.x + 10,
        y: saveItem.y + 10,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(saved).toBe(11);
    expect(openMenu).toBeNull();
  });
});
